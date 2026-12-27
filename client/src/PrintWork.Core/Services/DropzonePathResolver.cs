using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PrintWork.Core.Services
{
    public enum DropzonePathRejectionReason
    {
        None = 0,
        Empty = 1,
        DirectoryNotAllowed = 2,
        OutsideXuatFile = 3,
        ForbiddenSystemSegment = 4,
        UnsupportedExtension = 5,
        InvalidPath = 6,
    }

    public static class DropzonePathResolver
    {
        private const string DefaultShareName = "XuatFile";
        private const int MaxDropzoneSegments = 10;
        private const int ErrorMoreData = 234;

        private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            "tif", "tiff", "jpg", "jpeg", "png", "pdf",
        };

        private static readonly HashSet<string> ForbiddenExactSegments = new(StringComparer.OrdinalIgnoreCase)
        {
            "#recycle",
            "@eaDir",
            "$RECYCLE.BIN",
            "System Volume Information",
            "Thumbs.db",
            "desktop.ini",
        };

        private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        /// <summary>Rules for a relative SMB file path: segment count, system and reserved names, Windows characters, print extension.</summary>
        internal static bool IsAllowedRelativeFile(string[] segments)
        {
            if (segments.Length == 0 || segments.Length > MaxDropzoneSegments)
            {
                return false;
            }
            foreach (string seg in segments)
            {
                // "." and ".." start with a dot, so IsForbiddenSystemSegment rejects them too.
                if (seg.Length == 0 || IsForbiddenSystemSegment(seg) || ContainsForbiddenWindowsChar(seg) ||
                    ReservedDeviceNames.Contains(seg.Split('.')[0].TrimEnd()))
                {
                    return false;
                }
            }
            string fileName = segments[segments.Length - 1];
            int dot = fileName.LastIndexOf('.');
            return dot > 0 && AllowedExtensions.Contains(fileName.Substring(dot + 1));
        }

        private static class NativeMethods
        {
            [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetGetConnectionW", ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern int WNetGetConnectionW(
                string localName,
                StringBuilder? remoteName,
                ref int length);
        }

        public static string? ResolveMappedDriveUnc(string driveColon)
        {
            if (string.IsNullOrWhiteSpace(driveColon) || driveColon.Length != 2 || driveColon[1] != ':')
            {
                return null;
            }
            try
            {
                int capacity = 512;
                var sb = new StringBuilder(capacity);
                int err = NativeMethods.WNetGetConnectionW(driveColon, sb, ref capacity);
                if (err == ErrorMoreData && capacity > 0 && capacity <= 4096)
                {
                    sb = new StringBuilder(capacity);
                    err = NativeMethods.WNetGetConnectionW(driveColon, sb, ref capacity);
                }
                if (err != 0)
                {
                    return null;
                }
                string resolved = sb.ToString().TrimEnd('\0', '\\', '/');
                return resolved.StartsWith(@"\\", StringComparison.Ordinal) ? resolved : null;
            }
            catch
            {
                return null;
            }
        }

        public static string ExtractExpectedShareName(string? configuredDropzoneRoot)
        {
            if (string.IsNullOrWhiteSpace(configuredDropzoneRoot))
            {
                return DefaultShareName;
            }
            string cleaned = NormalizeLongPathPrefix(configuredDropzoneRoot!.Trim());
            if (!TrySplitUnc(cleaned, out _, out string share, out _))
            {
                return DefaultShareName;
            }
            return string.IsNullOrWhiteSpace(share) ? DefaultShareName : share;
        }

        public static bool TryResolve(
            string? rawPath,
            string? configuredDropzoneRoot,
            out string relPath,
            out DropzonePathRejectionReason reason,
            Func<string, string?>? mappedDriveResolver = null,
            Func<string, bool>? isDirectoryCheck = null)
        {
            relPath = string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                reason = DropzonePathRejectionReason.Empty;
                return false;
            }

            string trimmed = rawPath!.Trim();
            foreach (char ch in trimmed)
            {
                if (ch < 0x20)
                {
                    reason = DropzonePathRejectionReason.InvalidPath;
                    return false;
                }
            }

            if (isDirectoryCheck is not null && isDirectoryCheck(trimmed))
            {
                reason = DropzonePathRejectionReason.DirectoryNotAllowed;
                return false;
            }

            string cleaned = NormalizeLongPathPrefix(trimmed);
            string? uncCandidate = null;
            if (cleaned.Length >= 3 &&
                char.IsLetter(cleaned[0]) &&
                cleaned[1] == ':' &&
                (cleaned[2] == '\\' || cleaned[2] == '/'))
            {
                string driveColon = cleaned.Substring(0, 2);
                Func<string, string?> resolver = mappedDriveResolver ?? ResolveMappedDriveUnc;
                string? mappedRoot = resolver(driveColon);
                if (string.IsNullOrWhiteSpace(mappedRoot))
                {
                    reason = DropzonePathRejectionReason.OutsideXuatFile;
                    return false;
                }
                string mappedNorm = NormalizeLongPathPrefix(mappedRoot!.Trim()).TrimEnd('\\', '/');
                string tail = cleaned.Substring(3).TrimStart('\\', '/');
                uncCandidate = string.IsNullOrEmpty(tail) ? mappedNorm : $"{mappedNorm}\\{tail}";
            }
            else if (cleaned.StartsWith(@"\\", StringComparison.Ordinal) ||
                     cleaned.StartsWith("//", StringComparison.Ordinal))
            {
                uncCandidate = cleaned;
            }
            else
            {
                reason = DropzonePathRejectionReason.OutsideXuatFile;
                return false;
            }

            if (!TrySplitUnc(uncCandidate, out _, out string share, out string[] restSegments) ||
                restSegments.Length == 0)
            {
                reason = DropzonePathRejectionReason.OutsideXuatFile;
                return false;
            }

            string expectedShare = ExtractExpectedShareName(configuredDropzoneRoot);
            if (!string.Equals(share, expectedShare, StringComparison.OrdinalIgnoreCase))
            {
                reason = DropzonePathRejectionReason.OutsideXuatFile;
                return false;
            }

            if (restSegments.Length > MaxDropzoneSegments)
            {
                reason = DropzonePathRejectionReason.InvalidPath;
                return false;
            }

            var normalizedSegments = new string[restSegments.Length];
            for (int i = 0; i < restSegments.Length; i++)
            {
                string seg = restSegments[i].Normalize(NormalizationForm.FormC);
                if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
                {
                    reason = DropzonePathRejectionReason.InvalidPath;
                    return false;
                }
                if (IsForbiddenSystemSegment(seg))
                {
                    reason = DropzonePathRejectionReason.ForbiddenSystemSegment;
                    return false;
                }
                if (ContainsForbiddenWindowsChar(seg))
                {
                    reason = DropzonePathRejectionReason.InvalidPath;
                    return false;
                }
                normalizedSegments[i] = seg;
            }

            string fileName = normalizedSegments[normalizedSegments.Length - 1];
            int dotIdx = fileName.LastIndexOf('.');
            if (dotIdx <= 0 || dotIdx == fileName.Length - 1)
            {
                reason = DropzonePathRejectionReason.UnsupportedExtension;
                return false;
            }
            string ext = fileName.Substring(dotIdx + 1);
            if (!AllowedExtensions.Contains(ext))
            {
                reason = DropzonePathRejectionReason.UnsupportedExtension;
                return false;
            }

            relPath = string.Join("/", normalizedSegments);
            reason = DropzonePathRejectionReason.None;
            return true;
        }

        private static string NormalizeLongPathPrefix(string path)
        {
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                return @"\\" + path.Substring(@"\\?\UNC\".Length);
            }
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return path.Substring(@"\\?\".Length);
            }
            return path;
        }

        private static bool TrySplitUnc(string unc, out string host, out string share, out string[] rest)
        {
            host = string.Empty;
            share = string.Empty;
            rest = Array.Empty<string>();

            string unified = unc.Replace('\\', '/');
            if (!unified.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }
            string[] parts = unified.Substring(2).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                return false;
            }
            host = parts[0];
            share = parts[1];
            if (parts.Length == 2)
            {
                return true;
            }
            rest = new string[parts.Length - 2];
            Array.Copy(parts, 2, rest, 0, rest.Length);
            return true;
        }

        private static bool IsForbiddenSystemSegment(string seg)
        {
            return seg.StartsWith(".", StringComparison.Ordinal) ||
                seg.StartsWith("~$", StringComparison.Ordinal) ||
                seg.StartsWith("._", StringComparison.Ordinal) ||
                seg.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                seg.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                ForbiddenExactSegments.Contains(seg);
        }

        private static bool ContainsForbiddenWindowsChar(string seg)
        {
            foreach (char c in seg)
            {
                if (c < 0x20 || c == ':' || c == '*' || c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                {
                    return true;
                }
            }
            return false;
        }
    }
}
