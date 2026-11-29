using System;
using System.IO;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class SettingsStoreTests : IDisposable
    {
        private static readonly string Hash = new string('a', 64);
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "pw-settings-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        private SettingsStore Store() => new SettingsStore(_dir);

        private void Put(string file, string json)
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, file), json);
        }

        private static void Invalid(Action action) =>
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(action).Code);

        [Fact]
        public void Without_a_file_the_defaults_apply_and_the_high_risk_switch_is_off()
        {
            DeployerSettings s = Store().LoadSettings();
            Assert.False(s.EnableHighRiskFeatures);
            Assert.Equal("advertruongthinh-code/PrintWork", s.GitHubRepo);
            Assert.Equal("/var/packages/DirectoryServerForWindowsDomain/var/private/sam.ldb", s.SamLdbPath);
            Assert.Empty(s.OfficeLanCidrs);
            Assert.Null(s.ExternalHealthUrl);
        }

        [Fact]
        public void Settings_survive_a_save_and_load()
        {
            var saved = new DeployerSettings(true, "o/r", "/x/sam.ldb", new[] { "192.168.1.0/24" }, "https://pw.example.vn/");
            Store().SaveSettings(saved);
            DeployerSettings s = Store().LoadSettings();
            Assert.True(s.EnableHighRiskFeatures);
            Assert.Equal("o/r", s.GitHubRepo);
            Assert.Equal(new[] { "192.168.1.0/24" }, s.OfficeLanCidrs);
            Assert.Equal("https://pw.example.vn/", s.ExternalHealthUrl);
            Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        }

        [Theory]
        [InlineData("{ \"enable_high_risk_feature\": true }")]
        [InlineData("{ \"enable_high_risk_features\": \"true\" }")]
        [InlineData("{ \"enable_high_risk_features\": true, \"enable_high_risk_features\": false }")]
        [InlineData("{ \"github_repo\": \"no-slash\" }")]
        [InlineData("{ \"github_repo\": \"../x\" }")]
        [InlineData("{ \"github_repo\": \"owner/..\" }")]
        [InlineData("{ \"sam_ldb_path\": \"relative/path\" }")]
        [InlineData("{ \"office_lan_cidrs\": [\"10.0.0.0/4\"] }")]
        [InlineData("{ \"office_lan_cidrs\": \"10.0.0.0/8\" }")]
        [InlineData("{ \"external_health_url\": \"http://pw.example.vn/\" }")]
        [InlineData("[]")]
        [InlineData("not json")]
        [InlineData("")]
        public void A_mistyped_or_unsafe_settings_file_is_rejected_not_half_read(string json)
        {
            Put("settings.json", json);
            Invalid(() => Store().LoadSettings());
        }

        [Fact]
        public void Saving_never_writes_a_file_that_loading_would_refuse()
        {
            var bad = new DeployerSettings(false, "no-slash", "/x", new string[0], null);
            Invalid(() => Store().SaveSettings(bad));
            Assert.False(File.Exists(Path.Combine(_dir, "settings.json")));
            var badCidr = new DeployerSettings(false, "o/r", "/x", new[] { "10.0.0.0/4" }, null);
            Invalid(() => Store().SaveSettings(badCidr));
        }

        [Fact]
        public void No_state_file_means_nothing_was_seen_yet()
        {
            Assert.Null(Store().LoadSeen());
        }

        [Fact]
        public void A_recorded_manifest_is_read_back_as_the_seen_manifest()
        {
            Store().RecordManifest(7, Hash);
            SeenManifest? seen = Store().LoadSeen();
            Assert.Equal(7, seen!.LastSequence);
            Assert.Equal(Hash, seen.LastPayloadSha256);
        }

        [Fact]
        public void Recording_the_same_manifest_again_is_fine_but_an_older_or_conflicting_one_is_a_replay()
        {
            SettingsStore store = Store();
            store.RecordManifest(7, Hash);
            store.RecordManifest(7, Hash);
            store.RecordManifest(8, new string('b', 64));
            Assert.Equal(DeployerErrorCode.ManifestReplay, Assert.Throws<DeployerException>(() => store.RecordManifest(7, Hash)).Code);
            Assert.Equal(DeployerErrorCode.ManifestReplay, Assert.Throws<DeployerException>(() => store.RecordManifest(8, Hash)).Code);
            Assert.Equal(8, store.LoadSeen()!.LastSequence);
        }

        [Theory]
        [InlineData("{ \"last_sequence\": -1, \"last_payload_sha256\": \"HASH\" }")]
        [InlineData("{ \"last_sequence\": 1 }")]
        [InlineData("{ \"last_sequence\": 1, \"last_sequence\": 2, \"last_payload_sha256\": \"HASH\" }")]
        [InlineData("{ \"last_payload_sha256\": \"HASH\" }")]
        [InlineData("{ \"last_sequence\": 1, \"last_payload_sha256\": \"XYZ\" }")]
        [InlineData("{ \"last_sequence\": 1, \"last_payload_sha256\": \"HASH\", \"extra\": 1 }")]
        public void A_damaged_state_file_is_rejected(string json)
        {
            Put("state.json", json.Replace("HASH", Hash));
            Invalid(() => Store().LoadSeen());
        }

        [Fact]
        public void Recording_refuses_a_bad_hash_or_a_negative_sequence()
        {
            Invalid(() => Store().RecordManifest(1, "short"));
            Invalid(() => Store().RecordManifest(-1, Hash));
        }
    }
}
