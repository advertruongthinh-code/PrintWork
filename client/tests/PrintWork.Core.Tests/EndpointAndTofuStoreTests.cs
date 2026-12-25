using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class EndpointAndTofuStoreTests
    {
        [Theory]
        [InlineData("10.0.0.10", "https://10.0.0.10:8443")]
        [InlineData("192.168.1.10", "https://192.168.1.10:8443")]
        [InlineData("10.0.0.10:8443/", "https://10.0.0.10:8443")]
        [InlineData("nas-hq.local", "https://nas-hq.local:8443")]
        [InlineData("pw.truongthinhads.vn", "https://pw.truongthinhads.vn")]
        [InlineData("https://pw.truongthinhads.vn/", "https://pw.truongthinhads.vn")]
        [InlineData("https://10.0.0.10", "https://10.0.0.10:8443")]
        [InlineData("10.0.0.10:443", "https://10.0.0.10:443")]
        [InlineData("https://10.0.0.10:443", "https://10.0.0.10:443")]
        [InlineData("127.0.0.1", "https://127.0.0.1:8443")]
        [InlineData("http://nas.local/ui?q=sample", "https://nas.local:8443")]
        public void TryNormalizeEndpointOrigin_Applies_AutoHttps_And_Port_Rules(
            string raw,
            string expected)
        {
            Assert.True(LocalConfigStore.TryNormalizeEndpointOrigin(raw, out string normalized));
            Assert.Equal(expected, normalized);
        }

        [Fact]
        public void ResetUserEndpointsToDefault_Restores_Three_Company_Defaults_And_Preserves_TofuPins()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);

            string pinFixture = new string('A', 64);
            store.SaveTofuPin("10.0.0.10:8443", pinFixture);
            var initial = store.LoadUserEndpoints();
            Assert.Equal(3, initial.Count);

            initial.Add(new UserEndpointEntry
            {
                Id = "custom-1",
                Label = "Test Custom",
                BaseUrl = "10.0.0.99",
            });
            store.SaveUserEndpoints(initial);
            Assert.Equal(4, store.LoadUserEndpoints().Count);

            var reset = store.ResetUserEndpointsToDefault();
            Assert.Equal(3, reset.Count);
            Assert.Contains(reset, e => e.BaseUrl == "https://10.0.0.10:8443");
            Assert.Contains(reset, e => e.BaseUrl == "https://192.168.1.10:8443");
            Assert.Contains(reset, e => e.BaseUrl == "https://pw.truongthinhads.vn");

            Assert.True(store.TryGetTofuPin("10.0.0.10:8443", out TofuPinEntry? pin));
            Assert.NotNull(pin);
            Assert.Equal(pinFixture, pin!.CertSha256);
            Assert.Throws<InvalidOperationException>(() => store.SaveTofuPin("10.0.0.10:8443", new string('B', 64)));
            Assert.Throws<ArgumentException>(() => store.SaveTofuPin("nas.local:8443", "not-a-sha256"));
            Assert.Throws<ArgumentException>(() => store.SaveTofuPin("public.example.test:443", pinFixture));
            Assert.True(store.TryGetTofuPin("10.0.0.10:8443", out TofuPinEntry? retained));
            Assert.Equal(pinFixture, retained!.CertSha256);
        }

        [Fact]
        public void HandEditedSnakeCaseAndLegacyEndpointsLoadWithoutSubstitutingBlankUrls()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            File.WriteAllText(store.EndpointsPath, "{\"schema_version\":1,\"endpoints\":[" +
                "{\"id\":\"duplicate\",\"label\":\"First\",\"base_url\":\"10.0.0.2:443\"}," +
                "{\"Id\":\"duplicate\",\"Label\":\"Second\",\"BaseUrl\":\"nas.local\"}," +
                "{\"id\":\"blank\",\"base_url\":\"\"}]}");

            var endpoints = store.LoadUserEndpoints();
            Assert.Equal(2, endpoints.Count);
            Assert.NotEqual(endpoints[0].Id, endpoints[1].Id);
            Assert.Equal("https://10.0.0.2:443", endpoints[0].BaseUrl);
            Assert.Equal("https://nas.local:8443", endpoints[1].BaseUrl);
            store.SaveUserEndpoints(endpoints);
            Assert.Contains("\"base_url\"", File.ReadAllText(store.EndpointsPath));
            Assert.Equal("https://10.0.0.2:443", store.LoadUserEndpoints()[0].BaseUrl);
        }

        [Fact]
        public void LoadUserEndpoints_Recovers_Defaults_When_EndpointsJson_Is_Corrupted_Or_Empty()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            File.WriteAllText(store.EndpointsPath, "{not-valid-json");

            var recovered = store.LoadUserEndpoints();
            Assert.Equal(3, recovered.Count);
            Assert.Throws<ArgumentException>(() => store.SaveUserEndpoints(Array.Empty<UserEndpointEntry>()));
        }

        [Fact]
        public void SelfSignedLanIpSanRequiresExplicitPinAndRejectsReplacement()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "custom", BaseUrl = "10.1.2.3" } });
            var catalog = new ConfiguredEndpointCatalog(
                TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            TrustedEndpoint endpoint = Assert.Single(catalog.Endpoints);
            using var original = CreateLanCertificate();
            using var replacement = CreateLanCertificate();
            string? observed = null;

            Assert.False(CertificatePinValidator.ValidateCertificate(endpoint, original, null, store,
                (_, offer) => observed = offer.CertSha256));
            Assert.Equal(CertificatePinValidator.ComputeCertificateSha256Hex(original), observed);
            Assert.False(store.TryGetTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), out _));

            store.SaveTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), observed!);
            Assert.True(CertificatePinValidator.ValidateCertificate(endpoint, original, null, store));
            Assert.False(CertificatePinValidator.ValidateCertificate(endpoint, replacement, null, store));
        }

        [Fact]
        public void FirstUseTrustNeedsAnIpOrBuiltInHostAndIgnoresPinsUnderOtherNames()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            Assert.True(store.AllowsFirstUseTrust("10.1.2.3"));
            Assert.True(store.AllowsFirstUseTrust("10.0.0.10"));
            Assert.False(store.AllowsFirstUseTrust("nas"));
            Assert.False(store.AllowsFirstUseTrust("nas.local"));
            Assert.False(store.AllowsFirstUseTrust("nas.internal"));
            Assert.Throws<ArgumentException>(() => store.SaveTofuPin("nas.local:8443", new string('A', 64)));

            // A pin saved earlier under a DNS name must not block the shipped IP endpoints.
            File.WriteAllText(store.TofuPinsPath,
                "{\"schema_version\":1,\"pins\":{\"localhost:8443\":{\"cert_sha256\":\"" + new string('A', 64) + "\"}}}");
            Assert.True(store.AllowsFirstUseTrust("127.0.0.1"));
            Assert.True(store.AllowsFirstUseTrust("10.0.0.10"));
            Assert.False(store.AllowsFirstUseTrust("localhost"));
            Assert.False(store.AllowsFirstUseTrust("nas.local"));
            store.SaveTofuPin("127.0.0.1:9443", new string('B', 64));
            Assert.True(store.TryGetTofuPin("127.0.0.1:9443", out _));
        }

        [Fact]
        public void LocalNameEndpointGetsNoFirstUseOffer()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "custom", BaseUrl = "nas.local" } });
            var catalog = new ConfiguredEndpointCatalog(
                TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            TrustedEndpoint endpoint = Assert.Single(catalog.Endpoints);
            using var cert = CreateLanCertificate("nas.local");
            bool offered = false;

            Assert.False(CertificatePinValidator.ValidateCertificate(endpoint, cert, null, store, (_, _) => offered = true));
            Assert.False(offered);
        }

        private static X509Certificate2 CreateLanCertificate(string? dnsName = null)
        {
            using var key = RSA.Create();
            key.KeySize = 2048;
            var request = new CertificateRequest("CN=lan-fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            if (dnsName is null)
            {
                san.AddIpAddress(IPAddress.Parse("10.1.2.3"));
            }
            else
            {
                san.AddDnsName(dnsName);
            }
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        [Theory]
        [InlineData("10.0.0.10", true)]
        [InlineData("192.168.1.10", true)]
        [InlineData("172.16.5.2", true)]
        [InlineData("nas-hq.local", true)]
        [InlineData("pw.truongthinhads.vn", false)]
        public void CertificatePinValidator_IsLanHost_Classifies_Lan_Vs_Public(string host, bool expectedLan)
        {
            Assert.Equal(expectedLan, CertificatePinValidator.IsLanHost(host));
        }
    }
}
