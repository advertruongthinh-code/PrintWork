using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    /// <summary>
    /// "Seen" marks the server has not answered yet, for one deployment, one account and one PC (ADR #211). They hold no work: when the file cannot
    /// be read or written the marks stay in memory and still go out. The caller serializes access.
    /// </summary>
    public sealed class SeenAckOutboxService
    {
        private readonly LocalConfigStore _store;
        private readonly string _path;
        private readonly bool _locked;

        public SeenAckOutboxService(LocalConfigStore store, Guid deploymentId, string username, string deviceId)
        {
            _store = store;
            _path = store.GetSeenAckOutboxPath(deploymentId, username, deviceId);
            List<DeliveryAckItem>? loaded = null;
            try
            {
                DurableLoadStatus status = store.ReadBytesDurable(_path, raw =>
                    raw.Length != 0 && (loaded = JsonSerializer.Deserialize<List<DeliveryAckItem>>(raw, LocalConfigStore.JsonOptions)) is not null);
                _locked = status == DurableLoadStatus.Unreadable && File.Exists(_path); // held by another program
                if (status == DurableLoadStatus.Unreadable && !_locked && File.Exists(_path + ".bak"))
                {
                    // Both copies are damaged: the backup goes aside as well, or no mark could be saved on this PC again.
                    File.Move(_path + ".bak", $"{_path}.bak.corrupt-{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}");
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _locked = true;
            }
            // One entry the server cannot read would refuse the whole request, and every later mark with it.
            Items = (loaded ?? new List<DeliveryAckItem>())
                .Where(i => i is { Milestone: DeliveryAckItem.Seen, OrderId: > 0, DeliverySeq: > 0, FileVersion: > 0 } && !string.IsNullOrWhiteSpace(i.DeliveryId))
                .GroupBy(i => i.DeliveryId).Select(g => g.First()).ToList();
        }

        public IReadOnlyList<DeliveryAckItem> Items { get; private set; }

        /// <summary>False when the mark of this delivery waits already.</summary>
        public bool Add(DeliveryAckItem item)
        {
            if (Items.Any(i => i.DeliveryId == item.DeliveryId))
            {
                return false;
            }
            Save(Items.Concat(new[] { item }));
            return true;
        }

        public void Remove(IEnumerable<string> deliveryIds)
        {
            var answered = new HashSet<string>(deliveryIds, StringComparer.Ordinal);
            Save(Items.Where(i => !answered.Contains(i.DeliveryId)));
        }

        private void Save(IEnumerable<DeliveryAckItem> items)
        {
            Items = items.ToList();
            if (_locked)
            {
                return; // never written over a file that could not be read
            }
            try
            {
                _store.WriteBytesDurable(_path, JsonSerializer.SerializeToUtf8Bytes(Items, LocalConfigStore.JsonOptions));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _store.LogWarning($"Seen marks could not be saved: {ex.GetType().Name}");
            }
        }
    }
}
