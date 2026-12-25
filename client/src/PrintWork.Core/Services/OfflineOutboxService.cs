using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public enum OutboxStorageState { Ready, RecoveredFromBackup, Locked }

    public sealed class OutboxApplyResult
    {
        internal OutboxApplyResult(IReadOnlyList<long> syncedOrderIds, IReadOnlyList<OfflineOutboxItem> conflicts)
        {
            SyncedOrderIds = syncedOrderIds;
            Conflicts = conflicts;
        }

        public IReadOnlyList<long> SyncedOrderIds { get; }
        public IReadOnlyList<OfflineOutboxItem> Conflicts { get; }
    }

    /// <summary>
    /// Workshop offline queue for one deployment and one canonical account. Keeps the existing
    /// offline_outbox_&lt;scope&gt;.json format, writes durably, and never treats an unreadable file as empty.
    /// The newest instance owns the file: the copy of a shell that lost the window can neither send nor save over it.
    /// </summary>
    public sealed class OfflineOutboxService
    {
        public const int BatchSize = 50;
        private static readonly ConcurrentDictionary<string, FileOwner> Owners = new(StringComparer.OrdinalIgnoreCase);

        private readonly LocalConfigStore _store;
        private readonly FileOwner _file;
        private readonly object _sync = new();
        private List<OfflineOutboxItem> _items = new();

        public OfflineOutboxService(LocalConfigStore store, Guid deploymentId, string username)
        {
            if (deploymentId == Guid.Empty || string.IsNullOrWhiteSpace(username))
            {
                throw new ArgumentException("A verified deployment and canonical username are required.");
            }

            _store = store;
            DeploymentId = deploymentId;
            Username = username.Trim();
            _file = Owners.GetOrAdd(Path.GetFullPath(store.GetOfflineOutboxPath(deploymentId, Username)), _ => new FileOwner());
            lock (_file)
            {
                _file.Token = _sync;
                StorageState = Load();
            }
        }

        public Guid DeploymentId { get; }
        public string Username { get; }
        public OutboxStorageState StorageState { get; private set; }
        public bool IsLocked => StorageState == OutboxStorageState.Locked;

        /// <summary>Set after the session was revoked; cleared only by <see cref="Resume"/> for the same scope.</summary>
        public bool IsSuspended { get; private set; }
        /// <summary>False once another instance opened the same file.</summary>
        public bool IsOwner => ReferenceEquals(_file.Token, _sync);
        public bool CanSend => !IsLocked && !IsSuspended && IsOwner;

        public List<OfflineOutboxItem> Snapshot()
        {
            lock (_sync)
            {
                return new List<OfflineOutboxItem>(_items);
            }
        }

        public List<OfflineOutboxItem> PendingInOrder()
        {
            lock (_sync)
            {
                return _items.Where(item => item.SyncState == OfflineOutboxItem.SyncStatePending)
                    .OrderBy(item => item.QueuedAtMs).ToList();
            }
        }

        /// <summary>Appends new items, skipping any <c>client_op_id</c> already queued. Persists before publishing.</summary>
        public bool TryEnqueue(IEnumerable<OfflineOutboxItem> items)
        {
            lock (_sync)
            {
                if (IsLocked || !IsOwner)
                {
                    return false;
                }
                var known = new HashSet<string>(_items.Select(item => item.ClientOpId), StringComparer.Ordinal);
                var next = new List<OfflineOutboxItem>(_items);
                next.AddRange(items.Where(item => known.Add(item.ClientOpId)));
                PersistNoLock(next);
                return true;
            }
        }

        /// <summary>Persists the queue after in-place edits (conflict dismissal, retry counters).</summary>
        public void Commit(List<OfflineOutboxItem> items)
        {
            lock (_sync)
            {
                if (IsLocked)
                {
                    throw new InvalidOperationException("The offline queue is locked after an unreadable file.");
                }
                PersistNoLock(new List<OfflineOutboxItem>(items));
            }
        }

        /// <summary>Atomically removes conflict entries for one order and persists; returns false if locked or none matched.</summary>
        public bool TryDismissConflict(long orderId)
        {
            lock (_sync)
            {
                if (IsLocked || !IsOwner)
                {
                    return false;
                }
                var next = _items.Where(item => !(item.OrderId == orderId &&
                    string.Equals(item.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal))).ToList();
                if (next.Count == _items.Count)
                {
                    return false;
                }
                PersistNoLock(next);
                return true;
            }
        }

        public void Suspend() => IsSuspended = true;

        public bool Resume(Guid deploymentId, string username)
        {
            if (deploymentId != DeploymentId ||
                !string.Equals(username?.Trim(), Username, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            IsSuspended = false;
            return true;
        }

        public static BatchCompleteItemsRequest BuildRequest(IEnumerable<OfflineOutboxItem> chunk) => new()
        {
            Items = chunk.Select(item => new BatchCompleteItem
            {
                Id = item.OrderId,
                ExpectedRevision = item.ExpectedRevision,
                ExpectedFileVersion = item.ExpectedFileVersion,
                ExpectedFileGeneration = item.ExpectedFileGeneration,
                ClientOpId = item.ClientOpId,
                ClientCompletedAtMs = item.ClientCompletedAtMs,
            }).ToList(),
        };

        /// <summary>Removes synced items and marks rejected ones as conflicts, then persists once.</summary>
        public OutboxApplyResult ApplyResponse(IReadOnlyList<OfflineOutboxItem> chunk, BatchOrderResponse response,
            Func<BatchOrderFailed, string> conflictMessage)
        {
            lock (_sync)
            {
                var next = new List<OfflineOutboxItem>(_items);
                var synced = new List<long>();
                foreach (BatchOrderSucceeded ok in response.Succeeded)
                {
                    next.RemoveAll(item => item.OrderId == ok.Id && MatchesOp(item, ok.ClientOpId));
                    synced.Add(ok.Id);
                }

                var conflicts = new List<OfflineOutboxItem>();
                foreach (BatchOrderFailed fail in response.Failed)
                {
                    OfflineOutboxItem? item = chunk.FirstOrDefault(o => o.OrderId == fail.Id && MatchesOp(o, fail.ClientOpId));
                    if (item is null || !(fail.StatusCode == 400 || fail.StatusCode == 403 || fail.StatusCode == 404 ||
                        fail.StatusCode == 409 || fail.StatusCode == 422))
                    {
                        continue;
                    }
                    item.SyncState = OfflineOutboxItem.SyncStateConflict;
                    item.LastError = conflictMessage(fail);
                    conflicts.Add(item);
                }

                if (IsOwner)
                {
                    // Otherwise the new owner still holds these items and replays them with the same client_op_id.
                    PersistNoLock(next);
                }
                return new OutboxApplyResult(synced, conflicts);
            }
        }

        private static bool MatchesOp(OfflineOutboxItem item, string? clientOpId)
            => string.IsNullOrWhiteSpace(clientOpId) || string.Equals(item.ClientOpId, clientOpId, StringComparison.Ordinal);

        private void PersistNoLock(List<OfflineOutboxItem> next)
        {
            lock (_file)
            {
                if (!IsOwner)
                {
                    throw new InvalidOperationException("Another shell owns the offline queue file.");
                }
                _store.SaveOfflineOutbox(DeploymentId, Username, next);
            }
            _items = next;
        }

        private sealed class FileOwner
        {
            public volatile object? Token;
        }

        private OutboxStorageState Load()
        {
            List<OfflineOutboxItem>? loaded = null;
            DurableLoadStatus status;
            try
            {
                status = _store.ReadBytesDurable(_store.GetOfflineOutboxPath(DeploymentId, Username),
                    raw => (loaded = LocalConfigStore.DecodeOfflineOutbox(raw)) is not null);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                status = DurableLoadStatus.Unreadable;
            }

            _items = loaded ?? new List<OfflineOutboxItem>();
            return status switch
            {
                DurableLoadStatus.Unreadable => OutboxStorageState.Locked,
                DurableLoadStatus.RecoveredFromBackup => OutboxStorageState.RecoveredFromBackup,
                _ => OutboxStorageState.Ready,
            };
        }
    }
}
