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
        Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default);
        string? BuildUncPath(string? relPath);
    }

    public sealed class LocalSmbProbe : ILocalSmbProbe
    {
        private static readonly SemaphoreSlim ProbeSemaphore = new(4, 4);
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

            string trimmedRel = relPath!.Trim();
            if (trimmedRel.StartsWith("\\", StringComparison.Ordinal) ||
                trimmedRel.StartsWith("/", StringComparison.Ordinal) ||
                trimmedRel.Contains("..") ||
                trimmedRel.Contains(":") ||
                trimmedRel.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return null;
            }

            string normalized = trimmedRel.Normalize().Replace('/', '\\').TrimStart('\\');
            if (normalized.Length == 0)
            {
                return null;
            }

            string root = _configStore.LoadConfig().WorkshopUncRoot.Trim().TrimEnd('\\');
            if (string.IsNullOrEmpty(root) || !root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return null;
            }
            return $"{root}\\{normalized}";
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

            if (!await ProbeSemaphore.WaitAsync(timeout ?? TimeSpan.FromSeconds(3), ct))
            {
                return LocalSmbCheckResult.TimedOut;
            }

            try
            {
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
            finally
            {
                ProbeSemaphore.Release();
            }
        }

        public bool OpenInExplorer(string? relPath)
        {
            return LaunchExplorer(BuildUncPath(relPath));
        }

        public async Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default)
        {
            string? uncPath = BuildUncPath(relPath);
            if (uncPath is null)
            {
                return false;
            }

            try
            {
                string? resolvedArgs = await Task.Run(() =>
                {
                    if (File.Exists(uncPath))
                    {
                        return $"/select,\"{uncPath}\"";
                    }
                    string? parent = Path.GetDirectoryName(uncPath);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    {
                        return $"\"{parent}\"";
                    }
                    string root = _configStore.LoadConfig().WorkshopUncRoot.Trim().TrimEnd('\\');
                    if (root.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(root))
                    {
                        return $"\"{root}\"";
                    }
                    return null;
                }, ct);

                if (string.IsNullOrEmpty(resolvedArgs))
                {
                    return false;
                }

                return StartExplorerProcess(resolvedArgs!);
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"OpenInExplorerAsync failed: {ex.Message}");
                return false;
            }
        }

        private bool LaunchExplorer(string? uncPath)
        {
            if (uncPath is null)
            {
                return false;
            }
            try
            {
                string? targetDir = Path.GetDirectoryName(uncPath);
                string args = File.Exists(uncPath)
                    ? $"/select,\"{uncPath}\""
                    : (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir)
                        ? $"\"{targetDir}\""
                        : string.Empty);
                if (string.IsNullOrEmpty(args))
                {
                    return false;
                }
                return StartExplorerProcess(args);
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"OpenInExplorer failed: {ex.Message}");
                return false;
            }
        }

        private static bool StartExplorerProcess(string args)
        {
            string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string explorerExe = Path.Combine(windir, "explorer.exe");
            Process.Start(new ProcessStartInfo(explorerExe, args) { UseShellExecute = false });
            return true;
        }
    }
}
