using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.ViewModels;

namespace PrintWork.Core.Services
{
    public sealed class OfficeDuplicateBatchResult
    {
        public List<BatchOrderSucceeded> Succeeded { get; } = new();
        public List<BatchOrderFailed> Failed { get; } = new();
        // Pending and uncertain batches of the scope after this call.
        public List<DuplicatePendingBatch> Batches { get; set; } = new();
        public bool AnyResolved { get; set; }
        public bool AnyUncertain { get; set; }
        // 401: batches stay pending and nothing more is sent until a new session.
        public bool AuthRequired { get; set; }
        // Last error that ended a batch's attempt (400/422 drop, 409/403 uncertain, transient keep).
        public Exception? LastError { get; set; }
    }

    /// <summary>Some of the rows already sit in a pending or uncertain batch; nothing was saved or sent.</summary>
    public sealed class DuplicateInProgressException : Exception
    {
        public DuplicateInProgressException(IReadOnlyList<long> orderIds)
            : base("duplicate_in_progress")
        {
            OrderIds = orderIds;
        }

        public IReadOnlyList<long> OrderIds { get; }
    }

    // Office duplicate batches shared by WPF and Web. Each batch (at most MaxItemsPerBatch rows) is serialized once,
    // persisted with DPAPI per deployment and user before the first send, and replayed with the same bytes.
    public sealed class OfficeDuplicateBatchService
    {
        public const int MaxItemsPerBatch = 50;

        // One sender per process: WPF and the Web bridge share this gate even with separate instances.
        private static readonly SemaphoreSlim SendGate = new(1, 1);
        // Held only around one load-modify-save, so Acknowledge never waits for a send and never loses its change to one.
        private static readonly object FileLock = new();

        private readonly ApiClient _api;
        private readonly LocalConfigStore _store;
        private readonly Func<DateTimeOffset> _clock;
        private string? _authHaltedToken;

        public OfficeDuplicateBatchService(ApiClient api, LocalConfigStore store, Func<DateTimeOffset>? clock = null)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public List<DuplicatePendingBatch> Load(string username)
            => _api.SessionDeploymentId is Guid deploymentId && !string.IsNullOrWhiteSpace(username)
                ? _store.LoadPendingDuplicateBatches(deploymentId, username)
                : new List<DuplicatePendingBatch>();

        // Persists new batches before any HTTP call; a failed save throws and nothing is sent.
        // A new batch gets new operation IDs, so the server cannot tell a repeat from a retry: allowRepeat is the user's explicit yes.
        public async Task<OfficeDuplicateBatchResult> SubmitAsync(
            string username,
            string? receivedDate,
            IReadOnlyList<StagedOrderSnapshot> items,
            bool allowRepeat = false,
            CancellationToken ct = default)
        {
            var result = new OfficeDuplicateBatchResult();
            if (items.Count == 0 || _api.SessionDeploymentId is not Guid deploymentId || _api.BearerToken is not string token || !IsCurrentUser(username))
            {
                return result;
            }

            long nowMs = _clock().ToUnixTimeMilliseconds();
            var created = new List<DuplicatePendingBatch>();
            for (int offset = 0; offset < items.Count; offset += MaxItemsPerBatch)
            {
                List<StagedOrderSnapshot> chunk = items.Skip(offset).Take(MaxItemsPerBatch).ToList();
                string batchOpId = Guid.NewGuid().ToString("D");
                var req = new BatchDuplicateItemsRequest
                {
                    BatchOpId = batchOpId,
                    ReceivedDate = receivedDate,
                    Items = chunk.Select(s => new BatchDuplicateItem
                    {
                        Id = s.OrderId,
                        ExpectedRevision = s.CheckedRevision,
                        ClientOpId = Guid.NewGuid().ToString("D"),
                    }).ToList(),
                };
                created.Add(new DuplicatePendingBatch
                {
                    BatchOpId = batchOpId,
                    CreatedAtMs = nowMs,
                    PayloadUtf8Base64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(req, ApiClient.JsonOptions)),
                    SourceOrderIds = chunk.Select(s => s.OrderId).ToList(),
                    Status = DuplicatePendingBatch.StatusPending,
                });
            }

            // Saved before the wait for the gate: if the account changes meanwhile, the batches stay with the user who asked.
            lock (FileLock)
            {
                List<DuplicatePendingBatch> all = _store.LoadPendingDuplicateBatches(deploymentId, username);
                List<long> busy = items.Select(s => s.OrderId).Intersect(all.SelectMany(b => b.SourceOrderIds)).ToList();
                if (busy.Count != 0 && !allowRepeat)
                {
                    throw new DuplicateInProgressException(busy);
                }
                all.AddRange(created);
                _store.SavePendingDuplicateBatches(deploymentId, username, all);
            }

            await SendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await SendAllAsync(deploymentId, token, username, created, result, ct).ConfigureAwait(false);
                result.Batches = _store.LoadPendingDuplicateBatches(deploymentId, username);
                return result;
            }
            finally
            {
                SendGate.Release();
            }
        }

        // Replays pending batches with their stored bytes; call after the session, user and deployment were re-checked.
        public async Task<OfficeDuplicateBatchResult> ReplayPendingAsync(string username, CancellationToken ct = default)
        {
            var result = new OfficeDuplicateBatchResult();
            if (_api.SessionDeploymentId is not Guid deploymentId || _api.BearerToken is not string token || !IsCurrentUser(username))
            {
                return result;
            }

            await SendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                List<DuplicatePendingBatch> loaded = _store.LoadPendingDuplicateBatches(deploymentId, username);
                List<DuplicatePendingBatch> pending = loaded
                    .Where(b => string.Equals(b.Status, DuplicatePendingBatch.StatusPending, StringComparison.Ordinal))
                    .ToList();
                await SendAllAsync(deploymentId, token, username, pending, result, ct).ConfigureAwait(false);
                result.Batches = pending.Count == 0 ? loaded : _store.LoadPendingDuplicateBatches(deploymentId, username);
                return result;
            }
            finally
            {
                SendGate.Release();
            }
        }

        // The user confirmed after reconciling; drops the batch whatever its state.
        public List<DuplicatePendingBatch> Acknowledge(string username, string batchOpId)
        {
            if (_api.SessionDeploymentId is not Guid deploymentId || string.IsNullOrWhiteSpace(username))
            {
                return new List<DuplicatePendingBatch>();
            }
            lock (FileLock)
            {
                List<DuplicatePendingBatch> current = _store.LoadPendingDuplicateBatches(deploymentId, username);
                if (current.RemoveAll(b => string.Equals(b.BatchOpId, batchOpId, StringComparison.Ordinal)) > 0)
                {
                    _store.SavePendingDuplicateBatches(deploymentId, username, current);
                }
                return current;
            }
        }

        private async Task SendAllAsync(
            Guid deploymentId,
            string token,
            string username,
            List<DuplicatePendingBatch> batches,
            OfficeDuplicateBatchResult result,
            CancellationToken ct)
        {
            foreach (DuplicatePendingBatch batch in batches)
            {
                // Checked after the gate and before every send: another login means another account's rights and another file.
                if (ct.IsCancellationRequested || _api.SessionDeploymentId != deploymentId || !string.Equals(_api.BearerToken, token, StringComparison.Ordinal))
                {
                    return;
                }
                if (string.Equals(_authHaltedToken, token, StringComparison.Ordinal))
                {
                    result.AuthRequired = true;
                    return;
                }
                if (!_store.LoadPendingDuplicateBatches(deploymentId, username).Any(b =>
                    string.Equals(b.BatchOpId, batch.BatchOpId, StringComparison.Ordinal) &&
                    string.Equals(b.Status, DuplicatePendingBatch.StatusPending, StringComparison.Ordinal)))
                {
                    // Settled by the sender that held the gate before, or dropped by the user.
                    continue;
                }
                try
                {
                    BatchOrderResponse resp = await _api.BatchDuplicateOrdersRawAsync(Convert.FromBase64String(batch.PayloadUtf8Base64), ct).ConfigureAwait(false);
                    Update(deploymentId, username, batch.BatchOpId, null);
                    result.Succeeded.AddRange(resp.Succeeded);
                    result.Failed.AddRange(resp.Failed);
                    result.AnyResolved = true;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.BadRequest || (int)ex.StatusCode == 422)
                {
                    Update(deploymentId, username, batch.BatchOpId, null);
                    result.AnyResolved = true;
                    result.LastError = ex;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    _authHaltedToken = token;
                    result.AuthRequired = true;
                    result.LastError = ex;
                    return;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Forbidden || ex.StatusCode == HttpStatusCode.Conflict)
                {
                    // 409 batch_payload_mismatch, deployment_mismatch or any other 409, and 403: reconcile before the user drops it.
                    Update(deploymentId, username, batch.BatchOpId, b =>
                    {
                        b.Status = DuplicatePendingBatch.StatusUncertain;
                        b.LastError = ex.ErrorCode;
                    });
                    result.AnyUncertain = true;
                    result.LastError = ex;
                    if (string.Equals(ex.ErrorCode, "deployment_mismatch", StringComparison.Ordinal))
                    {
                        return;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // 5xx, network and every status not named above (404, 426, 429): the outcome is open, so the batch stays pending.
                    Update(deploymentId, username, batch.BatchOpId, b =>
                    {
                        b.RetryCount++;
                        b.LastError = (ex as ApiException)?.ErrorCode ?? "server_unreachable"; // the page translates this code
                    });
                    result.LastError = ex;
                    return;
                }
            }
        }

        // null mutate removes the batch.
        private void Update(Guid deploymentId, string username, string batchOpId, Action<DuplicatePendingBatch>? mutate)
        {
            lock (FileLock)
            {
                List<DuplicatePendingBatch> current = _store.LoadPendingDuplicateBatches(deploymentId, username);
                DuplicatePendingBatch? target = current.FirstOrDefault(b => string.Equals(b.BatchOpId, batchOpId, StringComparison.Ordinal));
                if (target is null)
                {
                    return;
                }
                if (mutate is null)
                {
                    current.Remove(target);
                }
                else
                {
                    mutate(target);
                }
                _store.SavePendingDuplicateBatches(deploymentId, username, current);
            }
        }

        private bool IsCurrentUser(string username)
            => !string.IsNullOrWhiteSpace(username) &&
               (_api.CurrentUsername is null || string.Equals(_api.CurrentUsername, username, StringComparison.OrdinalIgnoreCase));
    }
}
