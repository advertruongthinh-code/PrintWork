using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public sealed class ApiException : Exception
    {
        /// <param name="statusCode">HTTP status of the reply.</param>
        /// <param name="errorCode">Server code, internal_error when there is none.</param>
        /// <param name="serverMessage">For the log only: it may be the raw page of a gateway.</param>
        /// <param name="hasServerCode">False when the reply was not the server's error JSON, so somebody in between answered.</param>
        public ApiException(HttpStatusCode statusCode, string errorCode, string serverMessage, bool hasServerCode = true)
            : base($"{(int)statusCode} {errorCode}: {serverMessage}")
        {
            StatusCode = statusCode;
            ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "internal_error" : errorCode;
            ServerMessage = serverMessage;
            HasServerCode = hasServerCode;
        }

        public HttpStatusCode StatusCode { get; }
        public string ErrorCode { get; }
        public string ServerMessage { get; }
        public bool HasServerCode { get; }
    }

    public sealed class ApiClient : IDisposable
    {
        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private static readonly HttpMethod PatchMethod = new("PATCH");

        private readonly HttpClient _http;
        private const string DeploymentHeader = "X-PrintWork-Deployment-Id";
        private readonly ITrustedEndpointCatalog _catalog;
        private readonly ConcurrentDictionary<TrustedEndpoint, ObservedLanCertificate> _pendingLanCertificates = new();
        private readonly ConcurrentDictionary<TrustedEndpoint, byte> _untrustedRoots = new();
        private readonly ConcurrentDictionary<string, string> _refusedCertificates = new();
        private readonly bool _fixtureTransport;
        private readonly HttpMessageHandler? _handler;
        private SessionContext? _session;
        private PinnedRoute? _pinnedRoute;
        private readonly object _recoveryLock = new();
        private Task<TrustedEndpoint?>? _activeRecoveryTask;
        private SessionContext? _activeRecoverySession;
        private SessionContext? _sessionRequiringVerifiedRoute;
        private Uri? _recentRejectedOrigin;
        private readonly LocalConfigStore _configStore;
        private readonly string _clientVersion;
        private sealed class SessionContext
        {
            public SessionContext(string token, Guid? deploymentId, long? sessionId, string? username = null,
                string? confirmedCustomOrigin = null)
            {
                Token = token;
                DeploymentId = deploymentId;
                SessionId = sessionId;
                Username = username;
                ConfirmedCustomOrigin = confirmedCustomOrigin;
            }

            public string Token { get; }
            public Guid? DeploymentId { get; }
            public long? SessionId { get; }
            public string? Username { get; }
            public string? ConfirmedCustomOrigin { get; }
        }

        private sealed class PinnedRoute
        {
            public PinnedRoute(SessionContext session, TrustedEndpoint endpoint)
            {
                Session = session;
                Endpoint = endpoint;
            }

            public SessionContext Session { get; }
            public TrustedEndpoint Endpoint { get; }
        }

        static ApiClient()
        {
            // Enforce TLS 1.2 Schannel and keep parallel capacity for API + SSE on net48.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            if (ServicePointManager.DefaultConnectionLimit < 16)
            {
                ServicePointManager.DefaultConnectionLimit = 16;
            }
        }

        public ApiClient(LocalConfigStore configStore, string clientVersion, HttpMessageHandler? handler = null,
            ITrustedEndpointCatalog? endpointCatalog = null)
        {
            _configStore = configStore;
            _clientVersion = clientVersion;
            _catalog = endpointCatalog ?? TrustedEndpointCatalog.Empty;
            _handler = handler;
            _fixtureTransport = handler != null && endpointCatalog is null;
            _http = CreateEventHttpClient();
            _http.Timeout = Timeout.InfiniteTimeSpan;
            Routes = new RouteSelector(_catalog, _http);
        }

        public event EventHandler<string>? UpgradeRequired;
        public event EventHandler<string>? SessionInvalidated;
        public event EventHandler<string>? NetworkZoneRejected;

        public string ClientVersion => _clientVersion;
        public RouteSelector Routes { get; }
        public string? BearerToken => Volatile.Read(ref _session)?.Token;
        public Guid? SessionDeploymentId => Volatile.Read(ref _session)?.DeploymentId;
        public long? SessionId => Volatile.Read(ref _session)?.SessionId;
        public string? ConfirmedSessionOrigin => Volatile.Read(ref _session)?.ConfirmedCustomOrigin;
        public TrustedEndpoint? PinnedSessionEndpoint
        {
            get
            {
                SessionContext? session = Volatile.Read(ref _session);
                PinnedRoute? pinned = Volatile.Read(ref _pinnedRoute);
                return session is not null && pinned is not null && ReferenceEquals(pinned.Session, session)
                    ? pinned.Endpoint
                    : null;
            }
        }

        public static bool IsNetworkZoneForbidden(Exception ex)
            => ex is ApiException api &&
               api.StatusCode == HttpStatusCode.Forbidden &&
               string.Equals(api.ErrorCode, "network_zone_forbidden", StringComparison.Ordinal);

        public void SetBearerToken(string? token)
        {
            Volatile.Write(ref _pinnedRoute, null);
            if (string.IsNullOrWhiteSpace(token))
            {
                Volatile.Write(ref _session, null);
            }
            else if (_fixtureTransport)
            {
                Volatile.Write(ref _session, new SessionContext(token!.Trim(), null, null));
            }
            else
            {
                throw new InvalidOperationException("Use deployment-scoped session restore.");
            }
        }

        public void SetBearerToken(string token, Guid deploymentId, long sessionId)
        {
            if (!_fixtureTransport)
            {
                throw new InvalidOperationException("Use deployment-scoped session restore.");
            }
            Volatile.Write(ref _pinnedRoute, null);
            Volatile.Write(ref _session, new SessionContext(token.Trim(), deploymentId, sessionId));
        }

        public void InvalidateSession(string errorCode)
        {
            Volatile.Write(ref _pinnedRoute, null);
            Volatile.Write(ref _session, null);
            SessionInvalidated?.Invoke(this, errorCode);
        }

        public void Dispose() => _http.Dispose();

        public HttpClient CreateEventHttpClient(HttpMessageHandler? customHandler = null)
        {
            HttpMessageHandler? handler = customHandler ?? _handler;
            return new HttpClient(handler ?? CertificatePinValidator.CreatePinnedHandler(_catalog, ValidateRouteCertificate), disposeHandler: handler is null)
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
        }

        public bool ReloadConfiguredEndpoints()
        {
            if (_catalog is not ConfiguredEndpointCatalog configured || !configured.Reload())
            {
                return false;
            }
            _pendingLanCertificates.Clear();
            _untrustedRoots.Clear();
            Volatile.Write(ref _pinnedRoute, null);
            Routes.ResetCatalogState();
            return true;
        }

        internal bool ValidateRouteCertificate(TrustedEndpoint endpoint,
            System.Security.Cryptography.X509Certificates.X509Certificate? cert,
            System.Security.Cryptography.X509Certificates.X509Chain? chain)
        {
            _untrustedRoots.TryRemove(endpoint, out _);
            bool builtIn = IsBuiltIn(endpoint);
            bool trusted = CertificatePinValidator.ValidateCertificate(endpoint, cert, chain,
                _catalog is ConfiguredEndpointCatalog ? _configStore : null,
                _catalog is ConfiguredEndpointCatalog
                    // The latest certificate wins; ConfirmLanCertificate accepts only the fingerprint that is still on offer.
                    ? (target, observed) => _pendingLanCertificates[target] = observed
                    : (Action<TrustedEndpoint, ObservedLanCertificate>?)null,
                target => _untrustedRoots.TryAdd(target, 0),
                builtIn: builtIn);
            if (trusted)
            {
                // The route is trusted again (pin matched): an old offer or lan_cert_mismatch is stale.
                _pendingLanCertificates.TryRemove(endpoint, out _);
            }
            else if (builtIn && cert is not null)
            {
                // The window cannot tell a refused certificate from silence in every case; the log can. Once until the certificate changes, not per probe.
                string origin = endpoint.Origin.GetLeftPart(UriPartial.Authority);
                string digest = CertificatePinValidator.ComputeCertificateSha256Hex(cert);
                if (!_refusedCertificates.TryGetValue(origin, out string last) || last != digest)
                {
                    _refusedCertificates[origin] = digest;
                    _configStore.LogWarning($"Refused the certificate of the built-in server {origin}: SHA-256 {digest}");
                }
            }
            return trusted;
        }

        /// <summary>The address comes from the trusted catalog, not from a person who typed it.</summary>
        internal bool IsBuiltIn(TrustedEndpoint endpoint) =>
            (_catalog as ConfiguredEndpointCatalog)?.IsAdministratorOrigin(endpoint.Origin) == true;

        public bool HasUntrustedPublicRoot(TrustedEndpoint endpoint) => _untrustedRoots.ContainsKey(endpoint);

        public string? GetPendingLanCertificate(TrustedEndpoint endpoint) =>
            GetPendingLanCertificateDetails(endpoint)?.CertSha256;

        /// <summary>First-time TOFU offer with subject, issuer and validity; null when none or when the pin changed.</summary>
        public ObservedLanCertificate? GetPendingLanCertificateDetails(TrustedEndpoint endpoint) =>
            _pendingLanCertificates.TryGetValue(endpoint, out ObservedLanCertificate observed) && !observed.IsMismatch
                ? observed
                : null;

        /// <summary>Certificate that differs from the stored TOFU pin (lan_cert_mismatch); never confirmable.</summary>
        public ObservedLanCertificate? GetLanCertificateMismatch(TrustedEndpoint endpoint) =>
            _pendingLanCertificates.TryGetValue(endpoint, out ObservedLanCertificate observed) && observed.IsMismatch
                ? observed
                : null;

        public bool ConfirmLanCertificate(TrustedEndpoint endpoint, string digest)
        {
            if (!endpoint.IsLanRoute || !Routes.Endpoints.Contains(endpoint) ||
                GetPendingLanCertificateDetails(endpoint) is not { } offered ||
                !string.Equals(offered.CertSha256, digest, StringComparison.Ordinal))
            {
                return false;
            }
            _configStore.SaveTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), digest);
            _pendingLanCertificates.TryRemove(endpoint, out _);
            return true;
        }

        public TrustedEndpoint? ConfirmDeployment(EndpointProbeResult offer)
        {
            if (_catalog is not ConfiguredEndpointCatalog configured || !Routes.State.Probes.Contains(offer) ||
                offer.ObservedDeploymentId is not Guid deployment)
            {
                return null;
            }
            TrustedEndpoint? approved = configured.Approve(offer.Endpoint, deployment);
            if (approved is not null)
            {
                Routes.ResetCatalogState();
            }
            return approved;
        }

        public Task<ActiveEndpointState> RefreshRoutesAsync(CancellationToken ct = default)
            => Routes.RefreshAsync(_configStore.LoadConfig().SelectedEndpointId, SessionDeploymentId, ct);

        /// <summary>
        /// For the sign-in list: <see cref="RefreshRoutesAsync"/> stops at the first LAN server it can use, which leaves the others unmeasured.
        /// They are asked here; with <paramref name="onlyId"/>, only that one.
        /// </summary>
        public async Task<ActiveEndpointState> RefreshListedRoutesAsync(string? onlyId, CancellationToken ct = default)
        {
            ActiveEndpointState state = await RefreshRoutesAsync(ct).ConfigureAwait(false);
            if (state.ActiveDataEndpoint is null)
            {
                return state; // nothing to stop at: every server had its full time
            }
            EndpointProbeResult[] late = await Routes.ProbeRecoveryRoutesAsync(state.Probes
                .Where(probe => probe.RoundtripMs is null && (onlyId is null || probe.Endpoint.Id == onlyId))
                .Select(probe => probe.Endpoint), ct).ConfigureAwait(false);
            return new ActiveEndpointState(state.ActiveDataEndpoint, state.ActiveUpdateEndpoint,
                state.Probes.Select(probe => late.FirstOrDefault(answer => answer.Endpoint == probe.Endpoint) ?? probe).ToArray());
        }

        public bool RestoreRememberedEndpoint(RememberedSession saved)
        {
            if (saved.ConfirmedCustomOrigin is null)
            {
                return true;
            }
            if (_catalog is not ConfiguredEndpointCatalog configured ||
                !Uri.TryCreate(saved.ConfirmedCustomOrigin, UriKind.Absolute, out Uri? origin) ||
                origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" ||
                origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
                !configured.RestoreConfirmedOrigin(origin, saved.DeploymentId))
            {
                return false;
            }
            Routes.ResetCatalogState();
            return true;
        }

        public Task<bool> TryRestoreSessionAsync(string token, Guid deploymentId, CancellationToken ct = default)
            => TryRestoreSessionAsync(token, deploymentId, null, null, null, ct);

        public async Task<bool> TryRestoreSessionAsync(string token, Guid deploymentId, long? sessionId,
            string? username, string? confirmedCustomOrigin, CancellationToken ct = default)
        {
            if (!IsKnownSession(token, deploymentId))
            {
                return false;
            }

            try
            {
                await GetDataEndpointAsync(deploymentId, true, ct);
            }
            catch (HttpRequestException)
            {
                return false;
            }

            Volatile.Write(ref _session, new SessionContext(token, deploymentId, sessionId, username, confirmedCustomOrigin));
            return true;
        }

        public Task<MeResponse?> TryGetMeForStartupRestoreAsync(CancellationToken ct = default)
            => TryGetMeForStartupRestoreCoreAsync(ct);

        private async Task<MeResponse?> TryGetMeForStartupRestoreCoreAsync(CancellationToken ct)
        {
            try
            {
                return await GetMeAsync(ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (IsNetworkZoneForbidden(ex))
            {
                TrustedEndpoint? recovered = await RecoverFromNetworkZoneForbiddenAsync(
                    Routes.State.ActiveDataEndpoint?.Origin, ct).ConfigureAwait(false);
                if (recovered is null)
                {
                    return null;
                }
                try
                {
                    return await GetMeAsync(ct).ConfigureAwait(false);
                }
                catch (Exception retryEx) when (IsTransientNetworkOrGatewayError(retryEx))
                {
                    return null;
                }
            }
            catch (Exception ex) when (IsTransientNetworkOrGatewayError(ex))
            {
                return null;
            }
        }

        public bool TryBindOfflineSession(string token, Guid deploymentId, long sessionId, string username,
            string? confirmedCustomOrigin = null)
        {
            string selectedId = _configStore.LoadConfig().SelectedEndpointId;
            if (sessionId <= 0L || string.IsNullOrWhiteSpace(username) || !IsKnownSession(token, deploymentId) ||
                Routes.HasDeploymentMismatch(Routes.State, selectedId, deploymentId))
            {
                return false;
            }

            SessionContext? current = Volatile.Read(ref _session);
            if (current is null || current.Token != token || current.DeploymentId != deploymentId ||
                current.SessionId != sessionId || current.Username != username)
            {
                Volatile.Write(ref _session, new SessionContext(token, deploymentId, sessionId, username, confirmedCustomOrigin));
            }
            return true;
        }

        private bool IsKnownSession(string token, Guid deploymentId)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            foreach (TrustedEndpoint endpoint in Routes.Endpoints)
            {
                if (endpoint.ExpectedDeploymentId == deploymentId)
                {
                    return true;
                }
            }

            return false;
        }

        public Guid? CurrentDeploymentId => Volatile.Read(ref _session)?.DeploymentId;
        public string? CurrentUsername => Volatile.Read(ref _session)?.Username;

        public static bool IsTransientNetworkOrGatewayError(Exception ex)
        {
            if (ex is ApiException apiEx)
            {
                if (apiEx.StatusCode == HttpStatusCode.ServiceUnavailable &&
                    (string.Equals(apiEx.ErrorCode, "thumbnail_unavailable", StringComparison.Ordinal) ||
                     string.Equals(apiEx.ErrorCode, "thumbnail_queue_full", StringComparison.Ordinal)))
                {
                    return false;
                }
                return apiEx.StatusCode == HttpStatusCode.BadGateway ||
                    apiEx.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    apiEx.StatusCode == HttpStatusCode.GatewayTimeout;
            }

            if (ex is OperationCanceledException oce && oce.CancellationToken.IsCancellationRequested)
            {
                return false;
            }

            bool sawNetworkOrTimeout = false;
            for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
            {
                if (cur is AuthenticationException)
                {
                    return false;
                }
                if (cur is WebException webEx)
                {
                    if (webEx.Status == WebExceptionStatus.TrustFailure ||
                        webEx.Status == WebExceptionStatus.SecureChannelFailure)
                    {
                        return false;
                    }
                    sawNetworkOrTimeout = true;
                }
                else if (cur is HttpRequestException ||
                    cur is SocketException ||
                    cur is IOException ||
                    cur is TaskCanceledException ||
                    cur is TimeoutException)
                {
                    sawNetworkOrTimeout = true;
                }
            }

            return sawNetworkOrTimeout;
        }

        public async Task<HealthResponse> GetHealthAsync(CancellationToken ct = default)
        {
            if (_fixtureTransport)
            {
                return await SendAsync<HealthResponse>(HttpMethod.Get, "/api/health", null, includeAuth: false, ct);
            }

            ActiveEndpointState state = await RefreshRoutesAsync(ct);
            TrustedEndpoint endpoint = state.ActiveDataEndpoint ?? state.ActiveUpdateEndpoint ?? throw RouteUnavailable();
            using var req = BuildRequest(HttpMethod.Get, "/api/health", null, endpoint.Origin);
            return await SendJsonAsync<HealthResponse>(req, ct);
        }

        /// <summary>
        /// <paramref name="chosen"/>: ask this route and no other. One added by hand has to be confirmed and to answer as the confirmed deployment;
        /// a built-in one only has to answer, because after a reinstall of its server the update is what brings the new id.
        /// </summary>
        public Task<ReleaseManifestResponse> GetVersionAsync(CancellationToken ct = default, TrustedEndpoint? chosen = null)
            => WithinAsync(VersionTimeLimit, ct, (limit, stalled) => UnlessAsync(stalled, ReadVersionAsync(chosen, limit.Token)));

        private async Task<ReleaseManifestResponse> ReadVersionAsync(TrustedEndpoint? chosen, CancellationToken ct)
        {
            if (_fixtureTransport)
            {
                return await SendAsync<ReleaseManifestResponse>(HttpMethod.Get, "/api/version", null, includeAuth: false, ct);
            }

            if (chosen is not null)
            {
                EndpointProbeResult answer = (await Routes.ProbeRecoveryRoutesAsync(new[] { chosen }, ct))[0];
                if (!(IsBuiltIn(chosen) ? answer.RoundtripMs.HasValue : chosen.ExpectedDeploymentId != Guid.Empty && answer.DeploymentMatches))
                {
                    throw RouteUnavailable();
                }
            }
            if (chosen is null && Routes.State.ActiveDataEndpoint is TrustedEndpoint active)
            {
                try
                {
                    // A third of the time, so that a silent route leaves enough to find and ask another one.
                    return await WithinAsync(TimeSpan.FromTicks(VersionTimeLimit.Ticks / 3), ct,
                        (limit, stalled) => UnlessAsync(stalled, ReadVersionFromAsync(active, limit.Token)));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && (ex is not ApiException api || (int)api.StatusCode >= 500))
                {
                    _configStore.LogWarning($"Version check left the active route: {ex.GetType().Name}");
                }
            }
            // Look again instead of using the update route of an earlier look: it may be down or belong to another deployment.
            return await ReadVersionFromAsync(chosen ?? (await RefreshRoutesAsync(ct)).ActiveUpdateEndpoint ?? throw RouteUnavailable(), ct);
        }

        private async Task<ReleaseManifestResponse> ReadVersionFromAsync(TrustedEndpoint endpoint, CancellationToken ct)
        {
            using var req = BuildRequest(HttpMethod.Get, "/api/version", null, endpoint.Origin);
            ReleaseManifestResponse manifest = await SendJsonAsync<ReleaseManifestResponse>(req, ct);
            manifest.Endpoint = endpoint;
            return manifest;
        }

        /// <summary>Test hooks. The second one is the longest pause without a byte: slow workshop PCs get all the time they need.</summary>
        internal TimeSpan VersionTimeLimit { get; set; } = DefaultRequestTimeout;
        internal TimeSpan DownloadStallLimit { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>Ends in a TimeoutException when the limit passes; the work may move the limit on.</summary>
        private static async Task<T> WithinAsync<T>(TimeSpan time, CancellationToken ct, Func<CancellationTokenSource, Task, Task<T>> work)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task stalled = Task.Delay(Timeout.Infinite, limit.Token);
            limit.CancelAfter(time);
            try
            {
                return await work(limit, stalled);
            }
            catch (Exception ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new TimeoutException("The server stopped answering.", ex);
            }
        }

        /// <summary>net48 does not cancel a response body that is being read, so a stalled one is left behind, not waited for.</summary>
        private static async Task UnlessAsync(Task stalled, Task work)
        {
            if (await Task.WhenAny(work, stalled) != work)
            {
                await stalled; // throws
            }
            await work;
        }

        private static async Task<T> UnlessAsync<T>(Task stalled, Task<T> work)
        {
            await UnlessAsync(stalled, (Task)work);
            return await work;
        }

        private const long MaxUpdateDownloadBytes = 100L * 1024 * 1024;

        public async Task DownloadUpdateToFileAsync(
            string downloadUrl,
            string destinationPath,
            IProgress<double>? progress = null,
            CancellationToken ct = default,
            TrustedEndpoint? endpoint = null)
        {
            if (string.IsNullOrEmpty(downloadUrl) ||
                !downloadUrl.StartsWith("/api/updates/", StringComparison.Ordinal) ||
                downloadUrl.IndexOfAny(new[] { '?', '#', '%', '\\', ':' }) >= 0 ||
                downloadUrl.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                throw new InvalidDataException("Invalid update installer path.");
            }

            string fileName = Path.GetFileName(downloadUrl);
            bool hasSupportedExtension =
                fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            if (fileName.Length <= 4 ||
                !string.Equals(downloadUrl, "/api/updates/" + fileName, StringComparison.Ordinal) ||
                !hasSupportedExtension ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new InvalidDataException("Invalid update installer path.");
            }

            if (!_fixtureTransport && (endpoint is null || !Routes.Endpoints.Contains(endpoint)))
            {
                throw RouteUnavailable();
            }
            await WithinAsync(DownloadStallLimit, ct, async (limit, stalled) =>
            {
                await DownloadUpdateCoreAsync(downloadUrl, destinationPath, progress, endpoint, limit, stalled);
                return true;
            });
        }

        private async Task DownloadUpdateCoreAsync(string downloadUrl, string destinationPath, IProgress<double>? progress,
            TrustedEndpoint? endpoint, CancellationTokenSource limit, Task stalled)
        {
            CancellationToken ct = limit.Token;
            using var req = BuildRequest(HttpMethod.Get, downloadUrl, null, endpoint?.Origin);
            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                await UnlessAsync(stalled, ThrowMappedExceptionAsync(req, resp, ct));
            }

            long? totalBytes = resp.Content.Headers.ContentLength;
            if (totalBytes.HasValue && totalBytes.Value > MaxUpdateDownloadBytes)
            {
                throw new InvalidDataException("Update installer exceeds 100 MiB safety limit.");
            }
            string? dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using Stream src = await resp.Content.ReadAsStreamAsync();
            using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            byte[] buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await UnlessAsync(stalled, src.ReadAsync(buffer, 0, buffer.Length, ct))) > 0)
            {
                limit.CancelAfter(DownloadStallLimit);
                copied += read;
                if (copied > MaxUpdateDownloadBytes)
                {
                    throw new InvalidDataException("Update installer exceeds 100 MiB safety limit.");
                }
                await dst.WriteAsync(buffer, 0, read, ct);
                if (totalBytes.HasValue && totalBytes.Value > 0)
                {
                    progress?.Report((double)copied / totalBytes.Value);
                }
            }
            progress?.Report(1.0);
        }

        public async Task<LoginResponse> LoginAsync(string username, string password, CancellationToken ct = default,
            TrustedEndpoint? confirmedEndpoint = null)
        {
            TrustedEndpoint? endpoint = _fixtureTransport ? null :
                await GetDataEndpointAsync(null, true, ct, confirmedEndpoint);
            var payload = new LoginRequest { Username = username, Password = password };
            using var req = BuildRequest(HttpMethod.Post, "/api/auth/login", payload, endpoint?.Origin, endpoint?.ExpectedDeploymentId);
            LoginResponse resp = await SendJsonAsync<LoginResponse>(req, ct);
            if (endpoint != null && (resp.DeploymentId != endpoint.ExpectedDeploymentId ||
                resp.SessionId <= 0 || string.IsNullOrWhiteSpace(resp.Token)))
            {
                MarkDeploymentMismatch(req.RequestUri!);
                throw DeploymentMismatch();
            }

            string? customOrigin = endpoint is not null && _catalog is ConfiguredEndpointCatalog configured &&
                !configured.IsAdministratorOrigin(endpoint.Origin)
                ? endpoint.Origin.GetLeftPart(UriPartial.Authority) : null;
            var nextSession = new SessionContext(resp.Token, endpoint?.ExpectedDeploymentId, resp.SessionId,
                resp.Actor?.Username, customOrigin);
            Volatile.Write(ref _pinnedRoute, endpoint is not null ? new PinnedRoute(nextSession, endpoint) : null);
            Volatile.Write(ref _session, nextSession);
            return resp;
        }

        public async Task LogoutAsync(CancellationToken ct = default)
        {
            SessionContext? session = Volatile.Read(ref _session);
            try
            {
                await SendNoBodyAsync(HttpMethod.Post, "/api/auth/logout", null, includeAuth: true, ct);
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref _session, null, session), session))
                {
                    Volatile.Write(ref _pinnedRoute, null);
                }
            }
        }

        public async Task<MeResponse> GetMeAsync(CancellationToken ct = default)
        {
            SessionContext? session = Volatile.Read(ref _session);
            MeResponse response = await SendAsync<MeResponse>(HttpMethod.Get, "/api/auth/me", null, includeAuth: true, ct);
            if (session != null && session.SessionId is null && response.SessionId > 0)
            {
                Interlocked.CompareExchange(ref _session,
                    new SessionContext(session.Token, session.DeploymentId, response.SessionId, response.Username,
                        session.ConfirmedCustomOrigin), session);
            }

            return response;
        }

        public Task<DropzoneFilesResponse> GetDropzoneFilesAsync(CancellationToken ct = default)
            => SendAsync<DropzoneFilesResponse>(HttpMethod.Get, "/api/dropzone/files", null, includeAuth: true, ct);

        public Task<StageDropzoneFilesResponse> StageDropzoneFilesAsync(IReadOnlyList<string> relPaths, CancellationToken ct = default)
            => SendAsync<StageDropzoneFilesResponse>(
                HttpMethod.Post,
                "/api/dropzone/files",
                new StageDropzoneFilesRequest { RelPaths = new List<string>(relPaths) },
                includeAuth: true,
                ct);

        public Task<RemoveDropzoneFilesResponse> RemoveDropzoneFilesAsync(IReadOnlyList<string> relPaths, CancellationToken ct = default)
            => SendAsync<RemoveDropzoneFilesResponse>(
                HttpMethod.Post,
                "/api/dropzone/files/remove",
                new RemoveDropzoneFilesRequest { RelPaths = new List<string>(relPaths) },
                includeAuth: true,
                ct);

        public Task<ThumbnailFetchResponse> GetDropzoneThumbnailAsync(
            string relPath,
            string thumbKey,
            string? view = null,
            string? ifNoneMatch = null,
            CancellationToken ct = default)
        {
            string url = "/api/dropzone/files/thumbnail?rel_path=" + Uri.EscapeDataString(relPath) +
                "&v=" + Uri.EscapeDataString(thumbKey);
            if (!string.IsNullOrWhiteSpace(view))
            {
                url += "&view=" + Uri.EscapeDataString(view!.Trim());
            }
            return SendThumbnailRequestAsync(url, ifNoneMatch, ct);
        }

        public Task<ThumbnailFetchResponse> GetOrderThumbnailAsync(
            long orderId,
            string thumbKey,
            int? version = null,
            string? view = null,
            string? ifNoneMatch = null,
            CancellationToken ct = default)
        {
            string url = $"/api/orders/{orderId}/thumbnail?v={Uri.EscapeDataString(thumbKey)}";
            if (version.HasValue)
            {
                url += "&version=" + version.Value.ToString(CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrWhiteSpace(view))
            {
                url += "&view=" + Uri.EscapeDataString(view!.Trim());
            }
            return SendThumbnailRequestAsync(url, ifNoneMatch, ct);
        }

        public Task<OrderListResponse> ListOrdersAsync(OrderListQuery query, CancellationToken ct = default)
        {
            string url = "/api/orders" + BuildOrderQueryString(query);
            return SendAsync<OrderListResponse>(HttpMethod.Get, url, null, includeAuth: true, ct);
        }

        public Task<OrderDetailResponse> GetOrderDetailAsync(long orderId, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Get, $"/api/orders/{orderId}", null, includeAuth: true, ct);

        public Task<OrderListResponse> ListOrderStatisticsAsync(DateTime from, DateTime through, string? cursor, CancellationToken ct = default)
        {
            string url = FormattableString.Invariant($"/api/order-statistics?from={from:yyyy-MM-dd}&through={through:yyyy-MM-dd}&limit=200");
            if (!string.IsNullOrEmpty(cursor))
            {
                url += "&cursor=" + Uri.EscapeDataString(cursor!);
            }
            return SendAsync<OrderListResponse>(HttpMethod.Get, url, null, includeAuth: true, ct);
        }

        public Task<BatchDraftResponse> CreateBatchDraftAsync(BatchDraftRequest request, CancellationToken ct = default)
            => SendAsync<BatchDraftResponse>(HttpMethod.Post, "/api/orders/batch-draft", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> CreateManualOrderAsync(CreateManualOrderRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, "/api/orders", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> DuplicateOrderAsync(long orderId, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, $"/api/orders/{orderId}/duplicate", null, includeAuth: true, ct);

        public Task<OrderDetailResponse> PatchOrderAsync(long orderId, OrderPatchRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(PatchMethod, $"/api/orders/{orderId}", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> EditDoneAtAsync(
            long orderId, long expectedRevision, long doneAtMs, string? reasonText, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                PatchMethod,
                $"/api/orders/{orderId}/done-at",
                new { expected_revision = expectedRevision, done_at = doneAtMs, reason_text = reasonText },
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> PublishOrderAsync(long orderId, long expectedRevision, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/publish",
                new PublishRequest { ExpectedRevision = expectedRevision },
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> ReplaceFileAsync(long orderId, ReplaceFileRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/replace-file",
                request,
                includeAuth: true,
                ct);

        public Task<OrderDetailResponse> ChangePrinterAsync(long orderId, ChangePrinterRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/change-printer",
                request,
                includeAuth: true,
                ct);

        public Task<SeenResult> MarkSeenAsync(long orderId, int expectedFileVersion, CancellationToken ct = default)
            => SendAsync<SeenResult>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/seen",
                new SeenRequest { ExpectedFileVersion = expectedFileVersion },
                includeAuth: true,
                ct);

        /// <summary>Delivery milestones of this PC (ADR #211), 1 to 50 items; sending one again changes nothing.</summary>
        public Task<DeliveryAckResponse> AckDeliveriesAsync(IReadOnlyList<DeliveryAckItem> items, CancellationToken ct = default)
            => SendAsync<DeliveryAckResponse>(HttpMethod.Post, "/api/deliveries/ack", new DeliveryAckRequest { Items = items }, includeAuth: true, ct);

        public Task<OrderDetailResponse> CompleteOrderAsync(
            long orderId,
            long expectedRevision,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(
                HttpMethod.Post,
                $"/api/orders/{orderId}/complete",
                new RevisionReasonRequest
                {
                    ExpectedRevision = expectedRevision,
                    ReasonCode = reasonCode,
                    ReasonText = reasonText,
                },
                includeAuth: true,
                ct);

        public async Task<OrderDetailResponse> CompleteOrderOfflineAsync(
            long orderId,
            long expectedRevision,
            string clientOpId,
            int expectedFileVersion,
            long clientCompletedAtMs,
            CancellationToken ct = default,
            Guid? expectedDeploymentId = null,
            long? expectedSessionId = null,
            string? expectedUsername = null)
        {
            SessionContext? session = Volatile.Read(ref _session);
            PinnedRoute? pinnedBefore = Volatile.Read(ref _pinnedRoute);
            if (!_fixtureTransport && (session is null || !expectedDeploymentId.HasValue ||
                !expectedSessionId.HasValue || string.IsNullOrWhiteSpace(expectedUsername) ||
                session.DeploymentId != expectedDeploymentId || session.SessionId != expectedSessionId ||
                !string.Equals(session.Username, expectedUsername, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ApiException(HttpStatusCode.Unauthorized, "session_expired", "The queued completion belongs to another session.");
            }

            var body = new RevisionReasonRequest
            {
                ExpectedRevision = expectedRevision,
                ClientOpId = clientOpId,
                ExpectedFileVersion = expectedFileVersion,
                ClientCompletedAtMs = clientCompletedAtMs,
            };
            using HttpRequestMessage req = await BuildAuthorizedRequestAsync(
                HttpMethod.Post, $"/api/orders/{orderId}/complete", body, false, session, ct);
            if (!ReferenceEquals(session, Volatile.Read(ref _session)) ||
                (pinnedBefore is not null && !ReferenceEquals(pinnedBefore, Volatile.Read(ref _pinnedRoute))) ||
                (pinnedBefore is not null && req.RequestUri is not null &&
                 !RouteSelector.SameOrigin(pinnedBefore.Endpoint.Origin, req.RequestUri)))
            {
                throw new OperationCanceledException("Session or verified route changed before outbox replay.");
            }
            ct.ThrowIfCancellationRequested();
            return await SendJsonAsync<OrderDetailResponse>(req, ct);
        }

        public Task<OrderDetailResponse> ReopenOrderAsync(long orderId, RevisionReasonRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, $"/api/orders/{orderId}/reopen", request, includeAuth: true, ct);

        public Task<OrderDetailResponse> CancelOrderAsync(long orderId, RevisionReasonRequest request, CancellationToken ct = default)
            => SendAsync<OrderDetailResponse>(HttpMethod.Post, $"/api/orders/{orderId}/cancel", request, includeAuth: true, ct);

        public Task SoftDeleteOrderAsync(long orderId, RevisionReasonRequest request, CancellationToken ct = default)
            => SendNoBodyAsync(HttpMethod.Post, $"/api/orders/{orderId}/soft-delete", request, includeAuth: true, ct);

        public Task DeleteDraftOrderAsync(long orderId, long expectedRevision, CancellationToken ct = default)
            => SendNoBodyAsync(HttpMethod.Delete, $"/api/orders/{orderId}?expected_revision={expectedRevision}", null, includeAuth: true, ct);

        public Task<MonthlyReportsView> GetMonthlyReportsAsync(string? yearMonth = null, CancellationToken ct = default)
        {
            string url = string.IsNullOrWhiteSpace(yearMonth)
                ? "/api/reports/monthly"
                : $"/api/reports/monthly?year_month={Uri.EscapeDataString(yearMonth!.Trim())}";
            return SendAsync<MonthlyReportsView>(HttpMethod.Get, url, null, includeAuth: true, ct);
        }

        public Task<MonthlyReportDetail> FinalizeMonthlyReportAsync(string yearMonth, CancellationToken ct = default)
            => SendAsync<MonthlyReportDetail>(
                HttpMethod.Post,
                $"/api/reports/monthly/{Uri.EscapeDataString(yearMonth.Trim())}/finalize",
                null,
                includeAuth: true,
                ct);

        public Task ExportMonthlyXlsxToFileAsync(
            long reportId,
            MonthlyXlsxRequest request,
            string destinationPath,
            CancellationToken ct = default)
            => DownloadBinaryPostAsync($"/api/reports/monthly/{reportId}/xlsx", request, destinationPath, ct);

        public Task ExportFilteredXlsxToFileAsync(
            ExportXlsxRequest request,
            string destinationPath,
            CancellationToken ct = default)
            => DownloadBinaryPostAsync("/api/exports/xlsx", request, destinationPath, ct);

        /// <summary>{"templates":[...]} of the signed-in account, as raw JSON: a newer server or client may use fields this one does not know.</summary>
        public Task<JsonElement> GetExportTemplatesAsync(CancellationToken ct = default)
            => SendAsync<JsonElement>(HttpMethod.Get, "/api/export-templates", null, includeAuth: true, ct);

        public Task<JsonElement> PutExportTemplateAsync(Guid id, IReadOnlyDictionary<string, JsonElement> template, CancellationToken ct = default)
            => SendAsync<JsonElement>(HttpMethod.Put, $"/api/export-templates/{id:D}", template, includeAuth: true, ct);

        public Task<JsonElement> DeleteExportTemplateAsync(Guid id, CancellationToken ct = default)
            => SendAsync<JsonElement>(HttpMethod.Delete, $"/api/export-templates/{id:D}", null, includeAuth: true, ct);

        public async Task<List<PrinterRecord>> ListPrintersAsync(CancellationToken ct = default)
            => (await SendAsync<CatalogListResponse<PrinterRecord>>(HttpMethod.Get, "/api/catalogs/printers", null, includeAuth: true, ct)).Items;

        public async Task<List<SimpleCatalogRecord>> ListMaterialsAsync(CancellationToken ct = default)
            => (await SendAsync<CatalogListResponse<SimpleCatalogRecord>>(HttpMethod.Get, "/api/catalogs/materials", null, includeAuth: true, ct)).Items;

        public async Task<List<SimpleCatalogRecord>> ListPostProcessesAsync(CancellationToken ct = default)
            => (await SendAsync<CatalogListResponse<SimpleCatalogRecord>>(HttpMethod.Get, "/api/catalogs/post-processes", null, includeAuth: true, ct)).Items;

        public Task<PrinterRecord> CreatePrinterAsync(CreateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<PrinterRecord>(HttpMethod.Post, "/api/catalogs/printers", payload, includeAuth: true, ct);

        public Task<SimpleCatalogRecord> CreateSimpleCatalogAsync(string kind, CreateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<SimpleCatalogRecord>(HttpMethod.Post, $"/api/catalogs/{kind}", payload, includeAuth: true, ct);

        public Task<PrinterRecord> UpdatePrinterAsync(long id, UpdateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<PrinterRecord>(PatchMethod, $"/api/catalogs/printers/{id}", payload, includeAuth: true, ct);

        public Task<SimpleCatalogRecord> UpdateSimpleCatalogAsync(string kind, long id, UpdateCatalogPayload payload, CancellationToken ct = default)
            => SendAsync<SimpleCatalogRecord>(PatchMethod, $"/api/catalogs/{kind}/{id}", payload, includeAuth: true, ct);

        public Task<CatalogDeleteResult> DeleteCatalogItemAsync(string kind, long id, string expectedToken, string expectedAction, CancellationToken ct = default)
            => SendAsync<CatalogDeleteResult>(HttpMethod.Delete,
                $"{CatalogItemPath(kind, id)}?expected_token={Uri.EscapeDataString(expectedToken)}&expected_action={Uri.EscapeDataString(expectedAction)}",
                null, includeAuth: true, ct);

        public Task RestoreCatalogItemAsync(string kind, long id, string expectedToken, CancellationToken ct = default)
            => SendAsync<JsonElement>(PatchMethod, CatalogItemPath(kind, id),
                new UpdateCatalogPayload { ExpectedToken = expectedToken, Active = true }, includeAuth: true, ct);

        private static string CatalogItemPath(string kind, long id)
            => kind is "printers" or "materials" or "post-processes"
                ? $"/api/catalogs/{kind}/{id}"
                : throw new ArgumentException("Unsupported catalog kind.", nameof(kind));

        public async Task<List<long>> GetPrinterMaterialsAsync(long printerId, CancellationToken ct = default)
            => (await GetPrinterMaterialsSnapshotAsync(printerId, ct)).MaterialIds;

        public Task<PrinterMaterialsPayload> GetPrinterMaterialsSnapshotAsync(long printerId, CancellationToken ct = default)
            => SendAsync<PrinterMaterialsPayload>(HttpMethod.Get, $"/api/catalogs/printers/{printerId}/materials", null, includeAuth: true, ct);

        public Task<PrinterMaterialsPayload> PutPrinterMaterialsSnapshotAsync(long printerId, List<long> materialIds, string expectedToken, CancellationToken ct = default)
            => SendAsync<PrinterMaterialsPayload>(HttpMethod.Put,
                $"/api/catalogs/printers/{printerId}/materials",
                new PrinterMaterialsPayload { MaterialIds = materialIds, ExpectedToken = expectedToken }, includeAuth: true, ct);

        public async Task<List<long>> PutPrinterMaterialsAsync(long printerId, List<long> materialIds, CancellationToken ct = default)
            => (await SendAsync<PrinterMaterialsPayload>(
                HttpMethod.Put,
                $"/api/catalogs/printers/{printerId}/materials",
                new PrinterMaterialsPayload { MaterialIds = materialIds },
                includeAuth: true,
                ct)).MaterialIds;

        public Task<AdminSettingsPayload> GetAdminSettingsAsync(CancellationToken ct = default)
            => SendAsync<AdminSettingsPayload>(HttpMethod.Get, "/api/admin/settings", null, includeAuth: true, ct);

        public Task<AdminSettingsPayload> PutAdminSettingsAsync(long fileRetentionDays, CancellationToken ct = default)
            => PutAdminSettingsAsync(new AdminSettingsPayload { FileRetentionDays = fileRetentionDays }, ct);

        /// <summary>The server changes only the fields that are not null.</summary>
        public Task<AdminSettingsPayload> PutAdminSettingsAsync(AdminSettingsPayload changes, CancellationToken ct = default)
            => SendAsync<AdminSettingsPayload>(HttpMethod.Put, "/api/admin/settings", changes, includeAuth: true, ct);

        public async Task<List<SessionRecord>> ListSessionsAsync(CancellationToken ct = default)
            => (await SendAsync<SessionsListResponse>(HttpMethod.Get, "/api/admin/sessions", null, includeAuth: true, ct)).Items;

        public Task RevokeSessionAsync(long sessionId, CancellationToken ct = default)
            => SendNoBodyAsync(HttpMethod.Post, $"/api/admin/sessions/{sessionId}/revoke", null, includeAuth: true, ct);

        public Task<RevokeAllResponse> RevokeAllSessionsAsync(CancellationToken ct = default)
            => SendAsync<RevokeAllResponse>(HttpMethod.Post, "/api/admin/sessions/revoke-all", null, includeAuth: true, ct);

        public Task<AdminDiagnosticsResponse> GetAdminDiagnosticsAsync(CancellationToken ct = default)
            => SendAsync<AdminDiagnosticsResponse>(HttpMethod.Get, "/api/admin/diagnostics", null, includeAuth: true, ct);

        public Task<RoleMappingResponse> GetRoleMappingAsync(CancellationToken ct = default)
            => SendAsync<RoleMappingResponse>(HttpMethod.Get, "/api/admin/role-mapping", null, includeAuth: true, ct);

        public Task<PutRoleMappingResponse> PutRoleMappingAsync(PutRoleMappingRequest request, CancellationToken ct = default)
            => SendAsync<PutRoleMappingResponse>(HttpMethod.Put, "/api/admin/role-mapping", request, includeAuth: true, ct);

        public Task<BatchOrderResponse> BatchPublishOrdersAsync(BatchRevisionItemsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/publish", req, ct);

        public Task<BatchOrderResponse> BatchCompleteOrdersAsync(BatchCompleteItemsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/complete", req, ct);

        public Task<BatchOrderResponse> BatchReopenOrdersAsync(BatchRevisionItemsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/reopen", req, ct);

        public Task<BatchOrderResponse> BatchCancelOrdersAsync(BatchRevisionItemsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/cancel", req, ct);

        public Task<BatchOrderResponse> BatchDeleteDraftOrdersAsync(BatchRevisionItemsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/delete-drafts", req, ct);

        public Task<BatchOrderResponse> BatchSoftDeleteOrdersAsync(BatchRevisionItemsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/soft-delete", req, ct);

        public Task<BatchOrderResponse> BatchDuplicateOrdersRawAsync(byte[] rawUtf8Json, CancellationToken ct = default)
            => SendBatchRawUtf8Async<BatchOrderResponse>("/api/orders/batch/duplicate", rawUtf8Json, ct);

        public Task<BatchOrderResponse> BatchChangePrinterOrdersAsync(BatchChangePrinterRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/change-printer", req, ct);

        public Task<BatchOrderResponse> BatchPatchOrderFieldsAsync(BatchPatchFieldsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchOrderResponse>("/api/orders/batch/patch-fields", req, ct);

        public Task<BatchRevokeSessionsResponse> BatchRevokeSessionsAsync(BatchRevokeSessionsRequest req, CancellationToken ct = default)
            => SendBatchAsync<BatchRevokeSessionsResponse>("/api/admin/sessions/batch-revoke", req, ct);

        public Task<HttpRequestMessage> CreateEventRequestAsync(CancellationToken ct = default)
            => PrepareAuthorizedRequestAsync(HttpMethod.Get, "/api/events", null, true, ct);

        public void MarkDeploymentMismatch(Uri requestUri)
        {
            PinnedRoute? pinned = Volatile.Read(ref _pinnedRoute);
            Routes.InvalidateDataEndpoint(requestUri);
            if (pinned is not null && RouteSelector.SameOrigin(pinned.Endpoint.Origin, requestUri))
            {
                Interlocked.CompareExchange(ref _pinnedRoute, null, pinned);
            }
        }

        private Task<HttpRequestMessage> PrepareAuthorizedRequestAsync(
            HttpMethod method, string relativeUrl, object? body, bool preflight, CancellationToken ct)
            => BuildAuthorizedRequestAsync(method, relativeUrl, body, preflight, Volatile.Read(ref _session), ct);

        private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan BatchRequestTimeout = TimeSpan.FromSeconds(120);

        private async Task<HttpRequestMessage> BuildAuthorizedRequestAsync(
            HttpMethod method, string relativeUrl, object? body, bool preflight, SessionContext? session, CancellationToken ct)
        {
            if (_fixtureTransport)
            {
                Guid? fixtureDep = session?.DeploymentId is Guid dep && dep != Guid.Empty ? dep : (Guid?)null;
                return BuildRequest(method, relativeUrl, body, null, fixtureDep, token: session?.Token);
            }

            Guid deploymentId = session?.DeploymentId ??
                throw new ApiException(HttpStatusCode.Unauthorized, "session_expired", "A verified session is required.");
            TrustedEndpoint endpoint = await GetDataEndpointAsync(deploymentId, preflight, ct);
            if (!ReferenceEquals(session, Volatile.Read(ref _session)))
            {
                throw new ApiException(HttpStatusCode.Unauthorized, "session_expired", "The current session changed.");
            }
            RequireVerifiedRecoveryRoute(session!, endpoint);

            return BuildRequest(method, relativeUrl, body, endpoint.Origin, deploymentId, session!.Token);
        }

        private async Task<TrustedEndpoint> GetDataEndpointAsync(Guid? deploymentId, bool preflight, CancellationToken ct,
            TrustedEndpoint? confirmedEndpoint = null)
        {
            if (!Routes.IsConfigured)
            {
                throw new AuthenticationException("No trusted server route is configured.");
            }

            SessionContext? session = Volatile.Read(ref _session);
            PinnedRoute? pinned = Volatile.Read(ref _pinnedRoute);
            if (deploymentId.HasValue && pinned is not null && session is not null &&
                ReferenceEquals(pinned.Session, session) && Routes.Endpoints.Contains(pinned.Endpoint) &&
                pinned.Endpoint.ExpectedDeploymentId == deploymentId.Value &&
                (confirmedEndpoint is null || ReferenceEquals(confirmedEndpoint, pinned.Endpoint)))
            {
                return pinned.Endpoint;
            }
            if (deploymentId.HasValue && session is not null)
            {
                RequireVerifiedRecoveryRoute(session, endpoint: null);
            }

            string selectedId = confirmedEndpoint?.Id ?? _configStore.LoadConfig().SelectedEndpointId;
            ActiveEndpointState state = Routes.State;
            bool Allowed(TrustedEndpoint route) => !deploymentId.HasValue || session is null || IsSessionRoute(session, route);
            if (!preflight && deploymentId.HasValue && state.ActiveDataEndpoint?.ExpectedDeploymentId == deploymentId &&
                Allowed(state.ActiveDataEndpoint))
            {
                return state.ActiveDataEndpoint;
            }

            state = await Routes.RefreshAsync(selectedId, deploymentId, ct, requireSelected: confirmedEndpoint is not null);
            if (state.ActiveDataEndpoint is not null &&
                (confirmedEndpoint is null || ReferenceEquals(confirmedEndpoint, state.ActiveDataEndpoint)))
            {
                if (Allowed(state.ActiveDataEndpoint))
                {
                    return state.ActiveDataEndpoint;
                }
                EndpointProbeResult[] own = await Routes.ProbeRecoveryRoutesAsync(Routes.Endpoints.Where(
                    route => route.ExpectedDeploymentId == deploymentId && Allowed(route)), ct);
                if (BestMatches(own).FirstOrDefault() is { } best)
                {
                    Routes.PinDataEndpoint(best);
                    return best;
                }
                throw RouteUnavailable();
            }

            throw Routes.HasDeploymentMismatch(state, selectedId, deploymentId) ? DeploymentMismatch() : RouteUnavailable();
        }

        /// <summary>A session goes to the built-in servers and to the one it was opened on, not to every address with the same deployment id.</summary>
        private bool IsSessionRoute(SessionContext session, TrustedEndpoint route) =>
            _catalog is not ConfiguredEndpointCatalog || IsBuiltIn(route) ||
            string.Equals(session.ConfirmedCustomOrigin, route.Origin.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

        internal static IEnumerable<TrustedEndpoint> BestMatches(IEnumerable<EndpointProbeResult> probes) => probes
            .Where(probe => probe.DeploymentMatches)
            .OrderByDescending(probe => probe.Endpoint.IsLanRoute)
            .ThenBy(probe => probe.RoundtripMs ?? long.MaxValue)
            .Select(probe => probe.Endpoint);

        private void RequireVerifiedRecoveryRoute(SessionContext session, TrustedEndpoint? endpoint)
        {
            if (!ReferenceEquals(session, Volatile.Read(ref _sessionRequiringVerifiedRoute)))
            {
                return;
            }
            PinnedRoute? pinned = Volatile.Read(ref _pinnedRoute);
            if (endpoint is null || pinned is null || !ReferenceEquals(pinned.Session, session) ||
                !ReferenceEquals(pinned.Endpoint, endpoint) || !Routes.Endpoints.Contains(endpoint))
            {
                throw new ApiException(HttpStatusCode.Forbidden, "network_zone_forbidden",
                    "No verified workshop route is available for this session.");
            }
        }

        public Task<TrustedEndpoint?> RecoverFromNetworkZoneForbiddenAsync(Uri? rejectedOrigin, CancellationToken ct = default)
        {
            SessionContext? session = Volatile.Read(ref _session);
            if (_fixtureTransport || session is null || session.DeploymentId is not Guid deploymentId || deploymentId == Guid.Empty)
            {
                return Task.FromResult<TrustedEndpoint?>(null);
            }

            Task<TrustedEndpoint?>? existing;
            lock (_recoveryLock)
            {
                if (!ReferenceEquals(session, Volatile.Read(ref _session)))
                {
                    return Task.FromResult<TrustedEndpoint?>(null);
                }
                PinnedRoute? pinned = Volatile.Read(ref _pinnedRoute);
                if (pinned is not null && ReferenceEquals(pinned.Session, session) &&
                    ReferenceEquals(session, Volatile.Read(ref _sessionRequiringVerifiedRoute)) &&
                    Routes.Endpoints.Contains(pinned.Endpoint) &&
                    (rejectedOrigin is null || !RouteSelector.SameOrigin(pinned.Endpoint.Origin, rejectedOrigin)))
                {
                    return Task.FromResult<TrustedEndpoint?>(pinned.Endpoint);
                }
                if (_activeRecoveryTask is not null &&
                    ReferenceEquals(_activeRecoverySession, session) &&
                    !_activeRecoveryTask.IsCompleted)
                {
                    existing = _activeRecoveryTask;
                }
                else
                {
                    if (ReferenceEquals(session, Volatile.Read(ref _sessionRequiringVerifiedRoute)))
                    {
                        rejectedOrigin ??= _recentRejectedOrigin;
                    }
                    _recentRejectedOrigin = null;
                    Volatile.Write(ref _sessionRequiringVerifiedRoute, session);
                    _activeRecoverySession = session;
                    _activeRecoveryTask = RecoverCoreAsync(session, deploymentId, rejectedOrigin, ct);
                    existing = _activeRecoveryTask;
                }
            }
            return existing;
        }

        private async Task<TrustedEndpoint?> RecoverCoreAsync(
            SessionContext session,
            Guid deploymentId,
            Uri? rejectedOrigin,
            CancellationToken ct)
        {
            PinnedRoute? currentPin = Volatile.Read(ref _pinnedRoute);
            if (currentPin is not null && ReferenceEquals(currentPin.Session, session) &&
                (rejectedOrigin is null || RouteSelector.SameOrigin(currentPin.Endpoint.Origin, rejectedOrigin)))
            {
                Volatile.Write(ref _pinnedRoute, null);
            }
            if (rejectedOrigin is not null)
            {
                Routes.InvalidateDataEndpoint(rejectedOrigin);
            }

            TrustedEndpoint[] eligible = Routes.Endpoints.Where(endpoint =>
                endpoint.ExpectedDeploymentId == deploymentId &&
                (rejectedOrigin is null || !RouteSelector.SameOrigin(endpoint.Origin, rejectedOrigin)) &&
                IsSessionRoute(session, endpoint)).ToArray();
            EndpointProbeResult[] probes = await Routes.ProbeRecoveryRoutesAsync(eligible, ct).ConfigureAwait(false);

            foreach (TrustedEndpoint candidate in BestMatches(probes))
            {
                if (!ReferenceEquals(session, Volatile.Read(ref _session)))
                {
                    return null;
                }

                if (!Routes.Endpoints.Contains(candidate))
                {
                    continue;
                }

                using var req = BuildRequest(HttpMethod.Get, "/api/auth/me", null, candidate.Origin, deploymentId, session.Token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(DefaultRequestTimeout);
                try
                {
                    MeResponse me = await SendJsonAsync<MeResponse>(req, timeout.Token).ConfigureAwait(false);
                    if (me.SessionId <= 0 ||
                        (session.SessionId.HasValue && me.SessionId != session.SessionId.Value) ||
                        string.IsNullOrWhiteSpace(me.Username) ||
                        (!string.IsNullOrWhiteSpace(session.Username) &&
                         !string.Equals(me.Username, session.Username, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    if (!ReferenceEquals(session, Volatile.Read(ref _session)) || !Routes.Endpoints.Contains(candidate))
                    {
                        return null;
                    }
                    Volatile.Write(ref _pinnedRoute, new PinnedRoute(session, candidate));
                    Routes.PinDataEndpoint(candidate);
                    return candidate;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized || (int)ex.StatusCode == 426)
                {
                    throw;
                }
                catch (Exception ex) when (ex is ApiException || ex is JsonException ||
                                           ex is HttpRequestException || ex is IOException || ex is WebException ||
                                           ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    continue;
                }
            }

            NetworkZoneRejected?.Invoke(this, "network_zone_forbidden");
            return null;
        }

        public async Task<bool> ProbeAuthMeForZoneForbiddenAsync(Uri origin, string bearerToken, CancellationToken ct = default)
        {
            Guid? deploymentId = SessionDeploymentId;
            using var req = BuildRequest(HttpMethod.Get, "/api/auth/me", null, origin, deploymentId, bearerToken);
            using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || (int)resp.StatusCode == 426)
            {
                await ThrowMappedExceptionAsync(req, resp, ct).ConfigureAwait(false);
            }
            if (resp.StatusCode == HttpStatusCode.Forbidden)
            {
                string raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                try
                {
                    ApiErrorResponse? parsed = JsonSerializer.Deserialize<ApiErrorResponse>(raw, JsonOptions);
                    if (string.Equals(parsed?.ErrorCode, "network_zone_forbidden", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Treat non-JSON 403 as generic proxy 403.
                }
            }
            return false;
        }

        private static ApiException DeploymentMismatch()
            => new(HttpStatusCode.Conflict, "deployment_mismatch", "The trusted route leads to another deployment.");

        private static HttpRequestException RouteUnavailable()
            => new("No trusted server route is currently reachable.");

        private async Task<T> SendAsync<T>(
            HttpMethod method,
            string relativeUrl,
            object? body,
            bool includeAuth,
            CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultRequestTimeout);
            using HttpRequestMessage req = includeAuth
                ? await PrepareAuthorizedRequestAsync(method, relativeUrl, body, false, timeoutCts.Token)
                : BuildRequest(method, relativeUrl, body, null);
            return await SendJsonAsync<T>(req, timeoutCts.Token);
        }

        private async Task<T> SendBatchAsync<T>(string relativeUrl, object body, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(BatchRequestTimeout);
            using HttpRequestMessage req = await PrepareAuthorizedRequestAsync(HttpMethod.Post, relativeUrl, body, false, timeoutCts.Token);
            return await SendJsonAsync<T>(req, timeoutCts.Token);
        }

        private async Task<T> SendBatchRawUtf8Async<T>(string relativeUrl, byte[] rawUtf8Json, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(BatchRequestTimeout);
            using HttpRequestMessage req = await PrepareAuthorizedRequestAsync(HttpMethod.Post, relativeUrl, null, false, timeoutCts.Token);
            var content = new ByteArrayContent(rawUtf8Json);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            req.Content = content;
            return await SendJsonAsync<T>(req, timeoutCts.Token);
        }

        private async Task<T> SendJsonAsync<T>(HttpRequestMessage req, CancellationToken ct)
        {
            using HttpResponseMessage resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                await ThrowMappedExceptionAsync(req, resp, ct);
            }

            string json = await resp.Content.ReadAsStringAsync();
            T? parsed = JsonSerializer.Deserialize<T>(json, JsonOptions);
            if (parsed is null)
            {
                throw new ApiException(resp.StatusCode, "internal_error", "empty JSON response");
            }
            return parsed;
        }

        private async Task SendNoBodyAsync(
            HttpMethod method,
            string relativeUrl,
            object? body,
            bool includeAuth,
            CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DefaultRequestTimeout);
            using HttpRequestMessage req = includeAuth
                ? await PrepareAuthorizedRequestAsync(method, relativeUrl, body, false, timeoutCts.Token)
                : BuildRequest(method, relativeUrl, body, null);
            using HttpResponseMessage resp = await _http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                await ThrowMappedExceptionAsync(req, resp, timeoutCts.Token);
            }
        }

        private async Task DownloadBinaryPostAsync(
            string relativeUrl,
            object body,
            string destinationPath,
            CancellationToken ct)
        {
            using HttpRequestMessage req = await PrepareAuthorizedRequestAsync(HttpMethod.Post, relativeUrl, body, false, ct);
            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                await ThrowMappedExceptionAsync(req, resp, ct);
            }

            string? dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using Stream src = await resp.Content.ReadAsStreamAsync();
            using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            await src.CopyToAsync(dst, 81920, ct);
        }

        private HttpRequestMessage BuildRequest(
            HttpMethod method,
            string relativeUrl,
            object? body,
            Uri? origin,
            Guid? deploymentId = null,
            string? token = null)
        {
            ClientConfig cfg = _configStore.LoadConfig();
            Uri endpoint = origin ?? (_fixtureTransport
                ? new Uri(cfg.ServerBaseUrl)
                : throw new AuthenticationException("No trusted server route is configured."));
            var req = new HttpRequestMessage(method, new Uri(endpoint, relativeUrl));
            req.Headers.TryAddWithoutValidation("X-Request-Id", Guid.NewGuid().ToString("D"));

            req.Headers.TryAddWithoutValidation("X-PrintWork-Client-Version", _clientVersion);
            if (!string.IsNullOrWhiteSpace(cfg.DeviceId))
            {
                req.Headers.TryAddWithoutValidation("X-PrintWork-Device-Id", cfg.DeviceId.Trim());
            }
            if (deploymentId.HasValue)
            {
                req.Headers.TryAddWithoutValidation(DeploymentHeader, deploymentId.Value.ToString("D"));
            }
            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (body is not null)
            {
                string json = JsonSerializer.Serialize(body, JsonOptions);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            return req;
        }

        private async Task ThrowMappedExceptionAsync(HttpRequestMessage req, HttpResponseMessage resp, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string raw = await resp.Content.ReadAsStringAsync();
            string code = (int)resp.StatusCode == 426 ? "client_upgrade_required" : "internal_error";
            string msg = raw;
            bool hasServerCode = false;

            try
            {
                ApiErrorResponse? parsed = JsonSerializer.Deserialize<ApiErrorResponse>(raw, JsonOptions);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.ErrorCode))
                {
                    code = parsed.ErrorCode;
                    hasServerCode = true;
                    msg = string.IsNullOrWhiteSpace(parsed.Message) ? code : parsed.Message;
                }
            }
            catch
            {
                // Keep HTTP status fallback when response is not JSON.
            }

            if ((int)resp.StatusCode == 426 || string.Equals(code, "client_upgrade_required", StringComparison.Ordinal))
            {
                UpgradeRequired?.Invoke(this, msg);
            }
            else if (resp.StatusCode == HttpStatusCode.Unauthorized &&
                (string.Equals(code, "session_expired", StringComparison.Ordinal) ||
                 string.Equals(code, "session_revoked", StringComparison.Ordinal)))
            {
                SessionContext? session = Volatile.Read(ref _session);
                if (session != null && req.Headers.Authorization?.Parameter == session.Token &&
                    ReferenceEquals(Interlocked.CompareExchange(ref _session, null, session), session))
                {
                    SessionInvalidated?.Invoke(this, code);
                }
            }

            if (resp.StatusCode == HttpStatusCode.Conflict && code == "deployment_mismatch" &&
                req.RequestUri is Uri requestUri)
            {
                MarkDeploymentMismatch(requestUri);
            }
            else if (resp.StatusCode == HttpStatusCode.Forbidden &&
                     string.Equals(code, "network_zone_forbidden", StringComparison.Ordinal))
            {
                SessionContext? session = Volatile.Read(ref _session);
                if (session is not null && req.Headers.Authorization?.Parameter == session.Token)
                {
                    lock (_recoveryLock)
                    {
                        if (ReferenceEquals(session, Volatile.Read(ref _session)))
                        {
                            PinnedRoute? pinned = Volatile.Read(ref _pinnedRoute);
                            bool rejectedPin = pinned is not null && ReferenceEquals(pinned.Session, session) &&
                                req.RequestUri is Uri uri && RouteSelector.SameOrigin(pinned.Endpoint.Origin, uri);
                            if (rejectedPin || !ReferenceEquals(session, Volatile.Read(ref _sessionRequiringVerifiedRoute)))
                            {
                                _recentRejectedOrigin = req.RequestUri;
                                Volatile.Write(ref _sessionRequiringVerifiedRoute, session);
                            }
                            if (rejectedPin)
                            {
                                Interlocked.CompareExchange(ref _pinnedRoute, null, pinned);
                            }
                        }
                    }
                }
                NetworkZoneRejected?.Invoke(this, msg);
            }

            throw new ApiException(resp.StatusCode, code, msg, hasServerCode);
        }

        private static string BuildOrderQueryString(OrderListQuery q)
        {
            var pairs = new List<string>();
            if (q.Limit.HasValue)
            {
                pairs.Add("limit=" + q.Limit.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(q.Cursor))
            {
                pairs.Add("cursor=" + Uri.EscapeDataString(q.Cursor!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Scope))
            {
                pairs.Add("scope=" + Uri.EscapeDataString(q.Scope!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Month))
            {
                pairs.Add("month=" + Uri.EscapeDataString(q.Month!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Status))
            {
                pairs.Add("status=" + Uri.EscapeDataString(q.Status!.Trim()));
            }
            if (q.PrinterId.HasValue)
            {
                pairs.Add("printer_id=" + q.PrinterId.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (!string.IsNullOrWhiteSpace(q.Assignee))
            {
                pairs.Add("assignee=" + Uri.EscapeDataString(q.Assignee!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Performer))
            {
                pairs.Add("performer=" + Uri.EscapeDataString(q.Performer!.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(q.Q))
            {
                pairs.Add("q=" + Uri.EscapeDataString(q.Q!.Trim()));
            }
            if (q.AlertAfterEventId.HasValue)
            {
                pairs.Add("alert_after_event_id=" + q.AlertAfterEventId.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (q.AlertThroughEventId.HasValue)
            {
                pairs.Add("alert_through_event_id=" + q.AlertThroughEventId.Value.ToString(CultureInfo.InvariantCulture));
            }

            return pairs.Count == 0 ? string.Empty : "?" + string.Join("&", pairs);
        }

        private async Task<ThumbnailFetchResponse> SendThumbnailRequestAsync(
            string relativeUrl,
            string? ifNoneMatch,
            CancellationToken ct)
        {
            using HttpRequestMessage req = await PrepareAuthorizedRequestAsync(HttpMethod.Get, relativeUrl, null, false, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ifNoneMatch))
            {
                req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch!.Trim());
            }

            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int? retryAfterSeconds = TryParseRetryAfterSeconds(resp);

            if (resp.StatusCode == HttpStatusCode.OK)
            {
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                string? etag = resp.Headers.ETag?.Tag;
                return ThumbnailFetchResponse.Ok(bytes, etag);
            }
            if (resp.StatusCode == HttpStatusCode.NotModified)
            {
                return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.NotModified, retryAfterSeconds);
            }
            if (resp.StatusCode == HttpStatusCode.Accepted)
            {
                return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Pending, retryAfterSeconds);
            }
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Missing, retryAfterSeconds);
            }
            if (resp.StatusCode == HttpStatusCode.Forbidden)
            {
                return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Forbidden, retryAfterSeconds);
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized || (int)resp.StatusCode == 426)
            {
                await ThrowMappedExceptionAsync(req, resp, ct).ConfigureAwait(false);
            }

            string raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            string errorCode = TryExtractErrorCode(raw);

            if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                if (string.Equals(errorCode, "deployment_mismatch", StringComparison.Ordinal))
                {
                    if (req.RequestUri is Uri requestUri)
                    {
                        MarkDeploymentMismatch(requestUri);
                    }
                    throw new ApiException(resp.StatusCode, errorCode, raw);
                }
                if (string.Equals(errorCode, "thumbnail_key_changed", StringComparison.Ordinal))
                {
                    return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.KeyChanged, retryAfterSeconds, errorCode);
                }
                return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Error, retryAfterSeconds, errorCode);
            }

            if ((int)resp.StatusCode == 422)
            {
                if (string.Equals(errorCode, "thumbnail_unsupported_format", StringComparison.Ordinal))
                {
                    return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.UnsupportedFormat, retryAfterSeconds, errorCode);
                }
                if (string.Equals(errorCode, "thumbnail_decode_failed", StringComparison.Ordinal))
                {
                    return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.DecodeFailed, retryAfterSeconds, errorCode);
                }
                return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Error, retryAfterSeconds, errorCode);
            }

            if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                if (string.Equals(errorCode, "thumbnail_queue_full", StringComparison.Ordinal))
                {
                    return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.QueueFull, retryAfterSeconds, errorCode);
                }
                if (string.Equals(errorCode, "thumbnail_unavailable", StringComparison.Ordinal))
                {
                    return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Unavailable, retryAfterSeconds, errorCode);
                }
                return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Error, retryAfterSeconds, errorCode);
            }

            return ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Error, retryAfterSeconds, errorCode);
        }

        private static int? TryParseRetryAfterSeconds(HttpResponseMessage resp)
        {
            if (resp.Headers.RetryAfter?.Delta is TimeSpan delta)
            {
                return Math.Max(0, (int)Math.Ceiling(delta.TotalSeconds));
            }
            if (resp.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values))
            {
                foreach (string v in values)
                {
                    if (int.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs) && secs >= 0)
                    {
                        return secs;
                    }
                }
            }
            return null;
        }

        private string TryExtractErrorCode(string raw)
        {
            try
            {
                ApiErrorResponse? parsed = JsonSerializer.Deserialize<ApiErrorResponse>(raw, JsonOptions);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.ErrorCode))
                {
                    return parsed.ErrorCode;
                }
            }
            catch
            {
                // Ignore non-JSON error body.
            }
            return "internal_error";
        }
    }

    public enum ThumbnailFetchStatus
    {
        Ok = 0,
        NotModified = 1,
        Pending = 2,
        Missing = 3,
        KeyChanged = 4,
        UnsupportedFormat = 5,
        DecodeFailed = 6,
        QueueFull = 7,
        Unavailable = 8,
        Forbidden = 9,
        Error = 10,
    }

    public sealed class ThumbnailFetchResponse
    {
        private ThumbnailFetchResponse(
            ThumbnailFetchStatus status,
            byte[] bytes,
            string? etag,
            int? retryAfterSeconds,
            string? errorCode)
        {
            Status = status;
            Bytes = bytes;
            ETag = etag;
            RetryAfterSeconds = retryAfterSeconds;
            ErrorCode = errorCode;
        }

        public ThumbnailFetchStatus Status { get; }
        public byte[] Bytes { get; }
        public string? ETag { get; }
        public int? RetryAfterSeconds { get; }
        public string? ErrorCode { get; }

        public static ThumbnailFetchResponse Ok(byte[] bytes, string? etag)
            => new(ThumbnailFetchStatus.Ok, bytes, etag, null, null);

        public static ThumbnailFetchResponse Simple(
            ThumbnailFetchStatus status,
            int? retryAfterSeconds = null,
            string? errorCode = null)
            => new(status, Array.Empty<byte>(), null, retryAfterSeconds, errorCode);
    }
}
