using System;
using System.IO;
using System.IO.Compression;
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
                Filename = "PrintWork-Portable-1.2.0-x64.zip",
                DownloadUrl = "/api/updates/PrintWork-Portable-1.2.0-x64.zip",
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
                Filename = "PrintWork-Portable-1.1.0-x64.zip",
                DownloadUrl = "/api/updates/PrintWork-Portable-1.1.0-x64.zip",
                Sha256 = new string('a', 64),
                Signature = "c2ln",
            };
            Assert.Equal(UpdateEvaluationStatus.ManifestUnavailable, UpdateService.EvaluateManifest("1.0.5", brokenManifest).Status);
        }

        [Fact]
        public void VerifyPackageIntegrity_Accepts_Valid_3072Bit_RsaSha256_And_Rejects_Tampering()
        {
            using var tmp = new TempDirScope();
            string pkgPath = Path.Combine(tmp.Path, "PrintWork-Portable-1.0.0-x64.zip");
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
                Filename = "PrintWork-Portable-1.0.0-rc.1-x64.zip",
                DownloadUrl = "/api/updates/PrintWork-Portable-1.0.0-rc.1-x64.zip",
                Sha256 = new string('a', 64),
                Signature = "c2ln",
            };

            (bool ok, string? errorKey) = await updateService.DownloadVerifyAndLaunchInstallerAsync(oldManifest, () => { });
            Assert.False(ok);
            Assert.Equal(LocalizationKeys.UpdateDowngradeBlocked, errorKey);
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public void ExtractPortablePackageSafe_Extracts_Valid_Portable_Zip_With_Desktop_Exe()
        {
            using var tmp = new TempDirScope();
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry exe = zip.CreateEntry("PrintWork.Desktop.exe");
                using (var writer = new StreamWriter(exe.Open()))
                {
                    writer.Write("desktop-binary");
                }

                ZipArchiveEntry sub = zip.CreateEntry("vi/PrintWork.Desktop.resources.dll");
                using (var writer = new StreamWriter(sub.Open()))
                {
                    writer.Write("vi-res");
                }
            }

            string stageDir = Path.Combine(tmp.Path, "stage");
            Assert.True(UpdateService.ExtractPortablePackageSafe(ms, stageDir));
            Assert.True(File.Exists(Path.Combine(stageDir, "PrintWork.Desktop.exe")));
            Assert.True(File.Exists(Path.Combine(stageDir, "vi", "PrintWork.Desktop.resources.dll")));
        }

        [Fact]
        public void ExtractPortablePackageSafe_Rejects_ZipSlip_Traversal_And_Missing_Exe()
        {
            using var tmp = new TempDirScope();
            using var zipSlipStream = new MemoryStream();
            using (var zip = new ZipArchive(zipSlipStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry evil = zip.CreateEntry("../evil.txt");
                using var writer = new StreamWriter(evil.Open());
                writer.Write("pwn");
            }

            string stageSlip = Path.Combine(tmp.Path, "stage-slip");
            Assert.False(UpdateService.ExtractPortablePackageSafe(zipSlipStream, stageSlip));
            Assert.False(File.Exists(Path.Combine(tmp.Path, "evil.txt")));

            using var missingExeStream = new MemoryStream();
            using (var zip = new ZipArchive(missingExeStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                ZipArchiveEntry other = zip.CreateEntry("PrintWork.Core.dll");
                using var writer = new StreamWriter(other.Open());
                writer.Write("dll");
            }

            string stageMissing = Path.Combine(tmp.Path, "stage-missing");
            Assert.False(UpdateService.ExtractPortablePackageSafe(missingExeStream, stageMissing));
        }

        [Fact]
        public void BuildPortableSwapScript_Contains_PidWait_Robocopy_And_Relaunch()
        {
            string script = UpdateService.BuildPortableSwapScript(4242, @"C:\Temp\stage", @"D:\Apps\PrintWork");
            Assert.Contains("PARENT_PID=4242", script, StringComparison.Ordinal);
            Assert.Contains("robocopy \"%STAGE_DIR%\" \"%TARGET_DIR%\" /E /R:5 /W:1", script, StringComparison.Ordinal);
            Assert.Contains("if errorlevel 8 goto copyfailed", script, StringComparison.Ordinal);
            Assert.Contains("start \"\" \"%TARGET_DIR%\\%APP_EXE%\"", script, StringComparison.Ordinal);

            Assert.Throws<ArgumentOutOfRangeException>(() => UpdateService.BuildPortableSwapScript(0, @"C:\Temp\stage", @"D:\Apps\PrintWork"));
            Assert.Throws<ArgumentException>(() => UpdateService.BuildPortableSwapScript(4242, @"C:\Temp\stage", @"D:\Apps\""bad"));
            Assert.Throws<ArgumentException>(() => UpdateService.BuildPortableSwapScript(4242, @"C:\Temp\%OS%", @"D:\Apps\PrintWork"));
            Assert.Throws<ArgumentException>(() => UpdateService.BuildPortableSwapScript(4242, @"C:\Temp\stage", "D:\\Apps\nPrintWork"));
        }
    }
}
