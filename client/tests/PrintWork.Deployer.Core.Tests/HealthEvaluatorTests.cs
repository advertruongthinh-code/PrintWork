using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class HealthEvaluatorTests
    {
        private const string Id = "11111111-2222-4333-8444-555555555555";
        private const string HashPrefix = "abcd1234";

        private static HealthSnapshot H(
            bool db = true,
            bool manifest = true,
            bool? loaded = true,
            int? entries = 3,
            string? id = Id,
            string? version = "1.1.0",
            string? hashPrefix = HashPrefix) =>
            new HealthSnapshot(db, manifest, loaded, entries, id, version, hashPrefix);

        private static string[] Eval(
            HealthSnapshot h,
            DeployMode mode = DeployMode.Upgrade,
            bool requireManifest = true,
            string? expectedId = Id,
            string? expectedHashPrefix = HashPrefix)
        {
            var list = HealthEvaluator.Evaluate(h, mode, "1.1.0", 3, expectedId, requireManifest, expectedHashPrefix);
            return System.Linq.Enumerable.ToArray(list);
        }

        [Fact]
        public void A_healthy_upgrade_has_no_failures()
        {
            Assert.Empty(Eval(H()));
        }

        [Theory]
        [InlineData(false, true, true, 3, "db_ok")]
        [InlineData(true, false, true, 3, "manifest_ok")]
        [InlineData(true, true, false, 3, "role_mapping.loaded")]
        [InlineData(true, true, null, 3, "role_mapping.loaded")]
        [InlineData(true, true, true, 2, "role_mapping.entries")]
        [InlineData(true, true, true, null, "role_mapping.entries")]
        public void Each_field_of_an_upgrade_fails_on_its_own(bool db, bool manifest, bool? loaded, int? entries, string expected)
        {
            Assert.Equal(new[] { expected }, Eval(H(db, manifest, loaded, entries)));
        }

        [Fact]
        public void Same_entry_count_with_changed_role_fails_hash_prefix()
        {
            string before = RoleMappingFile.Parse(
                "{\"schema_version\":1,\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-1001\",\"kind\":\"group\",\"role\":\"manager\"}," +
                "{\"sid\":\"S-1-5-21-1-2-3-1002\",\"kind\":\"group\",\"role\":\"operator\"}]}").CanonicalHash().Substring(0, 8);
            string after = RoleMappingFile.Parse(
                "{\"schema_version\":1,\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-1001\",\"kind\":\"group\",\"role\":\"manager\"}," +
                "{\"sid\":\"S-1-5-21-1-2-3-1002\",\"kind\":\"group\",\"role\":\"coordinator\"}]}").CanonicalHash().Substring(0, 8);
            Assert.NotEqual(before, after);

            HealthSnapshot snap = new HealthSnapshot(true, true, true, 2, Id, "1.1.0", after);
            var failed = HealthEvaluator.Evaluate(snap, DeployMode.Upgrade, "1.1.0", 2, Id, true, before);
            Assert.Equal(new[] { "role_mapping.hash_prefix" }, System.Linq.Enumerable.ToArray(failed));
        }

        [Fact]
        public void Different_entry_count_and_changed_hash_report_both_failures()
        {
            HealthSnapshot snap = H(entries: 4, hashPrefix: "deadbeef");
            Assert.Equal(new[] { "role_mapping.entries", "role_mapping.hash_prefix" }, Eval(snap));
        }

        [Fact]
        public void Missing_hash_prefix_fails_when_expected()
        {
            Assert.Equal(new[] { "role_mapping.hash_prefix" }, Eval(H(hashPrefix: null)));
        }

        [Fact]
        public void A_wrong_or_missing_version_fails()
        {
            Assert.Equal(new[] { "version" }, Eval(H(version: "1.0.0")));
            Assert.Equal(new[] { "version" }, Eval(H(version: null)));
        }

        [Fact]
        public void Bootstrap_before_the_manifest_exists_does_not_need_manifest_ok()
        {
            Assert.Empty(Eval(H(manifest: false), DeployMode.Bootstrap, requireManifest: false));
            Assert.Equal(new[] { "manifest_ok" }, Eval(H(manifest: false), DeployMode.Bootstrap, requireManifest: true));
        }

        [Fact]
        public void Bootstrap_needs_a_matching_deployment_id_but_upgrade_only_checks_a_known_one()
        {
            Assert.Equal(new[] { "deployment_id" }, Eval(H(id: "other"), DeployMode.Bootstrap));
            Assert.Equal(new[] { "deployment_id" }, Eval(H(id: null), DeployMode.Bootstrap));
            Assert.Equal(new[] { "deployment_id" }, Eval(H(), DeployMode.Bootstrap, expectedId: null));
            Assert.Empty(Eval(H(id: null), DeployMode.Upgrade, expectedId: null));
            Assert.Equal(new[] { "deployment_id" }, Eval(H(id: "other"), DeployMode.Upgrade));
        }
    }
}
