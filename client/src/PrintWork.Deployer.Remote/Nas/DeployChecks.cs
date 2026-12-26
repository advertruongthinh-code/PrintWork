using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Parsing;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// The read-only checks of a deployment. Nothing business related changes; the only writes are the hidden probe folder in XuatFile
    /// (removed again at once) and the throwaway container of the permission probe.
    /// </summary>
    public sealed class DeployChecks : IDeployChecks
    {
        private const string ProbeFolderPrefix = ".pw-probe-src-";
        private const string ContainerVolumeRoot = "/mnt/volume1";
        private const string DirectoryServerPackage = "/var/packages/DirectoryServerForWindowsDomain";
        private const string TailscalePackage = "/var/packages/Tailscale";
        private const string WorkshopShare = "SanXuat";

        private static readonly string[] ContainerManagerPackages = { "/var/packages/ContainerManager", "/var/packages/Docker" };

        private readonly ISshSession _ssh;
        private readonly ISshSession? _workshop;
        private readonly RemoteCapabilities _caps;
        private readonly NasLayout _layout;
        private readonly DeployOperationsOptions _opts;
        private readonly DockerCommands _docker;
        private readonly AdCommands _ad;
        private readonly AclCommands _acl;
        private readonly NasShell _shell;

        /// <summary>The workshop session is null when the DS918+ cannot be reached over SSH (jump off); P10 then says it was not checked.</summary>
        public DeployChecks(ISshSession ssh, ISshSession? workshop, RemoteCapabilities caps, NasLayout layout, DeployOperationsOptions options)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _workshop = workshop;
            _caps = caps ?? throw new ArgumentNullException(nameof(caps));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _opts = options ?? throw new ArgumentNullException(nameof(options));
            _docker = new DockerCommands(caps);
            _ad = new AdCommands(caps);
            _acl = new AclCommands(caps);
            _shell = new NasShell(ssh, layout, caps);
        }

        public async Task<CheckReport> PreflightAsync(DeployRequest request, CancellationToken ct)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var errors = new List<string>();
            var warnings = new List<string>();

            if (request.Mode == DeployMode.Upgrade && _opts.RoleMappingJson is not null)
            {
                errors.Add("role-mapping.json cannot be provided in Upgrade mode");
                return new CheckReport(errors, warnings);
            }

            CommandResult hello = await _ssh.RunAsync(new RemoteCommand("true"), ct).ConfigureAwait(false);
            if (!hello.Succeeded)
            {
                errors.Add("the NAS did not run a plain command over SSH (exit " + Code(hello) + ")");
                return new CheckReport(errors, warnings);
            }

            // Thrown, not listed: the owner only sees the text of the error code. P5 reads the value again to keep it.
            await _shell.ReadAutoCloseAsync(ct).ConfigureAwait(false);

            try
            {
                await CheckPackagesAsync(errors, warnings, ct).ConfigureAwait(false);
                await CheckFoldersAsync(errors, warnings, ct).ConfigureAwait(false);
                await CheckRoleMappingAsync(request.Mode, errors, warnings, ct).ConfigureAwait(false);
            }
            catch (DeployerException ex)
            {
                // A setting that cannot even be turned into a safe path is a finding, not a crash.
                errors.Add(ex.Message);
            }

            return new CheckReport(errors, warnings);
        }

        public Task<CheckReport> ProbePermissionsAsync(DeployRequest request, CancellationToken ct)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            return ProbePermissionsAsync(request.TargetVersion, requireComplete: false, ct);
        }

        public async Task<CheckReport> ProbePermissionsAsync(string version, bool requireComplete, CancellationToken ct)
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            EnvSettings env = _opts.Env;
            string root = env.NasVolumeRoot;
            if (!IsUnder(root, env.XuatFileHostDir) || !IsUnder(root, env.SanXuatHostDir))
            {
                errors.Add("XuatFile and SanXuat must both be inside " + root + " so that one mount reaches them");
                return new CheckReport(errors, warnings);
            }

            string probeDir;
            try
            {
                probeDir = Arg.AbsolutePath(env.XuatFileHostDir + "/" + ProbeFolderPrefix + Guid.NewGuid().ToString("N"), "probe folder");
            }
            catch (DeployerException ex)
            {
                errors.Add(ex.Message);
                return new CheckReport(errors, warnings);
            }

            // Set before the call: a cancelled or half-finished creation may already have left the folder, and it is then removed too.
            bool attempted = true;
            try
            {
                bool made = await MakeProbeSourceAsync(probeDir, ct).ConfigureAwait(false);
                if (requireComplete && !made)
                {
                    errors.Add("the permission probe could not prepare an isolated source");
                    return new CheckReport(errors, warnings);
                }
                string? source = made ? probeDir + "/src" : await FirstReadableFileAsync(env.XuatFileHostDir, ct).ConfigureAwait(false);
                if (source is null)
                {
                    warnings.Add("the permission probe did not run: XuatFile holds no file it can use as a source, so reading XuatFile and FICLONE were not tested");
                }
                else
                {
                    if (!made)
                    {
                        warnings.Add("the probe could not create its own source file in XuatFile; an existing file was used, so the right to create there was not tested");
                    }

                    await RunProbeAsync(version, source, made, requireComplete, errors, warnings, ct).ConfigureAwait(false);
                }
            }
            catch (DeployerException ex)
            {
                errors.Add(ex.Message);
            }
            finally
            {
                if (attempted && !await TryRemoveProbeFolderAsync(probeDir).ConfigureAwait(false))
                {
                    warnings.Add("the hidden folder " + probeDir + " could not be removed; delete it by hand");
                }
            }

            return new CheckReport(errors, warnings);
        }

        public async Task<CheckReport> CheckWorkshopNasAsync(DeployRequest request, CancellationToken ct)
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            await CheckTailscalePeerAsync(warnings, ct).ConfigureAwait(false);

            if (_workshop is null)
            {
                string configured = _opts.Env.WorkshopProxyTailscaleIp.Trim();
                if (System.Net.IPAddress.TryParse(configured, out System.Net.IPAddress? ip) &&
                    ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                    ip.ToString() == configured && ip.GetAddressBytes()[0] == 100 &&
                    ip.GetAddressBytes()[1] >= 64 && ip.GetAddressBytes()[1] <= 127)
                {
                    const string connect = "command -v nc >/dev/null 2>&1 || exit 3; nc -z -w 3 \"$1\" 445 >/dev/null 2>&1";
                    CommandResult smb = await _ssh.RunAsync(new RemoteCommand("sh", new[] { "-c", connect, "sh", configured }), ct)
                        .ConfigureAwait(false);
                    warnings.Add(smb.Succeeded ? "DS918+ SMB port is reachable from the DS923+; the share and ACL remain unverified" :
                        "DS918+ was not checked over SSH and SMB reachability from the DS923+ could not be confirmed");
                }
                else
                {
                    warnings.Add("the DS918+ was not checked: there is no SSH session or usable Tailscale address");
                }
                return new CheckReport(errors, warnings);
            }

            // The folder must exist (exit 3 is a clear "absent"); the share definition is read only as a second opinion, because a failed
            // synoshare call (sudo refused, tool missing) says nothing about whether the share exists. The file service is a DSM setting this tool never changes.
            CommandResult folder = await _workshop.RunAsync(Sh("[ -d \"$1\" ] && exit 0; exit 3", Arg.AbsolutePath(_opts.Env.SanXuatHostDir, "SanXuat folder")), ct).ConfigureAwait(false);
            if (folder.ExitCode == 3)
            {
                errors.Add("the shared folder " + WorkshopShare + " is not defined on the DS918+ (" + _opts.Env.SanXuatHostDir + " does not exist)");
            }
            else if (folder.ExitCode != 0)
            {
                warnings.Add("the folder " + _opts.Env.SanXuatHostDir + " could not be checked on the DS918+ (exit " + Code(folder) + ")");
            }

            CommandResult share = await _workshop.RunAsync(_acl.GetShare(WorkshopShare), ct).ConfigureAwait(false);
            if (!share.Succeeded)
            {
                warnings.Add("the definition of the shared folder " + WorkshopShare + " could not be read on the DS918+ (exit " + Code(share) + ")");
            }

            CommandResult acl = await _workshop.RunAsync(_acl.GetAcl(_opts.Env.SanXuatHostDir), ct).ConfigureAwait(false);
            if (!acl.Succeeded)
            {
                warnings.Add("the ACL of " + _opts.Env.SanXuatHostDir + " on the DS918+ could not be read (exit " + Code(acl) + ")");
            }
            else
            {
                IReadOnlyList<SynoAclLine> lines = SynoAclParser.Parse(acl.Stdout);
                if (lines.Count == 0)
                {
                    warnings.Add("the ACL of " + _opts.Env.SanXuatHostDir + " on the DS918+ has no entries");
                }
                else if (!lines.Any(l => l.Effect == AclEffect.Allow && (l.ToRights() & PermissionRights.Read) != PermissionRights.None))
                {
                    warnings.Add("no ACL entry on the DS918+ gives read access to " + _opts.Env.SanXuatHostDir + "; workshop staff may not open files");
                }
            }

            return new CheckReport(errors, warnings);
        }

        // ---- P1 ------------------------------------------------------------------------------------------

        private async Task CheckPackagesAsync(List<string> errors, List<string> warnings, CancellationToken ct)
        {
            bool? manager = false;
            foreach (string package in ContainerManagerPackages)
            {
                manager = await DirectoryExistsAsync(package, ct).ConfigureAwait(false);
                if (manager != false)
                {
                    break;
                }
            }

            Judge(manager, "Container Manager", true, errors, warnings);
            Judge(await DirectoryExistsAsync(DirectoryServerPackage, ct).ConfigureAwait(false), "Synology Directory Server", true, errors, warnings);

            // Only the workshop link needs Tailscale, so a missing package warns and does not block.
            Judge(await DirectoryExistsAsync(TailscalePackage, ct).ConfigureAwait(false), "Tailscale", false, errors, warnings);
        }

        private async Task CheckFoldersAsync(List<string> errors, List<string> warnings, CancellationToken ct)
        {
            EnvSettings env = _opts.Env;
            if (!IsUnder(env.NasVolumeRoot, env.XuatFileHostDir) || !IsUnder(env.NasVolumeRoot, env.SanXuatHostDir))
            {
                errors.Add("XuatFile and SanXuat must both be inside " + env.NasVolumeRoot);
                return;
            }

            Judge(await DirectoryExistsAsync(env.XuatFileHostDir, ct).ConfigureAwait(false), "the folder " + env.XuatFileHostDir, true, errors, warnings);
            Judge(await DirectoryExistsAsync(env.SanXuatHostDir, ct).ConfigureAwait(false), "the folder " + env.SanXuatHostDir, true, errors, warnings);
        }

        private async Task CheckRoleMappingAsync(DeployMode mode, List<string> errors, List<string> warnings, CancellationToken ct)
        {
            // In Upgrade mode the active role-mapping.json on the NAS is always the source of truth.
            string? json = mode == DeployMode.Upgrade ? null : _opts.RoleMappingJson;
            if (string.IsNullOrWhiteSpace(json))
            {
                json = await _shell.ReadTextAsync(_layout.RoleMappingFile, 1024 * 1024, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            RoleMappingFile mapping;
            try
            {
                mapping = RoleMappingFile.Parse(json!);
            }
            catch (DeployerException ex)
            {
                errors.Add("the role mapping is not valid: " + ex.Message);
                return;
            }

            Dictionary<string, string>? known = await ReadDirectorySidsAsync(warnings, ct).ConfigureAwait(false);
            if (known is null)
            {
                return;
            }

            RoleMappingReport report = new RoleMappingValidator().Analyze(mapping, Array.Empty<DirectoryUser>(), known);
            foreach (RoleMappingIssue issue in report.Issues)
            {
                string text = (issue.Subject.Length == 0 ? string.Empty : issue.Subject + ": ") + issue.Detail;
                (issue.IsError ? errors : warnings).Add(text);
            }
        }

        // null when the directory could not be read: the SIDs are then unchecked, which is a warning and never a block.
        private async Task<Dictionary<string, string>?> ReadDirectorySidsAsync(List<string> warnings, CancellationToken ct)
        {
            var known = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (RemoteCommand command in new[] { _ad.ListGroups(), _ad.ListUsers() })
            {
                CommandResult r = await _ssh.RunAsync(command, ct).ConfigureAwait(false);
                if (!r.Succeeded)
                {
                    warnings.Add("the directory could not be read (exit " + Code(r) + "), so the SIDs of the role mapping were not checked");
                    return null;
                }

                try
                {
                    foreach (LdifEntry entry in LdifParser.Parse(r.Stdout))
                    {
                        foreach (string sid in entry.Sids("objectSid"))
                        {
                            known[sid] = entry.First("sAMAccountName") ?? entry.Dn;
                        }
                    }
                }
                catch (DeployerException ex)
                {
                    warnings.Add("the directory answer could not be read (" + ex.Message + "), so the SIDs of the role mapping were not checked");
                    return null;
                }
            }

            return known;
        }

        // ---- P4 probe ------------------------------------------------------------------------------------

        private async Task RunProbeAsync(string version, string source, bool ownSource, bool requireComplete,
            List<string> errors, List<string> warnings, CancellationToken ct)
        {
            EnvSettings env = _opts.Env;
            var mounts = new List<DockerMount> { new DockerMount(env.NasVolumeRoot, ContainerVolumeRoot, false) };
            mounts.AddRange(_layout.DataMounts);
            string token = Guid.NewGuid().ToString("N").Substring(0, 16);
            var spec = new ProbeSpec(InContainer(source), InContainer(env.SanXuatHostDir), "/data", token, InContainer(env.XuatFileHostDir));
            RemoteCommand run = _docker.Run(DeployOperations.ServerImage(version), env.PrintworkUid, env.PrintworkGid, mounts, "sh", "-c", ProbeScript.Build(spec));
            CommandResult r = await _ssh.RunAsync(run, ct).ConfigureAwait(false);

            ProbeOutcome outcome = ProbeScript.Parse(r.Stdout);
            IReadOnlyDictionary<PermissionFolder, PermissionRights> rights = outcome.ToRights();
            if (!r.Succeeded || (rights.Count == 0 && outcome.FiClone is null))
            {
                errors.Add("the probe container did not run (exit " + Code(r) + "); the image or the folder mounts may be wrong");
                return;
            }

            if (requireComplete && (outcome.XuatFileRead != true || outcome.SanXuatWrite != true || outcome.FiClone != true ||
                outcome.DataWrite != true || outcome.DataRead != true))
            {
                errors.Add("the server account did not pass all required read, write and clone checks");
                return;
            }

            PermissionReport report = PermissionEvaluator.Diagnose(
                PermissionStandard.Default, _ => null, _ => new FolderAccessControl(null, Array.Empty<AclEntry>()), rights);
            bool cloneIsTheCause = outcome.FiClone == false && outcome.SanXuatWrite == true;
            foreach (PermissionFinding f in report.Findings)
            {
                // Reading SanXuat is only proven by the clone, so a failed clone is reported once, as the clone, not again as a missing right.
                if (cloneIsTheCause && f.Cell.Folder == PermissionFolder.SanXuat && f.Kind == FindingKind.MissingRights && (f.Cell.Expected & ~f.Actual) == PermissionRights.Read)
                {
                    continue;
                }

                string text = "the server account on " + f.Cell.Folder + ": " + (f.Kind == FindingKind.MissingRights ? "missing " + Missing(f) : "more rights than the standard");

                // A borrowed source file may be unreadable for a reason of its own, so that alone must not block.
                bool blocks = f.Severity == FindingSeverity.Error && (ownSource || f.Cell.Folder != PermissionFolder.XuatFile);
                (blocks ? errors : warnings).Add(text);
            }

            foreach (PermissionFolder folder in report.UntestedFolders.Distinct())
            {
                warnings.Add("the probe did not test " + folder);
            }

            if (cloneIsTheCause)
            {
                errors.Add("FICLONE failed from XuatFile to SanXuat: both folders must be on the same Btrfs volume");
            }
        }

        private static string Missing(PermissionFinding f) => (f.Cell.Expected & ~f.Actual).ToString().ToLowerInvariant();

        private async Task<bool> MakeProbeSourceAsync(string probeDir, CancellationToken ct)
        {
            const string script = "case \"$1\" in */" + ProbeFolderPrefix + "*) ;; *) exit 4;; esac; mkdir -m 0755 \"$1\" && [ ! -L \"$1\" ] && head -c 8192 /dev/zero > \"$1/src\" && chmod 0644 \"$1/src\"";
            CommandResult r = await _ssh.RunAsync(Sh(script, probeDir), ct).ConfigureAwait(false);
            return r.Succeeded;
        }

        private async Task<bool> TryRemoveProbeFolderAsync(string probeDir)
        {
            const string script = "case \"$1\" in */" + ProbeFolderPrefix + "*) ;; *) exit 4;; esac; [ ! -L \"$1\" ] || exit 4; [ -d \"$1\" ] || exit 0; rm -f \"$1/src\" && rmdir \"$1\"";
            try
            {
                CommandResult r = await _ssh.RunAsync(Sh(script, probeDir), CancellationToken.None).ConfigureAwait(false);
                return r.Succeeded;
            }
            catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                // Cleanup must never hide the real outcome; the caller turns false into a warning.
                return false;
            }
        }

        private async Task<string?> FirstReadableFileAsync(string folder, CancellationToken ct)
        {
            const string script = "for f in \"$1\"/*; do case \"$f\" in *[!A-Za-z0-9._@/-]*) continue;; esac; if [ -f \"$f\" ] && [ ! -L \"$f\" ] && [ -r \"$f\" ] && [ \"$(wc -c < \"$f\")\" -le 1048576 ]; then printf '%s\\n' \"$f\"; exit 0; fi; done; exit 3";
            CommandResult r = await _ssh.RunAsync(Sh(script, Arg.AbsolutePath(folder, "XuatFile folder")), ct).ConfigureAwait(false);
            string path = r.Succeeded ? r.Stdout.Trim() : string.Empty;
            return path.Length > 0 && IsUnder(folder, path) ? path : null;
        }

        private string InContainer(string hostPath) => ContainerVolumeRoot + hostPath.Substring(_opts.Env.NasVolumeRoot.Length);

        // ---- P10 -----------------------------------------------------------------------------------------

        // Warnings only: the peer list format is a Tailscale detail, and a hidden peer must not block a deployment of the office server.
        private async Task CheckTailscalePeerAsync(List<string> warnings, CancellationToken ct)
        {
            string ip = _opts.Env.WorkshopProxyTailscaleIp;
            if (string.IsNullOrWhiteSpace(ip))
            {
                warnings.Add("no Tailscale address of the DS918+ is configured, so the peer was not checked");
                return;
            }

            CommandResult r = await _ssh.RunAsync(new RemoteCommand(_caps.TailscalePath, new[] { "status" }, null, _caps.ElevateSynoTools), ct).ConfigureAwait(false);
            if (!r.Succeeded)
            {
                warnings.Add("the Tailscale status could not be read on the DS923+ (exit " + Code(r) + ")");
                return;
            }

            // Columns are split on blanks: the address must be the whole first column, and "offline" a whole column after the name.
            string[]? columns = r.Stdout.Split('\n')
                .Select(l => l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(c => c.Length > 0 && string.Equals(c[0], ip.Trim(), StringComparison.Ordinal));
            if (columns is null)
            {
                warnings.Add("the DS918+ (" + ip.Trim() + ") is not listed as a Tailscale peer of the DS923+");
            }
            else if (columns.Skip(2).Any(c => string.Equals(c.TrimEnd(',', ';'), "offline", StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add("the Tailscale peer " + ip.Trim() + " of the DS918+ is offline");
            }
        }

        // ---- helpers -------------------------------------------------------------------------------------

        private RemoteCommand Sh(string script, string argument) => new RemoteCommand("sh", new[] { "-c", script, "sh", argument }, null, _caps.ElevateFiles);

        // true / false, or null when the answer was neither (the tool could not decide).
        private async Task<bool?> DirectoryExistsAsync(string path, CancellationToken ct)
        {
            CommandResult r = await _ssh.RunAsync(Sh("[ -d \"$1\" ] && exit 0; exit 3", Arg.AbsolutePath(path, "folder")), ct).ConfigureAwait(false);
            return r.ExitCode == 0 ? true : r.ExitCode == 3 ? false : (bool?)null;
        }

        private static void Judge(bool? found, string what, bool required, List<string> errors, List<string> warnings)
        {
            if (found == true)
            {
                return;
            }

            string text = found == false ? what + " was not found on the NAS" : what + " could not be checked on the NAS";
            if (required)
            {
                // Not being able to tell is not a pass for something the deployment cannot work without.
                errors.Add(text);
            }
            else
            {
                warnings.Add(text);
            }
        }

        private static bool IsUnder(string root, string path) =>
            !string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(path)
            && path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)
            && path.IndexOf("/../", StringComparison.Ordinal) < 0
            && !path.EndsWith("/..", StringComparison.Ordinal);

        private static string Code(CommandResult r) => r.ExitCode.ToString(CultureInfo.InvariantCulture);
    }
}
