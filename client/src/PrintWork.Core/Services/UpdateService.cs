using System;
using System.Diagnostics;
using System.IO;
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
    }

    public sealed class UpdateService
    {
        private const int MinimumRsaKeySizeBits = 3072;
        private readonly ApiClient _apiClient;
        private readonly LocalConfigStore _configStore;

        public UpdateService(ApiClient apiClient, LocalConfigStore configStore)
        {
            _apiClient = apiClient;
            _configStore = configStore;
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

        public async Task<UpdateEvaluationResult> CheckForUpdatesAsync(CancellationToken ct = default)
        {
            try
            {
                ReleaseManifestResponse manifest = await _apiClient.GetVersionAsync(ct);
                return EvaluateManifest(_apiClient.ClientVersion, manifest);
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
                };
            }
        }

        public static string ComputeFileSha256Hex(string filePath)
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ComputeStreamSha256Hex(stream);
        }

        private static string ComputeStreamSha256Hex(Stream stream)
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

        private static bool VerifyPackageStreamIntegrity(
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
                await _apiClient.DownloadUpdateToFileAsync(expectedUrl, partPath, progress, ct);
                if (!VerifyPackageIntegrity(partPath, manifest.LatestVersion, manifest.Sha256, manifest.Signature))
                {
                    TryDeleteFile(partPath);
                    return (false, LocalizationKeys.UpdateIntegrityFailed);
                }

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
                Process.Start(new ProcessStartInfo(finalPath, $"/VERYSILENT /NORESTART /WAITPID={pid}")
                {
                    UseShellExecute = false,
                });
                requestAppExit();
                return (true, null);
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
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
