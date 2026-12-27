using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class DbBackupServiceTests
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        private const string Id = "11111111-1111-4111-8111-111111111111";
        private const string Name = "printwork-db-1.0.0-s7-20261129T130000Z.sqlite";
        private const string Docker = "/usr/local/bin/docker";
        private static readonly DateTime Now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);

        private sealed class FakeNas
        {
            public bool Database { get; set; } = true;

            public bool Running { get; set; } = true;

            public bool RoleMapping { get; set; } = true;

            public bool ImageMissing { get; set; }

            public bool FinalExists { get; set; }

            public string Schema { get; set; } = "7";

            public string? CopiedSchema { get; set; }

            public string LiveDeploymentId { get; set; } = Id;

            public string? CopiedDeploymentId { get; set; }

            public string PendingIntentCount { get; set; } = "0";

            public string Integrity { get; set; } = "ok";

            public int BackupExit { get; set; }

            public CommandResult Answer(RemoteCommand c)
            {
                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].StartsWith("[ -e \"$1\" ] && exit 0", StringComparison.Ordinal))
                {
                    string path = c.Args[3];
                    bool missing = (path.EndsWith("printwork.db", StringComparison.Ordinal) && !Database)
                        || (path.EndsWith("role-mapping.json", StringComparison.Ordinal) && !RoleMapping)
                        || (path.EndsWith(".partial", StringComparison.Ordinal))
                        || (path.EndsWith(".sqlite", StringComparison.Ordinal) && !FinalExists);
                    return missing ? FakeSshSession.Exit(3) : FakeSshSession.Ok();
                }

                if (c.Program == Docker)
                {
                    if (c.Args[0] == "image")
                    {
                        return ImageMissing ? FakeSshSession.Exit(1) : FakeSshSession.Ok("sha256:abc\n");
                    }

                    if (c.Args[0] == "inspect")
                    {
                        return FakeSshSession.Ok(Running ? "true\n" : "false\n");
                    }

                    bool isBackupTarget = c.Args.Any(a => a.Contains(".partial?"));
                    if (c.Args.Contains("PRAGMA user_version;"))
                    {
                        return FakeSshSession.Ok((isBackupTarget && CopiedSchema is not null ? CopiedSchema : Schema) + "\n");
                    }

                    if (c.Args.Any(a => a.StartsWith("SELECT deployment_id", StringComparison.Ordinal)))
                    {
                        return FakeSshSession.Ok((isBackupTarget && CopiedDeploymentId is not null ? CopiedDeploymentId : LiveDeploymentId) + "\n");
                    }

                    if (c.Args.Any(a => a.Contains("role_mapping_change")))
                    {
                        return FakeSshSession.Ok(PendingIntentCount + "\n");
                    }

                    if (c.Args.Contains("PRAGMA integrity_check;"))
                    {
                        return FakeSshSession.Ok(Integrity + "\n");
                    }

                    return BackupExit == 0 ? FakeSshSession.Ok() : FakeSshSession.Exit(BackupExit);
                }

                if (c.Program == "sha256sum")
                {
                    return FakeSshSession.Ok(Hash + "  " + c.Args[0] + "\n");
                }

                if (c.Program == "sh" && c.Args.Count > 1 && c.Args[1].Contains("wc -c"))
                {
                    return FakeSshSession.Ok("4096\n");
                }

                return FakeSshSession.Ok();
            }
        }

        private static DbBackupService Service(FakeSshSession ssh, string createdBy = "owner@pc")
        {
            var layout = new NasLayout(Home, "/volume1");
            var caps = new RemoteCapabilities();
            return new DbBackupService(ssh, new NasShell(ssh, layout, caps), new SshRemoteFileSystem(ssh), layout, new DockerCommands(caps), 1026, 100, () => Now, createdBy);
        }

        [Theory]
        [InlineData("10", true)]
        [InlineData("9", false)]
        [InlineData("11", false)]
        public async Task A_staged_backup_must_hold_the_schema_it_was_recorded_with(string held, bool accepted)
        {
            var ssh = new FakeSshSession(new FakeNas { Schema = held }.Answer);
            Task<string> Stage() => Service(ssh).StageBackupAsync("printwork-server:1.0.0", Name, Hash, Home + "/data/.restore-1.sqlite", Id, 10, CancellationToken.None);
            if (accepted)
            {
                Assert.Equal(Hash, await Stage());
                return;
            }

            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(Stage);
            Assert.Equal(DeployerErrorCode.BackupInvalid, ex.Code);
            Assert.DoesNotContain(ssh.Commands, c => c.Args.Any(a => a.Contains("journal_mode")));
        }

        [Fact]
        public async Task A_running_server_is_backed_up_inside_its_container_and_the_descriptor_comes_last()
        {
            var nas = new FakeNas();
            var ssh = new FakeSshSession(nas.Answer);
            string? name = await Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None);
            Assert.Equal(Name, name);

            RemoteCommand backup = ssh.Commands.First(c => c.Program == Docker && c.Args.Count > 0 && c.Args[0] == "exec" && c.Args.Last().StartsWith(".backup", StringComparison.Ordinal));
            Assert.Equal(".backup '/backup/" + Name + ".partial'", backup.Args.Last());
            Assert.Contains("printwork-server", backup.Args);
            Assert.DoesNotContain(ssh.Commands, c => c.Program == Docker && c.Args.Contains("run"));

            // Checked as a partial file first, renamed only after the checks, and the descriptor comes last.
            int shaAt = ssh.Commands.FindIndex(c => c.Program == "sha256sum" && c.Args[0].EndsWith(Name + ".partial", StringComparison.Ordinal));
            int moveAt = ssh.Commands.FindIndex(c => c.Program == "sh" && c.Args.Count == 5 && c.Args[1].Contains("[ ! -e"));
            int descriptorAt = ssh.Commands.FindIndex(c => c.Program == "sh" && c.Args.Count == 8 && c.Args[7].EndsWith(".json", StringComparison.Ordinal));
            Assert.True(shaAt > 0 && moveAt > shaAt && descriptorAt > moveAt);
            Assert.Equal(new[] { Home + "/backup/" + Name + ".partial", Home + "/backup/" + Name }, ssh.Commands[moveAt].Args.Skip(3).ToArray());

            var file = WrittenFiles.Of(ssh).Single();
            Assert.Equal(Home + "/backup/" + Name + ".json", file.Target);
            Assert.Equal("0640", file.Mode);
            BackupDescriptor d = BackupDescriptor.Parse(file.Content);
            Assert.Equal(("1.0.0", 7, Id, "ok", Hash, 4096L, "owner@pc", BackupReason.PreUpgrade), (d.AppVersion, d.SchemaVersion, d.DeploymentId, d.IntegrityCheck, d.Sha256, d.Size, d.CreatedBy, d.Reason));
            Assert.Equal(Hash, d.RoleMappingSha256);
            Assert.Equal(Now, d.CreatedUtc);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public async Task A_finished_backup_is_only_ever_opened_read_only_so_checking_it_cannot_change_it(bool running, bool noImage)
        {
            var nas = new FakeNas { Running = running };
            var ssh = new FakeSshSession(c => c.Program == "sqlite3" ? nas.Answer(new RemoteCommand(Docker, new[] { "run" }.Concat(c.Args).ToArray())) : nas.Answer(c));
            Assert.Equal(Name, await Service(ssh).BackUpAsync("1.0.0", Id, noImage ? null : "printwork-server:1.0.0", BackupReason.Manual, CancellationToken.None));

            RemoteCommand[] checks = ssh.Commands.Where(c => c.Args.Any(a => a.Contains(Name + ".partial?"))).ToArray();
            Assert.Equal(2, checks.Length);
            Assert.All(checks, c => Assert.Contains(c.Args, a => a.StartsWith("file:/", StringComparison.Ordinal) && a.EndsWith("?mode=ro&immutable=1", StringComparison.Ordinal)));
            Assert.All(checks.Where(c => c.Args[0] == "run" && c.Program == Docker), c => Assert.Equal(Home + "/backup:/backup:ro", c.Args[c.Args.ToList().IndexOf("-v") + 1]));
            Assert.All(checks.Where(c => c.Args[0] == "run" && c.Program == Docker), c => Assert.Single(c.Args, a => a == "-v"));
        }

        [Fact]
        public async Task A_stopped_server_is_backed_up_from_a_throwaway_container_with_no_network()
        {
            var nas = new FakeNas { Running = false };
            var ssh = new FakeSshSession(nas.Answer);
            Assert.Equal(Name, await Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreDelete, CancellationToken.None));
            RemoteCommand backup = ssh.Commands.First(c => c.Program == Docker && c.Args.Contains("run") && c.Args.Last().StartsWith(".backup", StringComparison.Ordinal));
            Assert.Contains("--network", backup.Args);
            Assert.Contains("none", backup.Args);
            Assert.Contains("printwork-server:1.0.0", backup.Args);
            Assert.Contains(Home + "/backup:/backup", backup.Args);
            Assert.Contains("never", backup.Args);
            Assert.DoesNotContain(ssh.Commands, c => c.Program == Docker && c.Args.Count > 0 && c.Args[0] == "exec");
        }

        [Fact]
        public async Task Without_a_database_there_is_nothing_to_back_up()
        {
            var nas = new FakeNas { Database = false };
            var ssh = new FakeSshSession(nas.Answer);
            Assert.Null(await Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));
            Assert.Single(ssh.Commands);
        }

        [Fact]
        public async Task A_failed_integrity_check_a_failed_backup_or_a_bad_schema_leaves_no_backup_and_no_descriptor()
        {
            foreach (FakeNas nas in new[] { new FakeNas { Integrity = "database disk image is malformed" }, new FakeNas { BackupExit = 1 } })
            {
                var ssh = new FakeSshSession(nas.Answer);
                DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));
                Assert.Equal(DeployerErrorCode.BackupInvalid, ex.Code);
                RemoteCommand last = ssh.Commands.Last();
                Assert.Equal("rm", last.Program);
                Assert.Equal(new[] { "-f", Home + "/backup/" + Name + ".partial" }, last.Args);
                Assert.DoesNotContain(ssh.Commands, c => c.Program == "sh" && c.Args.Count == 5 && c.Args[1].Contains("[ ! -e"));
                Assert.Empty(WrittenFiles.Of(ssh));
            }

            var badSchema = new FakeSshSession(new FakeNas { Schema = "abc" }.Answer);
            await Assert.ThrowsAsync<DeployerException>(() => Service(badSchema).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));
            Assert.DoesNotContain(badSchema.Commands, c => c.Program == "rm");
        }

        [Fact]
        public async Task A_backup_with_the_same_name_is_never_replaced()
        {
            var ssh = new FakeSshSession(new FakeNas { FinalExists = true }.Answer);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.BackupInvalid, ex.Code);
            Assert.DoesNotContain(ssh.Commands, c => c.Program == "rm" || (c.Program == Docker && c.Args.Last().StartsWith(".backup", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task A_stopped_server_without_its_image_stops_before_any_backup_command()
        {
            var ssh = new FakeSshSession(new FakeNas { Running = false, ImageMissing = true }.Answer);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.BackupInvalid, ex.Code);
            Assert.DoesNotContain(ssh.Commands, c => c.Program == Docker && c.Args.Contains("run"));
        }

        [Fact]
        public async Task A_cancelled_backup_removes_its_partial_file_and_never_a_finished_one()
        {
            using var cts = new CancellationTokenSource();
            var nas = new FakeNas();
            var ssh = new FakeSshSession(c =>
            {
                if (c.Program == Docker && c.Args.Count > 0 && c.Args[0] == "exec" && c.Args.Last().StartsWith(".backup", StringComparison.Ordinal))
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }

                return nas.Answer(c);
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, cts.Token));
            RemoteCommand last = ssh.Commands.Last();
            Assert.Equal("rm", last.Program);
            Assert.Equal(new[] { "-f", Home + "/backup/" + Name + ".partial" }, last.Args);
        }

        [Fact]
        public async Task A_missing_role_mapping_is_recorded_as_the_hash_of_nothing()
        {
            var ssh = new FakeSshSession(new FakeNas { RoleMapping = false }.Answer);
            await Service(ssh).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.Manual, CancellationToken.None);
            Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", BackupDescriptor.Parse(WrittenFiles.Of(ssh).Single().Content).RoleMappingSha256);
        }

        [Theory]
        [InlineData("we\"ird\\user\u00e9", "we_ird_user_")]
        [InlineData("   ", "deployer")]
        public async Task The_author_name_in_the_descriptor_is_cleaned(string createdBy, string expected)
        {
            var ssh = new FakeSshSession(new FakeNas().Answer);
            await Service(ssh, createdBy).BackUpAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.Manual, CancellationToken.None);
            Assert.Equal(expected, BackupDescriptor.Parse(WrittenFiles.Of(ssh).Single().Content).CreatedBy);
        }

        [Fact]
        public async Task The_running_check_reads_the_docker_answer()
        {
            Assert.True(await Service(new FakeSshSession(new FakeNas { Running = true }.Answer)).IsServerRunningAsync(CancellationToken.None));
            Assert.False(await Service(new FakeSshSession(new FakeNas { Running = false }.Answer)).IsServerRunningAsync(CancellationToken.None));

            // A container that does not exist is not running; any other failure (a refused sudo, for example) is an error, not an answer.
            Assert.False(await Service(new FakeSshSession(_ => FakeSshSession.WithStderr(1, string.Empty, "Error: No such object: printwork-server"))).IsServerRunningAsync(CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Service(new FakeSshSession(_ => FakeSshSession.Exit(1))).IsServerRunningAsync(CancellationToken.None));
        }

        [Fact]
        public async Task Stopped_verified_backup_reads_deployment_id_and_schema_from_backup_and_checks_v8_intent()
        {
            // Running server is rejected on the P3 stopped-server path.
            var running = new FakeNas { Running = true };
            await Assert.ThrowsAsync<DeployerException>(() =>
                Service(new FakeSshSession(running.Answer)).BackUpStoppedVerifiedAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));

            // Stopped v8 with pending role_mapping_change intent is rejected.
            var pending = new FakeNas { Running = false, Schema = "8", PendingIntentCount = "1" };
            DeployerException exIntent = await Assert.ThrowsAsync<DeployerException>(() =>
                Service(new FakeSshSession(pending.Answer)).BackUpStoppedVerifiedAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));
            Assert.Contains("role_mapping_change", exIntent.Message, StringComparison.Ordinal);

            // Stopped v7 does not query role_mapping_change table.
            var v7 = new FakeNas { Running = false, Schema = "7" };
            var v7Ssh = new FakeSshSession(v7.Answer);
            DbBackupVerified? verified7 = await Service(v7Ssh).BackUpStoppedVerifiedAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None);
            Assert.NotNull(verified7);
            Assert.Equal(Id, verified7!.DeploymentId);
            Assert.Equal(7, verified7.SchemaVersion);
            Assert.DoesNotContain(v7Ssh.Commands, c => c.Args.Any(a => a.Contains("role_mapping_change")));

            // Stopped v8 with 0 pending intent succeeds and writes descriptor from verified backup facts.
            var v8 = new FakeNas { Running = false, Schema = "8", PendingIntentCount = "0" };
            var v8Ssh = new FakeSshSession(v8.Answer);
            DbBackupVerified? verified8 = await Service(v8Ssh).BackUpStoppedVerifiedAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None);
            Assert.NotNull(verified8);
            Assert.Equal(8, verified8!.SchemaVersion);
            Assert.Contains(v8Ssh.Commands, c => c.Args.Any(a => a.Contains("role_mapping_change")));

            // Backup copy with mismatched deployment_id is rejected before descriptor is written.
            var mismatch = new FakeNas { Running = false, Schema = "8", CopiedDeploymentId = "22222222-2222-4222-8222-222222222222" };
            var mismatchSsh = new FakeSshSession(mismatch.Answer);
            await Assert.ThrowsAsync<DeployerException>(() =>
                Service(mismatchSsh).BackUpStoppedVerifiedAsync("1.0.0", Id, "printwork-server:1.0.0", BackupReason.PreUpgrade, CancellationToken.None));
            Assert.Empty(WrittenFiles.Of(mismatchSsh));
        }
    }
}
