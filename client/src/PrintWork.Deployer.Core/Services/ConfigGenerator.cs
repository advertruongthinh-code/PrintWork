using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>One trusted endpoint to export for the client machines (office, workshop or external).</summary>
    public sealed class EndpointSpec
    {
        public EndpointSpec(string id, string label, string url)
        {
            Id = id;
            Label = label;
            Url = url;
        }

        public string Id { get; }

        public string Label { get; }

        public string Url { get; }
    }

    /// <summary>
    /// Generates .env, role-mapping.json, trusted-endpoints.json and krb5.conf. Every value is checked first, so a
    /// typo or an injected newline can never turn into another .env line; every output is parsed back by the real parser.
    /// </summary>
    public static class ConfigGenerator
    {
        public const string RoleMappingTimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

        /// <summary>
        /// Where compose hides PRINTWORK_HOME from the server container. Only a Deployer that keeps a run journal writes this line, so
        /// finding it in .env also proves that deploy-state must already exist on this NAS.
        /// </summary>
        public const string HomeInContainerKey = "PRINTWORK_HOME_IN_CONTAINER";

        // .env values are read by docker compose, which interpolates $ and treats quotes and # specially: allow a small safe set.
        private static readonly Regex SafeValue = new Regex(@"\A[A-Za-z0-9._:/@,=+-]*\z", RegexOptions.CultureInvariant);
        private const string Octet = "(25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])";
        private static readonly Regex Endpoint = new Regex(@"\A" + Octet + @"(\." + Octet + @"){3}:([0-9]{1,5})\z", RegexOptions.CultureInvariant);
        private static readonly Regex IpAddress = new Regex(@"\A" + Octet + @"(\." + Octet + @"){3}\z", RegexOptions.CultureInvariant);
        private static readonly Regex PathSafe = new Regex(@"\A[A-Za-z0-9._/-]+\z", RegexOptions.CultureInvariant);
        private static readonly Regex HostName = new Regex(@"\A[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant);
        private static readonly Regex Realm = new Regex(@"\A[A-Z0-9]([A-Z0-9.-]{0,251}[A-Z0-9])?\z", RegexOptions.CultureInvariant);
        private static readonly Regex UserName = new Regex(@"\A[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant);
        private static readonly Regex Token = new Regex(@"\A[A-Za-z0-9._=+/-]{20,2000}\z", RegexOptions.CultureInvariant);

        public static string GenerateEnv(EnvSettings s)
        {
            if (s is null)
            {
                throw new ArgumentNullException(nameof(s));
            }

            Check(PrintWorkSemVer.TryParse(s.AppVersion, out _), "APP_VERSION is not a supported version");
            Check(PrintWorkSemVer.TryParse(s.MinSupportedVersion, out _), "MIN_SUPPORTED_VERSION is not a supported version");
            Check(IsUuidV4(s.DeploymentId), "DEPLOYMENT_ID must be a lowercase UUID v4");
            Check(s.PrintworkUid > 0 && s.PrintworkGid > 0, "PRINTWORK_UID and PRINTWORK_GID must be positive");
            Check(IsEndpoint(s.PublicListenAddr), "PUBLIC_LISTEN_ADDR must be ip:port");
            Check(IsEndpoint(s.TailscaleListenAddr), "TAILSCALE_LISTEN_ADDR must be ip:port");
            Check(IsEndpoint(s.TunnelListenAddr), "TUNNEL_LISTEN_ADDR must be ip:port");
            Check(IsIp(s.WorkshopProxyTailscaleIp), "WORKSHOP_PROXY_TAILSCALE_IP must be an IPv4 address");
            Check(IsIp(s.AdDcIp), "AD_DC_IP must be an IPv4 address");
            Check(HostName.IsMatch(s.AdDcHost ?? string.Empty), "AD_DC_HOST is not a host name");
            Check(Realm.IsMatch(s.AdRealm ?? string.Empty), "AD_REALM must be upper case");
            Check(!string.IsNullOrEmpty(s.AdBaseDn) && SafeValue.IsMatch(s.AdBaseDn), "AD_BASE_DN has characters that are not allowed");
            Check(UserName.IsMatch(s.Ds923SmbUsername ?? string.Empty), "DS923_SMB_USERNAME is not a valid name");
            Check(UserName.IsMatch(s.WorkshopProbeUsername ?? string.Empty), "WORKSHOP_PROBE_USERNAME is not a valid name");
            Check(string.IsNullOrEmpty(s.CloudflareTunnelToken) || Token.IsMatch(s.CloudflareTunnelToken), "the Cloudflare token has characters that are not allowed");
            CheckPath(s.NasVolumeRoot, "NAS_VOLUME_ROOT");
            CheckPath(s.PrintworkHome, "PRINTWORK_HOME");
            string dropzone = ContainerPathFor(s.XuatFileHostDir, s.NasVolumeRoot);
            string sanxuat = ContainerPathFor(s.SanXuatHostDir, s.NasVolumeRoot);
            string home = ContainerPathFor(s.PrintworkHome, s.NasVolumeRoot);
            Check(!(dropzone + "/").StartsWith(home + "/", StringComparison.Ordinal) && !(sanxuat + "/").StartsWith(home + "/", StringComparison.Ordinal),
                "XUATFILE_HOST_DIR and SANXUAT_HOST_DIR must not be inside PRINTWORK_HOME, which is hidden from the server");

            var lines = new List<KeyValuePair<string, string>>
            {
                Kv("APP_VERSION", s.AppVersion),
                Kv("PRINTWORK_UID", s.PrintworkUid.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Kv("PRINTWORK_GID", s.PrintworkGid.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Kv("PUBLIC_LISTEN_ADDR", s.PublicListenAddr),
                Kv("TAILSCALE_LISTEN_ADDR", s.TailscaleListenAddr),
                Kv("TUNNEL_LISTEN_ADDR", s.TunnelListenAddr),
                Kv("WORKSHOP_PROXY_TAILSCALE_IP", s.WorkshopProxyTailscaleIp),
                Kv("TRUSTED_PROXY_IPS", "127.0.0.1,::1," + s.WorkshopProxyTailscaleIp),
                Kv("DATA_DIR", "/data"),
                Kv("DROPZONE_DIR", dropzone),
                Kv("SANXUAT_DIR", sanxuat),
                Kv("UPDATES_DIR", "/updates"),
                Kv("VERSION_FILE", "/etc/printwork/VERSION"),
                Kv("MIN_SUPPORTED_VERSION", s.MinSupportedVersion),
                Kv("DEPLOYMENT_ID", s.DeploymentId),
                Kv("DROPZONE_STABLE_SECS", "5"),
                Kv("V_CLEANUP_BUFFER_SECS", "120"),
                Kv("NAS_PROBE_INTERVAL_SECS", "15"),
                Kv("NAS_PROBE_TIMEOUT_MS", "2000"),
                Kv("DS923_SMB_HOST", "127.0.0.1"),
                Kv("DS923_SMB_USERNAME", s.Ds923SmbUsername),
                Kv("DS923_SMB_SECRET_FILE", "/secrets/ds923_smb_password.txt"),
                Kv("WORKSHOP_TAILSCALE_PROBE_TARGET", s.WorkshopProxyTailscaleIp),
                Kv("WORKSHOP_PROBE_USERNAME", s.WorkshopProbeUsername),
                Kv("WORKSHOP_PROBE_SECRET_FILE", "/secrets/workshop_probe_password.txt"),
                Kv("AD_DC_HOST", s.AdDcHost),
                Kv("AD_DC_IP", s.AdDcIp),
                Kv("AD_REALM", s.AdRealm),
                Kv("AD_LDAP_URL", "ldap://" + s.AdDcHost + ":389"),
                Kv("AD_BASE_DN", s.AdBaseDn),
                Kv("ROLE_MAPPING_FILE", "/data/role-mapping.json"),
                Kv("NAS_VOLUME_ROOT", s.NasVolumeRoot),
                Kv("PRINTWORK_HOME", s.PrintworkHome),
                Kv(HomeInContainerKey, home),
                Kv("XUATFILE_HOST_DIR", s.XuatFileHostDir),
                Kv("SANXUAT_HOST_DIR", s.SanXuatHostDir),
                Kv("THUMBS_SOCKET_PATH", "/thumbs/ipc/worker.sock"),
                Kv("THUMBS_CACHE_DIR", "/thumbs/cache"),
                Kv("THUMBS_CACHE_MAX_BYTES", "536870912"),
                Kv("CLOUDFLARED_VERSION", "2026.2.0"),
                Kv("CLOUDFLARE_TUNNEL_TOKEN", s.CloudflareTunnelToken ?? string.Empty),
            };

            var sb = new StringBuilder();
            sb.Append("# PrintWork server environment written by PrintWork.Deployer. Never commit this file.\n");
            foreach (KeyValuePair<string, string> line in lines)
            {
                Check(SafeValue.IsMatch(line.Value), line.Key + " has characters that are not allowed");
                sb.Append(line.Key).Append('=').Append(line.Value).Append('\n');
            }

            return sb.ToString();
        }

        /// <summary>Container path of a host folder: the volume root is mounted at /mnt/volume1 (/volume2/XuatFile becomes /mnt/volume1/XuatFile).</summary>
        public static string ContainerPathFor(string hostPath, string volumeRoot)
        {
            CheckPath(hostPath, "host folder");
            CheckPath(volumeRoot, "NAS_VOLUME_ROOT");
            Check(hostPath.StartsWith(volumeRoot + "/", StringComparison.Ordinal), "the folder " + hostPath + " is not under " + volumeRoot);
            // Compose mounts the volume root at /mnt/volume1 whatever its host name is (NAS_VOLUME_ROOT:/mnt/volume1).
            return "/mnt/volume1" + hostPath.Substring(volumeRoot.Length);
        }

        public static string GenerateTrustedEndpoints(string deploymentId, IReadOnlyList<EndpointSpec> endpoints, int catalogVersion)
        {
            Check(IsUuidV4(deploymentId), "the deployment id must be a lowercase UUID v4");
            Check(catalogVersion >= 20000101, "catalog_version must be a YYYYMMDD number");
            Check(endpoints is not null, "the endpoints are required");
            try
            {
                return BuildEndpoints(deploymentId, endpoints!, catalogVersion);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "an endpoint has text that cannot be written");
            }
        }

        private static string BuildEndpoints(string deploymentId, IReadOnlyList<EndpointSpec> endpoints, int catalogVersion)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("catalog_version", catalogVersion);
                w.WriteStartArray("endpoints");
                foreach (EndpointSpec e in endpoints)
                {
                    Check(Uri.TryCreate(e.Url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps, "endpoint " + e.Id + " needs an https URL");
                    Uri origin = new Uri(e.Url);
                    // A numeric address says nothing about the name on the certificate; the catalog the client ships does.
                    TrustedEndpoint? shipped = ShippedEndpoints().FirstOrDefault(known => known.Origin.GetLeftPart(UriPartial.Authority) == origin.GetLeftPart(UriPartial.Authority));
                    string? name = origin.HostNameType == UriHostNameType.Dns ? origin.DnsSafeHost : shipped?.ExpectedDnsName;
                    Check(name is not null, "endpoint " + e.Id + " (" + origin.Host + ") needs the name on its certificate: use that name as the address");
                    w.WriteStartObject();
                    w.WriteString("id", e.Id);
                    w.WriteString("label", e.Label);
                    w.WriteString("origin", origin.GetLeftPart(UriPartial.Authority) + "/");
                    w.WriteString("expected_dns_name", name);
                    w.WriteString("expected_deployment_id", deploymentId);
                    w.WriteStartArray("pins");
                    foreach (TrustedCertificatePin pin in shipped?.Pins ?? Array.Empty<TrustedCertificatePin>())
                    {
                        w.WriteStartObject();
                        w.WriteString("type", pin.Type);
                        w.WriteString("value", pin.Value);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            string json = new UTF8Encoding(false).GetString(stream.ToArray()) + "\n";
            try
            {
                TrustedEndpointCatalog.Parse(json);
            }
            catch (InvalidDataException ex)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the endpoint catalog is not valid: " + ex.Message);
            }

            return json;
        }

        private static IReadOnlyList<TrustedEndpoint> ShippedEndpoints()
        {
            using Stream json = typeof(ConfigGenerator).Assembly.GetManifestResourceStream("trusted-endpoints.json")!;
            using var reader = new StreamReader(json);
            return TrustedEndpointCatalog.Parse(reader.ReadToEnd()).Endpoints;
        }

        public static string GenerateRoleMapping(IEnumerable<RoleMappingEntry> entries, DateTime updatedUtc)
        {
            Check(entries is not null, "the role mapping entries are required");
            Check(updatedUtc.Kind == DateTimeKind.Utc, "updated_utc must be a UTC time");
            try
            {
                return BuildRoleMapping(entries!, updatedUtc);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
            {
                // Utf8JsonWriter refuses text it cannot encode, such as a lone surrogate in a display name.
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the role mapping has text that cannot be written");
            }
        }

        private static string BuildRoleMapping(IEnumerable<RoleMappingEntry> entries, DateTime updatedUtc)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("schema_version", RoleMappingFile.SchemaVersion);
                w.WriteString("updated_utc", updatedUtc.ToString(RoleMappingTimeFormat, System.Globalization.CultureInfo.InvariantCulture));
                w.WriteStartArray("entries");
                foreach (RoleMappingEntry e in entries.OrderBy(x => x.Sid, StringComparer.Ordinal))
                {
                    w.WriteStartObject();
                    w.WriteString("sid", e.Sid);
                    w.WriteString("kind", e.Kind == MappingEntryKind.Group ? "group" : "user");
                    w.WriteString("role", RoleMappingFile.RoleName(e.Role));
                    if (e.DisplayNameSnapshot is null)
                    {
                        w.WriteNull("display_name_snapshot");
                    }
                    else
                    {
                        w.WriteString("display_name_snapshot", e.DisplayNameSnapshot);
                    }

                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }

            string json = new UTF8Encoding(false).GetString(stream.ToArray()) + "\n";
            RoleMappingFile.Parse(json);
            return json;
        }

        public static string GenerateKrb5Conf(string realm, string dcHost)
        {
            Check(Realm.IsMatch(realm ?? string.Empty), "the realm must be upper case");
            Check(HostName.IsMatch(dcHost ?? string.Empty), "the domain controller is not a host name");
            string domain = realm!.ToLowerInvariant();
            return "[libdefaults]\n"
                + "    default_realm = " + realm + "\n"
                + "\n[realms]\n"
                + "    " + realm + " = {\n"
                + "        kdc = " + dcHost + "\n"
                + "    }\n"
                + "\n[domain_realm]\n"
                + "    ." + domain + " = " + realm + "\n"
                + "    " + domain + " = " + realm + "\n";
        }

        private static KeyValuePair<string, string> Kv(string key, string? value) => new KeyValuePair<string, string>(key, value ?? string.Empty);

        private static bool IsEndpoint(string? text)
        {
            if (text is null || !Endpoint.IsMatch(text))
            {
                return false;
            }

            int port = int.Parse(text.Substring(text.LastIndexOf(':') + 1), System.Globalization.CultureInfo.InvariantCulture);
            return port >= 1 && port <= 65535;
        }

        private static bool IsIp(string? text) => text is not null && IpAddress.IsMatch(text);

        private static bool IsUuidV4(string? id)
        {
            if (id is null || id.Length != 36 || !Guid.TryParseExact(id, "D", out Guid guid) || guid.ToString("D") != id)
            {
                return false;
            }

            return id[14] == '4' && "89ab".IndexOf(id[19]) >= 0;
        }

        private static void CheckPath(string? path, string name)
        {
            Check(
                !string.IsNullOrEmpty(path) && path!.StartsWith("/", StringComparison.Ordinal) && !path.EndsWith("/", StringComparison.Ordinal)
                    && !path.Contains("//") && !path.Split('/').Contains("..") && PathSafe.IsMatch(path),
                name + " must be a clean absolute path");
        }

        private static void Check(bool condition, string message)
        {
            if (!condition)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, message);
            }
        }
    }
}
