using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace PrintWork.Core.Services
{
    public enum LocalSmbCheckResult
    {
        Exists = 0,
        Missing = 1,
        TimedOut = 2,
        InvalidPath = 3,
        Unverified = 4,
    }

    public interface ILocalSmbProbe
    {
        Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default);
        bool OpenInExplorer(string? relPath);
        Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default);
        string? BuildUncPath(string? relPath);
    }

    public enum SmbOpenMode { Open, Reveal }

    public enum SmbOpenResult { Opened, FileMissing, SmbUnreachable, InvalidPath }

    public enum SmbRootKind { WorkshopSanXuat, OfficeSanXuat, OfficeDropzone }

    /// <summary>A root chosen from <see cref="ClientConfig"/> plus a relative path that passed the path rules.</summary>
    public sealed class VerifiedSmbTarget
    {
        internal VerifiedSmbTarget(string root, string relativePath, string fullPath)
        {
            Root = root;
            RelativePath = relativePath;
            FullPath = fullPath;
        }

        public string Root { get; }
        public string RelativePath { get; }
        public string FullPath { get; }

        public static VerifiedSmbTarget? TryCreate(ClientConfig config, SmbRootKind kind, string? relativePath)
        {
            string root = (kind switch
            {
                SmbRootKind.OfficeSanXuat => config.OfficeSanXuatUncRoot,
                SmbRootKind.OfficeDropzone => config.OfficeDropzoneUncRoot,
                _ => config.WorkshopUncRoot,
            } ?? string.Empty).Trim().TrimEnd('\\');
            string? full = LocalSmbProbe.BuildUncPathUnderRoot(root, relativePath);
            return full is null ? null : new VerifiedSmbTarget(root, relativePath!.Trim(), full);
        }
    }

    public sealed class SmbDiscoveryResult
    {
        internal SmbDiscoveryResult(string? officeDropzoneUncRoot = null, string? workshopUncRoot = null,
            string? officeSanXuatUncRoot = null)
        {
            OfficeDropzoneUncRoot = officeDropzoneUncRoot;
            WorkshopUncRoot = workshopUncRoot;
            OfficeSanXuatUncRoot = officeSanXuatUncRoot;
        }

        public string? OfficeDropzoneUncRoot { get; }
        public string? WorkshopUncRoot { get; }
        public string? OfficeSanXuatUncRoot { get; }
    }

    public sealed class LocalSmbProbe : ILocalSmbProbe
    {
        private static readonly SemaphoreSlim ProbeSemaphore = new(2, 2);
        private static readonly TimeSpan ProbeBudget = TimeSpan.FromMilliseconds(1200);
        private static readonly HashSet<string> IgnoredSystemSegments = new(StringComparer.OrdinalIgnoreCase)
        {
            "#recycle",
            "@eaDir",
            "$RECYCLE.BIN",
            "Thumbs.db",
            "desktop.ini",
        };
        private readonly LocalConfigStore _configStore;
        private readonly Func<TrustedEndpoint?>? _activeEndpoint;
        private readonly Func<string, bool> _startExplorer;

        public LocalSmbProbe(LocalConfigStore configStore, Func<TrustedEndpoint?>? activeEndpoint = null)
            : this(configStore, activeEndpoint, StartExplorerProcess)
        {
        }

        internal LocalSmbProbe(LocalConfigStore configStore, Func<TrustedEndpoint?>? activeEndpoint,
            Func<string, bool> startExplorer)
        {
            _configStore = configStore;
            _activeEndpoint = activeEndpoint;
            _startExplorer = startExplorer;
        }

        /// <summary>
        /// Opens or reveals a verified target. Never falls back to another root or to the share root;
        /// existence is checked within the probe budget and a timeout returns <see cref="SmbOpenResult.SmbUnreachable"/>.
        /// </summary>
        public async Task<SmbOpenResult> OpenVerifiedAsync(VerifiedSmbTarget target, SmbOpenMode mode, CancellationToken ct)
        {
            // Explorer runs whatever it opens: recheck the print-file rules right before handing it the path.
            if (CanonicalFileUnderRoot(target.Root, target.RelativePath.Replace('/', '\\')) is null)
            {
                return SmbOpenResult.InvalidPath;
            }
            string file = target.FullPath;
            string? parent = Path.GetDirectoryName(file);
            bool parentUnderRoot = parent is not null &&
                parent.StartsWith(target.Root + "\\", StringComparison.OrdinalIgnoreCase);
            int state = 0; // 1 file exists, 2 only a parent below the root exists
            bool? finished = await ProbeWithinBudgetAsync(_ =>
            {
                state = File.Exists(file) ? 1 : parentUnderRoot && Directory.Exists(parent) ? 2 : 0;
                return Task.FromResult(true);
            }, ProbeBudget, ct);
            if (finished != true)
            {
                return SmbOpenResult.SmbUnreachable;
            }

            string? args = state == 1
                ? (mode == SmbOpenMode.Open ? $"\"{file}\"" : $"/select,\"{file}\"")
                : state == 2 && mode == SmbOpenMode.Reveal ? $"\"{parent}\"" : null;
            if (args is null)
            {
                return SmbOpenResult.FileMissing;
            }

            try
            {
                return _startExplorer(args) ? SmbOpenResult.Opened : SmbOpenResult.SmbUnreachable;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                _configStore.LogWarning("OpenVerifiedAsync could not start Explorer.");
                return SmbOpenResult.SmbUnreachable;
            }
        }

        public string? BuildUncPath(string? relPath) =>
            BuildUncPathUnderRoot(_configStore.LoadConfig().WorkshopUncRoot, relPath);

        public static string? BuildUncPathUnderRoot(string? rootUnc, string? relPath)
        {
            if (string.IsNullOrWhiteSpace(rootUnc) || string.IsNullOrWhiteSpace(relPath))
            {
                return null;
            }
            string root = rootUnc!.Trim().TrimEnd('\\');
            return root.StartsWith(@"\\", StringComparison.Ordinal)
                ? CanonicalFileUnderRoot(root, relPath!.Trim().Normalize().Replace('/', '\\'))
                : null;
        }

        /// <summary>Returns true for rsync temp files, Office lock files, or NAS system segments.</summary>
        public static bool IsIgnoredRsyncTempName(string? pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName))
            {
                return true;
            }

            string[] segments = pathOrName!.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                return true;
            }

            foreach (string rawSegment in segments)
            {
                string seg = rawSegment.Trim();
                if (seg.Length == 0 ||
                    seg.StartsWith(".", StringComparison.Ordinal) ||
                    seg.StartsWith("~$", StringComparison.Ordinal) ||
                    seg.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    seg.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                    seg.EndsWith(".rsync-tmp", StringComparison.OrdinalIgnoreCase) ||
                    IgnoredSystemSegments.Contains(seg))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Checks whether <paramref name="relPath"/> exists under <paramref name="rootUnc"/> within the probe budget.</summary>
        public async Task<LocalSmbCheckResult> ProbeFileUnderRootAsync(
            string? rootUnc, string? relPath, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (BuildUncPathUnderRoot(rootUnc, relPath) is not string fullPath)
            {
                return LocalSmbCheckResult.InvalidPath;
            }

            TimeSpan effectiveBudget = timeout.HasValue && timeout.Value < ProbeBudget ? timeout.Value : ProbeBudget;
            bool? exists = await ProbeWithinBudgetAsync(_ => Task.FromResult(File.Exists(fullPath)), effectiveBudget, ct)
                .ConfigureAwait(false);
            if (!exists.HasValue)
            {
                return LocalSmbCheckResult.TimedOut;
            }

            return exists.Value ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing;
        }

        /// <summary>root\relative after Path.GetFullPath when the relative part passes the file rules and stays canonical under root; else null.</summary>
        internal static string? CanonicalFileUnderRoot(string root, string relative)
        {
            if (!DropzonePathResolver.IsAllowedRelativeFile(relative.Split('\\')))
            {
                return null;
            }
            try
            {
                // GetFullPath folds dot segments, trailing dots and spaces: any difference means the input was not canonical.
                string full = Path.GetFullPath(root + "\\" + relative);
                return string.Equals(full, Path.GetFullPath(root).TrimEnd('\\') + "\\" + relative, StringComparison.Ordinal)
                    ? full
                    : null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                ex is PathTooLongException || ex is SecurityException)
            {
                return null;
            }
        }

        public async Task<SmbDiscoveryResult> DiscoverSharesAsync(TrustedEndpoint? endpoint, CancellationToken ct = default)
        {
            bool office = endpoint?.Origin.Host == "10.0.0.10";
            bool workshop = endpoint?.Origin.Host == "192.168.1.10";
            if (!office && !workshop)
            {
                return new SmbDiscoveryResult();
            }

            if (workshop)
            {
                return new SmbDiscoveryResult(workshopUncRoot: await VerifyShareAsync(
                    ReadApprovedShare(endpoint!, WorkshopProductionValue, "SanXuat"), ct));
            }

            Task<string?> dropzone = VerifyShareAsync(ReadApprovedShare(endpoint!, OfficeDropzoneValue, "XuatFile"), ct);
            Task<string?> production = VerifyShareAsync(ReadApprovedShare(endpoint!, OfficeProductionValue, "SanXuat"), ct);
            return new SmbDiscoveryResult(officeDropzoneUncRoot: await dropzone, officeSanXuatUncRoot: await production);
        }

        // GPO value names under HKLM\SOFTWARE\Policies\PrintWork\SmbShares\<deployment-id>.
        internal const string OfficeDropzoneValue = "OfficeDropzone";
        internal const string OfficeProductionValue = "OfficeProduction";
        internal const string WorkshopProductionValue = "WorkshopProduction";

        /// <summary>GPO-approved share roots of every deployment these endpoints serve.</summary>
        public static IReadOnlyCollection<string> ApprovedShareRoots(IEnumerable<TrustedEndpoint> endpoints) => endpoints
            .Where(e => e.ExpectedDeploymentId != Guid.Empty)
            .GroupBy(e => e.ExpectedDeploymentId)
            .Select(g => g.First())
            .SelectMany(e => new[]
            {
                ReadApprovedShare(e, OfficeDropzoneValue, "XuatFile"),
                ReadApprovedShare(e, OfficeProductionValue, "SanXuat"),
                ReadApprovedShare(e, WorkshopProductionValue, "SanXuat"),
            })
            .OfType<string>()
            .ToList();

        private static async Task<string?> VerifyShareAsync(string? unc, CancellationToken ct)
        {
            if (unc is null)
            {
                return null;
            }

            bool? verified = await ProbeWithinBudgetAsync(async token =>
            {
                string host = unc.Split('\\')[2];
                using var tcp = new TcpClient();
                using (token.Register(() => tcp.Dispose()))
                {
                    await tcp.ConnectAsync(host, 445);
                }

                token.ThrowIfCancellationRequested();
                return Directory.Exists(unc);
            }, ProbeBudget, ct);
            return verified == true ? unc : null;
        }

        public async Task<IReadOnlyCollection<string>> FindReadyWorkshopFilesAsync(
            IReadOnlyCollection<string> relativePaths, CancellationToken ct)
        {
            TrustedEndpoint? endpoint = _activeEndpoint?.Invoke();
            string? unc = endpoint?.Origin.Host == "192.168.1.10"
                ? ReadApprovedShare(endpoint, WorkshopProductionValue, "SanXuat")
                : null;
            if (unc is null || relativePaths.Count == 0)
            {
                return Array.Empty<string>();
            }

            var ready = new List<string>();
            bool? finished = await ProbeWithinBudgetAsync(async token =>
            {
                using var tcp = new TcpClient();
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
                connect.CancelAfter(TimeSpan.FromMilliseconds(250));
                using (connect.Token.Register(tcp.Dispose))
                {
                    await tcp.ConnectAsync(unc.Split('\\')[2], 445);
                }
                foreach (string relativePath in relativePaths)
                {
                    token.ThrowIfCancellationRequested();
                    string? path = BuildUncPathUnderRoot(unc, relativePath);
                    if (path is not null && File.Exists(path))
                    {
                        ready.Add(relativePath);
                    }
                }
                return true;
            }, TimeSpan.FromMilliseconds(500), ct);
            return finished == true ? ready : (IReadOnlyCollection<string>)Array.Empty<string>();
        }

        public async Task<LocalSmbCheckResult> CheckFileExistsAsync(
            string? relPath, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            if (BuildUncPath(relPath) is null)
            {
                return LocalSmbCheckResult.InvalidPath;
            }

            TrustedEndpoint? endpoint = _activeEndpoint?.Invoke();
            string? unc = endpoint?.Origin.Host == "192.168.1.10"
                ? ReadApprovedShare(endpoint, WorkshopProductionValue, "SanXuat")
                : null;
            if (unc is null)
            {
                return LocalSmbCheckResult.Unverified;
            }

            return await ProbeFileUnderRootAsync(unc, relPath, timeout, ct).ConfigureAwait(false);
        }

        private static async Task<bool?> ProbeWithinBudgetAsync(
            Func<CancellationToken, Task<bool>> probe, TimeSpan budget, CancellationToken ct)
        {
            if (budget <= TimeSpan.Zero)
            {
                return null;
            }

            var deadline = Stopwatch.StartNew();
            if (!await ProbeSemaphore.WaitAsync(budget, ct))
            {
                return null;
            }

            TimeSpan remaining = budget - deadline.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                ProbeSemaphore.Release();
                return null;
            }

            var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task<bool> running = Task.Run(async () =>
            {
                try
                {
                    return await probe(timeout.Token);
                }
                catch (Exception ex) when (ex is SocketException || ex is IOException ||
                    ex is ObjectDisposedException || ex is OperationCanceledException)
                {
                    return false;
                }
                finally
                {
                    ProbeSemaphore.Release();
                }
            });
            try
            {
                Task completed = await Task.WhenAny(running, Task.Delay(remaining, ct));
                if (completed == running)
                {
                    return await running;
                }

                timeout.Cancel();
                ct.ThrowIfCancellationRequested();
                return null;
            }
            finally
            {
                // An OS file probe can remain blocked after timeout.
                if (running.IsCompleted)
                {
                    timeout.Dispose();
                }
                else
                {
                    _ = running.ContinueWith(task =>
                    {
                        _ = task.Exception;
                        timeout.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }

        private static string? ReadApprovedShare(TrustedEndpoint endpoint, string value, string share)
        {
            const string policyPath = @"SOFTWARE\Policies\PrintWork\SmbShares";
            const string hardenedPath = @"SOFTWARE\Policies\Microsoft\Windows\NetworkProvider\HardenedPaths";
            try
            {
                using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using RegistryKey? policy = machine.OpenSubKey(policyPath + "\\" + endpoint.ExpectedDeploymentId.ToString("D"));
                using RegistryKey? hardening = machine.OpenSubKey(hardenedPath);
                if (policy is null || hardening is null || !HasTrustedWriteAcl(policy) || !HasTrustedWriteAcl(hardening))
                {
                    return null;
                }

                // The Windows 7 image needs the UNC hardening update before registry settings take effect.
                if (Environment.OSVersion.Version.Major == 6 && Environment.OSVersion.Version.Minor <= 1 &&
                    !(policy.GetValue("Win7HardenedUncReady") is int ready && ready == 1))
                {
                    return null;
                }

                return ValidateHardenedShare(policy.GetValue(value) as string, share, root => hardening.GetValue(root) as string);
            }
            catch (Exception ex) when (ex is IOException || ex is SecurityException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Accepts a GPO share only as a DNS-named \\host\share root with mutual auth and integrity hardening.</summary>
        internal static string? ValidateHardenedShare(string? configured, string expectedShare, Func<string, string?> hardenedRule)
        {
            if (configured is null || !TryGetHardenedShare(configured, expectedShare, out string root) ||
                hardenedRule(root) is not string security)
            {
                return null;
            }

            string[] rules = security.Split(',').Select(part => part.Trim()).ToArray();
            bool authenticated = rules.Count(rule => rule.StartsWith("RequireMutualAuthentication=", StringComparison.OrdinalIgnoreCase)) == 1 &&
                rules.Contains("RequireMutualAuthentication=1", StringComparer.OrdinalIgnoreCase);
            bool signed = rules.Count(rule => rule.StartsWith("RequireIntegrity=", StringComparison.OrdinalIgnoreCase)) == 1 &&
                rules.Contains("RequireIntegrity=1", StringComparer.OrdinalIgnoreCase);
            return authenticated && signed ? root : null;
        }

        private static bool TryGetHardenedShare(string configured, string expectedShare, out string root)
        {
            root = configured.Trim().TrimEnd('\\');
            string[] fields = root.Split('\\');
            return fields.Length == 4 && fields[0].Length == 0 && fields[1].Length == 0 &&
                Uri.CheckHostName(fields[2]) == UriHostNameType.Dns && fields[2].Contains(".") &&
                fields[2].All(ch => (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') ||
                    (ch >= '0' && ch <= '9') || ch == '-' || ch == '.') &&
                string.Equals(fields[3], expectedShare, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasTrustedWriteAcl(RegistryKey key)
        {
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            RegistrySecurity access = key.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            IdentityReference owner = access.GetOwner(typeof(SecurityIdentifier));
            if (!administrators.Equals(owner) && !system.Equals(owner))
            {
                return false;
            }

            const RegistryRights writes = RegistryRights.SetValue | RegistryRights.CreateSubKey |
                RegistryRights.Delete | RegistryRights.ChangePermissions | RegistryRights.TakeOwnership;
            return access.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<RegistryAccessRule>().All(rule =>
                rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                (rule.RegistryRights & writes) == 0 || administrators.Equals(rule.IdentityReference) || system.Equals(rule.IdentityReference));
        }

        public bool OpenInExplorer(string? relPath)
        {
            return LaunchExplorer(BuildUncPath(relPath));
        }

        public async Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default)
        {
            string? uncPath = BuildUncPath(relPath);
            if (uncPath is null)
            {
                return false;
            }

            try
            {
                string? resolvedArgs = await Task.Run(() =>
                {
                    if (File.Exists(uncPath))
                    {
                        return $"/select,\"{uncPath}\"";
                    }
                    string? parent = Path.GetDirectoryName(uncPath);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    {
                        return $"\"{parent}\"";
                    }
                    string root = _configStore.LoadConfig().WorkshopUncRoot.Trim().TrimEnd('\\');
                    if (root.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(root))
                    {
                        return $"\"{root}\"";
                    }
                    return null;
                }, ct);

                if (string.IsNullOrEmpty(resolvedArgs))
                {
                    return false;
                }

                return StartExplorerProcess(resolvedArgs!);
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"OpenInExplorerAsync failed: {ex.Message}");
                return false;
            }
        }

        private bool LaunchExplorer(string? uncPath)
        {
            if (uncPath is null)
            {
                return false;
            }
            try
            {
                string? targetDir = Path.GetDirectoryName(uncPath);
                string args = File.Exists(uncPath)
                    ? $"/select,\"{uncPath}\""
                    : (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir)
                        ? $"\"{targetDir}\""
                        : string.Empty);
                if (string.IsNullOrEmpty(args))
                {
                    return false;
                }
                return StartExplorerProcess(args);
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"OpenInExplorer failed: {ex.Message}");
                return false;
            }
        }

        private static bool StartExplorerProcess(string args)
        {
            string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string explorerExe = Path.Combine(windir, "explorer.exe");
            Process.Start(new ProcessStartInfo(explorerExe, args) { UseShellExecute = false });
            return true;
        }
    }
}
