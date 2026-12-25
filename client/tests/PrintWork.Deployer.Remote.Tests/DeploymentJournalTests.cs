using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class DeploymentJournalTests
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private const string RunId = "0123456789abcdef0123456789abcdef";
        private const string Checksum = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string Revision = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        private const string RoleHash = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
        private const string DepId = "11111111-1111-4111-8111-111111111111";

        private static DeploymentJournalRecord Sample(
            string intended = "P2",
            string completed = "None",
            bool startRequested = false,
            string runId = RunId) =>
            new DeploymentJournalRecord(
                runId,
                "Upgrade",
                DepId,
                "1.0.0",
                "1.1.0",
                Checksum,
                intended,
                completed,
                startRequested,
                sourceSchemaVersion: 7,
                targetSchemaVersion: 8,
                initiallyRunning: true,
                backupId: "printwork-db-1.0.0-s7-20261225T000000Z.sqlite",
                snapshotFolder: "20261225T000000Z",
                roleMappingRevision: Revision,
                roleMappingHash: RoleHash,
                roleMappingEntries: 3,
                updatedUtc: "2026-12-25T00:00:00Z");

        private static DeploymentJournal Journal(FakeSshSession ssh)
        {
            var layout = new NasLayout(Home, "/volume1");
            return new DeploymentJournal(new NasShell(ssh, layout, new RemoteCapabilities()), layout);
        }

        [Fact]
        public async Task Write_uses_atomic_temp_write_fsync_rename_and_dir_sync_with_no_content_in_argv()
        {
            var stored = new Dictionary<string, string>(StringComparer.Ordinal);
            var ssh = new FakeSshSession(c =>
            {
                if (c.Program == "sh" && c.Args[1] == NasShell.WriteStateScript)
                {
                    stored[c.Args[3]] = c.Stdin ?? string.Empty;
                    return FakeSshSession.Ok();
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].StartsWith("[ -e \"$1\" ] || exit 3; head", StringComparison.Ordinal))
                {
                    return stored.TryGetValue(c.Args[3], out string? text) ? FakeSshSession.Ok(text) : FakeSshSession.Exit(3);
                }

                return FakeSshSession.Ok();
            });

            DeploymentJournal journal = Journal(ssh);
            DeploymentJournalRecord rec = Sample("P6", "P5", startRequested: true);
            await journal.WriteIntentAsync(rec, CancellationToken.None);

            // What the script does is proven in a real shell (StateScriptTests); here only what it is given.
            RemoteCommand write = ssh.Commands.Single(c => c.Program == "sh" && c.Args[1] == NasShell.WriteStateScript);
            Assert.True(write.Elevate);
            Assert.Equal(new[] { Home + "/deploy-state/journal-" + RunId + ".json", SnapshotService.ComputeRevision(rec.ToJson()), "0", "0" }, write.Args.Skip(3).ToArray());
            Assert.DoesNotContain(Checksum, string.Join(" ", write.Args), StringComparison.Ordinal);
            Assert.NotNull(write.Stdin);

            DeploymentJournalRecord? loaded = await journal.ReadAsync(RunId, CancellationToken.None);
            Assert.NotNull(loaded);
            Assert.Equal(RunId, loaded!.RunId);
            Assert.Equal("P6", loaded.IntendedPhase);
            Assert.Equal("P5", loaded.CompletedPhase);
            Assert.True(loaded.StartRequested);
            Assert.Equal(7, loaded.SourceSchemaVersion);
            Assert.Equal(8, loaded.TargetSchemaVersion);
            Assert.Equal(Revision, loaded.RoleMappingRevision);
            Assert.Equal(RoleHash, loaded.RoleMappingHash);
            Assert.Equal(3, loaded.RoleMappingEntries);
            Assert.False(loaded.IsTerminal);
        }

        [Fact]
        public async Task Sync_or_write_failure_throws_immediately_and_leaves_previous_journal_intact()
        {
            var ssh = new FakeSshSession(c =>
                c.Program == "sh" && c.Args[1] == NasShell.WriteStateScript
                    ? FakeSshSession.Exit(1)
                    : FakeSshSession.Ok());

            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(
                () => Journal(ssh).WriteIntentAsync(Sample("P3", "P2"), CancellationToken.None));
            Assert.Equal(DeployerErrorCode.StepFailed, ex.Code);
        }

        [Fact]
        public void Inconsistent_or_corrupt_journal_is_rejected()
        {
            // Completed phase ahead of intended phase.
            Assert.Throws<DeployerException>(() => Sample(intended: "P3", completed: "P5"));

            // start_requested before P6.
            Assert.Throws<DeployerException>(() => Sample(intended: "P5", completed: "P4", startRequested: true));

            // Aborted after start_requested is forbidden.
            Assert.Throws<DeployerException>(() => Sample(intended: "Aborted", completed: "Aborted", startRequested: true));

            // Invalid JSON or missing required fields.
            Assert.Throws<DeployerException>(() => DeploymentJournalRecord.Parse("{bad"));
            Assert.Throws<DeployerException>(() => DeploymentJournalRecord.Parse("{\"schema_version\":2}"));
            Assert.Throws<DeployerException>(() => DeploymentJournalRecord.Parse(string.Empty));
        }

        [Fact]
        public void StartRequested_is_monotonic_across_updates_and_never_terminal_when_unrecovered()
        {
            DeploymentJournalRecord p6 = Sample("P6", "P5", startRequested: true);
            DeploymentJournalRecord manual = p6.WithUpdate("NeedsManualRecovery", "P5", startRequested: false);
            Assert.True(manual.StartRequested);
            Assert.False(manual.IsTerminal);

            DeploymentJournalRecord done = p6.WithUpdate("Done", "Done");
            Assert.True(done.StartRequested);
            Assert.True(done.IsTerminal);

            DeploymentJournalRecord abortedPreP6 = Sample("P4", "P3", startRequested: false).WithUpdate("Aborted", "Aborted");
            Assert.False(abortedPreP6.StartRequested);
            Assert.True(abortedPreP6.IsTerminal);
        }

        [Fact]
        public void A_run_is_only_resolved_with_a_name_and_a_reason_and_keeps_its_evidence()
        {
            DeploymentJournalRecord stuck = Sample("NeedsManualRecovery", "P6", startRequested: true);
            DeploymentJournalRecord closed = DeploymentJournalRecord.Parse(stuck.Resolve("owner@pc", "new-version-kept", new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc)).ToJson());
            Assert.True(closed.IsTerminal);
            Assert.Equal(("owner@pc", "new-version-kept", "P6", true, "2026-12-26T00:00:00Z"), (closed.ResolvedBy, closed.Resolution, closed.CompletedPhase, closed.StartRequested, closed.UpdatedUtc));

            Assert.Throws<DeployerException>(() => stuck.Resolve(" ", "new-version-kept", DateTime.UtcNow));
            Assert.Throws<DeployerException>(() => stuck.Resolve("owner@pc", string.Empty, DateTime.UtcNow));
            Assert.Throws<DeployerException>(() => DeploymentJournalRecord.Parse(stuck.ToJson().Replace("\"NeedsManualRecovery\"", "\"Resolved\"")));
        }

        [Fact]
        public async Task FindIncompleteJournals_returns_mid_phase_and_manual_recovery_runs_and_ignores_terminal_runs()
        {
            string doneId = "11111111111111111111111111111111";
            string stuckId = "22222222222222222222222222222222";
            var files = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Home + "/deploy-state/journal-" + doneId + ".json"] = Sample("Done", "Done", true, doneId).ToJson(),
                [Home + "/deploy-state/journal-" + stuckId + ".json"] = Sample("NeedsManualRecovery", "P6", true, stuckId).ToJson(),
            };

            var ssh = new FakeSshSession(c =>
            {
                if (c.Program == "sh" && c.Args.Count > 1 && c.Args[1].Contains("ls -1A"))
                {
                    return FakeSshSession.Ok("deploy.log\njournal-" + doneId + ".json\njournal-" + stuckId + ".json\n");
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].Contains("head -c"))
                {
                    return files.TryGetValue(c.Args[3], out string? content) ? FakeSshSession.Ok(content) : FakeSshSession.Exit(3);
                }

                return FakeSshSession.Ok();
            });

            // Restart twice: both inspections see the unfinished post-P6 journal and never assume success.
            IReadOnlyList<DeploymentJournalRecord> first = await Journal(ssh).FindIncompleteJournalsAsync(CancellationToken.None);
            IReadOnlyList<DeploymentJournalRecord> second = await Journal(ssh).FindIncompleteJournalsAsync(CancellationToken.None);

            Assert.Single(first);
            Assert.Equal(stuckId, first[0].RunId);
            Assert.True(first[0].StartRequested);
            Assert.Single(second);
            Assert.Equal(stuckId, second[0].RunId);
        }

        [Fact]
        public async Task FindIncompleteJournals_throws_on_corrupt_journal_file()
        {
            string badId = "33333333333333333333333333333333";
            var ssh = new FakeSshSession(c =>
            {
                if (c.Program == "sh" && c.Args.Count > 1 && c.Args[1].Contains("ls -1A"))
                {
                    return FakeSshSession.Ok("journal-" + badId + ".json\n");
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].Contains("head -c"))
                {
                    return FakeSshSession.Ok("{corrupt");
                }

                return FakeSshSession.Ok();
            });

            await Assert.ThrowsAsync<DeployerException>(() => Journal(ssh).FindIncompleteJournalsAsync(CancellationToken.None));
        }

        [Fact]
        public void Serialized_journal_contains_no_credential_fields()
        {
            string json = Sample("P6", "P5", startRequested: true).ToJson();
            Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret", json, StringComparison.OrdinalIgnoreCase);
        }
    }
}
