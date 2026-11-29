using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Tests
{
    /// <summary>Records every command and answers from a script, so command builders can be checked without a NAS.</summary>
    internal sealed class FakeSshSession : ISshSession
    {
        private readonly Func<RemoteCommand, CommandResult> _answer;

        public FakeSshSession(Func<RemoteCommand, CommandResult> answer)
        {
            _answer = answer;
        }

        public List<RemoteCommand> Commands { get; } = new List<RemoteCommand>();

        public Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct)
        {
            Commands.Add(cmd);
            return Task.FromResult(_answer(cmd));
        }

        public List<(string Local, string Remote)> Uploads { get; } = new List<(string Local, string Remote)>();

        /// <summary>Runs while an upload is "in progress" (the local file still exists), so a test can look at the spool folder.</summary>
        public Action<string, string>? OnUpload { get; set; }

        public Task UploadAsync(string localPath, string remotePath, CancellationToken ct)
        {
            Uploads.Add((localPath, remotePath));
            OnUpload?.Invoke(localPath, remotePath);
            return Task.CompletedTask;
        }

        public Task<string> ReadAllTextAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();

        public static CommandResult Ok(string stdout = "") => new CommandResult(0, stdout, string.Empty);

        public static CommandResult Exit(int code, string stdout = "") => new CommandResult(code, stdout, string.Empty);

        public static CommandResult WithStderr(int code, string stdout, string stderr) => new CommandResult(code, stdout, stderr);
    }
}
