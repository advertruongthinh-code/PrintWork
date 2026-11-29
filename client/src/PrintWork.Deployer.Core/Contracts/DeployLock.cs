using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>Content of deploy.lock on the NAS (DC-6). The pid is informational only.</summary>
    public sealed class DeployLock
    {
        private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

        public DeployLock(string host, string user, int pid, DateTime startedUtc, DateTime expiresUtc)
        {
            Host = host;
            User = user;
            Pid = pid;
            StartedUtc = startedUtc;
            ExpiresUtc = expiresUtc;
        }

        public string Host { get; }

        public string User { get; }

        public int Pid { get; }

        public DateTime StartedUtc { get; }

        public DateTime ExpiresUtc { get; }

        /// <summary>Returns null when the text is not a valid lock, so a damaged lock is never mistaken for a free one.</summary>
        public static DeployLock? TryParse(string? json)
        {
            try
            {
                JsonFields f = JsonFields.Read(json, DeployerErrorCode.DeployLockHeld, "deploy lock");
                long pid = f.Integer("pid");
                if (pid > int.MaxValue
                    || !DateTime.TryParseExact(f.String("started_utc"), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime started)
                    || !DateTime.TryParseExact(f.String("expires_utc"), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime expires))
                {
                    return null;
                }

                return new DeployLock(
                    f.String("host"), f.String("user"), (int)pid, DateTime.SpecifyKind(started, DateTimeKind.Utc), DateTime.SpecifyKind(expires, DateTimeKind.Utc));
            }
            catch (DeployerException)
            {
                return null;
            }
        }

        public bool SameOwner(DeployLock other) =>
            string.Equals(Host, other.Host, StringComparison.Ordinal)
            && string.Equals(User, other.User, StringComparison.Ordinal)
            && Pid == other.Pid
            && StartedUtc == other.StartedUtc;

        public string ToJson()
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream))
            {
                w.WriteStartObject();
                w.WriteString("host", Host);
                w.WriteString("user", User);
                w.WriteNumber("pid", Pid);
                w.WriteString("started_utc", StartedUtc.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture));
                w.WriteString("expires_utc", ExpiresUtc.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }

            return new UTF8Encoding(false).GetString(stream.ToArray());
        }
    }
}
