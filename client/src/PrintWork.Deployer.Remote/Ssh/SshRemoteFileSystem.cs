using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Ssh
{
    /// <summary>
    /// File operations on the NAS built only from shell commands run through an ISshSession, so no SFTP is needed and no secret is written to a
    /// local temp file: the content travels as stdin (text only; .env, compose and role-mapping files are text).
    /// </summary>
    public sealed class SshRemoteFileSystem : IRemoteFileSystem
    {
        private static readonly Regex ModePattern = new Regex(@"\A[0-7]{3,4}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ListLine = new Regex(@"\A(?<kind>[a-z][a-z ]{2,40})\|(?<size>\d{1,18})\|(?<time>\d{1,11})\|(?<path>/.+)\z", RegexOptions.CultureInvariant);

        private readonly ISshSession _ssh;

        public SshRemoteFileSystem(ISshSession ssh)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
        }

        public async Task<bool> ExistsAsync(string path, CancellationToken ct)
        {
            string p = Arg.AbsolutePath(path, "path");
            CommandResult r = await _ssh.RunAsync(new RemoteCommand("test", new[] { "-e", p }), ct).ConfigureAwait(false);
            if (r.ExitCode == 0)
            {
                return true;
            }

            if (r.ExitCode == 1)
            {
                return false;
            }

            throw new DeployerException(DeployerErrorCode.StepFailed, "the existence check failed (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>Sends the text to a private temp file next to the target, then installs it with mode and owner under sudo and renames it in place.</summary>
        public async Task WriteAtomicAsync(string path, byte[] content, string mode, int ownerUid, int ownerGid, CancellationToken ct)
        {
            string target = Arg.AbsolutePath(path, "path");
            if (content is null)
            {
                throw new ArgumentNullException(nameof(content));
            }

            if (mode is null || !ModePattern.IsMatch(mode) || ownerUid < 0 || ownerGid < 0)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the file mode or owner is not valid");
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(content);
            }
            catch (ArgumentException)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "only text files can be written to the NAS");
            }

            string temp = target + ".pw-new-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            bool installed = false;
            try
            {
                // The temp file removes itself when the copy fails (the trap), so a partial secret file is never left behind.
                const string receive = "umask 077; ok=0; trap '[ \"$ok\" = 1 ] || rm -f \"$1\"' EXIT; cat > \"$1\" && ok=1; [ \"$ok\" = 1 ]";
                CommandResult upload = await _ssh.RunAsync(new RemoteCommand("sh", new[] { "-c", receive, "sh", temp }, text), ct).ConfigureAwait(false);
                if (!upload.Succeeded)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the file could not be sent to the NAS");
                }

                // install, sync and mv run in one elevated shell so a failure leaves the old file untouched and a success survives a power cut.
                const string install = "t=$(mktemp \"$5.pw-inst.XXXXXXXX\") && install -m \"$1\" -o \"$2\" -g \"$3\" \"$4\" \"$t\" && sync \"$t\" && mv -fT \"$t\" \"$5\" && sync \"$(dirname \"$5\")\"; rc=$?; rm -f \"$4\" \"$t\"; exit $rc";
                var args = new[] { "-c", install, "sh", mode, ownerUid.ToString(CultureInfo.InvariantCulture), ownerGid.ToString(CultureInfo.InvariantCulture), temp, target };
                CommandResult done = await _ssh.RunAsync(new RemoteCommand("sh", args, null, elevate: true), ct).ConfigureAwait(false);
                if (!done.Succeeded)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the file could not be installed on the NAS");
                }

                installed = true;
            }
            finally
            {
                if (!installed)
                {
                    await RemoveQuietlyAsync(temp).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Best effort, on its own short timeout and not tied to the caller's cancellation: after a cancel or a failed install the private temp file
        /// (it may hold secrets) must still be asked to go. The SSH user owns it, so no sudo is needed.
        /// </summary>
        private async Task RemoveQuietlyAsync(string temp)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await _ssh.RunAsync(new RemoteCommand("rm", new[] { "-f", temp }), cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
            {
                // Nothing more can be done from here; the temp name is unique and private (mode 0600).
            }
        }

        public async Task<IReadOnlyList<RemoteFileInfo>> ListAsync(string dir, CancellationToken ct)
        {
            string d = Arg.AbsolutePath(dir, "folder");
            // A folder that is missing or unreadable must not look like an empty folder (exit 3); a name with a line break could forge
            // another listing line, so it stops the listing (exit 4).
            const string script = "[ -d \"$1\" ] && [ -r \"$1\" ] || exit 3; nl=$(printf '\\n_'); nl=${nl%_}; "
                + "for f in \"$1\"/* \"$1\"/.[!.]* \"$1\"/..?*; do [ -e \"$f\" ] || [ -L \"$f\" ] || continue; case \"$f\" in *\"$nl\"*) exit 4;; esac; stat -c '%F|%s|%Y|%n' \"$f\" || exit 5; done";
            CommandResult r = await _ssh.RunAsync(new RemoteCommand("sh", new[] { "-c", script, "sh", d }), ct).ConfigureAwait(false);
            if (!r.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the folder could not be listed");
            }

            var result = new List<RemoteFileInfo>();
            foreach (string raw in r.Stdout.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                Match m = ListLine.Match(line);
                string full = m.Success ? m.Groups["path"].Value : string.Empty;
                string prefix = d.TrimEnd('/') + "/";
                if (!m.Success || !full.StartsWith(prefix, StringComparison.Ordinal) || full.Length == prefix.Length || full.IndexOf('/', prefix.Length) >= 0)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the folder listing has a line that could not be read");
                }

                long size = long.Parse(m.Groups["size"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
                long epoch = long.Parse(m.Groups["time"].Value, NumberStyles.None, CultureInfo.InvariantCulture);
                if (epoch > 253402300799L)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the folder listing has a time that is out of range");
                }

                DateTime modified = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(epoch);
                result.Add(new RemoteFileInfo(full.Substring(prefix.Length), size, modified, m.Groups["kind"].Value == "directory"));
            }

            return result;
        }
    }
}
