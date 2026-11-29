using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Sources
{
    /// <summary>
    /// A folder holding deploy-manifest.json and the package files next to it (a downloaded release). It only hands out raw
    /// bytes: the manifest and every package are verified by ManifestVerifier before anything uses them.
    /// </summary>
    public sealed class LocalFolderSource : IPackageSource
    {
        public const string ManifestFileName = "deploy-manifest.json";
        private const int MaxManifestBytes = 1024 * 1024;

        private static readonly Regex FileNamePattern = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant);

        private readonly string _folder;

        public LocalFolderSource(string folder)
        {
            _folder = folder ?? throw new ArgumentNullException(nameof(folder));
        }

        public Task<IReadOnlyList<ReleaseInfo>> ListVersionsAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string manifestPath = Path.Combine(_folder, ManifestFileName);
                if (!File.Exists(manifestPath))
                {
                    return Task.FromResult<IReadOnlyList<ReleaseInfo>>(Array.Empty<ReleaseInfo>());
                }

                DeployManifest manifest = DeployManifest.Parse(ReadManifestText());
                var info = new ReleaseInfo(manifest.Version, manifest.Version.IndexOf('-') >= 0, File.GetLastWriteTimeUtc(manifestPath));
                return Task.FromResult<IReadOnlyList<ReleaseInfo>>(new[] { info });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                throw new DeployerException(DeployerErrorCode.SourceUnavailable, "the folder could not be read");
            }
        }

        public Task<string> GetManifestJsonAsync(string version, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return Task.FromResult(ReadManifestFor(version));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                throw new DeployerException(DeployerErrorCode.SourceUnavailable, "the folder could not be read");
            }
        }

        public Task<Stream> OpenPackageAsync(string version, string name, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (name is null || !FileNamePattern.IsMatch(name))
            {
                throw new DeployerException(DeployerErrorCode.SourceUnavailable, "package name is not a plain file name");
            }

            try
            {
                ReadManifestFor(version);
                string path = Path.Combine(_folder, name);
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new DeployerException(DeployerErrorCode.SourceUnavailable, "package file not found");
                }

                return Task.FromResult<Stream>(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                throw new DeployerException(DeployerErrorCode.SourceUnavailable, "the folder could not be read");
            }
        }

        /// <summary>The manifest text, after checking that this folder is the version that was asked for.</summary>
        private string ReadManifestFor(string version)
        {
            string text = ReadManifestText();
            DeployManifest manifest = DeployManifest.Parse(text);
            if (!string.Equals(manifest.Version, version, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.SourceUnavailable, "the folder holds another version");
            }

            return text;
        }

        private string ReadManifestText()
        {
            string path = Path.Combine(_folder, ManifestFileName);
            if (!File.Exists(path))
            {
                throw new DeployerException(DeployerErrorCode.SourceUnavailable, "deploy-manifest.json not found in the folder");
            }

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new DeployerException(DeployerErrorCode.SourceUnavailable, "deploy-manifest.json is a link");
            }

            if (new FileInfo(path).Length > MaxManifestBytes)
            {
                throw new DeployerException(DeployerErrorCode.ManifestInvalid, "deploy-manifest.json is too large");
            }

            return File.ReadAllText(path, new UTF8Encoding(false));
        }
    }
}
