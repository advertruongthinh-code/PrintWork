using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrintWork.Core.Services;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class ConfigGeneratorTests
    {
        private const string Id = "11111111-2222-4333-8444-555555555555";
        private const string Sid = "S-1-5-21-1111111111-2222222222-3333333333-1105";

        private static EnvSettings Env() => new EnvSettings
        {
            AppVersion = "1.1.0",
            MinSupportedVersion = "1.0.0",
            DeploymentId = Id,
            TailscaleListenAddr = "100.100.99.123:8080",
            WorkshopProxyTailscaleIp = "100.111.97.82",
            AdDcHost = "NAS.adver-tt.local",
            AdBaseDn = "OU=BENTRE,DC=adver-tt,DC=local",
            CloudflareTunnelToken = "tok_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789",
        };

        private static Dictionary<string, string> Parse(string env) =>
            env.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && l[0] != '#' && l.IndexOf('=') > 0).ToDictionary(l => l.Substring(0, l.IndexOf('=')), l => l.Substring(l.IndexOf('=') + 1));

        private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

        [Fact]
        public void The_env_has_the_values_and_derived_container_paths()
        {
            Dictionary<string, string> e = Parse(ConfigGenerator.GenerateEnv(Env()));
            Assert.Equal("1.1.0", e["APP_VERSION"]);
            Assert.Equal(Id, e["DEPLOYMENT_ID"]);
            Assert.Equal("/mnt/volume1/XuatFile", e["DROPZONE_DIR"]);
            Assert.Equal("/mnt/volume1/SanXuat", e["SANXUAT_DIR"]);
            Assert.Equal("/volume1/XuatFile", e["XUATFILE_HOST_DIR"]);
            Assert.Equal("ldap://NAS.adver-tt.local:389", e["AD_LDAP_URL"]);
            Assert.Equal("127.0.0.1,::1,100.111.97.82", e["TRUSTED_PROXY_IPS"]);
            Assert.Equal("/data/role-mapping.json", e["ROLE_MAPPING_FILE"]);
        }

        [Fact]
        public void The_server_container_cannot_see_the_printwork_home_wherever_it_is()
        {
            string server = Fixture("docker-compose.yml").Replace("\r\n", "\n").Split(new[] { "\n  printwork-thumbs:\n" }, StringSplitOptions.None)[0];
            Match mask = Regex.Match(server, @"\n    tmpfs:\n(?:\s+#.*\n)*\s+- \$\{" + ConfigGenerator.HomeInContainerKey + @":\?[^}]+\}:(?<options>\S+)\n");
            Assert.True(mask.Success, "the server service must hide PRINTWORK_HOME under an empty tmpfs, and never guess where it is");
            Assert.Contains("mode=0000", mask.Groups["options"].Value, StringComparison.Ordinal);

            EnvSettings s = Env();
            const string home = "/mnt/volume1/Setup/PrintWork";
            Assert.Equal(home, Parse(ConfigGenerator.GenerateEnv(s))[ConfigGenerator.HomeInContainerKey]);
            Assert.Equal(home, Parse(Fixture("env.example"))[ConfigGenerator.HomeInContainerKey]);

            s.NasVolumeRoot = "/volume2";
            s.PrintworkHome = "/volume2/Apps/PrintWork";
            s.XuatFileHostDir = "/volume2/XuatFile";
            s.SanXuatHostDir = "/volume2/SanXuat";
            Assert.Equal("/mnt/volume1/Apps/PrintWork", Parse(ConfigGenerator.GenerateEnv(s))[ConfigGenerator.HomeInContainerKey]);
        }

        [Fact]
        public void Every_generated_key_exists_in_the_env_example_and_every_required_compose_key_is_generated()
        {
            Dictionary<string, string> generated = Parse(ConfigGenerator.GenerateEnv(Env()));
            var example = new HashSet<string>(Parse(Fixture("env.example")).Keys);
            Assert.All(generated.Keys, k => Assert.Contains(k, example));

            var required = Regex.Matches(Fixture("docker-compose.yml"), @"\$\{([A-Z0-9_]+):\?").Cast<Match>().Select(m => m.Groups[1].Value).Distinct();
            Assert.All(required, k => Assert.True(generated.ContainsKey(k), k + " is required by compose but not generated"));
        }

        [Fact]
        public void The_env_has_no_duplicate_keys_and_ends_with_a_line_feed()
        {
            string env = ConfigGenerator.GenerateEnv(Env());
            string[] keys = env.Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Substring(0, l.IndexOf('='))).ToArray();
            Assert.Equal(keys.Length, keys.Distinct().Count());
            Assert.EndsWith("\n", env, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", env, StringComparison.Ordinal);
        }

        [Fact]
        public void The_token_only_appears_in_its_own_line_and_never_in_the_settings_text()
        {
            EnvSettings s = Env();
            string env = ConfigGenerator.GenerateEnv(s);
            Assert.Single(env.Split('\n'), l => l.Contains(s.CloudflareTunnelToken));
            Assert.StartsWith("CLOUDFLARE_TUNNEL_TOKEN=", env.Split('\n').First(l => l.Contains(s.CloudflareTunnelToken)), StringComparison.Ordinal);
            Assert.DoesNotContain(s.CloudflareTunnelToken, s.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void An_empty_token_is_allowed()
        {
            EnvSettings s = Env();
            s.CloudflareTunnelToken = string.Empty;
            Assert.Equal(string.Empty, Parse(ConfigGenerator.GenerateEnv(s))["CLOUDFLARE_TUNNEL_TOKEN"]);
        }

        public static IEnumerable<object[]> BadSettings()
        {
            yield return new object[] { "APP_VERSION", (Action<EnvSettings>)(s => s.AppVersion = "1.1.0\n") };
            yield return new object[] { "MIN_SUPPORTED_VERSION", (Action<EnvSettings>)(s => s.MinSupportedVersion = "1.0") };
            yield return new object[] { "DEPLOYMENT_ID", (Action<EnvSettings>)(s => s.DeploymentId = "AAAAAAAA-BBBB-4CCC-8DDD-EEEEEEEEEEEE") };
            yield return new object[] { "DEPLOYMENT_ID", (Action<EnvSettings>)(s => s.DeploymentId = "11111111-2222-1333-8444-555555555555") };
            yield return new object[] { "DEPLOYMENT_ID", (Action<EnvSettings>)(s => s.DeploymentId = string.Empty) };
            yield return new object[] { "PRINTWORK_UID", (Action<EnvSettings>)(s => s.PrintworkUid = 0) };
            yield return new object[] { "PUBLIC_LISTEN_ADDR", (Action<EnvSettings>)(s => s.PublicListenAddr = "localhost:8080") };
            yield return new object[] { "TAILSCALE_LISTEN_ADDR", (Action<EnvSettings>)(s => s.TailscaleListenAddr = "100.100.999.1:8080") };
            yield return new object[] { "TAILSCALE_LISTEN_ADDR", (Action<EnvSettings>)(s => s.TailscaleListenAddr = string.Empty) };
            yield return new object[] { "WORKSHOP_PROXY_TAILSCALE_IP", (Action<EnvSettings>)(s => s.WorkshopProxyTailscaleIp = "100.111.97") };
            yield return new object[] { "AD_BASE_DN", (Action<EnvSettings>)(s => s.AdBaseDn = "OU=$HOME") };
            yield return new object[] { "AD_BASE_DN", (Action<EnvSettings>)(s => s.AdBaseDn = "OU=A B") };
            yield return new object[] { "AD_REALM", (Action<EnvSettings>)(s => s.AdRealm = "adver-tt.local") };
            yield return new object[] { "AD_DC_HOST", (Action<EnvSettings>)(s => s.AdDcHost = "nas;rm") };
            yield return new object[] { "DS923_SMB_USERNAME", (Action<EnvSettings>)(s => s.Ds923SmbUsername = "a b") };
            yield return new object[] { "Cloudflare", (Action<EnvSettings>)(s => s.CloudflareTunnelToken = "abcdefghijklmnopqrstuvwxyz\"")};
            yield return new object[] { "Cloudflare", (Action<EnvSettings>)(s => s.CloudflareTunnelToken = "short") };
            yield return new object[] { "not under", (Action<EnvSettings>)(s => s.XuatFileHostDir = "/volume2/XuatFile") };
            yield return new object[] { "clean absolute path", (Action<EnvSettings>)(s => s.SanXuatHostDir = "/volume1/../etc") };
            yield return new object[] { "must not be inside PRINTWORK_HOME", (Action<EnvSettings>)(s => s.XuatFileHostDir = "/volume1/Setup/PrintWork/XuatFile") };
            yield return new object[] { "PRINTWORK_HOME", (Action<EnvSettings>)(s => s.PrintworkHome = "/volume1/Setup/") };
            yield return new object[] { "PRINTWORK_HOME", (Action<EnvSettings>)(s => s.PrintworkHome = "volume1/Setup") };
        }

        [Theory]
        [MemberData(nameof(BadSettings))]
        public void A_bad_value_is_rejected_before_anything_is_written(string expectedMessagePart, Action<EnvSettings> mutate)
        {
            EnvSettings s = Env();
            mutate(s);
            DeployerException ex = Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateEnv(s));
            Assert.Equal(DeployerErrorCode.ConfigInvalid, ex.Code);
            Assert.Contains(expectedMessagePart, ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("/volume1/XuatFile", "/volume1", "/mnt/volume1/XuatFile")]
        [InlineData("/volume1/a/b", "/volume1", "/mnt/volume1/a/b")]
        [InlineData("/volume2/XuatFile", "/volume2", "/mnt/volume1/XuatFile")]
        public void Container_paths_come_from_the_host_path(string host, string root, string expected)
        {
            Assert.Equal(expected, ConfigGenerator.ContainerPathFor(host, root));
        }

        [Theory]
        [InlineData("/volume1", "/volume1")]
        [InlineData("/volume10/x", "/volume1")]
        [InlineData("/volume1//x", "/volume1")]
        public void A_folder_that_is_not_below_the_root_is_rejected(string host, string root)
        {
            Assert.Equal(DeployerErrorCode.ConfigInvalid, Assert.Throws<DeployerException>(() => ConfigGenerator.ContainerPathFor(host, root)).Code);
        }

        [Fact]
        public void The_endpoint_catalog_is_read_back_by_the_client_parser()
        {
            string json = ConfigGenerator.GenerateTrustedEndpoints(
                Id,
                new[]
                {
                    new EndpointSpec("office-lan", "Van phong", "https://pw.example.vn/"),
                    new EndpointSpec("external-internet", "Ben ngoai", "https://pw.example.com:8443/api"),
                },
                20261129);
            TrustedEndpointCatalog catalog = TrustedEndpointCatalog.Parse(json);
            Assert.Equal(20261129, catalog.CatalogVersion);
            Assert.Equal(2, catalog.Endpoints.Count);
            Assert.Equal("pw.example.com", catalog.Endpoints[1].ExpectedDnsName);
            Assert.Equal(new Uri("https://pw.example.com:8443/"), catalog.Endpoints[1].Origin);
            Assert.Equal(Guid.Parse(Id), catalog.Endpoints[0].ExpectedDeploymentId);
            Assert.Empty(catalog.Endpoints[0].Pins);
        }

        [Fact]
        public void A_numeric_address_takes_its_certificate_name_and_pins_from_the_catalog_the_client_ships()
        {
            string json = ConfigGenerator.GenerateTrustedEndpoints(Id, new[]
            {
                new EndpointSpec("office-lan", "Van phong", "https://10.0.0.10:8443/"),
                new EndpointSpec("workshop-lan", "Xuong", "https://192.168.1.10:8443/"),
                new EndpointSpec("external-internet", "Ben ngoai", "https://pw.example.com/"),
            }, 20261228);
            Assert.Equal(new[] { "nas-adver-tt-hq.synology.me 0", "synology 1", "pw.example.com 0" },
                TrustedEndpointCatalog.Parse(json).Endpoints.Select(e => e.ExpectedDnsName + " " + e.Pins.Count));

            DeployerException unknown = Assert.Throws<DeployerException>(() =>
                ConfigGenerator.GenerateTrustedEndpoints(Id, new[] { new EndpointSpec("workshop-lan", "Xuong", "https://10.9.9.9:8443/") }, 20261228));
            Assert.Equal(DeployerErrorCode.ConfigInvalid, unknown.Code);
            Assert.Contains("10.9.9.9", unknown.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void The_endpoint_catalog_rejects_http_a_bad_id_and_a_bad_version()
        {
            var ok = new[] { new EndpointSpec("a", "A", "https://pw.example.vn/") };
            Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateTrustedEndpoints(Id, new[] { new EndpointSpec("a", "A", "http://pw.example.vn/") }, 20261129));
            Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateTrustedEndpoints("nope", ok, 20261129));
            Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateTrustedEndpoints(Id, ok, 1));
            Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateTrustedEndpoints(Id, new[] { new EndpointSpec("bad id!", "A", "https://pw.example.vn/") }, 20261129));
        }

        [Fact]
        public void The_role_mapping_round_trips_through_the_real_parser_and_is_sorted()
        {
            var entries = new[]
            {
                new RoleMappingEntry(Sid.Replace("1105", "1200"), MappingEntryKind.User, PrintWorkRole.Operator, "A \"quoted\" \\ name"),
                new RoleMappingEntry(Sid, MappingEntryKind.Group, PrintWorkRole.Manager, null),
            };
            string json = ConfigGenerator.GenerateRoleMapping(entries, new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc));
            RoleMappingFile parsed = RoleMappingFile.Parse(json);
            Assert.Equal(new[] { Sid, Sid.Replace("1105", "1200") }, parsed.Entries.Select(e => e.Sid).ToArray());
            Assert.Equal("A \"quoted\" \\ name", parsed.Entries[1].DisplayNameSnapshot);
            Assert.Contains("\"updated_utc\": \"2026-11-29T03:00:00Z\"", json, StringComparison.Ordinal);
            Assert.Equal(parsed.CanonicalHash(), RoleMappingFile.Parse(ConfigGenerator.GenerateRoleMapping(Enumerable.Reverse(entries), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc))).CanonicalHash());
        }

        [Fact]
        public void The_role_mapping_bytes_match_the_vectors_the_server_writes()
        {
            using JsonDocument doc = TestSupport.LoadFixture("role_mapping_byte_vectors.json");
            int count = 0;
            foreach (JsonElement v in doc.RootElement.EnumerateArray())
            {
                count++;
                string name = v.GetProperty("name").GetString()!;
                Assert.Equal(name + ":" + v.GetProperty("expected_hex").GetString(), name + ":" + RoleMappingHex(v));
            }

            Assert.True(count >= 8);
        }

        private static string RoleMappingHex(JsonElement vector)
        {
            RoleMappingFile input = RoleMappingFile.Parse("{\"schema_version\":1,\"entries\":" + vector.GetProperty("entries").GetRawText() + "}");
            DateTime updated = DateTime.ParseExact(vector.GetProperty("updated_utc").GetString()!, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            byte[] bytes = new UTF8Encoding(false).GetBytes(ConfigGenerator.GenerateRoleMapping(input.Entries, updated));
            return string.Concat(bytes.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        [Fact]
        public void A_role_mapping_needs_a_utc_time()
        {
            var ok = new[] { new RoleMappingEntry(Sid, MappingEntryKind.User, PrintWorkRole.Manager, null) };
            Assert.Equal(DeployerErrorCode.ConfigInvalid, Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateRoleMapping(ok, new DateTime(2026, 1, 1))).Code);
        }


        [Fact]
        public void A_role_mapping_without_a_manager_is_refused()
        {
            var entries = new[] { new RoleMappingEntry(Sid, MappingEntryKind.User, PrintWorkRole.Coordinator, null) };
            Assert.Equal(DeployerErrorCode.RoleMappingInvalid, Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateRoleMapping(entries, DateTime.UtcNow)).Code);
        }

        [Fact]
        public void The_krb5_conf_names_the_realm_the_domain_controller_and_both_domain_forms()
        {
            string krb = ConfigGenerator.GenerateKrb5Conf("ADVER-TT.LOCAL", "NAS.adver-tt.local");
            Assert.Contains("default_realm = ADVER-TT.LOCAL", krb, StringComparison.Ordinal);
            Assert.Contains("kdc = NAS.adver-tt.local", krb, StringComparison.Ordinal);
            Assert.Contains(".adver-tt.local = ADVER-TT.LOCAL", krb, StringComparison.Ordinal);
            Assert.Contains("\n    adver-tt.local = ADVER-TT.LOCAL", krb, StringComparison.Ordinal);
            Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateKrb5Conf("adver-tt.local", "nas"));
            Assert.Throws<DeployerException>(() => ConfigGenerator.GenerateKrb5Conf("ADVER-TT.LOCAL", "nas\n[evil]"));
        }
    }
}
