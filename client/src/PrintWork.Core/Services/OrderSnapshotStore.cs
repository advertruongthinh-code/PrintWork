using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;

namespace PrintWork.Core.Services
{
    public sealed class OrderSnapshotException : Exception
    {
        public OrderSnapshotException(string errorCode)
            : base(errorCode)
        {
            ErrorCode = errorCode;
        }

        // cursor_stalled, stale_view, invalid_export_request
        public string ErrorCode { get; }
    }

    public sealed class OrderSnapshotScope
    {
        private OrderSnapshotScope(DateTime? from, DateTime? through, bool isWorkshop = false, bool isOpen = false)
        {
            From = from;
            Through = through;
            IsWorkshop = isWorkshop;
            IsOpen = isOpen;
        }

        public static OrderSnapshotScope All { get; } = new(null, null);

        // The operator's working set: the server default of /api/orders (its 30-day window included).
        public static OrderSnapshotScope Workshop { get; } = new(null, null, isWorkshop: true);

        // Every order that is still pending, drafts included, however old.
        public static OrderSnapshotScope Open { get; } = new(null, null, isOpen: true);

        // Office period: both days inclusive, Vietnam calendar days.
        public static OrderSnapshotScope Period(DateTime from, DateTime through)
        {
            if (through.Date < from.Date)
            {
                throw new ArgumentException("Period end precedes start.", nameof(through));
            }
            return new OrderSnapshotScope(from.Date, through.Date);
        }

        public DateTime? From { get; }
        public DateTime? Through { get; }
        public bool IsWorkshop { get; }
        public bool IsOpen { get; }
        public bool IsAll => From is null && !IsWorkshop && !IsOpen;

        public bool Contains(OrderRecord order)
        {
            if (IsOpen)
            {
                return order.Status == "pending";
            }
            if (From is not DateTime from || Through is not DateTime through)
            {
                return true;
            }
            DateTime? day = null;
            if (string.Equals(order.Status, "done", StringComparison.Ordinal))
            {
                if (order.DoneAt is long doneAt)
                {
                    day = DateTimeOffset.FromUnixTimeMilliseconds(doneAt).ToOffset(FilterValueHelper.VietnamOffset).Date;
                }
            }
            else if (!string.IsNullOrWhiteSpace(order.ReceivedDate) &&
                DateTime.TryParseExact(order.ReceivedDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime received))
            {
                day = received.Date;
            }
            return day is DateTime d && d >= from && d <= through;
        }
    }

    public sealed class OrderSnapshot
    {
        public OrderSnapshot(OrderSnapshotScope scope, long generation, IReadOnlyList<OrderListItemResponse> items, bool truncated, bool unsynced)
        {
            Scope = scope;
            Generation = generation;
            Items = items;
            Truncated = truncated;
            Unsynced = unsynced;
            LoadId = Complete ? generation.ToString(CultureInfo.InvariantCulture) : null;
        }

        public OrderSnapshotScope Scope { get; }
        public long Generation { get; }
        // Server order (created_at DESC, id DESC), unique IDs, at most OrderSnapshotStore.MaxRows.
        public IReadOnlyList<OrderListItemResponse> Items { get; }
        public bool Truncated { get; }
        public bool Unsynced { get; }
        public bool Complete => !Truncated && !Unsynced;
        public string? LoadId { get; }

        public WebOrderListResponse ToWeb(WebOrderProjector projector) => new()
        {
            LoadId = LoadId,
            Generation = Generation,
            Complete = Complete,
            Truncated = Truncated,
            Unsynced = Unsynced,
            Rows = Items.Select(projector.Project).ToList(),
        };
    }

    public sealed class OrderSnapshotUpdate
    {
        public bool Changed { get; set; }
        public bool NeedsFullReload { get; set; }
        public OrderSnapshot? Snapshot { get; set; }
    }

    // One store per table. Loads one order set (Office period via /api/order-statistics, All via three status streams, Open and Workshop via one),
    // publishes only results that survived the generation, event and session checks, and applies single-row updates.
    public sealed class OrderSnapshotStore
    {
        public const int MaxRows = 2000;
        public const int PageLimit = 200;
        public const int MaxAutoReloads = 2;
        public static readonly TimeSpan CoalesceWindow = TimeSpan.FromMilliseconds(500);
        public static readonly TimeSpan MinFullReloadInterval = TimeSpan.FromSeconds(5);
        private static readonly string[] AllStatuses = { "pending", "done", "cancelled" };

        private readonly ApiClient _api;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly object _lock = new();
        private long _generation;
        private long _changeCounter;
        private OrderSnapshot? _current;
        private OrderSnapshotScope? _scope;
        private Task<OrderSnapshot?>? _pendingReload;
        private DateTimeOffset _lastFullReloadAt = DateTimeOffset.MinValue;

        public OrderSnapshotStore(
            ApiClient api,
            Func<DateTimeOffset>? clock = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _delay = delay ?? Task.Delay;
        }

        public OrderSnapshot? Current
        {
            get { lock (_lock) { return _current; } }
        }

        // Call for every server event that may touch orders; an in-flight load restarts after it.
        public void NoteServerChange() => Interlocked.Increment(ref _changeCounter);

        // Session change or lost permission: drop data immediately and invalidate in-flight loads.
        public void Reset()
        {
            lock (_lock)
            {
                _generation++;
                _current = null;
                _scope = null;
            }
        }

        public OrderSnapshot GetExportable(string? loadId)
        {
            OrderSnapshot? snap = Current;
            if (snap?.LoadId is null || !string.Equals(snap.LoadId, loadId, StringComparison.Ordinal))
            {
                throw new OrderSnapshotException("stale_view");
            }
            return snap;
        }

        // Returns null when a newer load, a reset or a session change superseded this one.
        public async Task<OrderSnapshot?> LoadAsync(OrderSnapshotScope scope, CancellationToken ct = default)
        {
            long generation;
            lock (_lock)
            {
                generation = ++_generation;
                _scope = scope;
                _lastFullReloadAt = _clock();
            }
            Guid? deployment = _api.SessionDeploymentId;
            long? session = _api.SessionId;
            FetchResult? last = null;
            for (int attempt = 0; attempt <= MaxAutoReloads; attempt++)
            {
                long eventMark = Interlocked.Read(ref _changeCounter);
                try
                {
                    last = await FetchAsync(scope, ct).ConfigureAwait(false);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
                {
                    Reset();
                    throw;
                }
                if (!last.Unstable && Interlocked.Read(ref _changeCounter) == eventMark)
                {
                    return Publish(generation, deployment, session, scope, last.Items, last.Truncated, unsynced: false);
                }
            }
            return Publish(generation, deployment, session, scope, last!.Items, last.Truncated, unsynced: true);
        }

        // Coalesces event-driven full reloads: 500 ms window, at most one full reload every 5 s.
        public Task<OrderSnapshot?> RequestReloadAsync(CancellationToken ct = default)
        {
            lock (_lock)
            {
                return _pendingReload ??= RunCoalescedReloadAsync(ct);
            }
        }

        // One order as the server has it now; a null value means deleted or no longer visible.
        public async Task<KeyValuePair<long, OrderListItemResponse?>> ReadOrderAsync(long id, CancellationToken ct = default)
        {
            try
            {
                OrderDetailResponse detail = await _api.GetOrderDetailAsync(id, ct).ConfigureAwait(false);
                return new(id, detail.Order.DeletedAt.HasValue ? null : ToListItem(detail));
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.StatusCode == HttpStatusCode.Forbidden)
            {
                return new(id, null);
            }
        }

        // Updates rows in place; asks for a full reload only when a row enters or leaves the scope.
        // Call NoteServerChange before reading the orders, so a load already running starts over.
        public OrderSnapshotUpdate ApplyOrders(IEnumerable<KeyValuePair<long, OrderListItemResponse?>> fresh)
        {
            var update = new OrderSnapshotUpdate();
            lock (_lock)
            {
                OrderSnapshot? snap = _current;
                if (snap is null)
                {
                    return update;
                }
                var items = snap.Items.ToList();
                foreach (KeyValuePair<long, OrderListItemResponse?> kv in fresh)
                {
                    int index = items.FindIndex(o => o.Id == kv.Key);
                    bool belongs = kv.Value is not null && snap.Scope.Contains(kv.Value);
                    if (index >= 0 && belongs)
                    {
                        items[index] = kv.Value!;
                        update.Changed = true;
                    }
                    else if (index >= 0 && kv.Value is null)
                    {
                        items.RemoveAt(index);
                        update.Changed = true;
                    }
                    else if (index >= 0 || belongs)
                    {
                        update.NeedsFullReload = true;
                    }
                }
                if (update.Changed)
                {
                    _current = new OrderSnapshot(snap.Scope, ++_generation, items, snap.Truncated, snap.Unsynced);
                }
                update.Snapshot = _current;
            }
            return update;
        }

        public OrderSnapshot? RemoveOrders(IEnumerable<long> orderIds)
        {
            NoteServerChange();
            var ids = new HashSet<long>(orderIds);
            lock (_lock)
            {
                if (_current is OrderSnapshot snap && snap.Items.Any(o => ids.Contains(o.Id)))
                {
                    _current = new OrderSnapshot(snap.Scope, ++_generation, snap.Items.Where(o => !ids.Contains(o.Id)).ToList(), snap.Truncated, snap.Unsynced);
                }
                return _current;
            }
        }

        public static OrderListItemResponse ToListItem(OrderDetailResponse detail)
        {
            OrderListItemResponse item = JsonSerializer.Deserialize<OrderListItemResponse>(
                JsonSerializer.Serialize(detail.Order, ApiClient.JsonOptions), ApiClient.JsonOptions) ?? new OrderListItemResponse();
            item.FileGeneration = detail.FileGeneration;
            item.NasStatus = detail.NasStatus;
            item.DeliverySummary = detail.DeliverySummary;
            item.MyDelivery = detail.MyDelivery;
            if (item.PostProcessIds.Count == 0)
            {
                item.PostProcessIds = detail.PostProcessIds.ToList();
            }
            return item;
        }

        private async Task<OrderSnapshot?> RunCoalescedReloadAsync(CancellationToken ct)
        {
            // Leave the caller's lock before the finally below can clear _pendingReload.
            await Task.Yield();
            try
            {
                await _delay(CoalesceWindow, ct).ConfigureAwait(false);
                TimeSpan since = _clock() - _lastFullReloadAt;
                if (since < MinFullReloadInterval)
                {
                    await _delay(MinFullReloadInterval - since, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (_lock)
                {
                    _pendingReload = null;
                }
            }
            OrderSnapshotScope? scope;
            lock (_lock)
            {
                scope = _scope;
            }
            return scope is null ? null : await LoadAsync(scope, ct).ConfigureAwait(false);
        }

        private OrderSnapshot? Publish(
            long generation,
            Guid? deployment,
            long? session,
            OrderSnapshotScope scope,
            List<OrderListItemResponse> items,
            bool truncated,
            bool unsynced)
        {
            if (_api.SessionDeploymentId != deployment || _api.SessionId != session)
            {
                Reset();
                return null;
            }
            lock (_lock)
            {
                if (generation != _generation)
                {
                    return null;
                }
                _current = new OrderSnapshot(scope, generation, items, truncated, unsynced);
                return _current;
            }
        }

        private sealed class FetchResult
        {
            public List<OrderListItemResponse> Items { get; } = new();
            public bool Truncated { get; set; }
            public bool Unstable { get; set; }
        }

        private sealed class PageStream
        {
            private readonly Func<string?, CancellationToken, Task<OrderListResponse>> _fetch;
            private readonly HashSet<string> _seenCursors = new(StringComparer.Ordinal);
            private string? _cursor;

            public PageStream(Func<string?, CancellationToken, Task<OrderListResponse>> fetch) => _fetch = fetch;

            public Queue<OrderListItemResponse> Buffer { get; } = new();
            public bool Exhausted { get; private set; }

            public async Task FillAsync(CancellationToken ct)
            {
                while (Buffer.Count == 0 && !Exhausted)
                {
                    OrderListResponse page = await _fetch(_cursor, ct).ConfigureAwait(false);
                    foreach (OrderListItemResponse item in page.Items)
                    {
                        Buffer.Enqueue(item);
                    }
                    if (string.IsNullOrEmpty(page.NextCursor))
                    {
                        Exhausted = true;
                    }
                    else if (!_seenCursors.Add(page.NextCursor!) || string.Equals(page.NextCursor, _cursor, StringComparison.Ordinal))
                    {
                        throw new OrderSnapshotException("cursor_stalled");
                    }
                    else
                    {
                        _cursor = page.NextCursor;
                    }
                }
            }
        }

        private async Task<FetchResult> FetchAsync(OrderSnapshotScope scope, CancellationToken ct)
        {
            List<PageStream> streams = scope.IsAll
                ? AllStatuses.Select(status => new PageStream((cursor, token) => _api.ListOrdersAsync(
                    new OrderListQuery { Status = status, Limit = PageLimit, Cursor = cursor }, token))).ToList()
                : new List<PageStream>
                {
                    new((cursor, token) => scope.From is null
                        ? _api.ListOrdersAsync(new OrderListQuery { Status = scope.IsOpen ? "pending" : null, Limit = PageLimit, Cursor = cursor }, token)
                        : _api.ListOrderStatisticsAsync(scope.From.Value, scope.Through!.Value, cursor, token)),
                };
            var result = new FetchResult();
            var byIndex = new Dictionary<long, int>();
            while (true)
            {
                await Task.WhenAll(streams.Select(s => s.FillAsync(ct))).ConfigureAwait(false);
                PageStream? next = null;
                foreach (PageStream s in streams)
                {
                    if (s.Buffer.Count > 0 && (next is null || IsNewer(s.Buffer.Peek(), next.Buffer.Peek())))
                    {
                        next = s;
                    }
                }
                if (next is null)
                {
                    return result;
                }
                OrderListItemResponse item = next.Buffer.Dequeue();
                if (byIndex.TryGetValue(item.Id, out int index))
                {
                    OrderListItemResponse seen = result.Items[index];
                    result.Unstable |= Differs(seen, item);
                    if (item.Revision > seen.Revision)
                    {
                        result.Items[index] = item;
                    }
                    continue;
                }
                if (result.Items.Count == MaxRows)
                {
                    result.Truncated = true;
                    return result;
                }
                byIndex[item.Id] = result.Items.Count;
                result.Items.Add(item);
            }
        }

        private static bool IsNewer(OrderRecord a, OrderRecord b)
            => a.CreatedAt != b.CreatedAt ? a.CreatedAt > b.CreatedAt : a.Id > b.Id;

        private static bool Differs(OrderListItemResponse a, OrderListItemResponse b)
            => a.Revision != b.Revision ||
               !string.Equals(a.Status, b.Status, StringComparison.Ordinal) ||
               a.FileVersion != b.FileVersion ||
               a.SeenAt != b.SeenAt ||
               a.DoneAt != b.DoneAt ||
               a.PublishedAt != b.PublishedAt ||
               a.UpdatedAt != b.UpdatedAt ||
               !string.Equals(a.FileGeneration, b.FileGeneration, StringComparison.Ordinal);
    }
}
