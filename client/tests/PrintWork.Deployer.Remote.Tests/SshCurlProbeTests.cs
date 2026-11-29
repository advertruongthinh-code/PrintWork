using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class SshCurlProbeTests
    {
        private static readonly Uri Local = new Uri("http://127.0.0.1:8080");
        private const string Marker = "\n__PW_STATUS__";

        private const string HealthJson =
            "{\"status\":\"ok\",\"db_ok\":true,\"manifest_ok\":true,\"server_version\":\"1.1.0\",\"deployment_id\":\"dep-1\",\"role_mapping\":{\"loaded\":true,\"entries\":4}}";

        private const string LoginJson = "{\"token\":\"tok-123\",\"actor\":{\"username\":\"canary\",\"role_code\":\"manager\"}}";

        private static SshCurlServerProbe Probe(FakeSshSession ssh, Uri? office = null) =>
            new SshCurlServerProbe(ssh, z => z == NetworkZone.OfficeLan ? (office ?? Local) : null, "dep-1", "1.1.0");

        private static CommandResult Http(int status, string body) => FakeSshSession.Ok(body + Marker + status);

        [Fact]
        public async Task Health_runs_curl_on_the_nas_with_the_identity_headers_and_reads_the_answer()
        {
            var ssh = new FakeSshSession(_ => Http(200, HealthJson));
            HealthSnapshot s = await Probe(ssh).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.True(s.DbOk);
            Assert.Equal(4, s.RoleMappingEntries);

            RemoteCommand cmd = ssh.Commands.Single();
            Assert.Equal("curl", cmd.Program);
            Assert.False(cmd.Elevate);
            Assert.Contains("X-PrintWork-Client-Version: 1.1.0", cmd.Args);
            Assert.Contains("X-PrintWork-Deployment-Id: dep-1", cmd.Args);
            Assert.Contains("X-PrintWork-Device-Id: deployer-canary", cmd.Args);
            Assert.Equal("http://127.0.0.1:8080/api/health", cmd.Args.Last());
            Assert.Equal("--", cmd.Args[cmd.Args.Count - 2]);

            // No ~/.curlrc, no environment proxy, no URL globbing, http(s) only.
            Assert.Equal("-q", cmd.Args[0]);
            Assert.Contains("-g", cmd.Args);
            int noproxy = cmd.Args.ToList().IndexOf("--noproxy");
            Assert.Equal("*", cmd.Args[noproxy + 1]);
            Assert.Equal("=http,https", cmd.Args[cmd.Args.ToList().IndexOf("--proto") + 1]);
        }

        [Fact]
        public async Task A_bad_status_a_curl_failure_or_a_zone_without_an_address_is_a_health_failure()
        {
            var bad = new FakeSshSession(_ => Http(503, "{}"));
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, (await Assert.ThrowsAsync<DeployerException>(() => Probe(bad).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None))).Code);

            var refused = new FakeSshSession(_ => FakeSshSession.Exit(7));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Probe(refused).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None));
            Assert.Contains("could not be reached", ex.Message, StringComparison.Ordinal);

            var none = new FakeSshSession(_ => Http(200, HealthJson));
            await Assert.ThrowsAsync<DeployerException>(() => Probe(none).GetHealthAsync(NetworkZone.WorkshopLan, CancellationToken.None));
            Assert.Empty(none.Commands);

            var noMarker = new FakeSshSession(_ => FakeSshSession.Ok("html"));
            await Assert.ThrowsAsync<DeployerException>(() => Probe(noMarker).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None));
        }

        [Fact]
        public async Task The_canary_password_travels_only_in_stdin_and_the_session_is_closed_with_the_token_in_stdin_too()
        {
            var ssh = new FakeSshSession(c => c.Args.Contains("--data-binary") ? Http(200, LoginJson) : Http(200, "{}"));
            CanaryResult r = await Probe(ssh).LoginCanaryAsync(new CanaryAccount("canary", "pw-secret-1"), CancellationToken.None);
            Assert.True(r.LoggedIn);
            Assert.Equal("manager", r.Role);

            Assert.Equal(2, ssh.Commands.Count);
            RemoteCommand login = ssh.Commands[0];
            Assert.Equal("{\"username\":\"canary\",\"password\":\"pw-secret-1\"}", login.Stdin);
            RemoteCommand logout = ssh.Commands[1];
            Assert.Equal("header = \"Authorization: Bearer tok-123\"\n", logout.Stdin);

            foreach (RemoteCommand c in ssh.Commands)
            {
                string all = c.Program + " " + string.Join(" ", c.Args);
                Assert.DoesNotContain("pw-secret-1", all, StringComparison.Ordinal);
                Assert.DoesNotContain("tok-123", all, StringComparison.Ordinal);
            }
        }

        [Fact]
        public async Task A_refused_login_returns_the_server_error_code()
        {
            var ssh = new FakeSshSession(_ => Http(403, "{\"error_code\":\"ad_role_unmapped\",\"message\":\"x\"}"));
            CanaryResult r = await Probe(ssh).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None);
            Assert.False(r.LoggedIn);
            Assert.Equal("ad_role_unmapped", r.ErrorCode);
            Assert.Single(ssh.Commands);
        }

        [Fact]
        public async Task A_login_without_a_role_is_an_error_but_the_session_is_still_closed()
        {
            var ssh = new FakeSshSession(c => c.Args.Contains("--data-binary") ? Http(200, "{\"token\":\"tok-9\"}") : Http(200, "{}"));
            await Assert.ThrowsAsync<DeployerException>(() => Probe(ssh).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None));
            Assert.Equal(2, ssh.Commands.Count);
            Assert.Contains("tok-9", ssh.Commands[1].Stdin, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_token_with_quotes_cannot_break_the_curl_config()
        {
            var ssh = new FakeSshSession(c => c.Args.Contains("--data-binary") ? Http(200, "{\"token\":\"a\\\"b\\\\c\",\"actor\":{\"role_code\":\"manager\"}}") : Http(200, "{}"));
            await Probe(ssh).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None);
            Assert.Equal("header = \"Authorization: Bearer a\\\"b\\\\c\"\n", ssh.Commands[1].Stdin);
        }

        [Fact]
        public async Task The_canary_refuses_a_plain_http_address_that_is_not_loopback()
        {
            var ssh = new FakeSshSession(_ => Http(200, LoginJson));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Probe(ssh, new Uri("http://192.168.1.5:8080")).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None));
            Assert.Equal(DeployerErrorCode.CanaryFailed, ex.Code);
            Assert.Empty(ssh.Commands);
        }

        // ---- update download: hashed on the NAS, signature checked here ----------------------------------------

        private static string Sign(RSACryptoServiceProvider rsa, string version, string sha) =>
            Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(version + ":" + sha), CryptoConfig.MapNameToOID("SHA256")));

        private static string VersionJson(string version, string sha, string signature, string url = "/api/updates/pkg.zip") =>
            "{\"latest_version\":\"" + version + "\",\"download_url\":\"" + url + "\",\"sha256\":\"" + sha + "\",\"signature\":\"" + signature + "\"}";

        [Fact]
        public async Task A_download_is_hashed_on_the_nas_and_the_signature_is_checked_here()
        {
            string sha = new string('a', 64);
            using var rsa = new RSACryptoServiceProvider(3072);
            var ssh = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.1.0", sha, Sign(rsa, "1.1.0", sha))) : FakeSshSession.WithStderr(0, sha + "  -\n", "PW_RC=0\n"));
            SshCurlServerProbe probe = Probe(ssh);
            probe.PublicKeyXmlOverride = rsa.ToXmlString(false);

            UpdateProbeResult r = await probe.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.True(r.Downloaded);
            Assert.True(r.Sha256Matches);
            Assert.True(r.SignatureValid);

            RemoteCommand dl = ssh.Commands[1];
            Assert.Equal("sh", dl.Program);
            Assert.Equal("http://127.0.0.1:8080/api/updates/pkg.zip", dl.Args[3]);
            Assert.Contains("sha256sum", dl.Args[1], StringComparison.Ordinal);
            Assert.DoesNotContain("://", dl.Args[1], StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_wrong_hash_or_signature_is_reported()
        {
            string sha = new string('a', 64);
            using var rsa = new RSACryptoServiceProvider(3072);
            string xml = rsa.ToXmlString(false);

            var wrongSha = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.1.0", sha, Sign(rsa, "1.1.0", sha))) : FakeSshSession.WithStderr(0, new string('b', 64) + "  -\n", "PW_RC=0\n"));
            SshCurlServerProbe p1 = Probe(wrongSha);
            p1.PublicKeyXmlOverride = xml;
            UpdateProbeResult a = await p1.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.True(a.Downloaded);
            Assert.False(a.Sha256Matches);
            Assert.False(a.SignatureValid);

            var wrongSig = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.1.0", sha, Sign(rsa, "9.9.9", sha))) : FakeSshSession.WithStderr(0, sha + "  -\n", "PW_RC=0\n"));
            SshCurlServerProbe p2 = Probe(wrongSig);
            p2.PublicKeyXmlOverride = xml;
            UpdateProbeResult b = await p2.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.True(b.Sha256Matches);
            Assert.False(b.SignatureValid);
        }

        [Fact]
        public async Task A_curl_that_failed_cannot_pass_as_a_hash_even_when_sha256sum_printed_one()
        {
            string sha = new string('a', 64);
            // A 404 or a cut connection still lets sha256sum print the hash of whatever arrived (even nothing).
            var failed = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.1.0", sha, "AAAA")) : FakeSshSession.WithStderr(0, sha + "  -\n", "curl: (22) The requested URL returned error: 404\nPW_RC=22\n"));
            UpdateProbeResult r = await Probe(failed).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.False(r.Downloaded);

            var missing = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.1.0", sha, "AAAA")) : FakeSshSession.WithStderr(0, sha + "  -\n", string.Empty));
            Assert.False((await Probe(missing).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None)).Downloaded);

            var script = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.1.0", sha, "AAAA")) : FakeSshSession.WithStderr(0, sha + "  -\n", "PW_RC=0\n"));
            await Probe(script).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            string body = script.Commands[1].Args[1];
            Assert.Contains("PW_RC=%s", body, StringComparison.Ordinal);
            Assert.DoesNotContain("pipefail", body, StringComparison.Ordinal);
            Assert.Contains("--noproxy", body, StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_offered_version_must_be_the_version_that_was_deployed()
        {
            string sha = new string('a', 64);
            using var rsa = new RSACryptoServiceProvider(3072);
            // A validly signed OLDER release must not pass as the one just deployed.
            var ssh = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.0.0", sha, Sign(rsa, "1.0.0", sha))) : FakeSshSession.WithStderr(0, sha + "  -\n", "PW_RC=0\n"));
            SshCurlServerProbe probe = Probe(ssh);
            probe.PublicKeyXmlOverride = rsa.ToXmlString(false);
            UpdateProbeResult r = await probe.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.False(r.Downloaded);
            Assert.Single(ssh.Commands);
        }

        [Fact]
        public async Task A_download_address_with_another_scheme_is_never_fetched()
        {
            var ssh = new FakeSshSession(_ => Http(200, VersionJson("1.1.0", new string('a', 64), "AAAA", "ftp://127.0.0.1:8080/api/updates/pkg.zip")));
            Assert.False((await Probe(ssh).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None)).Downloaded);
            Assert.Single(ssh.Commands);
        }

        [Theory]
        [InlineData("https://evil.example/pkg.zip")]
        [InlineData("/other/pkg.zip")]
        [InlineData("/api/updates/../auth/login")]
        [InlineData("//evil.example/api/updates/pkg.zip")]
        public async Task A_download_address_outside_the_update_path_is_never_fetched(string url)
        {
            var ssh = new FakeSshSession(_ => Http(200, VersionJson("1.1.0", new string('a', 64), "AAAA", url)));
            UpdateProbeResult r = await Probe(ssh).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.False(r.Downloaded);
            Assert.Single(ssh.Commands);
        }

        [Fact]
        public async Task A_failing_download_command_is_a_result_not_an_exception()
        {
            string sha = new string('a', 64);
            var ssh = new FakeSshSession(c => c.Program == "curl" ? Http(200, VersionJson("1.1.0", sha, "AAAA")) : FakeSshSession.Exit(22));
            Assert.False((await Probe(ssh).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None)).Downloaded);

            var notJson = new FakeSshSession(_ => Http(200, "nope"));
            Assert.False((await Probe(notJson).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None)).Downloaded);
        }
    }
}
