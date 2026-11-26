using System;
using System.Collections.Generic;
using System.IO;

namespace PrintWork.Core.Services
{
    public sealed class ThumbnailByteCacheService
    {
        public const long DefaultMaxBytes = 64L * 1024L * 1024L;

        private readonly LocalConfigStore _configStore;
        private readonly long _maxBytes;
        private readonly object _sync = new();
        private readonly LinkedList<CacheEntry> _lru = new();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _index = new(StringComparer.Ordinal);
        private string _currentDirectory;
        private long _totalBytes;

        public ThumbnailByteCacheService(LocalConfigStore configStore, long maxBytes = DefaultMaxBytes)
        {
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
            if (maxBytes <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            }
            _maxBytes = maxBytes;
            _currentDirectory = _configStore.GetDefaultThumbsCacheDirectory();
            LoadDirectoryNoLock();
        }

        public long CurrentBytes
        {
            get
            {
                lock (_sync)
                {
                    return _totalBytes;
                }
            }
        }

        public int EntryCount
        {
            get
            {
                lock (_sync)
                {
                    return _index.Count;
                }
            }
        }

        public string CurrentDirectory
        {
            get
            {
                lock (_sync)
                {
                    return _currentDirectory;
                }
            }
        }

        public void SetScope(Guid? deploymentId, string? username)
        {
            string nextDir = deploymentId.HasValue && deploymentId.Value != Guid.Empty && !string.IsNullOrWhiteSpace(username)
                ? _configStore.GetThumbsCacheDirectory(deploymentId.Value, username!)
                : _configStore.GetDefaultThumbsCacheDirectory();

            lock (_sync)
            {
                if (string.Equals(_currentDirectory, nextDir, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _currentDirectory = nextDir;
                LoadDirectoryNoLock();
            }
        }

        public bool TryGet(string? thumbKey, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (!TryNormalizeStem(thumbKey, out string stem))
            {
                return false;
            }

            lock (_sync)
            {
                if (!_index.TryGetValue(stem, out LinkedListNode<CacheEntry>? node))
                {
                    return false;
                }

                string path = GetEntryPathNoLock(stem);
                if (!File.Exists(path))
                {
                    RemoveEntryNoLock(node);
                    return false;
                }

                try
                {
                    byte[] data = File.ReadAllBytes(path);
                    if (data.Length == 0)
                    {
                        RemoveEntryNoLock(node);
                        TryDeleteFile(path);
                        return false;
                    }

                    PromoteToMruNoLock(node);
                    TryTouchUtcNoLock(path);
                    bytes = data;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        public void Put(string? thumbKey, byte[] jpegBytes)
        {
            if (!TryNormalizeStem(thumbKey, out string stem) || jpegBytes is null || jpegBytes.Length == 0)
            {
                return;
            }
            if (jpegBytes.LongLength > _maxBytes)
            {
                return;
            }

            lock (_sync)
            {
                try
                {
                    Directory.CreateDirectory(_currentDirectory);
                    string targetPath = GetEntryPathNoLock(stem);
                    string tmpPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
                    File.WriteAllBytes(tmpPath, jpegBytes);
                    try
                    {
                        if (File.Exists(targetPath))
                        {
                            File.Replace(tmpPath, targetPath, null);
                        }
                        else
                        {
                            File.Move(tmpPath, targetPath);
                        }
                    }
                    finally
                    {
                        TryDeleteFile(tmpPath);
                    }

                    if (_index.TryGetValue(stem, out LinkedListNode<CacheEntry>? existing))
                    {
                        _totalBytes -= existing.Value.Size;
                        _lru.Remove(existing);
                        _index.Remove(stem);
                    }

                    var entry = new CacheEntry(stem, jpegBytes.LongLength);
                    LinkedListNode<CacheEntry> node = _lru.AddLast(entry);
                    _index[stem] = node;
                    _totalBytes += entry.Size;

                    EvictExcessNoLock();
                }
                catch
                {
                    // Disk cache write failures must never break thumbnail rendering.
                }
            }
        }

        public static bool IsValidKey(string? thumbKey) => TryNormalizeStem(thumbKey, out _);

        private static bool TryNormalizeStem(string? thumbKey, out string stem)
        {
            stem = string.Empty;
            if (string.IsNullOrWhiteSpace(thumbKey))
            {
                return false;
            }
            string key = thumbKey!;
            if (key.Length > 128)
            {
                return false;
            }
            string candidate = key.EndsWith(".jpg", StringComparison.Ordinal)
                ? key.Substring(0, key.Length - 4)
                : key;
            if (candidate.Length == 0)
            {
                return false;
            }
            for (int i = 0; i < candidate.Length; i++)
            {
                char ch = candidate[i];
                bool ok = (ch >= 'a' && ch <= 'z') ||
                    (ch >= 'A' && ch <= 'Z') ||
                    (ch >= '0' && ch <= '9') ||
                    ch == '_' || ch == '-';
                if (!ok)
                {
                    return false;
                }
            }
            stem = candidate;
            return true;
        }

        private void LoadDirectoryNoLock()
        {
            _lru.Clear();
            _index.Clear();
            _totalBytes = 0;

            if (!Directory.Exists(_currentDirectory))
            {
                return;
            }

            try
            {
                foreach (string tmpFile in Directory.EnumerateFiles(_currentDirectory, "*.tmp.*"))
                {
                    TryDeleteFile(tmpFile);
                }

                var items = new List<(string Key, long Size, DateTime LastWriteUtc)>();
                foreach (string file in Directory.EnumerateFiles(_currentDirectory, "*.jpg"))
                {
                    string key = Path.GetFileNameWithoutExtension(file);
                    if (!IsValidKey(key))
                    {
                        continue;
                    }
                    var fi = new FileInfo(file);
                    if (!fi.Exists || fi.Length <= 0)
                    {
                        TryDeleteFile(file);
                        continue;
                    }
                    items.Add((key, fi.Length, fi.LastWriteTimeUtc));
                }

                items.Sort((a, b) => DateTime.Compare(a.LastWriteUtc, b.LastWriteUtc));
                foreach ((string key, long size, DateTime _) in items)
                {
                    if (_index.ContainsKey(key))
                    {
                        continue;
                    }
                    var entry = new CacheEntry(key, size);
                    LinkedListNode<CacheEntry> node = _lru.AddLast(entry);
                    _index[key] = node;
                    _totalBytes += size;
                }

                EvictExcessNoLock();
            }
            catch
            {
                // Best-effort directory scan.
            }
        }

        private void EvictExcessNoLock()
        {
            while (_totalBytes > _maxBytes && _lru.First is not null)
            {
                LinkedListNode<CacheEntry> oldest = _lru.First;
                string path = GetEntryPathNoLock(oldest.Value.Key);
                RemoveEntryNoLock(oldest);
                TryDeleteFile(path);
            }
        }

        private void PromoteToMruNoLock(LinkedListNode<CacheEntry> node)
        {
            if (node.List == _lru && node != _lru.Last)
            {
                _lru.Remove(node);
                _lru.AddLast(node);
            }
        }

        private void RemoveEntryNoLock(LinkedListNode<CacheEntry> node)
        {
            _totalBytes = Math.Max(0, _totalBytes - node.Value.Size);
            _index.Remove(node.Value.Key);
            _lru.Remove(node);
        }

        private string GetEntryPathNoLock(string key) => Path.Combine(_currentDirectory, key + ".jpg");

        private static void TryTouchUtcNoLock(string path)
        {
            try
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch
            {
                // Best-effort LRU timestamp update.
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        private sealed class CacheEntry
        {
            public CacheEntry(string key, long size)
            {
                Key = key;
                Size = size;
            }

            public string Key { get; }
            public long Size { get; }
        }
    }
}
