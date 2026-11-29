using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Sources
{
    /// <summary>
    /// Release packages from GitHub. Only the REST list and the release asset URLs of the configured repository are used. TLS 1.2 is set
    /// once by the application at start (ServicePointManager), not here.
    /// </summary>
    public sealed class GitHubReleaseSource : IPackageSource
    {
        private const int MaxManifestBytes = 1024 * 1024;
        private static readonly Regex RepoPattern = new Regex(@"\A(?!\.{1,2}/)[A-Za-z0-9._-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant);
        private static readonly Regex TagPattern = new Regex(@"\Av(?<v>(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?)\z", RegexOptions.CultureInvariant);
        private static readonly Regex AssetNamePattern = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant);

        private readonly HttpClient _http;
        private readonly string _repo;
        private readonly Dictionary<string, Dictionary<string, string>> _assets = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        public GitHubReleaseSource(HttpClient http, string repo)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            if (repo is null || !RepoPattern.IsMatch(repo))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "github repository must look like owner/name");
            }

            _repo = repo;
        }

        public async Task<IReadOnlyList<ReleaseInfo>> ListVersionsAsync(CancellationToken ct)
        {
            string json = await GetTextAsync("https://api.github.com/repos/" + _repo + "/releases?per_page=30", MaxManifestBytes * 8, ct).ConfigureAwait(false);
            var result = new List<ReleaseInfo>();
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    throw Unavailable("the release list is not an array");
                }

                foreach (JsonElement release in doc.RootElement.EnumerateArray())
                {
                    ReleaseInfo? info = ReadRelease(release);
                    if (info is not null)
                    {
                        result.Add(info);
                    }
                }
            }
            catch (JsonException)
            {
                throw Unavailable("the release list is not valid JSON");
            }

            return result;
        }

        public async Task<string> GetManifestJsonAsync(string version, CancellationToken ct)
        {
            string url = AssetUrl(version, LocalFolderSource.ManifestFileName);
            return await GetTextAsync(url, MaxManifestBytes, ct).ConfigureAwait(false);
        }

        public async Task<Stream> OpenPackageAsync(string version, string name, CancellationToken ct)
        {
            string url = AssetUrl(version, name);
            HttpResponseMessage response = await _http.SendAsync(Get(url), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            try
            {
                ThrowIfFailed(response);
                Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                return new OwningStream(body, response);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        private ReleaseInfo? ReadRelease(JsonElement release)
        {
            if (release.ValueKind != JsonValueKind.Object
                || release.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True
                || !release.TryGetProperty("tag_name", out JsonElement tag) || tag.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            Match m = TagPattern.Match(tag.GetString() ?? string.Empty);
            if (!m.Success)
            {
                return null;
            }

            string version = m.Groups["v"].Value;
            bool pre = release.TryGetProperty("prerelease", out JsonElement p) && p.ValueKind == JsonValueKind.True;
            DateTime published = DateTime.UtcNow;
            if (release.TryGetProperty("published_at", out JsonElement pa) && pa.ValueKind == JsonValueKind.String
                && DateTime.TryParse(pa.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime parsed))
            {
                published = parsed;
            }

            var assets = new Dictionary<string, string>(StringComparer.Ordinal);
            if (release.TryGetProperty("assets", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement a in list.EnumerateArray())
                {
                    if (a.ValueKind == JsonValueKind.Object
                        && a.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String
                        && a.TryGetProperty("browser_download_url", out JsonElement u) && u.ValueKind == JsonValueKind.String)
                    {
                        string name = n.GetString() ?? string.Empty;
                        string url = u.GetString() ?? string.Empty;
                        string? checkedUrl = AssetNamePattern.IsMatch(name) ? CheckAssetUrl(url) : null;
                        if (checkedUrl is not null)
                        {
                            assets[name] = checkedUrl;
                        }
                    }
                }
            }

            _assets[version] = assets;
            return new ReleaseInfo(version, pre || version.IndexOf('-') >= 0, published);
        }

        /// <summary>The address as the HTTP client will really use it (dot segments resolved) must be a download of this repository on github.com.</summary>
        private string? CheckAssetUrl(string url)
        {
            if (url.IndexOf('\\') >= 0 || url.IndexOf("%2e", StringComparison.OrdinalIgnoreCase) >= 0 || url.IndexOf("%2f", StringComparison.OrdinalIgnoreCase) >= 0
                || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                return null;
            }

            bool ok = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                && uri.IsDefaultPort
                && uri.UserInfo.Length == 0
                && uri.AbsolutePath.StartsWith("/" + _repo + "/releases/download/", StringComparison.Ordinal);
            return ok ? uri.AbsoluteUri : null;
        }

        private string AssetUrl(string version, string name)
        {
            if (!_assets.TryGetValue(version ?? string.Empty, out Dictionary<string, string>? assets) || !assets.TryGetValue(name ?? string.Empty, out string? url))
            {
                throw Unavailable("that release or file is not in the list; refresh the versions first");
            }

            return url;
        }

        private async Task<string> GetTextAsync(string url, int maxBytes, CancellationToken ct)
        {
            using HttpResponseMessage response = await _http.SendAsync(Get(url), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            ThrowIfFailed(response);
            long? length = response.Content.Headers.ContentLength;
            if (length.HasValue && length.Value > maxBytes)
            {
                throw Unavailable("the response is too large");
            }

            // The length header can be missing (chunked), so the cap is also applied while reading.
            using Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int read;
            while ((read = await body.ReadAsync(chunk, 0, chunk.Length, ct).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > maxBytes)
                {
                    throw Unavailable("the response is too large");
                }
            }

            return new System.Text.UTF8Encoding(false).GetString(buffer.ToArray());
        }

        private static HttpRequestMessage Get(string url)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "PrintWork-Deployer");
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            return request;
        }

        private static void ThrowIfFailed(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            if ((response.StatusCode == HttpStatusCode.Forbidden || (int)response.StatusCode == 429)
                && response.Headers.TryGetValues("X-RateLimit-Remaining", out IEnumerable<string>? remaining)
                && string.Equals(System.Linq.Enumerable.FirstOrDefault(remaining), "0", StringComparison.Ordinal))
            {
                string until = string.Empty;
                if (response.Headers.TryGetValues("X-RateLimit-Reset", out IEnumerable<string>? reset)
                    && long.TryParse(System.Linq.Enumerable.FirstOrDefault(reset), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long epoch))
                {
                    until = " until " + new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(epoch).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC";
                }

                throw Unavailable("GitHub rate limit reached, wait" + until);
            }

            throw Unavailable("GitHub answered " + (int)response.StatusCode);
        }

        private static DeployerException Unavailable(string message) => new DeployerException(DeployerErrorCode.SourceUnavailable, message);

        /// <summary>Hands out the response body and disposes the response with it.</summary>
        private sealed class OwningStream : Stream
        {
            private readonly Stream _inner;
            private readonly HttpResponseMessage _response;

            public OwningStream(Stream inner, HttpResponseMessage response)
            {
                _inner = inner;
                _response = response;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                    _response.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
