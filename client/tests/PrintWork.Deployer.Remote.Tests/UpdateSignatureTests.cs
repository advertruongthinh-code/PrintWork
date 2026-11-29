using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using PrintWork.Core.Services;
using PrintWork.Deployer.Remote.Probe;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    // The Deployer checks the release signature from the version and the SHA-256 only. It must give the same answer as the real
    // client update check in PrintWork.Core, on the same inputs.
    public sealed class UpdateSignatureTests : IDisposable
    {
        private readonly string _file = Path.Combine(Path.GetTempPath(), "pw-sig-" + Guid.NewGuid().ToString("N") + ".bin");

        public UpdateSignatureTests()
        {
            File.WriteAllBytes(_file, Encoding.UTF8.GetBytes("package-bytes"));
        }

        public void Dispose() => File.Delete(_file);

        private string Sha()
        {
            using SHA256 sha = SHA256.Create();
            return string.Concat(Array.ConvertAll(sha.ComputeHash(File.ReadAllBytes(_file)), b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
        }

        private static string Sign(RSACryptoServiceProvider rsa, string version, string sha) =>
            Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(version + ":" + sha), CryptoConfig.MapNameToOID("SHA256")));

        [Theory]
        [InlineData(3072, "1.1.0", false, true)]
        [InlineData(3072, "1.1.0", true, false)]
        [InlineData(3072, "9.9.9", false, false)]
        [InlineData(2048, "1.1.0", false, false)]
        public void Both_checks_agree(int keyBits, string signedVersion, bool tamperSha, bool expectedValid)
        {
            using var rsa = new RSACryptoServiceProvider(keyBits);
            string xml = rsa.ToXmlString(false);
            string sha = Sha();
            string signature = Sign(rsa, signedVersion, sha);
            string shaToCheck = tamperSha ? new string('0', 64) : sha;

            bool mine = UpdateSignature.Verify("1.1.0", shaToCheck, signature, xml);
            bool real = UpdateService.VerifyPackageIntegrity(_file, "1.1.0", shaToCheck, signature, xml);
            Assert.Equal(expectedValid, mine);
            Assert.Equal(real, mine);
        }

        [Theory]
        [InlineData("", "a", "AAAA")]
        [InlineData("1.1.0", "", "AAAA")]
        [InlineData("1.1.0", "a", "")]
        [InlineData("1.1.0", "a", "not base64!!")]
        [InlineData("1.1.0", "zzzz", "AAAA")]
        [InlineData("1.1.0", "abc", "AAAA")]
        public void Missing_pieces_never_verify(string version, string sha, string signature)
        {
            using var rsa = new RSACryptoServiceProvider(3072);
            Assert.False(UpdateSignature.Verify(version, sha, signature, rsa.ToXmlString(false)));
        }
    }
}
