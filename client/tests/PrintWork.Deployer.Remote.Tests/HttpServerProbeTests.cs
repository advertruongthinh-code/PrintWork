using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Probe;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class HttpServerProbeTests
    {
        private static readonly Uri Base = new Uri("http://127.0.0.1:18080");

        private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

        private static HttpServerProbe Probe(FakeHandler h, Uri? office = null, Uri? workshop = null) =>
            new HttpServerProbe(new HttpClient(h), z => z == NetworkZone.OfficeLan ? (office ?? Base) : (z == NetworkZone.WorkshopLan ? workshop : null), "dep-1", "1.1.0");

        private const string HealthJson =
            "{\"status\":\"ok\",\"db_ok\":true,\"manifest_ok\":true,\"manifest_error\":null,\"nas_probe_last_run_at\":null,\"server_version\":\"1.1.0\"," +
            "\"deployment_id\":\"dep-1\",\"role_mapping\":{\"loaded\":true,\"entries\":4,\"hash_prefix\":\"abcd1234\"}}";

        // ---- pinned to the real server sources ----------------------------------------------------------------

        [Fact]
        public void The_wire_names_the_probe_relies_on_exist_in_the_server_sources()
        {
            string system = Fixture("system.rs");
            foreach (string name in new[] { "db_ok", "manifest_ok", "deployment_id", "role_mapping", "loaded", "entries", "token", "role_code" })
            {
                Assert.Contains(name, system, StringComparison.Ordinal);
            }

            string routes = Fixture("routes_mod.rs");
            foreach (string route in new[] { "/api/health", "/api/version", "/api/updates/{filename}", "/api/auth/login", "/api/auth/logout" })
            {
                Assert.Contains(route, routes, StringComparison.Ordinal);
            }

            Assert.Contains("X-PrintWork-Deployment-Id", routes, StringComparison.Ordinal);
            Assert.Contains("X-PrintWork-Client-Version", routes, StringComparison.Ordinal);
            Assert.Contains("error_code", Fixture("error.rs"), StringComparison.Ordinal);
        }

        // ---- health ---------------------------------------------------------------------------------------------

        [Fact]
        public async Task Health_is_read_from_the_forwarded_address_with_the_identity_headers()
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json(HealthJson));
            HealthSnapshot s = await Probe(h).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.True(s.DbOk);
            Assert.True(s.ManifestOk);
            Assert.True(s.RoleMappingLoaded);
            Assert.Equal(4, s.RoleMappingEntries);
            Assert.Equal("abcd1234", s.RoleMappingHashPrefix);
            Assert.Equal("dep-1", s.DeploymentId);
            Assert.Equal("1.1.0", s.Version);

            HttpRequestMessage req = Assert.Single(h.Requests);
            Assert.Equal("http://127.0.0.1:18080/api/health", req.RequestUri!.ToString());
            Assert.Equal("1.1.0", req.Headers.GetValues("X-PrintWork-Client-Version").Single());
            Assert.Equal("dep-1", req.Headers.GetValues("X-PrintWork-Deployment-Id").Single());
            Assert.Equal("deployer-canary", req.Headers.GetValues("X-PrintWork-Device-Id").Single());
        }

        [Fact]
        public async Task Entries_may_be_absent_outside_the_office_network()
        {
            string json = "{\"db_ok\":true,\"manifest_ok\":false,\"role_mapping\":{\"loaded\":false}}";
            var h = new FakeHandler((_, __) => FakeHandler.Json(json));
            HealthSnapshot s = await Probe(h).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.False(s.ManifestOk);
            Assert.False(s.RoleMappingLoaded);
            Assert.Null(s.RoleMappingEntries);
            Assert.Null(s.DeploymentId);
        }

        [Fact]
        public async Task A_version_from_before_role_mapping_was_reported_answers_without_it()
        {
            // The fields of v1.0.0.
            const string json = "{\"status\":\"ok\",\"db_ok\":true,\"manifest_ok\":true,\"manifest_error\":null,\"nas_probe_last_run_at\":null,\"server_version\":\"1.0.0\",\"deployment_id\":\"dep-1\"}";
            HealthSnapshot s = await Probe(new FakeHandler((_, __) => FakeHandler.Json(json))).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.Equal((true, "1.0.0", "dep-1"), (s.DbOk, s.Version, s.DeploymentId));
            Assert.Null(s.RoleMappingLoaded);
        }

        [Theory]
        [InlineData("not json")]
        [InlineData("[]")]
        [InlineData("{}")]
        [InlineData("\"text\"")]
        [InlineData("{\"db_ok\":\"yes\",\"manifest_ok\":true,\"role_mapping\":{\"loaded\":true}}")]
        [InlineData("{\"manifest_ok\":true}")]
        [InlineData("{\"db_ok\":true,\"manifest_ok\":true,\"role_mapping\":null}")]
        [InlineData("{\"db_ok\":true,\"manifest_ok\":true,\"role_mapping\":[]}")]
        [InlineData("{\"db_ok\":true,\"manifest_ok\":true,\"role_mapping\":{\"loaded\":null}}")]
        [InlineData("{\"db_ok\":true,\"manifest_ok\":true,\"role_mapping\":{}}")]
        public async Task A_health_answer_with_missing_or_wrong_fields_fails_instead_of_guessing(string json)
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json(json));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Probe(h).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, ex.Code);
        }

        [Fact]
        public async Task A_bad_status_or_a_zone_without_an_address_is_a_health_failure()
        {
            var bad = new FakeHandler((_, __) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, (await Assert.ThrowsAsync<DeployerException>(() => Probe(bad).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None))).Code);

            var ok = new FakeHandler((_, __) => FakeHandler.Json(HealthJson));
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, (await Assert.ThrowsAsync<DeployerException>(() => Probe(ok).GetHealthAsync(NetworkZone.ExternalInternet, CancellationToken.None))).Code);
            Assert.Empty(ok.Requests);
        }

        [Fact]
        public async Task A_base_address_without_a_trailing_slash_still_reaches_the_api_path()
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json(HealthJson));
            await Probe(h, office: new Uri("http://127.0.0.1:18080/sub")).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.Equal("http://127.0.0.1:18080/sub/api/health", h.Requests.Single().RequestUri!.ToString());
        }

        // ---- canary login --------------------------------------------------------------------------------------

        private const string LoginJson =
            "{\"token\":\"tok-123\",\"expires_at\":\"2026-12-01T00:00:00Z\",\"session_id\":\"s1\",\"deployment_id\":\"dep-1\",\"actor\":{\"username\":\"canary\",\"display_name\":\"Canary\",\"role_code\":\"manager\"}}";

        [Fact]
        public async Task A_good_login_returns_the_role_and_then_logs_out_with_the_bearer_token()
        {
            var h = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("login", StringComparison.Ordinal) ? FakeHandler.Json(LoginJson) : new HttpResponseMessage(HttpStatusCode.OK));
            CanaryResult r = await Probe(h).LoginCanaryAsync(new CanaryAccount("canary", "pw-secret-1"), CancellationToken.None);
            Assert.True(r.LoggedIn);
            Assert.Equal("manager", r.Role);
            Assert.Null(r.ErrorCode);

            Assert.Equal(2, h.Requests.Count);
            Assert.Equal("{\"username\":\"canary\",\"password\":\"pw-secret-1\"}", h.Bodies[0]);
            Assert.Equal("/api/auth/logout", h.Requests[1].RequestUri!.AbsolutePath);
            Assert.Equal("Bearer tok-123", h.Requests[1].Headers.GetValues("Authorization").Single());
            Assert.DoesNotContain("pw-secret-1", h.Requests[0].RequestUri!.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(h.Requests, q => q.Headers.Any(x => x.Value.Any(v => v.Contains("pw-secret-1"))));
        }

        [Fact]
        public async Task A_refused_login_returns_the_server_error_code_and_never_the_password()
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json("{\"error_code\":\"ad_role_unmapped\",\"message\":\"no role\"}", HttpStatusCode.Forbidden));
            CanaryResult r = await Probe(h).LoginCanaryAsync(new CanaryAccount("canary", "pw-secret-1"), CancellationToken.None);
            Assert.False(r.LoggedIn);
            Assert.Null(r.Role);
            Assert.Equal("ad_role_unmapped", r.ErrorCode);
            Assert.Single(h.Requests);
        }

        [Fact]
        public async Task A_refusal_without_a_json_body_falls_back_to_the_http_status()
        {
            var h = new FakeHandler((_, __) => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>") });
            CanaryResult r = await Probe(h).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None);
            Assert.Equal("http_502", r.ErrorCode);
        }

        [Theory]
        [InlineData("{\"token\":\"t\"}")]
        [InlineData("[]")]
        public async Task A_login_answer_without_a_role_is_an_error_and_does_not_include_the_password(string answer)
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json(answer));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Probe(h).LoginCanaryAsync(new CanaryAccount("canary", "pw-secret-1"), CancellationToken.None));
            Assert.Equal(DeployerErrorCode.CanaryFailed, ex.Code);
            Assert.DoesNotContain("pw-secret-1", ex.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_canary_refuses_a_plain_http_address_that_is_not_loopback()
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json(LoginJson));
            HttpServerProbe lan = Probe(h, office: new Uri("http://192.168.1.5:8080"));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => lan.LoginCanaryAsync(new CanaryAccount("canary", "pw-secret-1"), CancellationToken.None));
            Assert.Equal(DeployerErrorCode.CanaryFailed, ex.Code);
            Assert.Empty(h.Requests);

            var tls = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("login", StringComparison.Ordinal) ? FakeHandler.Json(LoginJson) : new HttpResponseMessage(HttpStatusCode.OK));
            Assert.True((await Probe(tls, office: new Uri("https://nas.example:8443")).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None)).LoggedIn);
        }

        [Fact]
        public async Task A_session_opened_by_an_unusable_login_answer_is_still_logged_out()
        {
            var h = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("login", StringComparison.Ordinal) ? FakeHandler.Json("{\"token\":\"tok-9\"}") : new HttpResponseMessage(HttpStatusCode.OK));
            await Assert.ThrowsAsync<DeployerException>(() => Probe(h).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None));
            Assert.Equal("Bearer tok-9", h.Requests.Last().Headers.GetValues("Authorization").Single());
        }

        [Fact]
        public async Task A_timeout_is_a_deployer_error_but_a_real_cancel_stays_a_cancel()
        {
            var slow = new FakeHandler((_, __) => throw new TaskCanceledException("timeout"));
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, (await Assert.ThrowsAsync<DeployerException>(() => Probe(slow).GetHealthAsync(NetworkZone.OfficeLan, CancellationToken.None))).Code);
            Assert.Equal(DeployerErrorCode.CanaryFailed, (await Assert.ThrowsAsync<DeployerException>(() => Probe(slow).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None))).Code);
            Assert.False((await Probe(slow).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None)).Downloaded);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var ok = new FakeHandler((_, __) => FakeHandler.Json(HealthJson));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Probe(ok).GetHealthAsync(NetworkZone.OfficeLan, cts.Token));
        }

        [Fact]
        public async Task A_failing_logout_does_not_fail_the_canary()
        {
            var h = new FakeHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("logout", StringComparison.Ordinal))
                {
                    throw new HttpRequestException("boom");
                }

                return FakeHandler.Json(LoginJson);
            });
            Assert.True((await Probe(h).LoginCanaryAsync(new CanaryAccount("canary", "x"), CancellationToken.None)).LoggedIn);
        }

        [Fact]
        public async Task A_network_error_during_login_is_reported_without_the_password()
        {
            var h = new FakeHandler((_, __) => throw new HttpRequestException("connect pw-secret-1 failed"));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Probe(h).LoginCanaryAsync(new CanaryAccount("canary", "pw-secret-1"), CancellationToken.None));
            Assert.Equal(DeployerErrorCode.CanaryFailed, ex.Code);
            Assert.DoesNotContain("pw-secret-1", ex.ToString(), StringComparison.Ordinal);
        }

        // ---- update download ----------------------------------------------------------------------------------

        private static string Hex(byte[] data)
        {
            using SHA256 sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
        }

        private static (string Xml, RSACryptoServiceProvider Rsa) NewKey()
        {
            // The update check refuses keys under 3072 bits.
            var rsa = new RSACryptoServiceProvider(3072);
            return (rsa.ToXmlString(false), rsa);
        }

        private static string Sign(RSACryptoServiceProvider rsa, string version, string sha) =>
            Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(version + ":" + sha), CryptoConfig.MapNameToOID("SHA256")));

        private static FakeHandler UpdateServer(byte[] package, string version, string sha, string signature, string downloadUrl = "/api/updates/pkg.zip", HttpStatusCode download = HttpStatusCode.OK)
        {
            string versionJson = "{\"latest_version\":\"" + version + "\",\"min_supported_version\":\"1.0.0\",\"filename\":\"pkg.zip\",\"download_url\":\"" + downloadUrl +
                                 "\",\"sha256\":\"" + sha + "\",\"signature\":\"" + signature + "\",\"release_notes\":\"\"}";
            return new FakeHandler((req, _) =>
                req.RequestUri!.AbsolutePath == "/api/version" ? FakeHandler.Json(versionJson) : new HttpResponseMessage(download) { Content = new ByteArrayContent(package) });
        }

        [Fact]
        public async Task A_matching_hash_and_signature_pass_and_leave_no_temp_file()
        {
            byte[] pkg = Encoding.UTF8.GetBytes("package-bytes");
            string sha = Hex(pkg);
            (string xml, RSACryptoServiceProvider rsa) = NewKey();
            using (rsa)
            {
                FakeHandler h = UpdateServer(pkg, "1.1.0", sha, Sign(rsa, "1.1.0", sha));
                HttpServerProbe probe = Probe(h);
                probe.PublicKeyXmlOverride = xml;
                string[] before = Directory.GetFiles(Path.GetTempPath(), "pw-probe-*");
                UpdateProbeResult r = await probe.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
                Assert.True(r.Downloaded);
                Assert.True(r.Sha256Matches);
                Assert.True(r.SignatureValid);
                Assert.Equal("http://127.0.0.1:18080/api/updates/pkg.zip", h.Requests[1].RequestUri!.ToString());
                Assert.Equal(before.Length, Directory.GetFiles(Path.GetTempPath(), "pw-probe-*").Length);
            }
        }

        [Fact]
        public async Task A_wrong_hash_or_signature_is_reported_as_such()
        {
            byte[] pkg = Encoding.UTF8.GetBytes("package-bytes");
            string sha = Hex(pkg);
            (string xml, RSACryptoServiceProvider rsa) = NewKey();
            using (rsa)
            {
                HttpServerProbe wrongSha = Probe(UpdateServer(pkg, "1.1.0", new string('0', 64), Sign(rsa, "1.1.0", new string('0', 64))));
                wrongSha.PublicKeyXmlOverride = xml;
                UpdateProbeResult a = await wrongSha.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
                Assert.True(a.Downloaded);
                Assert.False(a.Sha256Matches);
                Assert.False(a.SignatureValid);

                HttpServerProbe wrongSig = Probe(UpdateServer(pkg, "1.1.0", sha, Sign(rsa, "9.9.9", sha)));
                wrongSig.PublicKeyXmlOverride = xml;
                UpdateProbeResult b = await wrongSig.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
                Assert.True(b.Sha256Matches);
                Assert.False(b.SignatureValid);
            }
        }

        [Fact]
        public async Task The_offered_version_must_be_the_version_that_was_deployed()
        {
            byte[] pkg = Encoding.UTF8.GetBytes("package-bytes");
            string sha = Hex(pkg);
            (string xml, RSACryptoServiceProvider rsa) = NewKey();
            using (rsa)
            {
                FakeHandler h = UpdateServer(pkg, "1.0.0", sha, Sign(rsa, "1.0.0", sha));
                HttpServerProbe probe = Probe(h);
                probe.PublicKeyXmlOverride = xml;
                UpdateProbeResult r = await probe.TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
                Assert.False(r.Downloaded);
                Assert.Single(h.Requests);
            }
        }

        [Theory]
        [InlineData("https://evil.example/pkg.zip")]
        [InlineData("/other/pkg.zip")]
        [InlineData("api/updates/pkg.zip")]
        [InlineData("/api/updates/../auth/login")]
        [InlineData("//evil.example/api/updates/pkg.zip")]
        public async Task A_download_address_outside_the_update_path_is_never_fetched(string url)
        {
            FakeHandler h = UpdateServer(new byte[] { 1 }, "1.1.0", new string('a', 64), "AAAA", url);
            UpdateProbeResult r = await Probe(h).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.False(r.Downloaded);
            Assert.Single(h.Requests);
        }

        [Fact]
        public async Task A_failed_download_or_version_answer_is_a_result_not_an_exception()
        {
            UpdateProbeResult a = await Probe(UpdateServer(new byte[] { 1 }, "1.1.0", new string('a', 64), "AAAA", download: HttpStatusCode.NotFound)).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None);
            Assert.False(a.Downloaded);

            var notJson = new FakeHandler((_, __) => FakeHandler.Json("nope"));
            Assert.False((await Probe(notJson).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None)).Downloaded);

            var down = new FakeHandler((_, __) => throw new HttpRequestException("x"));
            Assert.False((await Probe(down).TryDownloadUpdateAsync(NetworkZone.OfficeLan, CancellationToken.None)).Downloaded);
        }

        [Fact]
        public async Task A_zone_without_an_address_throws_an_update_probe_error()
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json("{}"));
            Assert.Equal(DeployerErrorCode.UpdateProbeFailed, (await Assert.ThrowsAsync<DeployerException>(() => Probe(h).TryDownloadUpdateAsync(NetworkZone.ExternalInternet, CancellationToken.None))).Code);
        }

        // ---- P7 admin GET /api/admin/role-mapping ------------------------------------------------------------

        [Fact]
        public async Task Admin_role_mapping_probe_verifies_revision_hash_entries_and_closes_session()
        {
            string rev = new string('a', 64);
            string hash = new string('b', 64);
            string body = "{\"schema_version\":1,\"updated_utc\":\"2026-12-25T00:00:00Z\",\"revision\":\"" + rev + "\",\"hash\":\"" + hash + "\",\"entries\":[{},{}]}";
            var h = new FakeHandler((req, _) =>
                req.RequestUri!.AbsolutePath.EndsWith("login", StringComparison.Ordinal) ? FakeHandler.Json(LoginJson)
                : req.RequestUri.AbsolutePath.EndsWith("role-mapping", StringComparison.Ordinal) ? FakeHandler.Json(body)
                : new HttpResponseMessage(HttpStatusCode.OK));

            AdminRoleMappingProbeResult r = await Probe(h).VerifyAdminRoleMappingAsync(
                new CanaryAccount("canary", "pw-secret"), new RoleMappingExpectation(rev, hash, 2), CancellationToken.None);
            Assert.True(r.Passed);
            Assert.Equal(3, h.Requests.Count);
            Assert.Equal("/api/admin/role-mapping", h.Requests[1].RequestUri!.AbsolutePath);
            Assert.Equal("Bearer tok-123", h.Requests[1].Headers.GetValues("Authorization").Single());
            Assert.Equal("/api/auth/logout", h.Requests[2].RequestUri!.AbsolutePath);

            // Wrong revision with same entry count fails and still logs out.
            var mismatch = new FakeHandler((req, _) =>
                req.RequestUri!.AbsolutePath.EndsWith("login", StringComparison.Ordinal) ? FakeHandler.Json(LoginJson)
                : req.RequestUri.AbsolutePath.EndsWith("role-mapping", StringComparison.Ordinal) ? FakeHandler.Json(body)
                : new HttpResponseMessage(HttpStatusCode.OK));
            AdminRoleMappingProbeResult bad = await Probe(mismatch).VerifyAdminRoleMappingAsync(
                new CanaryAccount("canary", "pw-secret"), new RoleMappingExpectation(new string('f', 64), hash, 2), CancellationToken.None);
            Assert.False(bad.Passed);
            Assert.Equal("/api/auth/logout", mismatch.Requests.Last().RequestUri!.AbsolutePath);
        }
    }
}
