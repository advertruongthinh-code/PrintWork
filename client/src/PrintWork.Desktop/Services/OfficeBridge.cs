using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;

namespace PrintWork.Desktop.Services
{
    /// <summary>Windows dialogs and Explorer behind the bridge; App runs them on the UI thread, --qa --mock answers without a window.</summary>
    internal sealed class OfficeNative
    {
        /// <summary>Suggested file name in, chosen .xlsx path out (overwrite already confirmed), null when cancelled.</summary>
        public Func<string, Task<string?>> PickSavePath { get; set; } = _ => Task.FromResult<string?>(null);
        /// <summary>Initial folder in, chosen files out, null when cancelled.</summary>
        public Func<string, Task<IReadOnlyList<string>?>> PickFiles { get; set; } = _ => Task.FromResult<IReadOnlyList<string>?>(null);
        public Func<VerifiedSmbTarget, SmbOpenMode, CancellationToken, Task<SmbOpenResult>> Open { get; set; } =
            (_, _, _) => Task.FromResult(SmbOpenResult.SmbUnreachable);
        /// <summary>Configured workshop folder in, folder to watch out: QA and tests name a local one, so no run of theirs touches a NAS.</summary>
        public Func<string, string> WatchedRoot { get; set; } = root => root;
    }

    /// <summary>
    /// Business routes of /local/api (spec items 12 and 14) and the server event relay. LocalWebHost already ran the section 1 checks;
    /// rights, reason codes and batch limits stay with the server. Office roles and operators have separate route tables:
    /// orders and the shared parts are here, the Workshop, report and administration routes in the other files of this class.
    /// </summary>
    internal sealed partial class OfficeBridge
    {
        /// <summary>Approved cap of concurrent image requests, so slow thumbnails cannot take the 32 connections from REST.</summary>
        public const int MaxConcurrentImages = 6;
        /// <summary>Orders read at once after an event; all Office PCs hear the same event together.</summary>
        public const int MaxConcurrentReads = 6;
        private static readonly HashSet<string> LayoutTableIds = new(StringComparer.Ordinal)
        {
            "orders", "calendar-agenda", "report-items", "report-snapshots", "archive-list", "archive-orders",
            "catalog-printers", "catalog-finishes", "sessions", "ad-mapping",
        };
        /// <summary>An image waits this long for the server queue, then answers 503 so the browser socket is free again.</summary>
        public static readonly TimeSpan ImageWait = TimeSpan.FromSeconds(5);
        private readonly ApiClient _api;
        private readonly LocalConfigStore _store;
        private readonly Func<ActorInfo?> _actor;
        private readonly AlertCatchUpService _alerts;
        private readonly OfficeDuplicateBatchService _duplicates;
        private readonly ThumbnailFetchScheduler _thumbs;
        private readonly ILocalizationProvider _loc;
        private readonly OfficeNative _native;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Dictionary<string, Func<Call, Task<LocalResponse>>> _routes;
        // One loaded set per route: the table reads its period while the calendar keeps its own All set.
        private readonly OrderTable _period;
        private readonly OrderTable _all;
        private readonly CatalogStore _catalogs = new();
        private readonly SemaphoreSlim _catalogGate = new(1, 1);
        private readonly SemaphoreSlim _images = new(MaxConcurrentImages, MaxConcurrentImages);
        private readonly SemaphoreSlim _dialog = new(1, 1);
        private readonly object _lock = new();
        private readonly HashSet<long> _touched = new();
        private Task _touchWork = Task.CompletedTask;
        private bool _touchRunning;
        private readonly HashSet<string> _refreshPending = new(StringComparer.Ordinal);
        // Moves with every new session and catalog.updated; the catalogs are fresh only when they were read for the current value.
        private long _catalogEpoch;
        private long _catalogsReadFor = -1;
        private volatile bool _live;
        /// <summary>unknown until the first connection attempt of the session ends: a page must not open with a red line.</summary>
        private volatile string _ds923 = "unknown";
        /// <summary>Why the link is down when waiting will not help; null otherwise.</summary>
        private volatile string? _linkError;
        private long _generation;
        private DateTimeOffset _syncLostAt = DateTimeOffset.MinValue;
        private string _session = string.Empty;
        /// <summary>Layout file of the signed-in account; a new session closes the previous one, so a late save cannot reach it.</summary>
        private volatile UiLayoutScope? _layout;
        private readonly object _layoutLock = new();

        public OfficeBridge(ApiClient api, LocalConfigStore store, Func<ActorInfo?> actor, AlertCatchUpService alerts,
            OfficeDuplicateBatchService duplicates, ThumbnailFetchScheduler thumbs, ILocalizationProvider loc, OfficeNative native,
            Func<DateTimeOffset>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null, WorkshopDeliveryService? workshop = null)
        {
            _api = api;
            _store = store;
            _actor = actor;
            _alerts = alerts;
            _duplicates = duplicates;
            _thumbs = thumbs;
            _loc = loc;
            _native = native;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _delay = delay ?? Task.Delay;
            _period = new OrderTable("order-statistics", new OrderSnapshotStore(api, _clock, _delay));
            _all = new OrderTable("orders", new OrderSnapshotStore(api, _clock, _delay));
            _board = new OrderTable("workshop", new OrderSnapshotStore(api, _clock, _delay));
            _reports = new LiveReportExportService(api, _clock);
            _workshop = workshop;
            _routes = new Dictionary<string, Func<Call, Task<LocalResponse>>>(StringComparer.Ordinal)
            {
                ["GET orders"] = c => TableAsync(_all, OrderSnapshotScope.All, c.Ct),
                ["GET order-statistics"] = c => TableAsync(_period, PeriodOf(c.Request), c.Ct),
                ["GET orders/{id}"] = async c => await DetailAsync(200, await _api.GetOrderDetailAsync(c.Id, c.Ct), c.Ct),
                ["POST orders"] = c => WriteAsync(c, 201, _api.CreateManualOrderAsync(Read<CreateManualOrderRequest>(c.Request), c.Ct)),
                ["POST orders/batch-draft"] = CreateDraftsAsync,
                ["PATCH orders/{id}"] = c => WriteAsync(c, 200, _api.PatchOrderAsync(c.Id, Read<OrderPatchRequest>(c.Request, "expected_revision"), c.Ct)),
                ["DELETE orders/{id}"] = c => DeleteAsync(c, _api.DeleteDraftOrderAsync(c.Id, RevisionQuery(c.Request), c.Ct)),
                ["PATCH orders/{id}/done-at"] = EditDoneAtAsync,
                ["POST orders/{id}/publish"] = c => WriteAsync(c, 200,
                    _api.PublishOrderAsync(c.Id, Read<PublishRequest>(c.Request, "expected_revision").ExpectedRevision, c.Ct)),
                ["POST orders/{id}/duplicate"] = c => WriteAsync(c, 201, _api.DuplicateOrderAsync(c.Id, c.Ct)),
                ["POST orders/{id}/replace-file"] = c => WriteAsync(c, 200,
                    _api.ReplaceFileAsync(c.Id, Read<ReplaceFileRequest>(c.Request, "expected_revision", "dropzone_rel_path"), c.Ct), dropzone: true),
                ["POST orders/{id}/change-printer"] = c => WriteAsync(c, 200,
                    _api.ChangePrinterAsync(c.Id, Read<ChangePrinterRequest>(c.Request, "expected_revision", "printer_id"), c.Ct)),
                ["POST orders/{id}/complete"] = CompleteOneAsync,
                ["POST orders/{id}/reopen"] = c => WriteAsync(c, 200, _api.ReopenOrderAsync(c.Id, ReadReason(c.Request), c.Ct)),
                ["POST orders/{id}/cancel"] = c => WriteAsync(c, 200, _api.CancelOrderAsync(c.Id, ReadReason(c.Request), c.Ct)),
                ["POST orders/{id}/soft-delete"] = c => DeleteAsync(c, _api.SoftDeleteOrderAsync(c.Id, ReadReason(c.Request), c.Ct)),
                ["POST orders/{id}/seen"] = SeenAsync,
                ["POST orders/batch/publish"] = c => BatchAsync<BatchRevisionItemsRequest>(c, _api.BatchPublishOrdersAsync),
                ["POST orders/batch/complete"] = CompleteBatchAsync,
                ["POST orders/batch/reopen"] = c => BatchAsync<BatchRevisionItemsRequest>(c, _api.BatchReopenOrdersAsync),
                ["POST orders/batch/cancel"] = c => BatchAsync<BatchRevisionItemsRequest>(c, _api.BatchCancelOrdersAsync),
                ["POST orders/batch/delete-drafts"] = c => BatchAsync<BatchRevisionItemsRequest>(c, _api.BatchDeleteDraftOrdersAsync, dropzone: true),
                ["POST orders/batch/soft-delete"] = c => BatchAsync<BatchRevisionItemsRequest>(c, _api.BatchSoftDeleteOrdersAsync),
                ["POST orders/batch/change-printer"] = c => BatchAsync<BatchChangePrinterRequest>(c, _api.BatchChangePrinterOrdersAsync),
                ["POST orders/batch/patch-fields"] = c => BatchAsync<BatchPatchFieldsRequest>(c, _api.BatchPatchOrderFieldsAsync),
                ["POST orders/batch/duplicate"] = DuplicateBatchAsync,
                ["GET orders/batch/duplicate/pending"] = c => Task.FromResult(
                    LocalResponse.Json(200, new { batches = PendingBatches(_duplicates.Load(c.Actor.Username)) })),
                ["POST orders/batch/duplicate/acknowledge"] = c => Task.FromResult(LocalResponse.Json(200, new
                {
                    batches = PendingBatches(_duplicates.Acknowledge(c.Actor.Username,
                        Read<AcknowledgeRequest>(c.Request, "batch_op_id").BatchOpId)),
                })),
                ["GET orders/{id}/thumbnail"] = OrderImageAsync,
                ["GET dropzone/files"] = async c => LocalResponse.Json(200, await _api.GetDropzoneFilesAsync(c.Ct)),
                ["POST dropzone/files"] = async c => DropzoneChanged(await _api.StageDropzoneFilesAsync(
                    Read<StageDropzoneFilesRequest>(c.Request, "rel_paths").RelPaths, c.Ct)),
                ["POST dropzone/files/remove"] = async c => DropzoneChanged(await _api.RemoveDropzoneFilesAsync(
                    Read<RemoveDropzoneFilesRequest>(c.Request, "rel_paths").RelPaths, c.Ct)),
                ["GET dropzone/files/thumbnail"] = c => ImageAsync(c, new ThumbnailRequest(Query(c.Request, "v"),
                    ThumbnailTargetKind.Dropzone, PriorityOf(c.Request), relPath: Query(c.Request, "rel_path"))),
                ["POST dropzone/pick"] = PickAsync,
                ["GET catalogs"] = CatalogsAsync,
                ["POST smb/open"] = c => SmbAsync(c, SmbOpenMode.Open),
                ["POST smb/reveal"] = c => SmbAsync(c, SmbOpenMode.Reveal),
                ["POST exports/xlsx"] = ExportAsync,
                ["GET ui-layout"] = c => Task.FromResult(LayoutReply(c, _layout!.Load())),
                ["PUT ui-layout"] = c => Task.FromResult(PutLayout(c)),
                ["DELETE ui-layout"] = c =>
                {
                    RequireCurrent(c);
                    return Task.FromResult(LayoutReply(c, _layout!.ResetLayoutToDefaults() ?? throw new BridgeException(409, "stale_window")));
                },
            };
            AddReportRoutes();
            AddTemplateRoutes();
            AddAdminRoutes();
            _workshopRoutes = WorkshopRoutes();
            if (workshop is not null)
            {
                workshop.FileReadinessChanged += OnFileReadiness;
                workshop.WatcherStateChanged += OnWatcherState;
                _api.NetworkZoneRejected += (_, _) => OnNetworkZoneRejected();
            }
        }

        /// <summary>Event name and payload for /local/api/lifecycle/stream.</summary>
        public event Action<string, object>? Push;

        /// <summary>The Web shell can serve the signed-in user: an Office role, or an operator whose Workshop this side has open.</summary>
        public bool HasSession => CurrentActor() is ActorInfo actor && (IsOffice(actor.RoleCode) || OwnsWorkshop);
        private bool HasOfficeSession => CurrentActor() is ActorInfo actor && IsOffice(actor.RoleCode);

        /// <summary>Image GETs come from img elements: no custom headers, window and document in the query (section 1).</summary>
        public static bool IsImagePath(string path) =>
            path == "/local/api/dropzone/files/thumbnail" || Template(path, out _) == "orders/{id}/thumbnail";

        /// <summary>Null when the path is no route of this bridge. <paramref name="isCurrent"/> tells whether the calling document still holds the window.</summary>
        public async Task<LocalResponse?> HandleAsync(LocalRequest r, Func<bool> isCurrent, CancellationToken ct)
        {
            if (r.Path == HelpPath)
            {
                return r.Method == "GET" ? Help(r) : LocalResponse.Error(405, "method_not_allowed");
            }
            string template = Template(r.Path, out long id);
            string key = r.Method + " " + template;
            // The whole archive group checks session and role before it looks for a route (item 14).
            bool archives = r.Path.StartsWith(ArchivePrefix, StringComparison.Ordinal);
            if (!archives && !_routes.ContainsKey(key) && !_workshopRoutes.ContainsKey(key))
            {
                return _routes.Keys.Concat(_workshopRoutes.Keys).Any(k => k.Substring(k.IndexOf(' ') + 1) == template)
                    ? LocalResponse.Error(405, "method_not_allowed")
                    : null;
            }
            ActorInfo actor = CurrentActor() ?? throw new BridgeException(401, "session_expired");
            bool office = IsOffice(actor.RoleCode);
            Func<Call, Task<LocalResponse>>? route = null;
            if (!(office || (OwnsWorkshop && !archives)) ||
                (template.StartsWith("admin/", StringComparison.Ordinal) && actor.RoleCode != "manager") ||
                (!archives && !(office ? _routes : _workshopRoutes).TryGetValue(key, out route)))
            {
                throw new BridgeException(403, "forbidden_role");
            }
            if (route is null)
            {
                return Archives(key, actor);
            }
            try
            {
                return await route(new Call(r, id, actor, isCurrent, ct)).ConfigureAwait(false);
            }
            catch (OrderSnapshotException ex)
            {
                throw ex.ErrorCode switch
                {
                    "stale_view" => new BridgeException(409, "stale_view"),
                    "invalid_export_request" => new BridgeException(400, "validation_failed"),
                    _ => new BridgeException(503, "server_unavailable"),
                };
            }
            catch (DuplicatePendingUnreadableException)
            {
                throw new BridgeException(500, "duplicate_pending_unreadable");
            }
        }

        // ---- server events -------------------------------------------------------------------------------------------

        /// <summary>Call only while the Web shell owns the session, so a WPF shell and the page never both handle one alert.</summary>
        public async Task HandleServerEventAsync(ServerEventMessage ev, CancellationToken ct = default)
        {
            if (CurrentActor() is not ActorInfo actor || !HasSession)
            {
                return;
            }
            bool office = IsOffice(actor.RoleCode);
            try
            {
                List<long> ids = (ev.OrderIds ?? new List<long>()).Concat(ev.OrderId is long one ? new[] { one } : Array.Empty<long>())
                    .Distinct().ToList();
                if (ids.Count != 0)
                {
                    // A month still loading may have been read before this change; CheckReportAsync only sees a finished one.
                    _reports.NoteServerChange();
                }
                switch (ev.Type)
                {
                    case "stream_ready":
                        // A catalog.updated may have been missed before this connection.
                        Interlocked.Increment(ref _catalogEpoch);
                        PushEvent(new ServerEventMessage { Type = "catalog.updated" });
                        await (office ? OnStreamReadyAsync(actor, ev, ct) : OnWorkshopStreamReadyAsync(actor, ev, ct)).ConfigureAwait(false);
                        break;
                    case "orders_changed" when ids.Count == 0 && !office:
                        PushEvent(ev);
                        ReloadTables();
                        break;
                    case "orders_changed" when ids.Count == 0:
                        // Without IDs: a dropzone change, or the operator copy of an event that already carried the IDs.
                        if (ev.TargetUsername is null)
                        {
                            PushEvent(ev);
                            RefreshDropzone();
                        }
                        break;
                    case "order_urgent_alert":
                        if (office
                            ? ev.EventId is not long eventId || _alerts.TryAcceptLive(actor.Username, eventId, ev.AlertKind)
                            : _workshop!.TryAcceptLiveAlert(actor.Username, ev.EventId, ev.AlertKind, ev.OrderId))
                        {
                            PushEvent(ev);
                        }
                        await TouchAsync(ids).ConfigureAwait(false);
                        break;
                    case "orders_changed":
                        // Rows first: a page that re-reads on this event then gets them from memory.
                        await TouchAsync(ids).ConfigureAwait(false);
                        PushEvent(ev);
                        await CheckReportAsync(ids).ConfigureAwait(false);
                        break;
                    case "order_deleted":
                        foreach (OrderTable table in Tables)
                        {
                            if (table.Store.RemoveOrders(ids) is OrderSnapshot snap)
                            {
                                Announce(table, snap);
                            }
                        }
                        ids.ForEach(id => _workshop?.ClearUrgentAlert(id));
                        PushEvent(ev);
                        if (office)
                        {
                            RefreshDropzone();
                            await CheckReportAsync(ids).ConfigureAwait(false);
                        }
                        break;
                    case "catalog.updated":
                        Interlocked.Increment(ref _catalogEpoch);
                        PushEvent(ev);
                        ReloadTables();
                        break;
                }
            }
            catch (Exception ex)
            {
                _store.LogWarning($"Office bridge event {ev.Type} failed: {ex.GetType().Name}");
            }
        }

        /// <summary>Null while a connection is being made: the last known state stays on screen.</summary>
        public void SetLive(bool? state)
        {
            bool live = state == true;
            lock (_lock)
            {
                if (_live && !live)
                {
                    // Events may be missed from here on: exports wait for the next full load.
                    _syncLostAt = _clock();
                }
                _ds923 = live ? "online" : state is null && !_live ? _ds923 : "offline";
                _live = live;
                _linkError = live ? null : _linkError;
            }
            AnnounceNasStatus();
        }

        /// <summary>The route leads to another server group: the page says so until a stream connects again.</summary>
        public void OnDeploymentMismatch()
        {
            _linkError = "deployment_mismatch";
            AnnounceNasStatus();
        }

        /// <summary>DS923+ follows the event connection; DS918+ follows the workshop folder watcher, which only an operator session runs.</summary>
        public void AnnounceNasStatus() => Push?.Invoke("local.nas_status", new
        {
            ds923 = _ds923,
            ds918 = _watcher switch { WorkshopWatcherState.Watching => "online", WorkshopWatcherState.Faulted => "offline", _ => "unknown" },
            error = _linkError,
        });

        /// <summary>A page (re)connected its stream: state it may have missed goes out again, first of all that its session is over.</summary>
        public void OnStreamOpened()
        {
            bool over = CurrentActor() is null;
            AnnounceNasStatus();
            if (over)
            {
                PushEvent(new ServerEventMessage { Type = "session_revoked" });
            }
        }

        /// <summary>15 s fallback poll without a live connection.</summary>
        public void OnFallbackPoll()
        {
            if (HasOfficeSession)
            {
                ReloadTables();
                RefreshDropzone();
            }
            else if (OwnsWorkshop)
            {
                _ = PollWorkshopAsync();
            }
        }

        /// <summary>The server ended a session. A late signal about an earlier one must not end the session that is signed in now.</summary>
        public void OnSessionInvalidated()
        {
            if (_api.BearerToken is null)
            {
                EndSession();
            }
        }

        /// <summary>Logout, expiry or revocation: the page hears it once and every loaded row is dropped.</summary>
        public void EndSession()
        {
            bool held;
            string? reason;
            lock (_lock)
            {
                if (_session.Length == 0 || _endedSession == _session)
                {
                    return;
                }
                _endedSession = _session;
                held = _signOutHeld = _mappingSave is not null;
                reason = _signOutReason;
            }
            if (!held)
            {
                PushSignOut(reason);
            }
            Reset(string.Empty);
        }

        /// <summary>Server field names, absent fields left out.</summary>
        private void PushEvent(ServerEventMessage ev) => Push?.Invoke(ev.Type, JsonSerializer.SerializeToElement(ev, ApiClient.JsonOptions));

        private async Task OnStreamReadyAsync(ActorInfo actor, ServerEventMessage ev, CancellationToken ct)
        {
            string session = _session;
            await _api.GetMeAsync(ct).ConfigureAwait(false);
            ReloadTables();
            RefreshDropzone();
            // Changes may have been missed while the stream was away.
            DropReport();
            var replay = new OfficeDuplicateBatchResult();
            try
            {
                replay = await _duplicates.ReplayPendingAsync(actor.Username, ct).ConfigureAwait(false);
            }
            catch (DuplicatePendingUnreadableException ex)
            {
                replay.LastError = ex;
            }
            if (CurrentActor() is null || _session != session)
            {
                // Another account signed in while the replay ran: neither these rows nor the alerts below are its business.
                return;
            }
            if (replay.AnyResolved || replay.LastError is not null)
            {
                Push?.Invoke("duplicates", new { succeeded = replay.Succeeded, failed = replay.Failed, last_error = ErrorCodeOf(replay.LastError) });
            }
            // On an error the service keeps its mark and the next stream_ready retries.
            AlertCatchUpResult caught = await _alerts.OnStreamReadyAsync(actor.Username, ev.AlertThroughEventId, ct).ConfigureAwait(false);
            PushAlerts(session, caught.NewAlerts.Where(a => a.AlertKind == "offline_conflict"));
        }

        /// <summary>The host keeps events for a page that is still loading, so an alert of a session that just ended must not come after its end.</summary>
        private void PushAlerts(string session, IEnumerable<OrderAlertEventRecord> alerts)
        {
            foreach (OrderAlertEventRecord alert in alerts)
            {
                lock (_lock)
                {
                    if (_session != session)
                    {
                        return;
                    }
                    PushEvent(new ServerEventMessage
                    {
                        Type = "order_urgent_alert",
                        OrderId = alert.OrderId,
                        EventId = alert.EventId,
                        AlertKind = alert.AlertKind,
                        FileVersion = alert.FileVersion,
                        NetworkZone = alert.NetworkZone,
                    });
                }
            }
        }

        // ---- order tables --------------------------------------------------------------------------------------------

        private OrderTable[] Tables => OwnsWorkshop ? new[] { _board, _all } : new[] { _period, _all };

        private async Task<LocalResponse> TableAsync(OrderTable table, OrderSnapshotScope scope, CancellationToken ct) =>
            LocalResponse.Json(200, WebList(table, await LoadTableAsync(table, scope, ct).ConfigureAwait(false)));

        private WebOrderListResponse WebList(OrderTable table, OrderSnapshot snap)
        {
            WebOrderListResponse web = snap.ToWeb(Projector());
            web.CatalogsUnavailable = !CatalogsFresh;
            web.LoadId = web.LoadId is null ? null : table.Id + "-" + web.LoadId;
            return web;
        }

        private async Task<OrderSnapshot> LoadTableAsync(OrderTable table, OrderSnapshotScope scope, CancellationToken ct)
        {
            await TryCatalogsAsync(ct).ConfigureAwait(false);
            lock (_lock)
            {
                table.Wanted = scope;
            }
            OrderSnapshot? snap = Recent(table, scope);
            for (int attempt = 0; snap is null && attempt < 3 && SameScope(table.Wanted, scope); attempt++)
            {
                // Null: a single-row update or an event reload overtook this load; another period chosen meanwhile ends the loop.
                bool shared = SameScope(table.Store.Current?.Scope, OrderSnapshotScope.All);
                snap = await SharedLoadAsync(table, scope, ct).ConfigureAwait(false);
                if (snap is not null)
                {
                    if (shared)
                    {
                        // Table and calendar may both show the All set: the other one holds a load_id that just died.
                        Announce(table, snap);
                    }
                    MarkLoaded(table, snap);
                }
            }
            return snap ?? throw (CurrentActor() is null ? new BridgeException(401, "session_expired") : new BridgeException(409, "stale_view"));
        }

        /// <summary>
        /// The page re-reads after local.refresh: a snapshot published within the approved 5 s reload interval is served from memory,
        /// which also caps full server loads at one per 5 s whatever the page asks.
        /// </summary>
        private OrderSnapshot? Recent(OrderTable table, OrderSnapshotScope scope)
        {
            lock (_lock)
            {
                return table.Store.Current is OrderSnapshot snap && !snap.Unsynced && SameScope(snap.Scope, scope) &&
                    snap.Generation == table.Published && _clock() - table.CheckedAt < OrderSnapshotStore.MinFullReloadInterval
                    ? snap
                    : null;
            }
        }

        private Task<OrderSnapshot?> SharedLoadAsync(OrderTable table, OrderSnapshotScope scope, CancellationToken ct)
        {
            lock (_lock)
            {
                if (table.Loading is { IsCompleted: false } running && SameScope(table.LoadingScope, scope))
                {
                    return running;
                }
                table.LoadingScope = scope;
                return table.Loading = Task.Run(() => table.Store.LoadAsync(scope, ct), ct);
            }
        }

        private static bool SameScope(OrderSnapshotScope? a, OrderSnapshotScope? b) =>
            a is not null && b is not null && a.From == b.From && a.Through == b.Through && a.IsWorkshop == b.IsWorkshop && a.IsOpen == b.IsOpen;

        private void MarkLoaded(OrderTable table, OrderSnapshot snap)
        {
            lock (_lock)
            {
                table.LoadedAt = _clock();
                table.CheckedAt = table.LoadedAt;
                table.Published = Math.Max(table.Published, snap.Generation);
            }
            KeepBoard(table, snap);
        }

        private void Announce(OrderTable table, OrderSnapshot snap)
        {
            lock (_lock)
            {
                if (snap.Generation <= table.Published)
                {
                    return;
                }
                table.Published = snap.Generation;
                table.CheckedAt = _clock();
            }
            KeepBoard(table, snap);
            PushRefresh(table.Id, snap.Generation);
        }

        private void PushRefresh(string scope, long generation) => Push?.Invoke("local.refresh", new { scope, generation });

        /// <summary>Re-reads single orders at once; IDs that arrive while a read runs are merged into the next pass.</summary>
        private Task TouchAsync(IEnumerable<long> ids)
        {
            lock (_lock)
            {
                _touched.UnionWith(ids);
                if (_touched.Count != 0 && !_touchRunning)
                {
                    _touchRunning = true;
                    _touchWork = Task.Run(RefreshTouchedAsync);
                }
                return _touchWork;
            }
        }

        private async Task RefreshTouchedAsync()
        {
            while (true)
            {
                long[] ids;
                lock (_lock)
                {
                    if (_touched.Count == 0)
                    {
                        _touchRunning = false;
                        return;
                    }
                    ids = _touched.ToArray();
                    _touched.Clear();
                }
                try
                {
                    // Also for a table whose first load is still running: it starts over.
                    foreach (OrderTable table in Tables)
                    {
                        table.Store.NoteServerChange();
                    }
                    List<OrderTable> loaded = Tables.Where(t => t.Store.Current is not null).ToList();
                    if (loaded.Count != 0)
                    {
                        await RefreshRowsAsync(ids, loaded).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    // Leaving this loop by an exception would keep _touchRunning set and end row updates for good.
                    _store.LogWarning($"Order row update failed: {ex.GetType().Name}");
                    ReloadTables();
                }
            }
        }

        /// <summary>
        /// Reads each order once for every loaded table. The first rows show at once, later ones in steps of the 500 ms window:
        /// the page re-reads the whole set after each step.
        /// </summary>
        private async Task RefreshRowsAsync(long[] ids, List<OrderTable> tables)
        {
            string session = _session;
            var queue = new Queue<long>(ids);
            var running = new List<Task<KeyValuePair<long, OrderListItemResponse?>>>();
            var arrived = new List<KeyValuePair<long, OrderListItemResponse?>>();
            var reload = new HashSet<OrderTable>();
            Stopwatch? shown = null;
            while (queue.Count + running.Count != 0)
            {
                while (queue.Count != 0 && running.Count < MaxConcurrentReads)
                {
                    running.Add(_all.Store.ReadOrderAsync(queue.Dequeue()));
                }
                Task next = Task.WhenAny(running);
                if (shown is not null && arrived.Count != 0)
                {
                    // Rows already read never wait for one slow order.
                    double left = (OrderSnapshotStore.CoalesceWindow - shown.Elapsed).TotalMilliseconds;
                    next = Task.WhenAny(next, Task.Delay(Math.Max(0, (int)left)));
                }
                await next.ConfigureAwait(false);
                List<Task<KeyValuePair<long, OrderListItemResponse?>>> done = running.Where(t => t.IsCompleted).ToList();
                running.RemoveAll(done.Contains);
                if (done.FirstOrDefault(t => t.Status != TaskStatus.RanToCompletion) is Task failed)
                {
                    // Server unreachable: one full reload replaces the reads still waiting.
                    _store.LogWarning($"Order row refresh failed: {failed.Exception?.InnerException?.GetType().Name}");
                    queue.Clear();
                    reload.UnionWith(tables);
                }
                if (_session != session)
                {
                    return;
                }
                arrived.AddRange(done.Where(t => t.Status == TaskStatus.RanToCompletion).Select(t => t.Result));
                if (shown is not null && shown.Elapsed < OrderSnapshotStore.CoalesceWindow && queue.Count + running.Count != 0)
                {
                    continue;
                }
                foreach (OrderTable table in tables)
                {
                    OrderSnapshotUpdate update = table.Store.ApplyOrders(arrived);
                    if (update.Changed && update.Snapshot is not null)
                    {
                        Announce(table, update.Snapshot);
                    }
                    if (update.NeedsFullReload)
                    {
                        reload.Add(table);
                    }
                }
                arrived.Clear();
                shown = Stopwatch.StartNew();
            }
            foreach (OrderTable table in tables)
            {
                if (reload.Contains(table))
                {
                    _ = ReloadAsync(table);
                    continue;
                }
                lock (_lock)
                {
                    table.CheckedAt = _clock();
                }
            }
        }


        private void ReloadTables()
        {
            foreach (OrderTable table in Tables)
            {
                _ = ReloadAsync(table);
            }
        }

        /// <summary>OrderSnapshotStore coalesces these: 500 ms window, one full load per 5 s and table.</summary>
        private async Task ReloadAsync(OrderTable table)
        {
            table.Store.NoteServerChange();
            try
            {
                for (int attempt = 0; attempt < 3 && table.Store.Current is not null; attempt++)
                {
                    if (await table.Store.RequestReloadAsync().ConfigureAwait(false) is OrderSnapshot snap)
                    {
                        Announce(table, snap);
                        MarkLoaded(table, snap);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                _store.LogWarning($"Order reload failed: {ex.GetType().Name}");
                if (table == _board)
                {
                    NoteBoardFailure(ex);
                }
            }
        }

        private void RefreshDropzone() => RefreshSoon("dropzone");

        /// <summary>One local.refresh per scope and 500 ms window, however many changes ask for it.</summary>
        private void RefreshSoon(string scope)
        {
            lock (_lock)
            {
                if (!_refreshPending.Add(scope))
                {
                    return;
                }
            }
            _ = PushSoonAsync(scope);
        }

        private async Task PushSoonAsync(string scope)
        {
            await _delay(OrderSnapshotStore.CoalesceWindow, CancellationToken.None).ConfigureAwait(false);
            lock (_lock)
            {
                _refreshPending.Remove(scope);
            }
            PushRefresh(scope, Interlocked.Increment(ref _generation));
        }

        // ---- order reads and writes ----------------------------------------------------------------------------------

        private async Task<LocalResponse> WriteAsync(Call c, int status, Task<OrderDetailResponse> send, bool dropzone = false)
        {
            OrderDetailResponse detail = await send.ConfigureAwait(false);
            AfterWrite(new[] { c.Id, detail.Order.Id }.Where(id => id > 0), dropzone);
            return await DetailAsync(status, detail, c.Ct).ConfigureAwait(false);
        }

        private async Task<LocalResponse> DeleteAsync(Call c, Task send)
        {
            await send.ConfigureAwait(false);
            AfterWrite(new[] { c.Id }, dropzone: true);
            return LocalResponse.NoContent();
        }

        /// <summary>Connected, the server echoes this write as an event; without a live stream the rows are re-read here.</summary>
        private void AfterWrite(IEnumerable<long> ids, bool dropzone)
        {
            if (!_live)
            {
                _ = TouchAsync(ids);
            }
            if (dropzone)
            {
                RefreshDropzone();
            }
        }

        /// <summary>
        /// The server detail plus "row", the projected table row, so the page can replace one line without the list. It may answer a
        /// finished write, so nothing after the server's reply may turn it into an error.
        /// </summary>
        private async Task<LocalResponse> DetailAsync(int status, OrderDetailResponse detail, CancellationToken ct)
        {
            bool catalogs = await TryCatalogsAsync(ct).ConfigureAwait(false);
            JsonObject json = WithRow(detail);
            if (!catalogs)
            {
                json["catalogs_unavailable"] = true;
            }
            return LocalResponse.Json(status, json);
        }

        private JsonObject WithRow(OrderDetailResponse detail)
        {
            JsonObject json = JsonSerializer.SerializeToNode(detail, LocalResponse.JsonOptions)!.AsObject();
            json["row"] = JsonSerializer.SerializeToNode(ProjectRow(Projector(), OrderSnapshotStore.ToListItem(detail)), LocalResponse.JsonOptions);
            return json;
        }

        private async Task<LocalResponse> CreateDraftsAsync(Call c)
        {
            BatchDraftResponse created = await _api.CreateBatchDraftAsync(
                Read<BatchDraftRequest>(c.Request, "dropzone_rel_paths", "common"), c.Ct).ConfigureAwait(false);
            AfterWrite(created.Items.Select(i => i.Order.Id), dropzone: true);
            await TryCatalogsAsync(c.Ct).ConfigureAwait(false);
            return LocalResponse.Json(201, new { items = created.Items.Select(WithRow).ToList() });
        }

        private Task<LocalResponse> EditDoneAtAsync(Call c)
        {
            DoneAtRequest body = Read<DoneAtRequest>(c.Request, "expected_revision", "done_at");
            return WriteAsync(c, 200, _api.EditDoneAtAsync(c.Id, body.ExpectedRevision, body.DoneAt, body.ReasonText, c.Ct));
        }

        private async Task<LocalResponse> SeenAsync(Call c)
        {
            OpenedRequest opened = Read<OpenedRequest>(c.Request, "expected_file_version");
            int version = opened.ExpectedFileVersion;
            OrderDetailResponse detail;
            bool offline = false;
            try
            {
                if (IsOffice(c.Actor.RoleCode))
                {
                    detail = await _api.GetOrderDetailAsync(c.Id, c.Ct).ConfigureAwait(false);
                }
                else
                {
                    (detail, offline) = await ReadWorkshopDetailAsync(c.Id, c.Ct).ConfigureAwait(false);
                }
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden && !ApiClient.IsNetworkZoneForbidden(ex))
            {
                // No longer this operator's order: the alert has nothing left to point at.
                _workshop?.ClearUrgentAlert(c.Id);
                throw;
            }
            if (offline && (detail.MyDelivery is null || detail.Order.Status != "pending"))
            {
                throw new BridgeException(502, "server_unreachable"); // only a delivery ack can wait for the connection
            }
            OrderRecord order = detail.Order;
            long? seenAt = detail.MyDelivery is null ? order.SeenAt : detail.MyDelivery.SeenAt; // another PC's mark does not count for this one
            if (!string.Equals(order.PerformerUsername, c.Actor.Username, StringComparison.OrdinalIgnoreCase))
            {
                throw new BridgeException(403, "forbidden_role");
            }
            // A change of printer or spec is a new delivery of the same file version. What was not on screen is neither marked nor is its alert over.
            bool onScreen = order.FileVersion == version && detail.MyDelivery?.DeliveryId == opened.DeliveryId;
            if (onScreen && order.Status != "pending" && !IsOffice(c.Actor.RoleCode))
            {
                return AlertOpened(c, order);
            }
            if (onScreen && order.Status != "pending" || order.PublishedAt is null)
            {
                throw new BridgeException(409, "order_immutable_in_status");
            }
            if (seenAt is not null || !onScreen)
            {
                if (onScreen && !offline)
                {
                    _workshop?.ClearUrgentAlert(order.Id);
                }
                return LocalResponse.Json(200, new SeenResult
                {
                    OrderId = order.Id,
                    FileVersion = order.FileVersion,
                    SeenAt = seenAt,
                    Revision = order.Revision,
                    IgnoredStale = !onScreen,
                });
            }
            RequireCurrent(c);
            SeenResult seen = detail.MyDelivery is null
                ? await _api.MarkSeenAsync(c.Id, version, c.Ct).ConfigureAwait(false)
                : await _workshop!.MarkSeenAsync(detail, c.Actor.Username, version, offline, c.Ct).ConfigureAwait(false) ??
                    throw new BridgeException(409, "order_immutable_in_status");
            if (detail.MyDelivery is null && !seen.IgnoredStale)
            {
                RequireCurrent(c);
                _workshop?.ClearUrgentAlert(order.Id);
            }
            RetryAcksLater();
            if (!offline)
            {
                AfterWrite(new[] { c.Id }, dropzone: false);
            }
            return LocalResponse.Json(200, seen);
        }

        /// <summary>
        /// The server marks only pending orders as seen. For a finished one the alert ends on this machine alone; AlertCatchUpService knows its
        /// event ID, so only a new event raises it again.
        /// </summary>
        private LocalResponse AlertOpened(Call c, OrderRecord order)
        {
            RequireCurrent(c);
            _workshop?.ClearUrgentAlert(order.Id);
            return LocalResponse.Json(200, new SeenResult { OrderId = order.Id, FileVersion = order.FileVersion, SeenAt = order.SeenAt, Revision = order.Revision });
        }

        private async Task<LocalResponse> BatchAsync<T>(Call c, Func<T, CancellationToken, Task<BatchOrderResponse>> send, bool dropzone = false)
            where T : class
        {
            BatchOrderResponse resp = await send(Read<T>(c.Request, "items"), c.Ct).ConfigureAwait(false);
            AfterWrite(resp.Succeeded.Select(s => s.Id), dropzone);
            return LocalResponse.Json(200, resp);
        }

        private Task<LocalResponse> CompleteOneAsync(Call c)
        {
            CompleteRequest body = Read<CompleteRequest>(c.Request, "expected_revision");
            return CompleteAsync(c, new[] { new BatchRevisionItem { Id = c.Id, ExpectedRevision = body.ExpectedRevision } },
                body.ReasonCode, body.ReasonText);
        }

        private Task<LocalResponse> CompleteBatchAsync(Call c)
        {
            BatchRevisionItemsRequest body = Read<BatchRevisionItemsRequest>(c.Request, "items");
            return CompleteAsync(c, body.Items, body.ReasonCode, body.ReasonText);
        }

        /// <summary>
        /// Always the batch route: it alone checks the generation of a manual file. File version and generation come from the rows Core
        /// loaded, not from the page. Office sends no client_op_id: the server would log a plain conflict as an offline conflict alert.
        /// </summary>
        private async Task<LocalResponse> CompleteAsync(Call c, IReadOnlyList<BatchRevisionItem> items, string? reasonCode, string? reasonText)
        {
            if (items.Count is 0 or > OfficeDuplicateBatchService.MaxItemsPerBatch)
            {
                // Same limit as the server batch, checked first because a row outside the loaded table costs one read.
                throw new BridgeException(400, "validation_failed");
            }
            var results = new Dictionary<long, CompleteResult>();
            var send = new List<BatchCompleteItem>();
            foreach (BatchRevisionItem item in items)
            {
                if (results.ContainsKey(item.Id))
                {
                    throw new BridgeException(400, "validation_failed");
                }
                var result = new CompleteResult { Id = item.Id, Status = "rejected" };
                results.Add(item.Id, result);
                OrderListItemResponse order;
                try
                {
                    order = Tables.Select(t => t.Store.Current?.Items.FirstOrDefault(o => o.Id == item.Id))
                            .FirstOrDefault(o => o?.Revision == item.ExpectedRevision) ??
                        OrderSnapshotStore.ToListItem(await _api.GetOrderDetailAsync(item.Id, c.Ct).ConfigureAwait(false));
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                {
                    result.ErrorCode = ex.ErrorCode;
                    continue;
                }
                result.CurrentRevision = order.Revision;
                result.CurrentFileVersion = order.FileVersion;
                if (order.Revision != item.ExpectedRevision)
                {
                    result.Status = "conflict";
                    result.ErrorCode = "revision_conflict";
                }
                else if (order.PathSourceType == "manual" && string.IsNullOrWhiteSpace(order.FileGeneration))
                {
                    result.ErrorCode = "file_missing_for_operation";
                }
                else
                {
                    send.Add(new BatchCompleteItem
                    {
                        Id = item.Id,
                        ExpectedRevision = item.ExpectedRevision,
                        ExpectedFileVersion = order.FileVersion,
                        ExpectedFileGeneration = order.FileGeneration,
                    });
                }
            }
            if (send.Count != 0)
            {
                RequireCurrent(c);
                try
                {
                    BatchOrderResponse resp = await _api.BatchCompleteOrdersAsync(
                        new BatchCompleteItemsRequest { Items = send, ReasonCode = reasonCode, ReasonText = reasonText }, c.Ct).ConfigureAwait(false);
                    foreach (BatchOrderSucceeded ok in resp.Succeeded)
                    {
                        CompleteResult result = results[ok.Id];
                        result.Status = "completed";
                        result.CurrentRevision = ok.Revision;
                        result.CurrentFileVersion = ok.FileVersion;
                    }
                    foreach (BatchOrderFailed fail in resp.Failed)
                    {
                        CompleteResult result = results[fail.Id];
                        result.Status = fail.StatusCode == 409 ? "conflict" : "rejected";
                        result.ErrorCode = fail.ErrorCode;
                        result.CurrentRevision = fail.Conflict?.CurrentRevision ?? result.CurrentRevision;
                        result.CurrentFileVersion = fail.Conflict?.CurrentFileVersion ?? result.CurrentFileVersion;
                    }
                    AfterWrite(resp.Succeeded.Select(s => s.Id), dropzone: false);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict && ex.ErrorCode == "deployment_mismatch")
                {
                    send.ForEach(i => results[i.Id].ErrorCode = ex.ErrorCode);
                }
            }
            return LocalResponse.Json(200, new { results = items.Select(i => results[i.Id]).ToList() });
        }

        private async Task<LocalResponse> DuplicateBatchAsync(Call c)
        {
            DuplicateRequest body = Read<DuplicateRequest>(c.Request, "items");
            if (body.Items.Count == 0 || body.Items.Select(i => i.Id).Distinct().Count() != body.Items.Count)
            {
                throw new BridgeException(400, "validation_failed");
            }
            OfficeDuplicateBatchResult result;
            try
            {
                result = await _duplicates.SubmitAsync(c.Actor.Username, body.ReceivedDate,
                    body.Items.Select(i => new StagedOrderSnapshot { OrderId = i.Id, CheckedRevision = i.ExpectedRevision }).ToList(),
                    body.AllowRepeat, c.Ct).ConfigureAwait(false);
            }
            catch (DuplicateInProgressException ex)
            {
                return LocalResponse.Json(409, new
                {
                    error_code = ex.Message,
                    message = LocalizationKeys.ErrorDuplicateInProgress,
                    order_ids = ex.OrderIds,
                });
            }
            AfterWrite(result.Succeeded.Select(s => s.Id), dropzone: false);
            return LocalResponse.Json(200, new
            {
                succeeded = result.Succeeded,
                failed = result.Failed,
                batches = PendingBatches(result.Batches),
                auth_required = result.AuthRequired,
                last_error_code = ErrorCodeOf(result.LastError),
            });
        }

        private static string? ErrorCodeOf(Exception? error) => error switch
        {
            null => null,
            ApiException api => api.ErrorCode,
            DuplicatePendingUnreadableException => "duplicate_pending_unreadable",
            _ => "server_unreachable",
        };

        // The stored payload bytes stay in Core.
        private static List<object> PendingBatches(IEnumerable<DuplicatePendingBatch> batches) => batches.Select(b => (object)new
        {
            batch_op_id = b.BatchOpId,
            status = b.Status,
            created_at_ms = b.CreatedAtMs,
            source_order_ids = b.SourceOrderIds,
            last_error = b.LastError,
            retry_count = b.RetryCount,
        }).ToList();

        // ---- catalogs, dropzone, images ------------------------------------------------------------------------------

        private async Task<LocalResponse> CatalogsAsync(Call c)
        {
            await ReadCatalogsAsync(force: true, c.Ct).ConfigureAwait(false);
            return CatalogReply();
        }

        private LocalResponse CatalogReply() => LocalResponse.Json(200, new
        {
            printers = _catalogs.Printers,
            materials = _catalogs.Materials,
            post_processes = _catalogs.PostProcesses,
            printer_materials = _catalogs.PrinterMaterials.Select(p => new
            {
                printer_id = p.Key,
                material_ids = p.Value,
                read_token = _catalogs.GetPrinterMaterialsReadToken(p.Key),
            }).ToList(),
        });

        private bool CatalogsFresh => Interlocked.Read(ref _catalogsReadFor) == Interlocked.Read(ref _catalogEpoch);

        private Task EnsureCatalogsAsync(CancellationToken ct) => CatalogsFresh ? Task.CompletedTask : ReadCatalogsAsync(force: false, ct);

        /// <summary>False when the catalogs could not be read: rows then show the names known so far and carry catalogs_unavailable.</summary>
        private async Task<bool> TryCatalogsAsync(CancellationToken ct)
        {
            try
            {
                await EnsureCatalogsAsync(ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _store.LogWarning($"Catalogs not read: {ex.GetType().Name}");
                return false;
            }
        }

        private async Task ReadCatalogsAsync(bool force, CancellationToken ct)
        {
            await _catalogGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (force || !CatalogsFresh)
                {
                    long epoch = Interlocked.Read(ref _catalogEpoch);
                    await _catalogs.RefreshAsync(_api, ct).ConfigureAwait(false);
                    Interlocked.Exchange(ref _catalogsReadFor, epoch);
                    if (OwnsWorkshop)
                    {
                        _store.SaveCatalogsCache(new CatalogCacheSnapshot
                        {
                            CachedAtMs = _clock().ToUnixTimeMilliseconds(),
                            Printers = _catalogs.Printers.ToList(),
                            Materials = _catalogs.Materials.ToList(),
                            PostProcesses = _catalogs.PostProcesses.ToList(),
                        });
                    }
                }
            }
            finally
            {
                _catalogGate.Release();
            }
        }

        private WebOrderProjector Projector() => new(_actor()?.RoleCode == "manager", _catalogs.PostProcesses.ToDictionary(p => p.Id, p => p.Name));

        private LocalResponse DropzoneChanged(object response)
        {
            RefreshDropzone();
            ReloadTables();
            return LocalResponse.Json(200, response);
        }

        /// <summary>Native dialog, then the picked files are staged; the reply is the server's stage reply. 204 when cancelled.</summary>
        private async Task<LocalResponse> PickAsync(Call c)
        {
            string root = _store.LoadConfig().OfficeDropzoneUncRoot;
            IReadOnlyList<string>? files = await WithDialogAsync(() => _native.PickFiles(root)).ConfigureAwait(false);
            if (files is null)
            {
                return LocalResponse.NoContent();
            }
            StageDropzoneFilesResponse staged = await StageLocalFilesAsync(files, root, c.IsCurrent, c.Ct).ConfigureAwait(false);
            return LocalResponse.Json(200, staged);
        }

        /// <summary>
        /// Files dropped on the Web window: the host hands their paths here, the page hears which files of the tray are its own.
        /// Null when nobody from the Office is signed in any more.
        /// </summary>
        public async Task<StageDropzoneFilesResponse?> DropAsync(IReadOnlyList<string> files, CancellationToken ct = default)
        {
            if (!HasOfficeSession)
            {
                return null;
            }
            string session = _session;
            StageDropzoneFilesResponse staged = await StageLocalFilesAsync(files, _store.LoadConfig().OfficeDropzoneUncRoot, () => HasOfficeSession && _session == session, ct).ConfigureAwait(false);
            // Somebody else may have signed in while the server answered.
            if (staged.Added.Count != 0 && HasOfficeSession && _session == session)
            {
                Push?.Invoke("local.tray_added", new { added = staged.Added, items = staged.Items });
            }
            return staged;
        }

        private async Task<StageDropzoneFilesResponse> StageLocalFilesAsync(
            IReadOnlyList<string> files, string root, Func<bool> isCurrent, CancellationToken ct)
        {
            var accepted = new List<string>();
            var rejected = new List<DropzoneRejectedItem>();
            foreach (string file in files)
            {
                if (!DropzonePathResolver.TryResolve(file, root, out string rel, out DropzonePathRejectionReason reason))
                {
                    // File name only: the page never needs a local path.
                    rejected.Add(new DropzoneRejectedItem
                    {
                        RelPath = file.Substring(file.LastIndexOf('\\') + 1),
                        Reason = JsonNamingPolicy.SnakeCaseLower.ConvertName(reason.ToString()),
                    });
                }
                else if (!accepted.Contains(rel, StringComparer.OrdinalIgnoreCase))
                {
                    accepted.Add(rel);
                }
            }
            if (!isCurrent())
            {
                throw new BridgeException(409, "stale_window");
            }
            StageDropzoneFilesResponse staged = accepted.Count != 0
                ? await _api.StageDropzoneFilesAsync(accepted, ct).ConfigureAwait(false)
                : new StageDropzoneFilesResponse { Items = (await _api.GetDropzoneFilesAsync(ct).ConfigureAwait(false)).Items };
            staged.Rejected.AddRange(rejected);
            if (accepted.Count != 0)
            {
                DropzoneChanged(staged);
            }
            return staged;
        }

        private async Task<LocalResponse> OrderImageAsync(Call c)
        {
            c.Request.Query.TryGetValue("v", out string? key);
            int? version = null;
            if (c.Request.Query.TryGetValue("version", out string? raw))
            {
                version = int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? v : throw new BridgeException(400, "validation_failed");
            }
            if (string.IsNullOrEmpty(key))
            {
                // Table rows carry no thumbnail key: use the current file's key from the loaded rows, else from the server.
                OrderRecord order = Tables.Select(t => t.Store.Current?.Items.FirstOrDefault(o => o.Id == c.Id)).FirstOrDefault(o => o is not null) ??
                    (await _api.GetOrderDetailAsync(c.Id, c.Ct).ConfigureAwait(false)).Order;
                key = order.ThumbKey;
            }
            return await ImageAsync(c, new ThumbnailRequest(key ?? string.Empty, ThumbnailTargetKind.Order, PriorityOf(c.Request),
                orderId: c.Id, fileVersion: version)).ConfigureAwait(false);
        }

        private static ThumbnailPriority PriorityOf(LocalRequest r) =>
            r.Query.TryGetValue("view", out string? view) && view == "detail" ? ThumbnailPriority.Detail : ThumbnailPriority.Grid;

        private async Task<LocalResponse> ImageAsync(Call c, ThumbnailRequest request)
        {
            if (!_images.Wait(0))
            {
                return RetryLater("thumbnail_queue_full");
            }
            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(c.Ct);
                wait.CancelAfter(ImageWait);
                ThumbnailResult image = await _thumbs.FetchAsync(request, wait.Token).ConfigureAwait(false);
                return image.State switch
                {
                    ThumbnailLoadState.Ready => new LocalResponse(200, "image/jpeg", image.Bytes ?? Array.Empty<byte>()),
                    ThumbnailLoadState.Missing => LocalResponse.Error(404, "not_found"),
                    ThumbnailLoadState.KeyChanged => LocalResponse.Error(409, "thumbnail_key_changed"),
                    ThumbnailLoadState.Unsupported => LocalResponse.Error(422, "thumbnail_unsupported_format"),
                    ThumbnailLoadState.Failed => LocalResponse.Error(422, "thumbnail_decode_failed"),
                    ThumbnailLoadState.Unavailable => RetryLater("thumbnail_unavailable"),
                    _ => RetryLater("thumbnail_queue_full"),
                };
            }
            finally
            {
                _images.Release();
            }
        }

        private static LocalResponse RetryLater(string code)
        {
            LocalResponse response = LocalResponse.Error(503, code);
            response.ExtraHeaders.Add(new KeyValuePair<string, string>("Retry-After", "2"));
            return response;
        }

        // ---- SMB open and Excel export -------------------------------------------------------------------------------

        private async Task<LocalResponse> SmbAsync(Call c, SmbOpenMode mode)
        {
            SmbRequest body = Read<SmbRequest>(c.Request);
            ClientConfig config = _store.LoadConfig();
            VerifiedSmbTarget? target;
            if (body.OrderId is long orderId && body.FileVersion is int version && body.RelPath is null)
            {
                bool workshop = !IsOffice(c.Actor.RoleCode);
                OrderRecord order = (workshop
                    ? (await ReadWorkshopDetailAsync(orderId, c.Ct).ConfigureAwait(false)).Detail
                    : await _api.GetOrderDetailAsync(orderId, c.Ct).ConfigureAwait(false)).Order;
                if (order.DeletedAt is not null)
                {
                    throw new BridgeException(404, "order_not_found");
                }
                if (order.FileVersion != version)
                {
                    throw new BridgeException(409, "file_version_conflict");
                }
                target = ResolveTarget(config, order, workshop);
            }
            else if (IsOffice(c.Actor.RoleCode) && body.OrderId is null && body.FileVersion is null && body.RelPath is string rel)
            {
                DropzoneFilesResponse files = await _api.GetDropzoneFilesAsync(c.Ct).ConfigureAwait(false);
                if (files.Items.All(f => !string.Equals(f.RelPath, rel, StringComparison.Ordinal)))
                {
                    throw new BridgeException(404, "not_found");
                }
                target = VerifiedSmbTarget.TryCreate(config, SmbRootKind.OfficeDropzone, rel);
            }
            else
            {
                throw new BridgeException(400, "validation_failed");
            }
            if (target is null)
            {
                throw new BridgeException(400, "file_too_long_or_invalid");
            }
            RequireCurrent(c);
            return await _native.Open(target, mode, c.Ct).ConfigureAwait(false) switch
            {
                SmbOpenResult.Opened => LocalResponse.NoContent(),
                SmbOpenResult.FileMissing => LocalResponse.Error(404, "file_missing"),
                SmbOpenResult.InvalidPath => LocalResponse.Error(400, "file_too_long_or_invalid"),
                _ => LocalResponse.Error(503, "smb_unreachable"),
            };
        }

        /// <summary>Section 4 source rules on top of the shared path rules of VerifiedSmbTarget; null when the record's path does not fit them.</summary>
        internal static VerifiedSmbTarget? ResolveTarget(ClientConfig config, OrderRecord order, bool workshop = false)
        {
            SmbRootKind production = workshop ? SmbRootKind.WorkshopSanXuat : SmbRootKind.OfficeSanXuat;
            const int maxPath = 260;
            const int maxManagedPath = 160;
            string rel = (order.FileRelPath ?? string.Empty).Trim().Replace('\\', '/');
            string[] parts = rel.Split('/');
            VerifiedSmbTarget? target = order.PathSourceType switch
            {
                "manual" when parts.Length is >= 2 and <= 6 && config.WorkshopUncRoot.Trim().TrimEnd('\\').Length + 1 + rel.Length < maxPath =>
                    VerifiedSmbTarget.TryCreate(config, production, rel),
                "dropzone" when order.PublishedAt is null && workshop => null,
                "dropzone" when order.PublishedAt is null =>
                    VerifiedSmbTarget.TryCreate(config, SmbRootKind.OfficeDropzone, order.DropzoneRelPath),
                "dropzone" when parts.Length == 2 && ("SanXuat/" + rel).Length <= maxManagedPath &&
                    parts[1].StartsWith(FormattableString.Invariant($"{order.Code}_v{order.FileVersion}_"), StringComparison.Ordinal) =>
                    VerifiedSmbTarget.TryCreate(config, production, rel),
                _ => null,
            };
            return target is not null && target.FullPath.Length < maxPath ? target : null;
        }

        private async Task<LocalResponse> ExportAsync(Call c)
        {
            ExportRequest body = Read<ExportRequest>(c.Request, "load_id", "scope", "rows", "selected_ids", "columns");
            MeResponse me = await RequireServerOfficeAsync(c.Ct).ConfigureAwait(false);
            RequireZoneRight(me, body.Columns);
            await EnsureCatalogsAsync(c.Ct).ConfigureAwait(false);
            OrderSnapshot snap = Exportable(body.LoadId);
            List<long> ids = ExportIds(body, snap);
            var projector = new WebOrderProjector(me.RoleCode == "manager", _catalogs.PostProcesses.ToDictionary(p => p.Id, p => p.Name));
            UiPreferences units = _layout!.Load();
            byte[] bytes = ClientXlsxExporter.BuildXlsxBytes(
                ClientXlsxExporter.BuildOrderSnapshotDocument(snap, ids, body.Columns, projector, _loc, me.DisplayName, _clock(),
                    units.DisplayDimUnit, units.DisplayAreaUnit));

            return await SaveFileAsync("printwork-orders-filtered.xlsx", () => Exportable(body.LoadId), temp =>
            {
                File.WriteAllBytes(temp, bytes);
                return Task.CompletedTask;
            }, async () =>
            {
                // Last look right before the file appears: same role on the server, same document, same loaded rows.
                await RequireSameRoleAsync(c, me.RoleCode).ConfigureAwait(false);
                Exportable(body.LoadId);
            }).ConfigureAwait(false);
        }

        private static void RequireZoneRight(MeResponse me, List<string>? columns)
        {
            if (me.RoleCode != "manager" && columns?.Contains("zone") == true)
            {
                throw new BridgeException(403, "forbidden_role");
            }
        }

        private async Task RequireSameRoleAsync(Call c, string role)
        {
            if ((await RequireServerOfficeAsync(c.Ct).ConfigureAwait(false)).RoleCode != role)
            {
                throw new BridgeException(403, "forbidden_role");
            }
            RequireCurrent(c);
        }

        /// <summary>
        /// Save dialog, temp file beside the target, <paramref name="lastCheck"/>, then one atomic swap. Whatever fails removes only the
        /// temp file and leaves the target as it was.
        /// </summary>
        private async Task<LocalResponse> SaveFileAsync(string suggestedName, Action afterDialog, Func<string, Task> write, Func<Task> lastCheck)
        {
            string? path = await WithDialogAsync(() => _native.PickSavePath(suggestedName)).ConfigureAwait(false);
            if (path is null)
            {
                return LocalResponse.Json(200, new { saved = false });
            }
            // The dialog asked about overwriting only a file that was there; one that appears later is not ours to replace.
            bool existed = File.Exists(path);
            afterDialog();
            string temp = path + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                await write(temp).ConfigureAwait(false);
                await lastCheck().ConfigureAwait(false);
                if (existed && File.Exists(path))
                {
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _store.LogWarning($"Export could not be written: {ex.GetType().Name}");
                throw new BridgeException(500, "export_write_failed");
            }
            finally
            {
                TryDelete(temp);
            }
            return LocalResponse.Json(200, new { saved = true });
        }

        private void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _store.LogWarning($"Export temp file stays behind: {ex.GetType().Name}");
            }
        }

        private OrderSnapshot Exportable(string loadId)
        {
            OrderTable table = Tables.FirstOrDefault(t => loadId.StartsWith(t.Id + "-", StringComparison.Ordinal)) ??
                throw new BridgeException(409, "stale_view");
            lock (_lock)
            {
                if (table.LoadedAt < _syncLostAt)
                {
                    throw new BridgeException(409, "stale_view");
                }
            }
            return table.Store.GetExportable(loadId.Substring(table.Id.Length + 1));
        }

        private static List<long> ExportIds(ExportRequest body, OrderSnapshot snap)
        {
            Dictionary<long, long> revisions = snap.Items.ToDictionary(o => o.Id, o => o.Revision);
            var rows = new HashSet<long>();
            foreach (ExportRow row in body.Rows)
            {
                if (!rows.Add(row.Id) || !revisions.TryGetValue(row.Id, out long revision))
                {
                    throw new BridgeException(400, "validation_failed");
                }
                if (revision != row.Revision)
                {
                    throw new BridgeException(409, "stale_view");
                }
            }
            var selected = new HashSet<long>(body.SelectedIds);
            bool valid = body.Scope switch
            {
                "filtered" => selected.Count == 0,
                "selection" => selected.Count != 0 && selected.Count == body.SelectedIds.Count && selected.IsSubsetOf(rows),
                _ => false,
            };
            if (!valid || rows.Count == 0)
            {
                throw new BridgeException(400, "validation_failed");
            }
            return body.Rows.Select(r => r.Id).Where(id => selected.Count == 0 || selected.Contains(id)).ToList();
        }

        private async Task<MeResponse> RequireServerOfficeAsync(CancellationToken ct)
        {
            MeResponse me = await _api.GetMeAsync(ct).ConfigureAwait(false);
            return IsOffice(me.RoleCode) ? me : throw new BridgeException(403, "forbidden_role");
        }

        private async Task<T> WithDialogAsync<T>(Func<Task<T>> show)
        {
            if (!_dialog.Wait(0))
            {
                throw new BridgeException(409, "dialog_open");
            }
            try
            {
                return await show().ConfigureAwait(false);
            }
            finally
            {
                _dialog.Release();
            }
        }

        // ---- layout ---------------------------------------------------------------------------------------------------

        /// <summary>{table_id?, patch}: columns of one table, or display units, shell fields and the Kanban choices. Answers with the whole layout after the save.</summary>
        private LocalResponse PutLayout(Call c)
        {
            LayoutRequest body = Read<LayoutRequest>(c.Request, "patch");
            LayoutPatch patch = body.Patch;
            bool table = body.TableId is not null;
            if (table
                ? !LayoutTableIds.Contains(body.TableId!) || patch.Columns is null || patch.Columns.Count > TableLayout.MaxColumns || patch.Kanban is not null
                : patch.Columns is not null || !(patch.HasShellOrUnits || patch.Kanban is not null) ||
                    (patch.Kanban is KanbanLayout kanban && !(OwnsWorkshop && kanban.IsValid)) ||
                    patch.DisplayDimUnit is not (null or "mm" or "cm" or "m") || patch.DisplayAreaUnit is not (null or "m2" or "cm2") ||
                    (patch.SidebarMode is string mode && !UiPreferences.IsSidebarMode(mode)) ||
                    (patch.SidebarWidth is double sidebar && !UiPreferences.IsSidebarWidth(sidebar)) ||
                    (patch.InspectorWidth is double inspector && !UiPreferences.IsInspectorWidth(inspector)) ||
                    (patch.DropzoneHeight is double dropzone && !UiPreferences.IsDropzoneHeight(dropzone)) ||
                    (patch.SidebarClosedGroups is not null && !UiPreferences.IsSidebarGroups(patch.SidebarClosedGroups)) ||
                    patch.CalendarLayout is { IsValid: false } || patch.ReportsLayout is { IsValid: false } || patch.CatalogLayout is { IsValid: false })
            {
                throw new BridgeException(400, "validation_failed");
            }
            RequireCurrent(c);
            lock (_layoutLock)
            {
                UiLayoutScope scope = _layout!;
                UiPreferences prefs = scope.Load();
                if (table)
                {
                    prefs.Tables[body.TableId!] = new TableLayout { Columns = patch.Columns! };
                }
                patch.Kanban?.CopyTo(prefs);
                prefs.DisplayDimUnit = patch.DisplayDimUnit ?? prefs.DisplayDimUnit;
                prefs.DisplayAreaUnit = patch.DisplayAreaUnit ?? prefs.DisplayAreaUnit;
                prefs.SidebarMode = patch.SidebarMode ?? prefs.SidebarMode;
                prefs.SidebarWidth = patch.SidebarWidth ?? prefs.SidebarWidth;
                prefs.InspectorPinned = patch.InspectorPinned ?? prefs.InspectorPinned;
                prefs.InspectorWidth = patch.InspectorWidth ?? prefs.InspectorWidth;
                prefs.DropzonePinned = patch.DropzonePinned ?? prefs.DropzonePinned;
                prefs.DropzoneHeight = patch.DropzoneHeight ?? prefs.DropzoneHeight;
                prefs.SidebarClosedGroups = patch.SidebarClosedGroups ?? prefs.SidebarClosedGroups;
                prefs.CalendarLayout = patch.CalendarLayout ?? prefs.CalendarLayout;
                prefs.ReportsLayout = patch.ReportsLayout ?? prefs.ReportsLayout;
                prefs.CatalogLayout = patch.CatalogLayout ?? prefs.CatalogLayout;
                if (!scope.TrySave(prefs))
                {
                    throw new BridgeException(409, "stale_window");
                }
                return LayoutReply(c, prefs);
            }
        }

        /// <summary>A layout a manager saved never offers the zone column to the same account in another role.</summary>
        private static LocalResponse LayoutReply(Call c, UiPreferences prefs)
        {
            var layout = new Dictionary<string, object>
            {
                ["display_dim_unit"] = prefs.DisplayDimUnit,
                ["display_area_unit"] = prefs.DisplayAreaUnit,
                ["sidebar_mode"] = prefs.SidebarMode,
                ["sidebar_width"] = prefs.SidebarWidth,
                ["inspector_pinned"] = prefs.InspectorPinned,
                ["inspector_width"] = prefs.InspectorWidth,
                ["dropzone_pinned"] = prefs.DropzonePinned,
                ["dropzone_height"] = prefs.DropzoneHeight,
                ["sidebar_closed_groups"] = prefs.SidebarClosedGroups,
                ["calendar_layout"] = prefs.CalendarLayout,
                ["reports_layout"] = prefs.ReportsLayout,
                ["catalog_layout"] = prefs.CatalogLayout,
                ["tables"] = prefs.Tables.ToDictionary(t => t.Key, t => new
                {
                    columns = t.Value.Columns.Where(x => x.Key != "zone" || c.Actor.RoleCode == "manager").ToList(),
                }),
            };
            if (!IsOffice(c.Actor.RoleCode))
            {
                layout["kanban"] = KanbanLayout.From(prefs);
            }
            return LocalResponse.Json(200, layout);
        }

        // ---- session and request helpers -----------------------------------------------------------------------------

        internal static bool IsOffice(string role) => role is "manager" or "coordinator";

        private static void RequireCurrent(Call c)
        {
            if (!c.IsCurrent())
            {
                throw new BridgeException(409, "stale_window");
            }
        }

        /// <summary>Null without a session. A different deployment, session or user drops everything loaded for the previous one.</summary>
        private ActorInfo? CurrentActor()
        {
            if (_api.BearerToken is null || _actor() is not ActorInfo actor || _api.SessionDeploymentId is not Guid deployment)
            {
                return null;
            }
            Reset($"{deployment}|{_api.SessionId}|{actor.Username}|{actor.RoleCode}", deployment, actor.Username);
            return actor;
        }

        private void Reset(string session, Guid? deployment = null, string username = "")
        {
            lock (_lock)
            {
                if (_session == session)
                {
                    return;
                }
                _session = session;
                _ds923 = _live ? "online" : "unknown";
                _linkError = null;
                _layout?.Close();
                _layout = deployment is Guid id ? _store.CreateUiLayoutScope(id, username, _store.BeginUiLayoutSession(), 0) : null;
                Interlocked.Increment(ref _catalogEpoch);
                _touched.Clear();
                _period.Store.Reset();
                _all.Store.Reset();
                _reports.Invalidate();
                _reportMonth = null;
                _closedReports = new Dictionary<long, MonthlyReportRecord>();
                if (session.Length != 0)
                {
                    // App reads the reason after the session ended, so only the next sign-in clears it.
                    _signOutReason = null;
                    _signOutHeld = false;
                    _endedSession = string.Empty;
                }
            }
            CloseWorkshopUnless(session);
        }

        private static OrderSnapshotScope PeriodOf(LocalRequest r)
        {
            if (r.Query.ContainsKey("open"))
            {
                return Query(r, "open") == "1" ? OrderSnapshotScope.Open : throw new BridgeException(400, "validation_failed");
            }
            DateTime from = Day(r, "from");
            DateTime through = Day(r, "through");
            return through >= from ? OrderSnapshotScope.Period(from, through) : throw new BridgeException(400, "validation_failed");
        }

        private static DateTime Day(LocalRequest r, string name) =>
            DateTime.TryParseExact(Query(r, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day)
                ? day
                : throw new BridgeException(400, "validation_failed");

        private static long RevisionQuery(LocalRequest r) =>
            long.TryParse(Query(r, "expected_revision"), NumberStyles.None, CultureInfo.InvariantCulture, out long revision) && revision > 0
                ? revision
                : throw new BridgeException(400, "validation_failed");

        private static string Query(LocalRequest r, string name) =>
            r.Query.TryGetValue(name, out string? value) && value.Length != 0 ? value : throw new BridgeException(400, "validation_failed");

        private static RevisionReasonRequest ReadReason(LocalRequest r) => Read<RevisionReasonRequest>(r, "expected_revision");

        /// <summary>Typed body: a missing or null required field, or a null in a required list, is a 400; fields outside the type are never forwarded.</summary>
        private static T Read<T>(LocalRequest r, params string[] required)
            where T : class
        {
            using JsonDocument doc = JsonDocument.Parse(r.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                required.Any(f => !doc.RootElement.TryGetProperty(f, out JsonElement v) || v.ValueKind == JsonValueKind.Null ||
                    (v.ValueKind == JsonValueKind.Array && v.EnumerateArray().Any(i => i.ValueKind == JsonValueKind.Null))))
            {
                throw new BridgeException(400, "validation_failed");
            }
            return doc.RootElement.Deserialize<T>() ?? throw new BridgeException(400, "validation_failed");
        }

        /// <summary>"/local/api/orders/12/publish" to "orders/{id}/publish" and 12; a report month becomes "{month}", the UUID of an export template "{key}".</summary>
        private static string Template(string path, out long id)
        {
            const string prefix = "/local/api/";
            id = 0;
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                return string.Empty;
            }
            string[] parts = path.Substring(prefix.Length).Split('/');
            for (int i = 1; i < parts.Length; i++)
            {
                if (long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) && parsed > 0)
                {
                    id = parsed;
                    parts[i] = "{id}";
                    break;
                }
                if (parts[0] == "reports" && IsMonth(parts[i]))
                {
                    parts[i] = "{month}";
                    break;
                }
                if (parts[0] == "export-templates" && Guid.TryParseExact(parts[i], "D", out _))
                {
                    parts[i] = "{key}";
                    break;
                }
            }
            return string.Join("/", parts);
        }

        private sealed class Call
        {
            public Call(LocalRequest request, long id, ActorInfo actor, Func<bool> isCurrent, CancellationToken ct)
            {
                Request = request;
                Id = id;
                Actor = actor;
                IsCurrent = isCurrent;
                Ct = ct;
            }

            public LocalRequest Request { get; }
            public long Id { get; }
            public ActorInfo Actor { get; }
            public Func<bool> IsCurrent { get; }
            public CancellationToken Ct { get; }
        }

        private sealed class OrderTable
        {
            public OrderTable(string id, OrderSnapshotStore store)
            {
                Id = id;
                Store = store;
            }

            public string Id { get; }
            public OrderSnapshotStore Store { get; }
            public OrderSnapshotScope? Wanted { get; set; }
            public OrderSnapshotScope? LoadingScope { get; set; }
            public Task<OrderSnapshot?>? Loading { get; set; }
            public long Published { get; set; }
            /// <summary>Last time the published rows were known to match the server.</summary>
            public DateTimeOffset CheckedAt { get; set; }
            public DateTimeOffset LoadedAt { get; set; }
        }

        private sealed class LayoutRequest
        {
            [JsonPropertyName("table_id")]
            public string? TableId { get; set; }

            [JsonPropertyName("patch")]
            public LayoutPatch Patch { get; set; } = new();
        }

        private sealed class LayoutPatch
        {
            [JsonPropertyName("columns")]
            public List<TableLayoutColumn>? Columns { get; set; }

            [JsonPropertyName("display_dim_unit")]
            public string? DisplayDimUnit { get; set; }

            [JsonPropertyName("display_area_unit")]
            public string? DisplayAreaUnit { get; set; }

            [JsonPropertyName("kanban")]
            public KanbanLayout? Kanban { get; set; }

            [JsonPropertyName("sidebar_mode")]
            public string? SidebarMode { get; set; }

            [JsonPropertyName("sidebar_width")]
            public double? SidebarWidth { get; set; }

            [JsonPropertyName("inspector_pinned")]
            public bool? InspectorPinned { get; set; }

            [JsonPropertyName("inspector_width")]
            public double? InspectorWidth { get; set; }

            [JsonPropertyName("dropzone_pinned")]
            public bool? DropzonePinned { get; set; }

            [JsonPropertyName("dropzone_height")]
            public double? DropzoneHeight { get; set; }

            [JsonPropertyName("sidebar_closed_groups")]
            public List<string>? SidebarClosedGroups { get; set; }

            [JsonPropertyName("calendar_layout")]
            public CalendarPaneLayout? CalendarLayout { get; set; }

            [JsonPropertyName("reports_layout")]
            public ReportsPaneLayout? ReportsLayout { get; set; }

            [JsonPropertyName("catalog_layout")]
            public CatalogPaneLayout? CatalogLayout { get; set; }

            [JsonIgnore]
            public bool HasShellOrUnits => DisplayDimUnit is not null || DisplayAreaUnit is not null || SidebarMode is not null || SidebarWidth is not null ||
                InspectorPinned is not null || InspectorWidth is not null || DropzonePinned is not null || DropzoneHeight is not null ||
                SidebarClosedGroups is not null || CalendarLayout is not null || ReportsLayout is not null || CatalogLayout is not null;
        }

        private sealed class DoneAtRequest
        {
            [JsonPropertyName("expected_revision")]
            public long ExpectedRevision { get; set; }

            [JsonPropertyName("done_at")]
            public long DoneAt { get; set; }

            [JsonPropertyName("reason_text")]
            public string? ReasonText { get; set; }
        }

        private sealed class OpenedRequest
        {
            [JsonPropertyName("expected_file_version")]
            public int ExpectedFileVersion { get; set; }

            /// <summary>The delivery on screen; absent when the detail named none (older server).</summary>
            [JsonPropertyName("delivery_id")]
            public string? DeliveryId { get; set; }
        }

        private sealed class CompleteRequest
        {
            [JsonPropertyName("expected_revision")]
            public long ExpectedRevision { get; set; }

            [JsonPropertyName("reason_code")]
            public string? ReasonCode { get; set; }

            [JsonPropertyName("reason_text")]
            public string? ReasonText { get; set; }
        }

        private sealed class CompleteResult
        {
            public long Id { get; set; }
            public string? ClientOpId { get; set; }
            /// <summary>completed, conflict or rejected; only the Workshop queue answers queued.</summary>
            public string Status { get; set; } = string.Empty;
            public string? ErrorCode { get; set; }
            public long? CurrentRevision { get; set; }
            public int? CurrentFileVersion { get; set; }
        }

        private sealed class DuplicateRequest
        {
            [JsonPropertyName("received_date")]
            public string? ReceivedDate { get; set; }

            [JsonPropertyName("items")]
            public List<BatchRevisionItem> Items { get; set; } = new();

            [JsonPropertyName("allow_repeat")]
            public bool AllowRepeat { get; set; }
        }

        private sealed class AcknowledgeRequest
        {
            [JsonPropertyName("batch_op_id")]
            public string BatchOpId { get; set; } = string.Empty;
        }

        private sealed class SmbRequest
        {
            [JsonPropertyName("order_id")]
            public long? OrderId { get; set; }

            [JsonPropertyName("file_version")]
            public int? FileVersion { get; set; }

            [JsonPropertyName("rel_path")]
            public string? RelPath { get; set; }
        }

        private sealed class ExportRow
        {
            [JsonPropertyName("id")]
            public long Id { get; set; }

            [JsonPropertyName("revision")]
            public long Revision { get; set; }
        }

        private sealed class ExportRequest
        {
            [JsonPropertyName("load_id")]
            public string LoadId { get; set; } = string.Empty;

            [JsonPropertyName("scope")]
            public string Scope { get; set; } = string.Empty;

            [JsonPropertyName("rows")]
            public List<ExportRow> Rows { get; set; } = new();

            [JsonPropertyName("selected_ids")]
            public List<long> SelectedIds { get; set; } = new();

            [JsonPropertyName("columns")]
            public List<string> Columns { get; set; } = new();
        }
    }
}
