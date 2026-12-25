using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class OfflineOutboxServiceTests
    {
        private static readonly Guid Deployment = Guid.Parse("77dd6a1d-342f-4ae7-a534-b27334063f13");
        private static readonly Guid OtherDeployment = Guid.Parse("fb96629e-184d-49ab-ac56-52d26d921e54");

        [Theory]
        [InlineData("revision_conflict", "loc:Err_revision_conflict")]
        [InlineData("Lenh da doi", "Lenh da doi")]
        [InlineData(null, "")]
        public void A_stored_code_becomes_text_and_a_sentence_of_an_older_file_stays(string? stored, string shown) =>
            Assert.Equal(shown, ErrorTranslator.TranslateStored(stored, new TestLocalizationProvider()));

        [Fact]
        public void The_newest_instance_owns_the_file_and_an_older_copy_can_neither_send_nor_save()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var first = new OfflineOutboxService(store, Deployment, "in01");
            Assert.True(first.TryEnqueue(new[] { Item("op-a", 1, 10) }));

            var second = new OfflineOutboxService(new LocalConfigStore(tmp.Path), Deployment, "IN01");
            Assert.True(second.TryEnqueue(new[] { Item("op-b", 2, 20) }));

            Assert.False(first.CanSend);
            Assert.False(first.TryEnqueue(new[] { Item("op-c", 3, 30) }));
            Assert.Throws<InvalidOperationException>(() => first.Commit(new List<OfflineOutboxItem>()));
            // A reply that arrives late at the old copy changes nothing on disk: the owner replays the same client_op_id.
            first.ApplyResponse(first.Snapshot(), new BatchOrderResponse { Succeeded = { new BatchOrderSucceeded { Id = 1, ClientOpId = "op-a" } } });

            Assert.True(second.CanSend);
            Assert.Equal(new[] { "op-a", "op-b" }, new OfflineOutboxService(store, Deployment, "in01").Snapshot().Select(i => i.ClientOpId));
            Assert.True(new OfflineOutboxService(store, Deployment, "in02").CanSend);
        }

        private static OfflineOutboxItem Item(string op, long orderId, long queuedAt) => new()
        {
            ClientOpId = op,
            Username = "in01",
            OrderId = orderId,
            QueuedAtMs = queuedAt,
        };

        [Fact]
        public void EnqueueKeepsOrderSkipsDuplicateOpIdsAndKeepsPreviousCopyAsBackup()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var outbox = new OfflineOutboxService(store, Deployment, "IN01");

            Assert.True(outbox.TryEnqueue(new[] { Item("op-b", 2, 20) }));
            Assert.True(outbox.TryEnqueue(new[] { Item("op-a", 1, 10), Item("op-b", 2, 20) }));

            var reloaded = new OfflineOutboxService(store, Deployment, "in01");
            Assert.Equal(OutboxStorageState.Ready, reloaded.StorageState);
            Assert.Equal(new[] { "op-a", "op-b" }, reloaded.PendingInOrder().Select(i => i.ClientOpId));
            string path = store.GetOfflineOutboxPath(Deployment, "in01");
            Assert.Single(LocalConfigStore.DecodeOfflineOutbox(File.ReadAllBytes(path + ".bak"))!);
            Assert.Empty(new OfflineOutboxService(store, OtherDeployment, "in01").Snapshot());
            Assert.Empty(new OfflineOutboxService(store, Deployment, "in02").Snapshot());
        }

        [Theory]
        [InlineData("")]
        [InlineData("[{\"client_op_id\":\"op-a\",\"order_id\":")]
        [InlineData("null")]
        public void UnreadableFileIsMovedAsideAndBackupIsRestored(string broken)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var outbox = new OfflineOutboxService(store, Deployment, "in01");
            outbox.TryEnqueue(new[] { Item("op-a", 1, 10) });
            outbox.TryEnqueue(new[] { Item("op-b", 2, 20) });
            string path = store.GetOfflineOutboxPath(Deployment, "in01");
            File.WriteAllText(path, broken);

            var recovered = new OfflineOutboxService(store, Deployment, "in01");

            Assert.Equal(OutboxStorageState.RecoveredFromBackup, recovered.StorageState);
            Assert.Equal("op-a", Assert.Single(recovered.Snapshot()).ClientOpId);
            Assert.Single(Directory.GetFiles(tmp.Path, Path.GetFileName(path) + ".corrupt-*"));
            Assert.Equal(OutboxStorageState.Ready, new OfflineOutboxService(store, Deployment, "in01").StorageState);
        }

        [Fact]
        public void UnreadableFileWithoutUsableBackupLocksNewEntriesForThatScopeOnly()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string path = store.GetOfflineOutboxPath(Deployment, "in01");
            File.WriteAllText(path, "[{\"client_op_id\":");
            File.WriteAllText(path + ".bak", "{");

            var locked = new OfflineOutboxService(store, Deployment, "in01");

            Assert.True(locked.IsLocked);
            Assert.False(locked.CanSend);
            Assert.False(locked.TryEnqueue(new[] { Item("op-a", 1, 10) }));
            Assert.Throws<InvalidOperationException>(() => locked.Commit(new List<OfflineOutboxItem>()));
            Assert.False(File.Exists(path));
            Assert.Equal("{", File.ReadAllText(path + ".bak"));
            Assert.True(new OfflineOutboxService(store, OtherDeployment, "in01").TryEnqueue(new[] { Item("op-x", 9, 1) }));
        }

        [Fact]
        public void LeftoverTempFileFromInterruptedWriteDoesNotHideTheLastGoodQueue()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            new OfflineOutboxService(store, Deployment, "in01").TryEnqueue(new[] { Item("op-a", 1, 10) });
            string path = store.GetOfflineOutboxPath(Deployment, "in01");
            File.WriteAllText(path + ".tmp." + Guid.NewGuid().ToString("N"), "[{\"client_op_id\":\"op-");

            var reloaded = new OfflineOutboxService(store, Deployment, "in01");

            Assert.Equal(OutboxStorageState.Ready, reloaded.StorageState);
            Assert.Equal("op-a", Assert.Single(reloaded.Snapshot()).ClientOpId);
        }

        [Fact]
        public void SuspendedQueueResumesOnlyForTheSameAccountAndDeployment()
        {
            using var tmp = new TempDirScope();
            var outbox = new OfflineOutboxService(new LocalConfigStore(tmp.Path), Deployment, "in01");

            outbox.Suspend();
            Assert.False(outbox.CanSend);
            Assert.False(outbox.Resume(Deployment, "in02"));
            Assert.False(outbox.Resume(OtherDeployment, "in01"));
            Assert.False(outbox.CanSend);
            Assert.True(outbox.Resume(Deployment, " IN01 "));
            Assert.True(outbox.CanSend);
        }

        [Fact]
        public void ApplyResponseRemovesSyncedMarksRejectedAndKeepsTransientFailures()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var outbox = new OfflineOutboxService(store, Deployment, "in01");
            outbox.TryEnqueue(new[] { Item("op-a", 1, 10), Item("op-b", 2, 20), Item("op-c", 3, 30) });
            List<OfflineOutboxItem> chunk = outbox.PendingInOrder();
            BatchCompleteItemsRequest request = OfflineOutboxService.BuildRequest(chunk);
            Assert.Equal(new[] { "op-a", "op-b", "op-c" }, request.Items.Select(i => i.ClientOpId));

            OutboxApplyResult result = outbox.ApplyResponse(chunk, new BatchOrderResponse
            {
                Succeeded = new List<BatchOrderSucceeded> { new() { Id = 1, ClientOpId = "op-a" } },
                Failed = new List<BatchOrderFailed>
                {
                    new() { Id = 2, ClientOpId = "op-b", StatusCode = 409, ErrorCode = "revision_conflict" },
                    new() { Id = 3, ClientOpId = "op-c", StatusCode = 500, ErrorCode = "internal_error" },
                },
            });

            Assert.Equal(new[] { 1L }, result.SyncedOrderIds);
            Assert.Equal(2L, Assert.Single(result.Conflicts).OrderId);
            List<OfflineOutboxItem> stored = new OfflineOutboxService(store, Deployment, "in01").Snapshot();
            Assert.Equal(new[] { "op-b", "op-c" }, stored.Select(i => i.ClientOpId));
            Assert.Equal(OfflineOutboxItem.SyncStateConflict, stored[0].SyncState);
            Assert.Equal("revision_conflict", stored[0].LastError);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, stored[1].SyncState);
        }

        [Fact]
        public void TryDismissConflict_RemovesOnlyTargetConflictAtomically_AndRespectsLock()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var outbox = new OfflineOutboxService(store, Deployment, "in01");
            OfflineOutboxItem conflict1 = Item("op-1c", 1, 10);
            conflict1.SyncState = OfflineOutboxItem.SyncStateConflict;
            OfflineOutboxItem pending1 = Item("op-1p", 1, 20);
            OfflineOutboxItem conflict2 = Item("op-2c", 2, 30);
            conflict2.SyncState = OfflineOutboxItem.SyncStateConflict;
            Assert.True(outbox.TryEnqueue(new[] { conflict1, pending1, conflict2 }));

            Assert.False(outbox.TryDismissConflict(999));
            Assert.True(outbox.TryDismissConflict(1));
            Assert.False(outbox.TryDismissConflict(1));

            List<string> remaining = new OfflineOutboxService(store, Deployment, "in01").Snapshot()
                .Select(i => i.ClientOpId).ToList();
            Assert.Equal(new[] { "op-1p", "op-2c" }, remaining);

            string lockedPath = store.GetOfflineOutboxPath(OtherDeployment, "in01");
            File.WriteAllText(lockedPath, "[{\"client_op_id\":");
            File.WriteAllText(lockedPath + ".bak", "{");
            var locked = new OfflineOutboxService(store, OtherDeployment, "in01");
            Assert.True(locked.IsLocked);
            Assert.False(locked.TryDismissConflict(1));
        }
    }
}
