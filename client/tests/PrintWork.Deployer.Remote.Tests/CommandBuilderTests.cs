using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class CommandBuilderTests
    {
        private static RemoteCapabilities Caps() => new RemoteCapabilities();

        private static readonly DockerMount[] Mounts =
        {
            new DockerMount("/volume1", "/mnt/volume1", false),
            new DockerMount("/volume1/Setup/PrintWork/secrets", "/run/secrets", true),
        };

        // ---- AD -------------------------------------------------------------------------------------------

        [Fact]
        public void Group_and_user_lists_use_samba_tool_with_the_configured_elevation()
        {
            var ad = new AdCommands(Caps());
            Assert.Equal("/usr/local/bin/samba-tool", ad.GroupList().Program);
            Assert.Equal(new[] { "group", "list" }, ad.GroupList().Args);
            Assert.True(ad.UserList().Elevate);

            RemoteCapabilities noSudo = Caps();
            noSudo.ElevateAdTools = false;
            Assert.False(new AdCommands(noSudo).UserList().Elevate);
        }

        [Fact]
        public void The_user_list_asks_for_the_account_name_and_the_sid_only()
        {
            RemoteCommand c = new AdCommands(Caps()).ListUsers();
            Assert.Contains("(objectClass=user)", c.Args);
            Assert.Equal(new[] { "sAMAccountName", "objectSid" }, c.Args.Skip(c.Args.Count - 2).ToArray());
            Assert.True(c.Elevate);
        }

        [Fact]
        public void The_sam_ldb_path_comes_from_the_capabilities_and_is_checked()
        {
            RemoteCapabilities caps = Caps();
            // Synology package folders start with @, so it is allowed in a path.
            caps.SamLdbPath = "/volume1/@appstore/Samba/private/sam.ldb";
            Assert.Contains("/volume1/@appstore/Samba/private/sam.ldb", new AdCommands(caps).ListGroups().Args);

            caps.SamLdbPath = "/x/../y";
            Assert.Equal(DeployerErrorCode.ConfigInvalid, Assert.Throws<DeployerException>(() => new AdCommands(caps).ListGroups()).Code);
            caps.SamLdbPath = "relative/sam.ldb";
            Assert.Throws<DeployerException>(() => new AdCommands(caps).ListGroups());
        }

        [Fact]
        public void An_account_name_is_escaped_inside_the_ldap_filter()
        {
            RemoteCommand cmd = new AdCommands(Caps()).FindUser("a*)(objectClass=*");
            string filter = cmd.Args.First(a => a.StartsWith("(&", StringComparison.Ordinal));
            Assert.Equal("(&(objectClass=user)(sAMAccountName=a\\2a\\29\\28objectClass=\\2a))", filter);
        }

        [Theory]
        [InlineData("-evil")]
        [InlineData("")]
        [InlineData("a\nb")]
        public void Text_arguments_that_could_be_options_or_multiline_are_refused(string value)
        {
            var ad = new AdCommands(Caps());
            Assert.Throws<DeployerException>(() => ad.GroupMembers(value));
            Assert.Throws<DeployerException>(() => ad.TokenGroups(value));
        }

        [Fact]
        public void Token_groups_are_read_at_base_scope_of_the_user_entry()
        {
            RemoteCommand cmd = new AdCommands(Caps()).TokenGroups("CN=An,OU=BENTRE,DC=adver-tt,DC=local");
            Assert.Contains("tokenGroups", cmd.Args);
            Assert.Equal("base", cmd.Args[cmd.Args.ToList().IndexOf("-s") + 1]);
            Assert.Equal("CN=An,OU=BENTRE,DC=adver-tt,DC=local", cmd.Args[cmd.Args.ToList().IndexOf("-b") + 1]);
        }

        [Fact]
        public void Netbios_name_is_looked_up_for_the_exact_naming_context()
        {
            RemoteCommand cmd = new AdCommands(Caps()).DomainCrossReference("DC=office,DC=example");
            Assert.Contains("CN=Partitions,CN=Configuration,DC=office,DC=example", cmd.Args);
            Assert.Contains("(&(objectClass=crossRef)(nCName=DC=office,DC=example))", cmd.Args);
            Assert.Equal("nETBIOSName", cmd.Args.Last());
            Assert.True(cmd.Elevate);
            Assert.Null(cmd.Stdin);
        }

        // ---- measured on the real DS923+ (Lat 0, 2026-11-29) ---------------------------------------------

        [Fact]
        public void The_defaults_are_the_values_measured_on_the_real_nas()
        {
            RemoteCapabilities c = Caps();
            Assert.Equal("/var/packages/DirectoryServerForWindowsDomain/var/private/sam.ldb", c.SamLdbPath);
            Assert.Equal("/usr/local/bin/docker", c.DockerPath);
            Assert.Equal("/usr/local/bin/samba-tool", c.SambaToolPath);
            Assert.Equal("/usr/local/bin/ldbsearch", c.LdbSearchPath);
            Assert.Equal("/usr/syno/bin/synoacltool", c.SynoAclToolPath);
            Assert.Equal("/usr/syno/sbin/synoshare", c.SynoSharePath);
            Assert.True(c.ElevateAdTools && c.ElevateDocker && c.ElevateSynoTools && c.ElevateFiles);
            Assert.False(c.AllowTcpForwarding);
            Assert.False(c.UseComposeV1);
        }

        [Fact]
        public void Every_tool_runs_by_absolute_path_because_the_ssh_path_does_not_contain_them()
        {
            RemoteCapabilities caps = Caps();
            var ad = new AdCommands(caps);
            var d = new DockerCommands(caps);
            var acl = new AclCommands(caps);
            foreach (RemoteCommand c in new[] { ad.GroupList(), ad.UserList(), ad.ListGroups(), ad.FindUser("a"), ad.TokenGroups("CN=a,DC=x"), d.StopContainer(), d.Load("/volume1/x.tar"), acl.GetAcl("/volume1/x"), acl.GetShare("SanXuat") })
            {
                Assert.StartsWith("/", c.Program, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void Image_and_container_checks_are_plain_docker_inspect_calls()
        {
            var d = new DockerCommands(Caps());
            RemoteCommand image = d.ImageExists("printwork-server:1.1.0");
            Assert.Equal(new[] { "image", "inspect", "--format", "{{.Id}}", "printwork-server:1.1.0" }, image.Args);
            Assert.True(image.Elevate);
            Assert.Equal(new[] { "inspect", "--type", "container", "--format", "{{.State.Running}}", "printwork-server" }, d.ContainerRunning().Args);
            Assert.Equal(new[] { "exec", "printwork-server", "sqlite3", "/data/printwork.db", "PRAGMA user_version;" }, d.SqliteQueryRunning("/data/printwork.db", "PRAGMA user_version;").Args);
            RemoteCommand stopped = d.SqliteQueryStopped("printwork-server:1.1.0", 1026, 100, new[] { new DockerMount("/h/data", "/data", false) }, "/data/printwork.db", "PRAGMA user_version;");
            Assert.Contains("none", stopped.Args);
            Assert.Contains("never", stopped.Args);
            Assert.Equal("PRAGMA user_version;", stopped.Args.Last());
        }

        // ---- Docker ---------------------------------------------------------------------------------------

        [Fact]
        public void Compose_commands_follow_the_v2_or_v1_style()
        {
            var v2 = new DockerCommands(Caps());
            RemoteCommand up = v2.ComposeUp(new[] { "/volume1/Setup/PrintWork/docker-compose.yml" }, "/volume1/Setup/PrintWork/.env", null);
            Assert.Equal("/usr/local/bin/docker", up.Program);
            Assert.Equal(new[] { "compose", "--env-file", "/volume1/Setup/PrintWork/.env", "-f", "/volume1/Setup/PrintWork/docker-compose.yml", "up", "-d", "--force-recreate" }, up.Args);

            // The release checklist form: both compose files and the tunnel profile.
            RemoteCommand prod = v2.ComposeUp(new[] { "/h/docker-compose.yml", "/h/docker-compose.production.yml" }, "/h/.env", "tunnel");
            Assert.Equal(new[] { "compose", "--env-file", "/h/.env", "-f", "/h/docker-compose.yml", "-f", "/h/docker-compose.production.yml", "--profile", "tunnel", "up", "-d", "--force-recreate" }, prod.Args);
            Assert.Contains("--profile", v2.ComposeConfigQuiet(new[] { "/h/a.yml" }, "/h/.env", "tunnel").Args);
            Assert.Throws<ArgumentException>(() => v2.ComposeUp(new string[0], "/h/.env", null));

            RemoteCapabilities old = Caps();
            old.UseComposeV1 = true;
            RemoteCommand cfg = new DockerCommands(old).ComposeConfigQuiet("/a/c.yml", "/a/.env");
            Assert.Equal("/usr/local/bin/docker-compose", cfg.Program);
            Assert.Equal(new[] { "--env-file", "/a/.env", "-f", "/a/c.yml", "config", "--quiet" }, cfg.Args);
        }

        [Fact]
        public void Load_stop_remove_and_rmi_are_plain_docker_commands()
        {
            var d = new DockerCommands(Caps());
            Assert.Equal(new[] { "load", "-i", "/volume1/Setup/PrintWork/tmp/image.tar" }, d.Load("/volume1/Setup/PrintWork/tmp/image.tar").Args);
            Assert.Equal(new[] { "stop", "printwork-server" }, d.StopContainer().Args);
            Assert.Equal(new[] { "rm", "-f", "printwork-server" }, d.RemoveContainer("printwork-server").Args);
            Assert.Equal(new[] { "rmi", "printwork-server:1.1.0" }, d.RemoveImage("printwork-server:1.1.0").Args);
        }

        [Fact]
        public void An_online_backup_runs_inside_the_running_container()
        {
            RemoteCommand cmd = new DockerCommands(Caps()).BackupRunning("/data/printwork.db", "/backup/printwork-db-1.1.0-s5-20261101T030000Z.sqlite");
            Assert.Equal(
                new[] { "exec", "printwork-server", "sqlite3", "/data/printwork.db", ".backup '/backup/printwork-db-1.1.0-s5-20261101T030000Z.sqlite'" },
                cmd.Args);
        }

        [Fact]
        public void A_stopped_backup_uses_a_throwaway_container_with_no_network_and_the_compose_mounts()
        {
            RemoteCommand cmd = new DockerCommands(Caps()).BackupStopped("printwork-server:1.1.0", 1026, 100, Mounts, "/mnt/volume1/Setup/PrintWork/data/printwork.db", "/mnt/volume1/Setup/PrintWork/backups/b.sqlite");
            Assert.Equal(
                new[]
                {
                    "run", "--rm", "--pull", "never", "--user", "1026:100", "--network", "none", "--entrypoint", "sqlite3",
                    "-v", "/volume1:/mnt/volume1", "-v", "/volume1/Setup/PrintWork/secrets:/run/secrets:ro",
                    "printwork-server:1.1.0", "/mnt/volume1/Setup/PrintWork/data/printwork.db", ".backup '/mnt/volume1/Setup/PrintWork/backups/b.sqlite'",
                },
                cmd.Args);
        }

        [Theory]
        [InlineData("/data/with space/db")]
        [InlineData("/data/it's/db")]
        [InlineData("/data/a;b")]
        [InlineData("/data/../etc")]
        [InlineData("relative")]
        [InlineData("/data//x")]
        public void A_backup_path_that_could_break_the_sqlite_command_is_refused(string path)
        {
            var d = new DockerCommands(Caps());
            Assert.Throws<DeployerException>(() => d.BackupRunning("/data/printwork.db", path));
            Assert.Throws<DeployerException>(() => d.BackupRunning(path, "/backup/b.sqlite"));
        }

        [Theory]
        [InlineData("printwork-server")]
        [InlineData("Printwork:1")]
        [InlineData("a b:1")]
        [InlineData("img:1; id")]
        public void An_image_must_be_name_and_tag(string image)
        {
            Assert.Throws<DeployerException>(() => new DockerCommands(Caps()).RemoveImage(image));
        }

        [Fact]
        public void Docker_elevation_follows_the_capabilities()
        {
            RemoteCapabilities caps = Caps();
            Assert.True(new DockerCommands(caps).StopContainer().Elevate);
            caps.ElevateDocker = false;
            Assert.False(new DockerCommands(caps).StopContainer().Elevate);
        }

        [Fact]
        public void The_default_container_name_and_volume_mount_match_the_real_compose_file()
        {
            string compose = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "docker-compose.yml"));
            Assert.Contains("container_name: " + Caps().ContainerName, compose, StringComparison.Ordinal);
            Assert.Contains(":/mnt/volume1", compose, StringComparison.Ordinal);
        }

        // ---- ACL ------------------------------------------------------------------------------------------

        [Fact]
        public void Acl_and_share_reads_are_read_only_commands()
        {
            var acl = new AclCommands(Caps());
            Assert.Equal(new[] { "-get", "/volume1/XuatFile" }, acl.GetAcl("/volume1/XuatFile").Args);
            Assert.Equal(new[] { "--get", "SanXuat" }, acl.GetShare("SanXuat").Args);
            Assert.Throws<DeployerException>(() => acl.GetShare("a b"));
            Assert.Throws<DeployerException>(() => acl.GetAcl("/x/../y"));
        }

        // ---- the P4 probe ---------------------------------------------------------------------------------

        [Fact]
        public void The_probe_names_use_the_given_token_and_the_script_reads_the_database_and_lists_xuatfile()
        {
            string script = ProbeScript.Build(new ProbeSpec("/mnt/v/X/.pw-probe/src", "/mnt/v/S", "/data", "0123456789abcdef", "/mnt/v/X"));
            Assert.Contains("P1=/mnt/v/S/.pw-probe-0123456789abcdef;", script);
            Assert.Contains("P2=/data/.pw-probe-w-0123456789abcdef;", script);
            Assert.DoesNotContain("$$", script);
            Assert.Contains("ls -A /mnt/v/X >/dev/null 2>&1", script);
            Assert.Contains("[ -r /data/printwork.db ]", script);
            foreach (string bad in new[] { "short", "0123456789ABCDEF", "0123456789abcdef; id", new string('a', 33) })
            {
                Assert.Throws<DeployerException>(() => ProbeScript.Build(new ProbeSpec("/a/b", "/mnt/s", "/mnt/d", bad)));
            }
        }

        private static ProbeSpec Spec() => new ProbeSpec("/mnt/volume1/XuatFile/.pw-probe/src", "/mnt/volume1/SanXuat", "/mnt/volume1/Setup/PrintWork/data");

        [Fact]
        public void The_probe_script_cleans_up_through_a_trap_and_stays_inside_the_given_folders()
        {
            string script = ProbeScript.Build(Spec());
            Assert.Contains("trap 'rm -rf \"$P1\" \"$P2\"' EXIT", script, StringComparison.Ordinal);
            Assert.Contains("P1=/mnt/volume1/SanXuat/.pw-probe-$$;", script, StringComparison.Ordinal);
            Assert.Contains("mkdir \"$P1\"", script, StringComparison.Ordinal);
            Assert.DoesNotContain("mkdir -p", script, StringComparison.Ordinal);
            Assert.Contains("cp --reflink=always", script, StringComparison.Ordinal);
            Assert.DoesNotContain("rm -rf /mnt", script, StringComparison.Ordinal);
        }

        [Fact]
        public void The_probe_script_refuses_paths_that_could_inject_shell_text()
        {
            Assert.Throws<DeployerException>(() => ProbeScript.Build(new ProbeSpec("/a/b; id", "/mnt/volume1/SanXuat", "/mnt/d")));
            Assert.Throws<DeployerException>(() => ProbeScript.Build(new ProbeSpec("/a/b", "/mnt/$(x)", "/mnt/d")));
            Assert.Throws<DeployerException>(() => ProbeScript.Build(new ProbeSpec("/a/b", "/mnt/s", "/mnt/d' ; rm")));
        }

        [Fact]
        public void The_probe_runs_through_docker_run_with_a_shell_entrypoint()
        {
            RemoteCommand cmd = new DockerCommands(Caps()).Run("printwork-server:1.1.0", 1026, 100, Mounts, "sh", "-c", ProbeScript.Build(Spec()));
            Assert.Equal("sh", cmd.Args[cmd.Args.ToList().IndexOf("--entrypoint") + 1]);
            Assert.Equal("-c", cmd.Args[cmd.Args.Count - 2]);
            Assert.Contains("--network", cmd.Args);
        }

        [Fact]
        public void The_probe_output_maps_to_the_rights_the_server_account_really_has()
        {
            ProbeOutcome ok = ProbeScript.Parse("PW_XUATFILE_READ=ok\nPW_SANXUAT_WRITE=ok\nPW_FICLONE=ok\nPW_DATA_WRITE=ok\nPW_DATA_READ=ok\n");
            IReadOnlyDictionary<PermissionFolder, PermissionRights> rights = ok.ToRights();
            Assert.Equal(PermissionRights.Read, rights[PermissionFolder.XuatFile]);
            Assert.Equal(PermissionRights.Read | PermissionRights.Write, rights[PermissionFolder.SanXuat]);
            Assert.Equal(PermissionRights.Read | PermissionRights.Write, rights[PermissionFolder.DataAndBackup]);

            ProbeOutcome partial = ProbeScript.Parse("PW_XUATFILE_READ=fail\r\nPW_SANXUAT_WRITE=ok\r\nPW_FICLONE=fail\r\nPW_DATA_WRITE=fail\r\nPW_DATA_READ=ok\r\n");
            IReadOnlyDictionary<PermissionFolder, PermissionRights> r2 = partial.ToRights();
            Assert.Equal(PermissionRights.None, r2[PermissionFolder.XuatFile]);
            Assert.Equal(PermissionRights.Write, r2[PermissionFolder.SanXuat]);
            Assert.Equal(PermissionRights.Read, r2[PermissionFolder.DataAndBackup]);
            Assert.False(partial.FiClone);

            // A clone that read back fine proves Read only; it must not grant Write when the write check failed.
            ProbeOutcome cloneOnly = ProbeScript.Parse("PW_SANXUAT_WRITE=fail\nPW_FICLONE=ok\n");
            Assert.Equal(PermissionRights.Read, cloneOnly.ToRights()[PermissionFolder.SanXuat]);
        }

        [Fact]
        public void A_missing_probe_line_is_untested_and_a_repeated_line_counts_as_failed()
        {
            ProbeOutcome none = ProbeScript.Parse("garbage\nPW_X=ok\nPW_XUATFILE_READ=maybe\n");
            Assert.Empty(none.ToRights());

            ProbeOutcome twice = ProbeScript.Parse("PW_XUATFILE_READ=ok\nPW_XUATFILE_READ=ok\n");
            Assert.Equal(PermissionRights.None, twice.ToRights()[PermissionFolder.XuatFile]);

            Assert.Empty(ProbeScript.Parse(string.Empty).ToRights());
        }

        // ---- all builders together ------------------------------------------------------------------------

        [Fact]
        public void Every_built_command_is_quotable_has_no_stdin_and_carries_no_secret_word()
        {
            RemoteCapabilities caps = Caps();
            var ad = new AdCommands(caps);
            var d = new DockerCommands(caps);
            var acl = new AclCommands(caps);
            var all = new List<RemoteCommand>
            {
                ad.GroupList(), ad.UserList(), ad.GroupMembers("Domain Admins"), ad.ListGroups(), ad.FindUser("an.nguyen"), ad.FindGroup("PrintWork Managers"),
                ad.TokenGroups("CN=An Nguyen,OU=BENTRE,DC=adver-tt,DC=local"),
                d.Load("/volume1/x/image.tar"), d.ComposeConfigQuiet("/a/c.yml", "/a/.env"), d.ComposeUp(new[] { "/a/c.yml", "/a/p.yml" }, "/a/.env", "tunnel"), d.ImageExists("printwork-server:1.1.0"), d.ContainerRunning(),
                d.SqliteQueryRunning("/data/printwork.db", "PRAGMA user_version;"),
                d.SqliteQueryStopped("printwork-server:1.1.0", 1026, 100, new[] { new DockerMount("/volume1/x/data", "/data", false) }, "/data/printwork.db", "PRAGMA integrity_check;"), d.StopContainer(), d.RemoveContainer("printwork-server"),
                d.RemoveImage("printwork-server:1.1.0"), d.BackupRunning("/data/p.db", "/backup/b.sqlite"),
                d.BackupStopped("printwork-server:1.1.0", 1026, 100, Mounts, "/mnt/p.db", "/mnt/b.sqlite"), d.IntegrityCheck("printwork-server:1.1.0", 1026, 100, Mounts, "/mnt/b.sqlite"),
                acl.GetAcl("/volume1/XuatFile"), acl.GetShare("SanXuat"),
            };
            foreach (RemoteCommand c in all)
            {
                string line = ShellQuote.BuildLine(c);
                Assert.Null(c.Stdin);
                Assert.DoesNotContain("password", line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("\0", line, StringComparison.Ordinal);
            }
        }
    }
}
