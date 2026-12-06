using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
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

        [Fact]
        public async Task DownloadUpdateToFileAsync_Allows_Zip_Portable_Packages_And_Blocks_Invalid_Paths_And_Oversized_Payloads()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            byte[] zipBytes = Encoding.UTF8.GetBytes("PK-zip-fixture-payload");
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/updates/oversized.zip")
                {
                    var oversized = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(new byte[16]),
                    };
                    oversized.Content.Headers.ContentLength = (100L * 1024 * 1024) + 1;
                    return oversized;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(zipBytes),
                };
            });
            using var api = new ApiClient(cfg, "0.7.0", handler);

            string destZip = Path.Combine(tmp.Path, "PrintWork-Portable-0.8.0-x64.zip");
            await api.DownloadUpdateToFileAsync("/api/updates/PrintWork-Portable-0.8.0-x64.zip", destZip);
            Assert.Equal(zipBytes, File.ReadAllBytes(destZip));

            string destExe = Path.Combine(tmp.Path, "PrintWork-0.8.0.exe");
            await api.DownloadUpdateToFileAsync("/api/updates/PrintWork-0.8.0.exe", destExe);
            Assert.Equal(zipBytes, File.ReadAllBytes(destExe));

            foreach (string invalid in new[]
            {
                "/api/updates/.zip",
                "/api/updates/sub/pkg.zip",
                "/api/updates/pkg.zip?foo=1",
                "/api/updates/pkg.zip#frag",
                "/api/updates/pkg%2e.zip",
                "/api/updates/pkg.txt",
                "https://evil.example/pkg.zip",
            })
            {
                await Assert.ThrowsAsync<InvalidDataException>(
                    () => api.DownloadUpdateToFileAsync(invalid, Path.Combine(tmp.Path, "bad.bin")));
            }

            await Assert.ThrowsAsync<InvalidDataException>(
                () => api.DownloadUpdateToFileAsync("/api/updates/oversized.zip", Path.Combine(tmp.Path, "big.zip")));
        }

        [Fact]
        public void SoftUpdate_And_MandatoryUpdate_Desktop_Flow_Contracts()
        {
            string desktopDir = FindDesktopProjectDir();
            string gateCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "UpdateGateWindow.xaml.cs"));
            string settingsCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "SettingsDialog.xaml.cs"));
            string loginCs = File.ReadAllText(Path.Combine(desktopDir, "Views", "LoginWindow.xaml.cs"));
            string appCs = File.ReadAllText(Path.Combine(desktopDir, "App.xaml.cs"));

            Assert.Contains("bool isMandatory = true", gateCs, StringComparison.Ordinal);
            Assert.Contains("if (!_isMandatory)\r\n            {\r\n                Close();\r\n                return;\r\n            }", gateCs.Replace("\r\n", "\n").Replace("\n", "\r\n"), StringComparison.Ordinal);
            Assert.Contains("UpdateEvaluationStatus.MandatoryUpdateRequired", settingsCs, StringComparison.Ordinal);
            Assert.Contains("_launchSoftUpdate(res.Manifest)", settingsCs, StringComparison.Ordinal);
            Assert.Contains("endpoint_catalog_empty", settingsCs, StringComparison.Ordinal);
            Assert.Contains("OpenSoftUpdateDialog(this, _vm.AvailableManifest)", loginCs, StringComparison.Ordinal);
            Assert.Contains("public void OpenSoftUpdateDialog(", appCs, StringComparison.Ordinal);
            Assert.Contains("isMandatory: false", appCs, StringComparison.Ordinal);
        }

        private static string FindDesktopProjectDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, "src", "PrintWork.Desktop");
                if (Directory.Exists(direct))
                {
                    return direct;
                }
                string nested = Path.Combine(dir.FullName, "client", "src", "PrintWork.Desktop");
                if (Directory.Exists(nested))
                {
                    return nested;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate PrintWork.Desktop directory.");
        }
    }
}
