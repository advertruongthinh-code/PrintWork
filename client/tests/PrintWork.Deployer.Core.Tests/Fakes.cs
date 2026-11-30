using System;
using System.Collections.Generic;
using System.Security.Cryptography;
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

        public List<RemoteCommand> LeaseCommands { get; } = new List<RemoteCommand>();
        public Action<string>? BeforeLeaseSwap { get; set; }

        /// <summary>Exit code returned for every command.</summary>
        public int CommandExitCode { get; set; }

        public Task<bool> ExistsAsync(string path, CancellationToken ct) => Task.FromResult(Files.ContainsKey(path));

        public Task WriteAtomicAsync(string path, byte[] content, string mode, int ownerUid, int ownerGid, CancellationToken ct)
        {
            Files[path] = new UTF8Encoding(false).GetString(content);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RemoteFileInfo>> ListAsync(string dir, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RemoteFileInfo>>(new List<RemoteFileInfo>());

        public Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct)
        {
            Commands.Add(cmd.Program + " " + string.Join(" ", cmd.Args));
            if (cmd.Program == "sh" && cmd.Elevate && cmd.Args.Count >= 4 && cmd.Args[3].EndsWith("/deploy.lock", StringComparison.Ordinal))
            {
                return Task.FromResult(LeaseCommand(cmd));
            }

            if (cmd.Program == "rm" && cmd.Args.Count == 2 && CommandExitCode == 0)
            {
                Files.Remove(cmd.Args[1]);
            }

            return Task.FromResult(new CommandResult(CommandExitCode, string.Empty, string.Empty));
        }

        private CommandResult LeaseCommand(RemoteCommand command)
        {
            LeaseCommands.Add(command);
            string path = command.Args[3];
            if (command.Args.Count == 4)
            {
                if (ReadFailure is not null)
                {
                    throw ReadFailure;
                }

                return Files.TryGetValue(path, out string? value)
                    ? new CommandResult(0, value, string.Empty) : new CommandResult(44, string.Empty, string.Empty);
            }

            BeforeLeaseSwap?.Invoke(path);
            using SHA256 sha = SHA256.Create();
            string hash = Files.TryGetValue(path, out string? current)
                ? BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(current))).Replace("-", string.Empty).ToLowerInvariant()
                : "missing";
            int status = hash == command.Args[4] ? CommandExitCode : 75;
            if (status == 0)
            {
                if (command.Args[5] == "release")
                {
                    Files.Remove(path);
                }
                else
                {
                    Files[path] = command.Stdin ?? string.Empty;
                }
            }

            return new CommandResult(status, string.Empty, string.Empty);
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
