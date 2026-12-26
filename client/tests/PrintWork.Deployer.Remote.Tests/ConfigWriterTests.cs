using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class ConfigWriterTests
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private const string Id = "11111111-1111-4111-8111-111111111111";

        private static EnvSettings Env() => new EnvSettings
        {
            AppVersion = "1.1.0",
            MinSupportedVersion = "1.0.0",
            DeploymentId = Id,
            TailscaleListenAddr = "100.100.99.123:8080",
            WorkshopProxyTailscaleIp = "100.111.97.82",
            AdDcHost = "NAS.adver-tt.local",
            AdBaseDn = "OU=BENTRE,DC=adver-tt,DC=local",
            CloudflareTunnelToken = "tok_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789",
        };

        private static ConfigWriter Writer(FakeSshSession ssh)
        {
            var layout = new NasLayout(Home, "/volume1");
            return new ConfigWriter(new SshRemoteFileSystem(ssh), new NasShell(ssh, layout, new RemoteCapabilities()), layout, 1026, 100);
        }

        private static string Sha(string text)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(new UTF8Encoding(false).GetBytes(text)).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
        }

        private static FakeSshSession Nas(string? existingRoleSha) => new FakeSshSession(c =>
        {
            if (c.Program == "sh" && c.Args.Count > 1 && c.Args[1].StartsWith("[ -e \"$1\" ] && exit 0", StringComparison.Ordinal))
            {
                return existingRoleSha is null ? FakeSshSession.Exit(3) : FakeSshSession.Ok();
            }

            return c.Program == "sha256sum" ? FakeSshSession.Ok((existingRoleSha ?? new string('0', 64)) + "  " + c.Args[0] + "\n") : FakeSshSession.Ok();
        });

        [Fact]
        public async Task P5_writes_role_mapping_env_and_both_compose_files_with_the_right_modes()
        {
            FakeSshSession ssh = Nas(null);
            bool changed = await Writer(ssh).WriteAsync(Env(), "{\"entries\":[]}", DeployMode.Bootstrap, CancellationToken.None);
            Assert.True(changed);

            var files = WrittenFiles.Of(ssh);
            Assert.Equal(
                new[] { Home + "/data/role-mapping.json", Home + "/.env", Home + "/docker-compose.yml", Home + "/docker-compose.production.yml" },
                files.Select(f => f.Target).ToArray());
            Assert.Equal(new[] { "0640", "0600", "0644", "0644" }, files.Select(f => f.Mode).ToArray());
            Assert.All(files, f => Assert.Equal(("1026", "100"), (f.Uid, f.Gid)));
            Assert.Equal("{\"entries\":[]}", files[0].Content);
            Assert.Contains("APP_VERSION=1.1.0", files[1].Content, StringComparison.Ordinal);
            Assert.Contains("DEPLOYMENT_ID=" + Id, files[1].Content, StringComparison.Ordinal);
            Assert.Equal(EmbeddedCompose.Base, files[2].Content);
            Assert.Equal(EmbeddedCompose.Production, files[3].Content);
        }

        [Fact]
        public async Task The_env_content_and_secrets_never_appear_in_a_command_line()
        {
            FakeSshSession ssh = Nas(null);
            await Writer(ssh).WriteAsync(Env(), "{}", DeployMode.Bootstrap, CancellationToken.None);
            Assert.All(ssh.Commands, c =>
            {
                string line = c.Program + " " + string.Join(" ", c.Args);
                Assert.DoesNotContain("tok_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", line, StringComparison.Ordinal);
                Assert.DoesNotContain("APP_VERSION", line, StringComparison.Ordinal);
            });
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_installed_automatic_closing_value_is_kept_with_and_without_a_new_tunnel_token(bool newToken)
        {
            var ssh = new FakeSshSession(c => c.Program == "sh" && c.Args[1] == NasShell.ReadAutoCloseScript ? FakeSshSession.Ok("false\n") : FakeSshSession.Ok());
            EnvSettings env = Env();
            env.CloudflareTunnelToken = newToken ? env.CloudflareTunnelToken : string.Empty;
            await Writer(ssh).WriteAsync(env, null, DeployMode.Upgrade, CancellationToken.None);
            string written = newToken
                ? WrittenFiles.Of(ssh).Single(f => f.Content.Contains("APP_VERSION=")).Content
                : ssh.Commands.Single(c => c.Program == "sh" && c.Args[1].Contains(".pw-env.")).Stdin!;
            Assert.EndsWith("\nMONTHLY_AUTO_CLOSE=false\n", written, StringComparison.Ordinal);
        }

        [Fact]
        public async Task An_automatic_closing_value_that_turned_invalid_stops_before_the_first_write()
        {
            var ssh = new FakeSshSession(c => c.Program == "sh" && c.Args[1] == NasShell.ReadAutoCloseScript ? FakeSshSession.Exit(4) : FakeSshSession.Ok());
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Writer(ssh).WriteAsync(Env(), "{}", DeployMode.Bootstrap, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.AutoCloseInvalid, ex.Code);
            Assert.Single(ssh.Commands);
        }

        [Fact]
        public async Task Upgrade_rejects_non_null_role_mapping_and_allows_null()
        {
            FakeSshSession rejected = Nas(null);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() =>
                Writer(rejected).WriteAsync(Env(), "{\"entries\":[]}", DeployMode.Upgrade, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.ConfigInvalid, ex.Code);
            Assert.Empty(rejected.Commands);

            FakeSshSession allowed = Nas(null);
            Assert.False(await Writer(allowed).WriteAsync(Env(), null, DeployMode.Upgrade, CancellationToken.None));
            Assert.DoesNotContain(WrittenFiles.Of(allowed), f => f.Target.EndsWith("role-mapping.json", StringComparison.Ordinal));
            Assert.Equal(3, WrittenFiles.Of(allowed).Count);
        }

        [Fact]
        public async Task An_existing_role_mapping_is_never_replaced_and_a_missing_one_leaves_the_file_alone()
        {
            const string json = "{\"entries\":[]}";
            foreach (string existing in new[] { json, "something else" })
            {
                FakeSshSession kept = Nas(Sha(existing));
                Assert.False(await Writer(kept).WriteAsync(Env(), json, DeployMode.Bootstrap, CancellationToken.None));
                Assert.DoesNotContain(WrittenFiles.Of(kept), f => f.Target.EndsWith("role-mapping.json", StringComparison.Ordinal));
                Assert.Equal(3, WrittenFiles.Of(kept).Count);

                // The owner and mode are still put right.
                RemoteCommand secure = kept.Commands.Single(c => c.Program == "sh" && c.Args[1] == NasShell.SecureScript);
                Assert.Equal(new[] { Home + "/data/role-mapping.json", "1026", "100", "0640" }, secure.Args.Skip(3).ToArray());
            }

            FakeSshSession none = Nas(null);
            Assert.False(await Writer(none).WriteAsync(Env(), null, DeployMode.Bootstrap, CancellationToken.None));
            Assert.DoesNotContain(none.Commands, c => c.Program == "sha256sum" || (c.Program == "sh" && c.Args[1].StartsWith("[ -e", StringComparison.Ordinal)));
            Assert.Equal(3, WrittenFiles.Of(none).Count);
        }

        [Fact]
        public async Task Bootstrap_makes_the_tree_krb5_and_the_secret_files()
        {
            FakeSshSession ssh = Nas(null);
            await Writer(ssh).PrepareTreeAsync("ADVER-TT.LOCAL", "NAS.adver-tt.local", new NasSecrets("smb-secret-1", "probe-secret-2"), CancellationToken.None);

            var folders = ssh.Commands.Where(c => c.Program == "install").Select(c => c.Args[2] + " " + c.Args.Last()).ToArray();
            Assert.Equal(
                new[]
                {
                    "0755 " + Home, "0750 " + Home + "/data", "0750 " + Home + "/backup", "0750 " + Home + "/updates", "0750 " + Home + "/config", "0750 " + Home + "/thumbs_cache",
                    "0700 " + Home + "/secrets", "0700 " + Home + "/tmp",
                },
                folders);
            Assert.Equal(new[] { Home + "/deploy-state", "0", "0" }, ssh.Commands.Single(c => c.Program == "sh" && c.Args[1] == NasShell.MakeStateScript).Args.Skip(3).ToArray());

            var files = WrittenFiles.Of(ssh);
            Assert.Equal(new[] { Home + "/config/krb5.conf", Home + "/secrets/ds923_smb_password.txt", Home + "/secrets/workshop_probe_password.txt" }, files.Select(f => f.Target).ToArray());
            Assert.Equal(new[] { "0644", "0400", "0400" }, files.Select(f => f.Mode).ToArray());
            Assert.Contains("default_realm = ADVER-TT.LOCAL", files[0].Content, StringComparison.Ordinal);
            Assert.Equal("smb-secret-1", files[1].Content);
            Assert.Equal("probe-secret-2", files[2].Content);
            Assert.All(ssh.Commands, c => Assert.DoesNotContain("secret-", string.Join(" ", c.Args), StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_secret_that_is_not_given_is_left_out()
        {
            FakeSshSession ssh = Nas(null);
            await Writer(ssh).PrepareTreeAsync("ADVER-TT.LOCAL", "NAS.adver-tt.local", new NasSecrets("smb-secret-1", null), CancellationToken.None);
            Assert.DoesNotContain(WrittenFiles.Of(ssh), f => f.Target.Contains("workshop"));
        }

        [Theory]
        [InlineData("")]
        [InlineData("a\nb")]
        [InlineData("a\rb")]
        [InlineData("a\0b")]
        public void A_service_password_must_be_one_non_empty_line(string password)
        {
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => new NasSecrets(password, null)).Code);
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => new NasSecrets(null, password)).Code);
        }

        [Fact]
        public void Secrets_print_as_redacted()
        {
            Assert.DoesNotContain("secret", new NasSecrets("smb-secret-1", "probe-secret-2").ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public void The_embedded_compose_files_are_the_deploy_folder_files_with_unix_line_endings()
        {
            Assert.Contains("printwork-server:$" + "{APP_VERSION", EmbeddedCompose.Base, StringComparison.Ordinal);
            Assert.Contains("env_file:", EmbeddedCompose.Base, StringComparison.Ordinal);
            Assert.Contains("TAILSCALE_LISTEN_ADDR", EmbeddedCompose.Production, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", EmbeddedCompose.Base, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", EmbeddedCompose.Production, StringComparison.Ordinal);
        }
    }
}
