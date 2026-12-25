using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace PrintWork.Launcher
{
    [DataContract]
    internal sealed class CurrentPointer
    {
        [DataMember(Name = "format_version")]
        public int FormatVersion { get; set; }

        [DataMember(Name = "current")]
        public string? Current { get; set; }

        [DataMember(Name = "previous")]
        public string? Previous { get; set; }
    }

    [DataContract]
    internal sealed class RunJournal
    {
        [DataMember(Name = "target_dir")]
        public string? TargetDir { get; set; }
    }

    /// <summary>
    /// Picks the Desktop build to start from current.json: {"format_version":1,"current":"app-1.5.0","previous":"app-1.4.0"}.
    /// Same format and choice as Core PortableLayout.ResolveAppDirectory; kept dependency-free because this exe is never
    /// replaced by an update, so it must not load a Core DLL that would drift from the app folders.
    /// Without a usable pointer it starts a flat Desktop next to it, then the recovery copy of an unfinished run for this folder.
    /// </summary>
    internal static class LauncherTarget
    {
        public const string PointerFile = "current.json";
        public const string DesktopExe = "PrintWork.Desktop.exe";

        /// <summary>Must equal Core PortableLayout.AppDirPattern (test-enforced).</summary>
        public const string AppFolderPattern = @"^app-\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$";

        private static readonly Regex AppFolder = new(AppFolderPattern, RegexOptions.CultureInvariant);

        public static string? Resolve(string baseDir, string dataDir)
        {
            string pointerPath = Path.Combine(baseDir, PointerFile);
            CurrentPointer? pointer = Read<CurrentPointer>(pointerPath) is { FormatVersion: 1 } main ? main
                : Read<CurrentPointer>(pointerPath + ".bak") is { FormatVersion: 1 } backup ? backup
                : null;
            foreach (string? folder in new[] { pointer?.Current, pointer?.Previous })
            {
                // Only a plain sibling folder name: no rooted path, separator or ".." can redirect the launcher.
                if (folder is not null && AppFolder.IsMatch(folder))
                {
                    string exe = Path.Combine(baseDir, folder, DesktopExe);
                    if (File.Exists(exe))
                    {
                        return exe;
                    }
                }
            }
            string flat = Path.Combine(baseDir, DesktopExe);
            return File.Exists(flat) ? flat : FindRecoveryCopy(baseDir, dataDir);
        }

        /// <summary>Same folder as Core LocalConfigStore.ResolveBaseDirectory without an explicit override.</summary>
        public static string DataDirectory()
        {
            string? env = Environment.GetEnvironmentVariable("PRINTWORK_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(env))
            {
                try
                {
                    return Path.GetFullPath(env!.Trim());
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // Core falls back to the normal folder for a bad override too.
                }
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintWork");
        }

        /// <summary>The newest verified-copy Desktop of a run whose journal targets this folder; Core re-checks the journal.</summary>
        private static string? FindRecoveryCopy(string baseDir, string dataDir)
        {
            string updates = Path.Combine(dataDir, "updates");
            if (!Directory.Exists(updates))
            {
                return null;
            }
            string root = Path.GetFullPath(baseDir).TrimEnd('\\');
            string? best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string run in Directory.GetDirectories(updates))
            {
                string exe = Path.Combine(run, "recovery", DesktopExe);
                if (Read<RunJournal>(Path.Combine(run, "journal.json"))?.TargetDir is string target &&
                    string.Equals(target.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(exe) && File.GetLastWriteTimeUtc(exe) >= bestTime)
                {
                    best = exe;
                    bestTime = File.GetLastWriteTimeUtc(exe);
                }
            }
            return best;
        }

        private static T? Read<T>(string path) where T : class
        {
            try
            {
                using FileStream s = File.OpenRead(path);
                return new DataContractJsonSerializer(typeof(T)).ReadObject(s) as T;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SerializationException)
            {
                return null;
            }
        }

        /// <summary>Joins arguments with the CommandLineToArgvW quoting rules so the Desktop sees them unchanged.</summary>
        public static string JoinArguments(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (string arg in args)
            {
                if (sb.Length != 0)
                {
                    sb.Append(' ');
                }
                if (arg.Length != 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
                {
                    sb.Append(arg);
                    continue;
                }
                sb.Append('"');
                int slashes = 0;
                foreach (char c in arg)
                {
                    if (c == '\\')
                    {
                        slashes++;
                        continue;
                    }
                    sb.Append('\\', c == '"' ? (slashes * 2) + 1 : slashes);
                    slashes = 0;
                    sb.Append(c);
                }
                sb.Append('\\', slashes * 2);
                sb.Append('"');
            }
            return sb.ToString();
        }
    }
}
