using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class UpdateServiceTests
    {
        [Fact]
        public void SemVer_Compares_Prerelease_And_Stable_Correctly()
        {
            PrintWorkSemVer rc1 = PrintWorkSemVer.Parse("1.0.0-rc.1");
            PrintWorkSemVer rc2 = PrintWorkSemVer.Parse("1.0.0-rc.2");
            PrintWorkSemVer v100 = PrintWorkSemVer.Parse("1.0.0");
            PrintWorkSemVer v101 = PrintWorkSemVer.Parse("1.0.1");
            PrintWorkSemVer v110 = PrintWorkSemVer.Parse("1.1.0");
            PrintWorkSemVer v200 = PrintWorkSemVer.Parse("2.0.0");

            Assert.True(rc1 < rc2);
            Assert.True(rc2 < v100);
            Assert.True(v100 < v101);
            Assert.True(v101 < v110);
            Assert.True(v110 < v200);
        }

        [Fact]
        public void EvaluateManifest_Detects_Mandatory_And_Soft_Updates()
        {
            var manifest = new ReleaseManifestResponse
            {
                LatestVersion = "1.2.0",
                MinSupportedVersion = "1.1.0",
                Filename = "PrintWork-Setup-1.2.0-x64.exe",
                DownloadUrl = "/api/updates/PrintWork-Setup-1.2.0-x64.exe",
                Sha256 = new string('a', 64),
                Signature = "c2ln",
            };

            Assert.Equal(UpdateEvaluationStatus.MandatoryUpdateRequired, UpdateService.EvaluateManifest("1.0.5", manifest).Status);
            Assert.Equal(UpdateEvaluationStatus.SoftUpdateAvailable, UpdateService.EvaluateManifest("1.1.0", manifest).Status);
            Assert.Equal(UpdateEvaluationStatus.UpToDate, UpdateService.EvaluateManifest("1.2.0", manifest).Status);

            var brokenManifest = new ReleaseManifestResponse
            {
                LatestVersion = "1.1.0",
                MinSupportedVersion = "1.2.0",
                Filename = "PrintWork-Setup-1.1.0-x64.exe",
                DownloadUrl = "/api/updates/PrintWork-Setup-1.1.0-x64.exe",
                Sha256 = new string('a', 64),
                Signature = "c2ln",
            };
            Assert.Equal(UpdateEvaluationStatus.ManifestUnavailable, UpdateService.EvaluateManifest("1.0.5", brokenManifest).Status);
        }

        [Fact]
        public void VerifyPackageIntegrity_Accepts_Valid_3072Bit_RsaSha256_And_Rejects_Tampering()
        {
            using var tmp = new TempDirScope();
            string pkgPath = Path.Combine(tmp.Path, "PrintWork-Setup-1.0.0-x64.exe");
            File.WriteAllBytes(pkgPath, Encoding.UTF8.GetBytes("installer-binary-payload-v1"));
            string sha = UpdateService.ComputeFileSha256Hex(pkgPath);

            using var rsa = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false };
            string pubXml = rsa.ToXmlString(includePrivateParameters: false);
            byte[] sigBytes = rsa.SignData(
                Encoding.UTF8.GetBytes($"1.0.0:{sha}"),
                CryptoConfig.MapNameToOID("SHA256")!);
            string sigB64 = Convert.ToBase64String(sigBytes);

            Assert.True(UpdateService.VerifyPackageIntegrity(pkgPath, "1.0.0", sha, sigB64, pubXml));
            Assert.False(UpdateService.VerifyPackageIntegrity(pkgPath, "1.0.1", sha, sigB64, pubXml));

            sigBytes[0] ^= 0xFF;
            Assert.False(UpdateService.VerifyPackageIntegrity(pkgPath, "1.0.0", sha, Convert.ToBase64String(sigBytes), pubXml));

            File.WriteAllBytes(pkgPath, Encoding.UTF8.GetBytes("tampered-binary-payload"));
            Assert.False(UpdateService.VerifyPackageIntegrity(pkgPath, "1.0.0", sha, sigB64, pubXml));
        }

        [Fact]
        public void Pinned_TrustedUpdateKey_Is_Valid_3072Bit_RsaPublicKey()
        {
            using var rsa = new RSACryptoServiceProvider(new CspParameters(24)) { PersistKeyInCsp = false };
            rsa.FromXmlString(TrustedUpdateKeys.RsaPublicKeyXml);
            Assert.Equal(3072, rsa.KeySize);
            Assert.True(rsa.PublicOnly);
        }

        [Fact]
        public async Task Downgrade_Attempt_Is_Blocked_Before_Download()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => throw new InvalidOperationException("Download should not run."));
            using var api = new ApiClient(cfg, "1.0.0", handler);
            var updateService = new UpdateService(api, cfg);

            var oldManifest = new ReleaseManifestResponse
            {
                LatestVersion = "1.0.0-rc.1",
                MinSupportedVersion = "1.0.0-rc.1",
                Filename = "PrintWork-Setup-1.0.0-rc.1-x64.exe",
                DownloadUrl = "/api/updates/PrintWork-Setup-1.0.0-rc.1-x64.exe",
                Sha256 = new string('a', 64),
                Signature = "c2ln",
            };

            (bool ok, string? errorKey) = await updateService.DownloadVerifyAndLaunchInstallerAsync(oldManifest, () => { });
            Assert.False(ok);
            Assert.Equal(LocalizationKeys.UpdateDowngradeBlocked, errorKey);
            Assert.Empty(handler.Requests);
        }
    }
}
