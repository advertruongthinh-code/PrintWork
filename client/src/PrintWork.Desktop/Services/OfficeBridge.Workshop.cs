using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    /// <summary>
    /// Workshop routes for operators (spec item 12): board, completion queue, file readiness and alerts. Active only between OpenWorkshop and
    /// CloseWorkshop, because the WPF Workshop shell keeps its own copy of the same queue file until Lat 3b.
    /// </summary>
    internal sealed partial class OfficeBridge
    {
        private readonly WorkshopDeliveryService? _workshop;
        private readonly OrderTable _board;
        private readonly Dictionary<string, Func<Call, Task<LocalResponse>>> _workshopRoutes;
        private readonly Dictionary<long, WorkshopFileReadinessEventArgs> _files = new();
        private readonly object _cacheLock = new();
        /// <summary>Taken before _lock: attaching one session's scope and detaching another's never interleave.</summary>
        private readonly object _scopeLock = new();
        /// <summary>Last working set of this account, from the server or its saved copy: with the details, all a completion may pin.</summary>
        private IReadOnlyList<OrderListItemResponse> _boardRows = Array.Empty<OrderListItemResponse>();
        private Dictionary<long, OrderDetailResponse> _details = new();
        private long _boardGeneration;
        /// <summary>The server's rows were read once in this session: later arrivals are news.</summary>
        private bool _boardRead;
        private string? _workshopSession;
        private Guid _workshopDeployment;
        private string _workshopUser = string.Empty;
        private bool _legacyOutbox;
        private Task _boardAck = Task.CompletedTask;
        private CancellationTokenSource? _ackRetry;
        private volatile bool _offline;
        private volatile bool _waitingRoute;
        private volatile WorkshopWatcherState _watcher;
        private string? _shareRoot;
        private volatile bool _shareServed;

        /// <summary>Orders to print that joined the board after its first load of the session, not the ones already there.</summary>
        public event Action<IReadOnlyList<OrderListItemResponse>>? NewOrders;

        internal static string NewOrdersText(ILocalizationProvider loc, IReadOnlyList<OrderListItemResponse> orders) => orders.Count == 1
            ? loc.Format(LocalizationKeys.KanbanNewOrder, string.Join(" \u2014 ", new[] { orders[0].Code, orders[0].CustomerName }.Where(s => !string.IsNullOrWhiteSpace(s))))
            : loc.Format(LocalizationKeys.KanbanNewOrders, orders.Count);

        private bool OwnsWorkshop
        {
            get
            {
                lock (_lock)
                {
                    return _workshopSession is not null && _workshopSession == _session;
                }
            }
        }

        private Dictionary<string, Func<Call, Task<LocalResponse>>> WorkshopRoutes() => new(StringComparer.Ordinal)
        {
            ["GET workshop/board"] = BoardAsync,
            ["GET workshop/outbox"] = _ => Task.FromResult(OutboxReply()),
            ["POST workshop/outbox/{id}/dismiss"] = c => Task.FromResult(DismissConflict(c)),
            ["GET orders"] = CalendarAsync,
            ["GET orders/{id}"] = WorkshopDetailAsync,
            ["GET orders/{id}/thumbnail"] = OrderImageAsync,
            ["POST orders/{id}/seen"] = SeenAsync,
            ["POST orders/{id}/complete"] = c => CompleteWorkshopAsync(c, new[]
            {
                new BatchRevisionItem { Id = c.Id, ExpectedRevision = Read<CompleteRequest>(c.Request, "expected_revision").ExpectedRevision },
            }),
            ["POST orders/batch/complete"] = c => CompleteWorkshopAsync(c, Read<BatchRevisionItemsRequest>(c.Request, "items").Items),
            ["GET catalogs"] = WorkshopCatalogsAsync,
            ["POST smb/open"] = _routes["POST smb/open"],
            ["POST smb/reveal"] = _routes["POST smb/reveal"],
            ["GET ui-layout"] = _routes["GET ui-layout"],
            ["PUT ui-layout"] = _routes["PUT ui-layout"],
            ["DELETE ui-layout"] = _routes["DELETE ui-layout"],
        };

        // ---- ownership -----------------------------------------------------------------------------------------------

        /// <summary>The Web window is about to show this operator's shell: queue file and folder watcher belong to this side from now on.</summary>
        public void OpenWorkshop()
        {
            if (_workshop is null || CurrentActor() is not ActorInfo { RoleCode: "operator" } actor || OwnsWorkshop ||
                _api.SessionDeploymentId is not Guid deployment || _api.SessionId is not long sessionId)
            {
                return;
            }
            string session = _session;
            OrdersCacheSnapshot saved = _store.LoadOrdersCache(deployment, actor.Username);
            lock (_scopeLock)
            {
                _shareRoot = _native.WatchedRoot(_store.LoadConfig().WorkshopUncRoot);
                _shareServed = false;
                _workshop.AttachScope(deployment, sessionId, actor.Username);
                _workshop.ConfigureWorkshopRoot(null); // keeps the orders to watch until WatchShare
                lock (_lock)
                {
                    if (_session.Length != 0 && _session == session)
                    {
                        _workshopSession = session;
                        _workshopDeployment = deployment;
                        _workshopUser = actor.Username;
                        _legacyOutbox = _store.HasLegacyOfflineOutbox(actor.Username);
                        _boardRows = saved.Items ?? new List<OrderListItemResponse>();
                        _details = saved.CachedOrderDetails ?? new Dictionary<long, OrderDetailResponse>();
                        _offline = _waitingRoute = _boardRead = false;
                        return;
                    }
                }
                // Revoked while the files were read: the end of the session found nothing to close yet.
                _workshop.DetachScope();
            }
        }

        /// <summary>A WPF shell takes over, or the session ended: nothing of the operator stays in memory and the queue file is released.</summary>
        public void CloseWorkshop() => CloseWorkshopUnless(null);

        private void CloseWorkshopUnless(string? session)
        {
            lock (_scopeLock)
            {
                lock (_lock)
                {
                    if (_workshopSession is null || _workshopSession == session)
                    {
                        return;
                    }
                    _workshopSession = null;
                    _workshopUser = string.Empty;
                    _boardRows = Array.Empty<OrderListItemResponse>();
                    _details = new Dictionary<long, OrderDetailResponse>();
                    _files.Clear();
                    _board.Store.Reset();
                    _watcher = WorkshopWatcherState.Idle;
                }
                StopAckRetry();
                _workshop?.DetachScope();
            }
        }

        /// <summary>The workshop folder was changed in the settings.</summary>
        public void WorkshopRootChanged()
        {
            lock (_scopeLock)
            {
                if (OwnsWorkshop)
                {
                    _shareRoot = _native.WatchedRoot(_store.LoadConfig().WorkshopUncRoot);
                    if (_shareServed)
                    {
                        _workshop!.ConfigureWorkshopRoot(_shareRoot);
                    }
                }
            }
        }

        /// <summary>
        /// The folder is touched only while the server accepts this network: elsewhere its address may be a stranger's, who is offered the
        /// Windows login. The watched orders stay; all their files are checked when it starts again.
        /// </summary>
        private void WatchShare(bool served)
        {
            lock (_scopeLock)
            {
                if (!OwnsWorkshop || _shareServed == served)
                {
                    return;
                }
                _shareServed = served;
                _workshop!.ConfigureWorkshopRoot(served ? _shareRoot : null);
                if (served)
                {
                    return;
                }
                _watcher = WorkshopWatcherState.Idle;
            }
            AnnounceNasStatus();
        }

        // ---- board and calendar --------------------------------------------------------------------------------------

        private async Task<LocalResponse> BoardAsync(Call c)
        {
            OrderSnapshot? snap = await WorkshopRowsAsync(_board, OrderSnapshotScope.Workshop, c.Ct).ConfigureAwait(false);
            RequireWorkshop(c);
            IReadOnlyList<OrderListItemResponse> orders = snap?.Items ?? _boardRows;
            WebOrderProjector projector = Projector();
            Dictionary<long, OfflineOutboxItem> queue = QueueByOrder();
            var urgent = new HashSet<long>(_workshop!.UrgentAlertOrderIds);
            List<OrderListItemResponse> shown = orders.Where(o => o.PublishedAt is not null).ToList();
            return LocalResponse.Json(200, new
            {
                generation = snap?.Generation ?? 0,
                complete = snap?.Complete ?? false,
                truncated = snap?.Truncated ?? false,
                unsynced = snap?.Unsynced ?? true,
                offline = snap is null && !_waitingRoute,
                waiting_workshop_route = _waitingRoute || _workshop.IsWaitingWorkshopRoute,
                watcher = _watcher.ToString().ToLowerInvariant(),
                catalogs_unavailable = !CatalogsFresh,
                rows = shown.Select(o =>
                {
                    JsonObject row = JsonSerializer.SerializeToNode(ProjectRow(projector, o), LocalResponse.JsonOptions)!.AsObject();
                    queue.TryGetValue(o.Id, out OfflineOutboxItem? queued);
                    row["printer_id"] = o.PrinterId;
                    row["material_id"] = o.MaterialId;
                    row["updated_at"] = o.UpdatedAt;
                    row["file_state"] = FileCheck(o) is LocalSmbCheckResult check ? JsonNamingPolicy.SnakeCaseLower.ConvertName(check.ToString()) : null;
                    row["urgent"] = urgent.Contains(o.Id);
                    row["can_complete"] = o.Status == "pending" && o.FileVersion >= 1 && queued is null;
                    row["outbox"] = queued is null ? null : JsonSerializer.SerializeToNode(new
                    {
                        state = queued.SyncState,
                        client_op_id = queued.ClientOpId,
                        queued_at_ms = queued.QueuedAtMs,
                        last_error = queued.LastError,
                    });
                    return row;
                }).ToList(),
                outbox = OutboxCounts(),
                hidden_alert_order_ids = _workshop.GetHiddenUrgentAlertIds(shown.Select(o => o.Id)),
                printers = _catalogs.Printers.Where(p => p.Active).Select(p => p.Name).ToList(),
            });
        }

        private async Task<LocalResponse> CalendarAsync(Call c)
        {
            OrderSnapshot snap = await WorkshopRowsAsync(_all, OrderSnapshotScope.All, c.Ct).ConfigureAwait(false) ??
                new OrderSnapshot(OrderSnapshotScope.All, 0, _boardRows, truncated: false, unsynced: true);
            RequireWorkshop(c);
            WebOrderListResponse web = WebList(_all, snap);
            WebOrderProjector projector = Projector();
            web.Rows = snap.Items.Where(o => o.PublishedAt is not null).Select(o => ProjectRow(projector, o)).ToList();
            return LocalResponse.Json(200, web);
        }

        /// <summary>Null when the server cannot be reached or refuses this network: the caller then shows the saved rows.</summary>
        private async Task<OrderSnapshot?> WorkshopRowsAsync(OrderTable table, OrderSnapshotScope scope, CancellationToken ct)
        {
            if (_offline && !_live)
            {
                // The 15 s fallback poll keeps trying; a page must not wait for a dead route on every read.
                return null;
            }
            try
            {
                if (_waitingRoute && await _api.RecoverFromNetworkZoneForbiddenAsync(null, ct).ConfigureAwait(false) is not null)
                {
                    WatchShare(true);
                }
                OrderSnapshot snap = await LoadTableAsync(table, scope, ct).ConfigureAwait(false);
                _offline = _waitingRoute = false;
                return snap;
            }
            catch (Exception ex) when (IsAway(ex))
            {
                NoteBoardFailure(ex);
                UseSavedCatalogs();
                return null;
            }
        }

        private static bool IsAway(Exception ex) => ApiClient.IsTransientNetworkOrGatewayError(ex) || ApiClient.IsNetworkZoneForbidden(ex);

        private void NoteBoardFailure(Exception ex)
        {
            bool zone = ApiClient.IsNetworkZoneForbidden(ex);
            if (!OwnsWorkshop || !IsAway(ex) || (zone ? _waitingRoute : _offline))
            {
                return;
            }
            _waitingRoute = zone;
            _offline = !zone;
            RefreshSoon(_board.Id);
        }

        /// <summary>The event connection or any request was refused for its network zone.</summary>
        public void OnNetworkZoneRejected()
        {
            WatchShare(false);
            if (OwnsWorkshop && !_waitingRoute)
            {
                _waitingRoute = true;
                RefreshSoon(_board.Id);
            }
        }

        /// <summary>New rows of the working set: saved for an offline start, and their files are watched.</summary>
        private void KeepBoard(OrderTable table, OrderSnapshot snap)
        {
            if (table != _board)
            {
                return;
            }
            var arrived = new List<OrderListItemResponse>();
            lock (_lock)
            {
                // Current is gone once the workshop closed: late rows never reach the next operator.
                if (!OwnsWorkshop || snap.Generation <= _boardGeneration || !ReferenceEquals(_board.Store.Current, snap))
                {
                    return;
                }
                _boardGeneration = snap.Generation;
                if (_boardRead)
                {
                    var known = new HashSet<long>(_boardRows.Select(o => o.Id));
                    arrived.AddRange(snap.Items.Where(o => o.Status == "pending" && o.PublishedAt is not null && !known.Contains(o.Id)));
                }
                _boardRead = true;
                _boardRows = snap.Items;
                var ids = new HashSet<long>(snap.Items.Select(o => o.Id));
                foreach (long gone in _files.Keys.Where(id => !ids.Contains(id)).ToList())
                {
                    _files.Remove(gone);
                }
                foreach (long gone in _details.Keys.Where(id => !ids.Contains(id)).ToList())
                {
                    _details.Remove(gone);
                }
                _offline = _waitingRoute = false;
            }
            SaveBoard();
            _workshop!.UpdateObservedOrders(snap.Items
                .Where(o => o.Status == "pending" && o.PublishedAt is not null && !string.IsNullOrWhiteSpace(o.FileRelPath))
                .Select(o => new ObservedWorkshopOrder(o.Id, o.FileRelPath!, o.FileVersion, o.FileGeneration, o.PrinterId)).ToList());
            WatchShare(true);
            _boardAck = AckRowsAsync(snap.Items);
            if (arrived.Count != 0)
            {
                NewOrders?.Invoke(arrived);
            }
        }

        private void SaveBoard()
        {
            lock (_cacheLock)
            {
                Guid deployment;
                string user;
                var saved = new OrdersCacheSnapshot { CachedAtMs = _clock().ToUnixTimeMilliseconds() };
                lock (_lock)
                {
                    if (!OwnsWorkshop)
                    {
                        return;
                    }
                    deployment = _workshopDeployment;
                    user = _workshopUser;
                    saved.Items = _boardRows.ToList();
                    saved.CachedOrderDetails = new Dictionary<long, OrderDetailResponse>(_details);
                }
                try
                {
                    _store.SaveOrdersCache(deployment, user, saved);
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    _store.LogWarning($"Workshop orders could not be saved for offline use: {ex.GetType().Name}");
                }
            }
        }

        /// <summary>Operators: "sync" or "ready" follows the file seen on the workshop NAS once it was checked, before that the server's probe.</summary>
        private WebOrderRow ProjectRow(WebOrderProjector projector, OrderListItemResponse order)
        {
            WebOrderRow row = projector.Project(order);
            if (row.Status is "sync" or "ready" && FileCheck(order) is LocalSmbCheckResult check)
            {
                row.Status = check == LocalSmbCheckResult.Exists ? "ready" : "sync";
            }
            return row;
        }

        private LocalSmbCheckResult? FileCheck(OrderRecord order)
        {
            lock (_lock)
            {
                return _files.TryGetValue(order.Id, out WorkshopFileReadinessEventArgs? file) && file.FileVersion == order.FileVersion &&
                    string.Equals(file.FileRelPath, order.FileRelPath?.Trim(), StringComparison.Ordinal)
                    ? file.Result
                    : null;
            }
        }

        private void OnFileReadiness(object? sender, WorkshopFileReadinessEventArgs e)
        {
            lock (_lock)
            {
                if (!OwnsWorkshop || e.DeploymentId != _api.SessionDeploymentId || e.SessionId != _api.SessionId)
                {
                    return;
                }
                bool same = _files.TryGetValue(e.OrderId, out WorkshopFileReadinessEventArgs? old) && old.Result == e.Result &&
                    old.FileVersion == e.FileVersion && old.FileRelPath == e.FileRelPath && old.FileGeneration == e.FileGeneration;
                _files[e.OrderId] = e;
                if (same)
                {
                    return;
                }
                if (_live && _board.Store.Current is not null)
                {
                    // Only the folder changed: the page re-reads the rows from memory.
                    _board.CheckedAt = _clock();
                }
            }
            RefreshSoon(_board.Id);
        }

        private void OnWatcherState(object? sender, WorkshopWatcherStateChangedEventArgs e)
        {
            if (!OwnsWorkshop || !_shareServed)
            {
                return;
            }
            _watcher = e.State;
            AnnounceNasStatus();
            RefreshSoon(_board.Id);
        }

        // ---- one order -----------------------------------------------------------------------------------------------

        private async Task<LocalResponse> WorkshopDetailAsync(Call c)
        {
            (OrderDetailResponse detail, bool offline) = await ReadWorkshopDetailAsync(c.Id, c.Ct).ConfigureAwait(false);
            // Without a connection the page must not wait for a second dead request.
            bool catalogs = offline ? CatalogsFresh : await TryCatalogsAsync(c.Ct).ConfigureAwait(false);
            RequireWorkshop(c);
            JsonObject json = JsonSerializer.SerializeToNode(detail, LocalResponse.JsonOptions)!.AsObject();
            json["row"] = JsonSerializer.SerializeToNode(ProjectRow(Projector(), OrderSnapshotStore.ToListItem(detail)), LocalResponse.JsonOptions);
            if (!catalogs)
            {
                json["catalogs_unavailable"] = true;
            }
            if (offline)
            {
                json["offline"] = true;
            }
            return LocalResponse.Json(200, json);
        }

        /// <summary>The server's record; without a connection the last one this account read, else what its working set knows.</summary>
        private async Task<(OrderDetailResponse Detail, bool Offline)> ReadWorkshopDetailAsync(long id, CancellationToken ct)
        {
            try
            {
                OrderDetailResponse detail = await _api.GetOrderDetailAsync(id, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (OwnsWorkshop && _boardRows.Any(o => o.Id == id))
                    {
                        _details[id] = detail;
                    }
                }
                SaveBoard();
                return (detail, false);
            }
            catch (Exception ex) when (IsAway(ex))
            {
                NoteBoardFailure(ex);
                lock (_lock)
                {
                    OrderListItemResponse? row = _boardRows.FirstOrDefault(o => o.Id == id);
                    if (row is null)
                    {
                        throw;
                    }
                    // The working set is newer than a detail of an earlier file or revision.
                    return (_details.TryGetValue(id, out OrderDetailResponse? saved) && saved.Order.Revision == row.Revision ? saved : DetailOf(row), true);
                }
            }
        }

        private static OrderDetailResponse DetailOf(OrderListItemResponse row) => new()
        {
            Order = row,
            FileGeneration = row.FileGeneration,
            PostProcessIds = row.PostProcessIds,
            NasStatus = row.NasStatus,
            MyDelivery = row.MyDelivery,
        };

        // ---- completion queue ----------------------------------------------------------------------------------------

        /// <summary>
        /// One card or a batch, both through WorkshopDeliveryService and its durable queue. Everything that gets pinned comes from the rows Core
        /// loaded; the page only names the order and the revision the operator saw.
        /// </summary>
        private async Task<LocalResponse> CompleteWorkshopAsync(Call c, IReadOnlyList<BatchRevisionItem> items)
        {
            if (items.Count is 0 or > OfflineOutboxService.BatchSize || items.Any(i => i.Id <= 0 || i.ExpectedRevision <= 0) ||
                items.Select(i => i.Id).Distinct().Count() != items.Count)
            {
                throw new BridgeException(400, "validation_failed");
            }
            if (!await HasWorkshopRouteAsync(c.Ct).ConfigureAwait(false))
            {
                return LocalResponse.Json(200, new
                {
                    results = items.Select(i => new WorkshopCompleteResultItem
                    {
                        Id = i.Id,
                        Status = WorkshopCompleteResultItem.StatusRejected,
                        ErrorCode = "network_zone_forbidden",
                    }).ToList(),
                });
            }
            var results = new Dictionary<long, WorkshopCompleteResultItem>();
            var verified = new List<OrderDetailResponse>();
            foreach (BatchRevisionItem item in items)
            {
                var result = new WorkshopCompleteResultItem { Id = item.Id, Status = WorkshopCompleteResultItem.StatusRejected };
                results.Add(item.Id, result);
                OrderListItemResponse? order = _boardRows.Concat(_all.Store.Current?.Items ?? Array.Empty<OrderListItemResponse>())
                    .FirstOrDefault(o => o.Id == item.Id && o.Revision == item.ExpectedRevision);
                if (order is null)
                {
                    try
                    {
                        order = OrderSnapshotStore.ToListItem(await _api.GetOrderDetailAsync(item.Id, c.Ct).ConfigureAwait(false));
                    }
                    catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                    {
                        result.ErrorCode = ex.ErrorCode;
                        continue;
                    }
                    catch (Exception ex) when (IsAway(ex))
                    {
                        // Nothing verified to pin, so nothing is queued.
                        result.ErrorCode = "server_unreachable";
                        continue;
                    }
                }
                result.CurrentRevision = order.Revision;
                result.CurrentFileVersion = order.FileVersion;
                if (order.Revision != item.ExpectedRevision)
                {
                    result.Status = WorkshopCompleteResultItem.StatusConflict;
                    result.ErrorCode = "revision_conflict";
                }
                else if (order.PathSourceType == "manual" && string.IsNullOrWhiteSpace(order.FileGeneration))
                {
                    result.ErrorCode = "file_missing_for_operation";
                }
                else
                {
                    verified.Add(DetailOf(order));
                }
            }
            if (verified.Count != 0)
            {
                RequireWorkshop(c);
                try
                {
                    WorkshopCompleteResponse sent = await _workshop!.CompleteOrdersBatchAsync(verified, c.Actor.Username, c.Ct).ConfigureAwait(false);
                    foreach (WorkshopCompleteResultItem done in sent.Results.Where(r => results.ContainsKey(r.Id)))
                    {
                        done.CurrentRevision ??= results[done.Id].CurrentRevision;
                        done.CurrentFileVersion ??= results[done.Id].CurrentFileVersion;
                        results[done.Id] = done;
                    }
                }
                finally
                {
                    PushOutbox();
                    RefreshSoon(_board.Id);
                }
                _ = TouchAsync(results.Values.Where(r => r.Status != WorkshopCompleteResultItem.StatusQueued).Select(r => r.Id).ToList());
            }
            return LocalResponse.Json(200, new { results = items.Select(i => results[i.Id]).ToList() });
        }

        /// <summary>False in a network the server refused, after one try to find a route it accepts: there a completion is neither sent nor queued.</summary>
        private async Task<bool> HasWorkshopRouteAsync(CancellationToken ct)
        {
            if (!_waitingRoute && !_workshop!.IsWaitingWorkshopRoute)
            {
                return true;
            }
            try
            {
                if (await _api.RecoverFromNetworkZoneForbiddenAsync(null, ct).ConfigureAwait(false) is null)
                {
                    return false;
                }
            }
            catch (Exception ex) when (IsAway(ex))
            {
                return false;
            }
            _waitingRoute = false;
            WatchShare(true);
            _workshop!.OnWorkshopRouteRecovered();
            return true;
        }

        private LocalResponse DismissConflict(Call c)
        {
            RequireWorkshop(c);
            if (_workshop!.Outbox is not { IsLocked: false })
            {
                throw new BridgeException(409, "offline_outbox_locked");
            }
            if (!_workshop.DismissConflict(c.Id))
            {
                throw new BridgeException(404, "not_found");
            }
            PushOutbox();
            RefreshSoon(_board.Id);
            return OutboxReply();
        }

        private LocalResponse OutboxReply()
        {
            JsonObject json = JsonSerializer.SerializeToNode(OutboxCounts())!.AsObject();
            json["items"] = JsonSerializer.SerializeToNode((_workshop!.Outbox?.Snapshot() ?? new List<OfflineOutboxItem>()).Select(i => new
            {
                order_id = i.OrderId,
                order_code = i.OrderCode,
                state = i.SyncState,
                client_op_id = i.ClientOpId,
                queued_at_ms = i.QueuedAtMs,
                client_completed_at_ms = i.ClientCompletedAtMs,
                retry_count = i.RetryCount,
                last_error = i.LastError,
            }));
            return LocalResponse.Json(200, json);
        }

        private object OutboxCounts()
        {
            OfflineOutboxService? outbox = _workshop!.Outbox;
            List<OfflineOutboxItem> items = outbox?.Snapshot() ?? new List<OfflineOutboxItem>();
            int conflicts = items.Count(i => i.SyncState == OfflineOutboxItem.SyncStateConflict);
            return new
            {
                pending = items.Count - conflicts,
                conflicts,
                locked = outbox?.IsLocked == true,
                suspended = outbox?.IsSuspended == true,
                legacy = _legacyOutbox,
            };
        }

        private void PushOutbox()
        {
            List<OfflineOutboxItem> items = _workshop?.Outbox?.Snapshot() ?? new List<OfflineOutboxItem>();
            int conflicts = items.Count(i => i.SyncState == OfflineOutboxItem.SyncStateConflict);
            Push?.Invoke("local.outbox", new { pending = items.Count - conflicts, conflicts });
        }

        /// <summary>A conflict hides a pending entry of the same order.</summary>
        private Dictionary<long, OfflineOutboxItem> QueueByOrder() => (_workshop!.Outbox?.Snapshot() ?? new List<OfflineOutboxItem>())
            .GroupBy(i => i.OrderId)
            .ToDictionary(g => g.Key, g => g.FirstOrDefault(i => i.SyncState == OfflineOutboxItem.SyncStateConflict) ?? g.First());

        // ---- connection ----------------------------------------------------------------------------------------------

        private async Task OnWorkshopStreamReadyAsync(ActorInfo actor, ServerEventMessage ev, CancellationToken ct)
        {
            string session = _session;
            try
            {
                WorkshopStreamReadyResult ready = await _workshop!.OnStreamReadyAsync(actor.Username, ev.AlertThroughEventId, LoadBoardAsync, ct).ConfigureAwait(false);
                if (_session != session)
                {
                    return;
                }
                PushAlerts(session, ready.Alerts.NewAlerts);
            }
            finally
            {
                // Also when the alerts failed: their mark stays for the next connection, the rows must not.
                if (OwnsWorkshop && _session == session)
                {
                    PushOutbox();
                    await ReloadBoardAsync().ConfigureAwait(false);
                    RetryAcksLater();
                }
            }
        }

        private async Task PollWorkshopAsync()
        {
            await SyncQueuesAsync().ConfigureAwait(false);
            await ReloadBoardAsync().ConfigureAwait(false);
        }

        private async Task AckRowsAsync(IReadOnlyList<OrderListItemResponse> rows)
        {
            await _workshop!.AckReceivedAsync(rows).ConfigureAwait(false);
            RetryAcksLater();
        }

        /// <summary>Acks that failed go out again after 15 s, the pace of the fallback poll, also while the stream is up. One try waits at most.</summary>
        private void RetryAcksLater()
        {
            if (_workshop?.HasWaitingAcks != true)
            {
                return;
            }
            CancellationTokenSource turn;
            lock (_lock)
            {
                if (_workshopSession is null || _ackRetry is not null)
                {
                    return;
                }
                turn = _ackRetry = new CancellationTokenSource();
            }
            _ = RetryAsync(turn);
        }

        private async Task RetryAsync(CancellationTokenSource turn)
        {
            try
            {
                await _delay(TimeSpan.FromSeconds(15), turn.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (!turn.IsCancellationRequested)
            {
                await SyncQueuesAsync().ConfigureAwait(false);
            }
        }

        private void StopAckRetry()
        {
            CancellationTokenSource? turn;
            lock (_lock)
            {
                (turn, _ackRetry) = (_ackRetry, null);
            }
            turn?.Cancel();
        }

        /// <summary>What waits on this PC goes out: marks, then completions.</summary>
        private async Task SyncQueuesAsync()
        {
            StopAckRetry();
            try
            {
                if (_workshop!.Outbox?.PendingInOrder().Count > 0 || _workshop.HasWaitingAcks)
                {
                    await _api.GetMeAsync().ConfigureAwait(false);
                    _workshop.ResumeAcks();
                    await _workshop.FlushSeenAcksAsync().ConfigureAwait(false);
                    await _workshop.AckReceivedAsync(_boardRows).ConfigureAwait(false);
                    await _workshop.FlushOutboxAsync().ConfigureAwait(false);
                    PushOutbox();
                }
            }
            catch (Exception ex)
            {
                _store.LogWarning($"Workshop queue sync failed: {ex.GetType().Name}");
            }
            RetryAcksLater();
        }

        /// <summary>Done when the rows are kept on this PC and their ack was tried.</summary>
        private async Task LoadBoardAsync()
        {
            await EnsureCatalogsAsync(CancellationToken.None).ConfigureAwait(false);
            if (await SharedLoadAsync(_board, OrderSnapshotScope.Workshop, CancellationToken.None).ConfigureAwait(false) is OrderSnapshot snap)
            {
                Announce(_board, snap);
                MarkLoaded(_board, snap);
            }
            await _boardAck.ConfigureAwait(false);
        }

        /// <summary>Also loads the first working set while no page asked for it: the folder watcher needs the orders of a minimized start.</summary>
        private async Task ReloadBoardAsync()
        {
            try
            {
                if (_waitingRoute)
                {
                    await _api.RecoverFromNetworkZoneForbiddenAsync(null).ConfigureAwait(false);
                }
                if (_board.Store.Current is not null)
                {
                    ReloadTables();
                    return;
                }
                await LoadBoardAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _store.LogWarning($"Workshop board load failed: {ex.GetType().Name}");
                NoteBoardFailure(ex);
            }
        }

        // ---- catalogs and layout -------------------------------------------------------------------------------------

        private async Task<LocalResponse> WorkshopCatalogsAsync(Call c)
        {
            try
            {
                return await CatalogsAsync(c).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsAway(ex))
            {
                UseSavedCatalogs();
                return CatalogReply();
            }
        }

        private void UseSavedCatalogs()
        {
            if (_catalogs.Printers.Count == 0 && _catalogs.PostProcesses.Count == 0)
            {
                CatalogCacheSnapshot saved = _store.LoadCatalogsCache();
                _catalogs.SetSnapshot(saved.Printers, saved.Materials, saved.PostProcesses, new Dictionary<long, List<long>>());
            }
        }

        /// <summary>The document is current and this side still holds the workshop of the caller.</summary>
        private void RequireWorkshop(Call c)
        {
            RequireCurrent(c);
            if (CurrentActor()?.Username != c.Actor.Username || !OwnsWorkshop)
            {
                throw new BridgeException(401, "session_expired");
            }
        }

        /// <summary>The Kanban choices, six of them shared with the WPF shell in the same per-account file; all eight are sent together.</summary>
        private sealed class KanbanLayout
        {
            private const int MaxIds = 200;

            [JsonPropertyName("group_by")]
            public string? GroupBy { get; set; }

            [JsonPropertyName("sort_by")]
            public string? SortBy { get; set; }

            [JsonPropertyName("sort_direction")]
            public string? SortDirection { get; set; }

            [JsonPropertyName("collapsed_columns")]
            public List<string?>? CollapsedColumns { get; set; }

            [JsonPropertyName("collapsed_groups")]
            public List<string?>? CollapsedGroups { get; set; }

            [JsonPropertyName("pinned_order_ids")]
            public List<long>? PinnedOrderIds { get; set; }

            [JsonPropertyName("card_mode")]
            public string? CardMode { get; set; }

            [JsonPropertyName("card_modes")]
            public List<CardModeEntry?>? CardModes { get; set; }

            [JsonIgnore]
            public bool IsValid => GroupBy is "none" or "printer" or "material" or "customer" &&
                SortBy is WorkshopKanbanProjector.Updated or WorkshopKanbanProjector.Delivery or WorkshopKanbanProjector.Area &&
                SortDirection is UiPreferences.SortAscending or UiPreferences.SortDescending &&
                CollapsedColumns?.All(k => k is not null && WorkshopKanbanProjector.LaneKeys.Contains(k)) == true &&
                CollapsedGroups is { Count: <= MaxIds } && CollapsedGroups.All(k => k is { Length: > 0 and <= 300 }) &&
                PinnedOrderIds is { Count: <= MaxIds } &&
                UiPreferences.IsCardMode(CardMode) && CardModes?.All(m => m is { IsValid: true }) == true; // the store keeps the newest ones

            public static KanbanLayout From(UiPreferences prefs) => new()
            {
                GroupBy = prefs.KanbanGroupBy,
                SortBy = prefs.KanbanSortBy,
                SortDirection = prefs.KanbanSortDirection,
                CollapsedColumns = prefs.KanbanCollapsedColumns.ToList<string?>(),
                CollapsedGroups = prefs.KanbanCollapsedGroups.ToList<string?>(),
                PinnedOrderIds = prefs.KanbanPinnedOrderIds.Select(id => long.TryParse(id, out long n) ? n : 0).Where(n => n > 0).ToList(),
                CardMode = prefs.KanbanCardMode,
                CardModes = prefs.KanbanCardModes.ToList<CardModeEntry?>(),
            };

            public void CopyTo(UiPreferences prefs)
            {
                prefs.KanbanGroupBy = GroupBy!;
                prefs.KanbanSortBy = SortBy!;
                prefs.KanbanSortDirection = SortDirection!;
                prefs.KanbanCollapsedColumns = CollapsedColumns!.Select(k => k!).ToList();
                prefs.KanbanCollapsedGroups = CollapsedGroups!.Select(k => k!).ToList();
                prefs.KanbanPinnedOrderIds = PinnedOrderIds!.Select(WorkshopKanbanProjector.OrderKey).ToList();
                prefs.KanbanCardMode = CardMode!;
                prefs.KanbanCardModes = CardModes!.Select(m => m!).ToList();
            }
        }
    }
}
