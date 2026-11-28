using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class ManifestVerifierTests : IDisposable
    {
        private const string ServerName = "printwork-server-1.1.0.tar.gz";
        private static readonly string Sha = new string('a', 64);

        private readonly RSA _key = RSA.Create(2048);

        public void Dispose() => _key.Dispose();

        private string PublicXml => _key.ToXmlString(false);

        private static PrintWorkSemVer V(string text) => PrintWorkSemVer.Parse(text);

        private string BuildManifest(
            string version = "1.1.0",
            long sequence = 5,
            string minDeployer = "1.1.0",
            string sha = "",
            string? signWith = null,
            long size = 10,
            string? signSha = null)
        {
            string packageSha = sha.Length == 0 ? Sha : sha;
            string payload = DeployManifestPayload.Build(
                signWith ?? version,
                sequence.ToString(CultureInfo.InvariantCulture),
                minDeployer,
                new[] { new PayloadPackage(ServerName, size.ToString(CultureInfo.InvariantCulture), signSha ?? packageSha, "6") });
            byte[] sig = _key.SignData(new UTF8Encoding(false).GetBytes(payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return ManifestJson(version, sequence, minDeployer, packageSha, size, Convert.ToBase64String(sig));
        }

        private static string ManifestJson(string version, long sequence, string minDeployer, string sha, long size, string signature) =>
            "{\"schema_version\":1,\"version\":\"" + version + "\",\"sequence\":" + sequence.ToString(CultureInfo.InvariantCulture)
            + ",\"min_deployer_version\":\"" + minDeployer + "\",\"created_utc\":\"2026-11-29T00:00:00Z\",\"packages\":[{\"name\":\""
            + ServerName + "\",\"size\":" + size.ToString(CultureInfo.InvariantCulture) + ",\"sha256\":\"" + sha
            + "\",\"max_schema_version\":6}],\"signature\":\"" + signature + "\"}";

        [Fact]
        public void Valid_manifest_verifies_and_reports_payload_hash()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            ManifestVerification result = verifier.Verify(BuildManifest(), null);

            Assert.Equal(5, result.Manifest.Sequence);
            Assert.Equal(64, result.PayloadSha256.Length);
            Assert.Equal(6, result.Manifest.FindPackage(ServerName)?.MaxSchemaVersion);
        }

        [Fact]
        public void Signature_from_another_key_is_rejected()
        {
            using var other = RSA.Create(2048);
            var verifier = new ManifestVerifier(other.ToXmlString(false), V("1.1.0"));
            var ex = Assert.Throws<DeployerException>(() => verifier.Verify(BuildManifest(), null));
            Assert.Equal(DeployerErrorCode.ManifestSignatureInvalid, ex.Code);
        }

        [Fact]
        public void Pinned_verifier_rejects_a_manifest_signed_by_a_test_key()
        {
            ManifestVerifier pinned = ManifestVerifier.CreatePinned(V("1.1.0"));
            var ex = Assert.Throws<DeployerException>(() => pinned.Verify(BuildManifest(), null));
            Assert.Equal(DeployerErrorCode.ManifestSignatureInvalid, ex.Code);
        }

        [Fact]
        public void Changed_version_after_signing_is_rejected()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            string json = BuildManifest(version: "1.1.1", signWith: "1.1.0");
            Assert.Equal(DeployerErrorCode.ManifestSignatureInvalid, Assert.Throws<DeployerException>(() => verifier.Verify(json, null)).Code);
        }

        [Fact]
        public void Changed_package_hash_after_signing_is_rejected()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            string json = BuildManifest(sha: new string('b', 64), signSha: Sha);
            Assert.Equal(DeployerErrorCode.ManifestSignatureInvalid, Assert.Throws<DeployerException>(() => verifier.Verify(json, null)).Code);
        }

        [Fact]
        public void Garbage_signature_is_rejected_without_crashing()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            string json = ManifestJson("1.1.0", 5, "1.1.0", Sha, 10, "not base64 !!");
            Assert.Equal(DeployerErrorCode.ManifestSignatureInvalid, Assert.Throws<DeployerException>(() => verifier.Verify(json, null)).Code);
        }

        [Fact]
        public void Lower_sequence_is_a_replay()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            var seen = new SeenManifest(9, new string('0', 64));
            Assert.Equal(DeployerErrorCode.ManifestReplay, Assert.Throws<DeployerException>(() => verifier.Verify(BuildManifest(sequence: 5), seen)).Code);
        }

        [Fact]
        public void Equal_sequence_with_same_content_is_accepted_and_with_other_content_rejected()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            string json = BuildManifest(sequence: 5);
            string hash = verifier.Verify(json, null).PayloadSha256;

            ManifestVerification again = verifier.Verify(json, new SeenManifest(5, hash));
            Assert.Equal(hash, again.PayloadSha256);

            var other = new SeenManifest(5, new string('f', 64));
            Assert.Equal(DeployerErrorCode.ManifestReplay, Assert.Throws<DeployerException>(() => verifier.Verify(json, other)).Code);
        }

        [Fact]
        public void Higher_sequence_is_accepted()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            ManifestVerification r = verifier.Verify(BuildManifest(sequence: 6), new SeenManifest(5, new string('0', 64)));
            Assert.Equal(6, r.Manifest.Sequence);
        }

        [Fact]
        public void Deployer_older_than_min_deployer_version_is_rejected()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.0.0"));
            Assert.Equal(DeployerErrorCode.DeployerTooOld, Assert.Throws<DeployerException>(() => verifier.Verify(BuildManifest(minDeployer: "1.1.0"), null)).Code);
        }

        [Fact]
        public void Release_candidate_deployer_is_older_than_the_final_version()
        {
            var verifier = new ManifestVerifier(PublicXml, V("1.1.0-rc.2"));
            Assert.Equal(DeployerErrorCode.DeployerTooOld, Assert.Throws<DeployerException>(() => verifier.Verify(BuildManifest(minDeployer: "1.1.0"), null)).Code);
        }

        [Theory]
        [InlineData("\"size\":10", "\"size\":1.0")]
        [InlineData("\"size\":10", "\"size\":1e3")]
        [InlineData("\"size\":10", "\"size\":\"10\"")]
        [InlineData("\"sequence\":5", "\"sequence\":\"5\"")]
        [InlineData("\"sequence\":5", "\"sequence\":99999999999999999999")]
        [InlineData("\"max_schema_version\":6", "\"max_schema_version\":6.5")]
        [InlineData("\"name\":\"printwork-server-1.1.0.tar.gz\"", "\"name\":\"bad|name\"")]
        [InlineData("\"schema_version\":1", "\"schema_version\":2")]
        public void Non_integer_or_unsupported_fields_are_rejected(string from, string to)
        {
            string good = BuildManifest();
            string json = good.Replace(from, to);
            Assert.NotEqual(good, json);
            Assert.Equal(DeployerErrorCode.ManifestInvalid, Assert.Throws<DeployerException>(() => DeployManifest.Parse(json)).Code);
        }

        [Fact]
        public void Duplicate_package_names_are_rejected_by_parse()
        {
            string good = BuildManifest();
            int start = good.IndexOf("{\"name\"", StringComparison.Ordinal);
            int end = good.IndexOf("}", start, StringComparison.Ordinal) + 1;
            string entry = good.Substring(start, end - start);
            string json = good.Replace(entry, entry + "," + entry);
            Assert.Equal(DeployerErrorCode.ManifestInvalid, Assert.Throws<DeployerException>(() => DeployManifest.Parse(json)).Code);
        }

        [Fact]
        public void Unknown_top_level_fields_are_ignored_because_the_payload_is_rebuilt()
        {
            string good = BuildManifest();
            string extra = good.Replace("\"created_utc\"", "\"note\":\"x\",\"created_utc\"");
            Assert.Equal(5, new ManifestVerifier(PublicXml, V("1.1.0")).Verify(extra, null).Manifest.Sequence);
        }

        [Fact]
        public void Invalid_json_is_rejected()
        {
            Assert.Equal(DeployerErrorCode.ManifestInvalid, Assert.Throws<DeployerException>(() => DeployManifest.Parse("{")).Code);
            Assert.Equal(DeployerErrorCode.ManifestInvalid, Assert.Throws<DeployerException>(() => DeployManifest.Parse("[]")).Code);
        }

        [Fact]
        public void Package_verification_checks_size_and_hash()
        {
            byte[] content = Encoding.UTF8.GetBytes("server-bytes");
            string hash;
            using (SHA256 sha = SHA256.Create())
            {
                hash = BitConverter.ToString(sha.ComputeHash(content)).Replace("-", string.Empty).ToLowerInvariant();
            }

            var verifier = new ManifestVerifier(PublicXml, V("1.1.0"));
            ManifestVerification manifest = verifier.Verify(BuildManifest(sha: hash, size: content.Length), null);

            ManifestVerifier.VerifyPackage(manifest, ServerName, new MemoryStream(content));

            byte[] changed = Encoding.UTF8.GetBytes("server-bytez");
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, Assert.Throws<DeployerException>(
                () => ManifestVerifier.VerifyPackage(manifest, ServerName, new MemoryStream(changed))).Code);
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, Assert.Throws<DeployerException>(
                () => ManifestVerifier.VerifyPackage(manifest, ServerName, new MemoryStream(content, 0, content.Length - 1))).Code);
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, Assert.Throws<DeployerException>(
                () => ManifestVerifier.VerifyPackage(manifest, "unlisted.zip", new MemoryStream(content))).Code);
        }

        [Fact]
        public void Shared_valid_vectors_build_the_expected_payload_and_hash()
        {
            using JsonDocument doc = TestSupport.LoadFixture("deploy-manifest-vectors.json");
            foreach (JsonElement v in doc.RootElement.GetProperty("valid").EnumerateArray())
            {
                string payload = DeployManifestPayload.Build(
                    v.GetProperty("version").GetString()!,
                    v.GetProperty("sequence").GetString()!,
                    v.GetProperty("min_deployer_version").GetString()!,
                    ReadPackages(v));
                Assert.Equal(v.GetProperty("payload").GetString(), payload);

                using SHA256 sha = SHA256.Create();
                string hex = BitConverter.ToString(sha.ComputeHash(new UTF8Encoding(false).GetBytes(payload)))
                    .Replace("-", string.Empty).ToLowerInvariant();
                Assert.Equal(v.GetProperty("payload_sha256").GetString(), hex);
            }
        }

        [Fact]
        public void Shared_invalid_vectors_are_all_rejected()
        {
            using JsonDocument doc = TestSupport.LoadFixture("deploy-manifest-vectors.json");
            int count = 0;
            foreach (JsonElement v in doc.RootElement.GetProperty("invalid").EnumerateArray())
            {
                count++;
                string name = v.GetProperty("name").GetString()!;
                var ex = Assert.Throws<DeployerException>(() => DeployManifestPayload.Build(
                    v.GetProperty("version").GetString()!,
                    v.GetProperty("sequence").GetString()!,
                    v.GetProperty("min_deployer_version").GetString()!,
                    ReadPackages(v)));
                Assert.True(ex.Code == DeployerErrorCode.ManifestInvalid, name);
            }

            Assert.True(count >= 10);
        }

        private static List<PayloadPackage> ReadPackages(JsonElement vector)
        {
            var list = new List<PayloadPackage>();
            foreach (JsonElement p in vector.GetProperty("packages").EnumerateArray())
            {
                string? max = p.TryGetProperty("max_schema_version", out JsonElement m)
                    ? (m.ValueKind == JsonValueKind.String ? m.GetString() : m.GetRawText())
                    : null;
                list.Add(new PayloadPackage(
                    p.GetProperty("name").GetString()!,
                    p.GetProperty("size").GetString()!,
                    p.GetProperty("sha256").GetString()!,
                    max));
            }

            return list;
        }
    }
}
