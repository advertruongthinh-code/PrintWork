using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Services
{
    /// <summary>Production bridge backend: calls the Core services App.xaml.cs owns, no state of its own besides the update view.</summary>
    internal sealed class CoreBridgeBackend : IBridgeBackend
    {
        private readonly ApiClient _api;
        private readonly LocalConfigStore _store;
        private readonly UpdateService _updates;
        private readonly Func<RememberedSession?> _currentSession;
        private readonly Action _exitForInstaller;
        private readonly Func<IEnumerable<string>> _policyShareRoots;
        private readonly object _routesLock = new();
        private readonly object _updateLock = new();
        private UpdateStatusView _update;
        private ReleaseManifestResponse? _manifest;
        private bool _startWanted;
        private bool _checking; // the state does not tell: a lock that arrives during a check makes it "required"
        private string? _checkRoute; // of the check under way; null when Core picks
        private string? _nextRoute; // chosen while a check of another route was under way

        public CoreBridgeBackend(ApiClient api, LocalConfigStore store, UpdateService updates,
            Func<RememberedSession?> currentSession, Action exitForInstaller, Func<IEnumerable<string>>? policyShareRoots = null, OfficeBridge? office = null)
        {
            _api = api;
            _store = store;
            _updates = updates;
            _currentSession = currentSession;
            _exitForInstaller = exitForInstaller;
            _policyShareRoots = policyShareRoots ?? (() => LocalSmbProbe.ApprovedShareRoots(api.Routes.Endpoints));
            Office = office;
            _update = new UpdateStatusView { CurrentVersion = api.ClientVersion, CanExit = true };
            // Before any window reacts: nothing may use an operator's queue file behind the 426 gate.
            updates.MandatoryUpdateRequired += (_, _) => Office?.CloseWorkshop();
            updates.MandatoryUpdateRequired += (_, _) => SetState(v =>
            {
                if (v.State is "idle" or "checking" or "up_to_date" or "optional_available" or "manifest_error")
                {
                    v.State = "required";
                    v.ErrorKey = null; // of an earlier check, not of this lock
                }
            });
            // server.hello soft signal: only a reminder, it brings no manifest.
            updates.UpdateAvailable += (_, version) => SetState(v =>
            {
                if (v.State is "idle" or "up_to_date" or "manifest_error" or "optional_available")
                {
                    v.State = "optional_available";
                    v.LatestVersion = version;
                    v.ErrorKey = null;
                }
            });
        }

        public OfficeBridge? Office { get; }

        public event Action<UpdateStatusView>? UpdateStatusChanged;

        /// <summary>Raised after a Web login succeeded; Lat 1 hands the session to the WPF shell.</summary>
        public event Action<RememberedSession, bool>? Authenticated;

        public event Action? LogoutRequested;

        public event Action? ExitRequested;

        /// <summary>UpdateService holds the process-lifetime 426 / below-minimum lock for both UIs.</summary>
        public bool IsUpdateRequired => _updates.IsMandatoryLocked;

        public string RoutesRevision => ComputeRevision(_store.LoadUserEndpoints());

        public async Task<RoutesView> GetRoutesAsync(CancellationToken ct)
        {
            ActiveEndpointState state = await _api.RefreshListedRoutesAsync(null, ct);
            List<UserEndpointEntry> user = _store.LoadUserEndpoints();
            var view = new RoutesView { Revision = ComputeRevision(user) };
            foreach (TrustedEndpoint endpoint in _api.Routes.Endpoints)
            {
                EndpointProbeResult? probe = state.Probes.FirstOrDefault(p => p.Endpoint.Id == endpoint.Id);
                string status = StatusOf(endpoint, probe);
                view.Routes.Add(new RouteView
                {
                    EndpointId = endpoint.Id,
                    Label = RouteName(endpoint.Id, endpoint.Label, endpoint.Origin),
                    Origin = endpoint.Origin.GetLeftPart(UriPartial.Authority),
                    Locked = user.All(u => u.Id != endpoint.Id),
                    // Out of the office login list while nothing answers there. One still to be confirmed shows, or a new PC could never confirm it.
                    Hidden = endpoint.Id == "lan-workshop" && status == RouteStatus.Offline,
                    Status = status,
                    LatencyMs = status == RouteStatus.Online ? probe?.RoundtripMs : null,
                    Reason = status == RouteStatus.Offline && _api.HasUntrustedPublicRoot(endpoint) ? "public_root" : null,
                    ExpectedDeploymentId = status == RouteStatus.DeploymentMismatch ? endpoint.ExpectedDeploymentId.ToString("D") : null,
                    ObservedDeploymentId = probe?.ObservedDeploymentId is Guid id && id != Guid.Empty ? id.ToString("D") : null,
                    Certificate = ToView(_api.GetLanCertificateMismatch(endpoint)),
                });
            }
            return view;
        }

        /// <summary>The page shows the address next to the name, so a stored name that ends in "(address)" goes out without it.</summary>
        internal static string RouteName(string id, string label, Uri origin)
        {
            string name = LoginViewModel.LocalizeEndpointLabel(id, label, DesktopLocalizationProvider.Instance);
            string tail = " (" + origin.Host + ")";
            return name.EndsWith(tail, StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - tail.Length) : name;
        }

        public Task<RoutesView> PutRoutesAsync(string expectedRevision, IReadOnlyList<RouteEdit> routes, CancellationToken ct)
        {
            lock (_routesLock)
            {
                List<UserEndpointEntry> current = _store.LoadUserEndpoints();
                if (!string.Equals(ComputeRevision(current), expectedRevision, StringComparison.Ordinal))
                {
                    throw new BridgeException(409, "stale_routes");
                }
                if (routes.Count == 0 || routes.Count > LocalConfigStore.MaxUserEndpoints)
                {
                    throw new BridgeException(400, "validation_failed");
                }
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var next = new List<UserEndpointEntry>();
                foreach (RouteEdit edit in routes)
                {
                    bool managed = current.All(u => u.Id != edit.EndpointId) && _api.Routes.Endpoints.Any(e => e.Id == edit.EndpointId);
                    if (edit.EndpointId.Length == 0 || edit.Label.Trim().Length == 0 || managed || !ids.Add(edit.EndpointId) ||
                        !LocalConfigStore.TryNormalizeEndpointOrigin(edit.Origin, out string origin) ||
                        !origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !origins.Add(origin))
                    {
                        throw new BridgeException(400, "validation_failed");
                    }
                    UserEndpointEntry? old = current.FirstOrDefault(u => u.Id == edit.EndpointId);
                    bool sameOrigin = old is not null &&
                        LocalConfigStore.TryNormalizeEndpointOrigin(old.BaseUrl, out string oldOrigin) &&
                        string.Equals(oldOrigin, origin, StringComparison.OrdinalIgnoreCase);
                    string label = edit.Label.Trim();
                    if (old is not null && label == RouteName(old.Id, old.Label, new Uri(old.BaseUrl)))
                    {
                        label = old.Label; // the page sent back the displayed name: not a rename
                    }
                    next.Add(new UserEndpointEntry
                    {
                        Id = edit.EndpointId,
                        Label = label,
                        BaseUrl = origin,
                        Kind = sameOrigin ? old!.Kind : (LocalConfigStore.IsPrivateOrLocalHost(new Uri(origin).Host) ? "lan" : "tunnel"),
                        IsDefault = sameOrigin && old!.IsDefault,
                        // Scheme, host or port changed: the deployment link is dropped and must be confirmed again.
                        ExpectedDeploymentId = sameOrigin ? old!.ExpectedDeploymentId : null,
                    });
                }
                _store.SaveUserEndpoints(next);
                if (!string.Equals(ComputeRevision(_store.LoadUserEndpoints()), ComputeRevision(next), StringComparison.Ordinal))
                {
                    throw new BridgeException(409, "stale_routes");
                }
                _api.ReloadConfiguredEndpoints();
            }
            return GetRoutesAsync(ct);
        }

        public async Task<ProbeOutcome> ProbeAsync(string endpointId, CancellationToken ct)
        {
            if (_api.Routes.Endpoints.All(e => e.Id != endpointId))
            {
                throw new BridgeException(404, "not_found");
            }
            ClientConfig cfg = _store.LoadConfig();
            cfg.SelectedEndpointId = endpointId;
            _store.SaveConfig(cfg);
            ActiveEndpointState state = await _api.RefreshListedRoutesAsync(endpointId, ct);
            TrustedEndpoint endpoint = Find(endpointId);
            EndpointProbeResult? probe = state.Probes.FirstOrDefault(p => p.Endpoint.Id == endpointId);
            string status = StatusOf(endpoint, probe);
            return new ProbeOutcome
            {
                Status = status == RouteStatus.Online ? "ready" : status,
                Origin = endpoint.Origin.GetLeftPart(UriPartial.Authority),
                Certificate = ToView(_api.GetPendingLanCertificateDetails(endpoint) ?? _api.GetLanCertificateMismatch(endpoint)),
                DeploymentId = probe?.ObservedDeploymentId,
            };
        }

        public bool ConfirmLanCertificate(string endpointId, string fingerprint) =>
            _api.ConfirmLanCertificate(Find(endpointId), fingerprint);

        public bool ConfirmDeployment(string endpointId, Guid deploymentId)
        {
            EndpointProbeResult? offer = _api.Routes.State.Probes.FirstOrDefault(
                p => p.Endpoint.Id == endpointId && p.ObservedDeploymentId == deploymentId);
            return offer is not null && _api.ConfirmDeployment(offer) is not null;
        }

        public async Task<AuthResult> LoginAsync(string endpointId, string username, string password, bool remember, CancellationToken ct)
        {
            TrustedEndpoint endpoint = Find(endpointId);
            if (endpoint.ExpectedDeploymentId == Guid.Empty)
            {
                throw new BridgeException(409, "stale_offer");
            }
            LoginResponse resp;
            try
            {
                resp = await _api.LoginAsync(username, password, ct, endpoint);
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 426)
            {
                _updates.MarkUpgradeRequired();
                throw;
            }
            var session = new RememberedSession
            {
                Session = new PersistedSession { Token = resp.Token, ExpiresAt = resp.ExpiresAt, Actor = resp.Actor },
                SessionId = resp.SessionId,
                DeploymentId = resp.DeploymentId,
                CanonicalUsername = resp.Actor.Username,
                ConfirmedCustomOrigin = _api.ConfirmedSessionOrigin,
            };
            Authenticated?.Invoke(session, remember);
            _ = CheckForUpdateAsync(CancellationToken.None, endpointId);
            return ToAuth(resp.Actor, resp.DeploymentId);
        }

        /// <summary>App restores the DPAPI session at startup for both UIs; resume reports that shared session.</summary>
        public Task<AuthResult?> ResumeAsync(CancellationToken ct)
        {
            RememberedSession? s = _currentSession();
            return Task.FromResult(s is null ? null : ToAuth(s.Session.Actor, s.DeploymentId));
        }

        public Task LogoutAsync(CancellationToken ct)
        {
            LogoutRequested?.Invoke();
            return Task.CompletedTask;
        }

        public async Task<AuthResult?> GetMeAsync(CancellationToken ct)
        {
            if (_api.BearerToken is null || _api.CurrentDeploymentId is not Guid deployment)
            {
                return null;
            }
            MeResponse me = await _api.GetMeAsync(ct);
            return ToAuth(new ActorInfo { Username = me.Username, DisplayName = me.DisplayName, RoleCode = me.RoleCode }, deployment);
        }

        public SettingsView GetSettings()
        {
            ClientConfig cfg = _store.LoadConfig();
            return new SettingsView
            {
                WorkshopUncRoot = cfg.WorkshopUncRoot,
                OfficeDropzoneUncRoot = cfg.OfficeDropzoneUncRoot,
                OfficeSanxuatUncRoot = cfg.OfficeSanXuatUncRoot,
                ThemeMode = _store.LoadUiPreferences().ThemeMode.ToString().ToLowerInvariant(),
            };
        }

        public SettingsView PutSettings(SettingsView settings)
        {
            ThemeMode theme = settings.ThemeMode switch
            {
                "light" => ThemeMode.Light,
                "dark" => ThemeMode.Dark,
                "auto" => ThemeMode.Auto,
                _ => throw new BridgeException(400, "validation_failed"),
            };
            ClientConfig cfg = _store.LoadConfig();
            // Roots stay on the NAS hosts: built-in defaults, LAN route hosts, the approved GPO shares and the hosts already configured.
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "10.0.0.10", "192.168.1.10" };
            hosts.UnionWith(_api.Routes.Endpoints.Where(e => e.IsLanRoute).Select(e => e.Origin.DnsSafeHost));
            hosts.UnionWith(new[] { cfg.WorkshopUncRoot, cfg.OfficeDropzoneUncRoot, cfg.OfficeSanXuatUncRoot }.Concat(_policyShareRoots())
                .Select(root => (root ?? string.Empty).Trim().Split('\\')).Where(f => f.Length > 2).Select(f => f[2]));
            if (!IsUncRoot(settings.WorkshopUncRoot, hosts) || !IsUncRoot(settings.OfficeDropzoneUncRoot, hosts) ||
                !IsUncRoot(settings.OfficeSanxuatUncRoot, hosts))
            {
                throw new BridgeException(400, "validation_failed");
            }
            cfg.WorkshopUncRoot = settings.WorkshopUncRoot.Trim();
            cfg.OfficeDropzoneUncRoot = settings.OfficeDropzoneUncRoot.Trim();
            cfg.OfficeSanXuatUncRoot = settings.OfficeSanxuatUncRoot.Trim();
            _store.SaveConfig(cfg);
            Office?.WorkshopRootChanged();
            UiPreferences prefs = _store.LoadUiPreferences();
            prefs.ThemeMode = theme;
            _store.SaveUiPreferences(prefs);
            return GetSettings();
        }

        public UpdateStatusView GetUpdateStatus()
        {
            lock (_updateLock)
            {
                return Copy(_update);
            }
        }

        public async Task<UpdateStatusView> CheckForUpdateAsync(CancellationToken ct, string? endpointId = null)
        {
            bool locked = _updates.IsMandatoryLocked;
            ReleaseManifestResponse? start = null;
            lock (_updateLock)
            {
                if (_checking || _update.State is "preparing" or "ready_to_handoff" or "handing_off")
                {
                    if (_checking)
                    {
                        _update.State = "checking";
                    }
                    if (endpointId is not null)
                    {
                        _nextRoute = endpointId == _checkRoute ? null : endpointId;
                    }
                    return Copy(_update);
                }
                _checking = true;
                _update.State = "checking";
                _checkRoute = endpointId;
                _nextRoute = null;
            }
            PublishUpdate();
            for (; ; )
            {
                UpdateEvaluationResult result;
                try
                {
                    result = await _updates.CheckForUpdatesAsync(ct, endpointId is null ? null : Find(endpointId));
                }
                catch (Exception ex)
                {
                    _store.LogWarning($"Web update check failed: {ex.GetType().Name}");
                    result = new UpdateEvaluationResult { Status = UpdateEvaluationStatus.ManifestUnavailable, CurrentVersion = _api.ClientVersion };
                }
                lock (_updateLock)
                {
                    if (_nextRoute is not null && _updates.IsMandatoryLocked == locked)
                    {
                        endpointId = _checkRoute = _nextRoute;
                        _nextRoute = null;
                        continue;
                    }
                    _manifest = result.Manifest ?? _manifest;
                    // A later manifest error never lifts a 426 or below-minimum lock.
                    _update.State = _updates.IsMandatoryLocked ? "required" : result.Status switch
                    {
                        UpdateEvaluationStatus.UpToDate => "up_to_date",
                        UpdateEvaluationStatus.SoftUpdateAvailable => "optional_available",
                        _ => "manifest_error",
                    };
                    _update.LatestVersion = _manifest?.LatestVersion;
                    _update.MinSupportedVersion = _manifest?.MinSupportedVersion;
                    _update.ErrorKey = result.Status == UpdateEvaluationStatus.UpToDate && locked ? LocalizationKeys.UpdateDowngradeBlocked // another server set the lock
                        : result.Status != UpdateEvaluationStatus.ManifestUnavailable ? null
                        : result.TimedOut ? LocalizationKeys.UpdateTimeout : "Err_manifest_unavailable";
                    _update.CanRetry = _update.State is "required" or "optional_available";
                    // A lock that this check brought opens the gate, and only a click there starts the update.
                    if (_startWanted && _updates.IsMandatoryLocked == locked &&
                        result.Status is UpdateEvaluationStatus.SoftUpdateAvailable or UpdateEvaluationStatus.MandatoryUpdateRequired)
                    {
                        start = result.Manifest;
                        _update.State = "preparing";
                        _update.ProgressPercent = 0;
                        _update.CanRetry = false;
                    }
                    _startWanted = false;
                    _checking = false;
                }
                break;
            }
            PublishUpdate();
            if (start is not null)
            {
                _ = RunUpdateAsync(start);
            }
            return GetUpdateStatus();
        }

        /// <summary>Reads the manifest first: a reminder of the server brings none, and an earlier one may be out of date.</summary>
        public UpdateStatusView StartUpdate(string? endpointId = null)
        {
            lock (_updateLock)
            {
                if (_update.State is "preparing" or "ready_to_handoff" or "handing_off")
                {
                    return Copy(_update);
                }
                _startWanted = true; // a check already under way takes it along
            }
            _ = CheckForUpdateAsync(CancellationToken.None, endpointId);
            return GetUpdateStatus();
        }

        public void RequestExit() => ExitRequested?.Invoke();

        private async Task RunUpdateAsync(ReleaseManifestResponse manifest)
        {
            int lastPercent = -1;
            var progress = new Progress<double>(ratio =>
            {
                int percent = (int)Math.Round(ratio * 100.0);
                if (percent == lastPercent)
                {
                    return;
                }
                lastPercent = percent;
                lock (_updateLock)
                {
                    _update.ProgressPercent = percent;
                }
                PublishUpdate();
            });
            (bool ok, string? errorKey) result;
            try
            {
                result = await PortableUpdateHandoff.StartAsync(_updates, _store, manifest, _exitForInstaller, progress, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _store.LogWarning($"Web update start failed: {ex.GetType().Name}");
                result = (false, null);
            }
            lock (_updateLock)
            {
                _update.State = result.ok ? "handing_off" : "failed";
                _update.ErrorKey = result.ok ? null : result.errorKey ?? LocalizationKeys.UpdateIntegrityFailed;
                _update.CanRetry = !result.ok;
            }
            PublishUpdate();
        }

        private void PublishUpdate() => UpdateStatusChanged?.Invoke(GetUpdateStatus());

        private void SetState(Action<UpdateStatusView> change)
        {
            lock (_updateLock)
            {
                change(_update);
            }
            PublishUpdate();
        }

        private TrustedEndpoint Find(string endpointId) =>
            _api.Routes.Endpoints.FirstOrDefault(e => e.Id == endpointId) ?? throw new BridgeException(404, "not_found");

        private string StatusOf(TrustedEndpoint endpoint, EndpointProbeResult? probe)
        {
            if (_api.GetLanCertificateMismatch(endpoint) is not null)
            {
                return RouteStatus.LanCertMismatch;
            }
            if (_api.GetPendingLanCertificate(endpoint) is not null)
            {
                return RouteStatus.PendingLanCert;
            }
            if (endpoint.ExpectedDeploymentId == Guid.Empty)
            {
                return probe?.ObservedDeploymentId is Guid id && id != Guid.Empty ? RouteStatus.PendingDeploymentConfirm : RouteStatus.Offline;
            }
            if (probe?.RoundtripMs is null)
            {
                return RouteStatus.Offline;
            }
            return probe.DeploymentMatches ? RouteStatus.Online : RouteStatus.DeploymentMismatch;
        }

        private static CertificateView? ToView(ObservedLanCertificate? cert) => cert is null ? null : new CertificateView
        {
            Subject = cert.Subject,
            Issuer = cert.Issuer,
            NotBefore = cert.NotBeforeUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            NotAfter = cert.NotAfterUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            Fingerprint = cert.CertSha256,
            PreviousFingerprint = cert.PinnedSha256,
        };

        private static AuthResult ToAuth(ActorInfo actor, Guid deployment) => new()
        {
            User = new BridgeUser { Username = actor.Username, DisplayName = actor.DisplayName, Role = actor.RoleCode },
            DeploymentId = deployment.ToString("D"),
        };

        /// <summary>\\host\share[\dir...] on an allowed host; WebDAV forms (@SSL, @port, DavWWWRoot) and dot segments are refused.</summary>
        internal static bool IsUncRoot(string value, ISet<string> allowedHosts)
        {
            string[] fields = value.Trim().TrimEnd('\\').Split('\\');
            return fields.Length >= 4 && fields[0].Length == 0 && fields[1].Length == 0 && allowedHosts.Contains(fields[2]) &&
                fields.Skip(2).All(f => f.Length != 0 && f != "." && f != ".." && f.IndexOfAny(new[] { '@', ':', '/' }) < 0 &&
                    !string.Equals(f, "DavWWWRoot", StringComparison.OrdinalIgnoreCase));
        }

        private static string ComputeRevision(IEnumerable<UserEndpointEntry> entries)
        {
            var sb = new StringBuilder();
            foreach (UserEndpointEntry e in entries)
            {
                sb.Append(e.Id).Append('\n').Append(e.Label).Append('\n').Append(e.BaseUrl).Append('\n')
                    .Append(e.ExpectedDeploymentId?.ToString("D") ?? string.Empty).Append('\n');
            }
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
            var hex = new StringBuilder(32);
            for (int i = 0; i < 16; i++)
            {
                hex.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return hex.ToString();
        }

        private static UpdateStatusView Copy(UpdateStatusView v) => new()
        {
            State = v.State,
            CurrentVersion = v.CurrentVersion,
            LatestVersion = v.LatestVersion,
            MinSupportedVersion = v.MinSupportedVersion,
            ProgressPercent = v.ProgressPercent,
            ErrorKey = v.ErrorKey,
            CanRetry = v.CanRetry,
            CanExit = v.CanExit,
        };
    }
}
