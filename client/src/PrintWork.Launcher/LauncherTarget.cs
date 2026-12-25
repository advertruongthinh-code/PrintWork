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

        [DataMember(Name = "recovery")]
        public string? Recovery { get; set; }
    }

    /// <summary>
    /// Picks the Desktop build to start from current.json: {"format_version":1,"current":"app-1.5.0","recovery":"app-1.4.0"}.
    /// The updater writes the new app-&lt;version&gt; folder beside the old one and swaps current.json atomically,
    /// so a power cut never leaves the launcher pointing at a missing folder.
    /// </summary>
    internal static class LauncherTarget
    {
        public const string PointerFile = "current.json";
        public const string DesktopExe = "PrintWork.Desktop.exe";

        private static readonly Regex AppFolder = new(@"^app-\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$", RegexOptions.CultureInvariant);

        public static string? Resolve(string baseDir)
        {
            string pointerPath = Path.Combine(baseDir, PointerFile);
            CurrentPointer? pointer = null;
            try
            {
                using FileStream s = File.OpenRead(pointerPath);
                pointer = new DataContractJsonSerializer(typeof(CurrentPointer)).ReadObject(s) as CurrentPointer;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SerializationException)
            {
                pointer = null;
            }
            if (pointer is null || pointer.FormatVersion != 1)
            {
                return null;
            }
            foreach (string? folder in new[] { pointer.Current, pointer.Recovery })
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
            return null;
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
