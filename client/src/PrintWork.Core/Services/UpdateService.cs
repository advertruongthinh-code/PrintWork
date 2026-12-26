using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public enum UpdateEvaluationStatus
    {
        UpToDate = 0,
        SoftUpdateAvailable = 1,
        MandatoryUpdateRequired = 2,
        ManifestUnavailable = 3,
    }

    public sealed class UpdateEvaluationResult
    {
        public UpdateEvaluationStatus Status { get; set; }
        public string CurrentVersion { get; set; } = string.Empty;
        public ReleaseManifestResponse? Manifest { get; set; }
        /// <summary>The manifest is unavailable because the server stopped answering.</summary>
        public bool TimedOut { get; set; }
    }

    public sealed class PreparedPortableUpdate
    {
        internal PreparedPortableUpdate(PortableSwapJournal journal, string packagePath, string recoveryDirectory,
            ReleaseManifestResponse manifest)
        {
            Journal = journal;
            PackagePath = packagePath;
            RecoveryDirectory = recoveryDirectory;
            Manifest = manifest;
        }

        public PortableSwapJournal Journal { get; }
        public string RunId => Journal.RunId;
        public string InstallRoot => Journal.TargetDir;
        public string PackagePath { get; }

        /// <summary>Verified copy of the running Desktop, started with <c>--apply-portable-update</c>.</summary>
        public string RecoveryDirectory { get; }
        public ReleaseManifestResponse Manifest { get; }
    }

    public sealed class UpdateService
    {
        private const int MinimumRsaKeySizeBits = 3072;
        private readonly ApiClient _apiClient;
        private readonly LocalConfigStore _configStore;
        private readonly object _sync = new();
        private Task<UpdateEvaluationResult>? _inflightCheck;
        private string? _announcedVersion;
        private int _mandatoryLocked;

        public UpdateService(ApiClient apiClient, LocalConfigStore configStore)
        {
            _apiClient = apiClient;
            _configStore = configStore;
            _apiClient.UpgradeRequired += (_, _) => MarkUpgradeRequired();
        }

        /// <summary>Test hook: folder the running Desktop is copied from and whose install is updated.</summary>
        internal string AppDirectory { get; set; } = AppDomain.CurrentDomain.BaseDirectory;

        /// <summary>Test hook: key that signed a fixture package; null means the pinned release key.</summary>
        internal string? PublicKeyXmlOverride { get; set; }

        /// <summary>Soft signal: a newer optional version exists. Raised once per announced version.</summary>
        public event EventHandler<string>? UpdateAvailable;

        /// <summary>Raised once when the process enters the mandatory-update lock.</summary>
        public event EventHandler? MandatoryUpdateRequired;

        /// <summary>
        /// Process-lifetime lock set by a mandatory result, HTTP 426 or a hello below the minimum.
        /// A later failed or newer check never clears it.
        /// </summary>
        public bool IsMandatoryLocked => Volatile.Read(ref _mandatoryLocked) == 1;

        public void MarkUpgradeRequired()
        {
            if (Interlocked.Exchange(ref _mandatoryLocked, 1) == 0)
            {
                MandatoryUpdateRequired?.Invoke(this, EventArgs.Empty);
            }
        }

        /// <summary>Wires the events stream: server.hello drives the soft signal, 426 drives the lock.</summary>
        public void Attach(SseEventListener listener)
        {
            listener.ServerHelloReceived += (_, hello) => ObserveServerHello(hello);
            listener.UpgradeRequired += (_, _) => MarkUpgradeRequired();
        }

        public UpdateEvaluationStatus ObserveServerHello(ServerHello hello)
        {
            UpdateEvaluationStatus status = EvaluateManifest(_apiClient.ClientVersion, new ReleaseManifestResponse
            {
                LatestVersion = hello.LatestVersion,
                MinSupportedVersion = hello.MinSupportedVersion,
            }).Status;
            Publish(status, hello.LatestVersion);
            return status;
        }

        private void Publish(UpdateEvaluationStatus status, string? latestVersion)
        {
            if (status == UpdateEvaluationStatus.MandatoryUpdateRequired)
            {
                MarkUpgradeRequired();
            }
            else if (status == UpdateEvaluationStatus.SoftUpdateAvailable && latestVersion is not null &&
                !string.Equals(Interlocked.Exchange(ref _announcedVersion, latestVersion), latestVersion, StringComparison.Ordinal))
            {
                UpdateAvailable?.Invoke(this, latestVersion);
            }
        }

        public static UpdateEvaluationResult EvaluateManifest(
            string currentVersionRaw,
            ReleaseManifestResponse? manifest)
        {
            if (manifest is null ||
                !PrintWorkSemVer.TryParse(currentVersionRaw, out PrintWorkSemVer? current) ||
                current is null ||
                !PrintWorkSemVer.TryParse(manifest.MinSupportedVersion, out PrintWorkSemVer? minSupported) ||
                minSupported is null ||
                !PrintWorkSemVer.TryParse(manifest.LatestVersion, out PrintWorkSemVer? latest) ||
                latest is null ||
                minSupported > latest)
            {
                return new UpdateEvaluationResult
                {
                    Status = UpdateEvaluationStatus.ManifestUnavailable,
                    CurrentVersion = currentVersionRaw,
                    Manifest = manifest,
                };
            }

            if (current < minSupported)
            {
                return new UpdateEvaluationResult
                {
                    Status = UpdateEvaluationStatus.MandatoryUpdateRequired,
                    CurrentVersion = current.Raw,
                    Manifest = manifest,
                };
            }

            if (current < latest)
            {
                return new UpdateEvaluationResult
                {
                    Status = UpdateEvaluationStatus.SoftUpdateAvailable,
                    CurrentVersion = current.Raw,
                    Manifest = manifest,
                };
            }

            return new UpdateEvaluationResult
            {
                Status = UpdateEvaluationStatus.UpToDate,
                CurrentVersion = current.Raw,
                Manifest = manifest,
            };
        }

        /// <summary>Concurrent callers (WPF and Web) share one in-flight request; no timer is started.</summary>
        public Task<UpdateEvaluationResult> CheckForUpdatesAsync(CancellationToken ct = default, TrustedEndpoint? chosen = null)
        {
            lock (_sync)
            {
                // One under way may be asking another server than the chosen one.
                if (chosen is null && _inflightCheck is { IsCompleted: false } running)
                {
                    return running;
                }
                return _inflightCheck = CheckCoreAsync(ct, chosen);
            }
        }

        private async Task<UpdateEvaluationResult> CheckCoreAsync(CancellationToken ct, TrustedEndpoint? chosen)
        {
            try
            {
                ReleaseManifestResponse manifest = await _apiClient.GetVersionAsync(ct, chosen);
                UpdateEvaluationResult result = EvaluateManifest(_apiClient.ClientVersion, manifest);
                Publish(result.Status, manifest.LatestVersion);
                return result;
            }
            catch (ApiException ex)
            {
                _configStore.LogWarning($"Version check API error ({(int)ex.StatusCode}): {ex.ErrorCode}");
                return new UpdateEvaluationResult
                {
                    Status = UpdateEvaluationStatus.ManifestUnavailable,
                    CurrentVersion = _apiClient.ClientVersion,
                };
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                _configStore.LogWarning($"Version check offline fallback: {ex.Message}");
                return new UpdateEvaluationResult
                {
                    Status = UpdateEvaluationStatus.ManifestUnavailable,
                    CurrentVersion = _apiClient.ClientVersion,
                    TimedOut = ex is TimeoutException,
                };
            }
        }

        public static string ComputeFileSha256Hex(string filePath)
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ComputeStreamSha256Hex(stream);
        }

        internal static string ComputeStreamSha256Hex(Stream stream)
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(stream);
            var sb = new StringBuilder(64);
            foreach (byte b in hash)
            {
                sb.Append(b.ToString("x2"));
            }
            return sb.ToString();
        }

        public static bool VerifyPackageIntegrity(
            string filePath,
            string expectedVersion,
            string expectedSha256,
            string base64Signature,
            string? publicKeyXmlOverride = null)
        {
            if (!File.Exists(filePath))
            {
                return false;
            }
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return VerifyPackageStreamIntegrity(
                stream,
                expectedVersion,
                expectedSha256,
                base64Signature,
                publicKeyXmlOverride);
        }

        internal static bool VerifyPackageStreamIntegrity(
            Stream stream,
            string expectedVersion,
            string expectedSha256,
            string base64Signature,
            string? publicKeyXmlOverride = null)
        {
            if (string.IsNullOrWhiteSpace(expectedVersion) ||
                string.IsNullOrWhiteSpace(expectedSha256) ||
                string.IsNullOrWhiteSpace(base64Signature))
            {
                return false;
            }

            string normalizedSha = expectedSha256.Trim().ToLowerInvariant();
            string actualSha = ComputeStreamSha256Hex(stream);
            if (!string.Equals(actualSha, normalizedSha, StringComparison.Ordinal))
            {
                return false;
            }

            byte[] signatureBytes;
            try
            {
                signatureBytes = Convert.FromBase64String(base64Signature.Trim());
            }
            catch (FormatException)
            {
                return false;
            }

            string payloadString = $"{expectedVersion.Trim()}:{normalizedSha}";
            byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadString);
            string keyXml = string.IsNullOrWhiteSpace(publicKeyXmlOverride)
                ? TrustedUpdateKeys.RsaPublicKeyXml
                : publicKeyXmlOverride!;

            var csp = new CspParameters(24);
            using var rsa = new RSACryptoServiceProvider(csp) { PersistKeyInCsp = false };
            rsa.FromXmlString(keyXml);
            if (rsa.KeySize < MinimumRsaKeySizeBits)
            {
                return false;
            }
            string? sha256Oid = CryptoConfig.MapNameToOID("SHA256");
            if (string.IsNullOrEmpty(sha256Oid))
            {
                return false;
            }
            return rsa.VerifyData(payloadBytes, sha256Oid, signatureBytes);
        }

        public async Task<(bool Success, string? ErrorKey)> DownloadVerifyAndLaunchInstallerAsync(
            ReleaseManifestResponse manifest,
            Action requestAppExit,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            if (!PrintWorkSemVer.TryParse(_apiClient.ClientVersion, out PrintWorkSemVer? current) ||
                current is null ||
                !PrintWorkSemVer.TryParse(manifest.LatestVersion, out PrintWorkSemVer? target) ||
                target is null ||
                target <= current)
            {
                return (false, LocalizationKeys.UpdateDowngradeBlocked);
            }

            // Installer .exe only; a Portable .zip goes through PreparePortableUpdateAsync and the two-phase handoff.
            string safeFileName = Path.GetFileName(manifest.Filename.Trim());
            if (string.IsNullOrWhiteSpace(safeFileName) ||
                !safeFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(safeFileName, manifest.Filename.Trim(), StringComparison.Ordinal))
            {
                return (false, LocalizationKeys.UpdateIntegrityFailed);
            }

            string expectedUrl = $"/api/updates/{safeFileName}";
            if (!string.Equals(manifest.DownloadUrl.Trim(), expectedUrl, StringComparison.Ordinal))
            {
                return (false, LocalizationKeys.UpdateIntegrityFailed);
            }

            Directory.CreateDirectory(_configStore.UpdatesDirectory);
            string finalPath = Path.Combine(_configStore.UpdatesDirectory, safeFileName);
            string partPath = finalPath + ".part";
            if (File.Exists(partPath))
            {
                File.Delete(partPath);
            }

            try
            {
                await _apiClient.DownloadUpdateToFileAsync(expectedUrl, partPath, progress, ct, manifest.Endpoint);
                if (!VerifyPackageIntegrity(partPath, manifest.LatestVersion, manifest.Sha256, manifest.Signature))
                {
                    TryDeleteFile(partPath);
                    return (false, LocalizationKeys.UpdateIntegrityFailed);
                }

                ct.ThrowIfCancellationRequested();
                if (File.Exists(finalPath))
                {
                    File.Delete(finalPath);
                }
                File.Move(partPath, finalPath);

                // Keep a read-shared handle open across verification and launch to prevent swap TOCTOU.
                using var pinnedStream = new FileStream(finalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!VerifyPackageStreamIntegrity(pinnedStream, manifest.LatestVersion, manifest.Sha256, manifest.Signature))
                {
                    return (false, LocalizationKeys.UpdateIntegrityFailed);
                }

                int pid = Process.GetCurrentProcess().Id;
                ct.ThrowIfCancellationRequested();
                Process.Start(new ProcessStartInfo(finalPath, $"/VERYSILENT /NORESTART /WAITPID={pid}")
                {
                    UseShellExecute = false,
                });
                requestAppExit();
                return (true, null);
            }
            catch (TimeoutException)
            {
                TryDeleteFile(partPath);
                return (false, LocalizationKeys.UpdateTimeout);
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
            }
        }

        /// <summary>
        /// Preparation phase of the two-phase Portable update: downloads and verifies the signed package into
        /// <c>UpdatesDirectory/&lt;run_id&gt;/</c>, test-extracts it, copies the running Desktop to
        /// <c>recovery/</c> and writes the journal. Nothing in the install folder changes here.
        /// </summary>
        public async Task<(PreparedPortableUpdate? Prepared, string? ErrorKey)> PreparePortableUpdateAsync(
            ReleaseManifestResponse manifest, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            string safeFileName = Path.GetFileName(manifest.Filename.Trim());
            if (!PrintWorkSemVer.TryParse(_apiClient.ClientVersion, out PrintWorkSemVer? current) || current is null ||
                !PrintWorkSemVer.TryParse(manifest.LatestVersion, out PrintWorkSemVer? target) || target is null ||
                target <= current)
            {
                return (null, LocalizationKeys.UpdateDowngradeBlocked);
            }
            if (!safeFileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(safeFileName, manifest.Filename.Trim(), StringComparison.Ordinal) ||
                !string.Equals(manifest.DownloadUrl.Trim(), $"/api/updates/{safeFileName}", StringComparison.Ordinal))
            {
                return (null, LocalizationKeys.UpdateIntegrityFailed);
            }

            string appDir = Path.GetFullPath(AppDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var swap = new PortableSwapService(_configStore, appDir);
            string installRoot = swap.InstallRootOf(appDir);
            if (!swap.IsSafeTarget(installRoot))
            {
                return (null, LocalizationKeys.UpdateUnsafeLocation);
            }
            PortableSwapJournal journal = swap.BeginRun(installRoot,
                new PortablePackageInfo { Version = current.Raw },
                new PortablePackageInfo { Version = manifest.LatestVersion, Sha256 = manifest.Sha256.Trim().ToLowerInvariant() });
            string runDir = swap.RunDirectory(journal.RunId);
            string packagePath = swap.PackagePath(journal.RunId);
            string checkDir = Path.Combine(runDir, "check");
            try
            {
                await _apiClient.DownloadUpdateToFileAsync($"/api/updates/{safeFileName}", packagePath + ".part", progress, ct, manifest.Endpoint);
                File.Move(packagePath + ".part", packagePath);
                bool valid;
                using (var pinned = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    valid = VerifyPackageStreamIntegrity(pinned, manifest.LatestVersion, manifest.Sha256, manifest.Signature, PublicKeyXmlOverride) &&
                        ExtractPortablePackageSafe(pinned, checkDir);
                }
                TryDeleteDirectory(checkDir);
                if (!valid)
                {
                    TryDeleteDirectory(runDir);
                    return (null, LocalizationKeys.UpdateIntegrityFailed);
                }

                ct.ThrowIfCancellationRequested();
                swap.SaveManifest(journal.RunId, manifest);
                string? recovery = swap.PrepareRecoveryCopy(journal, appDir);
                if (recovery is null)
                {
                    TryDeleteDirectory(runDir);
                    return (null, LocalizationKeys.UpdateIntegrityFailed);
                }
                return (new PreparedPortableUpdate(journal, packagePath, recovery, manifest), null);
            }
            catch (TimeoutException)
            {
                TryDeleteDirectory(runDir);
                return (null, LocalizationKeys.UpdateTimeout);
            }
            catch
            {
                TryDeleteDirectory(runDir);
                throw;
            }
        }

        /// <summary>The fixed-launcher root when running from <c>app-&lt;version&gt;</c>, else the flat app folder.</summary>
        public static string FindInstallRoot(string appDir)
        {
            string? parent = Path.GetDirectoryName(appDir);
            return parent is not null && PortableLayout.IsAppDirName(Path.GetFileName(appDir)) &&
                File.Exists(Path.Combine(parent, PortableLayout.CurrentFileName))
                ? parent
                : appDir;
        }

        public static bool ExtractPortablePackageSafe(Stream zipStream, string stageDir)
        {
            if (zipStream is null || string.IsNullOrWhiteSpace(stageDir))
            {
                return false;
            }

            if (zipStream.CanSeek)
            {
                zipStream.Position = 0;
            }

            Directory.CreateDirectory(stageDir);
            string stageRoot = Path.GetFullPath(stageDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            try
            {
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string normalized = entry.FullName
                        .Replace('/', Path.DirectorySeparatorChar)
                        .Replace('\\', Path.DirectorySeparatorChar);
                    if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized))
                    {
                        return false;
                    }

                    string destPath = Path.GetFullPath(Path.Combine(stageDir, normalized));
                    if (!destPath.StartsWith(stageRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                        entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    {
                        Directory.CreateDirectory(destPath);
                        continue;
                    }

                    string? parentDir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    using Stream entryStream = entry.Open();
                    using var outFile = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    entryStream.CopyTo(outFile);
                }
            }
            catch (InvalidDataException)
            {
                return false;
            }

            return File.Exists(Path.Combine(stageDir, "PrintWork.Desktop.exe"));
        }

        /// <summary>True when every file of the package exists under <paramref name="dir"/> with the same bytes.</summary>
        internal static bool MatchesPackage(Stream zipStream, string dir)
        {
            if (!File.Exists(Path.Combine(dir, PortableLayout.AppExeName)))
            {
                return false;
            }
            zipStream.Position = 0;
            try
            {
                using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.FullName.EndsWith("/", StringComparison.Ordinal) || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    string path = Path.Combine(dir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(path))
                    {
                        return false;
                    }
                    using Stream packed = entry.Open();
                    using var onDisk = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (!string.Equals(ComputeStreamSha256Hex(packed), ComputeStreamSha256Hex(onDisk), StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Ignore cleanup error after failed extraction.
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignore cleanup error after failed verification.
            }
        }
    }
}
