using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Desktop.Services
{
    /// <summary>Catalog writes for both Office roles; settings, sessions, diagnostics and role mapping for the manager (spec item 14).</summary>
    internal sealed partial class OfficeBridge
    {
        private static readonly string[] CatalogKinds = { "printers", "materials", "post-processes" };

        /// <summary>
        /// A role mapping save is running or just ended this session. Its reply and the server's revocation arrive in either order;
        /// both lead to one session_revoked event and one notice of App.
        /// </summary>
        public bool RoleMappingReauth { get; private set; }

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
                long days = Read<AdminSettingsPayload>(c.Request, "file_retention_days").FileRetentionDays;
                RequireCurrent(c);
                return LocalResponse.Json(200, await _api.PutAdminSettingsAsync(days, c.Ct).ConfigureAwait(false));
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
            _routes["GET admin/role-mapping"] = async c => LocalResponse.Json(200, await _api.GetRoleMappingAsync(c.Ct).ConfigureAwait(false));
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
            RequireCurrent(c);
            string session = _session;
            RoleMappingReauth = true;
            PutRoleMappingResponse? saved = null;
            try
            {
                saved = await _api.PutRoleMappingAsync(body, c.Ct).ConfigureAwait(false);
                return LocalResponse.Json(200, saved);
            }
            finally
            {
                if (_session == session)
                {
                    if (saved?.ReauthRequired == true)
                    {
                        // The reply came first: end the session here, the server's own event then finds none.
                        _api.InvalidateSession("session_revoked");
                        EndSession();
                    }
                    else if (_api.BearerToken is not null)
                    {
                        RoleMappingReauth = false;
                    }
                }
            }
        }
    }
}
