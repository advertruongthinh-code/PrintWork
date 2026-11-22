using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace PrintWork.Core.Services
{
    public enum LocalSmbCheckResult
    {
        Exists = 0,
        Missing = 1,
        TimedOut = 2,
        InvalidPath = 3,
    }

    public interface ILocalSmbProbe
    {
        Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default);
        bool OpenInExplorer(string? relPath);
        string? BuildUncPath(string? relPath);
    }

    public sealed class LocalSmbProbe : ILocalSmbProbe
    {
        private readonly LocalConfigStore _configStore;

        public LocalSmbProbe(LocalConfigStore configStore)
        {
            _configStore = configStore;
        }

        public string? BuildUncPath(string? relPath)
        {
            if (string.IsNullOrWhiteSpace(relPath))
            {
                return null;
            }

            string normalized = relPath!.Trim().Normalize().Replace('/', '\\').TrimStart('\\');
            if (normalized.Length == 0 || normalized.Contains("..") || normalized.Contains(":"))
            {
                return null;
            }

            string root = _configStore.LoadConfig().WorkshopUncRoot.Trim().TrimEnd('\\');
            return string.IsNullOrEmpty(root) ? null : $"{root}\\{normalized}";
        }

        public async Task<LocalSmbCheckResult> CheckFileExistsAsync(
            string? relPath,
            TimeSpan? timeout = null,
            CancellationToken ct = default)
        {
            string? uncPath = BuildUncPath(relPath);
            if (uncPath is null)
            {
                return LocalSmbCheckResult.InvalidPath;
            }

            TimeSpan effectiveTimeout = timeout ?? TimeSpan.FromSeconds(3);
            Task<bool> probeTask = Task.Run(() => File.Exists(uncPath), ct);
            Task completed = await Task.WhenAny(probeTask, Task.Delay(effectiveTimeout, ct));
            if (completed != probeTask)
            {
                ct.ThrowIfCancellationRequested();
                return LocalSmbCheckResult.TimedOut;
            }

            return await probeTask ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing;
        }

        public bool OpenInExplorer(string? relPath)
        {
            string? uncPath = BuildUncPath(relPath);
            if (uncPath is null)
            {
                return false;
            }

            try
            {
                string args = File.Exists(uncPath)
                    ? $"/select,\"{uncPath}\""
                    : $"\"{Path.GetDirectoryName(uncPath) ?? _configStore.LoadConfig().WorkshopUncRoot}\"";
                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
                return true;
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"OpenInExplorer failed: {ex.Message}");
                return false;
            }
        }
    }
}
