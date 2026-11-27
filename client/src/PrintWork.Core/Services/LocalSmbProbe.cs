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

    public sealed class SmbDiscoveryResult
    {
        internal SmbDiscoveryResult(string? officeDropzoneUncRoot = null, string? workshopUncRoot = null)
        {
            OfficeDropzoneUncRoot = officeDropzoneUncRoot;
            WorkshopUncRoot = workshopUncRoot;
        }

        public string? OfficeDropzoneUncRoot { get; }
        public string? WorkshopUncRoot { get; }
    }

    public sealed class LocalSmbProbe : ILocalSmbProbe
    {
        private static readonly SemaphoreSlim ProbeSemaphore = new(2, 2);
        private static readonly TimeSpan ProbeBudget = TimeSpan.FromMilliseconds(1200);
        private readonly LocalConfigStore _configStore;
        private readonly Func<TrustedEndpoint?>? _activeEndpoint;

        public LocalSmbProbe(LocalConfigStore configStore, Func<TrustedEndpoint?>? activeEndpoint = null)
        {
            _configStore = configStore;
            _activeEndpoint = activeEndpoint;
        }

        public string? BuildUncPath(string? relPath)
        {
            if (string.IsNullOrWhiteSpace(relPath))
            {
                return null;
            }

            string trimmedRel = relPath!.Trim();
            if (trimmedRel.StartsWith("\\", StringComparison.Ordinal) ||
                trimmedRel.StartsWith("/", StringComparison.Ordinal) ||
                trimmedRel.Contains("..") ||
                trimmedRel.Contains(":") ||
                trimmedRel.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return null;
            }

            string normalized = trimmedRel.Normalize().Replace('/', '\\').TrimStart('\\');
            if (normalized.Length == 0)
            {
                return null;
            }

            string root = _configStore.LoadConfig().WorkshopUncRoot.Trim().TrimEnd('\\');
            if (string.IsNullOrEmpty(root) || !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }
            return $"{root}\\{normalized}";
        }

        public static string? BuildUncPathUnderRoot(string? rootUnc, string? relPath)
        {
            if (string.IsNullOrWhiteSpace(rootUnc) || string.IsNullOrWhiteSpace(relPath))
            {
                return null;
            }

            string trimmedRel = relPath!.Trim();
            if (trimmedRel.StartsWith("\\", StringComparison.Ordinal) ||
                trimmedRel.StartsWith("/", StringComparison.Ordinal) ||
                trimmedRel.Contains("..") ||
                trimmedRel.Contains(":") ||
                trimmedRel.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return null;
            }

            string normalized = trimmedRel.Normalize().Replace('/', '\\').TrimStart('\\');
            if (normalized.Length == 0)
            {
                return null;
            }

            string root = rootUnc!.Trim().TrimEnd('\\');
            if (string.IsNullOrEmpty(root) || !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }
            return $"{root}\\{normalized}";
        }

        public async Task<SmbDiscoveryResult> DiscoverSharesAsync(TrustedEndpoint? endpoint, CancellationToken ct = default)
        {
            bool office = endpoint?.Origin.Host == "10.0.0.10";
            bool workshop = endpoint?.Origin.Host == "192.168.1.10";
            if (!office && !workshop)
            {
                return new SmbDiscoveryResult();
            }

            string? unc = ReadApprovedShare(endpoint!, office);
            if (unc is null)
            {
                return new SmbDiscoveryResult();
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
            if (verified != true)
            {
                return new SmbDiscoveryResult();
            }

            return office ? new SmbDiscoveryResult(officeDropzoneUncRoot: unc) :
                new SmbDiscoveryResult(workshopUncRoot: unc);
        }

        public async Task<IReadOnlyCollection<string>> FindReadyWorkshopFilesAsync(
            IReadOnlyCollection<string> relativePaths, CancellationToken ct)
        {
            TrustedEndpoint? endpoint = _activeEndpoint?.Invoke();
            string? unc = endpoint?.Origin.Host == "192.168.1.10" ? ReadApprovedShare(endpoint, office: false) : null;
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
            string? unc = endpoint?.Origin.Host == "192.168.1.10" ? ReadApprovedShare(endpoint, office: false) : null;
            if (unc is null)
            {
                return LocalSmbCheckResult.Unverified;
            }

            string path = unc + "\\" + relPath!.Trim().Normalize().Replace('/', '\\');
            TimeSpan effectiveBudget = timeout.HasValue && timeout.Value < ProbeBudget ? timeout.Value : ProbeBudget;
            bool? exists = await ProbeWithinBudgetAsync(_ => Task.FromResult(File.Exists(path)), effectiveBudget, ct);
            if (!exists.HasValue)
            {
                return LocalSmbCheckResult.TimedOut;
            }

            return exists.Value ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing;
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

        private static string? ReadApprovedShare(TrustedEndpoint endpoint, bool office)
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

                string value = office ? "OfficeDropzone" : "WorkshopProduction";
                string share = office ? "XuatFile" : "SanXuat";
                if (!(policy.GetValue(value) is string configured) || !TryGetHardenedShare(configured, share, out string root))
                {
                    return null;
                }

                string? security = hardening.GetValue(root) as string;
                if (security is null)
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
            catch (Exception ex) when (ex is IOException || ex is SecurityException || ex is UnauthorizedAccessException)
            {
                return null;
            }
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
