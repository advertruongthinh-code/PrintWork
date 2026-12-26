using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Parsing;
using PrintWork.Deployer.Resources;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession
    {
        private const string ExistingEnvFields =
            "^(APP_VERSION|PRINTWORK_UID|PRINTWORK_GID|PUBLIC_LISTEN_ADDR|TAILSCALE_LISTEN_ADDR|TUNNEL_LISTEN_ADDR|" +
            "WORKSHOP_PROXY_TAILSCALE_IP|NAS_VOLUME_ROOT|PRINTWORK_HOME|XUATFILE_HOST_DIR|SANXUAT_HOST_DIR|" +
            "MIN_SUPPORTED_VERSION|DEPLOYMENT_ID|AD_REALM|AD_DC_HOST|AD_DC_IP|AD_BASE_DN|DS923_SMB_USERNAME|WORKSHOP_PROBE_USERNAME)=";
        private ModeDecision? _mode;
        private string? _currentManifestThreshold;
        private string? _currentEnvThreshold;
        private string? _connectedHome;
        private string? _connectedVolumeRoot;
        private string _directoryRealm = string.Empty;
        private string? _directoryNetbios;

        private async Task DiscoverTargetAsync(ISshSession ssh, string address, string hostname, string groupDn, CancellationToken ct)
        {
            var layout = Layout();
            var shell = new NasShell(ssh, layout, _caps);
            bool hasDb = await shell.ExistsAsync(layout.DatabaseFile, ct);
            var current = await ReadTargetEnvAsync(ssh, layout, ct);

            string? Get(string key) => current.TryGetValue(key, out string? value) && value.Length != 0 ? value : null;
            var priorMapping = new List<RoleMappingEntry>();
            string discoverFeedback = string.Empty;
            string? mappingJson = await shell.ReadTextAsync(layout.RoleMappingFile, 1024 * 1024, ct);
            if (!string.IsNullOrWhiteSpace(mappingJson))
            {
                try
                {
                    priorMapping.AddRange(RoleMappingFile.Parse(mappingJson!).Entries);
                }
                catch (DeployerException)
                {
                    discoverFeedback = LocExtension.Get("ExistingMappingInvalid");
                }
            }

            string? id = Get("DEPLOYMENT_ID");
            string? cfgVersion = Get("APP_VERSION");
            bool knownEnv = ValidInstalledEnv(current);
            ModeDecision mode = VersionPolicy.DecideMode(hasDb, knownEnv, false);
            await RequireOwnedStackAsync(ssh, layout, mode, ct);
            string? version = await ReadContainerVersionAsync(ssh, ct);
            string? clientManifest = await shell.ReadTextAsync(layout.ReleaseManifestFile, 128 * 1024, ct);
            string? publishedThreshold = null;
            if (clientManifest is not null)
            {
                try
                {
                    publishedThreshold = ManifestValue(clientManifest, "min_supported_version");
                }
                catch (DeployerException) when (Get("MIN_SUPPORTED_VERSION") is not null)
                {
                    // VersionPolicy will validate and use the existing environment threshold.
                }
            }

            string baseDn = string.Join(",", DirectoryDnParts(groupDn)
                .Where(part => part.StartsWith("DC=", StringComparison.OrdinalIgnoreCase)));
            string domain = string.Join(".", baseDn.Split(',').Where(part => part.Length > 3).Select(part => part.Substring(3)));
            if (domain.Length == 0)
            {
                throw new DeployerException(DeployerErrorCode.ConnectionFailed, "AD naming context was not found");
            }
            string? netbios = await ReadDirectoryNetbiosAsync(ssh, baseDn, ct);

            string domainController = hostname.IndexOf('.') > 0 ? hostname : hostname + "." + domain;
            IPAddress? dnsAddress = IPAddress.TryParse(address, out IPAddress? ip) ? ip :
                (await Dns.GetHostAddressesAsync(address)).FirstOrDefault(v => v.AddressFamily == AddressFamily.InterNetwork);
            ct.ThrowIfCancellationRequested();

            EnvSettings env = Advanced.Settings;
            if ((Get("PRINTWORK_HOME") ?? layout.Home) != layout.Home || (Get("NAS_VOLUME_ROOT") ?? layout.VolumeRoot) != layout.VolumeRoot)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "configured root or home differs from the chosen target");
            }

            env.AppVersion = cfgVersion ?? string.Empty;
            env.MinSupportedVersion = Get("MIN_SUPPORTED_VERSION") ?? string.Empty;
            env.DeploymentId = id ?? string.Empty;
            env.AdBaseDn = Get("AD_BASE_DN") ?? baseDn;
            env.AdRealm = Get("AD_REALM") ?? domain.ToUpperInvariant();
            env.AdDcHost = Get("AD_DC_HOST") ?? domainController;
            env.AdDcIp = Get("AD_DC_IP") ?? dnsAddress?.ToString() ?? env.AdDcIp;
            env.PrintworkUid = ParseId(Get("PRINTWORK_UID"), env.PrintworkUid);
            env.PrintworkGid = ParseId(Get("PRINTWORK_GID"), env.PrintworkGid);
            env.PublicListenAddr = Get("PUBLIC_LISTEN_ADDR") ?? env.PublicListenAddr;
            env.TailscaleListenAddr = Get("TAILSCALE_LISTEN_ADDR") ?? env.TailscaleListenAddr;
            env.TunnelListenAddr = Get("TUNNEL_LISTEN_ADDR") ?? env.TunnelListenAddr;
            env.WorkshopProxyTailscaleIp = Get("WORKSHOP_PROXY_TAILSCALE_IP") ?? env.WorkshopProxyTailscaleIp;
            env.XuatFileHostDir = Get("XUATFILE_HOST_DIR") ?? env.XuatFileHostDir;
            env.SanXuatHostDir = Get("SANXUAT_HOST_DIR") ?? env.SanXuatHostDir;
            env.Ds923SmbUsername = Get("DS923_SMB_USERNAME") ?? env.Ds923SmbUsername;
            env.WorkshopProbeUsername = Get("WORKSHOP_PROBE_USERNAME") ?? env.WorkshopProbeUsername;

            _connectedHome = layout.Home;
            _directoryRealm = domain;
            _directoryNetbios = netbios;
            _connectedVolumeRoot = layout.VolumeRoot;
            _installedVersion = version ?? cfgVersion;
            _currentManifestThreshold = publishedThreshold;
            _currentEnvThreshold = Get("MIN_SUPPORTED_VERSION");
            _mode = mode;
            Roles.SetMatrixConfirmed(HighRiskEnabled && mode.Mode == DeployMode.Upgrade &&
                await MatrixStore(ssh, layout).IsConfirmedAsync(PermissionStandard.Default, ct));
            Advanced.IsUpgrade = _mode.Mode == DeployMode.Upgrade;
            Roles.Entries.Clear();
            foreach (RoleMappingEntry entry in priorMapping)
            {
                Roles.Entries.Add(entry);
            }
            RolesFeedback = discoverFeedback;

            OnPropertyChanged(nameof(Advanced));
            OnPropertyChanged(nameof(DeploymentId));
        }

        private async Task<Dictionary<string, string>> ReadTargetEnvAsync(ISshSession ssh, NasLayout layout, CancellationToken ct)
        {
            var shell = new NasShell(ssh, layout, _caps);
            if (!await shell.ExistsAsync(layout.EnvFile, ct))
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            await RequireOrdinaryPathAsync(ssh, layout.EnvFile, "-f", ct);
            var grep = new RemoteCommand("grep", new[] { "-E", ExistingEnvFields, layout.EnvFile }, elevate: true);
            CommandResult result = await ssh.RunAsync(grep, ct);
            if (result.ExitCode == 1)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            if (!result.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "could not inspect installed metadata");
            }

            return ParseEnv(result.Stdout);
        }

        private async Task<string?> ReadDirectoryNetbiosAsync(ISshSession ssh, string baseDn, CancellationToken ct)
        {
            var ad = new AdCommands(_caps);
            CommandResult response = await ssh.RunAsync(ad.DomainCrossReference(baseDn), ct);
            if (!response.Succeeded)
            {
                return null;
            }

            try
            {
                string[] names = LdifParser.Parse(response.Stdout).SelectMany(entry => entry.Get("nETBIOSName"))
                    .Select(value => value.Text).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return names.Length == 1 && System.Text.RegularExpressions.Regex.IsMatch(names[0], @"\A[A-Za-z0-9][A-Za-z0-9-]{0,14}\z")
                    ? names[0] : null;
            }
            catch (DeployerException)
            {
                return null;
            }
        }

        private static bool ValidInstalledEnv(Dictionary<string, string> fields) =>
            fields.TryGetValue("DEPLOYMENT_ID", out string? id) &&
            System.Text.RegularExpressions.Regex.IsMatch(id, @"\A[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z") &&
            fields.TryGetValue("APP_VERSION", out string? version) && PrintWorkSemVer.TryParse(version, out _);

        private async Task<IReadOnlyDictionary<string, string>> RequireOwnedStackAsync(ISshSession ssh, NasLayout layout, ModeDecision mode, CancellationToken ct)
        {
            string[] stack = { "printwork-server", "printwork-thumbs", "printwork-cloudflared" };
            var list = new RemoteCommand(_caps.DockerPath, new[] { "ps", "-a", "--format", "{{.Names}}" }, elevate: _caps.ElevateDocker);
            string text = await RunTextAsync(ssh, list, ct);
            var names = new HashSet<string>(text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
            var owned = new Dictionary<string, string>(StringComparer.Ordinal);
            bool strangers = mode.Mode == DeployMode.Bootstrap && stack.Any(names.Contains) && !await IsBootstrapOpenAsync(ssh, layout, ct);
            foreach (string name in stack.Where(names.Contains))
            {
                if (strangers)
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "a PrintWork container already exists on the bootstrap target");
                }

                const string owner = "{{.Id}}|{{index .Config.Labels \"com.docker.compose.project.working_dir\"}}";
                var inspect = new RemoteCommand(_caps.DockerPath, new[] { "inspect", "--type", "container", "--format", owner, name }, elevate: _caps.ElevateDocker);
                string[] identity = (await RunTextAsync(ssh, inspect, ct)).Trim().Split('|');
                string expectedHome = layout.Home.TrimEnd('/');
                if (identity.Length != 2 ||
                    (identity[1] != expectedHome && identity[1] != expectedHome + "/deploy") ||
                    !System.Text.RegularExpressions.Regex.IsMatch(identity[0], @"\A[0-9a-f]{64}\z"))
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "an existing container belongs to a different Compose project");
                }

                if (name == "printwork-server")
                {
                    const string dataMount = "{{range .Mounts}}{{if eq .Destination \"/data\"}}{{.Source}}{{end}}{{end}}";
                    var mount = new RemoteCommand(_caps.DockerPath, new[] { "inspect", "--type", "container", "--format", dataMount, name }, elevate: _caps.ElevateDocker);
                    if (!string.Equals((await RunTextAsync(ssh, mount, ct)).Trim(), layout.DataDir, StringComparison.Ordinal))
                    {
                        throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the installed database mount does not match the selected target");
                    }
                }
                owned.Add(name, identity[0]);
            }

            return owned;
        }

        // The containers a first install left when it failed; the owner has to be able to connect to close that run.
        private async Task<bool> IsBootstrapOpenAsync(ISshSession ssh, NasLayout layout, CancellationToken ct)
        {
            try
            {
                return (await FindUnfinishedRunAsync(ssh, layout, ct))?.Mode == nameof(DeployMode.Bootstrap);
            }
            catch (DeployerException)
            {
                return false;
            }
        }

        private bool MatchesConnectedLayout(NasLayout layout) => layout.Home == _connectedHome && layout.VolumeRoot == _connectedVolumeRoot;

        private async Task<string?> ReadContainerVersionAsync(ISshSession ssh, CancellationToken ct)
        {
            CommandResult image = await ssh.RunAsync(new DockerCommands(_caps).ContainerImage(), ct);
            if (!image.Succeeded)
            {
                return null;
            }

            const string prefix = "printwork-server:";
            string value = image.Stdout.Trim();
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || !PrintWorkSemVer.TryParse(value.Substring(prefix.Length), out _))
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "the running image has an unexpected name or tag");
            }

            return value.Substring(prefix.Length);
        }

        private static Dictionary<string, string> ParseEnv(string text)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = line.IndexOf('=');
                if (equals <= 0 || values.ContainsKey(line.Substring(0, equals)))
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the current environment has ambiguous deployment values");
                }

                values.Add(line.Substring(0, equals), line.Substring(equals + 1).Trim());
            }

            return values;
        }

        private static int ParseId(string? text, int fallback) =>
            text is null ? fallback : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
                ? value : throw new DeployerException(DeployerErrorCode.ConfigInvalid, "invalid existing service identity");

        private async Task<EnvSettings> ReadInstalledServiceAsync(ISshSession ssh, NasLayout layout, CancellationToken ct)
        {
            Dictionary<string, string> installed = await ReadTargetEnvAsync(ssh, layout, ct);
            return InstalledService(installed);
        }

        private static EnvSettings InstalledService(Dictionary<string, string> installed)
        {
            if (!ValidInstalledEnv(installed) || !installed.TryGetValue("PRINTWORK_UID", out string? uid) ||
                !installed.TryGetValue("PRINTWORK_GID", out string? gid))
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the installed service identity could not be verified");
            }

            return new EnvSettings
            {
                DeploymentId = installed["DEPLOYMENT_ID"],
                AppVersion = installed["APP_VERSION"],
                PrintworkUid = ParseId(uid, 0),
                PrintworkGid = ParseId(gid, 0),
                PublicListenAddr = installed.TryGetValue("PUBLIC_LISTEN_ADDR", out string? listen) ? listen : "127.0.0.1:8080",
            };
        }

        private static string ManifestValue(string json, string key)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out JsonElement value) &&
                    value.ValueKind == JsonValueKind.String && PrintWorkSemVer.TryParse(value.GetString(), out PrintWorkSemVer? version) && version is not null)
                {
                    return version.Raw;
                }
            }
            catch (JsonException)
            {
                // A broken manifest has no trustworthy threshold or version.
            }

            throw new DeployerException(DeployerErrorCode.ManifestInvalid, "the update manifest has an invalid version");
        }
    }
}
