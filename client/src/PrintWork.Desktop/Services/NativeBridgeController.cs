using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    internal sealed class BridgeException : Exception
    {
        public BridgeException(int status, string code)
            : base(code)
        {
            Status = status;
            Code = code;
        }

        public int Status { get; }
        public string Code { get; }
    }

    internal static class RouteStatus
    {
        public const string Online = "online";
        public const string PendingLanCert = "pending_lan_cert";
        public const string LanCertMismatch = "lan_cert_mismatch";
        public const string PendingDeploymentConfirm = "pending_deployment_confirm";
        public const string DeploymentMismatch = "deployment_mismatch";
        public const string Offline = "offline";
    }

    internal sealed class RouteView
    {
        public string EndpointId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Origin { get; set; } = string.Empty;
        public bool Locked { get; set; }
        public bool Hidden { get; set; }
        public string Status { get; set; } = RouteStatus.Offline;
        public long? LatencyMs { get; set; }
        /// <summary>Why an offline route is offline: "public_root" when Windows cannot verify who issued its certificate, else null.</summary>
        public string? Reason { get; set; }
        /// <summary>Only with deployment_mismatch.</summary>
        public string? ExpectedDeploymentId { get; set; }
        public string? ObservedDeploymentId { get; set; }
        /// <summary>Only with lan_cert_mismatch.</summary>
        public CertificateView? Certificate { get; set; }
    }

    internal sealed class CertificateView
    {
        public string Subject { get; set; } = string.Empty;
        public string Issuer { get; set; } = string.Empty;
        /// <summary>UTC, yyyy-MM-ddTHH:mm:ssZ.</summary>
        public string NotBefore { get; set; } = string.Empty;
        public string NotAfter { get; set; } = string.Empty;
        public string Fingerprint { get; set; } = string.Empty;
        public string? PreviousFingerprint { get; set; }
    }

    internal sealed class RoutesView
    {
        public string Revision { get; set; } = string.Empty;
        public List<RouteView> Routes { get; set; } = new();
    }

    internal sealed class RouteEdit
    {
        public string EndpointId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Origin { get; set; } = string.Empty;
    }

    internal sealed class ProbeOutcome
    {
        /// <summary>"ready" or one of the RouteStatus values other than online.</summary>
        public string Status { get; set; } = RouteStatus.Offline;
        public string Origin { get; set; } = string.Empty;
        public CertificateView? Certificate { get; set; }
        public Guid? DeploymentId { get; set; }
    }

    internal sealed class BridgeUser
    {
        public string Username { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
    }

    internal sealed class AuthResult
    {
        public string Status { get; set; } = "authenticated";
        public BridgeUser User { get; set; } = new();
        public string DeploymentId { get; set; } = string.Empty;
    }

    internal sealed class SettingsView
    {
        public string WorkshopUncRoot { get; set; } = string.Empty;
        public string OfficeDropzoneUncRoot { get; set; } = string.Empty;
        public string OfficeSanxuatUncRoot { get; set; } = string.Empty;
        /// <summary>light, dark or auto.</summary>
        public string ThemeMode { get; set; } = "light";
    }

    internal sealed class UpdateStatusView
    {
        /// <summary>idle, checking, up_to_date, optional_available, required, manifest_error, preparing, ready_to_handoff, handing_off, failed.</summary>
        public string State { get; set; } = "idle";
        public string CurrentVersion { get; set; } = string.Empty;
        public string? LatestVersion { get; set; }
        public string? MinSupportedVersion { get; set; }
        public int? ProgressPercent { get; set; }
        public string? ErrorKey { get; set; }
        public bool CanRetry { get; set; }
        public bool CanExit { get; set; }
    }

    /// <summary>What the bridge needs from the native side: Core services in production, QaMockBackend under --qa --mock.</summary>
    internal interface IBridgeBackend
    {
        string RoutesRevision { get; }
        bool IsUpdateRequired { get; }
        /// <summary>Lat 2 Office routes and events; null when this backend has none.</summary>
        OfficeBridge? Office { get; }
        event Action<UpdateStatusView>? UpdateStatusChanged;
        Task<RoutesView> GetRoutesAsync(CancellationToken ct);
        Task<RoutesView> PutRoutesAsync(string expectedRevision, IReadOnlyList<RouteEdit> routes, CancellationToken ct);
        Task<ProbeOutcome> ProbeAsync(string endpointId, CancellationToken ct);
        bool ConfirmLanCertificate(string endpointId, string fingerprint);
        bool ConfirmDeployment(string endpointId, Guid deploymentId);
        Task<AuthResult> LoginAsync(string endpointId, string username, string password, bool remember, CancellationToken ct);
        Task<AuthResult?> ResumeAsync(CancellationToken ct);
        Task LogoutAsync(CancellationToken ct);
        Task<AuthResult?> GetMeAsync(CancellationToken ct);
        SettingsView GetSettings();
        SettingsView PutSettings(SettingsView settings);
        UpdateStatusView GetUpdateStatus();
        /// <summary>endpointId: the route chosen in the login window, the only one to ask; null leaves the choice to Core.</summary>
        Task<UpdateStatusView> CheckForUpdateAsync(CancellationToken ct, string? endpointId = null);
        UpdateStatusView StartUpdate(string? endpointId = null);
        void RequestExit();
    }

    /// <summary>Thin HTTP/JSON adapter for /local/api; LocalWebHost has already run the section 1 checks.</summary>
    internal sealed class NativeBridgeController
    {
        public static readonly TimeSpan OfferLifetime = TimeSpan.FromSeconds(30);

        private static readonly HashSet<string> KnownPaths = new(StringComparer.Ordinal)
        {
            "/local/api/routes", "/local/api/auth/login", "/local/api/auth/resume", "/local/api/auth/logout",
            "/local/api/auth/me", "/local/api/settings", "/local/api/update/status", "/local/api/update/check",
            "/local/api/update/start", "/local/api/update/exit",
        };

        private readonly IBridgeBackend _backend;
        private readonly Func<string, string, bool> _isCurrentDocument;
        private readonly Func<DateTime> _utcNow;
        private readonly object _offersLock = new();
        private readonly Dictionary<string, Offer> _offers = new(StringComparer.Ordinal);

        public NativeBridgeController(IBridgeBackend backend, Func<string, string, bool> isCurrentDocument, Func<DateTime>? utcNow = null)
        {
            _backend = backend;
            _isCurrentDocument = isCurrentDocument;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public async Task<LocalResponse> HandleAsync(LocalRequest r, CancellationToken ct)
        {
            try
            {
                // HTTP 426 locks every business call; only the update view may talk to the host.
                if (_backend.IsUpdateRequired && !r.Path.StartsWith("/local/api/update/", StringComparison.Ordinal))
                {
                    return LocalResponse.Error(426, "client_upgrade_required");
                }
                switch (r.Method + " " + r.Path)
                {
                    case "GET /local/api/routes":
                        return LocalResponse.Json(200, await _backend.GetRoutesAsync(ct));
                    case "PUT /local/api/routes":
                        return await PutRoutesAsync(r, ct);
                    case "POST /local/api/auth/login":
                        return await LoginAsync(r, ct);
                    case "POST /local/api/auth/resume":
                        return AuthOrUnauthenticated(await _backend.ResumeAsync(ct));
                    case "POST /local/api/auth/logout":
                        DropOffers(r.WindowId);
                        await _backend.LogoutAsync(ct);
                        return LocalResponse.NoContent();
                    case "GET /local/api/auth/me":
                        return await _backend.GetMeAsync(ct) is AuthResult me
                            ? LocalResponse.Json(200, me)
                            : LocalResponse.Error(401, "session_expired");
                    case "GET /local/api/settings":
                        return LocalResponse.Json(200, _backend.GetSettings());
                    case "PUT /local/api/settings":
                        return LocalResponse.Json(200, _backend.PutSettings(ReadSettings(r.Body)));
                    case "GET /local/api/update/status":
                        return LocalResponse.Json(200, _backend.GetUpdateStatus());
                    case "POST /local/api/update/check":
                        return LocalResponse.Json(200, await _backend.CheckForUpdateAsync(ct, ChosenRoute(r)));
                    case "POST /local/api/update/start":
                        return LocalResponse.Json(202, _backend.StartUpdate(ChosenRoute(r)));
                    case "POST /local/api/update/exit":
                        _backend.RequestExit();
                        return LocalResponse.NoContent();
                    default:
                        if (_backend.Office is OfficeBridge office && await office.HandleAsync(r,
                            () => _isCurrentDocument(r.WindowId, r.DocumentId), ct) is LocalResponse handled)
                        {
                            return handled;
                        }
                        if (r.Method == "GET" && r.Path == "/local/api/qa/fixture" && _backend is QaMockBackend { FixtureSha256: string sha256 })
                        {
                            return LocalResponse.Json(200, new { sha256 });
                        }
                        return KnownPaths.Contains(r.Path)
                            ? LocalResponse.Error(405, "method_not_allowed")
                            : LocalResponse.Error(404, "not_found");
                }
            }
            catch (BridgeException ex)
            {
                return LocalResponse.Error(ex.Status, ex.Code);
            }
            catch (ApiException ex)
            {
                return LocalResponse.Error((int)ex.StatusCode, string.IsNullOrEmpty(ex.ErrorCode) ? "server_unavailable" : ex.ErrorCode);
            }
            catch (JsonException)
            {
                return LocalResponse.Error(400, "validation_failed");
            }
            catch (HttpRequestException)
            {
                return LocalResponse.Error(502, "server_unreachable");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                return LocalResponse.Error(502, "server_unreachable");
            }
        }

        private static LocalResponse AuthOrUnauthenticated(AuthResult? auth) =>
            auth is null
                ? LocalResponse.Json(200, new Dictionary<string, string> { ["status"] = "unauthenticated" })
                : LocalResponse.Json(200, auth);

        private async Task<LocalResponse> PutRoutesAsync(LocalRequest r, CancellationToken ct)
        {
            using JsonDocument doc = JsonDocument.Parse(r.Body);
            JsonElement root = RequireObject(doc.RootElement, "expected_revision", "routes");
            string revision = RequireString(root, "expected_revision");
            JsonElement list = root.GetProperty("routes");
            if (list.ValueKind != JsonValueKind.Array)
            {
                throw new BridgeException(400, "validation_failed");
            }
            var edits = new List<RouteEdit>();
            foreach (JsonElement item in list.EnumerateArray())
            {
                JsonElement route = RequireObject(item, "endpoint_id", "label", "origin");
                edits.Add(new RouteEdit
                {
                    EndpointId = RequireString(route, "endpoint_id"),
                    Label = RequireString(route, "label"),
                    Origin = RequireString(route, "origin"),
                });
            }
            RoutesView saved = await _backend.PutRoutesAsync(revision, edits, ct);
            lock (_offersLock)
            {
                // Route order or origin changed: every pending confirmation is stale.
                _offers.Clear();
            }
            return LocalResponse.Json(200, saved);
        }

        private async Task<LocalResponse> LoginAsync(LocalRequest r, CancellationToken ct)
        {
            using JsonDocument doc = JsonDocument.Parse(r.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("step", out JsonElement stepElement) || stepElement.ValueKind != JsonValueKind.String)
            {
                throw new BridgeException(400, "validation_failed");
            }
            string step = stepElement.GetString() ?? string.Empty;
            switch (step)
            {
                case "probe":
                {
                    JsonElement body = RequireObject(doc.RootElement, "step", "endpoint_id");
                    string endpointId = RequireString(body, "endpoint_id");
                    DropOffers(r.WindowId);
                    return await ProbeResponseAsync(r, endpointId, ct);
                }
                case "confirm_lan_cert":
                case "confirm_deployment":
                {
                    JsonElement body = RequireObject(doc.RootElement, "step", "endpoint_id", "offer_id", "accept");
                    string endpointId = RequireString(body, "endpoint_id");
                    bool accept = RequireBool(body, "accept");
                    Offer offer = TakeOffer(r, RequireString(body, "offer_id"), endpointId,
                        step == "confirm_lan_cert" ? OfferKind.LanCertificate : OfferKind.Deployment);
                    if (!accept)
                    {
                        return LocalResponse.Json(200, new Dictionary<string, string> { ["status"] = "cancelled" });
                    }
                    bool confirmed = offer.Kind == OfferKind.LanCertificate
                        ? _backend.ConfirmLanCertificate(endpointId, offer.Fingerprint ?? string.Empty)
                        : _backend.ConfirmDeployment(endpointId, offer.DeploymentId ?? Guid.Empty);
                    if (!confirmed)
                    {
                        throw new BridgeException(409, "stale_offer");
                    }
                    return await ProbeResponseAsync(r, endpointId, ct);
                }
                case "credentials":
                {
                    JsonElement body = RequireObject(doc.RootElement, "step", "endpoint_id", "offer_id", "username", "password", "remember");
                    string endpointId = RequireString(body, "endpoint_id");
                    string username = RequireString(body, "username").Trim();
                    string password = RequireString(body, "password");
                    bool remember = RequireBool(body, "remember");
                    TakeOffer(r, RequireString(body, "offer_id"), endpointId, OfferKind.Ready);
                    if (username.Length == 0 || password.Length == 0)
                    {
                        throw new BridgeException(400, "validation_failed");
                    }
                    return LocalResponse.Json(200, await _backend.LoginAsync(endpointId, username, password, remember, ct));
                }
                default:
                    throw new BridgeException(400, "validation_failed");
            }
        }

        private async Task<LocalResponse> ProbeResponseAsync(LocalRequest r, string endpointId, CancellationToken ct)
        {
            ProbeOutcome probe = await _backend.ProbeAsync(endpointId, ct);
            var payload = new Dictionary<string, object?> { ["status"] = probe.Status, ["origin"] = probe.Origin };
            OfferKind? kind = probe.Status switch
            {
                RouteStatus.PendingLanCert => OfferKind.LanCertificate,
                RouteStatus.PendingDeploymentConfirm => OfferKind.Deployment,
                "ready" => OfferKind.Ready,
                _ => null,
            };
            if (probe.Status is RouteStatus.PendingLanCert or RouteStatus.LanCertMismatch)
            {
                payload["certificate"] = probe.Certificate;
            }
            if (probe.Status == RouteStatus.PendingDeploymentConfirm)
            {
                payload["deployment_id"] = probe.DeploymentId?.ToString("D");
            }
            if (kind is OfferKind k)
            {
                var offer = new Offer(NewOfferId(), k, r.WindowId, r.DocumentId, endpointId,
                    _backend.RoutesRevision, probe.Certificate?.Fingerprint, probe.DeploymentId, _utcNow() + OfferLifetime);
                lock (_offersLock)
                {
                    _offers[offer.Id] = offer;
                }
                payload["offer_id"] = offer.Id;
                payload["expires_in_ms"] = (long)OfferLifetime.TotalMilliseconds;
            }
            return LocalResponse.Json(200, payload);
        }

        /// <summary>Single use: the offer is removed before any check, so a replay or a mismatch always restarts at probe.</summary>
        private Offer TakeOffer(LocalRequest r, string offerId, string endpointId, OfferKind kind)
        {
            Offer? offer;
            lock (_offersLock)
            {
                if (_offers.TryGetValue(offerId, out offer))
                {
                    _offers.Remove(offerId);
                }
            }
            if (offer is null || offer.Kind != kind || offer.ExpiresUtc < _utcNow() ||
                offer.WindowId != r.WindowId || offer.DocumentId != r.DocumentId ||
                !string.Equals(offer.EndpointId, endpointId, StringComparison.Ordinal) ||
                !string.Equals(offer.RoutesRevision, _backend.RoutesRevision, StringComparison.Ordinal) ||
                !_isCurrentDocument(offer.WindowId, offer.DocumentId))
            {
                DropOffers(r.WindowId);
                throw new BridgeException(409, "stale_offer");
            }
            return offer;
        }

        private void DropOffers(string windowId)
        {
            lock (_offersLock)
            {
                var stale = new List<string>();
                foreach (KeyValuePair<string, Offer> pair in _offers)
                {
                    if (pair.Value.WindowId == windowId)
                    {
                        stale.Add(pair.Key);
                    }
                }
                stale.ForEach(id => _offers.Remove(id));
            }
        }

        private static SettingsView ReadSettings(byte[] body)
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = RequireObject(doc.RootElement, "workshop_unc_root", "office_dropzone_unc_root", "office_sanxuat_unc_root", "theme_mode");
            return new SettingsView
            {
                WorkshopUncRoot = RequireString(root, "workshop_unc_root"),
                OfficeDropzoneUncRoot = RequireString(root, "office_dropzone_unc_root"),
                OfficeSanxuatUncRoot = RequireString(root, "office_sanxuat_unc_root"),
                ThemeMode = RequireString(root, "theme_mode"),
            };
        }

        /// <summary>The optional body of the update routes.</summary>
        private static string? ChosenRoute(LocalRequest r)
        {
            if (r.Body.Length == 0)
            {
                return null;
            }
            using JsonDocument doc = JsonDocument.Parse(r.Body);
            return RequireString(RequireObject(doc.RootElement, "endpoint_id"), "endpoint_id");
        }

        /// <summary>Exactly the listed fields: missing ones or fields from another step are a 400.</summary>
        private static JsonElement RequireObject(JsonElement element, params string[] fields)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new BridgeException(400, "validation_failed");
            }
            var allowed = new HashSet<string>(fields, StringComparer.Ordinal);
            int seen = 0;
            foreach (JsonProperty p in element.EnumerateObject())
            {
                if (!allowed.Contains(p.Name))
                {
                    throw new BridgeException(400, "validation_failed");
                }
                seen++;
            }
            if (seen != fields.Length)
            {
                throw new BridgeException(400, "validation_failed");
            }
            return element;
        }

        private static string RequireString(JsonElement element, string name) =>
            element.GetProperty(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? string.Empty
                : throw new BridgeException(400, "validation_failed");

        private static bool RequireBool(JsonElement element, string name) =>
            element.GetProperty(name).ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new BridgeException(400, "validation_failed"),
            };

        private static string NewOfferId()
        {
            byte[] bytes = new byte[16];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        private enum OfferKind
        {
            LanCertificate,
            Deployment,
            Ready,
        }

        private sealed class Offer
        {
            public Offer(string id, OfferKind kind, string windowId, string documentId, string endpointId,
                string routesRevision, string? fingerprint, Guid? deploymentId, DateTime expiresUtc)
            {
                Id = id;
                Kind = kind;
                WindowId = windowId;
                DocumentId = documentId;
                EndpointId = endpointId;
                RoutesRevision = routesRevision;
                Fingerprint = fingerprint;
                DeploymentId = deploymentId;
                ExpiresUtc = expiresUtc;
            }

            public string Id { get; }
            public OfferKind Kind { get; }
            public string WindowId { get; }
            public string DocumentId { get; }
            public string EndpointId { get; }
            public string RoutesRevision { get; }
            public string? Fingerprint { get; }
            public Guid? DeploymentId { get; }
            public DateTime ExpiresUtc { get; }
        }
    }
}
