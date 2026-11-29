using System;
using PrintWork.Deployer.Core.Contracts;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class ContractTests
    {
        [Fact]
        public void RemoteCommand_ToString_never_prints_stdin_or_arguments()
        {
            var cmd = new RemoteCommand("curl", new[] { "--data-binary", "@-" }, "password=hunter2", elevate: true);
            string text = cmd.ToString();
            Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
            Assert.DoesNotContain("data-binary", text, StringComparison.Ordinal);
            Assert.Contains("redacted", text, StringComparison.Ordinal);
        }

        [Fact]
        public void CanaryAccount_ToString_never_prints_the_password()
        {
            var account = new CanaryAccount("tester", "hunter2");
            Assert.DoesNotContain("hunter2", account.ToString(), StringComparison.Ordinal);
            Assert.Contains("tester", account.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void CommandResult_ToString_prints_only_the_exit_code()
        {
            var result = new CommandResult(2, "secret-output", "secret-error");
            Assert.Equal("exit 2", result.ToString());
        }

        [Fact]
        public void RemoteCommand_copies_its_arguments()
        {
            var args = new[] { "a" };
            var cmd = new RemoteCommand("echo", args);
            args[0] = "changed";
            Assert.Equal("a", cmd.Args[0]);
        }

        [Fact]
        public void RemoteCommand_requires_a_program()
        {
            Assert.Throws<ArgumentException>(() => new RemoteCommand(" "));
        }

        private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        private static string Json(string tail = "") =>
            "{\"app_version\":\"1.1.0\",\"schema_version\":6,\"deployment_id\":\"" + BackupFactory.DeploymentId + "\",\"created_utc\":\"2026-11-29T01:02:03Z\"," +
            "\"created_by\":\"admin\",\"reason\":\"pre-upgrade\",\"sha256\":\"" + Sha + "\",\"size\":10,\"integrity_check\":\"ok\"," +
            "\"role_mapping_sha256\":\"" + Sha + "\"" + tail + "}";

        [Fact]
        public void BackupDescriptor_round_trips()
        {
            BackupDescriptor d = BackupDescriptor.Parse(Json());
            Assert.Equal(BackupReason.PreUpgrade, d.Reason);
            Assert.Equal(new DateTime(2026, 11, 29, 1, 2, 3, DateTimeKind.Utc), d.CreatedUtc);
            BackupDescriptor again = BackupDescriptor.Parse(d.ToJson());
            Assert.Equal(d.Sha256, again.Sha256);
            Assert.Equal(d.CreatedUtc, again.CreatedUtc);
            Assert.Equal(d.Size, again.Size);
        }

        [Theory]
        [InlineData("\"app_version\":\"1.1.0\"", "\"app_version\":\"1.1\"")]
        [InlineData("\"app_version\":\"1.1.0\"", "\"app_version\":\"1.1.0-beta.1\"")]
        [InlineData("\"schema_version\":6", "\"schema_version\":6.0")]
        [InlineData("\"schema_version\":6", "\"schema_version\":-1")]
        [InlineData("\"size\":10", "\"size\":\"10\"")]
        [InlineData("\"reason\":\"pre-upgrade\"", "\"reason\":\"other\"")]
        [InlineData("\"created_utc\":\"2026-11-29T01:02:03Z\"", "\"created_utc\":\"2026-11-29 01:02:03\"")]
        [InlineData("\"integrity_check\":\"ok\"", "\"integrity_check\":5")]
        [InlineData("\"deployment_id\":\"3f2a9c1e-7b4d-4e8a-9c3b-1a2b3c4d5e6f\"", "\"deployment_id\":\"\"")]
        [InlineData("\"deployment_id\":\"3f2a9c1e-7b4d-4e8a-9c3b-1a2b3c4d5e6f\"", "\"deployment_id\":\"id-1\"")]
        [InlineData("\"deployment_id\":\"3f2a9c1e-7b4d-4e8a-9c3b-1a2b3c4d5e6f\"", "\"deployment_id\":\"3F2A9C1E-7B4D-4E8A-9C3B-1A2B3C4D5E6F\"")]
        [InlineData("\"deployment_id\":\"3f2a9c1e-7b4d-4e8a-9c3b-1a2b3c4d5e6f\"", "\"deployment_id\":\"3f2a9c1e-7b4d-4e8a-9c3b-1a2b3c4d5e6f\\nX=1\"")]
        public void BackupDescriptor_rejects_bad_fields(string from, string to)
        {
            Assert.Equal(DeployerErrorCode.BackupInvalid, Assert.Throws<DeployerException>(() => BackupDescriptor.Parse(Json().Replace(from, to))).Code);
        }

        [Fact]
        public void BackupDescriptor_rejects_duplicate_keys_missing_fields_and_bad_json()
        {
            Assert.Equal(DeployerErrorCode.BackupInvalid, Assert.Throws<DeployerException>(() => BackupDescriptor.Parse(Json(",\"size\":11"))).Code);
            Assert.Equal(DeployerErrorCode.BackupInvalid, Assert.Throws<DeployerException>(() => BackupDescriptor.Parse(Json().Replace("\"size\":10,", string.Empty))).Code);
            Assert.Equal(DeployerErrorCode.BackupInvalid, Assert.Throws<DeployerException>(() => BackupDescriptor.Parse("[1]")).Code);
            Assert.Equal(DeployerErrorCode.BackupInvalid, Assert.Throws<DeployerException>(() => BackupDescriptor.Parse("{bad")).Code);
            Assert.Equal(DeployerErrorCode.BackupInvalid, Assert.Throws<DeployerException>(() => BackupDescriptor.Parse(null)).Code);
        }

        [Fact]
        public void DeployLock_round_trips_and_a_damaged_lock_is_null()
        {
            var started = new DateTime(2026, 11, 29, 1, 0, 0, 123, DateTimeKind.Utc);
            var l = new DeployLock("pc1", "admin", 42, started, started.AddMinutes(30));
            DeployLock? back = DeployLock.TryParse(l.ToJson());
            Assert.NotNull(back);
            Assert.True(back!.SameOwner(l));
            Assert.Equal(l.ExpiresUtc, back.ExpiresUtc);
            Assert.Null(DeployLock.TryParse("{}"));
            Assert.Null(DeployLock.TryParse(l.ToJson().Replace("Z\"", "\"")));
            Assert.Null(DeployLock.TryParse("not json"));
            Assert.Null(DeployLock.TryParse(null));
        }
    }
}
