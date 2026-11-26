using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media.Imaging;

namespace PrintWork.Desktop.Services
{
    public sealed class WpfThumbnailImageCache
    {
        // Strictly < 15 MiB BGRA32 decoded bitmap cache budget.
        public const long MaxBudgetBytes = 14L * 1024L * 1024L;

        private readonly long _maxBytes;
        private readonly object _sync = new();
        private readonly LinkedList<CacheEntry> _lru = new();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _index = new(StringComparer.Ordinal);
        private long _currentBytes;

        public WpfThumbnailImageCache(long maxBytes = MaxBudgetBytes)
        {
            if (maxBytes <= 0 || maxBytes >= 15L * 1024L * 1024L)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            }
            _maxBytes = maxBytes;
        }

        public long MaxBytes => _maxBytes;

        public long CurrentBytes
        {
            get
            {
                lock (_sync)
                {
                    return _currentBytes;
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

        public bool TryGet(string? thumbKey, int decodePixelWidth, out BitmapSource? image)
        {
            image = null;
            if (string.IsNullOrWhiteSpace(thumbKey) || decodePixelWidth <= 0)
            {
                return false;
            }

            string compositeKey = BuildCompositeKey(thumbKey!, decodePixelWidth);
            lock (_sync)
            {
                if (!_index.TryGetValue(compositeKey, out LinkedListNode<CacheEntry>? node))
                {
                    return false;
                }
                if (node.List == _lru && node != _lru.Last)
                {
                    _lru.Remove(node);
                    _lru.AddLast(node);
                }
                image = node.Value.Image;
                return true;
            }
        }

        public BitmapSource? DecodeAndCache(string? thumbKey, byte[] jpegBytes, int decodePixelWidth)
        {
            if (string.IsNullOrWhiteSpace(thumbKey) || jpegBytes is null || jpegBytes.Length == 0 || decodePixelWidth <= 0)
            {
                return null;
            }

            string compositeKey = BuildCompositeKey(thumbKey!, decodePixelWidth);
            lock (_sync)
            {
                if (_index.TryGetValue(compositeKey, out LinkedListNode<CacheEntry>? hit))
                {
                    if (hit.List == _lru && hit != _lru.Last)
                    {
                        _lru.Remove(hit);
                        _lru.AddLast(hit);
                    }
                    return hit.Value.Image;
                }
            }

            BitmapImage decoded;
            using (var ms = new MemoryStream(jpegBytes, writable: false))
            {
                decoded = new BitmapImage();
                decoded.BeginInit();
                decoded.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                decoded.CacheOption = BitmapCacheOption.OnLoad;
                decoded.DecodePixelWidth = decodePixelWidth;
                decoded.StreamSource = ms;
                decoded.EndInit();
                decoded.Freeze();
            }

            long estimatedBytes = Math.Max(4096L, (long)decoded.PixelWidth * decoded.PixelHeight * 4L);
            if (estimatedBytes > _maxBytes)
            {
                return decoded;
            }

            lock (_sync)
            {
                if (_index.TryGetValue(compositeKey, out LinkedListNode<CacheEntry>? existing))
                {
                    _currentBytes = Math.Max(0, _currentBytes - existing.Value.EstimatedBytes);
                    _lru.Remove(existing);
                    _index.Remove(compositeKey);
                }

                while (_currentBytes + estimatedBytes > _maxBytes && _lru.First is not null)
                {
                    LinkedListNode<CacheEntry> oldest = _lru.First;
                    _currentBytes = Math.Max(0, _currentBytes - oldest.Value.EstimatedBytes);
                    _index.Remove(oldest.Value.CompositeKey);
                    _lru.RemoveFirst();
                }

                var entry = new CacheEntry(compositeKey, decoded, estimatedBytes);
                LinkedListNode<CacheEntry> node = _lru.AddLast(entry);
                _index[compositeKey] = node;
                _currentBytes += estimatedBytes;
            }

            return decoded;
        }

        public void Clear()
        {
            lock (_sync)
            {
                _lru.Clear();
                _index.Clear();
                _currentBytes = 0;
            }
        }

        private static string BuildCompositeKey(string thumbKey, int decodePixelWidth)
            => $"{thumbKey}|{decodePixelWidth}";

        private sealed class CacheEntry
        {
            public CacheEntry(string compositeKey, BitmapSource image, long estimatedBytes)
            {
                CompositeKey = compositeKey;
                Image = image;
                EstimatedBytes = estimatedBytes;
            }

            public string CompositeKey { get; }
            public BitmapSource Image { get; }
            public long EstimatedBytes { get; }
        }
    }
}
