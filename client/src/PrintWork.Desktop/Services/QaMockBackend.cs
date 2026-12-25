using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PrintWork.Desktop.Services
{
    /// <summary>
    /// Synthetic backend for --qa --mock only: no network, no NAS, no saved session. Lat 1 covers the login and
    /// settings flows (first-run LAN certificate and deployment confirmation on 10.0.0.10, remote route ready,
    /// workshop route hidden). The orders fixture loader arrives with the Lat 2 order endpoints.
    /// </summary>
    internal sealed class QaMockBackend : IBridgeBackend
    {
        private static readonly Guid MockDeployment = new("3f2b8c1e-6a4d-4e7b-9c1a-2d5e8f0a7b64");
        private const string MockFingerprint = "5d41402abc4b2a76b9719d911017c592ae2c4f3d1b7e9a8c6f0e2d4b6a8c0e1f";

        private readonly object _lock = new();
        private readonly string _version;
        private List<RouteView> _routes;
        private int _revision = 1;
        private bool _certConfirmed;
        private bool _deploymentConfirmed;
        private AuthResult? _session;
        private SettingsView _settings = new()
        {
            WorkshopUncRoot = @"\\192.168.1.10\SanXuat",
            OfficeDropzoneUncRoot = @"\\10.0.0.10\XuatFile",
            OfficeSanxuatUncRoot = @"\\10.0.0.10\SanXuat",
            ThemeMode = "light",
        };

        public QaMockBackend(string version)
        {
            _version = version;
            _routes = new List<RouteView>
            {
                new() { EndpointId = "lan-office", Label = "NAS Van Phong (10.0.0.10)", Origin = "https://10.0.0.10:8443" },
                new() { EndpointId = "public-tunnel", Label = "Tu xa (pw.truongthinhads.vn)", Origin = "https://pw.truongthinhads.vn" },
                new() { EndpointId = "lan-workshop", Label = "NAS Xuong (192.168.1.10)", Origin = "https://192.168.1.10:8443", Hidden = true },
            };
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

        public bool IsUpdateRequired => false;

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
                        Label = r.Label,
                        Origin = r.Origin,
                        Hidden = r.Hidden,
                        Status = status,
                        LatencyMs = status == RouteStatus.Online ? (r.EndpointId == "lan-office" ? 4 : 38) : null,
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
                if (routes.Count != _routes.Count || routes.Select(r => r.EndpointId).Distinct().Count() != routes.Count ||
                    routes.Any(r => _routes.All(x => x.EndpointId != r.EndpointId) || !r.Origin.StartsWith("https://", StringComparison.Ordinal)))
                {
                    throw new BridgeException(400, "validation_failed");
                }
                _routes = routes.Select(r => new RouteView
                {
                    EndpointId = r.EndpointId,
                    Label = r.Label,
                    Origin = r.Origin,
                    Hidden = _routes.First(x => x.EndpointId == r.EndpointId).Hidden,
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
                    Fingerprint = status == RouteStatus.PendingLanCert ? MockFingerprint : null,
                    Subject = status == RouteStatus.PendingLanCert ? "CN=10.0.0.10" : null,
                    Issuer = status == RouteStatus.PendingLanCert ? "CN=10.0.0.10" : null,
                    NotAfter = status == RouteStatus.PendingLanCert ? "2027-12-31T23:59:59Z" : null,
                    DeploymentId = status == RouteStatus.PendingDeploymentConfirm ? MockDeployment : null,
                });
            }
        }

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
            var auth = new AuthResult
            {
                User = new BridgeUser { Username = username, DisplayName = "QA " + role, Role = role },
                DeploymentId = MockDeployment.ToString("D"),
            };
            lock (_lock)
            {
                _session = auth;
            }
            return Task.FromResult(auth);
        }

        public Task<AuthResult?> ResumeAsync(CancellationToken ct) => GetMeAsync(ct);

        public Task LogoutAsync(CancellationToken ct)
        {
            lock (_lock)
            {
                _session = null;
            }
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

        public UpdateStatusView GetUpdateStatus() => new()
        {
            State = "up_to_date",
            CurrentVersion = _version,
            LatestVersion = _version,
            MinSupportedVersion = _version,
            CanExit = true,
        };

        public Task<UpdateStatusView> CheckForUpdateAsync(CancellationToken ct)
        {
            UpdateStatusView status = GetUpdateStatus();
            UpdateStatusChanged?.Invoke(status);
            return Task.FromResult(status);
        }

        public UpdateStatusView StartUpdate() => GetUpdateStatus();

        public void RequestExit()
        {
        }

        private string StatusOf(string endpointId) => endpointId switch
        {
            "lan-office" when !_certConfirmed => RouteStatus.PendingLanCert,
            "lan-office" when !_deploymentConfirmed => RouteStatus.PendingDeploymentConfirm,
            "lan-office" or "public-tunnel" => RouteStatus.Online,
            _ => RouteStatus.Offline,
        };
    }
}
