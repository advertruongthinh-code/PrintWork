using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Services
{
    /// <summary>
    /// Lat 3a part of the mock server: reports, catalog writes and system administration. Every token, ID and time follows the anchor day and
    /// the order of the calls, so each run starts identical.
    /// </summary>
    internal sealed partial class QaOfficeServer
    {
        // Sessions must look alive, and young enough to save the AD mapping (15 minutes on the clock of the PC), whatever day the QA run
        // happens on: 2030-01-01T00:00:00Z.
        private const long FarFutureMs = 1_893_456_000_000;
        private readonly QaOrdersFixture? _fixture;
        private readonly Dictionary<long, List<long>> _matrix = new();
        private List<MonthlyReportRecord> _reports = new();
        private readonly HashSet<(long Report, long Order)> _changedOrders = new();
        private readonly HashSet<(long Report, long Order)> _closedOrders = new();
        private List<SessionRecord> _sessions = new();
        private RoleMappingResponse _mapping = new();
        private long _retentionDays = 30;
        private bool _autoClose;
        private int _token;

        private void ResetManagement()
        {
            _token = 0;
            _retentionDays = 30;
            _autoClose = false;
            _changedOrders.Clear();
            _closedOrders.Clear();
            _matrix.Clear();
            _data.Printers.ForEach(p => _matrix[p.Id] = _data.Materials.Select(m => m.Id).ToList());
            foreach (PrinterRecord p in _data.Printers)
            {
                p.ReadToken = p.ReadToken.Length == 0 ? "qa-pr" + p.Id : p.ReadToken;
                p.DeleteAction = ServerAction(p.DeleteAction);
            }
            foreach (SimpleCatalogRecord item in _data.Materials.Concat(_data.PostProcesses))
            {
                item.DeleteAction = ServerAction(item.DeleteAction);
            }

            // The previous month was closed by the server and then by hand: only the older version is out of date.
            DateTime closed = OfficeQaDataset.DefaultAnchorDay.AddMonths(-1);
            var firstDay = new DateTimeOffset(OfficeQaDataset.DefaultAnchorDay.AddDays(1 - OfficeQaDataset.DefaultAnchorDay.Day), FilterValueHelper.VietnamOffset);
            QaOrdersFixture.Actor[] actors = _fixture?.Actors.Values.ToArray() ??
                new[] { new QaOrdersFixture.Actor { Username = _me.Username, DisplayName = _me.DisplayName, Role = _me.RoleCode } };
            QaOrdersFixture.Actor closer = actors.FirstOrDefault(a => a.Role == "manager") ?? actors[0];
            _reports = Enumerable.Range(1, 2).Select(no => new MonthlyReportRecord
            {
                Id = no,
                YearMonth = closed.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                RevisionNo = no,
                CreatedByUsername = no == 1 ? "system:auto" : closer.Username,
                CreatedByDisplayName = no == 1 ? "H\u1ec7 th\u1ed1ng" : closer.DisplayName,
                TotalOrders = 10 + no,
                TotalAreaMm2 = 48_000_000 + no * 1_500_000,
                HasPostFinalizeChanges = no == 1,
                Kind = no == 1 ? "auto" : "manual",
                ChangedOrders = no == 1 ? 1 : 0,
                CreatedAt = (no == 1 ? firstDay.AddHours(24).AddMinutes(-1) : firstDay.AddHours(32.5)).ToUnixTimeMilliseconds(), // as in the mockup
                NetworkZone = no == 1 ? null : "office_lan", // the server closes a month from no network
            }).ToList();
            _reports.ForEach(r => _closedOrders.UnionWith(Month(r.YearMonth).LiveItems.Select(i => (r.Id, i.OrderId))));

            _sessions = actors.Select((a, i) => Session(100 + i, a.Username, a.DisplayName, a.Role, a.Role == "operator" ? "workshop_lan" : "office_lan")).ToList();
            _sessions.Add(Session(120, closer.Username, closer.DisplayName, closer.Role, "external_internet"));
            SessionRecord revoked = Session(121, actors.Last().Username, actors.Last().DisplayName, actors.Last().Role, "workshop_lan");
            revoked.RevokedAt = _nowMs - 3_600_000;
            revoked.RevokedBy = closer.Username;
            _sessions.Add(revoked);
            _sessions.Insert(0, Session(_me.SessionId, _me.Username, _me.DisplayName, _me.RoleCode, _me.RoleCode == "operator" ? "workshop_lan" : "office_lan"));

            _mapping = _fixture?.CreateRoleMapping() ?? new RoleMappingResponse();
            _mapping.SchemaVersion = 1;
            _mapping.RevokesChangedOnly = true;
            _mapping.UpdatedUtc = "2026-12-01T01:00:00Z";
        }

        private static string ServerAction(string action) => action.StartsWith("hard", StringComparison.Ordinal) ? "hard_deleted" : "archived";

        private static SessionRecord Session(long id, string username, string displayName, string role, string zone) => new()
        {
            Id = id,
            Username = username,
            DisplayName = displayName,
            RoleCode = role,
            DeviceId = "QA-PC-" + id.ToString("000", CultureInfo.InvariantCulture),
            CreatedAt = FarFutureMs - id * 60_000,
            ExpiresAt = FarFutureMs - id * 60_000 + 8 * 3_600_000,
            CreatedNetworkZone = zone,
            LastNetworkZone = zone,
        };

        private AdminSettingsPayload Settings() => new() { FileRetentionDays = _retentionDays, MonthlyAutoClose = _autoClose, NetworkZone = "office_lan" };

        /// <summary>Null when the path is not a management route.</summary>
        private HttpResponseMessage? Management(string method, string[] path, Dictionary<string, string> query, JsonObject body)
        {
            if (_sessions.Any(s => s.Id == _me.SessionId && s.RevokedAt is not null))
            {
                throw new BridgeException(401, "session_revoked");
            }
            switch (method + " " + string.Join("/", path))
            {
                case "GET reports/monthly":
                    return Json(200, Month(query["year_month"]));
                case "GET admin/settings":
                    return Json(200, Settings());
                case "PUT admin/settings":
                    long? days = (long?)body["file_retention_days"];
                    bool? autoClose = (bool?)body["monthly_auto_close"];
                    if ((days is null && autoClose is null) || days is < 0 or > 365)
                    {
                        throw new BridgeException(400, "validation_failed");
                    }
                    _retentionDays = days ?? _retentionDays;
                    _autoClose = autoClose ?? _autoClose;
                    return Json(200, Settings());
                case "GET admin/sessions":
                    return Json(200, new SessionsListResponse { Items = _sessions });
                case "POST admin/sessions/revoke-all":
                    return Json(200, new RevokeAllResponse { RevokedCount = _sessions.Count(Revoke) });
                case "POST admin/sessions/batch-revoke":
                    var batch = new BatchRevokeSessionsResponse();
                    foreach (long id in body["session_ids"]!.AsArray().Select(n => (long)n!))
                    {
                        if (_sessions.Find(s => s.Id == id) is SessionRecord session)
                        {
                            batch.Succeeded.Add(new BatchRevokeSessionOutcome { SessionId = id, Outcome = Revoke(session) ? "revoked" : "already_revoked" });
                        }
                        else
                        {
                            batch.Failed.Add(new BatchRevokeSessionFailed { SessionId = id, StatusCode = 404 });
                        }
                    }
                    return Json(200, batch);
                case "GET admin/diagnostics":
                    return Json(200, new AdminDiagnosticsResponse
                    {
                        ServerVersion = "0.0.0-qa",
                        ThumbsStatus = "ok",
                        ThumbsCacheBytes = 52_428_800,
                        ActiveSseConnections = 3,
                        ActiveWsConnections = 1,
                        AdRealm = "QA.LOCAL",
                        AdLdapConfigured = true,
                        NasState = "ready",
                        NasLastProbeMs = _nowMs - 60_000,
                    });
                case "GET admin/role-mapping":
                    return Json(200, _mapping);
                case "PUT admin/role-mapping":
                    return Json(200, SaveMapping(body.Deserialize<PutRoleMappingRequest>()!));
            }
            return path[0] switch
            {
                "reports" when method == "POST" && path.Length == 4 && path[3] == "finalize" => Json(201, CloseMonth(path[2])),
                "reports" when method == "POST" && path.Length == 4 && path[3] == "xlsx" => ClosedXlsx(long.Parse(path[2], CultureInfo.InvariantCulture)),
                "admin" when method == "POST" && path.Length == 4 && path[3] == "revoke" => RevokeOne(long.Parse(path[2], CultureInfo.InvariantCulture)),
                "catalogs" when method != "GET" || path.Length == 4 => Catalog(method, path, query, body),
                _ => null,
            };
        }

        // ---- reports -------------------------------------------------------------------------------------------------

        private MonthlyReportsView Month(string month)
        {
            List<ReportSnapshotItem> items = _data.Orders.Where(o => o.Status == "done" && MonthOf(o.DoneAt) == month).OrderBy(o => o.DoneAt).Select(o => new ReportSnapshotItem
            {
                OrderId = o.Id,
                OrderCode = o.Code,
                CustomerName = o.CustomerName ?? string.Empty,
                AssigneeUsername = o.AssigneeUsername,
                AssigneeDisplayName = o.AssigneeDisplayName,
                PerformerUsername = o.PerformerUsername ?? string.Empty,
                PerformerDisplayName = o.PerformerDisplayName ?? string.Empty,
                PrinterCode = o.PrinterCode ?? string.Empty,
                PrinterName = o.PrinterName ?? string.Empty,
                MaterialName = o.MaterialName ?? string.Empty,
                WidthMm = o.WidthMm ?? 0,
                HeightMm = o.HeightMm ?? 0,
                Quantity = o.Quantity ?? 0,
                AreaMm2 = o.AreaMm2 ?? 0,
                DoneAt = o.DoneAt ?? 0,
                FileVersion = o.FileVersion,
                ExpectedDeliveryAt = o.ExpectedDeliveryAt,
                LastNetworkZone = o.LastNetworkZone,
            }).ToList();
            return new MonthlyReportsView
            {
                YearMonth = month,
                Reports = _reports.Where(r => r.YearMonth == month).OrderByDescending(r => r.RevisionNo).Select(ForRole).ToList(),
                LiveItems = items,
                LiveTotalOrders = items.Count,
                LiveTotalAreaMm2 = items.Sum(i => i.AreaMm2),
            };
        }

        /// <summary>Like the server: only a manager sees from which network a version was closed.</summary>
        private MonthlyReportRecord ForRole(MonthlyReportRecord r)
        {
            MonthlyReportRecord copy = JsonSerializer.Deserialize<MonthlyReportRecord>(JsonSerializer.Serialize(r))!;
            copy.NetworkZone = _me.RoleCode == "manager" ? r.NetworkZone : null;
            return copy;
        }

        private static string? MonthOf(long? ms) => ms is long at
            ? DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(FilterValueHelper.VietnamOffset).ToString("yyyy-MM", CultureInfo.InvariantCulture)
            : null;

        private MonthlyReportDetail CloseMonth(string month)
        {
            MonthlyReportsView view = Month(month);
            var report = new MonthlyReportRecord
            {
                Id = _reports.Max(r => r.Id) + 1,
                YearMonth = month,
                RevisionNo = (view.Reports.FirstOrDefault()?.RevisionNo ?? 0) + 1,
                CreatedByUsername = _me.Username,
                CreatedByDisplayName = _me.DisplayName,
                TotalOrders = view.LiveTotalOrders,
                TotalAreaMm2 = view.LiveTotalAreaMm2,
                Kind = "manual",
                ChangedOrders = 0,
                CreatedAt = Tick(),
                NetworkZone = "office_lan",
            };
            _reports.Add(report);
            _closedOrders.UnionWith(view.LiveItems.Select(i => (report.Id, i.OrderId)));
            // A closed month keeps neither value.
            view.LiveItems.ForEach(i => (i.FileVersion, i.ExpectedDeliveryAt) = (null, null));
            return new MonthlyReportDetail { Report = ForRole(report), Items = view.LiveItems };
        }

        /// <summary>As record_changed_order of the server: the versions of these months and those that hold the order. Each order counts once.</summary>
        private void MarkReports(long orderId, params string?[] months)
        {
            foreach (MonthlyReportRecord report in _reports.Where(r => months.Contains(r.YearMonth) || _closedOrders.Contains((r.Id, orderId))))
            {
                report.HasPostFinalizeChanges = true;
                report.ChangedOrders += _changedOrders.Add((report.Id, orderId)) ? 1 : 0;
            }
        }

        private HttpResponseMessage ClosedXlsx(long id)
        {
            MonthlyReportRecord report = _reports.Find(r => r.Id == id) ?? throw new BridgeException(404, "not_found");
            byte[] bytes = ClientXlsxExporter.BuildXlsxBytes(LiveReportExportService.BuildDocument(Month(report.YearMonth).LiveItems, (int)report.TotalOrders,
                report.YearMonth, _me.RoleCode == "manager", DesktopLocalizationProvider.Instance, _me.DisplayName,
                DateTimeOffset.FromUnixTimeMilliseconds(_nowMs))); // the file does not say who closed the month, or when
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }

        // ---- catalogs ------------------------------------------------------------------------------------------------

        private HttpResponseMessage Catalog(string method, string[] path, Dictionary<string, string> query, JsonObject body)
        {
            long id = path.Length > 2 ? long.Parse(path[2], CultureInfo.InvariantCulture) : 0;
            if (path.Length == 4)
            {
                List<long> materials = _matrix.TryGetValue(id, out List<long>? known) ? known : throw new BridgeException(404, "catalog_item_not_found");
                string current = MatrixToken(id, materials);
                if (method == "PUT")
                {
                    RequireToken(current, (string?)body["expected_token"]);
                    materials = _matrix[id] = body["material_ids"]!.AsArray().Select(n => (long)n!).Distinct().OrderBy(n => n).ToList();
                }
                return Json(200, new PrinterMaterialsPayload { ReadToken = MatrixToken(id, materials), MaterialIds = materials });
            }
            if (path[1] == "printers")
            {
                return CatalogItem(method, id, _data.Printers, p => p.Id, p => p.ReadToken, p => p.DeleteAction, p => (p.Active, p.ReadToken) = (false, NextToken()), query, body, p =>
                {
                    CreateCatalogPayload input = body.Deserialize<CreateCatalogPayload>()!;
                    p.Id = p.Id == 0 ? _data.Printers.Max(x => x.Id) + 1 : p.Id;
                    p.Code = p.Code.Length == 0 ? input.Code ?? string.Empty : p.Code;
                    p.Name = body.ContainsKey("name") ? input.Name : p.Name;
                    p.MaxWidthMm = input.MaxWidthMm ?? p.MaxWidthMm;
                    p.Active = (bool?)body["active"] ?? (method == "POST" || p.Active);
                    p.SortOrder = body.ContainsKey("sort_order") ? input.SortOrder : p.SortOrder;
                    p.DeleteAction = p.DeleteAction.Length == 0 ? "hard_deleted" : p.DeleteAction;
                    p.ReadToken = NextToken();
                    if (!_matrix.ContainsKey(p.Id))
                    {
                        _matrix[p.Id] = new List<long>();
                    }
                });
            }
            List<SimpleCatalogRecord> list = path[1] == "materials" ? _data.Materials : _data.PostProcesses;
            return CatalogItem(method, id, list, m => m.Id, m => m.ReadToken, m => m.DeleteAction, m => (m.Active, m.ReadToken) = (false, NextToken()), query, body, m =>
            {
                CreateCatalogPayload input = body.Deserialize<CreateCatalogPayload>()!;
                m.Id = m.Id == 0 ? list.Select(x => x.Id).DefaultIfEmpty().Max() + 1 : m.Id;
                m.Name = body.ContainsKey("name") ? input.Name : m.Name;
                m.Active = (bool?)body["active"] ?? (method == "POST" || m.Active);
                m.SortOrder = body.ContainsKey("sort_order") ? input.SortOrder : m.SortOrder;
                m.DeleteAction = m.DeleteAction.Length == 0 ? "hard_deleted" : m.DeleteAction;
                m.ReadToken = NextToken();
            });
        }

        private HttpResponseMessage CatalogItem<T>(string method, long id, List<T> list, Func<T, long> idOf, Func<T, string> tokenOf,
            Func<T, string> actionOf, Action<T> hide, Dictionary<string, string> query, JsonObject body, Action<T> write)
            where T : class, new()
        {
            if (method == "POST")
            {
                var created = new T();
                write(created);
                list.Add(created);
                return Json(201, created);
            }
            T item = list.Find(x => idOf(x) == id) ?? throw new BridgeException(404, "catalog_item_not_found");
            if (method == "PATCH")
            {
                RequireToken(tokenOf(item), (string?)body["expected_token"]);
                write(item);
                return Json(200, item);
            }
            RequireToken(tokenOf(item), query["expected_token"]);
            string action = actionOf(item);
            RequireToken(action, query["expected_action"]);
            if (action == "hard_deleted")
            {
                list.Remove(item);
            }
            else
            {
                hide(item);
            }
            return Json(200, new CatalogDeleteResult { Action = action, Id = id });
        }

        private static string MatrixToken(long id, List<long> materials) => "qa-pm" + id + "-" + string.Join(".", materials);

        private string NextToken() => "qa-t" + (++_token).ToString(CultureInfo.InvariantCulture);

        private static void RequireToken(string current, string? expected)
        {
            if (current != expected)
            {
                throw new BridgeException(409, "revision_conflict");
            }
        }

        // ---- sessions and role mapping -------------------------------------------------------------------------------

        private HttpResponseMessage RevokeOne(long id)
        {
            Revoke(_sessions.Find(s => s.Id == id) ?? throw new BridgeException(404, "not_found"));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        private bool Revoke(SessionRecord session)
        {
            if (session.RevokedAt is not null)
            {
                return false;
            }
            session.RevokedAt = Tick();
            session.RevokedBy = _me.Username;
            return true;
        }

        /// <summary>As is_broad_sid of server/src/role_mapping.rs.</summary>
        private static bool IsBroad(string sid) => sid is "S-1-1-0" or "S-1-5-11" or "S-1-5-32-545" ||
            (sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && (sid.EndsWith("-513", StringComparison.Ordinal) || sid.EndsWith("-514", StringComparison.Ordinal)));

        /// <summary>
        /// QA accounts have no SIDs: a changed entry stands for everyone of its old role, the saver always stays, and the server's refusal to
        /// let a manager lock themselves out is not played here.
        /// </summary>
        private PutRoleMappingResponse SaveMapping(PutRoleMappingRequest body)
        {
            RequireToken(_mapping.Revision, body.ExpectedRevision);
            if (body.SchemaVersion != 1 || body.Entries.All(e => e.Role != "manager") ||
                body.Entries.Select(e => e.Sid).Distinct(StringComparer.OrdinalIgnoreCase).Count() != body.Entries.Count ||
                body.Entries.Any(e => !e.Sid.StartsWith("S-1-", StringComparison.Ordinal) || !ServerCodes.RoleCodes.Contains(e.Role) || e.DisplayNameSnapshot?.Length > 128 ||
                    e.DisplayNameSnapshot?.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) == true ||
                    (IsBroad(e.Sid) && _mapping.Entries.All(old => old.Sid != e.Sid || old.Role != e.Role))))
            {
                throw new BridgeException(400, "validation_failed");
            }
            static HashSet<(string Sid, string Kind, string Role)> Rights(IEnumerable<RoleMappingEntryRecord> entries) => entries.Select(e => (e.Sid, e.Kind, e.Role)).ToHashSet();
            var old = Rights(_mapping.Entries);
            bool changed = !old.SetEquals(Rights(body.Entries));
            HashSet<string> lost = old.Except(Rights(body.Entries)).Select(e => e.Role).ToHashSet();
            int revoked = _sessions.Where(s => s.Id != _me.SessionId && lost.Contains(s.RoleCode)).Count(Revoke);
            _token++;
            _mapping = new RoleMappingResponse
            {
                SchemaVersion = 1,
                UpdatedUtc = "2026-12-16T01:00:00Z",
                Revision = _token.ToString("x64", CultureInfo.InvariantCulture),
                Hash = changed ? (_token + 0x1000).ToString("x64", CultureInfo.InvariantCulture) : _mapping.Hash,
                Entries = body.Entries,
                RevokesChangedOnly = true,
            };
            return new PutRoleMappingResponse
            {
                SchemaVersion = 1,
                UpdatedUtc = _mapping.UpdatedUtc,
                Revision = _mapping.Revision,
                Hash = _mapping.Hash,
                Entries = _mapping.Entries,
                ReauthRequired = false,
                SessionsRevoked = revoked,
            };
        }
    }
}
