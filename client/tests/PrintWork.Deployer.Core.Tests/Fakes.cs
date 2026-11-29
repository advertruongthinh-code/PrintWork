using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Core.Tests
{
    /// <summary>In-memory NAS used by the lock tests: one file store behind both interfaces.</summary>
    internal sealed class FakeNas : ISshSession, IRemoteFileSystem
    {
        public Dictionary<string, string> Files { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public List<string> Commands { get; } = new List<string>();

        /// <summary>Exit code returned for every command.</summary>
        public int CommandExitCode { get; set; }

        /// <summary>Runs after every atomic write; lets a test simulate another Deployer.</summary>
        public Action<string>? AfterWrite { get; set; }

        public Task<bool> ExistsAsync(string path, CancellationToken ct) => Task.FromResult(Files.ContainsKey(path));

        public Task WriteAtomicAsync(string path, byte[] content, string mode, int ownerUid, int ownerGid, CancellationToken ct)
        {
            Files[path] = new UTF8Encoding(false).GetString(content);
            AfterWrite?.Invoke(path);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RemoteFileInfo>> ListAsync(string dir, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RemoteFileInfo>>(new List<RemoteFileInfo>());

        public Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct)
        {
            Commands.Add(cmd.Program + " " + string.Join(" ", cmd.Args));
            if (cmd.Program == "rm" && cmd.Args.Count == 2 && CommandExitCode == 0)
            {
                Files.Remove(cmd.Args[1]);
            }

            return Task.FromResult(new CommandResult(CommandExitCode, string.Empty, string.Empty));
        }

        public Task UploadAsync(string localPath, string remotePath, CancellationToken ct) => Task.CompletedTask;

        /// <summary>When set, every read fails with it (simulates a timeout or cancel after a write).</summary>
        public Exception? ReadFailure { get; set; }

        public Task<string> ReadAllTextAsync(string remotePath, CancellationToken ct)
        {
            if (ReadFailure is not null)
            {
                throw ReadFailure;
            }

            return Task.FromResult(Files[remotePath]);
        }
    }
}
