using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Probe;

namespace PrintWork.Deployer.Remote.Ssh
{
    /// <summary>
    /// Asks the running server by running curl ON the NAS against its own address (Lat 0: sshd refuses port forwarding for the SSH account,
    /// so a local forward is not possible). From the server's point of view such a request comes from 127.0.0.1, which counts as the office
    /// network. Passwords and tokens only go through curl's stdin, never through its arguments (the NAS process list shows arguments).
    /// </summary>
    public sealed class SshCurlServerProbe : IServerProbe
    {
        private const string StatusMarker = "\n__PW_STATUS__";
        private const int ShortTimeoutSeconds = 15;
        private const int DownloadTimeoutSeconds = 600;

        private readonly ISshSession _ssh;
        private readonly Func<NetworkZone, Uri?> _baseFor;
        private readonly string _deploymentId;
        private readonly string _clientVersion;

        /// <param name="ssh">The session to the NAS that runs the server.</param>
        /// <param name="baseFor">Address of the server as the NAS itself sees it (normally http://127.0.0.1:8080); null for a zone this probe cannot emulate.</param>
        /// <param name="deploymentId">DEPLOYMENT_ID the server was configured with.</param>
        /// <param name="clientVersion">The version being deployed, sent as X-PrintWork-Client-Version.</param>
        public SshCurlServerProbe(ISshSession ssh, Func<NetworkZone, Uri?> baseFor, string deploymentId, string clientVersion)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _baseFor = baseFor ?? throw new ArgumentNullException(nameof(baseFor));
            _deploymentId = Arg.Text(deploymentId, "deployment id");
            _clientVersion = Arg.Text(clientVersion, "client version");
        }

        /// <summary>Tests only: a public key to check update signatures against instead of the pinned release key.</summary>
        internal string? PublicKeyXmlOverride { get; set; }

        public async Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct)
        {
            Uri baseUri = BaseOrThrow(zone, DeployerErrorCode.HealthCheckFailed);
            (int status, string body) = await CurlAsync(Post.None, new Uri(baseUri, "api/health"), null, ShortTimeoutSeconds, DeployerErrorCode.HealthCheckFailed, ct).ConfigureAwait(false);
            if (status < 200 || status > 299)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health answered " + status.ToString(CultureInfo.InvariantCulture));
            }

            return HttpServerProbe.ParseHealth(body);
        }

        public async Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct)
        {
            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            Uri baseUri = BaseOrThrow(NetworkZone.OfficeLan, DeployerErrorCode.CanaryFailed);
            if (!HttpServerProbe.IsSafeForSecrets(baseUri))
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the canary login needs a loopback or https address");
            }

            string json = JsonSerializer.Serialize(new { username = account.Username, password = account.Password });
            (int status, string body) = await CurlAsync(Post.JsonFromStdin, new Uri(baseUri, "api/auth/login"), json, ShortTimeoutSeconds, DeployerErrorCode.CanaryFailed, ct).ConfigureAwait(false);
            if (status < 200 || status > 299)
            {
                return new CanaryResult(false, null, HttpServerProbe.ErrorCodeOf(body) ?? "http_" + status.ToString(CultureInfo.InvariantCulture));
            }

            (string? token, string? role) = HttpServerProbe.ParseLogin(body);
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
            if (!HttpServerProbe.IsSafeForSecrets(baseUri))
            {
                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the canary login needs a loopback or https address");
            }

            string json = JsonSerializer.Serialize(new { username = account.Username, password = account.Password });
            (int loginStatus, string loginBody) = await CurlAsync(Post.JsonFromStdin, new Uri(baseUri, "api/auth/login"), json, ShortTimeoutSeconds, DeployerErrorCode.CanaryFailed, ct).ConfigureAwait(false);
            if (loginStatus < 200 || loginStatus > 299)
            {
                return new AdminRoleMappingProbeResult(false, "canary login failed", HttpServerProbe.ErrorCodeOf(loginBody) ?? "http_" + loginStatus.ToString(CultureInfo.InvariantCulture));
            }

            (string? token, string? role) = HttpServerProbe.ParseLogin(loginBody);
            try
            {
                if (!string.Equals(role, "manager", StringComparison.Ordinal))
                {
                    return new AdminRoleMappingProbeResult(false, "canary account is not a manager", "forbidden_role");
                }

                if (string.IsNullOrEmpty(token))
                {
                    return new AdminRoleMappingProbeResult(false, "login response contained no session token");
                }

                string config = BearerConfig(token!);
                (int getStatus, string getBody) = await CurlAsync(Post.GetConfigFromStdin, new Uri(baseUri, "api/admin/role-mapping"), config, ShortTimeoutSeconds, DeployerErrorCode.CanaryFailed, ct).ConfigureAwait(false);
                if (getStatus < 200 || getStatus > 299)
                {
                    return new AdminRoleMappingProbeResult(
                        false,
                        "admin role-mapping returned HTTP " + getStatus.ToString(CultureInfo.InvariantCulture),
                        HttpServerProbe.ErrorCodeOf(getBody) ?? "http_" + getStatus.ToString(CultureInfo.InvariantCulture));
                }

                return HttpServerProbe.EvaluateAdminRoleMappingResponse(getBody, expectation);
            }
            finally
            {
                // Always attempt to close the opened session even on cancel, disconnect or mismatch.
                using var logoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await LogoutQuietlyAsync(baseUri, token, logoutCts.Token).ConfigureAwait(false);
            }
        }

        public async Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct)
        {
            Uri baseUri = BaseOrThrow(zone, DeployerErrorCode.UpdateProbeFailed);
            (int status, string body) = await CurlAsync(Post.None, new Uri(baseUri, "api/version"), null, ShortTimeoutSeconds, DeployerErrorCode.UpdateProbeFailed, ct).ConfigureAwait(false);
            if (status < 200 || status > 299)
            {
                return new UpdateProbeResult(false, false, false, "version answered " + status.ToString(CultureInfo.InvariantCulture));
            }

            string version;
            string expectedSha;
            string signature;
            Uri download;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                version = HttpServerProbe.RequiredString(doc.RootElement, "latest_version");
                if (!string.Equals(version, _clientVersion, StringComparison.Ordinal))
                {
                    // An older release that was validly signed must not pass as the version that was just deployed.
                    return new UpdateProbeResult(false, false, false, "the server offers another version than the one deployed");
                }

                expectedSha = HttpServerProbe.RequiredString(doc.RootElement, "sha256").Trim().ToLowerInvariant();
                signature = HttpServerProbe.RequiredString(doc.RootElement, "signature");
                string relative = HttpServerProbe.RequiredString(doc.RootElement, "download_url");
                if (!Uri.TryCreate(baseUri, relative.TrimStart('/'), out Uri? candidate)
                    || !string.Equals(candidate.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
                    || candidate.Port != baseUri.Port
                    || !string.Equals(candidate.Scheme, baseUri.Scheme, StringComparison.Ordinal)
                    || !candidate.AbsolutePath.StartsWith("/api/updates/", StringComparison.Ordinal))
                {
                    return new UpdateProbeResult(false, false, false, "download address is not an update path");
                }

                download = candidate;
            }
            catch (JsonException)
            {
                return new UpdateProbeResult(false, false, false, "the version answer is not valid JSON");
            }

            // The package is hashed on the NAS while it downloads: the bytes never come back over SSH. The curl exit code is printed on stderr
            // (a pipeline hides it on a plain sh), and only an exit code of 0 counts, so a 404 or a cut connection cannot pass as a hash.
            string script = "{ curl -q -sS -f -g --noproxy '*' --proto '=http,https' --max-time " + DownloadTimeoutSeconds.ToString(CultureInfo.InvariantCulture)
                + " -H \"$2\" -H \"$3\" -H \"$4\" -- \"$1\"; printf 'PW_RC=%s\\n' $? >&2; } | sha256sum";
            var args = new[] { "-c", script, "sh", download.AbsoluteUri, "X-PrintWork-Client-Version: " + _clientVersion, "X-PrintWork-Deployment-Id: " + _deploymentId, "X-PrintWork-Device-Id: deployer-canary" };
            CommandResult r = await _ssh.RunAsync(new RemoteCommand("sh", args), ct).ConfigureAwait(false);
            string actualSha = r.Stdout.Trim().Split(' ')[0].ToLowerInvariant();
            System.Text.RegularExpressions.MatchCollection rcs = System.Text.RegularExpressions.Regex.Matches(r.Stderr, @"PW_RC=(\d+)\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            bool curlOk = rcs.Count == 1 && rcs[0].Groups[1].Value == "0";
            if (!r.Succeeded || !curlOk || actualSha.Length != 64)
            {
                return new UpdateProbeResult(false, false, false, "the download failed on the NAS (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
            }

            bool shaMatches = string.Equals(actualSha, expectedSha, StringComparison.Ordinal);
            string keyXml = PublicKeyXmlOverride ?? PrintWork.Core.Services.TrustedUpdateKeys.RsaPublicKeyXml;
            bool signatureOk = shaMatches && UpdateSignature.Verify(version, expectedSha, signature, keyXml);
            return new UpdateProbeResult(true, shaMatches, signatureOk, shaMatches ? (signatureOk ? null : "signature does not verify") : "SHA-256 does not match");
        }

        private enum Post
        {
            None,
            JsonFromStdin,
            ConfigFromStdin,
            GetConfigFromStdin,
        }

        private static string BearerConfig(string token)
        {
            // The token is a secret: it goes in through curl's config on stdin, not as an argument.
            string safe = token.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", string.Empty).Replace("\r", string.Empty);
            return "header = \"Authorization: Bearer " + safe + "\"\n";
        }

        private async Task LogoutQuietlyAsync(Uri baseUri, string? token, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(token))
            {
                return;
            }

            try
            {
                await CurlAsync(Post.ConfigFromStdin, new Uri(baseUri, "api/auth/logout"), BearerConfig(token!), ShortTimeoutSeconds, DeployerErrorCode.CanaryFailed, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
            {
                // The canary session should not linger, but a failed logout must not hide the primary error or result.
            }
        }

        private async Task<(int Status, string Body)> CurlAsync(Post kind, Uri uri, string? stdin, int timeoutSeconds, DeployerErrorCode failCode, CancellationToken ct)
        {
            var args = new List<string>
            {
                // -q: no ~/.curlrc of the SSH account; --noproxy: the password must not go to a proxy set in its environment; -g: no URL globbing.
                "-q", "-sS", "-g", "--noproxy", "*", "--proto", "=http,https", "--max-time", timeoutSeconds.ToString(CultureInfo.InvariantCulture),
                "-H", "X-PrintWork-Client-Version: " + _clientVersion,
                "-H", "X-PrintWork-Deployment-Id: " + _deploymentId,
                "-H", "X-PrintWork-Device-Id: deployer-canary",
                "-w", StatusMarker + "%{http_code}",
            };
            switch (kind)
            {
                case Post.JsonFromStdin:
                    args.AddRange(new[] { "-X", "POST", "-H", "Content-Type: application/json", "--data-binary", "@-" });
                    break;
                case Post.ConfigFromStdin:
                    args.AddRange(new[] { "-X", "POST", "-K", "-" });
                    break;
                case Post.GetConfigFromStdin:
                    args.AddRange(new[] { "-X", "GET", "-K", "-" });
                    break;
            }

            args.Add("--");
            args.Add(uri.AbsoluteUri);
            CommandResult r = await _ssh.RunAsync(new RemoteCommand("curl", args, stdin), ct).ConfigureAwait(false);
            if (!r.Succeeded)
            {
                throw new DeployerException(failCode, r.ExitCode == 7 || r.ExitCode == 28 ? "the server could not be reached" : "curl failed (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
            }

            int marker = r.Stdout.LastIndexOf(StatusMarker, StringComparison.Ordinal);
            if (marker < 0 || !int.TryParse(r.Stdout.Substring(marker + StatusMarker.Length).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int status))
            {
                throw new DeployerException(failCode, "the server answer could not be read");
            }

            return (status, r.Stdout.Substring(0, marker));
        }

        private Uri BaseOrThrow(NetworkZone zone, DeployerErrorCode code)
        {
            Uri? uri = _baseFor(zone);
            if (uri is null)
            {
                throw new DeployerException(code, "the " + zone + " zone cannot be reached from here");
            }

            return uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? uri : new Uri(uri.AbsoluteUri + "/");
        }
    }
}
