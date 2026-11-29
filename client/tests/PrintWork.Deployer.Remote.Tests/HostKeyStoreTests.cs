using System;
using System.IO;
using PrintWork.Deployer.Core.Contracts;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class HostKeyStoreTests : IDisposable
    {
        private const string FpA = "SHA256:abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";
        private const string FpB = "SHA256:ZZZZefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "pw-hk-" + Guid.NewGuid().ToString("N"));

        public HostKeyStoreTests()
        {
            Directory.CreateDirectory(_dir);
        }

        public void Dispose() => Directory.Delete(_dir, true);

        private string FilePath => Path.Combine(_dir, "known_hosts.json");

        private HostKeyStore Store() => new HostKeyStore(FilePath);

        [Fact]
        public void A_new_host_is_unknown_until_pinned_then_trusted()
        {
            HostKeyStore s = Store();
            Assert.Equal(HostKeyStatus.Unknown, s.Check("192.168.1.5", 22, FpA).Status);
            s.Pin("192.168.1.5", 22, "ssh-ed25519", FpA);
            HostKeyCheck again = Store().Check("192.168.1.5", 22, FpA);
            Assert.Equal(HostKeyStatus.Trusted, again.Status);
            Assert.Equal(FpA, again.RecordedFingerprint);
        }

        [Fact]
        public void A_different_key_is_changed_and_is_never_pinned_over_without_the_explicit_flag()
        {
            HostKeyStore s = Store();
            s.Pin("nas.local", 22, "ssh-ed25519", FpA);
            HostKeyCheck changed = s.Check("nas.local", 22, FpB);
            Assert.Equal(HostKeyStatus.Changed, changed.Status);
            Assert.Equal(FpA, changed.RecordedFingerprint);

            Assert.Equal(DeployerErrorCode.HostKeyChanged, Assert.Throws<DeployerException>(() => s.Pin("nas.local", 22, "ssh-ed25519", FpB)).Code);
            Assert.Equal(HostKeyStatus.Trusted, s.Check("nas.local", 22, FpA).Status);

            // Replacing a key takes two explicit steps: forget the old one, then pin the new one.
            Assert.True(s.Remove("nas.local", 22));
            s.Pin("nas.local", 22, "ssh-ed25519", FpB);
            Assert.Equal(HostKeyStatus.Trusted, s.Check("nas.local", 22, FpB).Status);
        }

        [Fact]
        public void Host_and_port_make_the_key_and_the_host_is_case_insensitive()
        {
            HostKeyStore s = Store();
            s.Pin("NAS.Local", 22, "ssh-rsa", FpA);
            Assert.Equal(HostKeyStatus.Trusted, s.Check("nas.local", 22, FpA).Status);
            Assert.Equal(HostKeyStatus.Unknown, s.Check("nas.local", 2222, FpA).Status);
        }

        [Fact]
        public void Remove_forgets_a_host_and_reports_whether_it_was_there()
        {
            HostKeyStore s = Store();
            s.Pin("nas.local", 22, "ssh-rsa", FpA);
            Assert.True(s.Remove("nas.local", 22));
            Assert.False(s.Remove("nas.local", 22));
            Assert.Equal(HostKeyStatus.Unknown, s.Check("nas.local", 22, FpA).Status);
        }

        [Theory]
        [InlineData("not json")]
        [InlineData("[]")]
        [InlineData("{}")]
        [InlineData("{ \"schema_version\": 2, \"hosts\": {} }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": [] }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": {}, \"extra\": 1 }")]
        [InlineData("{ \"schema_version\": 1, \"schema_version\": 1, \"hosts\": {} }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": { \"a:22\": { \"algorithm\": \"ssh-rsa\" } } }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": { \"NAS.LOCAL:22\": { \"algorithm\": \"ssh-rsa\", \"fingerprint\": \"SHA256:abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ\" } } }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": { \"nas.local\": { \"algorithm\": \"ssh-rsa\", \"fingerprint\": \"SHA256:abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ\" } } }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": { \"nas.local:099999\": { \"algorithm\": \"ssh-rsa\", \"fingerprint\": \"SHA256:abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ\" } } }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": { \"a:22\": { \"algorithm\": \"ssh-rsa\", \"fingerprint\": \"nope\" } } }")]
        [InlineData("{ \"schema_version\": 1, \"hosts\": { \"a:22\": { \"algorithm\": \"ssh-rsa\", \"fingerprint\": \"SHA256:abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ\", \"x\": \"y\" } } }")]
        public void A_damaged_file_is_an_error_not_an_empty_list(string content)
        {
            File.WriteAllText(FilePath, content);
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => Store().Check("a", 22, FpA)).Code);
            Assert.Throws<DeployerException>(() => Store().Pin("a", 22, "ssh-rsa", FpA));
        }

        [Theory]
        [InlineData("SHA256:short")]
        [InlineData("MD5:aa:bb")]
        [InlineData("")]
        public void A_fingerprint_must_be_sha256_base64(string fingerprint)
        {
            Assert.Throws<DeployerException>(() => Store().Check("a", 22, fingerprint));
            Assert.Throws<DeployerException>(() => Store().Pin("a", 22, "ssh-rsa", fingerprint));
        }

        [Theory]
        [InlineData("bad host", 22)]
        [InlineData("-host", 22)]
        [InlineData("host", 0)]
        [InlineData("host", 65536)]
        public void A_bad_host_or_port_is_refused(string host, int port)
        {
            Assert.Throws<DeployerException>(() => Store().Check(host, port, FpA));
        }

        [Fact]
        public void The_file_is_sorted_versioned_and_leaves_no_temp_files()
        {
            HostKeyStore s = Store();
            s.Pin("b.local", 22, "ssh-rsa", FpA);
            s.Pin("a.local", 22, "ssh-ed25519", FpB);
            string text = File.ReadAllText(FilePath);
            Assert.True(text.IndexOf("a.local:22", StringComparison.Ordinal) < text.IndexOf("b.local:22", StringComparison.Ordinal));
            Assert.Contains("\"schema_version\": 1", text, StringComparison.Ordinal);
            Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.EndsWith(".tmp", StringComparison.Ordinal));
        }
    }
}
