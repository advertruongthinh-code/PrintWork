using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    /// <summary>Catalog writes for both Office roles; settings, sessions, diagnostics and role mapping for the manager (spec item 14).</summary>
    internal sealed partial class OfficeBridge
    {
        private static readonly string[] CatalogKinds = { "printers", "materials", "post-processes" };

        internal const string MappingChanged = "role_mapping_changed";
        internal const string MappingNotSaved = "role_mapping_not_saved";
        internal const string MappingUnknown = "role_mapping_unknown";
        private readonly SemaphoreSlim _mappingGate = new(1, 1);
        /// <summary>Set while a role mapping save is on its way; its result is the reason a session ended for.</summary>
        private TaskCompletionSource<string?>? _mappingSave;
        private string? _signOutReason;
        private bool _signOutHeld;
        private string _endedSession = string.Empty;

        /// <summary>
        /// Why the session ended, null for the usual reasons. The reply of a role mapping save and the server's revocation arrive in either
        /// order: while the save is on its way this waits, so App and the page say one thing once, and the right one.
        /// </summary>
        public Task<string?> SignOutReasonAsync()
        {
            lock (_lock)
            {
                return _mappingSave?.Task ?? Task.FromResult(_signOutReason);
            }
        }

        /// <summary>Tray text for a session the server ended.</summary>
        internal static string SignOutTextKey(string? reason) => reason switch
        {
            MappingChanged => LocalizationKeys.TrayRoleMappingReauth,
            MappingNotSaved => LocalizationKeys.TrayRoleMappingNotSaved,
            MappingUnknown => LocalizationKeys.TrayRoleMappingUnknown,
            _ => LocalizationKeys.TraySessionRevoked,
        };

        private void PushSignOut(string? reason)
        {
            if (reason is null)
            {
                PushEvent(new ServerEventMessage { Type = "session_revoked" });
            }
            else
            {
                Push?.Invoke("session_revoked", new { type = "session_revoked", reason });
            }
        }

        private void AddAdminRoutes()
        {
            foreach (string kind in CatalogKinds)
            {
                bool printers = kind == "printers";
                _routes["POST catalogs/" + kind] = async c =>
                {
                    CreateCatalogPayload body = Read<CreateCatalogPayload>(c.Request, printers ? new[] { "name", "code", "max_width_mm" } : new[] { "name" });
                    RequireCurrent(c);
                    return CatalogChanged(201, printers
                        ? await _api.CreatePrinterAsync(body, c.Ct).ConfigureAwait(false)
                        : await _api.CreateSimpleCatalogAsync(kind, body, c.Ct).ConfigureAwait(false));
                };
                // Restoring a hidden item is the same write with active=true, so it is checked against the token too.
                _routes["PATCH catalogs/" + kind + "/{id}"] = async c =>
                {
                    UpdateCatalogPayload body = Read<UpdateCatalogPayload>(c.Request, "expected_token");
                    RequireCurrent(c);
                    return CatalogChanged(200, printers
                        ? await _api.UpdatePrinterAsync(c.Id, body, c.Ct).ConfigureAwait(false)
                        : await _api.UpdateSimpleCatalogAsync(kind, c.Id, body, c.Ct).ConfigureAwait(false));
                };
                _routes["DELETE catalogs/" + kind + "/{id}"] = async c =>
                {
                    string token = Query(c.Request, "expected_token");
                    string action = Query(c.Request, "expected_action");
                    RequireCurrent(c);
                    return CatalogChanged(200, await _api.DeleteCatalogItemAsync(kind, c.Id, token, action, c.Ct).ConfigureAwait(false));
                };
            }
            _routes["PUT catalogs/printers/{id}/materials"] = async c =>
            {
                PrinterMaterialsPayload body = Read<PrinterMaterialsPayload>(c.Request, "material_ids", "expected_token");
                RequireCurrent(c);
                PrinterMaterialsPayload saved = await _api.PutPrinterMaterialsSnapshotAsync(c.Id, body.MaterialIds, body.ExpectedToken, c.Ct).ConfigureAwait(false);
                return CatalogChanged(200, new { read_token = saved.ReadToken, material_ids = saved.MaterialIds });
            };

            _routes["GET admin/settings"] = async c => LocalResponse.Json(200, await _api.GetAdminSettingsAsync(c.Ct).ConfigureAwait(false));
            _routes["PUT admin/settings"] = async c =>
            {
                AdminSettingsPayload body = Read<AdminSettingsPayload>(c.Request);
                if (body.FileRetentionDays is null && body.MonthlyAutoClose is null)
                {
                    throw new BridgeException(400, "validation_failed");
                }
                RequireCurrent(c);
                return LocalResponse.Json(200, await _api.PutAdminSettingsAsync(
                    new AdminSettingsPayload { FileRetentionDays = body.FileRetentionDays, MonthlyAutoClose = body.MonthlyAutoClose }, c.Ct).ConfigureAwait(false));
            };
            _routes["GET admin/sessions"] = SessionsAsync;
            _routes["POST admin/sessions/{id}/revoke"] = async c =>
            {
                RequireCurrent(c);
                await _api.RevokeSessionAsync(c.Id, c.Ct).ConfigureAwait(false);
                return LocalResponse.NoContent();
            };
            _routes["POST admin/sessions/batch-revoke"] = async c =>
            {
                BatchRevokeSessionsRequest body = Read<BatchRevokeSessionsRequest>(c.Request, "session_ids");
                RequireCurrent(c);
                return LocalResponse.Json(200, await _api.BatchRevokeSessionsAsync(body, c.Ct).ConfigureAwait(false));
            };
            _routes["POST admin/sessions/revoke-all"] = async c =>
            {
                RequireCurrent(c);
                return LocalResponse.Json(200, await _api.RevokeAllSessionsAsync(c.Ct).ConfigureAwait(false));
            };
            _routes["GET admin/diagnostics"] = async c => LocalResponse.Json(200, await _api.GetAdminDiagnosticsAsync(c.Ct).ConfigureAwait(false));
            _routes["GET admin/role-mapping"] = async c =>
            {
                RoleMappingResponse mapping = await _api.GetRoleMappingAsync(c.Ct).ConfigureAwait(false);
                lock (_lock)
                {
                    // Whoever lost the reply of a save has now seen what is in force.
                    _signOutReason = null;
                }
                return LocalResponse.Json(200, mapping);
            };
            _routes["PUT admin/role-mapping"] = PutRoleMappingAsync;
        }

        private LocalResponse CatalogChanged(int status, object reply)
        {
            Interlocked.Increment(ref _catalogEpoch);
            if (!_live)
            {
                // Connected, the server's own catalog.updated does this.
                PushEvent(new ServerEventMessage { Type = "catalog.updated" });
                ReloadTables();
            }
            return LocalResponse.Json(status, reply);
        }

        private async Task<LocalResponse> SessionsAsync(Call c)
        {
            var items = await _api.ListSessionsAsync(c.Ct).ConfigureAwait(false);
            long now = _clock().ToUnixTimeMilliseconds();
            // The role mapping confirmation names how many people a save signs out, the workshop apart.
            int Active(string zone) => items.Count(s => s.RevokedAt is null && s.ExpiresAt > now && (s.LastNetworkZone ?? s.CreatedNetworkZone) == zone);
            return LocalResponse.Json(200, new
            {
                items,
                current_session_id = _api.SessionId,
                active_by_zone = new
                {
                    office_lan = Active("office_lan"),
                    workshop_lan = Active("workshop_lan"),
                    external_internet = Active("external_internet"),
                },
            });
        }

        private async Task<LocalResponse> PutRoleMappingAsync(Call c)
        {
            PutRoleMappingRequest body = Read<PutRoleMappingRequest>(c.Request, "schema_version", "expected_revision", "entries");
            await _mappingGate.WaitAsync(c.Ct).ConfigureAwait(false);
            try
            {
                RequireCurrent(c);
                if (CurrentActor()?.Username != c.Actor.Username)
                {
                    // The save before this one ended the session.
                    throw new BridgeException(401, "session_expired");
                }
                return await SaveMappingAsync(body, c.Ct).ConfigureAwait(false);
            }
            finally
            {
                _mappingGate.Release();
            }
        }

        private async Task<LocalResponse> SaveMappingAsync(PutRoleMappingRequest body, CancellationToken ct)
        {
            string session = _session;
            var save = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _mappingSave = save;
            }
            // Without an answer nobody knows whether the server wrote.
            string? reason = MappingUnknown;
            try
            {
                PutRoleMappingResponse saved = await _api.PutRoleMappingAsync(body, ct).ConfigureAwait(false);
                reason = saved.ReauthRequired ? MappingChanged : null;
                return LocalResponse.Json(200, saved);
            }
            catch (ApiException ex) when ((int)ex.StatusCode < 500)
            {
                // Every refusal comes before the server writes anything; 401 also ends the session.
                reason = ex.StatusCode == HttpStatusCode.Unauthorized ? MappingNotSaved : null;
                throw;
            }
            finally
            {
                bool held;
                bool alive;
                lock (_lock)
                {
                    held = _signOutHeld && _session.Length == 0;
                    alive = _session == session;
                    _signOutHeld = false;
                    _mappingSave = null;
                    _signOutReason = held || alive ? reason : _signOutReason;
                }
                if (held)
                {
                    PushSignOut(reason);
                }
                else if (alive && reason == MappingChanged)
                {
                    // The reply came first: end the session here, the server's own event then finds none.
                    _api.InvalidateSession("session_revoked");
                    EndSession();
                }
                save.SetResult(reason);
            }
        }
    }
}
