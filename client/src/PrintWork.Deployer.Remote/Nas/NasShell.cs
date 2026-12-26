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

        private const string RootId = "0";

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

        // cd pins the folder before its owner is checked, so an account that owns the parent cannot swap in its own. The five digits of
        // 00700 also clear a setgid bit inherited from the parent.
        internal const string MakeStateScript =
            "set -eu\n" +
            "umask 077\n" +
            "if [ -L \"$1\" ] || { [ -e \"$1\" ] && { [ ! -d \"$1\" ] || [ \"$(stat -c %u \"$1\")\" != \"$2\" ]; }; }; then\n" +
            "    mv -T \"$1\" \"$1.before-$(date -u +%Y%m%dT%H%M%SZ)\"\n" +
            "fi\n" +
            "[ -d \"$1\" ] || mkdir \"$1\"\n" +
            "cd \"$1\"\n" +
            "[ \"$(pwd -P)\" = \"$1\" ] && [ \"$(stat -c %u .)\" = \"$2\" ] || exit 4\n" +
            "chown \"$2:$3\" .\n" +
            "chmod 00700 .\n";

        internal const string StateTrustScript =
            "[ -e \"$1\" ] || [ -L \"$1\" ] || exit 3\n" +
            "[ -d \"$1\" ] && [ ! -L \"$1\" ] && [ \"$(stat -c '%u %a' \"$1\")\" = '0 700' ] || exit 5\n";

        /// <summary>
        /// Creates deploy-state as root:root 0700. The server container runs as the PrintWork account and can write the volume, so whatever
        /// lies in a folder that is not root's could be forged: such a folder is moved to deploy-state.before-(UTC time), never taken over.
        /// </summary>
        public async Task MakeStateDirectoryAsync(CancellationToken ct) =>
            Require(await ShAsync(MakeStateScript, new[] { _layout.DeployStateDir, RootId, RootId }, ct).ConfigureAwait(false), "deploy-state could not be secured");

        /// <summary>True when deploy-state belongs to root alone, false when it does not (an older Deployer made it), null when it is missing.</summary>
        public async Task<bool?> IsStateDirectoryTrustedAsync(CancellationToken ct)
        {
            CommandResult r = await ShAsync(StateTrustScript, new[] { _layout.DeployStateDir }, ct).ConfigureAwait(false);
            if (r.ExitCode == 3)
            {
                return null;
            }

            if (r.ExitCode != 5)
            {
                Require(r, "deploy-state could not be checked");
            }

            return r.Succeeded;
        }

        // Relative names inside the folder that was checked, so one that is swapped in meanwhile is not written to.
        // The hash is checked before the rename: a connection that drops halfway ends the input early and would look like a complete file.
        internal const string WriteStateScript =
            "set -eu\n" +
            "umask 077\n" +
            "dir=$(dirname \"$1\")\n" +
            "n=$(basename \"$1\")\n" +
            "cd \"$dir\"\n" +
            "[ \"$(pwd -P)\" = \"$dir\" ] && [ \"$(stat -c '%u %a' .)\" = '0 700' ] && [ ! -L \"$n\" ] || exit 4\n" +
            "t=$(mktemp .pw-state.XXXXXXXX)\n" +
            "trap 'rm -f \"$t\"' 0\n" +
            "trap 'exit 1' HUP INT TERM\n" +
            "cat > \"$t\"\n" +
            "h=$(sha256sum < \"$t\")\n" +
            "[ \"${h%% *}\" = \"$2\" ] || exit 5\n" +
            "chown \"$3:$4\" \"$t\"\n" +
            "chmod 0600 \"$t\"\n" +
            "sync \"$t\"\n" +
            "mv -fT \"$t\" \"$n\"\n" +
            "sync .\n";

        /// <summary>
        /// Durably replaces one file in deploy-state (root:root 0600): content only over stdin, checked, synced, renamed, folder synced.
        /// Never creates the folder, because a missing one is evidence that must survive.
        /// </summary>
        public async Task WriteStateFileAsync(string path, string content, CancellationToken ct)
        {
            string target = Inside(path);
            if (!target.StartsWith(_layout.DeployStateDir + "/", StringComparison.Ordinal))
            {
                throw Outside();
            }

            var args = new[] { "-c", WriteStateScript, "sh", target, SnapshotService.ComputeRevision(content), RootId, RootId };
            CommandResult r = await _ssh.RunAsync(new RemoteCommand("sh", args, content, _elevate), ct).ConfigureAwait(false);
            Require(r, "the state file could not be written and synced durably");
        }

        // A link as the source is refused: the PrintWork account can write /data and could make root copy any file of the NAS. cp -P copies
        // a link that appears after the check as a link, which the second check then refuses.
        internal const string CopyScript =
            "set -eu\n" +
            "umask 077\n" +
            "[ -e \"$4\" ] || [ -L \"$4\" ] || exit 3\n" +
            "[ -f \"$4\" ] && [ ! -L \"$4\" ] || exit 4\n" +
            "t=$(mktemp \"$5.pw-inst.XXXXXXXX\")\n" +
            "trap 'rm -f \"$t\"' 0\n" +
            "cp -P --remove-destination \"$4\" \"$t\"\n" +
            "[ -f \"$t\" ] && [ ! -L \"$t\" ] || exit 4\n" +
            "chown -h \"$2:$3\" \"$t\"\n" +
            "chmod \"$1\" \"$t\"\n" +
            "sync \"$t\"\n" +
            "mv -fT \"$t\" \"$5\"\n" +
            "sync \"$(dirname \"$5\")\"\n";

        /// <summary>Copies a file on the NAS durably (temporary name, sync, rename, sync). False when the source does not exist.</summary>
        public Task<bool> CopyAsync(string source, string target, string mode, int uid, int gid, CancellationToken ct) =>
            CopyAsync(source, target, Mode(mode), Arg.Id(uid, "uid"), Arg.Id(gid, "gid"), ct);

        /// <summary>The same copy into deploy-state: root:root 0600, whatever the source allows.</summary>
        public Task<bool> CopyToStateAsync(string source, string target, CancellationToken ct) =>
            CopyAsync(source, target, "0600", RootId, RootId, ct);

        private async Task<bool> CopyAsync(string source, string target, string mode, string uid, string gid, CancellationToken ct)
        {
            CommandResult r = await ShAsync(CopyScript, new[] { mode, uid, gid, Inside(source), Inside(target) }, ct).ConfigureAwait(false);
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
        /// file (which could make an upgrade skip its backup). The path may be the PrintWork folder itself.
        /// </summary>
        public async Task<bool> ExistsAsync(string path, CancellationToken ct)
        {
            CommandResult r = await ShAsync("[ -e \"$1\" ] && exit 0; exit 3", new[] { path == _layout.Home ? path : Inside(path) }, ct).ConfigureAwait(false);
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
        /// Creates a new private folder as the SSH account itself (no sudo) or as root, so it is owned by that account and a name planted
        /// earlier (a link, a folder made by someone else) is refused instead of being used.
        /// </summary>
        public async Task MakeNewFolderAsync(string path, string mode, CancellationToken ct, bool asRoot = false)
        {
            var args = new List<string> { "-c", "mkdir -m \"$1\" \"$2\"", "sh", Mode(mode), Inside(path) };
            CommandResult r = await _ssh.RunAsync(new RemoteCommand("sh", args, null, asRoot && _elevate), ct).ConfigureAwait(false);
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

        // Prints true, false or nothing (missing or empty), and nothing else of the file; exit 4 for a line that is anything but that.
        internal const string ReadAutoCloseScript =
            "export LC_ALL=C\n" +
            "[ -e \"$1\" ] || exit 0\n" +
            "line=$(grep -E '^[[:blank:]]*(export[[:blank:]]+)?MONTHLY_AUTO_CLOSE([^[:alnum:]_]|$)' \"$1\")\n" +
            "case $? in 0) ;; 1) exit 0 ;; *) exit 1 ;; esac\n" +
            "line=$(printf '%s\\n' \"$line\" | sed 's/[[:space:]]*$//')\n" +
            "case $line in\n" +
            "MONTHLY_AUTO_CLOSE=|MONTHLY_AUTO_CLOSE=true|MONTHLY_AUTO_CLOSE=false) printf '%s\\n' \"${line#*=}\" ;;\n" +
            "*) exit 4 ;;\n" +
            "esac\n";

        /// <summary>The installed MONTHLY_AUTO_CLOSE: "true", "false", or empty for the default of the server. Throws for a value it would refuse.</summary>
        public async Task<string> ReadAutoCloseAsync(CancellationToken ct)
        {
            CommandResult r = await ShAsync(ReadAutoCloseScript, new[] { Inside(_layout.EnvFile) }, ct).ConfigureAwait(false);
            if (r.ExitCode == 4)
            {
                throw new DeployerException(DeployerErrorCode.AutoCloseInvalid,
                    "the installed MONTHLY_AUTO_CLOSE must be one line with exactly true or false; correct it and deploy again");
            }

            Require(r, "the installed MONTHLY_AUTO_CLOSE could not be read");
            return r.Stdout.Trim();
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
    [ ! -L ""$1"" ] && { [ ! -e ""$1"" ] || [ -f ""$1"" ]; } && sync ""$stage"" &&
    mv -f -- ""$stage"" ""$1"" && sync ""$(dirname ""$1"")"" || exit 4";
            string[] args = { "-c", script.Replace("\r\n", "\n"), "sh", Inside(_layout.EnvFile), Arg.Id(uid, "uid"), Arg.Id(gid, "gid") };
            CommandResult result = await _ssh.RunAsync(new RemoteCommand("sh", args, environment, elevate: true), ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid,
                    "the environment could not be replaced safely while preserving the tunnel configuration", DeployPhase.P5);
            }
        }

        internal const string MoveScript =
            "set -eu\n" +
            "[ ! -e \"$2\" ] && [ ! -L \"$2\" ] || exit 4\n" +
            "[ -d \"$1\" ] || sync \"$1\"\n" +
            "mv -T \"$1\" \"$2\"\n" +
            "sync \"$(dirname \"$2\")\"\n";

        /// <summary>Moves a file durably inside the PrintWork folder; refuses to replace an existing target.</summary>
        public async Task MoveAsync(string source, string target, CancellationToken ct)
        {
            CommandResult r = await ShAsync(MoveScript, new[] { Inside(source), Inside(target) }, ct).ConfigureAwait(false);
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

        internal const string SecureScript = "[ -f \"$1\" ] && [ ! -L \"$1\" ] || exit 4; chown -h \"$2:$3\" \"$1\" && chmod \"$4\" \"$1\"";

        /// <summary>Sets owner and mode of an existing file. A link is refused: root would change the file it points to.</summary>
        public async Task SecureAsync(string path, string mode, int uid, int gid, CancellationToken ct)
        {
            CommandResult r = await ShAsync(SecureScript, new[] { Inside(path), Arg.Id(uid, "uid"), Arg.Id(gid, "gid"), Mode(mode) }, ct).ConfigureAwait(false);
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

        /// <summary>Throws unless the file has exactly these bytes.</summary>
        public async Task RequireSha256Async(string path, string sha256, CancellationToken ct)
        {
            if (!string.Equals(await Sha256Async(path, ct).ConfigureAwait(false), sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the file is not the one that was checked before");
            }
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
