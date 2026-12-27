using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Services
{
    /// <summary>
    /// Synthetic backend for --qa --mock only: no network, no NAS, no saved session. Lat 1 covers the login and
    /// settings flows (first-run LAN certificate and deployment confirmation on 10.0.0.10, remote route ready,
    /// workshop route hidden). Office routes run the real bridge on QaOfficeServer with the orders of QaOrdersFixture;
    /// --qa-actor=&lt;actors[].id&gt; starts signed in as that actor, without it the run starts at the login page.
    /// --qa-scenario: update-required (426 gate), update-optional (soft notice), cert-mismatch (changed LAN pin),
    /// office-2000 (2,000 orders of OfficeQaDataset, starts signed in, coord-1 unless --qa-actor names another Office actor),
    /// workshop-queue (starts signed in as op-1 with one queued completion, one conflict and one urgent alert).
    /// </summary>
    internal sealed class QaMockBackend : IBridgeBackend
    {
        private static readonly Guid MockDeployment = new("3f2b8c1e-6a4d-4e7b-9c1a-2d5e8f0a7b64");
        private const string MockFingerprint = "5d41402abc4b2a76b9719d911017c592ae2c4f3d1b7e9a8c6f0e2d4b6a8c0e1f";
        private const string MockPinnedFingerprint = "9b74c9897bac770ffc029102a200c5de3a1f6e8d2c4b7a90e1f3d5c7b9a2e4f6";
        public static readonly string[] Scenarios = { "update-required", "update-optional", "cert-mismatch", "office-2000", "workshop-queue" };

        private readonly object _lock = new();
        private readonly string _version;
        private readonly string? _scenario;
        private UpdateStatusView _update;
        private List<RouteView> _routes;
        private int _revision = 1;
        private bool _certConfirmed;
        private bool _deploymentConfirmed;
        private AuthResult? _session;
        private readonly QaOfficeServer _server;
        private readonly ApiClient? _api;
        private readonly ThumbnailFetchScheduler? _thumbs;
        private readonly WorkshopDeliveryService? _workshop;
        private long _sessionId;
        private SettingsView _settings = new()
        {
            WorkshopUncRoot = @"\\192.168.1.10\SanXuat",
            OfficeDropzoneUncRoot = @"\\10.0.0.10\XuatFile",
            OfficeSanxuatUncRoot = @"\\10.0.0.10\SanXuat",
            ThemeMode = "light",
        };

        /// <summary>Without <paramref name="store"/>, the per-run QA data folder, there are no Office routes.</summary>
        public QaMockBackend(string version, string? scenario = null, LocalConfigStore? store = null, string? actorId = null)
        {
            _version = version;
            _scenario = scenario;
            _update = new UpdateStatusView
            {
                State = scenario switch { "update-required" => "required", "update-optional" => "optional_available", _ => "up_to_date" },
                CurrentVersion = version,
                LatestVersion = scenario is "update-required" or "update-optional" ? "99.0.0" : version,
                MinSupportedVersion = scenario == "update-required" ? "99.0.0" : version,
                CanRetry = scenario is "update-required" or "update-optional",
                CanExit = true,
            };
            _routes = new List<RouteView>
            {
                new() { EndpointId = "lan-office", Label = "NAS Van Phong (10.0.0.10)", Origin = "https://10.0.0.10:8443" },
                new() { EndpointId = "public-tunnel", Label = "Tu xa (pw.truongthinhads.vn)", Origin = "https://pw.truongthinhads.vn" },
                new() { EndpointId = "lan-workshop", Label = "NAS Xuong (192.168.1.10)", Origin = "https://192.168.1.10:8443", Hidden = true },
            };
            if (store is null)
            {
                _server = new QaOfficeServer();
                return;
            }
            QaOrdersFixture fixture = QaOrdersFixture.LoadEmbedded();
            FixtureSha256 = fixture.Sha256;
            bool large = scenario == "office-2000";
            _server = new QaOfficeServer(large ? null : fixture.CreateDataset, fixture);
            _api = new ApiClient(store, version, _server);
            var alerts = new AlertCatchUpService(_api);
            _workshop = new WorkshopDeliveryService(_api, store, new QaSmbProbe(_server), alerts);
            _thumbs = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(_api), new ThumbnailByteCacheService(store));
            Office = new OfficeBridge(_api, store, CurrentActor, alerts, new OfficeDuplicateBatchService(_api, store),
                _thumbs, DesktopLocalizationProvider.Instance, new OfficeNative
                {
                    // No dialog and no Explorer: QA runs headless.
                    PickSavePath = name =>
                    {
                        string folder = Directory.CreateDirectory(Path.Combine(store.BaseDirectory, "exports")).FullName;
                        return Task.FromResult<string?>(Path.Combine(folder, name));
                    },
                    PickFiles = root => Task.FromResult<IReadOnlyList<string>?>(
                        new[] { "picked-01.tif", "picked-02.pdf", "notes.txt" }.Select(name => root + "\\QA\\" + name).ToArray()),
                    Open = (_, _, _) => Task.FromResult(SmbOpenResult.Opened),
                    WatchedRoot = _ => Directory.CreateDirectory(Path.Combine(store.BaseDirectory, "SanXuat")).FullName,
                }, workshop: _workshop)
            {
                QaArchives = actor => fixture.CreateArchives(actor.RoleCode),
            };
            _api.SessionInvalidated += (_, _) =>
            {
                lock (_lock)
                {
                    _session = null;
                }
                Office.OnSessionInvalidated();
            };
            if ((actorId ?? (large ? "coord-1" : scenario == "workshop-queue" ? "op-1" : null)) is string id)
            {
                QaOrdersFixture.Actor actor = fixture.Actors[id];
                SignIn(actor.Username, actor.DisplayName, actor.Role);
            }
        }

        /// <summary>Hash of the embedded fixture, so a browser suite can prove it checks the same data it reads from the repo.</summary>
        public string? FixtureSha256 { get; }

        public OfficeBridge? Office { get; }

        private AuthResult SignIn(string username, string displayName, string role)
        {
            var auth = new AuthResult
            {
                User = new BridgeUser { Username = username, DisplayName = displayName, Role = role },
                DeploymentId = MockDeployment.ToString("D"),
            };
            long sessionId;
            lock (_lock)
            {
                _session = auth;
                sessionId = ++_sessionId;
            }
            _server.SignIn(username, displayName, role, sessionId);
            _api?.SetBearerToken("qa", MockDeployment, sessionId);
            _thumbs?.ResetScope(MockDeployment, username);
            Office?.OpenWorkshop();
            if (_scenario == "workshop-queue" && role == "operator")
            {
                FillQueue(username);
            }
            return auth;
        }

        private void FillQueue(string username)
        {
            List<OrderListItemResponse> pending = _server.PendingOfUser();
            long at = new DateTimeOffset(OfficeQaDataset.DefaultAnchorDay, TimeSpan.FromHours(7)).AddHours(9).ToUnixTimeMilliseconds();
            _workshop?.Outbox?.TryEnqueue(pending.Take(2).Select((o, i) => new OfflineOutboxItem
            {
                ClientOpId = "00000000-0000-4000-8000-00000000000" + i,
                Username = username,
                OrderId = o.Id,
                OrderCode = o.Code,
                ExpectedRevision = o.Revision,
                ExpectedFileVersion = o.FileVersion,
                ExpectedFileGeneration = o.FileGeneration,
                ClientCompletedAtMs = at,
                QueuedAtMs = at + i,
                SyncState = i == 0 ? OfflineOutboxItem.SyncStatePending : OfflineOutboxItem.SyncStateConflict,
                LastError = i == 0 ? null : "file_version_conflict",
            }));
            _workshop?.TryAcceptLiveAlert(username, null, null, pending.Skip(2).FirstOrDefault()?.Id);
        }

        private ActorInfo? CurrentActor()
        {
            lock (_lock)
            {
                return _session is null ? null : new ActorInfo
                {
                    Username = _session.User.Username,
                    DisplayName = _session.User.DisplayName,
                    RoleCode = _session.User.Role,
                };
            }
        }

        public event Action<UpdateStatusView>? UpdateStatusChanged;

        public string RoutesRevision
        {
            get
            {
                lock (_lock)
                {
                    return "qa-" + _revision;
                }
            }
        }

        public bool IsUpdateRequired => _scenario == "update-required";

        public Task<RoutesView> GetRoutesAsync(CancellationToken ct)
        {
            lock (_lock)
            {
                var view = new RoutesView { Revision = "qa-" + _revision };
                foreach (RouteView r in _routes)
                {
                    string status = StatusOf(r.EndpointId);
                    view.Routes.Add(new RouteView
                    {
                        EndpointId = r.EndpointId,
                        Label = CoreBridgeBackend.RouteName(r.EndpointId, r.Label, new Uri(r.Origin)),
                        Origin = r.Origin,
                        Hidden = r.Hidden,
                        Status = status,
                        LatencyMs = status == RouteStatus.Online ? (r.EndpointId == "lan-office" ? 4 : 38) : null,
                        Certificate = status == RouteStatus.LanCertMismatch ? MockCertificate(status) : null,
                    });
                }
                return Task.FromResult(view);
            }
        }

        public Task<RoutesView> PutRoutesAsync(string expectedRevision, IReadOnlyList<RouteEdit> routes, CancellationToken ct)
        {
            lock (_lock)
            {
                if (expectedRevision != "qa-" + _revision)
                {
                    throw new BridgeException(409, "stale_routes");
                }
                if (routes.Count == 0 || routes.Count > LocalConfigStore.MaxUserEndpoints ||
                    routes.Select(r => r.EndpointId).Distinct().Count() != routes.Count ||
                    routes.Any(r => r.EndpointId.Length == 0 || r.Label.Trim().Length == 0 || !r.Origin.StartsWith("https://", StringComparison.Ordinal)))
                {
                    throw new BridgeException(400, "validation_failed");
                }
                _routes = routes.Select(r => new RouteView
                {
                    EndpointId = r.EndpointId,
                    Label = r.Label,
                    Origin = r.Origin,
                    Hidden = _routes.Any(x => x.EndpointId == r.EndpointId && x.Hidden),
                }).ToList();
                _revision++;
            }
            return GetRoutesAsync(ct);
        }

        public Task<ProbeOutcome> ProbeAsync(string endpointId, CancellationToken ct)
        {
            lock (_lock)
            {
                RouteView route = _routes.FirstOrDefault(r => r.EndpointId == endpointId) ?? throw new BridgeException(404, "not_found");
                string status = StatusOf(endpointId);
                return Task.FromResult(new ProbeOutcome
                {
                    Status = status == RouteStatus.Online ? "ready" : status,
                    Origin = route.Origin,
                    Certificate = status is RouteStatus.PendingLanCert or RouteStatus.LanCertMismatch ? MockCertificate(status) : null,
                    DeploymentId = status == RouteStatus.PendingDeploymentConfirm ? MockDeployment : null,
                });
            }
        }

        private static CertificateView MockCertificate(string status) => new()
        {
            Subject = "CN=ds923.adver-tt.local",
            Issuer = "CN=ADVER-TT-CA, DC=adver-tt, DC=local",
            NotBefore = "2026-01-05T00:00:00Z",
            NotAfter = "2027-12-31T23:59:59Z",
            Fingerprint = MockFingerprint,
            PreviousFingerprint = status == RouteStatus.LanCertMismatch ? MockPinnedFingerprint : null,
        };

        public bool ConfirmLanCertificate(string endpointId, string fingerprint)
        {
            lock (_lock)
            {
                if (endpointId != "lan-office" || _certConfirmed || fingerprint != MockFingerprint)
                {
                    return false;
                }
                _certConfirmed = true;
                return true;
            }
        }

        public bool ConfirmDeployment(string endpointId, Guid deploymentId)
        {
            lock (_lock)
            {
                if (endpointId != "lan-office" || !_certConfirmed || _deploymentConfirmed || deploymentId != MockDeployment)
                {
                    return false;
                }
                _deploymentConfirmed = true;
                return true;
            }
        }

        public Task<AuthResult> LoginAsync(string endpointId, string username, string password, bool remember, CancellationToken ct)
        {
            string role = username switch
            {
                "qa.manager" => "manager",
                "qa.office" => "coordinator",
                "qa.workshop" => "operator",
                _ => throw new BridgeException(401, "ad_invalid_credentials"),
            };
            if (role == "operator" && endpointId != "lan-workshop")
            {
                throw new BridgeException(403, "network_zone_forbidden");
            }
            return Task.FromResult(SignIn(username, "QA " + role, role));
        }

        public Task<AuthResult?> ResumeAsync(CancellationToken ct) => GetMeAsync(ct);

        public Task LogoutAsync(CancellationToken ct)
        {
            lock (_lock)
            {
                _session = null;
            }
            _api?.SetBearerToken(null);
            Office?.EndSession();
            return Task.CompletedTask;
        }

        public Task<AuthResult?> GetMeAsync(CancellationToken ct)
        {
            lock (_lock)
            {
                return Task.FromResult(_session);
            }
        }

        public SettingsView GetSettings()
        {
            lock (_lock)
            {
                return new SettingsView
                {
                    WorkshopUncRoot = _settings.WorkshopUncRoot,
                    OfficeDropzoneUncRoot = _settings.OfficeDropzoneUncRoot,
                    OfficeSanxuatUncRoot = _settings.OfficeSanxuatUncRoot,
                    ThemeMode = _settings.ThemeMode,
                };
            }
        }

        public SettingsView PutSettings(SettingsView settings)
        {
            if (settings.ThemeMode is not ("light" or "dark" or "auto") ||
                !settings.WorkshopUncRoot.StartsWith(@"\\", StringComparison.Ordinal) ||
                !settings.OfficeDropzoneUncRoot.StartsWith(@"\\", StringComparison.Ordinal) ||
                !settings.OfficeSanxuatUncRoot.StartsWith(@"\\", StringComparison.Ordinal))
            {
                throw new BridgeException(400, "validation_failed");
            }
            lock (_lock)
            {
                _settings = settings;
            }
            return GetSettings();
        }

        public UpdateStatusView GetUpdateStatus()
        {
            lock (_lock)
            {
                return Copy(_update);
            }
        }

        public Task<UpdateStatusView> CheckForUpdateAsync(CancellationToken ct, string? endpointId = null)
        {
            UpdateStatusView status = GetUpdateStatus();
            UpdateStatusChanged?.Invoke(status);
            return Task.FromResult(status);
        }

        /// <summary>Walks preparing to 100 % and ends in failed: QA sees progress, error and retry without touching files.</summary>
        public UpdateStatusView StartUpdate(string? endpointId = null)
        {
            lock (_lock)
            {
                if (!_update.CanRetry || _update.State == "preparing")
                {
                    return Copy(_update);
                }
                _update.State = "preparing";
                _update.ProgressPercent = 0;
                _update.ErrorKey = null;
                _update.CanRetry = false;
            }
            _ = Task.Run(async () =>
            {
                for (int percent = 20; percent <= 100; percent += 20)
                {
                    await Task.Delay(400).ConfigureAwait(false);
                    Publish(v => v.ProgressPercent = percent);
                }
                Publish(v =>
                {
                    v.State = "failed";
                    v.ErrorKey = LocalizationKeys.UpdateHandoffFailed;
                    v.CanRetry = true;
                });
            });
            return GetUpdateStatus();
        }

        private void Publish(Action<UpdateStatusView> change)
        {
            UpdateStatusView copy;
            lock (_lock)
            {
                change(_update);
                copy = Copy(_update);
            }
            UpdateStatusChanged?.Invoke(copy);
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

        public void RequestExit()
        {
        }

        private sealed class QaSmbProbe : ILocalSmbProbe
        {
            private readonly QaOfficeServer _server;

            public QaSmbProbe(QaOfficeServer server) => _server = server;

            public Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default) =>
                Task.FromResult(_server.HasWorkshopFile(relPath) ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing);

            public bool OpenInExplorer(string? relPath) => false;
            public Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default) => Task.FromResult(false);
            public string? BuildUncPath(string? relPath) => null;
        }

        private string StatusOf(string endpointId) => endpointId switch
        {
            "lan-office" when _scenario == "cert-mismatch" => RouteStatus.LanCertMismatch,
            "lan-office" when !_certConfirmed => RouteStatus.PendingLanCert,
            "lan-office" when !_deploymentConfirmed => RouteStatus.PendingDeploymentConfirm,
            "lan-office" or "public-tunnel" => RouteStatus.Online,
            _ => RouteStatus.Offline,
        };
    }
}
