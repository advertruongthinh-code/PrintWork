using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>The small state files of a run: the deploy log, the tmp folder and the min_supported_version in the release manifest.</summary>
    public sealed class DeployStateService
    {
        private const int MaxLogBytes = 512 * 1024;
        private const int MaxManifestBytes = 64 * 1024;
        private static readonly Regex SafeToken = new Regex(@"\A[A-Za-z0-9._-]{1,128}\z", RegexOptions.CultureInvariant);

        private readonly NasShell _shell;
        private readonly IRemoteFileSystem _files;
        private readonly NasLayout _layout;
        private readonly int _uid;
        private readonly int _gid;
        private readonly Func<DateTime> _utcNow;

        public DeployStateService(NasShell shell, IRemoteFileSystem files, NasLayout layout, int uid, int gid, Func<DateTime> utcNow)
        {
            _shell = shell ?? throw new ArgumentNullException(nameof(shell));
            _files = files ?? throw new ArgumentNullException(nameof(files));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _uid = uid;
            _gid = gid;
            _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        }

        /// <summary>Appends one line to deploy-state/deploy.log. Only enum names, file names and versions go in: never a message or a secret.</summary>
        public async Task AppendLogAsync(DeployResult result, CancellationToken ct)
        {
            if (result is null)
            {
                throw new ArgumentNullException(nameof(result));
            }

            string line = string.Format(
                CultureInfo.InvariantCulture,
                "{0} outcome={1} phase={2} code={3} backup={4} min_supported_version={5}",
                _utcNow().ToUniversalTime().ToString(ConfigGenerator.RoleMappingTimeFormat, CultureInfo.InvariantCulture),
                result.Outcome,
                result.LastPhase,
                result.Code?.ToString() ?? "-",
                Safe(result.BackupFileName),
                Safe(result.FinalMinSupportedVersion));

            // Only the tail is kept, so a log that grew past the limit rotates itself instead of blocking every later run.
            string existing = await _shell.ReadTailTextAsync(_layout.DeployLogFile, MaxLogBytes, ct).ConfigureAwait(false) ?? string.Empty;
            await _files.WriteAtomicAsync(_layout.DeployLogFile, new UTF8Encoding(false).GetBytes(existing + line + "\n"), "0600", _uid, _gid, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Creates tmp/&lt;stamp&gt; for the downloaded packages (private, owned by the PrintWork account, parents included) and returns its path.
        /// </summary>
        public async Task<string> PrepareTmpFolderAsync(string stamp, CancellationToken ct)
        {
            string folder = _layout.TmpFolder(stamp);
            await _shell.MakeDirectoryAsync(_layout.TmpDir, "0700", _uid, _gid, ct).ConfigureAwait(false);
            await _shell.MakeDirectoryAsync(folder, "0700", _uid, _gid, ct).ConfigureAwait(false);
            return folder;
        }

        /// <summary>Removes tmp/&lt;stamp&gt; (the downloaded packages). Nothing to remove is fine.</summary>
        public Task CleanTempAsync(string? tmpStamp, CancellationToken ct) =>
            string.IsNullOrEmpty(tmpStamp) ? Task.CompletedTask : _shell.RemoveRunFolderAsync(_layout.TmpFolder(tmpStamp!), ct);

        /// <summary>
        /// Rewrites only min_supported_version in release-manifest.json, atomically (design P10 and the recovery that puts the old value back).
        /// The value never exceeds latest_version; every other field is kept as it is.
        /// </summary>
        public async Task SetMinSupportedVersionAsync(string version, CancellationToken ct)
        {
            if (!PrintWorkSemVer.TryParse(version, out PrintWorkSemVer? wanted) || wanted is null)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "min_supported_version is not a PrintWork version");
            }

            string? text = await _shell.ReadTextAsync(_layout.ReleaseManifestFile, MaxManifestBytes, ct).ConfigureAwait(false);
            if (text is null)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "there is no release manifest to update");
            }

            byte[] rewritten = Rewrite(text, wanted);
            await _files.WriteAtomicAsync(_layout.ReleaseManifestFile, rewritten, "0644", _uid, _gid, ct).ConfigureAwait(false);
        }

        private static byte[] Rewrite(string json, PrintWorkSemVer wanted)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the release manifest is not a JSON object");
                }

                if (!doc.RootElement.TryGetProperty("latest_version", out JsonElement latest)
                    || latest.ValueKind != JsonValueKind.String
                    || !PrintWorkSemVer.TryParse(latest.GetString(), out PrintWorkSemVer? latestVersion)
                    || latestVersion is null)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the release manifest has no valid latest_version");
                }

                if (wanted.CompareTo(latestVersion) > 0)
                {
                    throw new DeployerException(DeployerErrorCode.VersionInvalid, "min_supported_version cannot exceed latest_version");
                }

                using var stream = new MemoryStream();
                using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    w.WriteStartObject();
                    bool written = false;
                    foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                    {
                        if (p.NameEquals("min_supported_version"))
                        {
                            w.WriteString("min_supported_version", wanted.Raw);
                            written = true;
                        }
                        else
                        {
                            p.WriteTo(w);
                        }
                    }

                    if (!written)
                    {
                        w.WriteString("min_supported_version", wanted.Raw);
                    }

                    w.WriteEndObject();
                }

                return new UTF8Encoding(false).GetBytes(new UTF8Encoding(false).GetString(stream.ToArray()) + "\n");
            }
            catch (JsonException)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the release manifest is not valid JSON");
            }
        }

        private static string Safe(string? value) => value is not null && SafeToken.IsMatch(value) ? value : "-";
    }
}
