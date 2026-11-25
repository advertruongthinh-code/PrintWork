using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrintWork.Core.Services
{
    public sealed class PostProcessIndexEntry
    {
        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("revision")]
        public long Revision { get; set; }

        [JsonPropertyName("done_at_ms")]
        public long? DoneAtMs { get; set; }

        [JsonPropertyName("post_process_ids")]
        public long[] PostProcessIds { get; set; } = Array.Empty<long>();

        [JsonPropertyName("last_used_seq")]
        public long LastUsedSeq { get; set; }
    }

    public sealed class PostProcessIndexStore
    {
        public const int DefaultMaxEntries = 25_000;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false,
        };

        private readonly LocalConfigStore _configStore;
        private readonly int _maxEntries;
        private readonly object _sync = new();
        private Dictionary<long, PostProcessIndexEntry>? _entries;
        private long _nextSeq;
        private bool _dirty;

        public PostProcessIndexStore(LocalConfigStore configStore, int maxEntries = DefaultMaxEntries)
        {
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
            _maxEntries = Math.Max(1, maxEntries);
        }

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    EnsureLoadedNoLock();
                    return _entries!.Count;
                }
            }
        }

        public bool TryGet(long orderId, long revision, long? doneAtMs, out long[] postProcessIds)
        {
            lock (_sync)
            {
                EnsureLoadedNoLock();
                if (_entries!.TryGetValue(orderId, out PostProcessIndexEntry? entry) &&
                    entry.Revision == revision &&
                    entry.DoneAtMs == doneAtMs)
                {
                    entry.LastUsedSeq = ++_nextSeq;
                    postProcessIds = entry.PostProcessIds ?? Array.Empty<long>();
                    return true;
                }

                postProcessIds = Array.Empty<long>();
                return false;
            }
        }

        public void SetBatchEntry(long orderId, long revision, long? doneAtMs, IEnumerable<long> postProcessIds)
        {
            lock (_sync)
            {
                EnsureLoadedNoLock();
                UpsertNoLock(orderId, revision, doneAtMs, postProcessIds);
            }
        }

        public void SetPassiveEntry(long orderId, long revision, long? doneAtMs, IEnumerable<long> postProcessIds)
        {
            lock (_sync)
            {
                EnsureLoadedNoLock();
                UpsertNoLock(orderId, revision, doneAtMs, postProcessIds);
                FlushNoLock();
            }
        }

        public void Flush()
        {
            lock (_sync)
            {
                EnsureLoadedNoLock();
                FlushNoLock();
            }
        }

        private void UpsertNoLock(long orderId, long revision, long? doneAtMs, IEnumerable<long> postProcessIds)
        {
            long[] ids = postProcessIds?.Distinct().ToArray() ?? Array.Empty<long>();
            _entries![orderId] = new PostProcessIndexEntry
            {
                OrderId = orderId,
                Revision = revision,
                DoneAtMs = doneAtMs,
                PostProcessIds = ids,
                LastUsedSeq = ++_nextSeq,
            };
            _dirty = true;

            while (_entries.Count > _maxEntries)
            {
                long oldestKey = -1;
                long minSeq = long.MaxValue;
                foreach (KeyValuePair<long, PostProcessIndexEntry> kv in _entries)
                {
                    if (kv.Value.LastUsedSeq < minSeq)
                    {
                        minSeq = kv.Value.LastUsedSeq;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey < 0)
                {
                    break;
                }
                _entries.Remove(oldestKey);
            }
        }

        private void EnsureLoadedNoLock()
        {
            if (_entries is not null)
            {
                return;
            }

            _entries = new Dictionary<long, PostProcessIndexEntry>();
            string path = _configStore.PostProcessIndexPath;
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                List<PostProcessIndexEntry>? list = JsonSerializer.Deserialize<List<PostProcessIndexEntry>>(raw, JsonOptions);
                if (list is null)
                {
                    return;
                }

                long maxSeq = 0;
                foreach (PostProcessIndexEntry item in list)
                {
                    if (item.OrderId <= 0)
                    {
                        continue;
                    }
                    item.PostProcessIds ??= Array.Empty<long>();
                    _entries[item.OrderId] = item;
                    if (item.LastUsedSeq > maxSeq)
                    {
                        maxSeq = item.LastUsedSeq;
                    }
                }
                _nextSeq = maxSeq;

                while (_entries.Count > _maxEntries)
                {
                    long oldestKey = _entries.OrderBy(kv => kv.Value.LastUsedSeq).First().Key;
                    _entries.Remove(oldestKey);
                    _dirty = true;
                }
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"PostProcessIndexStore corrupt cache reset: {ex.Message}");
                _entries.Clear();
                _nextSeq = 0;
            }
        }

        private void FlushNoLock()
        {
            if (!_dirty || _entries is null)
            {
                return;
            }

            List<PostProcessIndexEntry> payload = _entries.Values.OrderBy(e => e.LastUsedSeq).ToList();
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            _configStore.WriteBytesAtomic(_configStore.PostProcessIndexPath, Encoding.UTF8.GetBytes(json));
            _dirty = false;
        }
    }
}
