using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>
    /// Daily log on the admin PC (deployer-yyyyMMdd.log). One line per entry, control characters removed, every
    /// registered secret masked. A failing log never stops a deployment.
    /// </summary>
    public sealed class AdminLog
    {
        private const int MaxMessage = 1000;
        private static readonly Regex FileNameRegex = new Regex(@"\Adeployer-[0-9]{8}\.log\z", RegexOptions.CultureInvariant);

        private readonly string _directory;
        private readonly Func<DateTime> _utcNow;
        private readonly object _sync = new object();
        private readonly List<string> _secrets = new List<string>();

        public AdminLog(string directory, Func<DateTime> utcNow)
        {
            _directory = directory ?? throw new ArgumentNullException(nameof(directory));
            _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        }

        /// <summary>Registers a value (password, token) that must never reach the file; shorter than 4 characters is ignored.</summary>
        public void AddSecret(string secret)
        {
            if (string.IsNullOrEmpty(secret) || secret.Length < 4)
            {
                return;
            }

            lock (_sync)
            {
                if (!_secrets.Contains(secret))
                {
                    _secrets.Add(secret);
                }
            }
        }

        public string FilePathFor(DateTime utc) =>
            Path.Combine(_directory, "deployer-" + utc.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".log");

        public bool Write(string level, string message)
        {
            if (level != "INFO" && level != "WARN" && level != "ERROR")
            {
                throw new ArgumentException("level must be INFO, WARN or ERROR", nameof(level));
            }

            DateTime now = Utc();
            string line;
            lock (_sync)
            {
                // Mask first: truncating first could cut a secret in half and leave a readable part.
                string text = Clean(Mask(message ?? string.Empty));
                line = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + " " + level + " " + text + "\n";
                try
                {
                    Directory.CreateDirectory(_directory);
                    File.AppendAllText(FilePathFor(now), line, new UTF8Encoding(false));
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        /// <summary>Deletes deployer-yyyyMMdd.log files older than the given number of days; other files are never touched.</summary>
        public int PruneOlderThan(int days)
        {
            if (days < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(days));
            }

            if (!Directory.Exists(_directory))
            {
                return 0;
            }

            string oldest = "deployer-" + Utc().AddDays(-days).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".log";
            int removed = 0;
            string[] files;
            try
            {
                files = Directory.GetFiles(_directory);
            }
            catch (IOException)
            {
                return 0;
            }
            catch (UnauthorizedAccessException)
            {
                return 0;
            }

            foreach (string path in files)
            {
                string name = Path.GetFileName(path);
                if (FileNameRegex.IsMatch(name) && string.CompareOrdinal(name, oldest) < 0)
                {
                    try
                    {
                        File.Delete(path);
                        removed++;
                    }
                    catch (IOException)
                    {
                        // Skip a locked file; the next run prunes it.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Same: never fail because of housekeeping.
                    }
                }
            }

            return removed;
        }

        // Control characters, line/paragraph separators and format characters (bidi overrides) could forge or hide log text.
        private static bool IsUnsafe(char c)
        {
            if (char.IsControl(c))
            {
                return true;
            }

            System.Globalization.UnicodeCategory cat = char.GetUnicodeCategory(c);
            return cat == System.Globalization.UnicodeCategory.LineSeparator
                || cat == System.Globalization.UnicodeCategory.ParagraphSeparator
                || cat == System.Globalization.UnicodeCategory.Format;
        }

        private DateTime Utc()
        {
            DateTime now = _utcNow();
            return now.Kind == DateTimeKind.Local ? now.ToUniversalTime() : now;
        }

        private static string Clean(string text)
        {
            var sb = new StringBuilder(Math.Min(text.Length, MaxMessage));
            foreach (char c in text)
            {
                if (sb.Length >= MaxMessage)
                {
                    break;
                }

                sb.Append(IsUnsafe(c) ? ' ' : c);
            }

            return sb.ToString();
        }

        private string Mask(string text)
        {
            foreach (string secret in _secrets.OrderByDescending(s => s.Length))
            {
                text = text.Replace(secret, "***");
            }

            return text;
        }
    }
}
