using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PrintWork.Deployer.Remote.Ssh
{
    /// <summary>
    /// One SSH connection to a NAS. Commands go through ShellQuote (the only place an argument becomes shell text); secrets only travel
    /// as stdin. The administrator password is held here for sudo and cleared on Dispose. It was checked against a real NAS only in the
    /// QA smoke step, not by unit tests (there is no SSH server in the test run).
    /// </summary>
    public sealed class SshNetSession : ISshSession, IDisposable
    {
        private const int MaxOutputChars = 8 * 1024 * 1024;
        private const int MaxReadTextBytes = 1024 * 1024;
        private const int UploadChunkBytes = 64 * 1024;

        // A password this short would also match ordinary output, so scrubbing it would damage results.
        private const int MinScrubLength = 6;

        private readonly SshClient _client;
        private readonly TimeSpan _commandTimeout;
        private string? _sudoPassword;

        internal SshNetSession(SshClient client, string sudoPassword, TimeSpan commandTimeout)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _sudoPassword = sudoPassword ?? throw new ArgumentNullException(nameof(sudoPassword));
            _commandTimeout = commandTimeout;
        }

        public bool IsConnected => _client.IsConnected;

        public async Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct)
        {
            if (cmd is null)
            {
                throw new ArgumentNullException(nameof(cmd));
            }

            string line = ShellQuote.BuildLine(cmd);
            byte[] stdin = new UTF8Encoding(false).GetBytes(ShellQuote.BuildStdin(cmd, _sudoPassword));
            try
            {
                return await ExecuteAsync(line, stdin, null, ct).ConfigureAwait(false);
            }
            finally
            {
                Array.Clear(stdin, 0, stdin.Length);
            }
        }

        /// <summary>Streams a local file into "cat &gt; remote" (no SFTP needed, DSM may have it switched off) and checks the byte count afterwards.</summary>
        public async Task UploadAsync(string localPath, string remotePath, CancellationToken ct)
        {
            string remote = Arg.AbsolutePath(remotePath, "remote path");
            FileInfo info;
            try
            {
                info = new FileInfo(localPath ?? throw new ArgumentNullException(nameof(localPath)));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is UnauthorizedAccessException || ex is PathTooLongException)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the local file to upload is not valid");
            }

            if (!info.Exists)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the local file to upload does not exist");
            }

            // A partial file is removed again when the copy does not finish (the trap), so a failed upload never leaves a truncated file behind.
            const string script = "umask 077; ok=0; trap '[ \"$ok\" = 1 ] || rm -f \"$1\"' EXIT; cat > \"$1\" && ok=1; [ \"$ok\" = 1 ]";
            var write = new RemoteCommand("sh", new[] { "-c", script, "sh", remote });
            Stream source;
            try
            {
                source = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, UploadChunkBytes, FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the local file to upload could not be opened");
            }

            using (source)
            {
                CommandResult result = await ExecuteAsync(ShellQuote.BuildLine(write), null, source, ct).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the upload command failed (exit " + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
                }
            }

            CommandResult size = await RunAsync(new RemoteCommand("sh", new[] { "-c", "wc -c < \"$1\"", "sh", remote }), ct).ConfigureAwait(false);
            if (!size.Succeeded
                || !long.TryParse(size.Stdout.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long remoteBytes)
                || remoteBytes != info.Length)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the uploaded file has a different size than the local file");
            }
        }

        public async Task<string> ReadAllTextAsync(string remotePath, CancellationToken ct)
        {
            string remote = Arg.AbsolutePath(remotePath, "remote path");
            CommandResult result = await RunAsync(new RemoteCommand("sh", new[] { "-c", "head -c " + (MaxReadTextBytes + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " \"$1\"", "sh", remote }), ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the remote file could not be read");
            }

            if (Encoding.UTF8.GetByteCount(result.Stdout) > MaxReadTextBytes)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the remote file is larger than allowed");
            }

            return result.Stdout;
        }

        public void Dispose()
        {
            _sudoPassword = null;
            try
            {
                if (_client.IsConnected)
                {
                    _client.Disconnect();
                }
            }
            catch (Exception ex) when (ex is SshException || ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                // Closing must never throw; the connection is gone either way.
            }

            _client.Dispose();
        }

        // Off the caller's thread: creating the channel and the first writes block, and the caller may be the UI thread.
        private Task<CommandResult> ExecuteAsync(string line, byte[]? stdin, Stream? stdinStream, CancellationToken ct) =>
            Task.Run(() => ExecuteCoreAsync(line, stdin, stdinStream, ct), ct);

        private async Task<CommandResult> ExecuteCoreAsync(string line, byte[]? stdin, Stream? stdinStream, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using SshCommand command = _client.CreateCommand(line, new UTF8Encoding(false));
                command.CommandTimeout = _commandTimeout;
                Task run = command.ExecuteAsync(ct);

                // The input stream must always be closed, or a command that reads stdin would wait for ever.
                using (Stream input = command.CreateInputStream())
                {
                    try
                    {
                        if (stdin is not null && stdin.Length > 0)
                        {
                            await input.WriteAsync(stdin, 0, stdin.Length, ct).ConfigureAwait(false);
                        }

                        if (stdinStream is not null)
                        {
                            await CopyLocalAsync(stdinStream, input, ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is SshException || ex is IOException || ex is ObjectDisposedException)
                    {
                        // The command ended before it read everything (for example a failed sudo or a full disk). Its exit code and
                        // error text, read below, say why; the write error itself adds nothing.
                    }
                }

                await run.ConfigureAwait(false);
                string stdout = Cap(command.Result ?? string.Empty);
                string stderr = Cap(Scrub(command.Error ?? string.Empty));
                return new CommandResult(command.ExitStatus ?? -1, stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SshOperationTimeoutException)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the command did not finish in time");
            }
            catch (Exception ex) when (ex is SshException || ex is SocketException || ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                throw new DeployerException(DeployerErrorCode.ConnectionFailed, "the SSH connection failed while running a command");
            }
        }

        private static async Task CopyLocalAsync(Stream source, Stream target, CancellationToken ct)
        {
            byte[] chunk = new byte[UploadChunkBytes];
            while (true)
            {
                int read;
                try
                {
                    read = await source.ReadAsync(chunk, 0, chunk.Length, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // A local read error is not an SSH error, and its text can hold the local path.
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the local file could not be read");
                }

                if (read <= 0)
                {
                    return;
                }

                await target.WriteAsync(chunk, 0, read, ct).ConfigureAwait(false);
            }
        }

        /// <summary>A wrong sudo setup can echo the password line back; it must not reach a log or an error message. Only error text is scrubbed.</summary>
        private string Scrub(string text)
        {
            string? secret = _sudoPassword;
            return string.IsNullOrEmpty(secret) || secret!.Length < MinScrubLength || string.IsNullOrEmpty(text) ? text : text.Replace(secret, "***");
        }

        private static string Cap(string text)
        {
            if (text.Length > MaxOutputChars)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the command printed more than the allowed output");
            }

            return text;
        }
    }
}
