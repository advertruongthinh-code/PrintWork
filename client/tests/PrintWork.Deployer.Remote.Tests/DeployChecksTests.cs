using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class DeployChecksTests
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private const string Docker = "/usr/local/bin/docker";
        private const string ManagerSid = "S-1-5-21-1111111111-2222222222-3333333333-1105";
        private const string OperatorSid = "S-1-5-21-1111111111-2222222222-3333333333-1106";
        private const string ProbeOk = "PW_XUATFILE_READ=ok\nPW_SANXUAT_WRITE=ok\nPW_FICLONE=ok\nPW_DATA_WRITE=ok\nPW_DATA_READ=ok\n";
        private const string AclOk = "Linux ACL (not directory):\n[0] group:printwork-workshop:allow:r-x---a-R-c---:fd--\n";

        private static readonly string GroupsLdif =
            "dn: CN=Managers,OU=BENTRE,DC=adver-tt,DC=local\nsAMAccountName: Managers\nobjectSid: " + ManagerSid + "\n\n" +
            "dn: CN=Operators,OU=BENTRE,DC=adver-tt,DC=local\nsAMAccountName: Operators\nobjectSid: " + OperatorSid + "\n\n";

        private static string Mapping(params string[] sidsAndRoles)
        {
            var entries = new List<string>();
            for (int i = 0; i < sidsAndRoles.Length; i += 2)
            {
                entries.Add("{\"sid\":\"" + sidsAndRoles[i] + "\",\"kind\":\"group\",\"role\":\"" + sidsAndRoles[i + 1] + "\",\"display_name_snapshot\":\"snap" + i + "\"}");
            }

            return "{\"schema_version\":1,\"entries\":[" + string.Join(",", entries) + "]}";
        }

        private static DeployRequest Request(DeployMode mode = DeployMode.Upgrade)
        {
            string Entry(string name) => "{\"name\":\"" + name + "\",\"size\":5,\"sha256\":\"" + new string('a', 64) + "\"";
            string json = "{\"schema_version\":1,\"version\":\"1.1.0\",\"sequence\":7,\"min_deployer_version\":\"1.0.0\",\"created_utc\":\"2026-11-29T00:00:00Z\",\"packages\":["
                + Entry("printwork-server-1.1.0.tar.gz") + ",\"max_schema_version\":8}," + Entry("printwork-thumbs-1.1.0.tar.gz") + "},"
                + Entry("PrintWork-Portable-1.1.0-x64.zip") + "}," + Entry("release-manifest.json") + "}],\"signature\":\"AAAA\"}";
            var verified = new ManifestVerification(DeployManifest.Parse(json), new string('a', 64));
            return new DeployRequest(
                new ModeDecision(mode, mode == DeployMode.Upgrade ? DeploymentIdSource.KeepFromEnv : DeploymentIdSource.Generate),
                verified, "printwork-server-1.1.0.tar.gz", "PrintWork-Portable-1.1.0-x64.zip",
                mode == DeployMode.Upgrade ? "1.0.0" : null, mode == DeployMode.Upgrade ? "1.0.0" : null, null, "1.1.0", false, 2, "manager",
                mode == DeployMode.Upgrade ? "11111111-1111-4111-8111-111111111111" : null, false, false);
        }

        // A scripted DS923+: every folder and package exists unless it is listed in Missing.
        private sealed class Nas
        {
            public HashSet<string> Missing { get; } = new HashSet<string>(StringComparer.Ordinal);

            public bool SshWorks { get; set; } = true;

            public string Groups { get; set; } = GroupsLdif;

            public bool DirectoryFails { get; set; }

            public bool CanMakeProbeSource { get; set; } = true;

            public string? ExistingFile { get; set; } = Home + "/../x";

            public string ProbeStdout { get; set; } = ProbeOk;

            public int DockerExit { get; set; }

            public string Tailscale { get; set; } = "100.111.97.82  workshop-nas  user  linux  -\n";

            public int TailscaleExit { get; set; }

            public bool RemoveFails { get; set; }

            public string? ExistingMapping { get; set; }

            public bool CancelOnCreate { get; set; }

            public int PackageExit { get; set; } = -1;

            public int AutoCloseExit { get; set; }

            public CommandResult Answer(RemoteCommand c)
            {
                if (c.Program == "true")
                {
                    return SshWorks ? FakeSshSession.Ok() : FakeSshSession.Exit(255);
                }

                if (c.Program == "sh")
                {
                    string script = c.Args[1];
                    string path = c.Args[3];
                    if (script == NasShell.ReadAutoCloseScript)
                    {
                        return FakeSshSession.Exit(AutoCloseExit);
                    }

                    if (script.StartsWith("[ -d", StringComparison.Ordinal))
                    {
                        return PackageExit >= 0 && path.StartsWith("/var/packages", StringComparison.Ordinal)
                            ? FakeSshSession.Exit(PackageExit)
                            : FakeSshSession.Exit(Missing.Contains(path) ? 3 : 0);
                    }

                    if (script.StartsWith("[ -e", StringComparison.Ordinal))
                    {
                        return ExistingMapping is null ? FakeSshSession.Exit(3) : FakeSshSession.Ok(ExistingMapping);
                    }

                    if (script.Contains("mkdir -m 0755"))
                    {
                        if (CancelOnCreate)
                        {
                            throw new OperationCanceledException();
                        }

                        return CanMakeProbeSource ? FakeSshSession.Ok() : FakeSshSession.Exit(1);
                    }

                    if (script.Contains("for f in"))
                    {
                        return ExistingFile is null ? FakeSshSession.Exit(3) : FakeSshSession.Ok(ExistingFile + "\n");
                    }

                    if (script.Contains("rmdir"))
                    {
                        return RemoveFails ? FakeSshSession.Exit(1) : FakeSshSession.Ok();
                    }
                }

                if (c.Program.EndsWith("ldbsearch", StringComparison.Ordinal))
                {
                    if (DirectoryFails)
                    {
                        return FakeSshSession.Exit(255);
                    }

                    return c.Args.Contains("(objectClass=group)") ? FakeSshSession.Ok(Groups) : FakeSshSession.Ok();
                }

                if (c.Program == Docker && c.Args[0] == "run")
                {
                    return FakeSshSession.Exit(DockerExit, DockerExit == 0 ? ProbeStdout : string.Empty);
                }

                if (c.Program.EndsWith("tailscale", StringComparison.Ordinal))
                {
                    return FakeSshSession.Exit(TailscaleExit, Tailscale);
                }

                return FakeSshSession.Exit(127);
            }
        }

        private static DeployChecks Checks(FakeSshSession ssh, FakeSshSession? workshop, string? mapping = null, Action<EnvSettings>? env = null)
        {
            var e = new EnvSettings { WorkshopProxyTailscaleIp = "100.111.97.82" };
            env?.Invoke(e);
            return new DeployChecks(ssh, workshop, new RemoteCapabilities(), new NasLayout(Home, "/volume1"), new DeployOperationsOptions { Env = e, RoleMappingJson = mapping });
        }

        private static async Task<CheckReport> Preflight(Nas nas, string? mapping = null, DeployMode? mode = null)
        {
            var ssh = new FakeSshSession(nas.Answer);
            DeployMode resolved = mode ?? (mapping is null ? DeployMode.Upgrade : DeployMode.Bootstrap);
            return await Checks(ssh, null, mapping).PreflightAsync(Request(resolved), CancellationToken.None);
        }

        // ---- P1 ------------------------------------------------------------------------------------------

        [Fact]
        public async Task Upgrade_mode_rejects_non_null_role_mapping_json_in_preflight()
        {
            var ssh = new FakeSshSession(new Nas().Answer);
            CheckReport r = await Checks(ssh, null, Mapping(ManagerSid, "manager")).PreflightAsync(Request(DeployMode.Upgrade), CancellationToken.None);
            Assert.True(r.IsBlocked);
            Assert.Contains(r.Errors, e => e.Contains("Upgrade"));
            Assert.Empty(ssh.Commands);
        }

        [Fact]
        public async Task A_healthy_nas_with_a_resolvable_mapping_passes_preflight_cleanly()
        {
            CheckReport r = await Preflight(new Nas(), Mapping(ManagerSid, "manager", OperatorSid, "operator"));
            Assert.Empty(r.Errors);
            Assert.Empty(r.Warnings);
        }

        [Fact]
        public async Task A_nas_that_does_not_answer_over_ssh_stops_at_once_with_one_error()
        {
            var nas = new Nas { SshWorks = false };
            CheckReport r = await Preflight(nas);
            Assert.Single(r.Errors);
            Assert.True(r.IsBlocked);
        }

        [Theory]
        [InlineData(4, DeployerErrorCode.AutoCloseInvalid)]
        [InlineData(1, DeployerErrorCode.StepFailed)]
        public async Task An_automatic_closing_value_that_is_invalid_or_unreadable_stops_the_preflight(int exit, DeployerErrorCode code)
        {
            Assert.Equal(code, (await Assert.ThrowsAsync<DeployerException>(() => Preflight(new Nas { AutoCloseExit = exit }))).Code);
        }

        [Fact]
        public async Task A_missing_base_package_blocks_except_tailscale_which_only_warns()
        {
            var nas = new Nas();
            nas.Missing.Add("/var/packages/ContainerManager");
            nas.Missing.Add("/var/packages/Docker");
            nas.Missing.Add("/var/packages/DirectoryServerForWindowsDomain");
            nas.Missing.Add("/var/packages/Tailscale");
            CheckReport r = await Preflight(nas);
            Assert.Equal(2, r.Errors.Count);
            Assert.Contains(r.Errors, e => e.Contains("Container Manager"));
            Assert.Contains(r.Errors, e => e.Contains("Directory Server"));
            Assert.Contains(r.Warnings, w => w.Contains("Tailscale"));
        }

        [Fact]
        public async Task The_older_docker_package_name_counts_as_container_manager()
        {
            var nas = new Nas();
            nas.Missing.Add("/var/packages/ContainerManager");
            Assert.Empty((await Preflight(nas)).Errors);
        }

        [Fact]
        public async Task Missing_folders_and_folders_outside_the_volume_root_block()
        {
            var nas = new Nas();
            nas.Missing.Add("/volume1/SanXuat");
            CheckReport r = await Preflight(nas);
            Assert.Contains(r.Errors, e => e.Contains("/volume1/SanXuat"));

            var ssh = new FakeSshSession(new Nas().Answer);
            CheckReport outside = await Checks(ssh, null, null, e => e.SanXuatHostDir = "/volume2/SanXuat").PreflightAsync(Request(), CancellationToken.None);
            Assert.Contains(outside.Errors, e => e.Contains("inside /volume1"));
        }

        [Fact]
        public async Task A_mapping_without_a_resolvable_manager_blocks_and_an_orphan_sid_only_warns()
        {
            CheckReport none = await Preflight(new Nas(), Mapping("S-1-5-21-9-9-9-500", "manager", OperatorSid, "operator"));
            Assert.Contains(none.Errors, e => e.Contains("no manager entry resolves"));
            Assert.Contains(none.Warnings, w => w.Contains("snap0"));

            CheckReport orphan = await Preflight(new Nas(), Mapping(ManagerSid, "manager", "S-1-5-21-9-9-9-501", "operator"));
            Assert.Empty(orphan.Errors);
            Assert.Contains(orphan.Warnings, w => w.Contains("snap2"));
        }

        [Fact]
        public async Task A_directory_that_cannot_be_read_leaves_the_sids_unchecked_with_a_warning_only()
        {
            CheckReport r = await Preflight(new Nas { DirectoryFails = true }, Mapping(ManagerSid, "manager"));
            Assert.Empty(r.Errors);
            Assert.Contains(r.Warnings, w => w.Contains("were not checked"));

            CheckReport garbled = await Preflight(new Nas { Groups = "dn: CN=X\nobjectSid: not-a-sid\n\n" }, Mapping(ManagerSid, "manager"));
            Assert.Empty(garbled.Errors);
            Assert.Contains(garbled.Warnings, w => w.Contains("were not checked"));
        }

        [Fact]
        public async Task An_invalid_mapping_blocks_and_no_mapping_skips_the_directory_query()
        {
            CheckReport bad = await Preflight(new Nas(), "{\"schema_version\":1,\"entries\":[]}");
            Assert.Contains(bad.Errors, e => e.StartsWith("the role mapping is not valid", StringComparison.Ordinal));

            var ssh = new FakeSshSession(new Nas().Answer);
            await Checks(ssh, null, null).PreflightAsync(Request(), CancellationToken.None);
            Assert.DoesNotContain(ssh.Commands, c => c.Program.EndsWith("ldbsearch", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Without_a_new_mapping_the_one_already_on_the_nas_is_checked_against_the_directory()
        {
            var gone = new Nas { ExistingMapping = Mapping("S-1-5-21-9-9-9-500", "manager") };
            CheckReport r = await Preflight(gone);
            Assert.Contains(r.Errors, e => e.Contains("no manager entry resolves"));

            var fine = new Nas { ExistingMapping = Mapping(ManagerSid, "manager") };
            Assert.Empty((await Preflight(fine)).Errors);
        }

        [Fact]
        public async Task A_package_check_that_cannot_decide_blocks_for_required_packages_and_warns_for_tailscale()
        {
            CheckReport r = await Preflight(new Nas { PackageExit = 1 });
            Assert.Contains(r.Errors, e => e.Contains("Container Manager") && e.Contains("could not be checked"));
            Assert.Contains(r.Errors, e => e.Contains("Directory Server") && e.Contains("could not be checked"));
            Assert.Contains(r.Warnings, w => w.Contains("Tailscale"));
        }

        [Fact]
        public async Task A_folder_setting_that_is_not_a_safe_path_is_a_finding_and_not_a_crash()
        {
            var ssh = new FakeSshSession(new Nas().Answer);
            CheckReport r = await Checks(ssh, null, null, e => e.SanXuatHostDir = "/volume1/..").PreflightAsync(Request(), CancellationToken.None);
            Assert.True(r.IsBlocked);
        }

        [Fact]
        public async Task Preflight_changes_nothing_on_the_nas()
        {
            var ssh = new FakeSshSession(new Nas().Answer);
            await Checks(ssh, null, Mapping(ManagerSid, "manager")).PreflightAsync(Request(DeployMode.Bootstrap), CancellationToken.None);
            Assert.DoesNotContain(ssh.Commands, c => c.Program == Docker);
            Assert.All(ssh.Commands.Where(c => c.Program == "sh"), c => Assert.True(c.Args[1].StartsWith("[ -d", StringComparison.Ordinal) || c.Args[1].StartsWith("[ -e", StringComparison.Ordinal)
                || c.Args[1] == NasShell.ReadAutoCloseScript));
        }

        // ---- P4 probe ------------------------------------------------------------------------------------

        [Fact]
        public async Task A_passing_probe_runs_in_a_throwaway_container_as_the_server_account_and_cleans_up_after_itself()
        {
            var nas = new Nas();
            var ssh = new FakeSshSession(nas.Answer);
            CheckReport r = await Checks(ssh, null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Empty(r.Errors);
            Assert.Empty(r.Warnings);

            RemoteCommand run = ssh.Commands.Single(c => c.Program == Docker);
            Assert.Contains("--network", run.Args);
            Assert.Equal("none", run.Args[run.Args.ToList().IndexOf("--network") + 1]);
            Assert.Equal("1026:100", run.Args[run.Args.ToList().IndexOf("--user") + 1]);
            Assert.Contains("/volume1:/mnt/volume1", run.Args);
            Assert.Contains("printwork-server:1.1.0", run.Args);
            Assert.Contains(run.Args, a => System.Text.RegularExpressions.Regex.IsMatch(a,
                "SRC=/mnt/volume1/XuatFile/\\.pw-probe-src-[0-9a-f]{32}/src") &&
                System.Text.RegularExpressions.Regex.IsMatch(a, "/mnt/volume1/SanXuat/\\.pw-probe-[0-9a-f]{16};"));
            Assert.Contains(run.Args, a => a.Contains("ls -A /mnt/volume1/XuatFile ") && a.Contains("/data/printwork.db"));
            Assert.DoesNotContain(run.Args, a => a.Contains("$$"));

            // The hidden source folder is made first and removed last.
            int make = ssh.Commands.FindIndex(c => c.Program == "sh" && c.Args[1].Contains("mkdir"));
            int dockerAt = ssh.Commands.IndexOf(run);
            int remove = ssh.Commands.FindLastIndex(c => c.Program == "sh" && c.Args[1].StartsWith("case", StringComparison.Ordinal) && c.Args[1].Contains("rmdir"));
            Assert.True(make < dockerAt && dockerAt < remove);
            Assert.Equal(ssh.Commands[make].Args[3], ssh.Commands[remove].Args[3]);
            Assert.DoesNotContain("rm -rf", ssh.Commands[remove].Args[1]);
        }

        [Fact]
        public async Task A_failed_clone_or_write_blocks_with_a_plain_reason()
        {
            var nas = new Nas { ProbeStdout = "PW_XUATFILE_READ=ok\nPW_SANXUAT_WRITE=ok\nPW_FICLONE=fail\nPW_DATA_WRITE=ok\nPW_DATA_READ=ok\n" };
            CheckReport clone = await Checks(new FakeSshSession(nas.Answer), null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Contains(clone.Errors, e => e.Contains("FICLONE") && e.Contains("Btrfs"));

            var write = new Nas { ProbeStdout = "PW_XUATFILE_READ=fail\nPW_SANXUAT_WRITE=fail\nPW_FICLONE=fail\nPW_DATA_WRITE=fail\nPW_DATA_READ=fail\n" };
            CheckReport r = await Checks(new FakeSshSession(write.Answer), null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.True(r.Errors.Count >= 3, string.Join("|", r.Errors));
            Assert.Contains(r.Errors, e => e.Contains("DataAndBackup"));
            Assert.Contains(r.Errors, e => e.Contains("XuatFile"));
            Assert.DoesNotContain(r.Errors, e => e.Contains("FICLONE"));

            // Only the clone failed: one error naming the clone, and no second "missing read" for the same cause.
            Assert.Single(clone.Errors);
        }

        [Fact]
        public async Task A_borrowed_source_that_cannot_be_read_only_warns()
        {
            var nas = new Nas
            {
                CanMakeProbeSource = false,
                ExistingFile = "/volume1/XuatFile/sample.pdf",
                ProbeStdout = "PW_XUATFILE_READ=fail\nPW_SANXUAT_WRITE=ok\nPW_FICLONE=ok\nPW_DATA_WRITE=ok\nPW_DATA_READ=ok\n",
            };
            CheckReport r = await Checks(new FakeSshSession(nas.Answer), null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Empty(r.Errors);
            Assert.Contains(r.Warnings, w => w.Contains("XuatFile"));
        }

        [Fact]
        public async Task A_cancelled_creation_still_removes_the_hidden_folder_and_the_cancel_is_not_hidden()
        {
            var nas = new Nas { CancelOnCreate = true };
            var ssh = new FakeSshSession(nas.Answer);
            await Assert.ThrowsAsync<OperationCanceledException>(() => Checks(ssh, null).ProbePermissionsAsync(Request(), CancellationToken.None));
            Assert.Contains(ssh.Commands, c => c.Program == "sh" && c.Args[1].StartsWith("case", StringComparison.Ordinal) && !c.Args[1].Contains("mkdir"));
        }

        [Fact]
        public async Task A_half_made_folder_is_removed_even_when_the_creation_reports_failure()
        {
            var ssh = new FakeSshSession(new Nas { CanMakeProbeSource = false, ExistingFile = null }.Answer);
            await Checks(ssh, null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Contains(ssh.Commands, c => c.Program == "sh" && c.Args[1].StartsWith("case", StringComparison.Ordinal) && !c.Args[1].Contains("mkdir"));
        }

        [Fact]
        public async Task A_probe_container_that_does_not_start_is_an_error_and_the_hidden_folder_is_still_removed()
        {
            var nas = new Nas { DockerExit = 125 };
            var ssh = new FakeSshSession(nas.Answer);
            CheckReport r = await Checks(ssh, null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Contains(r.Errors, e => e.Contains("probe container did not run"));
            Assert.Contains(ssh.Commands, c => c.Program == "sh" && c.Args[1].StartsWith("case", StringComparison.Ordinal) && !c.Args[1].Contains("mkdir"));
        }

        [Fact]
        public async Task Without_the_right_to_create_in_xuatfile_an_existing_file_is_the_source_with_a_warning()
        {
            var nas = new Nas { CanMakeProbeSource = false, ExistingFile = "/volume1/XuatFile/sample.pdf" };
            var ssh = new FakeSshSession(nas.Answer);
            CheckReport r = await Checks(ssh, null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Empty(r.Errors);
            Assert.Contains(r.Warnings, w => w.Contains("an existing file was used"));
            Assert.Contains(ssh.Commands.Single(c => c.Program == Docker).Args, a => a.Contains("SRC=/mnt/volume1/XuatFile/sample.pdf"));
        }

        [Fact]
        public async Task Without_any_source_file_the_probe_is_skipped_with_a_warning_and_no_container_runs()
        {
            var nas = new Nas { CanMakeProbeSource = false, ExistingFile = null };
            var ssh = new FakeSshSession(nas.Answer);
            CheckReport r = await Checks(ssh, null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Empty(r.Errors);
            Assert.Contains(r.Warnings, w => w.Contains("did not run"));
            Assert.DoesNotContain(ssh.Commands, c => c.Program == Docker);
        }

        [Fact]
        public async Task An_existing_file_outside_xuatfile_is_never_used_and_a_stuck_hidden_folder_is_reported()
        {
            var nas = new Nas { CanMakeProbeSource = false, ExistingFile = "/etc/passwd" };
            CheckReport r = await Checks(new FakeSshSession(nas.Answer), null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Contains(r.Warnings, w => w.Contains("did not run"));

            var stuck = new Nas { RemoveFails = true };
            CheckReport s = await Checks(new FakeSshSession(stuck.Answer), null).ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Contains(s.Warnings, w => w.Contains("could not be removed"));
        }

        [Fact]
        public async Task Folders_outside_the_volume_root_are_refused_before_anything_is_touched()
        {
            var ssh = new FakeSshSession(new Nas().Answer);
            CheckReport r = await Checks(ssh, null, null, e => e.XuatFileHostDir = "/volume2/XuatFile").ProbePermissionsAsync(Request(), CancellationToken.None);
            Assert.Contains(r.Errors, e => e.Contains("inside /volume1"));
            Assert.Empty(ssh.Commands);
        }

        // ---- P10 -----------------------------------------------------------------------------------------

        private static FakeSshSession Workshop(bool shareOk = true, int aclExit = 0, string acl = AclOk, int shareToolExit = 0) =>
            new FakeSshSession(c =>
            {
                if (c.Program == "sh")
                {
                    return FakeSshSession.Exit(shareOk ? 0 : 3);
                }

                return c.Program.EndsWith("synoshare", StringComparison.Ordinal)
                    ? FakeSshSession.Exit(shareToolExit)
                    : c.Program.EndsWith("synoacltool", StringComparison.Ordinal) ? FakeSshSession.Exit(aclExit, acl) : FakeSshSession.Exit(127);
            });

        [Fact]
        public async Task Without_a_session_to_the_ds918_the_check_warns_and_does_not_block()
        {
            CheckReport r = await Checks(new FakeSshSession(new Nas().Answer), null).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Empty(r.Errors);
            Assert.Contains(r.Warnings, w => w.Contains("DS918+ was not checked"));
        }

        [Fact]
        public async Task Workshop_smb_fallback_checks_only_the_configured_peer_and_reports_unverified_acl()
        {
            var nas = new Nas();
            var ssh = new FakeSshSession(command => command.Program == "sh" && command.Args[1].Contains("nc -z")
                ? FakeSshSession.Ok() : nas.Answer(command));
            CheckReport report = await Checks(ssh, null).CheckWorkshopNasAsync(Request(), CancellationToken.None);

            Assert.Empty(report.Errors);
            Assert.Contains(report.Warnings, warning => warning.Contains("SMB port is reachable") && warning.Contains("ACL remain unverified"));
            RemoteCommand probe = Assert.Single(ssh.Commands, command => command.Program == "sh");
            Assert.False(probe.Elevate);
            Assert.Equal("100.111.97.82", probe.Args[3]);
        }

        [Fact]
        public async Task Complete_probe_requires_successful_container_exit_and_all_typed_results()
        {
            var failed = new Nas { DockerExit = 125 };
            var missing = new Nas { ProbeStdout = "PW_XUATFILE_READ=ok\nPW_SANXUAT_WRITE=ok\nPW_FICLONE=ok\n" };
            foreach (Nas nas in new[] { failed, missing })
            {
                CheckReport report = await Checks(new FakeSshSession(nas.Answer), null)
                    .ProbePermissionsAsync("1.1.0", requireComplete: true, CancellationToken.None);
                Assert.True(report.IsBlocked);
            }
        }

        [Fact]
        public async Task A_healthy_ds918_passes_and_is_only_read()
        {
            FakeSshSession ws = Workshop();
            CheckReport r = await Checks(new FakeSshSession(new Nas().Answer), ws).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Empty(r.Errors);
            Assert.Empty(r.Warnings);
            Assert.Contains("--get", ws.Commands.Single(c => c.Program.EndsWith("synoshare", StringComparison.Ordinal)).Args);
            Assert.Contains("-get", ws.Commands.Single(c => c.Program.EndsWith("synoacltool", StringComparison.Ordinal)).Args);
        }

        [Fact]
        public async Task A_missing_share_blocks_and_an_unreadable_or_empty_acl_only_warns()
        {
            DeployChecks nas = Checks(new FakeSshSession(new Nas().Answer), Workshop(shareOk: false));
            CheckReport noShare = await nas.CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Contains(noShare.Errors, e => e.Contains("SanXuat is not defined"));

            // A failing synoshare call (sudo refused, tool missing) says nothing about the share, so it only warns.
            CheckReport toolFails = await Checks(new FakeSshSession(new Nas().Answer), Workshop(shareToolExit: 126)).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Empty(toolFails.Errors);
            Assert.Contains(toolFails.Warnings, w => w.Contains("definition"));

            CheckReport unreadable = await Checks(new FakeSshSession(new Nas().Answer), Workshop(aclExit: 1)).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Empty(unreadable.Errors);
            Assert.Contains(unreadable.Warnings, w => w.Contains("could not be read"));

            CheckReport empty = await Checks(new FakeSshSession(new Nas().Answer), Workshop(acl: "Linux ACL (not directory):\n")).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Contains(empty.Warnings, w => w.Contains("has no entries"));

            CheckReport noRead = await Checks(new FakeSshSession(new Nas().Answer), Workshop(acl: "Linux ACL (not directory):\n[0] user:admin:allow:-w------------:fd--\n"))
                .CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Contains(noRead.Warnings, w => w.Contains("read access"));
        }

        [Fact]
        public async Task The_tailscale_peer_is_only_ever_a_warning()
        {
            var absent = new Nas { Tailscale = "100.1.1.1  other  u  linux  -\n" };
            CheckReport a = await Checks(new FakeSshSession(absent.Answer), Workshop()).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Empty(a.Errors);
            Assert.Contains(a.Warnings, w => w.Contains("not listed as a Tailscale peer"));

            // A longer address that merely starts with the same digits is not the peer.
            var prefix = new Nas { Tailscale = "100.111.97.821  other  u  linux  -\n" };
            CheckReport p = await Checks(new FakeSshSession(prefix.Answer), Workshop()).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Contains(p.Warnings, w => w.Contains("not listed"));

            // A host called offline-something is not an offline peer.
            var named = new Nas { Tailscale = "100.111.97.82  offline-nas  u  linux  -\n" };
            CheckReport n = await Checks(new FakeSshSession(named.Answer), Workshop()).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Empty(n.Warnings);

            var offline = new Nas { Tailscale = "100.111.97.82  workshop-nas  u  linux  offline, last seen 2d ago\n" };
            CheckReport o = await Checks(new FakeSshSession(offline.Answer), Workshop()).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Contains(o.Warnings, w => w.Contains("offline"));

            var broken = new Nas { TailscaleExit = 1 };
            CheckReport b = await Checks(new FakeSshSession(broken.Answer), Workshop()).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Empty(b.Errors);
            Assert.Contains(b.Warnings, w => w.Contains("could not be read"));

            CheckReport none = await Checks(new FakeSshSession(new Nas().Answer), Workshop(), null, e => e.WorkshopProxyTailscaleIp = string.Empty).CheckWorkshopNasAsync(Request(), CancellationToken.None);
            Assert.Contains(none.Warnings, w => w.Contains("no Tailscale address"));
        }
    }
}
