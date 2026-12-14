using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class SshConnectorTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "pw-ssh-" + Guid.NewGuid().ToString("N"));

        public SshConnectorTests()
        {
            Directory.CreateDirectory(_dir);
        }

        public void Dispose() => Directory.Delete(_dir, true);

        // ---- host key gate --------------------------------------------------------------------------------------

        [Theory]
        [InlineData(HostKeyStatus.Trusted, HostKeyDecision.Proceed)]
        [InlineData(HostKeyStatus.Unknown, HostKeyDecision.AskOwner)]
        [InlineData(HostKeyStatus.Changed, HostKeyDecision.Refuse)]
        public void The_store_status_decides_what_happens_next(HostKeyStatus status, HostKeyDecision expected)
        {
            Assert.Equal(expected, HostKeyGate.Decide(status));
        }

        [Fact]
        public void The_fingerprint_from_ssh_net_becomes_the_ssh_form_the_store_keeps()
        {
            Assert.Equal("SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og", HostKeyGate.FromSshNet("ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og"));
            Assert.Equal("SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og", HostKeyGate.FromSshNet("SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og="));
            Assert.Equal("SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og", HostKeyGate.FromSshNet(" ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og "));
        }

        [Theory]
        [InlineData("")]
        [InlineData("short")]
        [InlineData("ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og-extra")]
        [InlineData("MD5:97:70:33:82:fd:29:3a:73:39:af:6a:07:ad:f8:80:49")]
        public void A_fingerprint_of_the_wrong_shape_is_an_error(string value)
        {
            Assert.Equal(DeployerErrorCode.ConnectionFailed, Assert.Throws<DeployerException>(() => HostKeyGate.FromSshNet(value)).Code);
        }

        // ---- options --------------------------------------------------------------------------------------------

        [Fact]
        public void Options_keep_the_password_out_of_text()
        {
            var o = new SshConnectionOptions("192.168.1.5", 22, "sysadmin", "pw-secret-1");
            Assert.Equal("sysadmin@192.168.1.5:22", o.ToString());
            Assert.DoesNotContain("pw-secret-1", o.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("bad host", 22, "u", "p")]
        [InlineData("-host", 22, "u", "p")]
        [InlineData("host", 0, "u", "p")]
        [InlineData("host", 70000, "u", "p")]
        [InlineData("host", 22, "bad user", "p")]
        [InlineData("host", 22, "-u", "p")]
        [InlineData("host", 22, "u", "")]
        [InlineData("host", 22, "u", "ab\ncd")]
        [InlineData("host", 22, "u", "ab\rcd")]
        public void Bad_options_are_refused_before_any_connection(string host, int port, string user, string password)
        {
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => new SshConnectionOptions(host, port, user, password)).Code);
        }

        // ---- connector error mapping (no SSH server in the test run) ---------------------------------------------

        private SshConnector Connector(Func<HostKeyOffer, CancellationToken, Task<bool>>? ask = null) =>
            new SshConnector(new HostKeyStore(Path.Combine(_dir, "known_hosts.json")), ask ?? ((_, __) => Task.FromResult(true)));

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        [Fact]
        public async Task A_closed_port_is_a_connection_error_and_the_owner_is_never_asked()
        {
            bool asked = false;
            SshConnector c = Connector((_, __) =>
            {
                asked = true;
                return Task.FromResult(true);
            });
            var options = new SshConnectionOptions("127.0.0.1", FreePort(), "sysadmin", "pw-secret-1") { ConnectTimeout = TimeSpan.FromSeconds(3) };
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => c.ConnectAsync(options, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.ConnectionFailed, ex.Code);
            Assert.False(asked);
            Assert.DoesNotContain("pw-secret-1", ex.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_server_that_does_not_speak_ssh_is_a_connection_error()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Task serve = Task.Run(async () =>
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    byte[] junk = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\n\r\n");
                    client.GetStream().Write(junk, 0, junk.Length);
                    await Task.Delay(300).ConfigureAwait(false);
                });
                var options = new SshConnectionOptions("127.0.0.1", port, "sysadmin", "pw-secret-1") { ConnectTimeout = TimeSpan.FromSeconds(3) };
                DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Connector().ConnectAsync(options, CancellationToken.None));
                Assert.Equal(DeployerErrorCode.ConnectionFailed, ex.Code);
                await serve;
            }
            finally
            {
                listener.Stop();
            }
        }

        [Fact]
        public async Task A_cancelled_connect_stays_a_cancel()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var options = new SshConnectionOptions("127.0.0.1", FreePort(), "sysadmin", "x") { ConnectTimeout = TimeSpan.FromSeconds(3) };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Connector().ConnectAsync(options, cts.Token));
        }

        [Fact]
        public void Resolved_bcl_cryptography_assembly_meets_security_baseline()
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, "Microsoft.Bcl.Cryptography.dll");
            Assert.True(File.Exists(dllPath), $"Expected '{dllPath}' to be deployed with PrintWork.Deployer.Remote.");
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(dllPath);
            var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            Assert.True(version >= new Version(10, 0, 16), $"Expected Microsoft.Bcl.Cryptography >= 10.0.16 (GHSA-jhxf-6qff-p2jg), got {version}.");
        }
    }
}
