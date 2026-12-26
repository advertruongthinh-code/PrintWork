using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public sealed class WorkshopCompleteResultItem
    {
        public const string StatusQueued = "queued";
        public const string StatusCompleted = "completed";
        public const string StatusConflict = "conflict";
        public const string StatusRejected = "rejected";

        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("client_op_id")] public string? ClientOpId { get; set; }
        [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
        [JsonPropertyName("error_code")] public string? ErrorCode { get; set; }
        [JsonPropertyName("current_revision")] public long? CurrentRevision { get; set; }
        [JsonPropertyName("current_file_version")] public int? CurrentFileVersion { get; set; }
    }

    public sealed class WorkshopCompleteResponse
    {
        [JsonPropertyName("results")] public List<WorkshopCompleteResultItem> Results { get; set; } = new();
        public bool AuthRequired { get; set; }
        public bool NetworkZoneForbidden { get; set; }
        public bool DeploymentMismatch { get; set; }
        public bool IsOffline { get; set; }
    }

    public sealed class WorkshopStreamReadyResult
    {
        public MeResponse? Me { get; set; }
        public WorkshopCompleteResponse OutboxFlush { get; set; } = new();
        public Exception? OutboxFlushError { get; set; }
        public AlertCatchUpResult Alerts { get; set; } = new();
        public List<long> NewUrgentOrderIds { get; } = new();
    }

    /// <summary>
    /// Coordinates Client v2 workshop alert catch-up, file observation, durable offline completion
    /// queue, and batch-only completion mapping per approved spec section 12.
    /// </summary>
    public sealed class WorkshopDeliveryService : IDisposable
    {
        private readonly ApiClient _api;
        private readonly LocalConfigStore _configStore;
        private readonly AlertCatchUpService _alertCatchUp;
        private readonly WorkshopFileObserver _fileObserver;
        private readonly bool _ownsFileObserver;
        private readonly Func<DateTimeOffset> _clock;
        private readonly SemaphoreSlim _flushGate = new(1, 1);
        private readonly object _stateLock = new();
        private readonly HashSet<long> _urgentAlertOrderIds = new();
        private readonly SemaphoreSlim _ackGate = new(1, 1);
        /// <summary>Deliveries whose "received" the server answered over this connection: the rows on screen still say "sent".</summary>
        private readonly HashSet<string> _receivedAnswered = new(StringComparer.Ordinal);
        /// <summary>Marks made with the server in reach and not sent yet: only their first send says so.</summary>
        private readonly HashSet<string> _freshSeen = new(StringComparer.Ordinal);
        private SeenAckOutboxService? _seenAcks;
        private bool _acksPaused;

        private Guid? _deploymentId;
        private long? _sessionId;
        private string? _username;
        private OfflineOutboxService? _outbox;
        private bool _hasDeploymentMismatch;
        private bool _isWaitingWorkshopRoute;
        private bool _disposed;

        public WorkshopDeliveryService(
            ApiClient apiClient,
            LocalConfigStore configStore,
            ILocalSmbProbe smbProbe,
            AlertCatchUpService? alertCatchUp = null,
            WorkshopFileObserver? fileObserver = null,
            Func<DateTimeOffset>? clock = null)
        {
            _api = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
            if (smbProbe is null && fileObserver is null)
            {
                throw new ArgumentNullException(nameof(smbProbe));
            }

            _alertCatchUp = alertCatchUp ?? new AlertCatchUpService(apiClient);
            _fileObserver = fileObserver ?? new WorkshopFileObserver(smbProbe!);
            _ownsFileObserver = fileObserver is null;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _fileObserver.FileReadinessChanged += OnFileReadinessChanged;
            _fileObserver.WatcherStateChanged += OnWatcherStateChanged;
        }

        public event EventHandler<WorkshopFileReadinessEventArgs>? FileReadinessChanged;
        public event EventHandler<WorkshopWatcherStateChangedEventArgs>? WatcherStateChanged;

        public OfflineOutboxService? Outbox
        {
            get { lock (_stateLock) { return _outbox; } }
        }

        public IReadOnlyCollection<long> UrgentAlertOrderIds
        {
            get { lock (_stateLock) { return _urgentAlertOrderIds.ToArray(); } }
        }

        public bool HasDeploymentMismatch
        {
            get { lock (_stateLock) { return _hasDeploymentMismatch; } }
        }

        public bool IsWaitingWorkshopRoute
        {
            get { lock (_stateLock) { return _isWaitingWorkshopRoute; } }
        }

        public void AttachScope(
            Guid deploymentId,
            long sessionId,
            string username,
            string? workshopUncRoot = null)
        {
            if (deploymentId == Guid.Empty)
            {
                throw new ArgumentException("Deployment ID must not be empty.", nameof(deploymentId));
            }
            if (sessionId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sessionId), "Session ID must be positive.");
            }
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new ArgumentException("Username must not be empty.", nameof(username));
            }

            string trimmedUsername = username.Trim();
            var outbox = new OfflineOutboxService(_configStore, deploymentId, trimmedUsername);
            string deviceId = _configStore.LoadConfig().DeviceId;

            lock (_stateLock)
            {
                ThrowIfDisposed();
                _deploymentId = deploymentId;
                _sessionId = sessionId;
                _username = trimmedUsername;
                _outbox = outbox;
                _hasDeploymentMismatch = false;
                _isWaitingWorkshopRoute = false;
                _urgentAlertOrderIds.Clear();
                _receivedAnswered.Clear();
                _freshSeen.Clear();
                _seenAcks = new SeenAckOutboxService(_configStore, deploymentId, trimmedUsername, deviceId);
                _acksPaused = false;
            }

            if (!string.IsNullOrWhiteSpace(workshopUncRoot))
            {
                _fileObserver.Configure(deploymentId, sessionId, trimmedUsername, workshopUncRoot);
            }
            else
            {
                _fileObserver.Reset();
            }
        }

        public void ConfigureWorkshopRoot(string? workshopUncRoot)
        {
            Guid deploymentId;
            long sessionId;
            string username;
            lock (_stateLock)
            {
                ThrowIfDisposed();
                if (_deploymentId is not Guid dep || _sessionId is not long sid || _username is null)
                {
                    throw new InvalidOperationException("No active workshop scope.");
                }

                deploymentId = dep;
                sessionId = sid;
                username = _username;
            }

            _fileObserver.Configure(deploymentId, sessionId, username, workshopUncRoot);
        }

        /// <summary>A route that serves the workshop was found again, before the next stream_ready says so.</summary>
        public void OnWorkshopRouteRecovered()
        {
            lock (_stateLock) { _isWaitingWorkshopRoute = _acksPaused = false; }
        }

        /// <summary>The session and the network zone were accepted again.</summary>
        public void ResumeAcks()
        {
            lock (_stateLock) { _acksPaused = false; }
        }

        public bool HasWaitingAcks
        {
            get { lock (_stateLock) { return _acksPaused || _seenAcks?.Items.Count > 0; } }
        }

        public void UpdateObservedOrders(IEnumerable<ObservedWorkshopOrder> orders, bool probeImmediately = true)
            => _fileObserver.SetTrackedOrders(orders, probeImmediately);

        public Task NotifySmbReconnectedAsync(CancellationToken ct = default)
            => _fileObserver.NotifySmbReconnectedAsync(ct);

        public void DetachScope()
        {
            OfflineOutboxService? outbox;
            lock (_stateLock)
            {
                outbox = _outbox;
                _outbox = null;
                _deploymentId = null;
                _sessionId = null;
                _username = null;
                _hasDeploymentMismatch = false;
                _isWaitingWorkshopRoute = false;
                _urgentAlertOrderIds.Clear();
                _receivedAnswered.Clear();
                _seenAcks = null;
            }

            outbox?.Suspend();
            _fileObserver.Reset();
        }

        public void Dispose()
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            _fileObserver.FileReadinessChanged -= OnFileReadinessChanged;
            _fileObserver.WatcherStateChanged -= OnWatcherStateChanged;
            DetachScope();
            if (_ownsFileObserver)
            {
                _fileObserver.Dispose();
            }
        }

        public async Task<WorkshopStreamReadyResult> OnStreamReadyAsync(
            string username,
            long? alertThroughEventId,
            CancellationToken ct = default)
        {
            var result = new WorkshopStreamReadyResult();
            MeResponse me = await _api.GetMeAsync(ct).ConfigureAwait(false);
            result.Me = me;
            if (string.IsNullOrWhiteSpace(username))
            {
                return result;
            }

            string trimmedUsername = username.Trim();
            if (me.SessionId <= 0 ||
                !string.Equals(me.Username, trimmedUsername, StringComparison.OrdinalIgnoreCase) ||
                _api.SessionDeploymentId is not Guid apiDeploymentId || apiDeploymentId == Guid.Empty ||
                _api.SessionId is not long apiSessionId || apiSessionId <= 0 ||
                apiSessionId != me.SessionId)
            {
                return result;
            }

            OfflineOutboxService? outbox;
            lock (_stateLock)
            {
                if (_disposed ||
                    (_outbox is not null &&
                     (_deploymentId != apiDeploymentId || _sessionId != apiSessionId ||
                      !string.Equals(_username, trimmedUsername, StringComparison.OrdinalIgnoreCase))))
                {
                    return result;
                }

                _hasDeploymentMismatch = false;
                _isWaitingWorkshopRoute = false;
                _acksPaused = false;
                _receivedAnswered.Clear();
                outbox = _outbox;
            }

            if (outbox is { IsSuspended: true })
            {
                outbox.Resume(apiDeploymentId, me.Username);
            }

            if (outbox is not null)
            {
                await FlushSeenAcksAsync(ct).ConfigureAwait(false);
                await AckPendingOrdersAsync(ct).ConfigureAwait(false);
            }

            // Flush valid queued completions before advancing the alert mark; non-auth/non-mismatch errors do not block alerts.
            try
            {
                result.OutboxFlush = await FlushOutboxAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                result.OutboxFlushError = ex;
                _configStore.LogError($"Outbox batch sync error: {LogText(ex)}");
            }

            if (result.OutboxFlush.DeploymentMismatch || result.OutboxFlush.AuthRequired)
            {
                return result;
            }

            AlertCatchUpResult caught = await _alertCatchUp
                .OnStreamReadyAsync(trimmedUsername, alertThroughEventId, ct)
                .ConfigureAwait(false);
            if (_api.SessionDeploymentId != apiDeploymentId || _api.SessionId != apiSessionId)
            {
                return result;
            }

            lock (_stateLock)
            {
                if (_outbox is not null && (_deploymentId != apiDeploymentId || _sessionId != apiSessionId))
                {
                    return result;
                }

                foreach (OrderAlertEventRecord alert in caught.NewAlerts)
                {
                    _urgentAlertOrderIds.Add(alert.OrderId);
                    result.NewUrgentOrderIds.Add(alert.OrderId);
                }
            }

            result.Alerts = caught;
            return result;
        }

        public bool TryAcceptLiveAlert(string username, long? eventId, string? alertKind, long? orderId)
        {
            if (eventId.HasValue && !_alertCatchUp.TryAcceptLive(username, eventId.Value, alertKind))
            {
                return false;
            }

            if (orderId.HasValue)
            {
                lock (_stateLock) { _urgentAlertOrderIds.Add(orderId.Value); }
            }

            return true;
        }

        public IReadOnlyList<long> GetHiddenUrgentAlertIds(IEnumerable<long> visibleOrderIds)
        {
            var visible = new HashSet<long>(visibleOrderIds ?? Enumerable.Empty<long>());
            lock (_stateLock) { return _urgentAlertOrderIds.Where(id => !visible.Contains(id)).ToList(); }
        }

        public void ClearUrgentAlert(long orderId)
        {
            lock (_stateLock) { _urgentAlertOrderIds.Remove(orderId); }
        }

        public async Task<WorkshopCompleteResponse> CompleteOrdersBatchAsync(
            IReadOnlyList<OrderDetailResponse> verifiedDetails,
            string currentUsername,
            CancellationToken ct = default)
        {
            var response = new WorkshopCompleteResponse();
            if (verifiedDetails is null || verifiedDetails.Count == 0)
            {
                return response;
            }

            await _flushGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                OfflineOutboxService? outbox;
                Guid? deploymentId;
                long? sessionId;
                string? scopeUser;
                bool deploymentMismatch;
                bool waitingWorkshopRoute;
                lock (_stateLock)
                {
                    outbox = _outbox;
                    deploymentId = _deploymentId;
                    sessionId = _sessionId;
                    scopeUser = _username;
                    deploymentMismatch = _hasDeploymentMismatch;
                    waitingWorkshopRoute = _isWaitingWorkshopRoute;
                }

                string trimmedUser = (currentUsername ?? string.Empty).Trim();
                string? scopeError = ValidateActiveScope(
                    outbox, deploymentId, sessionId, scopeUser, deploymentMismatch, waitingWorkshopRoute, trimmedUser);

                long nowMs = _clock().ToUnixTimeMilliseconds();
                Dictionary<long, OfflineOutboxItem> existingByOrderId = BuildExistingOutboxMap(outbox);
                var toEnqueue = new List<OfflineOutboxItem>();
                var plannedByOrderId = new Dictionary<long, OfflineOutboxItem>();

                foreach (OrderDetailResponse? detail in verifiedDetails)
                {
                    if (detail?.Order is null)
                    {
                        continue;
                    }

                    OrderRecord order = detail.Order;
                    if (scopeError is not null)
                    {
                        response.Results.Add(MakeResult(order.Id, null, WorkshopCompleteResultItem.StatusRejected, scopeError));
                        continue;
                    }

                    if (!string.Equals(order.Status, "pending", StringComparison.Ordinal))
                    {
                        response.Results.Add(MakeResult(order.Id, null, WorkshopCompleteResultItem.StatusRejected, "order_immutable_in_status"));
                        continue;
                    }

                    if (!order.PublishedAt.HasValue || order.FileVersion < 1)
                    {
                        response.Results.Add(MakeResult(order.Id, null, WorkshopCompleteResultItem.StatusRejected, "validation_failed"));
                        continue;
                    }

                    if (!string.Equals(order.PerformerUsername?.Trim(), outbox!.Username, StringComparison.OrdinalIgnoreCase))
                    {
                        response.Results.Add(MakeResult(order.Id, null, WorkshopCompleteResultItem.StatusRejected, "forbidden_role"));
                        continue;
                    }

                    if (string.Equals(order.PathSourceType, "manual", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(detail.FileGeneration))
                    {
                        response.Results.Add(MakeResult(order.Id, null, WorkshopCompleteResultItem.StatusRejected, "validation_failed"));
                        continue;
                    }

                    if (existingByOrderId.TryGetValue(order.Id, out OfflineOutboxItem? existing))
                    {
                        bool isConflict = string.Equals(existing.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal);
                        response.Results.Add(MakeResult(
                            order.Id,
                            existing.ClientOpId,
                            isConflict ? WorkshopCompleteResultItem.StatusConflict : WorkshopCompleteResultItem.StatusQueued,
                            isConflict ? "offline_complete_conflict" : null));
                        continue;
                    }

                    if (plannedByOrderId.TryGetValue(order.Id, out OfflineOutboxItem? duplicate))
                    {
                        response.Results.Add(MakeResult(order.Id, duplicate.ClientOpId, WorkshopCompleteResultItem.StatusQueued));
                        continue;
                    }

                    var item = new OfflineOutboxItem
                    {
                        ClientOpId = Guid.NewGuid().ToString("D"),
                        Username = outbox.Username,
                        OrderId = order.Id,
                        OrderCode = order.Code,
                        ExpectedRevision = order.Revision,
                        ExpectedFileVersion = order.FileVersion,
                        ExpectedFileGeneration = detail.FileGeneration,
                        ClientCompletedAtMs = nowMs,
                        QueuedAtMs = nowMs,
                        SyncState = OfflineOutboxItem.SyncStatePending,
                    };
                    plannedByOrderId[order.Id] = item;
                    toEnqueue.Add(item);
                }

                if (toEnqueue.Count == 0)
                {
                    return response;
                }

                // Persist durably before any HTTP send so lost responses never lose confirmed work.
                bool persisted;
                try
                {
                    persisted = outbox!.TryEnqueue(toEnqueue);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
                {
                    _configStore.LogError($"Failed to persist workshop outbox before send: {LogText(ex)}");
                    string err = outbox!.IsLocked ? "offline_outbox_locked" : "internal_error";
                    foreach (OfflineOutboxItem item in toEnqueue)
                    {
                        response.Results.Add(MakeResult(item.OrderId, item.ClientOpId, WorkshopCompleteResultItem.StatusRejected, err));
                    }
                    return response;
                }

                if (!persisted)
                {
                    foreach (OfflineOutboxItem item in toEnqueue)
                    {
                        response.Results.Add(MakeResult(item.OrderId, item.ClientOpId, WorkshopCompleteResultItem.StatusRejected, "offline_outbox_locked"));
                    }
                    return response;
                }

                await SendChunksAsync(outbox!, deploymentId!.Value, sessionId!.Value, scopeUser!, toEnqueue, true, response, ct)
                    .ConfigureAwait(false);
                return response;
            }
            finally
            {
                _flushGate.Release();
            }
        }

        public async Task<WorkshopCompleteResponse> FlushOutboxAsync(CancellationToken ct = default)
        {
            var response = new WorkshopCompleteResponse();
            await _flushGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                OfflineOutboxService? outbox;
                Guid? deploymentId;
                long? sessionId;
                string? scopeUser;
                bool deploymentMismatch;
                lock (_stateLock)
                {
                    outbox = _outbox;
                    deploymentId = _deploymentId;
                    sessionId = _sessionId;
                    scopeUser = _username;
                    deploymentMismatch = _hasDeploymentMismatch;
                }

                if (deploymentMismatch || outbox is not { CanSend: true } || !HasCurrentScope(deploymentId, sessionId, scopeUser))
                {
                    return response;
                }

                List<OfflineOutboxItem> pending = outbox.PendingInOrder();
                if (pending.Count == 0)
                {
                    return response;
                }

                await SendChunksAsync(outbox, deploymentId!.Value, sessionId!.Value, scopeUser!, pending, false, response, ct)
                    .ConfigureAwait(false);
                return response;
            }
            finally
            {
                _flushGate.Release();
            }
        }

        public bool DismissConflict(long orderId)
        {
            OfflineOutboxService? outbox;
            lock (_stateLock) { outbox = _outbox; }
            if (outbox is null || !outbox.TryDismissConflict(orderId))
            {
                return false;
            }

            lock (_stateLock)
            {
                if (ReferenceEquals(_outbox, outbox))
                {
                    _urgentAlertOrderIds.Remove(orderId);
                }
            }
            return true;
        }

        /// <summary>
        /// Null when nothing may be marked. A mark that waits for the server comes back without a time, as does a refused one.
        /// An order without <c>my_delivery</c> takes the call every server knows; <paramref name="offline"/> says the detail is a saved one.
        /// </summary>
        public async Task<SeenResult?> MarkSeenAsync(
            OrderDetailResponse? verifiedDetail,
            string currentUsername,
            int expectedFileVersion,
            bool offline = false,
            CancellationToken ct = default)
        {
            if (verifiedDetail?.Order is null || string.IsNullOrWhiteSpace(currentUsername))
            {
                return null;
            }

            string trimmedUser = currentUsername.Trim();
            Guid? deploymentId;
            long? sessionId;
            string? scopeUser;
            lock (_stateLock)
            {
                deploymentId = _deploymentId;
                sessionId = _sessionId;
                scopeUser = _username;
            }

            if (!HasCurrentScope(deploymentId, sessionId, scopeUser) ||
                !string.Equals(scopeUser, trimmedUser, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            OrderRecord order = verifiedDetail.Order;
            if (!string.Equals(order.Status, "pending", StringComparison.Ordinal) ||
                !order.PublishedAt.HasValue ||
                order.FileVersion < 1 ||
                order.FileVersion != expectedFileVersion ||
                (verifiedDetail.MyDelivery is MyDelivery to
                    ? to.SeenAt.HasValue || to.FileVersion != expectedFileVersion || to.State == "superseded"
                    : order.SeenAt.HasValue) ||
                !string.Equals(order.PerformerUsername?.Trim(), trimmedUser, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            SeenResult seen = verifiedDetail.MyDelivery is MyDelivery mine
                ? await AckSeenAsync(order, mine, sessionId, offline, ct).ConfigureAwait(false)
                : await _api.MarkSeenAsync(order.Id, expectedFileVersion, ct).ConfigureAwait(false);
            if (!seen.IgnoredStale)
            {
                lock (_stateLock)
                {
                    if (_deploymentId == deploymentId && _sessionId == sessionId)
                    {
                        _urgentAlertOrderIds.Remove(order.Id);
                    }
                }
            }
            return seen;
        }

        // ---- delivery milestones (ADR #211) ----------------------------------------------------------------------------

        private async Task<SeenResult> AckSeenAsync(OrderRecord order, MyDelivery mine, long? sessionId, bool offline, CancellationToken ct)
        {
            lock (_stateLock)
            {
                // On disk before the first send: a lost answer never loses the mark.
                if (_sessionId == sessionId && _seenAcks?.Add(AckItem(order.Id, mine, DeliveryAckItem.Seen)) == true && !offline)
                {
                    _freshSeen.Add(mine.DeliveryId);
                }
            }
            DeliveryAckResult? answer = offline
                ? null
                : (await FlushSeenAcksAsync(ct).ConfigureAwait(false)).FirstOrDefault(r => r.DeliveryId == mine.DeliveryId);
            return new SeenResult
            {
                OrderId = order.Id,
                FileVersion = answer?.CurrentFileVersion ?? order.FileVersion,
                // The answer carries no time; the server's own one comes with the next read of the order.
                SeenAt = answer?.Status is "applied" or "already_applied" ? _clock().ToUnixTimeMilliseconds() : null,
                Revision = answer?.Revision ?? order.Revision,
                IgnoredStale = answer?.Status == "ignored_stale",
            };
        }

        /// <summary>Sends the waiting "seen" marks. Every answered one leaves the queue, whatever the answer; the rest waits for the next try.</summary>
        public async Task<IReadOnlyList<DeliveryAckResult>> FlushSeenAcksAsync(CancellationToken ct = default)
        {
            var answers = new List<DeliveryAckResult>();
            await _ackGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                SeenAckOutboxService? queue;
                long? sessionId;
                List<DeliveryAckItem> waiting;
                lock (_stateLock)
                {
                    queue = _seenAcks;
                    sessionId = _sessionId;
                    waiting = queue?.Items.ToList() ?? new List<DeliveryAckItem>();
                }
                for (int offset = 0; offset < waiting.Count; offset += OfflineOutboxService.BatchSize)
                {
                    List<DeliveryAckItem> chunk = waiting.GetRange(offset, Math.Min(OfflineOutboxService.BatchSize, waiting.Count - offset));
                    lock (_stateLock) { chunk.ForEach(i => i.QueuedOffline = !_freshSeen.Remove(i.DeliveryId)); }
                    if (await SendAcksAsync(sessionId, chunk, ct).ConfigureAwait(false) is not List<DeliveryAckResult> results)
                    {
                        break;
                    }
                    answers.AddRange(results);
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_seenAcks, queue))
                        {
                            queue!.Remove(results.Select(r => r.DeliveryId));
                        }
                    }
                }
                return answers;
            }
            finally
            {
                _ackGate.Release();
            }
        }

        /// <summary>
        /// Tells the server that this PC holds these orders. Not kept on disk: the server says "sent" again until it was told.
        /// Like every ack a failure is only logged, so completions and alerts go on.
        /// </summary>
        public async Task AckReceivedAsync(IEnumerable<OrderListItemResponse> rows, CancellationToken ct = default)
        {
            List<DeliveryAckItem> sent = rows.Where(o => o.Status == "pending" && o.MyDelivery is { State: "sent" })
                .Select(o => AckItem(o.Id, o.MyDelivery!, DeliveryAckItem.Received)).ToList();
            if (sent.Count == 0)
            {
                return;
            }
            long? sessionId;
            lock (_stateLock) { sessionId = _sessionId; }
            await _ackGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_stateLock) { sent.RemoveAll(i => _receivedAnswered.Contains(i.DeliveryId)); }
                for (int offset = 0; offset < sent.Count; offset += OfflineOutboxService.BatchSize)
                {
                    List<DeliveryAckItem> chunk = sent.GetRange(offset, Math.Min(OfflineOutboxService.BatchSize, sent.Count - offset));
                    if (await SendAcksAsync(sessionId, chunk, ct).ConfigureAwait(false) is not List<DeliveryAckResult> results)
                    {
                        return;
                    }
                    lock (_stateLock) { _receivedAnswered.UnionWith(results.Select(r => r.DeliveryId)); }
                }
            }
            finally
            {
                _ackGate.Release();
            }
        }

        private async Task AckPendingOrdersAsync(CancellationToken ct)
        {
            try
            {
                string? cursor = null;
                do
                {
                    OrderListResponse page = await _api.ListOrdersAsync(
                        new OrderListQuery { Status = "pending", Limit = OrderSnapshotStore.PageLimit, Cursor = cursor }, ct).ConfigureAwait(false);
                    await AckReceivedAsync(page.Items, ct).ConfigureAwait(false);
                    // An older server knows no deliveries: one page tells.
                    cursor = page.Items.Any(o => o.DeliverySeq is not null) ? page.NextCursor : null;
                }
                while (cursor is not null);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                _configStore.LogWarning($"Pending orders could not be read for the delivery ack: {LogText(ex)}");
            }
        }

        private static DeliveryAckItem AckItem(long orderId, MyDelivery delivery, string milestone) => new()
        {
            DeliveryId = delivery.DeliveryId,
            OrderId = orderId,
            DeliverySeq = delivery.DeliverySeq,
            FileVersion = delivery.FileVersion,
            Milestone = milestone,
        };

        /// <summary>Null when nothing was answered: the items stay for a later try. A refused session, network or version pauses every ack.</summary>
        private async Task<List<DeliveryAckResult>?> SendAcksAsync(long? sessionId, IReadOnlyList<DeliveryAckItem> items, CancellationToken ct)
        {
            lock (_stateLock)
            {
                if (_disposed || _acksPaused || _sessionId != sessionId || !HasCurrentScope(_deploymentId, _sessionId, _username))
                {
                    return null;
                }
            }
            List<DeliveryAckResult> results;
            try
            {
                results = (await _api.AckDeliveriesAsync(items, ct).ConfigureAwait(false)).Results;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                if (ApiClient.IsNetworkZoneForbidden(ex) ||
                    ex is ApiException api && ((int)api.StatusCode is 401 or 426 || api.ErrorCode == "deployment_mismatch"))
                {
                    lock (_stateLock) { _acksPaused |= _sessionId == sessionId; }
                }
                _configStore.LogWarning($"Delivery ack failed: {LogText(ex)}");
                return null;
            }
            foreach (DeliveryAckResult refused in results.Where(r => r.Status == "rejected"))
            {
                _configStore.LogWarning($"Delivery ack rejected: {refused.Milestone} {refused.StatusCode} {refused.ErrorCode}");
            }
            return results;
        }

        private async Task SendChunksAsync(
            OfflineOutboxService outbox,
            Guid deploymentId,
            long sessionId,
            string scopeUser,
            List<OfflineOutboxItem> items,
            bool rollbackOnNonTransientError,
            WorkshopCompleteResponse response,
            CancellationToken ct)
        {
            for (int offset = 0; offset < items.Count; offset += OfflineOutboxService.BatchSize)
            {
                bool scopeChanged;
                lock (_stateLock)
                {
                    scopeChanged = _disposed || _hasDeploymentMismatch || !ReferenceEquals(_outbox, outbox) ||
                                   _deploymentId != deploymentId || _sessionId != sessionId ||
                                   !string.Equals(_username, scopeUser, StringComparison.OrdinalIgnoreCase);
                }

                if (scopeChanged || !outbox.CanSend || !HasCurrentScope(deploymentId, sessionId, scopeUser))
                {
                    AppendRemaining(items, offset, response, WorkshopCompleteResultItem.StatusQueued, "session_revoked");
                    break;
                }

                List<OfflineOutboxItem> chunk = items.GetRange(
                    offset, Math.Min(OfflineOutboxService.BatchSize, items.Count - offset));
                BatchCompleteItemsRequest request = OfflineOutboxService.BuildRequest(chunk);

                try
                {
                    BatchOrderResponse batchResp = await _api.BatchCompleteOrdersAsync(request, ct).ConfigureAwait(false);
                    lock (_stateLock)
                    {
                        if (_deploymentId == deploymentId && _sessionId == sessionId)
                        {
                            _isWaitingWorkshopRoute = false;
                        }
                    }

                    ApplyChunkResponse(outbox, chunk, batchResp, response);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict &&
                    string.Equals(ex.ErrorCode, "deployment_mismatch", StringComparison.Ordinal))
                {
                    lock (_stateLock)
                    {
                        if (_deploymentId == deploymentId && _sessionId == sessionId)
                        {
                            _hasDeploymentMismatch = true;
                        }
                    }
                    response.DeploymentMismatch = true;
                    AppendRemaining(items, offset, response, WorkshopCompleteResultItem.StatusRejected, "deployment_mismatch");
                    break;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    outbox.Suspend();
                    response.AuthRequired = true;
                    AppendRemaining(items, offset, response, WorkshopCompleteResultItem.StatusQueued, ex.ErrorCode);
                    break;
                }
                catch (ApiException ex) when (ApiClient.IsNetworkZoneForbidden(ex))
                {
                    lock (_stateLock)
                    {
                        if (_deploymentId == deploymentId && _sessionId == sessionId)
                        {
                            _isWaitingWorkshopRoute = true;
                        }
                    }
                    response.NetworkZoneForbidden = true;
                    AppendRemaining(items, offset, response, WorkshopCompleteResultItem.StatusQueued, ex.ErrorCode);
                    break;
                }
                catch (Exception ex) when (IsTransientOrServerError(ex))
                {
                    response.IsOffline = true;
                    foreach (OfflineOutboxItem item in chunk)
                    {
                        item.RetryCount++;
                        item.LastError = ErrorTranslator.StoredCode(ex);
                    }
                    TryCommitBestEffort(outbox, outbox.Snapshot());
                    AppendRemaining(items, offset, response, WorkshopCompleteResultItem.StatusQueued, (ex as ApiException)?.ErrorCode);
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Request may already have reached the server; keep persisted items for idempotent replay.
                    throw;
                }
                catch
                {
                    if (rollbackOnNonTransientError)
                    {
                        // Never silently queue newly submitted items on TLS or other non-transient failures.
                        var rollbackIds = new HashSet<string>(items.Skip(offset).Select(i => i.ClientOpId), StringComparer.Ordinal);
                        List<OfflineOutboxItem> remaining = outbox.Snapshot();
                        remaining.RemoveAll(i => rollbackIds.Contains(i.ClientOpId));
                        TryCommitBestEffort(outbox, remaining);
                    }
                    throw;
                }
            }
        }

        private void ApplyChunkResponse(
            OfflineOutboxService outbox,
            IReadOnlyList<OfflineOutboxItem> chunk,
            BatchOrderResponse batchResp,
            WorkshopCompleteResponse response)
        {
            OutboxApplyResult applied = outbox.ApplyResponse(
                chunk, batchResp);

            lock (_stateLock)
            {
                if (ReferenceEquals(_outbox, outbox))
                {
                    foreach (long syncedId in applied.SyncedOrderIds)
                    {
                        _urgentAlertOrderIds.Remove(syncedId);
                    }
                }
            }

            var handledOps = new HashSet<string>(StringComparer.Ordinal);
            foreach (BatchOrderSucceeded ok in batchResp.Succeeded)
            {
                string? opId = ok.ClientOpId ?? chunk.FirstOrDefault(o => o.OrderId == ok.Id && MatchesOp(o, ok.ClientOpId))?.ClientOpId;
                if (opId is not null)
                {
                    handledOps.Add(opId);
                }
                WorkshopCompleteResultItem done = MakeResult(ok.Id, opId, WorkshopCompleteResultItem.StatusCompleted);
                done.CurrentRevision = ok.Revision;
                done.CurrentFileVersion = ok.FileVersion;
                response.Results.Add(done);
            }

            foreach (BatchOrderFailed fail in batchResp.Failed)
            {
                string? opId = fail.ClientOpId ?? chunk.FirstOrDefault(o => o.OrderId == fail.Id && MatchesOp(o, fail.ClientOpId))?.ClientOpId;
                if (opId is not null)
                {
                    handledOps.Add(opId);
                }

                string status;
                if (IsConflictErrorCode(fail.StatusCode, fail.ErrorCode))
                {
                    status = WorkshopCompleteResultItem.StatusConflict;
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_outbox, outbox))
                        {
                            _urgentAlertOrderIds.Add(fail.Id);
                        }
                    }
                }
                else
                {
                    status = fail.StatusCode >= 500
                        ? WorkshopCompleteResultItem.StatusQueued
                        : WorkshopCompleteResultItem.StatusRejected;
                }

                response.Results.Add(MakeResult(fail.Id, opId, status, fail.ErrorCode, fail.Conflict));
            }

            foreach (OfflineOutboxItem item in chunk)
            {
                if (!handledOps.Contains(item.ClientOpId))
                {
                    response.Results.Add(MakeResult(item.OrderId, item.ClientOpId, WorkshopCompleteResultItem.StatusQueued));
                }
            }
        }

        private bool HasCurrentScope(Guid? deploymentId, long? sessionId, string? username)
            => deploymentId is Guid dep && sessionId is long sid && !string.IsNullOrWhiteSpace(username) &&
               _api.SessionDeploymentId == dep && _api.SessionId == sid &&
               (_api.CurrentUsername is null || string.Equals(_api.CurrentUsername, username, StringComparison.OrdinalIgnoreCase));

        private string? ValidateActiveScope(
            OfflineOutboxService? outbox,
            Guid? deploymentId,
            long? sessionId,
            string? scopeUser,
            bool deploymentMismatch,
            bool waitingWorkshopRoute,
            string currentUsername)
        {
            if (outbox is null || deploymentId is null || sessionId is null || scopeUser is null)
            {
                return "session_revoked";
            }
            if (deploymentMismatch || (_api.SessionDeploymentId.HasValue && _api.SessionDeploymentId != outbox.DeploymentId))
            {
                return "deployment_mismatch";
            }
            if (!HasCurrentScope(deploymentId, sessionId, scopeUser) || outbox.IsSuspended)
            {
                return "session_revoked";
            }
            if (waitingWorkshopRoute)
            {
                return "network_zone_forbidden";
            }
            if (!string.Equals(currentUsername, outbox.Username, StringComparison.OrdinalIgnoreCase))
            {
                return "forbidden_role";
            }
            return outbox.IsLocked ? "offline_outbox_locked" : null;
        }

        private static Dictionary<long, OfflineOutboxItem> BuildExistingOutboxMap(OfflineOutboxService? outbox)
        {
            var map = new Dictionary<long, OfflineOutboxItem>();
            if (outbox is null)
            {
                return map;
            }

            foreach (OfflineOutboxItem item in outbox.Snapshot())
            {
                if (!map.TryGetValue(item.OrderId, out OfflineOutboxItem? existing) ||
                    (string.Equals(item.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal) &&
                     !string.Equals(existing.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal)))
                {
                    map[item.OrderId] = item;
                }
            }
            return map;
        }

        private static void AppendRemaining(
            List<OfflineOutboxItem> items,
            int offset,
            WorkshopCompleteResponse response,
            string status,
            string? errorCode)
        {
            for (int i = offset; i < items.Count; i++)
            {
                response.Results.Add(MakeResult(items[i].OrderId, items[i].ClientOpId, status, errorCode));
            }
        }

        private static WorkshopCompleteResultItem MakeResult(
            long id,
            string? clientOpId,
            string status,
            string? errorCode = null,
            BatchConflictInfo? conflict = null) => new()
            {
                Id = id,
                ClientOpId = clientOpId,
                Status = status,
                ErrorCode = errorCode,
                CurrentRevision = conflict?.CurrentRevision,
                CurrentFileVersion = conflict?.CurrentFileVersion,
            };

        private static bool IsConflictErrorCode(int statusCode, string? errorCode)
            => statusCode == 409 &&
               errorCode is "revision_conflict" or "file_version_conflict" or
               "offline_complete_conflict" or "batch_payload_mismatch";

        private static bool IsTransientOrServerError(Exception ex)
            => (ex is ApiException api && (int)api.StatusCode >= 500) ||
               ApiClient.IsTransientNetworkOrGatewayError(ex);

        private static bool MatchesOp(OfflineOutboxItem item, string? clientOpId)
            => string.IsNullOrWhiteSpace(clientOpId) ||
               string.Equals(item.ClientOpId, clientOpId, StringComparison.Ordinal);

        /// <summary>No message or stack trace: they can hold the Windows profile path or server text.</summary>
        private static string LogText(Exception ex) =>
            ex is ApiException api ? $"{ex.GetType().Name} {(int)api.StatusCode} {api.ErrorCode}" : ex.GetType().Name;

        private void TryCommitBestEffort(OfflineOutboxService outbox, List<OfflineOutboxItem> items)
        {
            try
            {
                outbox.Commit(items);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                _configStore.LogWarning($"Could not update workshop outbox metadata: {LogText(ex)}");
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(WorkshopDeliveryService));
            }
        }

        private void OnFileReadinessChanged(object? sender, WorkshopFileReadinessEventArgs e)
            => FileReadinessChanged?.Invoke(this, e);

        private void OnWatcherStateChanged(object? sender, WorkshopWatcherStateChangedEventArgs e)
            => WatcherStateChanged?.Invoke(this, e);
    }
}
