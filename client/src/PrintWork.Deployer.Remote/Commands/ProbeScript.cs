using System;
using System.Collections.Generic;
using System.Text;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>Paths inside the throwaway container, as the compose mounts show them (the volume root is /mnt/volume1).</summary>
    public sealed class ProbeSpec
    {
        public ProbeSpec(string sourceFile, string sanXuatDir, string dataDir)
        {
            SourceFile = sourceFile;
            SanXuatDir = sanXuatDir;
            DataDir = dataDir;
        }

        /// <summary>A readable file in XuatFile (the admin account puts it in a hidden folder first).</summary>
        public string SourceFile { get; }

        public string SanXuatDir { get; }

        public string DataDir { get; }
    }

    /// <summary>What the probe saw. A null field means its line was missing, which is "not tested", never a pass.</summary>
    public sealed class ProbeOutcome
    {
        public ProbeOutcome(bool? xuatFileRead, bool? sanXuatWrite, bool? fiClone, bool? dataWrite, bool? dataRead)
        {
            XuatFileRead = xuatFileRead;
            SanXuatWrite = sanXuatWrite;
            FiClone = fiClone;
            DataWrite = dataWrite;
            DataRead = dataRead;
        }

        public bool? XuatFileRead { get; }

        public bool? SanXuatWrite { get; }

        /// <summary>cp --reflink=always from XuatFile into SanXuat worked and the copy reads back identical.</summary>
        public bool? FiClone { get; }

        public bool? DataWrite { get; }

        public bool? DataRead { get; }

        /// <summary>Folder rights the server account really has; a folder with no result at all is left out (untested).</summary>
        public IReadOnlyDictionary<PermissionFolder, PermissionRights> ToRights()
        {
            var result = new Dictionary<PermissionFolder, PermissionRights>();
            if (XuatFileRead.HasValue)
            {
                result[PermissionFolder.XuatFile] = XuatFileRead.Value ? PermissionRights.Read : PermissionRights.None;
            }

            if (SanXuatWrite.HasValue || FiClone.HasValue)
            {
                PermissionRights r = PermissionRights.None;
                if (SanXuatWrite == true)
                {
                    r |= PermissionRights.Write;
                }

                if (FiClone == true)
                {
                    // The copy was read back to compare, so the account can read there; it says nothing about writing in general.
                    r |= PermissionRights.Read;
                }

                result[PermissionFolder.SanXuat] = r;
            }

            if (DataWrite.HasValue || DataRead.HasValue)
            {
                PermissionRights r = PermissionRights.None;
                if (DataWrite == true)
                {
                    r |= PermissionRights.Write;
                }

                if (DataRead == true)
                {
                    r |= PermissionRights.Read;
                }

                result[PermissionFolder.DataAndBackup] = r;
            }

            return result;
        }
    }

    /// <summary>The P4 permission probe run in a container made from the freshly loaded image (design section 4.3). It cleans up after itself.</summary>
    public static class ProbeScript
    {
        public static string Build(ProbeSpec spec)
        {
            string src = Arg.AbsolutePath(spec.SourceFile, "probe source");
            string san = Arg.AbsolutePath(spec.SanXuatDir, "SanXuat folder");
            string data = Arg.AbsolutePath(spec.DataDir, "data folder");
            var sb = new StringBuilder();
            // Names are unique per run (the shell pid), so a leftover from an earlier killed run can never read as a pass.
            sb.Append("P1=").Append(san).Append("/.pw-probe-$$; P2=").Append(data).Append("/.pw-probe-w-$$; SRC=").Append(src).Append('\n');
            sb.Append("trap 'rm -rf \"$P1\" \"$P2\"' EXIT\n");
            sb.Append("if [ -r \"$SRC\" ] && head -c 1 \"$SRC\" >/dev/null 2>&1; then echo PW_XUATFILE_READ=ok; else echo PW_XUATFILE_READ=fail; fi\n");
            sb.Append("if mkdir \"$P1\" 2>/dev/null && : > \"$P1/w\" 2>/dev/null; then echo PW_SANXUAT_WRITE=ok; else echo PW_SANXUAT_WRITE=fail; fi\n");
            sb.Append("if cp --reflink=always \"$SRC\" \"$P1/dst\" 2>/dev/null && cmp -s \"$SRC\" \"$P1/dst\"; then echo PW_FICLONE=ok; else echo PW_FICLONE=fail; fi\n");
            sb.Append("if : > \"$P2\" 2>/dev/null; then echo PW_DATA_WRITE=ok; else echo PW_DATA_WRITE=fail; fi\n");
            sb.Append("if [ -r \"$P2\" ]; then echo PW_DATA_READ=ok; else echo PW_DATA_READ=fail; fi\n");
            return sb.ToString();
        }

        public static ProbeOutcome Parse(string stdout)
        {
            var seen = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (string raw in (stdout ?? string.Empty).Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0 || !line.StartsWith("PW_", StringComparison.Ordinal))
                {
                    continue;
                }

                string value = line.Substring(eq + 1);
                if (value == "ok" || value == "fail")
                {
                    // A repeated key is ambiguous output: the safe reading is "failed".
                    string key = line.Substring(0, eq);
                    bool ok = value == "ok" && !seen.ContainsKey(key);
                    seen[key] = ok;
                }
            }

            bool? Get(string key) => seen.TryGetValue(key, out bool v) ? v : (bool?)null;
            return new ProbeOutcome(Get("PW_XUATFILE_READ"), Get("PW_SANXUAT_WRITE"), Get("PW_FICLONE"), Get("PW_DATA_WRITE"), Get("PW_DATA_READ"));
        }
    }
}
