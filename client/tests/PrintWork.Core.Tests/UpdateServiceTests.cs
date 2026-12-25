using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class UpdateServiceTests
    {
        [Fact]
        public async Task PreparePortableUpdateRejectsUnsignedPackageAndLeavesNoRunFolder()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            byte[] zip;
            using (var ms = new MemoryStream())
            {
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using var writer = new StreamWriter(archive.CreateEntry("PrintWork.Desktop.exe").Open());
                    writer.Write("v1.1.0");
                }
                zip = ms.ToArray();
            }
            string sha;
            using (var sha256 = SHA256.Create())
            {
                sha = BitConverter.ToString(sha256.ComputeHash(zip)).Replace("-", string.Empty).ToLowerInvariant();
            }
            using var handler = new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) });
            using var api = new ApiClient(store, "1.0.0", handler);
            var updates = new UpdateService(api, store);
            var manifest = new ReleaseManifestResponse
            {
                LatestVersion = "1.1.0",
                MinSupportedVersion = "1.0.0",
                Filename = "PrintWork-Portable-1.1.0-x64.zip",
                DownloadUrl = "/api/updates/PrintWork-Portable-1.1.0-x64.zip",
                Sha256 = sha,
                Signature = Convert.ToBase64String(new byte[384]),
            };

            var (prepared, error) = await updates.PreparePortableUpdateAsync(manifest);

            Assert.Null(prepared);
            Assert.Equal(LocalizationKeys.UpdateIntegrityFailed, error);
            Assert.Empty(Directory.GetDirectories(store.UpdatesDirectory));
            manifest.LatestVersion = "1.0.0";
            Assert.Equal(LocalizationKeys.UpdateDowngradeBlocked, (await updates.PreparePortableUpdateAsync(manifest)).ErrorKey);
        }

        [Fact]
        public void ServerHelloRaisesSoftSignalOncePerVersionAndNeverLocks()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var api = new ApiClient(store, "1.1.0", new StubHttpHandler((_, _) => throw new InvalidOperationException("no network")));
            var updates = new UpdateService(api, store);
            var announced = new System.Collections.Generic.List<string>();
            updates.UpdateAvailable += (_, version) => announced.Add(version);

            Assert.Equal(UpdateEvaluationStatus.SoftUpdateAvailable, updates.ObserveServerHello(new ServerHello("1.2.0", "1.0.0")));
            Assert.Equal(UpdateEvaluationStatus.SoftUpdateAvailable, updates.ObserveServerHello(new ServerHello("1.2.0", "1.0.0")));
            Assert.Equal(UpdateEvaluationStatus.UpToDate, updates.ObserveServerHello(new ServerHello("1.1.0", "1.0.0")));
            Assert.Equal(UpdateEvaluationStatus.ManifestUnavailable, updates.ObserveServerHello(new ServerHello("bad", "1.0.0")));
            Assert.Equal(UpdateEvaluationStatus.SoftUpdateAvailable, updates.ObserveServerHello(new ServerHello("1.3.0", "1.0.0")));

            Assert.Equal(new[] { "1.2.0", "1.3.0" }, announced);
            Assert.False(updates.IsMandatoryLocked);
        }

        [Fact]
        public async Task MandatoryLockFromHelloOr426SurvivesLaterFailedAndNewerChecks()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            var updates = new UpdateService(api, store);
            int lockNotices = 0;
            updates.MandatoryUpdateRequired += (_, _) => lockNotices++;

            Assert.Equal(UpdateEvaluationStatus.MandatoryUpdateRequired, updates.ObserveServerHello(new ServerHello("2.0.0", "2.0.0")));
            updates.MarkUpgradeRequired();
            Assert.Equal(UpdateEvaluationStatus.ManifestUnavailable, (await updates.CheckForUpdatesAsync()).Status);
            Assert.Equal(UpdateEvaluationStatus.UpToDate, updates.ObserveServerHello(new ServerHello("1.0.0", "1.0.0")));

            Assert.True(updates.IsMandatoryLocked);
            Assert.Equal(1, lockNotices);
        }

        [Fact]
        public async Task ConcurrentChecksFromBothShellsShareOneRequest()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int requests = 0;
            using var handler = new StubHttpHandler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                release.Task.Wait(TimeSpan.FromSeconds(5));
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    "{\"latest_version\":\"1.2.0\",\"min_supported_version\":\"1.0.0\"}");
            });
            using var api = new ApiClient(store, "1.1.0", handler);
            var updates = new UpdateService(api, store);

            Task<UpdateEvaluationResult> first = updates.CheckForUpdatesAsync();
            Task<UpdateEvaluationResult> second = updates.CheckForUpdatesAsync();
            release.SetResult(true);

            Assert.Same(first, second);
            Assert.Equal(UpdateEvaluationStatus.SoftUpdateAvailable, (await first).Status);
            Assert.Equal(1, Volatile.Read(ref requests));
            await updates.CheckForUpdatesAsync();
            Assert.Equal(2, Volatile.Read(ref requests));
        }

        [Theory]
        [InlineData("{\"type\":\"server.hello\",\"latest_version\":\"1.2.0\",\"min_supported_version\":\"1.0.0\"}", true)]
        [InlineData("{\"type\":\"server.hello\",\"latest_version\":\"1.2.0\"}", false)]
        [InlineData("{\"type\":\"stream_ready\",\"latest_version\":\"1.2.0\",\"min_supported_version\":\"1.0.0\"}", false)]
        [InlineData("{\"type\":\"server.hello\",\"latest_version\":12,\"min_supported_version\":\"1.0.0\"}", false)]
        [InlineData("not json", false)]
        public void ServerHelloParserNeedsBothVersionStrings(string json, bool parsed)
        {
            ServerHello? hello = SseEventListener.TryParseServerHello(json);
            Assert.Equal(parsed, hello is not null);
            if (parsed)
            {
                Assert.Equal("1.2.0", hello!.LatestVersion);
                Assert.Equal("1.0.0", hello.MinSupportedVersion);
            }
        }

        [Fact]
        public async Task EventsStreamHelloReachesUpdateServiceBeforeStreamReady()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig { ServerBaseUrl = "http://127.0.0.1:1", EventsTransport = "sse" });
            const string stream =
                "data: {\"type\":\"server.hello\",\"latest_version\":\"1.4.0\",\"min_supported_version\":\"1.0.0\"}\n\n" +
                "data: {\"type\":\"stream_ready\"}\n\n";
            using var handler = new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(stream, Encoding.UTF8, "text/event-stream"),
            });
            using var api = new ApiClient(store, "1.1.0", handler);
            api.SetBearerToken("fixture-session");
            using var listener = new SseEventListener(store, api, handler);
            var updates = new UpdateService(api, store);
            updates.Attach(listener);
            var announced = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            updates.UpdateAvailable += (_, version) => announced.TrySetResult(version);
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.EventReceived += (_, message) =>
            {
                Assert.NotEqual(SseEventListener.ServerHelloType, message.Type);
                if (message.Type == "stream_ready")
                {
                    ready.TrySetResult(announced.Task.IsCompleted);
                }
            };

            listener.Start();
            try
            {
                Assert.Same(ready.Task, await Task.WhenAny(ready.Task, Task.Delay(5000)));
                Assert.True(await ready.Task);
                Assert.Equal("1.4.0", await announced.Task);
            }
            finally
            {
                await listener.StopAsync();
            }
        }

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

            foreach (string? invalid in new string?[]
            {
                null,
                "/api/updates/.zip",
                "/api/updates/..",
                "/api/updates/../pkg.zip",
                "/api/updates/sub/pkg.zip",
                "/api/updates/pkg.zip\\evil",
                "/api/updates/pkg.zip:stream",
                "/api/updates/pkg|bad.zip",
                "/api/updates/pkg<bad>.zip",
                "/api/updates/pkg\"bad.zip",
                "/api/updates/pkg\0.zip",
                "/api/updates/pkg.zip?foo=1",
                "/api/updates/pkg.zip#frag",
                "/api/updates/pkg%2e.zip",
                "/api/updates/pkg.txt",
                "https://evil.example/pkg.zip",
            })
            {
                await Assert.ThrowsAsync<InvalidDataException>(
                    () => api.DownloadUpdateToFileAsync(invalid!, Path.Combine(tmp.Path, "bad.bin")));
            }

            await Assert.ThrowsAsync<InvalidDataException>(
                () => api.DownloadUpdateToFileAsync("/api/updates/oversized.zip", Path.Combine(tmp.Path, "big.zip")));
        }

        [Fact]
        public async Task DownloadUpdateToFileAsync_Enforces_100MiB_Limit_On_Chunked_Stream_Without_ContentLength()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FixedLengthZeroStream((100L * 1024 * 1024) + 1)),
            });
            using var api = new ApiClient(cfg, "0.7.0", handler);

            await Assert.ThrowsAsync<InvalidDataException>(
                () => api.DownloadUpdateToFileAsync(
                    "/api/updates/PrintWork-Portable-0.8.0-x64.zip",
                    Path.Combine(tmp.Path, "chunked-big.zip")));
        }

        [Fact]
        public async Task DownloadUpdateToFileAsync_PinnedTrustedCatalog_Downloads_Zip_Without_Authorization()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            const string deployment = "77dd6a1d-342f-4ae7-a534-b27334063f13";
            TrustedEndpointCatalog catalog = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[{\"id\":\"trusted\",\"label\":\"Trusted\"," +
                "\"origin\":\"https://trusted.example.test\",\"expected_dns_name\":\"trusted.example.test\"," +
                "\"expected_deployment_id\":\"" + deployment + "\",\"pins\":[]}]}");

            byte[] zipBytes = Encoding.UTF8.GetBytes("PK-pinned-zip");
            using var handler = new StubHttpHandler((req, _) =>
            {
                Assert.Equal("trusted.example.test", req.RequestUri!.Host);
                Assert.Null(req.Headers.Authorization);
                return req.RequestUri.AbsolutePath switch
                {
                    "/api/health" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + deployment + "\"}"),
                    "/api/version" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"latest_version\":\"0.8.0\",\"min_supported_version\":\"0.8.0\"}"),
                    "/api/updates/PrintWork-Portable-0.8.0-x64.zip" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(zipBytes),
                    },
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                };
            });

            using var api = new ApiClient(cfg, "0.7.0", handler, catalog);
            _ = await api.GetVersionAsync();
            string dest = Path.Combine(tmp.Path, "pinned.zip");
            await api.DownloadUpdateToFileAsync("/api/updates/PrintWork-Portable-0.8.0-x64.zip", dest);
            Assert.Equal(zipBytes, File.ReadAllBytes(dest));
        }

        [Fact]
        public async Task DownloadVerifyAndLaunchInstallerAsync_Cancellation_Aborts_And_Cleans_Part_File()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            using var cts = new CancellationTokenSource();
            bool exitCalled = false;
            using var handler = new StubHttpHandler((_, _) =>
            {
                cts.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(cts.Token).Result;
            });
            using var api = new ApiClient(cfg, "0.7.0", handler);
            var updateService = new UpdateService(api, cfg);
            var manifest = new ReleaseManifestResponse
            {
                LatestVersion = "0.8.0",
                MinSupportedVersion = "0.8.0",
                Filename = "PrintWork-Portable-0.8.0-x64.zip",
                DownloadUrl = "/api/updates/PrintWork-Portable-0.8.0-x64.zip",
                Sha256 = new string('a', 64),
                Signature = "c2ln",
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => updateService.DownloadVerifyAndLaunchInstallerAsync(manifest, () => exitCalled = true, ct: cts.Token));
            Assert.False(exitCalled);
            Assert.False(File.Exists(Path.Combine(cfg.UpdatesDirectory, manifest.Filename)));
            Assert.False(File.Exists(Path.Combine(cfg.UpdatesDirectory, manifest.Filename + ".part")));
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
            Assert.Contains("_downloadCts.Cancel()", gateCs, StringComparison.Ordinal);
            Assert.Contains("MandatoryUpdateRequired", gateCs, StringComparison.Ordinal);
            Assert.Contains("if (!_isMandatory)\r\n            {\r\n                Close();\r\n                return;\r\n            }", gateCs.Replace("\r\n", "\n").Replace("\n", "\r\n"), StringComparison.Ordinal);
            Assert.Contains("UpdateEvaluationStatus.MandatoryUpdateRequired", settingsCs, StringComparison.Ordinal);
            Assert.Contains("UpdateEvaluationStatus.SoftUpdateAvailable", settingsCs, StringComparison.Ordinal);
            Assert.Contains("_launchSoftUpdate(res.Manifest)", settingsCs, StringComparison.Ordinal);
            Assert.Contains("endpoint_catalog_empty", settingsCs, StringComparison.Ordinal);
            Assert.Contains("OpenSoftUpdateDialog(this, _vm.AvailableManifest)", loginCs, StringComparison.Ordinal);
            Assert.Contains("public void OpenSoftUpdateDialog(", appCs, StringComparison.Ordinal);
            Assert.Contains("MandatoryUpdateRequired", appCs, StringComparison.Ordinal);
            Assert.Contains("onMandatoryUpdateRequired: OpenUpdateGate", appCs, StringComparison.Ordinal);
            Assert.Contains("isMandatory: false", appCs, StringComparison.Ordinal);
        }

        private sealed class FixedLengthZeroStream : Stream
        {
            private readonly long _length;
            private long _position;

            public FixedLengthZeroStream(long length) => _length = length;

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position { get => _position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                long remaining = _length - _position;
                if (remaining <= 0)
                {
                    return 0;
                }
                int toRead = (int)Math.Min(count, remaining);
                Array.Clear(buffer, offset, toRead);
                _position += toRead;
                return toRead;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
