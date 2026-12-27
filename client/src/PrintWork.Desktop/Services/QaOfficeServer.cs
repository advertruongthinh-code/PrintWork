using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    /// <summary>
    /// In-memory /api for --qa --mock: ApiClient, OrderSnapshotStore and the bridge run unchanged on top of a QA dataset, so the
    /// orders (2,000 of OfficeQaDataset by default) travel the real paging path. Nothing leaves the process; timestamps come from the dataset anchor day.
    /// Revision, status, role and reason follow server/src/db/orders.rs through the Rules table; field checks are left out.
    /// </summary>
    internal sealed partial class QaOfficeServer : HttpMessageHandler
    {
        /// <summary>Whether a coordinator owes a reason; a manager never does. Always is refused before the order is looked at.</summary>
        private enum Reason
        {
            None,
            WhenPublished,
            Always,
        }

        private static readonly Dictionary<string, (Func<OrderRecord, bool> Allowed, Reason Reason)> Rules = new(StringComparer.Ordinal)
        {
            ["publish"] = (IsDraft, Reason.None),
            ["delete"] = (IsDraft, Reason.None),
            ["patch"] = (o => o.Status == "pending", Reason.WhenPublished),
            ["replace-file"] = (IsLive, Reason.Always),
            ["change-printer"] = (IsLive, Reason.Always),
            ["batch/change-printer"] = (o => o.Status == "pending", Reason.WhenPublished),
            ["complete"] = (IsLive, Reason.WhenPublished),
            ["done-at"] = (o => o.Status == "done", Reason.WhenPublished),
            ["reopen"] = (o => o.Status == "done", Reason.Always),
            ["cancel"] = (o => o.Status != "cancelled", Reason.WhenPublished),
            ["soft-delete"] = (o => o.Status == "cancelled", Reason.Always),
        };
        private readonly Func<OfficeQaDatasetResult> _createData;
        private readonly object _lock = new();
        private OfficeQaDatasetResult _data = new();
        private List<DropzoneFileItem> _dropzone = new();
        private MeResponse _me = new();
        private long _nowMs;
        private long _nextId;

        public QaOfficeServer(Func<OfficeQaDatasetResult>? createData = null, QaOrdersFixture? fixture = null)
        {
            _createData = createData ?? (() => OfficeQaDataset.Generate());
            _fixture = fixture;
        }

        /// <summary>The workshop NAS of the mock: it holds the files the dataset calls ready on DS918+.</summary>
        public bool HasWorkshopFile(string? relPath)
        {
            lock (_lock)
            {
                return _data.Orders.Any(o => o.FileRelPath == relPath && o.NasStatus.Ds918 == "ready");
            }
        }

        /// <summary>IDs of the signed-in operator's pending orders, smallest first.</summary>
        public List<OrderListItemResponse> PendingOfUser()
        {
            lock (_lock)
            {
                return Visible().Where(o => o.Status == "pending").OrderBy(o => o.Id).ToList();
            }
        }

        public void SignIn(string username, string displayName, string role, long sessionId)
        {
            lock (_lock)
            {
                _data = _createData();
                _me = new MeResponse { SessionId = sessionId, Username = username, DisplayName = displayName, RoleCode = role };
                _nowMs = new DateTimeOffset(OfficeQaDataset.DefaultAnchorDay, TimeSpan.FromHours(7)).AddDays(1).ToUnixTimeMilliseconds();
                _nextId = _data.Orders.Max(o => o.Id) + 1;
                if (role == "operator" && _data.Orders.All(o => o.PerformerUsername != username) &&
                    _data.Orders.Find(o => o.PublishedAt is not null && o.PerformerUsername is not null)?.PerformerUsername is string other)
                {
                    // The mock login accounts own no orders of the dataset: they take over the first performer's.
                    foreach (OrderListItemResponse o in _data.Orders.Where(o => o.PerformerUsername == other))
                    {
                        o.PerformerUsername = username;
                        o.PerformerDisplayName = displayName;
                    }
                }
                foreach (OrderListItemResponse o in _data.Orders)
                {
                    if (o.PublishedAt is not null && o.PathSourceType == "dropzone")
                    {
                        // The path shape the server builds; anything else is refused before Explorer.
                        o.FileRelPath = $"{OfficeQaDataset.DefaultAnchorDay:yyyy-MM-dd}/{o.Code}_v{o.FileVersion}_qa.tif";
                    }
                    if (o.PublishedAt is null)
                    {
                        o.PathSourceType = "dropzone";
                    }
                    o.LastNetworkZone = role == "manager" ? o.LastNetworkZone : null;
                    o.DeliverySummary = role == "operator" ? null : o.DeliverySummary;
                    o.ThumbKey = ThumbKey(o);
                }
                _data.Printers.ForEach(p => p.Active = true);
                ResetManagement();
                _dropzone = _data.Orders.Where(o => o.PublishedAt is null && o.DropzoneRelPath is not null).Take(4)
                    .Select(o => DropzoneItem(o.DropzoneRelPath!, "attached", o.Code))
                    .Concat(Enumerable.Range(1, 8).Select(i => DropzoneItem($"QA/poster-{i:00}.tif", i == 8 ? "writing" : "ready", null))).ToList();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            string[] path = request.RequestUri.AbsolutePath.Substring("/api/".Length).Split('/');
            Dictionary<string, string> query = request.RequestUri.Query.TrimStart('?').Split('&').Select(p => p.Split('='))
                .Where(p => p.Length == 2).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            lock (_lock)
            {
                try
                {
                    return Route(request.Method.Method, path, query, body.Length == 0 ? new JsonObject() : JsonNode.Parse(body)!.AsObject());
                }
                catch (BridgeException ex)
                {
                    return Json(ex.Status, new ApiErrorResponse { ErrorCode = ex.Code, Message = ex.Code });
                }
            }
        }

        /// <summary>Like the server: an operator sees only published orders of their own.</summary>
        private IEnumerable<OrderListItemResponse> Visible() => _me.RoleCode == "operator"
            ? _data.Orders.Where(o => o.PublishedAt is not null && o.PerformerUsername == _me.Username)
            : _data.Orders;

        private HttpResponseMessage Route(string method, string[] path, Dictionary<string, string> query, JsonObject body)
        {
            if (Management(method, path, query, body) is HttpResponseMessage reply)
            {
                return reply;
            }
            switch (method + " " + string.Join("/", path))
            {
                case "GET auth/me":
                    return Json(200, _me);
                case "POST deliveries/ack":
                    return Json(200, new DeliveryAckResponse { Results = body["items"]!.AsArray().Select(i => Ack(i!)).ToList() });
                case "GET orders":
                    return Page(Visible().Where(o => !query.TryGetValue("status", out string? s) || o.Status == s), query);
                case "GET order-statistics":
                    OrderSnapshotScope period = OrderSnapshotScope.Period(Day(query["from"]), Day(query["through"]));
                    return Page(_data.Orders.Where(period.Contains), query);
                case "GET catalogs/printers":
                    return Json(200, new CatalogListResponse<PrinterRecord> { Items = _data.Printers });
                case "GET catalogs/materials":
                    return Json(200, new CatalogListResponse<SimpleCatalogRecord> { Items = _data.Materials });
                case "GET catalogs/post-processes":
                    return Json(200, new CatalogListResponse<SimpleCatalogRecord> { Items = _data.PostProcesses });
                case "GET dropzone/files":
                    return Json(200, new DropzoneFilesResponse { Items = _dropzone });
                case "POST dropzone/files":
                    return Stage(Strings(body, "rel_paths"));
                case "POST dropzone/files/remove":
                    return Unstage(Strings(body, "rel_paths"));
                case "GET dropzone/files/thumbnail":
                    return Image(query["v"]);
                case "POST orders":
                    return Json(201, DetailOf(Create(body, "manual", (string?)body["file_rel_path"])));
                case "POST orders/batch-draft":
                    JsonObject common = body["common"]!.AsObject();
                    return Json(201, new BatchDraftResponse
                    {
                        Items = Strings(body, "dropzone_rel_paths").Select(rel => DetailOf(Create(common, "dropzone", rel))).ToList(),
                    });
            }
            if (path.Length == 3 && path[0] == "orders" && path[1] == "batch")
            {
                return Batch(path[2], body);
            }
            if (path[0] != "orders" || path.Length is < 2 or > 3)
            {
                throw new BridgeException(404, "not_found");
            }
            string action = path.Length == 3 ? path[2] : method switch { "PATCH" => "patch", "DELETE" => "delete", _ => "detail" };
            if (action is not ("detail" or "thumbnail" or "duplicate" or "seen"))
            {
                RequireRequest(action, body);
            }
            OrderListItemResponse order = Find(long.Parse(path[1], CultureInfo.InvariantCulture));
            switch (action)
            {
                case "detail":
                    return Json(200, DetailOf(order));
                case "thumbnail":
                    return Image(query["v"]);
                case "duplicate":
                    return Json(201, DetailOf(Duplicate(order, null)));
                case "delete":
                    body["expected_revision"] = long.Parse(query["expected_revision"], CultureInfo.InvariantCulture);
                    break;
                case "seen":
                    order.SeenAt ??= Tick();
                    return Json(200, new SeenResult { OrderId = order.Id, FileVersion = order.FileVersion, SeenAt = order.SeenAt, Revision = order.Revision });
            }
            Apply(action, order, (long?)body["expected_revision"] ?? 0, body);
            return action is "delete" or "soft-delete" ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) } : Json(200, DetailOf(order));
        }

        private DeliveryAckResult Ack(JsonNode item)
        {
            var result = new DeliveryAckResult { DeliveryId = (string)item["delivery_id"]!, Milestone = (string)item["milestone"]! };
            OrderListItemResponse? order = Visible().FirstOrDefault(o => o.MyDelivery?.DeliveryId == result.DeliveryId);
            if (order?.MyDelivery is not MyDelivery mine)
            {
                result.Status = "rejected";
                result.StatusCode = 404;
                result.ErrorCode = result.Message = "delivery_not_found";
                return result;
            }
            bool seen = result.Milestone == DeliveryAckItem.Seen;
            result.Status = (seen ? mine.SeenAt : mine.ReceivedAt) is null ? "applied" : "already_applied";
            if (result.Status == "applied")
            {
                mine.ReceivedAt ??= Tick();
                mine.State = result.Milestone;
                if (seen)
                {
                    mine.SeenQueuedOffline = (bool?)item["queued_offline"] == true;
                    mine.SeenAt = Tick();
                    order.SeenAt ??= mine.SeenAt;
                }
            }
            result.Revision = order.Revision;
            result.CurrentFileVersion = order.FileVersion;
            result.CurrentDeliverySeq = order.DeliverySeq;
            return result;
        }

        private HttpResponseMessage Batch(string action, JsonObject body)
        {
            JsonArray items = body["items"]!.AsArray();
            if (items.Count is 0 or > 50)
            {
                throw new BridgeException(400, "validation_failed");
            }
            action = action switch { "patch-fields" => "patch", "delete-drafts" => "delete", "change-printer" => "batch/change-printer", _ => action };
            if (action != "duplicate")
            {
                RequireRequest(action, body);
            }
            var response = new BatchOrderResponse();
            foreach (JsonNode? item in items)
            {
                long id = (long)item!["id"]!;
                string? op = (string?)item["client_op_id"];
                try
                {
                    OrderListItemResponse order = Find(id);
                    long revision = (long)item["expected_revision"]!;
                    if (action == "complete" && (((int?)item["expected_file_version"] is int version && version != order.FileVersion) ||
                        (order.PathSourceType == "manual" && (string?)item["expected_file_generation"] != order.FileGeneration)))
                    {
                        throw new BridgeException(409, "file_version_conflict");
                    }
                    if (action == "duplicate")
                    {
                        RequireRevision(order, revision);
                        order = Duplicate(order, (string?)body["received_date"]);
                    }
                    else if (action != "complete" || order.Status != "done" || (int?)item["expected_file_version"] != order.FileVersion)
                    {
                        // An order of the same file version that is already done counts as completed.
                        Apply(action, order, revision, body);
                    }
                    response.Succeeded.Add(new BatchOrderSucceeded
                    {
                        Id = order.Id,
                        Code = order.Code,
                        Revision = order.Revision,
                        Status = order.Status,
                        FileVersion = order.FileVersion,
                        SourceId = action == "duplicate" ? id : null,
                        ClientOpId = op,
                    });
                }
                catch (BridgeException ex)
                {
                    response.Failed.Add(new BatchOrderFailed { Id = id, StatusCode = ex.Status, ErrorCode = ex.Code, Message = ex.Code, ClientOpId = op });
                }
            }
            return Json(200, response);
        }

        private void Apply(string action, OrderListItemResponse order, long revision, JsonObject body)
        {
            RequireRevision(order, revision);
            bool published = order.PublishedAt is not null;
            bool cancelFirst = action == "soft-delete" && published && (bool?)body["cancel_first"] == true;
            if (!(Rules[action].Allowed(order) || cancelFirst) || (published && (bool?)body["draft_only"] == true))
            {
                throw new BridgeException(422, "order_immutable_in_status");
            }
            if (action == "patch" && published && body["printer_id"] is not null)
            {
                throw new BridgeException(422, "printer_change_forbidden_after_publish");
            }
            if (action == "patch" && published && body.ContainsKey("material_id") && body["material_id"] is null)
            {
                throw new BridgeException(400, "validation_failed"); // only a draft may be without a material
            }
            if (action == "change-printer" && (long?)body["printer_id"] == order.PrinterId && (long?)body["material_id"] is long other && other != order.MaterialId)
            {
                throw new BridgeException(400, "validation_failed"); // a material alone goes through PATCH
            }
            if (published && Rules[action].Reason == Reason.WhenPublished)
            {
                if (action == "done-at" && _me.RoleCode == "coordinator")
                {
                    body["reason_code"] = "custom"; // the request has a text only, and the server takes it as this one
                }
                RequireReason(body);
            }
            string? monthBefore = order.Status == "done" ? MonthOf(order.DoneAt) : null; // a reopened order keeps its time but counts in no month
            string? performer = order.PerformerUsername;
            string spec = PrintSpec(order);
            switch (action)
            {
                case "patch":
                case "change-printer":
                case "batch/change-printer":
                    CopyFields(order, body);
                    if ((string?)body["manual_file_rel_path"] is { Length: > 0 } typed)
                    {
                        order.PathSourceType = "manual";
                        order.FileRelPath = typed;
                        order.FileGeneration = $"qa-gen-{order.Id}";
                    }
                    break;
                case "publish":
                case "replace-file":
                    if (action == "publish" && (order.PathSourceType is null || order.MaterialId is null))
                    {
                        throw new BridgeException(400, "validation_failed");
                    }
                    order.FileVersion++;
                    order.PublishedAt ??= Tick();
                    order.FileRelPath = $"{OfficeQaDataset.DefaultAnchorDay:yyyy-MM-dd}/{order.Code}_v{order.FileVersion}_qa.tif";
                    order.FileGeneration = $"qa-gen-{order.Id}-{order.FileVersion}";
                    order.PathSourceType = "dropzone";
                    order.SeenAt = null;
                    order.ThumbKey = ThumbKey(order);
                    order.NasStatus = new DualNasStatus { Ds923 = "ready", Ds918 = "syncing" };
                    break;
                case "complete":
                    order.Status = "done";
                    order.DoneAt = Tick();
                    break;
                case "done-at":
                    order.DoneAt = (long)body["done_at"]!;
                    break;
                case "reopen":
                    order.Status = "pending";
                    order.SeenAt = null;
                    break;
                case "cancel":
                    order.Status = "cancelled";
                    break;
                default:
                    _data.Orders.Remove(order);
                    if (cancelFirst && order.Status != "cancelled")
                    {
                        order.Status = "cancelled"; // cancelled, then deleted: two revisions
                        order.Revision++;
                    }
                    break;
            }
            order.Revision++;
            order.UpdatedAt = Tick();
            string? wave = action switch
            {
                "replace-file" => "file_replaced",
                "change-printer" or "batch/change-printer" => "printer_changed",
                "reopen" => "reopened",
                "patch" when order.PerformerUsername != performer => "reassigned",
                "patch" when PrintSpec(order) != spec => "spec_changed",
                _ => null,
            };
            if (action == "publish" || (published && wave is not null))
            {
                order.SeenAt = null;
                order.DeliverySeq = (order.DeliverySeq ?? 0) + 1;
                order.LastDispatchedAt = order.UpdatedAt;
                order.DeliverySummary = OfficeQaDataset.SummaryWithoutPc(order, wave);
            }
            else if (order.Status == "cancelled" || order.DeliverySummary is { TargetDeviceCount: 0 })
            {
                order.DeliverySummary = OfficeQaDataset.SummaryWithoutPc(order, order.DeliverySummary?.WaveReason);
            }
            if (action is "complete" or "done-at" or "reopen" or "cancel" or "soft-delete")
            {
                MarkReports(order.Id, monthBefore, order.Status == "done" ? MonthOf(order.DoneAt) : null);
            }
        }

        /// <summary>The fields whose change is a new delivery wave, as print_spec_changed of the server.</summary>
        private static string PrintSpec(OrderListItemResponse o) =>
            string.Join("|", o.MaterialId, o.WidthMm, o.HeightMm, o.Quantity, string.Join(",", o.PostProcessIds.OrderBy(id => id)));

        private static bool IsDraft(OrderRecord o) => o.Status == "pending" && o.PublishedAt is null;

        private static bool IsLive(OrderRecord o) => o.Status == "pending" && o.PublishedAt is not null;

        /// <summary>What the server refuses for the whole request, before it reads any order.</summary>
        private void RequireRequest(string action, JsonObject body)
        {
            if (!Rules.TryGetValue(action, out (Func<OrderRecord, bool> Allowed, Reason Reason) rule))
            {
                throw new BridgeException(404, "not_found");
            }
            if (_me.RoleCode == "operator" && action != "complete")
            {
                throw new BridgeException(403, "forbidden_role");
            }
            if (rule.Reason == Reason.Always)
            {
                RequireReason(body);
            }
        }

        private void RequireReason(JsonObject body)
        {
            string? code = (string?)body["reason_code"];
            if ((_me.RoleCode == "coordinator" && string.IsNullOrEmpty(code)) ||
                (code == "custom" && ((string?)body["reason_text"] ?? string.Empty).Count(char.IsLetterOrDigit) < 5))
            {
                throw new BridgeException(400, "validation_failed");
            }
            if (_me.RoleCode != "manager" && code == "manager_override")
            {
                throw new BridgeException(403, "forbidden_role");
            }
        }

        private OrderListItemResponse Create(JsonObject fields, string source, string? relPath)
        {
            long now = Tick();
            var order = new OrderListItemResponse
            {
                Id = _nextId,
                Code = $"PW-{OfficeQaDataset.DefaultAnchorDay.Year}-{_nextId:000000}",
                AssigneeUsername = _me.Username,
                AssigneeDisplayName = _me.DisplayName,
                PathSourceType = relPath is null ? null : source, // as the server: no file, no source
                DropzoneRelPath = source == "dropzone" ? relPath : null,
                FileRelPath = source == "manual" ? relPath : null,
                FileGeneration = relPath is not null && source == "manual" ? $"qa-gen-{_nextId}" : null,
                Revision = 1,
                CreatedAt = now,
                UpdatedAt = now,
                NasStatus = new DualNasStatus { Ds923 = "in_dropzone" },
            };
            _nextId++;
            order.ThumbKey = relPath is null ? null : ThumbKey(order);
            CopyFields(order, fields);
            _data.Orders.Insert(0, order);
            if (_dropzone.Find(f => f.RelPath == order.DropzoneRelPath) is DropzoneFileItem file)
            {
                file.State = "attached";
                file.AttachedOrderCode = order.Code;
            }
            return order;
        }

        private OrderListItemResponse Duplicate(OrderListItemResponse source, string? receivedDate)
        {
            JsonObject fields = JsonSerializer.SerializeToNode(source)!.AsObject();
            fields["received_date"] = receivedDate ?? source.ReceivedDate;
            return Create(fields, source.PathSourceType ?? "dropzone", null);
        }

        /// <summary>Copies the draft fields a request sends; names and area follow the IDs and sizes.</summary>
        private void CopyFields(OrderListItemResponse order, JsonObject body)
        {
            DraftInput d = body.Deserialize<DraftInput>() ?? new DraftInput();
            order.CustomerName = d.CustomerName ?? order.CustomerName;
            order.PerformerUsername = d.PerformerUsername ?? order.PerformerUsername;
            order.PerformerDisplayName = d.PerformerDisplayName ?? order.PerformerDisplayName;
            order.ReceivedDate = d.ReceivedDate ?? order.ReceivedDate;
            order.ExpectedDeliveryAt = body.ContainsKey("expected_delivery_at") ? d.ExpectedDeliveryAt : order.ExpectedDeliveryAt;
            order.PrinterId = d.PrinterId ?? order.PrinterId;
            order.MaterialId = body.ContainsKey("material_id") ? d.MaterialId : order.MaterialId;
            order.WidthMm = d.WidthMm ?? order.WidthMm;
            order.HeightMm = d.HeightMm ?? order.HeightMm;
            order.Quantity = d.Quantity ?? order.Quantity;
            order.Notes = d.Notes ?? order.Notes;
            order.PostProcessIds = d.PostProcessIds ?? order.PostProcessIds;
            order.AreaMm2 = order.WidthMm * order.HeightMm * order.Quantity;
            PrinterRecord? printer = _data.Printers.Find(p => p.Id == order.PrinterId);
            order.PrinterCode = printer?.Code;
            order.PrinterName = printer?.Name;
            order.MaterialName = _data.Materials.Find(m => m.Id == order.MaterialId)?.Name;
        }

        private HttpResponseMessage Stage(List<string> paths)
        {
            var response = new StageDropzoneFilesResponse
            {
                AlreadyPresent = paths.Where(p => _dropzone.Any(f => f.RelPath == p)).ToList(),
            };
            response.Added = paths.Except(response.AlreadyPresent).ToList();
            _dropzone.InsertRange(0, response.Added.Select(p => DropzoneItem(p, "ready", null)));
            response.Items = _dropzone;
            return Json(200, response);
        }

        private HttpResponseMessage Unstage(List<string> paths)
        {
            var response = new RemoveDropzoneFilesResponse
            {
                SkippedAttached = _dropzone.Where(f => paths.Contains(f.RelPath) && f.State == "attached").Select(f => f.RelPath).ToList(),
            };
            response.Removed = _dropzone.Select(f => f.RelPath).Intersect(paths).Except(response.SkippedAttached).ToList();
            _dropzone.RemoveAll(f => response.Removed.Contains(f.RelPath));
            response.Items = _dropzone;
            return Json(200, response);
        }

        private DropzoneFileItem DropzoneItem(string relPath, string state, string? orderCode) => new()
        {
            RelPath = relPath,
            SizeBytes = 4_194_304,
            ModifiedAt = _nowMs - 3_600_000,
            State = state,
            AttachedOrderCode = orderCode,
            AddedAt = _nowMs - 1_800_000,
            AddedByDisplayName = _me.DisplayName,
            ThumbKey = "qa-dz-" + unchecked((uint)Hash(relPath)).ToString(CultureInfo.InvariantCulture),
        };

        private static OrderDetailResponse DetailOf(OrderListItemResponse o)
        {
            var detail = new OrderDetailResponse { Order = o, FileGeneration = o.FileGeneration, PostProcessIds = o.PostProcessIds, NasStatus = o.NasStatus, DeliverySummary = o.DeliverySummary, MyDelivery = o.MyDelivery };
            void Event(string type, string username, string displayName, long at) => detail.Events.Add(new OrderEventRecord
            {
                Id = o.Id * 10 + detail.Events.Count,
                OrderId = o.Id,
                EventType = type,
                ActorUsername = username,
                ActorDisplayName = displayName,
                AfterJson = "{}",
                CreatedAt = at,
            });
            Event("draft_created", o.AssigneeUsername, o.AssigneeDisplayName, o.CreatedAt);
            if (o.PublishedAt is long published)
            {
                Event("published", o.AssigneeUsername, o.AssigneeDisplayName, published);
                detail.FileVersions.Add(new OrderFileVersionRecord
                {
                    Id = o.Id,
                    OrderId = o.Id,
                    VersionNo = o.FileVersion,
                    PathSourceType = o.PathSourceType ?? "dropzone",
                    FileName = Path.GetFileName(o.FileRelPath ?? string.Empty),
                    FileRelPath = o.FileRelPath ?? string.Empty,
                    PublishedAt = published,
                    PublishedByDisplayName = o.AssigneeDisplayName,
                    ThumbKey = o.ThumbKey,
                });
            }
            if (o.DoneAt is long done)
            {
                Event("completed", o.PerformerUsername ?? o.AssigneeUsername, o.PerformerDisplayName ?? o.AssigneeDisplayName, done);
            }
            else if (o.Status == "cancelled")
            {
                Event("cancelled", o.AssigneeUsername, o.AssigneeDisplayName, o.UpdatedAt);
            }
            return detail;
        }

        private static HttpResponseMessage Page(IEnumerable<OrderListItemResponse> rows, Dictionary<string, string> query)
        {
            int offset = query.TryGetValue("cursor", out string? cursor) ? int.Parse(cursor, CultureInfo.InvariantCulture) : 0;
            int limit = int.Parse(query["limit"], CultureInfo.InvariantCulture);
            List<OrderListItemResponse> page = rows.Skip(offset).Take(limit + 1).ToList();
            return Json(200, new OrderListResponse
            {
                Items = page.Take(limit).ToList(),
                NextCursor = page.Count > limit ? (offset + limit).ToString(CultureInfo.InvariantCulture) : null,
            });
        }

        private OrderListItemResponse Find(long id) => Visible().FirstOrDefault(o => o.Id == id) ?? throw new BridgeException(404, "order_not_found");

        private static void RequireRevision(OrderRecord order, long revision)
        {
            if (order.Revision != revision)
            {
                throw new BridgeException(409, "revision_conflict");
            }
        }

        private long Tick() => _nowMs += 1000;

        private static string ThumbKey(OrderRecord o) => $"qa-{o.Id}-{o.FileVersion}";

        private static DateTime Day(string value) => DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static List<string> Strings(JsonObject body, string name) => body[name]!.AsArray().Select(n => (string)n!).ToList();

        private static int Hash(string value) => value.Aggregate(17, (h, c) => unchecked(h * 31 + c));

        /// <summary>A flat colour per key is enough to see which image belongs to which order.</summary>
        private static HttpResponseMessage Image(string key)
        {
            int hash = Hash(key);
            using var bitmap = new Bitmap(320, 240);
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.FromArgb(96 + (hash & 0x7F), 96 + ((hash >> 7) & 0x7F), 96 + ((hash >> 14) & 0x7F)));
            }
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Jpeg);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return response;
        }

        private static HttpResponseMessage Json<T>(int status, T payload) => new((HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
    }
}
