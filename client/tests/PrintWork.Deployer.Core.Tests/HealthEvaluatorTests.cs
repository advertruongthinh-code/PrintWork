using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class HealthEvaluatorTests
    {
        private const string Id = "11111111-2222-4333-8444-555555555555";

        private static HealthSnapshot H(bool db = true, bool manifest = true, bool loaded = true, int? entries = 3, string? id = Id, string? version = "1.1.0") =>
            new HealthSnapshot(db, manifest, loaded, entries, id, version);

        private static string[] Eval(HealthSnapshot h, DeployMode mode = DeployMode.Upgrade, bool requireManifest = true, string? expectedId = Id)
        {
            var list = HealthEvaluator.Evaluate(h, mode, "1.1.0", 3, expectedId, requireManifest);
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
        [InlineData(true, true, true, 2, "role_mapping.entries")]
        [InlineData(true, true, true, null, "role_mapping.entries")]
        public void Each_field_of_an_upgrade_fails_on_its_own(bool db, bool manifest, bool loaded, int? entries, string expected)
        {
            Assert.Equal(new[] { expected }, Eval(H(db, manifest, loaded, entries)));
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
