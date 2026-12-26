using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Probe
{
    /// <summary>
    /// Asks the running server over HTTP (normally the SSH port forward to 127.0.0.1:8080, which the server counts as office_lan).
    /// The wire shapes are pinned by tests against server/src/routes/system.rs. No password ever goes into an exception, a header or a URL.
    /// </summary>
    public sealed class HttpServerProbe : IServerProbe
    {
        private const long MaxPackageBytes = 512L * 1024 * 1024;
        private const int MaxBodyBytes = 1024 * 1024;

        private readonly HttpClient _http;
        private readonly Func<NetworkZone, Uri?> _baseFor;
        private readonly string _deploymentId;
        private readonly string _clientVersion;

        /// <param name="http">Client with a sensible timeout set by the caller. It must not follow redirects (AllowAutoRedirect = false) so a login is never re-sent elsewhere.</param>
        /// <param name="baseFor">Base address per zone; null means that zone cannot be reached from here.</param>
        /// <param name="deploymentId">DEPLOYMENT_ID the server was configured with.</param>
        /// <param name="clientVersion">The version being deployed, sent as X-PrintWork-Client-Version.</param>
        public HttpServerProbe(HttpClient http, Func<NetworkZone, Uri?> baseFor, string deploymentId, string clientVersion)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _baseFor = baseFor ?? throw new ArgumentNullException(nameof(baseFor));
            _deploymentId = deploymentId ?? throw new ArgumentNullException(nameof(deploymentId));
            _clientVersion = clientVersion ?? throw new ArgumentNullException(nameof(clientVersion));
        }

        /// <summary>Tests only: a public key to check update signatures against instead of the pinned release key.</summary>
        internal string? PublicKeyXmlOverride { get; set; }

        public async Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct)
        {
            Uri baseUri = BaseOrThrow(zone, DeployerErrorCode.HealthCheckFailed);
            string json;
            try
            {
                using HttpResponseMessage response = await _http.SendAsync(Request(HttpMethod.Get, new Uri(baseUri, "api/health")), ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health answered " + (int)response.StatusCode);
                }

                json = await ReadBodyAsync(response, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the server could not be reached");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the server did not answer in time");
            }

            return ParseHealth(json);
        }

        public async Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct)
        {
            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            Uri baseUri = BaseOrThrow(NetworkZone.OfficeLan, DeployerErrorCode.CanaryFailed);
            if (!IsSafeForSecrets(baseUri))
            {
                // The AD password is sent in this request: only over the SSH port forward (loopback) or TLS.
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the canary login needs a loopback or https address");
            }

            string body = JsonSerializer.Serialize(new { username = account.Username, password = account.Password });
            try
            {
                using HttpRequestMessage request = Request(HttpMethod.Post, new Uri(baseUri, "api/auth/login"));
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                string text = await ReadBodyAsync(response, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new CanaryResult(false, null, ErrorCodeOf(text) ?? "http_" + (int)response.StatusCode);
                }

                (string? token, string? role) = ParseLogin(text);
                try
                {
                    if (role is null)
                    {
                        throw new DeployerException(DeployerErrorCode.CanaryFailed, "the login answer has no role");
                    }

                    return new CanaryResult(true, role, null);
                }
                finally
                {
                    // A session that was opened is closed in every case, also when the answer is unusable.
                    using var logoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await LogoutQuietlyAsync(baseUri, token, logoutCts.Token).ConfigureAwait(false);
                }
            }
            catch (HttpRequestException)
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the server could not be reached");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the server did not answer in time");
            }
        }

        public async Task<AdminRoleMappingProbeResult> VerifyAdminRoleMappingAsync(
            CanaryAccount account,
            RoleMappingExpectation expectation,
            CancellationToken ct)
        {
            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            if (expectation is null)
            {
                throw new ArgumentNullException(nameof(expectation));
            }

            Uri baseUri = BaseOrThrow(NetworkZone.OfficeLan, DeployerErrorCode.CanaryFailed);
            if (!IsSafeForSecrets(baseUri))
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the canary login needs a loopback or https address");
            }

            string body = JsonSerializer.Serialize(new { username = account.Username, password = account.Password });
            string? token = null;
            try
            {
                string? role;
                using (HttpRequestMessage loginReq = Request(HttpMethod.Post, new Uri(baseUri, "api/auth/login")))
                {
                    loginReq.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    using HttpResponseMessage loginResp = await _http.SendAsync(loginReq, ct).ConfigureAwait(false);
                    string loginText = await ReadBodyAsync(loginResp, ct).ConfigureAwait(false);
                    if (!loginResp.IsSuccessStatusCode)
                    {
                        return new AdminRoleMappingProbeResult(false, "canary login failed", ErrorCodeOf(loginText) ?? "http_" + (int)loginResp.StatusCode);
                    }

                    (token, role) = ParseLogin(loginText);
                }

                if (!string.Equals(role, "manager", StringComparison.Ordinal))
                {
                    return new AdminRoleMappingProbeResult(false, "canary account is not a manager", "forbidden_role");
                }

                if (string.IsNullOrEmpty(token))
                {
                    return new AdminRoleMappingProbeResult(false, "login response contained no session token");
                }

                using HttpRequestMessage getReq = Request(HttpMethod.Get, new Uri(baseUri, "api/admin/role-mapping"));
                getReq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                using HttpResponseMessage getResp = await _http.SendAsync(getReq, ct).ConfigureAwait(false);
                string getText = await ReadBodyAsync(getResp, ct).ConfigureAwait(false);
                if (!getResp.IsSuccessStatusCode)
                {
                    return new AdminRoleMappingProbeResult(
                        false,
                        "admin role-mapping returned HTTP " + (int)getResp.StatusCode,
                        ErrorCodeOf(getText) ?? "http_" + (int)getResp.StatusCode);
                }

                return EvaluateAdminRoleMappingResponse(getText, expectation);
            }
            catch (HttpRequestException)
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the server could not be reached");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the server did not answer in time");
            }
            finally
            {
                if (!string.IsNullOrEmpty(token))
                {
                    using var logoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await LogoutQuietlyAsync(baseUri, token, logoutCts.Token).ConfigureAwait(false);
                }
            }
        }

        public async Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct)
        {
            Uri baseUri = BaseOrThrow(zone, DeployerErrorCode.UpdateProbeFailed);
            string temp = Path.Combine(Path.GetTempPath(), "pw-probe-" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                string version;
                string expectedSha;
                string signature;
                Uri download;
                using (HttpResponseMessage response = await _http.SendAsync(Request(HttpMethod.Get, new Uri(baseUri, "api/version")), ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        return new UpdateProbeResult(false, false, false, "version answered " + (int)response.StatusCode);
                    }

                    string json = await ReadBodyAsync(response, ct).ConfigureAwait(false);
                    using JsonDocument doc = JsonDocument.Parse(json);
                    version = RequiredString(doc.RootElement, "latest_version");
                    if (!string.Equals(version, _clientVersion, StringComparison.Ordinal))
                    {
                        // An older release that was validly signed must not pass as the version that was just deployed.
                        return new UpdateProbeResult(false, false, false, "the server offers another version than the one deployed");
                    }

                    expectedSha = RequiredString(doc.RootElement, "sha256");
                    signature = RequiredString(doc.RootElement, "signature");
                    string relative = RequiredString(doc.RootElement, "download_url");
                    if (!relative.StartsWith("/api/updates/", StringComparison.Ordinal))
                    {
                        return new UpdateProbeResult(false, false, false, "download address is not an update path");
                    }

                    if (!Uri.TryCreate(baseUri, relative.TrimStart('/'), out Uri? candidate)
                        || !string.Equals(candidate.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
                        || candidate.Port != baseUri.Port
                        || !candidate.AbsolutePath.StartsWith("/api/updates/", StringComparison.Ordinal))
                    {
                        return new UpdateProbeResult(false, false, false, "download address is not an update path");
                    }

                    download = candidate;
                }

                string actualSha;
                using (HttpResponseMessage response = await _http.SendAsync(Request(HttpMethod.Get, download), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        return new UpdateProbeResult(false, false, false, "download answered " + (int)response.StatusCode);
                    }

                    using Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using SHA256 sha = SHA256.Create();
                    byte[] buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await body.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxPackageBytes)
                        {
                            return new UpdateProbeResult(false, false, false, "package is larger than allowed");
                        }

                        sha.TransformBlock(buffer, 0, read, null, 0);
                        file.Write(buffer, 0, read);
                    }

                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    actualSha = Hex(sha.Hash ?? Array.Empty<byte>());
                }

                bool shaMatches = string.Equals(actualSha, expectedSha.Trim().ToLowerInvariant(), StringComparison.Ordinal);
                bool signatureOk = shaMatches && UpdateService.VerifyPackageIntegrity(temp, version, expectedSha, signature, PublicKeyXmlOverride);
                return new UpdateProbeResult(true, shaMatches, signatureOk, shaMatches ? (signatureOk ? null : "signature does not verify") : "SHA-256 does not match");
            }
            catch (HttpRequestException)
            {
                return new UpdateProbeResult(false, false, false, "the server could not be reached");
            }
            catch (JsonException)
            {
                return new UpdateProbeResult(false, false, false, "the version answer is not valid JSON");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return new UpdateProbeResult(false, false, false, "the server did not answer in time");
            }
            catch (IOException)
            {
                return new UpdateProbeResult(false, false, false, "the package could not be saved for checking");
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A leftover temp file must not hide the real result.
                }
            }
        }

        internal static HealthSnapshot ParseHealth(string json)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health is not a JSON object");
                }

                bool dbOk = RequiredBool(root, "db_ok");
                bool manifestOk = RequiredBool(root, "manifest_ok");
                string? deploymentId = OptionalString(root, "deployment_id");
                string? version = OptionalString(root, "server_version");
                if (!root.TryGetProperty("role_mapping", out JsonElement rm))
                {
                    return new HealthSnapshot(dbOk, manifestOk, null, null, deploymentId, version);
                }

                if (rm.ValueKind != JsonValueKind.Object)
                {
                    throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health has a malformed role_mapping");
                }

                bool loaded = RequiredBool(rm, "loaded");
                int? entries = null;
                if (rm.TryGetProperty("entries", out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out int n))
                {
                    entries = n;
                }

                string? hashPrefix = OptionalString(rm, "hash_prefix");
                return new HealthSnapshot(dbOk, manifestOk, loaded, entries, deploymentId, version, hashPrefix);
            }
            catch (JsonException)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health is not valid JSON");
            }
        }

        /// <summary>
        /// Evaluates GET /api/admin/role-mapping against P3/P5 expectations (schema_version, revision, hash, entry count).
        /// Never returns full entries or secrets in the failure reason.
        /// </summary>
        internal static AdminRoleMappingProbeResult EvaluateAdminRoleMappingResponse(string json, RoleMappingExpectation expectation)
        {
            if (expectation is null)
            {
                throw new ArgumentNullException(nameof(expectation));
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping response is not a JSON object");
                }

                if (!root.TryGetProperty("schema_version", out JsonElement sv) || sv.ValueKind != JsonValueKind.Number || !sv.TryGetInt32(out int schema) || schema != RoleMappingFile.SchemaVersion)
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping schema_version is missing or unsupported");
                }

                string? revision = OptionalString(root, "revision");
                if (string.IsNullOrWhiteSpace(revision))
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping revision is missing");
                }

                string? hash = OptionalString(root, "hash");
                if (string.IsNullOrWhiteSpace(hash))
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping hash is missing");
                }

                if (!root.TryGetProperty("entries", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array)
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping entries is missing");
                }

                if (entries.GetArrayLength() != expectation.ExpectedEntries)
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping entry count mismatch");
                }

                if (!string.Equals(hash, expectation.ExpectedHash, StringComparison.Ordinal))
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping permission hash mismatch");
                }

                if (!string.Equals(revision, expectation.ExpectedRevision, StringComparison.Ordinal))
                {
                    return new AdminRoleMappingProbeResult(false, "admin role-mapping revision mismatch");
                }

                return new AdminRoleMappingProbeResult(true, null);
            }
            catch (JsonException)
            {
                return new AdminRoleMappingProbeResult(false, "admin role-mapping response is not valid JSON");
            }
        }

        internal static bool IsSafeForSecrets(Uri uri) =>
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) || uri.IsLoopback;

        internal static (string? Token, string? Role) ParseLogin(string json)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                string? token = OptionalString(doc.RootElement, "token");
                string? role = null;
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("actor", out JsonElement actor) && actor.ValueKind == JsonValueKind.Object)
                {
                    role = OptionalString(actor, "role_code");
                }

                return (token, role);
            }
            catch (JsonException)
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the login answer is not valid JSON");
            }
        }

        internal static string? ErrorCodeOf(string json)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                return OptionalString(doc.RootElement, "error_code");
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The canary session should not linger; a failed logout is not a deploy failure.</summary>
        private async Task LogoutQuietlyAsync(Uri baseUri, string? token, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(token))
            {
                return;
            }

            try
            {
                using HttpRequestMessage request = Request(HttpMethod.Post, new Uri(baseUri, "api/auth/logout"));
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                using HttpResponseMessage response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }

        private HttpRequestMessage Request(HttpMethod method, Uri uri)
        {
            var request = new HttpRequestMessage(method, uri);
            request.Headers.TryAddWithoutValidation("X-PrintWork-Client-Version", _clientVersion);
            request.Headers.TryAddWithoutValidation("X-PrintWork-Deployment-Id", _deploymentId);
            request.Headers.TryAddWithoutValidation("X-PrintWork-Device-Id", "deployer-canary");
            return request;
        }

        private Uri BaseOrThrow(NetworkZone zone, DeployerErrorCode code)
        {
            Uri? uri = _baseFor(zone);
            if (uri is null)
            {
                throw new DeployerException(code, "the " + zone + " zone cannot be reached from here");
            }

            // The base must end with a slash or relative paths would replace its last segment.
            return uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(uri.AbsoluteUri + "/");
        }

        private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
        {
            using Stream s = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var ms = new MemoryStream();
            byte[] buffer = new byte[8192];
            int read;
            while ((read = await s.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > MaxBodyBytes)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the server answer is too large");
                }
            }

            return new UTF8Encoding(false).GetString(ms.ToArray());
        }

        private static bool RequiredBool(JsonElement e, string name)
        {
            if (!e.TryGetProperty(name, out JsonElement v) || (v.ValueKind != JsonValueKind.True && v.ValueKind != JsonValueKind.False))
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health field " + name + " is missing");
            }

            return v.GetBoolean();
        }

        internal static string RequiredString(JsonElement e, string name) =>
            OptionalString(e, name) ?? throw new JsonException("missing " + name);

        private static string? OptionalString(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static string Hex(byte[] hash)
        {
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
            {
                sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }
    }
}
