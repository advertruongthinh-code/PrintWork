using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Parsing;

namespace PrintWork.Deployer.Remote.Nas
{
    public sealed class SynoAclTarget
    {
        public SynoAclTarget(string kind, string name, PermissionRights rights, bool removeWriteOnly = false)
        {
            Kind = kind;
            Name = name;
            Rights = rights;
            RemoveWriteOnly = removeWriteOnly;
        }

        public string Kind { get; }
        public string Name { get; }
        public PermissionRights Rights { get; }
        public bool RemoveWriteOnly { get; }
    }

    public sealed class SynoAclPlan
    {
        private const string Read = "r-x---a-R-c--";
        private const string ReadWrite = "rwxpdDaARWc--";
        private const string WriteFlags = "wpdDAW";
        private const int MaxTextSize = 128 * 1024;

        private SynoAclPlan(string baseline, IReadOnlyList<(int? Index, string Entry)> changes, IReadOnlyList<string> expected)
        {
            Baseline = baseline;
            Changes = changes;
            ExpectedEntries = expected;
        }

        internal string Baseline { get; }
        public IReadOnlyList<(int? Index, string Entry)> Changes { get; }
        public IReadOnlyList<string> ExpectedEntries { get; }

        public static SynoAclPlan Build(string baseline, IEnumerable<SynoAclTarget> targets)
        {
            if (baseline.Length > MaxTextSize || !baseline.StartsWith("ACL version: ", StringComparison.Ordinal))
            {
                throw Unsupported();
            }

            IReadOnlyList<SynoAclLine> lines = SynoAclParser.Parse(baseline);
            if (lines.Count == 0 || lines.Select(line => line.Index).Distinct().Count() != lines.Count)
            {
                throw Unsupported();
            }

            var changes = new List<(int? Index, string Entry)>();
            var expected = lines.ToDictionary(line => line.Index, Format);
            var added = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SynoAclTarget target in targets)
            {
                if ((target.Kind != "user" && target.Kind != "group") ||
                    !QualifiedPrincipal(target.Name) || !seen.Add(target.Kind + ":" + target.Name))
                {
                    throw Unsupported();
                }

                SynoAclLine[] matching = lines.Where(line => line.Kind == target.Kind &&
                    string.Equals(line.Name, target.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matching.Length > 1 || (matching.Length == 1 && (matching[0].IsInherited ||
                    matching[0].Inheritance != "fd--" || matching[0].Effect != AclEffect.Allow)))
                {
                    throw Unsupported();
                }

                SynoAclLine? existing = matching.SingleOrDefault();
                string permissions;
                if (target.RemoveWriteOnly)
                {
                    if (existing is null)
                    {
                        continue;
                    }

                    if (existing.Permissions.Contains("C") || existing.Permissions.Contains("o"))
                    {
                        throw Unsupported();
                    }

                    permissions = new string(existing.Permissions.Select(flag => WriteFlags.Contains(flag) ? '-' : flag).ToArray());
                    if (!permissions.Any(char.IsLetter))
                    {
                        throw Unsupported();
                    }
                }
                else
                {
                    permissions = target.Rights switch
                    {
                        PermissionRights.Read => Read,
                        PermissionRights.Read | PermissionRights.Write => ReadWrite,
                        _ => throw Unsupported(),
                    };
                }

                if (existing?.Permissions == permissions)
                {
                    continue;
                }

                string entry = target.Kind + ":" + (existing?.Name ?? target.Name) + ":allow:" + permissions + ":fd--";
                changes.Add((existing?.Index, entry));
                if (existing is null)
                {
                    added.Add(entry + " (level:0)");
                }
                else
                {
                    expected[existing.Index] = entry + " (level:0)";
                }
            }

            return new SynoAclPlan(baseline, changes.AsReadOnly(), expected.Values.Concat(added).ToArray());
        }

        private static bool QualifiedPrincipal(string name)
        {
            string[] parts = name.Split('\\');
            return name.Length <= 256 && parts.Length == 2 && parts.All(part => part.Length > 0) &&
                name.All(ch => !char.IsControl(ch) && ch != ':' && ch != '[' && ch != ']');
        }

        private static string Format(SynoAclLine line) =>
            line.Kind + ":" + line.Name + ":" + (line.Effect == AclEffect.Allow ? "allow" : "deny") + ":" +
            line.Permissions + ":" + line.Inheritance + " (level:" + line.InheritanceLevel.ToString(CultureInfo.InvariantCulture) + ")";

        private static DeployerException Unsupported() =>
            new DeployerException(DeployerErrorCode.StepFailed, "ACL entries must be unambiguous, explicit and inheritable");
    }

    /// <summary>Changes only an independently verified DS923+ share root. The caller holds the NAS deployment lease.</summary>
    public sealed class SynoAclAdapter
    {
        private readonly ISshSession _ssh;
        private readonly RemoteCapabilities _caps;
        private readonly NasLayout _layout;

        public SynoAclAdapter(ISshSession ssh, RemoteCapabilities caps, NasLayout layout)
        {
            _ssh = ssh;
            _caps = caps;
            _layout = layout;
        }

        private const string Common = """
            set -eu
            target=$1; root=$2; run=$3; acl=$4; sharetool=$5; share=$6
            ordinary_dir() { [ -d "$1" ] && [ ! -L "$1" ] && [ "$(readlink -f -- "$1")" = "$1" ]; }
            digest() { sha256sum | cut -d ' ' -f 1; }
            read_acl() { "$acl" -get "$1"; }
            share_identity() {
                metadata=$("$sharetool" --get "$share") || return 1
                printf '%s\n' "$metadata" | awk -v name="$share" -v path="$target" '
                    /^[[:space:]]*Name[[:space:]]*\.+[[:space:]]*\[/ {
                        names++
                        sub(/^[^[]*\[/, ""); sub(/\][[:space:]]*$/, "")
                        matched_name = tolower($0) == tolower(name)
                    }
                    /^[[:space:]]*Path[[:space:]]*\.+[[:space:]]*\[/ {
                        paths++
                        sub(/^[^[]*\[/, ""); sub(/\][[:space:]]*$/, "")
                        matched_path = $0 == path
                    }
                    END { exit !(names == 1 && paths == 1 && matched_name && matched_path) }'
            }
            [ "$(cat /proc/sys/kernel/syno_hw_version)" = 'DS923+' ]
            ordinary_dir "$target"
            share_identity || exit 31
            """;

        private const string Apply = """
            share_hash=$7; before_hash=$8; shift 8
            share_matches() {
                actual=$("$sharetool" --get "$share") && [ "$(printf '%s\n' "$actual" | digest)" = "$share_hash" ]
            }
            share_matches || exit 31
            ordinary_dir "${root%/*}"
            umask 077
            if [ ! -e "$root" ]; then mkdir -- "$root"; fi
            ordinary_dir "$root" && [ "$(stat -c '%u:%a' "$root")" = 0:700 ] || exit 32
            mkdir -- "$run"
            mkdir -- "$run/busy"
            trap 'rmdir -- "$run/busy"' EXIT
            printf '%s\n' "$target" > "$run/target"
            stat -c '%d:%i' "$target" > "$run/target-id"
            read_acl "$target" > "$run/before"
            [ "$(digest < "$run/before")" = "$before_hash" ] || exit 31
            mkdir -- "$run/original" "$run/candidate"
            "$acl" -copy "$target" "$run/original" >/dev/null
            "$acl" -copy "$target" "$run/candidate" >/dev/null
            without_owner() { sed '/^Owner: /d'; }
            read_acl "$run/original" | without_owner > "$run/original.entries"
            without_owner < "$run/before" > "$run/before.entries"
            cmp -s "$run/before.entries" "$run/original.entries" || exit 32
            while [ "$#" -gt 0 ]; do
                if [ "$1" = add ]; then
                    "$acl" -add "$run/candidate" "$2" >/dev/null
                else
                    "$acl" -replace "$run/candidate" "$1" "$2" >/dev/null
                fi
                shift 2
            done
            read_acl "$run/candidate" > "$run/candidate.raw"
            LC_ALL=C sort > "$run/wanted"
            sed -n 's/^[[:space:]]*\[[0-9][0-9]*\][[:space:]]\{1,\}//p' "$run/candidate.raw" | LC_ALL=C sort > "$run/candidate.entries"
            cmp -s "$run/wanted" "$run/candidate.entries" || exit 32
            awk 'NR == FNR { if (/^Owner: /) owner=$0; next } /^Owner: / { print owner; next } { print }' \
                "$run/before" "$run/candidate.raw" > "$run/after"
            read_acl "$target" > "$run/current"
            cmp -s "$run/before" "$run/current" && share_matches && ordinary_dir "$target" &&
                [ "$(stat -c '%d:%i' "$target")" = "$(cat -- "$run/target-id")" ] || exit 31
            : > "$run/write-started"
            copy_status=0
            "$acl" -copy "$run/candidate" "$target" >/dev/null || copy_status=$?
            read_acl "$target" > "$run/observed"
            if ! cmp -s "$run/after" "$run/observed"; then
                sed '/^[[:space:]]*\[[0-9][0-9]*\]/d' "$run/after" > "$run/after.headers"
                sed '/^[[:space:]]*\[[0-9][0-9]*\]/d' "$run/observed" > "$run/observed.headers"
                sed -n 's/^[[:space:]]*\[[0-9][0-9]*\][[:space:]]\{1,\}//p' "$run/observed" | LC_ALL=C sort > "$run/observed.entries"
                cmp -s "$run/after.headers" "$run/observed.headers" && cmp -s "$run/wanted" "$run/observed.entries" || exit 32
                cp -- "$run/observed" "$run/after.new"
                mv -fT -- "$run/after.new" "$run/after"
            fi
            [ "$copy_status" = 0 ]
            """;

        private const string Undo = """
            ordinary_dir "$root" && [ "$(stat -c '%u:%a' "$root")" = 0:700 ]
            ordinary_dir "$run" && ordinary_dir "$run/original"
            [ -f "$run/write-started" ] && [ ! -e "$run/busy" ] || exit 31
            [ "$(cat -- "$run/target")" = "$target" ]
            [ "$(stat -c '%d:%i' "$target")" = "$(cat -- "$run/target-id")" ] || exit 31
            read_acl "$run/original" | sed '/^Owner: /d' > "$run/original.current"
            cmp -s "$run/before.entries" "$run/original.current" || exit 32
            read_acl "$target" > "$run/current"
            cmp -s "$run/after" "$run/current" || exit 31
            share_identity && ordinary_dir "$target" &&
                [ "$(stat -c '%d:%i' "$target")" = "$(cat -- "$run/target-id")" ] || exit 31
            "$acl" -copy "$run/original" "$target" >/dev/null
            read_acl "$target" > "$run/current"
            cmp -s "$run/before" "$run/current" || exit 32
            """;

        private const string FindUndo = """
            ordinary_dir "$root" && [ "$(stat -c '%u:%a' "$root")" = 0:700 ] || exit 3
            current=$(read_acl "$target")
            for snapshot in "$root"/*; do
                ordinary_dir "$snapshot" || continue
                [ -f "$snapshot/target" ] && [ -f "$snapshot/after" ] &&
                    [ -f "$snapshot/write-started" ] && [ ! -e "$snapshot/busy" ] || continue
                [ "$(cat -- "$snapshot/target")" = "$target" ] || continue
                [ -f "$snapshot/target-id" ] && [ "$(stat -c '%d:%i' "$target")" = "$(cat -- "$snapshot/target-id")" ] || continue
                [ "$(cat -- "$snapshot/after")" = "$current" ] || continue
                printf '%s\n' "${snapshot##*/}"
            done
            """;

        public async Task ApplyAsync(string folder, string shareMetadata, SynoAclPlan plan, Guid operation, CancellationToken ct)
        {
            string name = ShareName(folder);
            SynoShareSnapshot share = SynoShareParser.Parse(shareMetadata);
            if (!share.CanCompareSmb || !string.Equals(share.Name, name, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(share.Path, folder, StringComparison.Ordinal))
            {
                throw Failed(31, operation);
            }
            if (plan.Changes.Count == 0 || plan.Changes.Count > 200)
            {
                throw Failed(32, operation);
            }

            string[] changes = plan.Changes.OrderByDescending(change => change.Index.HasValue)
                .SelectMany(change => new[] { change.Index?.ToString(CultureInfo.InvariantCulture) ?? "add", change.Entry }).ToArray();
            string[] args = Args(Apply, folder, operation).Concat(new[]
                { Hash(shareMetadata.TrimEnd('\n') + "\n"), Hash(plan.Baseline) }).Concat(changes).ToArray();
            string expected = string.Join("\n", plan.ExpectedEntries) + "\n";
            CommandResult result = await _ssh.RunAsync(new RemoteCommand("sh", args, expected, elevate: true), ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw Failed(result.ExitCode, operation);
            }
        }

        public async Task UndoAsync(string folder, Guid operation, CancellationToken ct)
        {
            CommandResult result = await _ssh.RunAsync(new RemoteCommand("sh", Args(Undo, folder, operation), elevate: true), ct)
                .ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw Failed(result.ExitCode, operation);
            }
        }

        public async Task<Guid?> FindUndoAsync(string folder, CancellationToken ct)
        {
            CommandResult result = await _ssh.RunAsync(new RemoteCommand("sh", Args(FindUndo, folder, Guid.Empty), elevate: true), ct)
                .ConfigureAwait(false);
            return result.Succeeded && Guid.TryParseExact(result.Stdout.Trim(), "N", out Guid operation) ? operation : null;
        }

        private string[] Args(string script, string folder, Guid operation) =>
            new[] { "-c", (Common + "\n" + script).Replace("\r\n", "\n"), "sh", folder, _layout.BackupDir + "/acl",
                _layout.BackupDir + "/acl/" + operation.ToString("N"), Arg.AbsolutePath(_caps.SynoAclToolPath, "synoacltool"),
                Arg.AbsolutePath(_caps.SynoSharePath, "synoshare"), ShareName(folder) };

        private string ShareName(string folder)
        {
            string path = Arg.AbsolutePath(folder, "share root");
            string name = path.Substring(path.LastIndexOf('/') + 1);
            if (path != _layout.VolumeRoot + "/" + name || path == _layout.Home ||
                _layout.Home.StartsWith(path + "/", StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "ACL target is not a share root outside PrintWork home");
            }

            return Arg.Name(name, "share");
        }

        private static string Hash(string text)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static DeployerException Failed(int? code, Guid operation) =>
            new DeployerException(DeployerErrorCode.StepFailed,
                (code == 31 ? "ACL or share state changed" : "ACL snapshot, write or verification failed") +
                "; ACL operation " + operation.ToString("N"));
    }
}
