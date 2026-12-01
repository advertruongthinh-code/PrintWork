using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// File work on the NAS that must not round-trip secrets through this PC: copies run on the NAS, and reads of 0600 files use sudo like
    /// the writes do. Every path must be inside the PrintWork folder, and nothing outside tmp/ and deploy-state/ is ever removed as a folder.
    /// </summary>
    public sealed class NasShell
    {
        private static readonly Regex ModePattern = new Regex(@"\A[0-7]{3,4}\z", RegexOptions.CultureInvariant);
        private static readonly Regex NamePattern = new Regex(@"\A[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant);
        private static readonly Regex KeyPattern = new Regex(@"\A[A-Z][A-Z_]{0,63}\z", RegexOptions.CultureInvariant);
        private static readonly Regex StampPattern = new Regex(@"\A[0-9]{8}T[0-9]{6}Z\z", RegexOptions.CultureInvariant);
        private static readonly Regex HashPattern = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
        private static readonly Regex RestoreStagePattern = new Regex(@"\A\.(?:before-)?restore-[0-9a-f]{32}\.sqlite\z", RegexOptions.CultureInvariant);

        private readonly ISshSession _ssh;
        private readonly NasLayout _layout;
        private readonly bool _elevate;

        public NasShell(ISshSession ssh, NasLayout layout, RemoteCapabilities caps)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _elevate = (caps ?? throw new ArgumentNullException(nameof(caps))).ElevateFiles;
        }

        /// <summary>Creates the folder (and parents) with an owner and mode. The folder may be the PrintWork folder itself.</summary>
        public async Task MakeDirectoryAsync(string path, string mode, int uid, int gid, CancellationToken ct)
        {
            string p = Arg.AbsolutePath(path, "folder");
            if (p != _layout.Home && !_layout.IsInsideHome(p))
            {
                throw Outside();
            }

            CommandResult r = await RunAsync("install", new[] { "-d", "-m", Mode(mode), "-o", Arg.Id(uid, "uid"), "-g", Arg.Id(gid, "gid"), p }, ct).ConfigureAwait(false);
            Require(r, "the folder could not be created");
        }

        /// <summary>Copies a file on the NAS (via a temporary name, then rename). False when the source does not exist.</summary>
        public async Task<bool> CopyAsync(string source, string target, string mode, int uid, int gid, CancellationToken ct)
        {
            string from = Inside(source);
            string to = Inside(target);
            // The temporary name carries the shell's process id and is removed first, so a name planted by another account is never written through.
            const string script = "[ -e \"$4\" ] || exit 3; t=\"$5.pw-inst.$$\"; rm -f \"$t\"; install -m \"$1\" -o \"$2\" -g \"$3\" \"$4\" \"$t\" && mv -f \"$t\" \"$5\" || { rm -f \"$t\"; exit 1; }";
            CommandResult r = await ShAsync(script, new[] { Mode(mode), Arg.Id(uid, "uid"), Arg.Id(gid, "gid"), from, to }, ct).ConfigureAwait(false);
            if (r.ExitCode == 3)
            {
                return false;
            }

            Require(r, "the file could not be copied");
            return true;
        }

        /// <summary>Removes one file. Idempotent: a file that is already gone is fine.</summary>
        public async Task RemoveFileAsync(string path, CancellationToken ct)
        {
            CommandResult r = await RunAsync("rm", new[] { "-f", Inside(path) }, ct).ConfigureAwait(false);
            Require(r, "the file could not be removed");
        }

        /// <summary>Removes a run folder under tmp/ or deploy-state/ (never anything else). Idempotent.</summary>
        public async Task RemoveRunFolderAsync(string path, CancellationToken ct)
        {
            string p = Inside(path);
            if (!IsRunFolder(p, _layout.TmpDir) && !IsRunFolder(p, _layout.DeployStateDir))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "only a run folder directly under tmp or deploy-state can be removed");
            }

            CommandResult r = await RunAsync("rm", new[] { "-rf", p }, ct).ConfigureAwait(false);
            Require(r, "the folder could not be removed");
        }

        /// <summary>Reads a text file up to a size limit; null when it does not exist.</summary>
        public async Task<string?> ReadTextAsync(string path, int maxBytes, CancellationToken ct)
        {
            if (maxBytes < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            }

            const string script = "[ -e \"$1\" ] || exit 3; head -c \"$2\" \"$1\"";
            CommandResult r = await ShAsync(script, new[] { Inside(path), (maxBytes + 1L).ToString(CultureInfo.InvariantCulture) }, ct).ConfigureAwait(false);
            if (r.ExitCode == 3)
            {
                return null;
            }

            Require(r, "the file could not be read");
            if (System.Text.Encoding.UTF8.GetByteCount(r.Stdout) > maxBytes)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the file is larger than allowed");
            }

            return r.Stdout;
        }

        /// <summary>
        /// True or false. "Does not exist" has its own exit code (3): a failed sudo also exits with 1, and must never be mistaken for a missing
        /// file (which could make an upgrade skip its backup).
        /// </summary>
        public async Task<bool> ExistsAsync(string path, CancellationToken ct)
        {
            CommandResult r = await ShAsync("[ -e \"$1\" ] && exit 0; exit 3", new[] { Inside(path) }, ct).ConfigureAwait(false);
            if (r.ExitCode == 0)
            {
                return true;
            }

            if (r.ExitCode == 3)
            {
                return false;
            }

            throw new DeployerException(DeployerErrorCode.StepFailed, "the file could not be checked (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>
        /// Creates a new private folder as the SSH account itself (no sudo), so it is owned by that account and a name planted earlier
        /// (a link, a folder made by someone else) is refused instead of being used.
        /// </summary>
        public async Task MakeNewFolderAsync(string path, string mode, CancellationToken ct)
        {
            var args = new List<string> { "-c", "mkdir -m \"$1\" \"$2\"", "sh", Mode(mode), Inside(path) };
            CommandResult r = await _ssh.RunAsync(new RemoteCommand("sh", args, null, false), ct).ConfigureAwait(false);
            Require(r, "the folder could not be created (it may already exist)");
        }

        /// <summary>True when the env file has a non-empty value for the key. The value itself never leaves the NAS.</summary>
        public async Task<bool> EnvHasValueAsync(string envFile, string key, CancellationToken ct)
        {
            if (key is null || !KeyPattern.IsMatch(key))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "an env key must be upper case letters and underscores");
            }

            const string script = "[ -e \"$1\" ] || exit 3; grep -q \"^$2=.\" \"$1\"; case $? in 0) exit 0;; 1) exit 3;; *) exit 1;; esac";
            CommandResult r = await ShAsync(script, new[] { Inside(envFile), key }, ct).ConfigureAwait(false);
            if (r.ExitCode == 0)
            {
                return true;
            }

            if (r.ExitCode == 3)
            {
                return false;
            }

            throw new DeployerException(DeployerErrorCode.StepFailed, "the env file could not be checked (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>Replaces the generated environment, retaining only the existing tunnel token on the NAS.</summary>
        internal async Task WriteEnvironmentPreservingTunnelAsync(string environment, int uid, int gid, CancellationToken ct)
        {
            // The old value stays inside awk and the private staging file. Never source an environment file.
            const string script = @"
umask 077
[ ! -L ""$1"" ] || exit 4
old=/dev/null
if [ -e ""$1"" ]; then
    [ -f ""$1"" ] || exit 4
    old=$1
fi
stage=$(mktemp ""$1.pw-env.XXXXXX"") || exit 4
trap 'rm -f -- ""$stage""' 0
trap 'exit 4' HUP INT TERM
LC_ALL=C awk '
BEGIN { key = ""CLOUDFLARE_TUNNEL_TOKEN""; assignment = key ""="" }
FILENAME != ""-"" {
    sub(/\r$/, """")
    if ($0 ~ /^[[:blank:]]*(export[[:blank:]]+)?CLOUDFLARE_TUNNEL_TOKEN([^[:alnum:]_]|$)/) {
        if (++old_count != 1 || index($0, assignment) != 1) exit 4
        token = substr($0, length(assignment) + 1)
        if (token != """" && (length(token) < 20 || length(token) > 2000 || token !~ /^[A-Za-z0-9._=+\/-]+$/)) exit 4
    }
    next
}
$0 == assignment { ++new_count; print assignment token; next }
index($0, assignment) == 1 { exit 4 }
{ print }
END { if (new_count != 1) exit 4 }
' ""$old"" - > ""$stage"" || exit 4
chown ""$2:$3"" ""$stage"" && chmod 0600 ""$stage"" &&
    [ ! -L ""$1"" ] && { [ ! -e ""$1"" ] || [ -f ""$1"" ]; } &&
    mv -f -- ""$stage"" ""$1"" || exit 4";
            string[] args = { "-c", script.Replace("\r\n", "\n"), "sh", Inside(_layout.EnvFile), Arg.Id(uid, "uid"), Arg.Id(gid, "gid") };
            CommandResult result = await _ssh.RunAsync(new RemoteCommand("sh", args, environment, elevate: true), ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid,
                    "the environment could not be replaced safely while preserving the tunnel configuration", DeployPhase.P5);
            }
        }

        /// <summary>Moves a file inside the PrintWork folder; refuses to replace an existing target.</summary>
        public async Task MoveAsync(string source, string target, CancellationToken ct)
        {
            CommandResult r = await ShAsync("[ ! -e \"$2\" ] || exit 4; mv \"$1\" \"$2\"", new[] { Inside(source), Inside(target) }, ct).ConfigureAwait(false);
            if (r.ExitCode == 4)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the target file already exists");
            }

            Require(r, "the file could not be moved");
        }

        /// <summary>Atomically installs a staged SQLite sibling without allocating a second database-sized file.</summary>
        public async Task ReplaceDatabaseFromStageAsync(string source, CancellationToken ct)
        {
            string from = Inside(source);
            string parent = _layout.DataDir + "/";
            if (!from.StartsWith(parent, StringComparison.Ordinal) || !RestoreStagePattern.IsMatch(from.Substring(parent.Length)))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "database restore source is not a staged sibling");
            }

            const string rename = "[ -f \"$1\" ] && [ ! -L \"$1\" ] && [ ! -L \"$2\" ] && " +
                "{ [ ! -e \"$2\" ] || [ -f \"$2\" ]; } || exit 4; mv -f -- \"$1\" \"$2\"";
            CommandResult result = await ShAsync(rename, new[] { from, _layout.DatabaseFile }, ct).ConfigureAwait(false);
            Require(result, "the staged database could not replace the current database");
        }

        /// <summary>Sets owner and mode of an existing file.</summary>
        public async Task SecureAsync(string path, string mode, int uid, int gid, CancellationToken ct)
        {
            CommandResult r = await ShAsync("chown \"$2:$3\" \"$1\" && chmod \"$4\" \"$1\"", new[] { Inside(path), Arg.Id(uid, "uid"), Arg.Id(gid, "gid"), Mode(mode) }, ct).ConfigureAwait(false);
            Require(r, "the file owner and mode could not be set");
        }

        /// <summary>The last bytes of a text file (cut at a line start when it was longer); null when it does not exist. Never fails for size.</summary>
        public async Task<string?> ReadTailTextAsync(string path, int maxBytes, CancellationToken ct)
        {
            if (maxBytes < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            }

            const string script = "[ -e \"$1\" ] || exit 3; tail -c \"$2\" \"$1\"";
            CommandResult r = await ShAsync(script, new[] { Inside(path), maxBytes.ToString(CultureInfo.InvariantCulture) }, ct).ConfigureAwait(false);
            if (r.ExitCode == 3)
            {
                return null;
            }

            Require(r, "the file could not be read");
            string text = r.Stdout;
            if (System.Text.Encoding.UTF8.GetByteCount(text) >= maxBytes)
            {
                int firstLine = text.IndexOf('\n');
                text = firstLine >= 0 ? text.Substring(firstLine + 1) : string.Empty;
            }

            return text;
        }

        /// <summary>Lower-case hex SHA-256 of a file on the NAS.</summary>
        public async Task<string> Sha256Async(string path, CancellationToken ct)
        {
            CommandResult r = await RunAsync("sha256sum", new[] { Inside(path) }, ct).ConfigureAwait(false);
            Require(r, "the file could not be hashed");
            string first = r.Stdout.Trim().Split(' ', '\t')[0].ToLowerInvariant();
            if (!HashPattern.IsMatch(first))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the hash tool printed an unexpected answer");
            }

            return first;
        }

        public async Task<long> SizeAsync(string path, CancellationToken ct)
        {
            CommandResult r = await ShAsync("wc -c < \"$1\"", new[] { Inside(path) }, ct).ConfigureAwait(false);
            Require(r, "the file size could not be read");
            if (!long.TryParse(r.Stdout.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the size tool printed an unexpected answer");
            }

            return size;
        }

        /// <summary>Names (not paths) in a folder; a missing folder is an empty list. Names with unusual characters are left out.</summary>
        public async Task<IReadOnlyList<string>> ListNamesAsync(string folder, CancellationToken ct)
        {
            const string script = "[ -d \"$1\" ] || exit 3; ls -1A \"$1\"";
            string dir = Arg.AbsolutePath(folder, "folder");
            if (dir != _layout.Home && !_layout.IsInsideHome(dir))
            {
                throw Outside();
            }

            CommandResult r = await ShAsync(script, new[] { dir }, ct).ConfigureAwait(false);
            if (r.ExitCode == 3)
            {
                return new string[0];
            }

            Require(r, "the folder could not be listed");
            return r.Stdout.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => NamePattern.IsMatch(l)).ToArray();
        }

        private Task<CommandResult> RunAsync(string program, IReadOnlyList<string> args, CancellationToken ct) =>
            _ssh.RunAsync(new RemoteCommand(program, args, null, _elevate), ct);

        private Task<CommandResult> ShAsync(string script, IReadOnlyList<string> positional, CancellationToken ct)
        {
            var args = new List<string> { "-c", script, "sh" };
            args.AddRange(positional);
            return RunAsync("sh", args, ct);
        }

        private string Inside(string path)
        {
            string p = Arg.AbsolutePath(path, "path");
            if (!_layout.IsInsideHome(p))
            {
                throw Outside();
            }

            return p;
        }

        private static string Mode(string mode)
        {
            if (mode is null || !ModePattern.IsMatch(mode))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "a file mode must be 3 or 4 octal digits");
            }

            return mode;
        }

        // Exactly one level below the parent, and named like a run stamp (never deploy.log, a snapshot's subfolder or the parent itself).
        private static bool IsRunFolder(string path, string parent) =>
            path.StartsWith(parent + "/", StringComparison.Ordinal) && StampPattern.IsMatch(path.Substring(parent.Length + 1));

        private static DeployerException Outside() => new DeployerException(DeployerErrorCode.StepFailed, "the path is outside the PrintWork folder");

        private static void Require(CommandResult r, string message)
        {
            if (!r.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, message + " (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
            }
        }
    }
}
