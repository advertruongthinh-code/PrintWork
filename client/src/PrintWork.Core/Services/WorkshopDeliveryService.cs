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

        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("client_op_id")]
        public string? ClientOpId { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("error_code")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("current_revision")]
        public long? CurrentRevision { get; set; }

        [JsonPropertyName("current_file_version")]
        public int? CurrentFileVersion { get; set; }
    }

    public sealed class WorkshopCompleteResponse
    {
        [JsonPropertyName("results")]
        public List<WorkshopCompleteResultItem> Results { get; set; } = new();

        public bool AuthRequired { get; set; }
        public bool NetworkZoneForbidden { get; set; }
        public bool DeploymentMismatch { get; set; }
        public bool IsOffline { get; set; }
    }

    public sealed class WorkshopStreamReadyResult
    {
        public MeResponse? Me { get; set; }
        public WorkshopCompleteResponse OutboxFlush { get; set; } = new();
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
            if (fileObserver is null)
            {
                _fileObserver = new WorkshopFileObserver(smbProbe!);
                _ownsFileObserver = true;
            }
            else
            {
                _fileObserver = fileObserver;
                _ownsFileObserver = false;
            }

            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _fileObserver.FileReadinessChanged += OnFileReadinessChanged;
            _fileObserver.WatcherStateChanged += OnWatcherStateChanged;
        }

        public event EventHandler<WorkshopFileReadinessEventArgs>? FileReadinessChanged;
        public event EventHandler<WorkshopWatcherStateChangedEventArgs>? WatcherStateChanged;

        public AlertCatchUpService AlertCatchUp => _alertCatchUp;
        public WorkshopFileObserver FileObserver => _fileObserver;

        public OfflineOutboxService? Outbox
        {
            get
            {
                lock (_stateLock)
                {
                    return _outbox;
                }
            }
        }

        public IReadOnlyCollection<long> UrgentAlertOrderIds
        {
            get
            {
                lock (_stateLock)
                {
                    return _urgentAlertOrderIds.ToArray();
                }
            }
        }

        public bool HasDeploymentMismatch
        {
            get
            {
                lock (_stateLock)
                {
                    return _hasDeploymentMismatch;
                }
            }
        }

        public bool IsWaitingWorkshopRoute
        {
            get
            {
                lock (_stateLock)
                {
                    return _isWaitingWorkshopRoute;
                }
            }
        }

        public void AttachScope(
            Guid deploymentId,
            long sessionId,
            string username,
            IReadOnlyDictionary<string, string>? printerRoots = null)
        {
            var observerScope = new WorkshopObserverScope(deploymentId, sessionId, username);
            string trimmedUsername = username.Trim();
            var outbox = new OfflineOutboxService(_configStore, deploymentId, trimmedUsername);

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
            }

            if (printerRoots is not null)
            {
                _fileObserver.Configure(observerScope, printerRoots);
            }
            else
            {
                _fileObserver.Reset();
            }
        }

        public void ConfigurePrinterRoots(IReadOnlyDictionary<string, string> printerRoots)
        {
            if (printerRoots is null)
            {
                throw new ArgumentNullException(nameof(printerRoots));
            }

            WorkshopObserverScope scope;
            lock (_stateLock)
            {
                ThrowIfDisposed();
                if (_deploymentId is not Guid deploymentId || _sessionId is not long sessionId || _username is null)
                {
                    throw new InvalidOperationException("No active workshop scope.");
                }

                scope = new WorkshopObserverScope(deploymentId, sessionId, _username);
            }

            _fileObserver.Configure(scope, printerRoots);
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
                if (_disposed)
                {
                    return result;
                }

                if (_outbox is not null &&
                    (_deploymentId != apiDeploymentId ||
                     _sessionId != apiSessionId ||
                     !string.Equals(_username, trimmedUsername, StringComparison.OrdinalIgnoreCase)))
                {
                    return result;
                }

                _hasDeploymentMismatch = false;
                _isWaitingWorkshopRoute = false;
                outbox = _outbox;
            }

            if (outbox is { IsSuspended: true })
            {
                outbox.Resume(apiDeploymentId, me.Username);
            }

            // Flush valid queued completions before advancing the alert mark.
            result.OutboxFlush = await FlushOutboxAsync(ct).ConfigureAwait(false);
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
                if (_outbox is not null &&
                    (_deploymentId != apiDeploymentId || _sessionId != apiSessionId))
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
                lock (_stateLock)
                {
                    _urgentAlertOrderIds.Add(orderId.Value);
                }
            }

            return true;
        }

        public IReadOnlyList<long> GetHiddenUrgentAlertIds(IEnumerable<long> visibleOrderIds)
        {
            var visible = new HashSet<long>(visibleOrderIds ?? Enumerable.Empty<long>());
            lock (_stateLock)
            {
                return _urgentAlertOrderIds.Where(id => !visible.Contains(id)).ToList();
            }
        }

        public void ClearUrgentAlert(long orderId)
        {
            lock (_stateLock)
            {
                _urgentAlertOrderIds.Remove(orderId);
            }
        }

        public Task<WorkshopCompleteResponse> CompleteSingleOrderAsync(
            OrderDetailResponse verifiedDetail,
            string currentUsername,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
        {
            if (verifiedDetail is null)
            {
                throw new ArgumentNullException(nameof(verifiedDetail));
            }

            // Always route single-card completion through a 1-item batch so manual file_generation is checked.
            return CompleteOrdersBatchAsync(new[] { verifiedDetail }, currentUsername, reasonCode, reasonText, ct);
        }

        public async Task<WorkshopCompleteResponse> CompleteOrdersBatchAsync(
            IReadOnlyList<OrderDetailResponse> verifiedDetails,
            string currentUsername,
            string? reasonCode = null,
            string? reasonText = null,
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
                    outbox,
                    deploymentId,
                    sessionId,
                    scopeUser,
                    deploymentMismatch,
                    waitingWorkshopRoute,
                    trimmedUser);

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
                        response.Results.Add(Rejected(order.Id, null, scopeError));
                        continue;
                    }

                    if (!string.Equals(order.Status, "pending", StringComparison.Ordinal))
                    {
                        response.Results.Add(Rejected(order.Id, null, "order_immutable_in_status"));
                        continue;
                    }

                    if (!order.PublishedAt.HasValue || order.FileVersion < 1)
                    {
                        response.Results.Add(Rejected(order.Id, null, "validation_failed"));
                        continue;
                    }

                    if (!string.Equals(order.PerformerUsername?.Trim(), outbox!.Username, StringComparison.OrdinalIgnoreCase))
                    {
                        response.Results.Add(Rejected(order.Id, null, "forbidden_role"));
                        continue;
                    }

                    if (string.Equals(order.PathSourceType, "manual", StringComparison.OrdinalIgnoreCase) &&
                        string.IsNullOrWhiteSpace(detail.FileGeneration))
                    {
                        response.Results.Add(Rejected(order.Id, null, "validation_failed"));
                        continue;
                    }

                    if (existingByOrderId.TryGetValue(order.Id, out OfflineOutboxItem? existing))
                    {
                        bool isConflict = string.Equals(existing.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal);
                        response.Results.Add(new WorkshopCompleteResultItem
                        {
                            Id = order.Id,
                            ClientOpId = existing.ClientOpId,
                            Status = isConflict ? WorkshopCompleteResultItem.StatusConflict : WorkshopCompleteResultItem.StatusQueued,
                            ErrorCode = isConflict ? "offline_complete_conflict" : null,
                        });
                        continue;
                    }

                    if (plannedByOrderId.TryGetValue(order.Id, out OfflineOutboxItem? duplicate))
                    {
                        response.Results.Add(Queued(order.Id, duplicate.ClientOpId, null));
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
                    _configStore.LogError($"Failed to persist workshop outbox before send: {ex.Message}");
                    string err = outbox!.IsLocked ? "offline_outbox_locked" : "internal_error";
                    foreach (OfflineOutboxItem item in toEnqueue)
                    {
                        response.Results.Add(Rejected(item.OrderId, item.ClientOpId, err));
                    }
                    return response;
                }

                if (!persisted)
                {
                    foreach (OfflineOutboxItem item in toEnqueue)
                    {
                        response.Results.Add(Rejected(item.OrderId, item.ClientOpId, "offline_outbox_locked"));
                    }
                    return response;
                }

                await SendChunksAsync(outbox!, toEnqueue, reasonCode, reasonText, rollbackOnNonTransientError: true, response, ct)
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
                bool deploymentMismatch;
                lock (_stateLock)
                {
                    outbox = _outbox;
                    deploymentMismatch = _hasDeploymentMismatch;
                }

                if (deploymentMismatch || outbox is not { CanSend: true })
                {
                    return response;
                }

                List<OfflineOutboxItem> pending = outbox.PendingInOrder();
                if (pending.Count == 0)
                {
                    return response;
                }

                await SendChunksAsync(outbox, pending, reasonCode: null, reasonText: null, rollbackOnNonTransientError: false, response, ct)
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
            lock (_stateLock)
            {
                if (_outbox is not { IsLocked: false } outbox)
                {
                    return false;
                }

                List<OfflineOutboxItem> items = outbox.Snapshot();
                int removed = items.RemoveAll(o =>
                    o.OrderId == orderId &&
                    string.Equals(o.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal));
                if (removed == 0)
                {
                    return false;
                }

                outbox.Commit(items);
                _urgentAlertOrderIds.Remove(orderId);
                return true;
            }
        }

        public async Task<SeenResult?> MarkSeenAsync(
            OrderDetailResponse? verifiedDetail,
            string currentUsername,
            int expectedFileVersion,
            CancellationToken ct = default)
        {
            if (verifiedDetail?.Order is null || string.IsNullOrWhiteSpace(currentUsername))
            {
                return null;
            }

            string trimmedUser = currentUsername.Trim();
            lock (_stateLock)
            {
                if (_username is not null &&
                    (!string.Equals(_username, trimmedUser, StringComparison.OrdinalIgnoreCase) ||
                     _api.SessionDeploymentId != _deploymentId))
                {
                    return null;
                }
            }

            OrderRecord order = verifiedDetail.Order;
            if (!string.Equals(order.Status, "pending", StringComparison.Ordinal) ||
                !order.PublishedAt.HasValue ||
                order.FileVersion < 1 ||
                order.FileVersion != expectedFileVersion ||
                order.SeenAt.HasValue ||
                !string.Equals(order.PerformerUsername?.Trim(), trimmedUser, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            SeenResult seen = await _api.MarkSeenAsync(order.Id, expectedFileVersion, ct).ConfigureAwait(false);
            if (!seen.IgnoredStale)
            {
                lock (_stateLock)
                {
                    _urgentAlertOrderIds.Remove(order.Id);
                }
            }

            return seen;
        }

        private async Task SendChunksAsync(
            OfflineOutboxService outbox,
            List<OfflineOutboxItem> items,
            string? reasonCode,
            string? reasonText,
            bool rollbackOnNonTransientError,
            WorkshopCompleteResponse response,
            CancellationToken ct)
        {
            for (int offset = 0; offset < items.Count; offset += OfflineOutboxService.BatchSize)
            {
                List<OfflineOutboxItem> chunk = items.GetRange(
                    offset,
                    Math.Min(OfflineOutboxService.BatchSize, items.Count - offset));
                BatchCompleteItemsRequest request = OfflineOutboxService.BuildRequest(chunk);
                request.ReasonCode = reasonCode;
                request.ReasonText = reasonText;

                try
                {
                    BatchOrderResponse batchResp = await _api.BatchCompleteOrdersAsync(request, ct).ConfigureAwait(false);
                    ApplyChunkResponse(outbox, chunk, batchResp, response);
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict &&
                    string.Equals(ex.ErrorCode, "deployment_mismatch", StringComparison.Ordinal))
                {
                    lock (_stateLock)
                    {
                        _hasDeploymentMismatch = true;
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
                        _isWaitingWorkshopRoute = true;
                    }

                    response.NetworkZoneForbidden = true;
                    AppendRemaining(items, offset, response, WorkshopCompleteResultItem.StatusQueued, ex.ErrorCode);
                    break;
                }
                catch (Exception ex) when (IsTransientOrServerError(ex))
                {
                    response.IsOffline = true;
                    string? errorCode = (ex as ApiException)?.ErrorCode;
                    foreach (OfflineOutboxItem item in chunk)
                    {
                        item.RetryCount++;
                        item.LastError = ex.Message;
                    }

                    TryCommitBestEffort(outbox, outbox.Snapshot());
                    AppendRemaining(items, offset, response, WorkshopCompleteResultItem.StatusQueued, errorCode);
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
                        var rollbackIds = new HashSet<string>(
                            items.Skip(offset).Select(i => i.ClientOpId),
                            StringComparer.Ordinal);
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
                chunk,
                batchResp,
                fail => string.IsNullOrWhiteSpace(fail.Message) ? fail.ErrorCode : fail.Message);

            lock (_stateLock)
            {
                foreach (long syncedId in applied.SyncedOrderIds)
                {
                    _urgentAlertOrderIds.Remove(syncedId);
                }
            }

            var handledOps = new HashSet<string>(StringComparer.Ordinal);
            foreach (BatchOrderSucceeded ok in batchResp.Succeeded)
            {
                OfflineOutboxItem? item = chunk.FirstOrDefault(o => o.OrderId == ok.Id && MatchesOp(o, ok.ClientOpId));
                string? opId = ok.ClientOpId ?? item?.ClientOpId;
                if (opId is not null)
                {
                    handledOps.Add(opId);
                }

                response.Results.Add(new WorkshopCompleteResultItem
                {
                    Id = ok.Id,
                    ClientOpId = opId,
                    Status = WorkshopCompleteResultItem.StatusCompleted,
                });
            }

            foreach (BatchOrderFailed fail in batchResp.Failed)
            {
                OfflineOutboxItem? item = chunk.FirstOrDefault(o => o.OrderId == fail.Id && MatchesOp(o, fail.ClientOpId));
                string? opId = fail.ClientOpId ?? item?.ClientOpId;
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
                        _urgentAlertOrderIds.Add(fail.Id);
                    }
                }
                else if (fail.StatusCode >= 500)
                {
                    status = WorkshopCompleteResultItem.StatusQueued;
                }
                else
                {
                    status = WorkshopCompleteResultItem.StatusRejected;
                }

                response.Results.Add(new WorkshopCompleteResultItem
                {
                    Id = fail.Id,
                    ClientOpId = opId,
                    Status = status,
                    ErrorCode = fail.ErrorCode,
                    CurrentRevision = fail.Conflict?.CurrentRevision,
                    CurrentFileVersion = fail.Conflict?.CurrentFileVersion,
                });
            }

            foreach (OfflineOutboxItem item in chunk)
            {
                if (!handledOps.Contains(item.ClientOpId))
                {
                    response.Results.Add(Queued(item.OrderId, item.ClientOpId, null));
                }
            }
        }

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

            if (_api.SessionDeploymentId is null || _api.SessionId != sessionId || outbox.IsSuspended)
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

            if (outbox.IsLocked)
            {
                return "offline_outbox_locked";
            }

            return null;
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
                response.Results.Add(new WorkshopCompleteResultItem
                {
                    Id = items[i].OrderId,
                    ClientOpId = items[i].ClientOpId,
                    Status = status,
                    ErrorCode = errorCode,
                });
            }
        }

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

        private static WorkshopCompleteResultItem Rejected(long id, string? clientOpId, string errorCode)
            => new()
            {
                Id = id,
                ClientOpId = clientOpId,
                Status = WorkshopCompleteResultItem.StatusRejected,
                ErrorCode = errorCode,
            };

        private static WorkshopCompleteResultItem Queued(long id, string? clientOpId, string? errorCode)
            => new()
            {
                Id = id,
                ClientOpId = clientOpId,
                Status = WorkshopCompleteResultItem.StatusQueued,
                ErrorCode = errorCode,
            };

        private void TryCommitBestEffort(OfflineOutboxService outbox, List<OfflineOutboxItem> items)
        {
            try
            {
                outbox.Commit(items);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                _configStore.LogWarning($"Could not update workshop outbox metadata: {ex.Message}");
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
