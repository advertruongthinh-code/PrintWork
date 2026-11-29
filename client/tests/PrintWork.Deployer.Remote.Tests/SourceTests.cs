using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Sources;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    internal sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;

        public FakeHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        public List<HttpRequestMessage> Requests { get; } = new List<HttpRequestMessage>();

        public List<string> Bodies { get; } = new List<string>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            Requests.Add(request);
            Bodies.Add(body);
            return _respond(request, body);
        }

        public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    public sealed class SourceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "pw-src-" + Guid.NewGuid().ToString("N"));

        public SourceTests()
        {
            Directory.CreateDirectory(_dir);
        }

        public void Dispose() => Directory.Delete(_dir, true);

        private static string Manifest(string version) =>
            "{ \"schema_version\": 1, \"version\": \"" + version + "\", \"sequence\": 5, \"min_deployer_version\": \"1.0.0\", \"signature\": \"AAAA\", " +
            "\"packages\": [ { \"name\": \"PrintWork-Portable-" + version + "-x64.zip\", \"size\": 5, \"sha256\": \"" + new string('a', 64) + "\" } ] }";

        // ---- LocalFolderSource ------------------------------------------------------------------------------

        [Fact]
        public async Task A_folder_with_a_manifest_offers_exactly_that_version()
        {
            File.WriteAllText(Path.Combine(_dir, "deploy-manifest.json"), Manifest("1.1.0"));
            var src = new LocalFolderSource(_dir);
            ReleaseInfo r = Assert.Single(await src.ListVersionsAsync(CancellationToken.None));
            Assert.Equal("1.1.0", r.Version);
            Assert.False(r.IsPrerelease);

            File.WriteAllText(Path.Combine(_dir, "deploy-manifest.json"), Manifest("1.2.0-rc.1"));
            Assert.True(Assert.Single(await src.ListVersionsAsync(CancellationToken.None)).IsPrerelease);
        }

        [Fact]
        public async Task An_empty_folder_offers_nothing_and_has_no_manifest_to_read()
        {
            var src = new LocalFolderSource(_dir);
            Assert.Empty(await src.ListVersionsAsync(CancellationToken.None));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => src.GetManifestJsonAsync("1.1.0", CancellationToken.None));
            Assert.Equal(DeployerErrorCode.SourceUnavailable, ex.Code);
        }

        [Fact]
        public async Task The_manifest_is_returned_raw_and_only_for_its_own_version()
        {
            string text = Manifest("1.1.0");
            File.WriteAllText(Path.Combine(_dir, "deploy-manifest.json"), text);
            var src = new LocalFolderSource(_dir);
            Assert.Equal(text, await src.GetManifestJsonAsync("1.1.0", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => src.GetManifestJsonAsync("1.0.0", CancellationToken.None));
        }

        [Fact]
        public async Task A_package_opens_as_its_file_content()
        {
            File.WriteAllText(Path.Combine(_dir, "deploy-manifest.json"), Manifest("1.1.0"));
            File.WriteAllBytes(Path.Combine(_dir, "pkg.zip"), new byte[] { 1, 2, 3 });
            using Stream s = await new LocalFolderSource(_dir).OpenPackageAsync("1.1.0", "pkg.zip", CancellationToken.None);
            var buffer = new byte[10];
            Assert.Equal(3, s.Read(buffer, 0, buffer.Length));
        }

        [Fact]
        public async Task A_package_of_another_version_than_the_folder_holds_is_refused()
        {
            File.WriteAllText(Path.Combine(_dir, "deploy-manifest.json"), Manifest("1.1.0"));
            File.WriteAllBytes(Path.Combine(_dir, "pkg.zip"), new byte[] { 1 });
            await Assert.ThrowsAsync<DeployerException>(() => new LocalFolderSource(_dir).OpenPackageAsync("1.0.0", "pkg.zip", CancellationToken.None));
        }

        [Fact]
        public async Task A_folder_that_cannot_be_read_is_a_source_error_not_a_raw_io_error()
        {
            var src = new LocalFolderSource(_dir + "\u0000bad");
            Assert.Equal(DeployerErrorCode.SourceUnavailable, (await Assert.ThrowsAsync<DeployerException>(() => src.ListVersionsAsync(CancellationToken.None))).Code);
        }

        [Theory]
        [InlineData("../pkg.zip")]
        [InlineData("sub/pkg.zip")]
        [InlineData("sub\\pkg.zip")]
        [InlineData("C:\\x.zip")]
        [InlineData("")]
        [InlineData(".hidden")]
        [InlineData("missing.zip")]
        public async Task A_package_name_that_is_not_a_plain_existing_file_is_refused(string name)
        {
            File.WriteAllText(Path.Combine(_dir, "deploy-manifest.json"), Manifest("1.1.0"));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => new LocalFolderSource(_dir).OpenPackageAsync("1.1.0", name, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.SourceUnavailable, ex.Code);
        }

        [Fact]
        public async Task A_damaged_manifest_is_an_invalid_manifest_error()
        {
            File.WriteAllText(Path.Combine(_dir, "deploy-manifest.json"), "{ nope");
            await Assert.ThrowsAsync<DeployerException>(() => new LocalFolderSource(_dir).ListVersionsAsync(CancellationToken.None));
        }

        // ---- GitHubReleaseSource ----------------------------------------------------------------------------

        private const string Repo = "advertruongthinh-code/PrintWork";
        private const string Dl = "https://github.com/" + Repo + "/releases/download/";

        // SYNTHETIC sample shaped like the GitHub REST releases answer; not captured from the real API.
        private static readonly string ReleasesJson =
            "[" +
            "{ \"tag_name\": \"v1.2.0-rc.1\", \"draft\": false, \"prerelease\": true, \"published_at\": \"2026-11-20T10:00:00Z\", \"assets\": [" +
            "{ \"name\": \"deploy-manifest.json\", \"browser_download_url\": \"" + Dl + "v1.2.0-rc.1/deploy-manifest.json\" } ] }," +
            "{ \"tag_name\": \"v1.1.0\", \"draft\": false, \"prerelease\": false, \"published_at\": \"2026-11-01T10:00:00Z\", \"assets\": [" +
            "{ \"name\": \"deploy-manifest.json\", \"browser_download_url\": \"" + Dl + "v1.1.0/deploy-manifest.json\" }," +
            "{ \"name\": \"pkg.zip\", \"browser_download_url\": \"" + Dl + "v1.1.0/pkg.zip\" }," +
            "{ \"name\": \"evil.zip\", \"browser_download_url\": \"https://evil.example/pkg.zip\" }," +
            "{ \"name\": \"other-repo.zip\", \"browser_download_url\": \"https://github.com/someone/else/releases/download/v1.1.0/other.zip\" }," +
            "{ \"name\": \"dots.zip\", \"browser_download_url\": \"" + Dl + "../../../someone/else/releases/download/v1.1.0/dots.zip\" }," +
            "{ \"name\": \"enc.zip\", \"browser_download_url\": \"" + Dl + "%2e%2e/x.zip\" }," +
            "{ \"name\": \"http.zip\", \"browser_download_url\": \"http://github.com/" + Repo + "/releases/download/v1.1.0/http.zip\" }," +
            "{ \"name\": \"host.zip\", \"browser_download_url\": \"https://github.com.evil.example/" + Repo + "/releases/download/v1.1.0/host.zip\" } ] }," +
            "{ \"tag_name\": \"v1.3.0\", \"draft\": true, \"prerelease\": false, \"assets\": [] }," +
            "{ \"tag_name\": \"nightly\", \"draft\": false, \"prerelease\": false, \"assets\": [] }" +
            "]";

        private static GitHubReleaseSource Github(FakeHandler h) => new GitHubReleaseSource(new HttpClient(h), Repo);

        private static HttpResponseMessage GithubAnswer(HttpRequestMessage req, string body)
        {
            string url = req.RequestUri!.ToString();
            if (url.StartsWith("https://api.github.com/repos/" + Repo + "/releases", StringComparison.Ordinal))
            {
                return FakeHandler.Json(ReleasesJson);
            }

            if (url.EndsWith("deploy-manifest.json", StringComparison.Ordinal))
            {
                return FakeHandler.Json(Manifest("1.1.0"));
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 9, 8, 7 }) };
        }

        [Fact]
        public async Task Drafts_and_non_release_tags_are_dropped_and_candidates_are_flagged()
        {
            var h = new FakeHandler(GithubAnswer);
            IReadOnlyList<ReleaseInfo> list = await Github(h).ListVersionsAsync(CancellationToken.None);
            Assert.Equal(new[] { "1.2.0-rc.1", "1.1.0" }, list.Select(r => r.Version).ToArray());
            Assert.Equal(new[] { true, false }, list.Select(r => r.IsPrerelease).ToArray());
            Assert.Equal(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc), list[1].PublishedUtc);
            HttpRequestMessage req = Assert.Single(h.Requests);
            Assert.Equal("PrintWork-Deployer", req.Headers.UserAgent.ToString());
            Assert.Equal(Uri.UriSchemeHttps, req.RequestUri!.Scheme);
        }

        [Fact]
        public async Task The_manifest_and_a_package_come_from_the_release_assets_of_that_repository()
        {
            var h = new FakeHandler(GithubAnswer);
            GitHubReleaseSource src = Github(h);
            await src.ListVersionsAsync(CancellationToken.None);
            Assert.Equal(Manifest("1.1.0"), await src.GetManifestJsonAsync("1.1.0", CancellationToken.None));
            Assert.Equal(Dl + "v1.1.0/deploy-manifest.json", h.Requests.Last().RequestUri!.ToString());

            using Stream s = await src.OpenPackageAsync("1.1.0", "pkg.zip", CancellationToken.None);
            var buffer = new byte[10];
            Assert.Equal(3, s.Read(buffer, 0, buffer.Length));
            Assert.Equal(Dl + "v1.1.0/pkg.zip", h.Requests.Last().RequestUri!.ToString());
        }

        [Theory]
        [InlineData("1.1.0", "evil.zip")]
        [InlineData("1.1.0", "other-repo.zip")]
        [InlineData("1.1.0", "dots.zip")]
        [InlineData("1.1.0", "enc.zip")]
        [InlineData("1.1.0", "http.zip")]
        [InlineData("1.1.0", "host.zip")]
        [InlineData("1.1.0", "missing.zip")]
        [InlineData("9.9.9", "pkg.zip")]
        public async Task An_asset_outside_the_repository_or_not_listed_is_refused_without_a_request(string version, string name)
        {
            var h = new FakeHandler(GithubAnswer);
            GitHubReleaseSource src = Github(h);
            await src.ListVersionsAsync(CancellationToken.None);
            int before = h.Requests.Count;
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => src.OpenPackageAsync(version, name, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.SourceUnavailable, ex.Code);
            Assert.Equal(before, h.Requests.Count);
        }

        [Fact]
        public async Task Assets_are_unknown_until_the_list_was_fetched()
        {
            var h = new FakeHandler(GithubAnswer);
            await Assert.ThrowsAsync<DeployerException>(() => Github(h).GetManifestJsonAsync("1.1.0", CancellationToken.None));
            Assert.Empty(h.Requests);
        }

        [Fact]
        public async Task The_rate_limit_says_to_wait_and_when()
        {
            var h = new FakeHandler((_, __) =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
                r.Headers.Add("X-RateLimit-Remaining", "0");
                r.Headers.Add("X-RateLimit-Reset", "1795000000");
                return r;
            });
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Github(h).ListVersionsAsync(CancellationToken.None));
            Assert.Equal(DeployerErrorCode.SourceUnavailable, ex.Code);
            Assert.Contains("rate limit", ex.Message, StringComparison.Ordinal);
            Assert.Contains("UTC", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_chunked_answer_over_the_cap_is_stopped_while_reading()
        {
            var h = new FakeHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("releases", StringComparison.Ordinal)
                ? FakeHandler.Json(ReleasesJson)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new EndlessStream()) });
            GitHubReleaseSource src = Github(h);
            await src.ListVersionsAsync(CancellationToken.None);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => src.GetManifestJsonAsync("1.1.0", CancellationToken.None));
            Assert.Equal(DeployerErrorCode.SourceUnavailable, ex.Code);
        }

        // An answer with no Content-Length that never ends.
        private sealed class EndlessStream : Stream
        {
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

            public override int Read(byte[] buffer, int offset, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    buffer[offset + i] = (byte)'x';
                }

                return count;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Theory]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.Forbidden)]
        public async Task Other_failures_are_source_unavailable_with_the_status_only(HttpStatusCode status)
        {
            var h = new FakeHandler((_, __) => new HttpResponseMessage(status) { Content = new StringContent("secret server text") });
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => Github(h).ListVersionsAsync(CancellationToken.None));
            Assert.Equal(DeployerErrorCode.SourceUnavailable, ex.Code);
            Assert.DoesNotContain("secret", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("not json")]
        public async Task A_list_that_is_not_an_array_is_an_error(string json)
        {
            var h = new FakeHandler((_, __) => FakeHandler.Json(json));
            await Assert.ThrowsAsync<DeployerException>(() => Github(h).ListVersionsAsync(CancellationToken.None));
        }

        [Theory]
        [InlineData("../x/y")]
        [InlineData("owner")]
        [InlineData("a/b/c")]
        [InlineData("owner/..")]
        [InlineData("")]
        public void A_repository_name_must_be_owner_slash_name(string repo)
        {
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => new GitHubReleaseSource(new HttpClient(), repo)).Code);
        }
    }
}
