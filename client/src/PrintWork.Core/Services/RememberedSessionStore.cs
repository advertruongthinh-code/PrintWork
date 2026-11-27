using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace PrintWork.Core.Services
{
    public sealed class RememberedSession
    {
        public PersistedSession Session { get; set; } = new();
        public long SessionId { get; set; }
        public Guid DeploymentId { get; set; }
        public string CanonicalUsername { get; set; } = string.Empty;
        public string? ConfirmedCustomOrigin { get; set; }
    }

    public sealed class RememberedSessionStore
    {
        private readonly LocalConfigStore _configStore;
        private readonly string _path;

        public RememberedSessionStore(LocalConfigStore configStore)
        {
            _configStore = configStore;
            _path = Path.Combine(configStore.BaseDirectory, "remembered_session.dpapi");
        }

        public RememberedSession? Load()
        {
            try
            {
                byte[] encoded = File.ReadAllBytes(_path);
                byte[] plain = ProtectedData.Unprotect(encoded, null, DataProtectionScope.CurrentUser);
                try
                {
                    RememberedSession? saved = JsonSerializer.Deserialize<RememberedSession>(plain);
                    if (saved is not null && IsUsable(saved))
                    {
                        return saved;
                    }
                }
                finally
                {
                    Array.Clear(plain, 0, plain.Length);
                }
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
            {
                _configStore.LogWarning("Stored login session could not be read.");
            }

            Clear();
            return null;
        }

        public void Save(RememberedSession saved)
        {
            if (!IsUsable(saved))
            {
                throw new ArgumentException("A current session bound to a deployment is required.", nameof(saved));
            }

            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(saved);
            try
            {
                byte[] encoded = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                _configStore.WriteBytesAtomic(_path, encoded);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        public void Clear() => DeleteSessionFile(_path);

        public void CleanupLegacySessions()
        {
            DeleteSessionFile(Path.Combine(_configStore.BaseDirectory, "last_operator_session.txt"));
            if (!Directory.Exists(_configStore.BaseDirectory))
            {
                return;
            }

            try
            {
                foreach (string path in Directory.EnumerateFiles(_configStore.BaseDirectory, "session_*.dpapi"))
                {
                    if (string.Equals(Path.GetExtension(path), ".dpapi", StringComparison.OrdinalIgnoreCase))
                    {
                        DeleteSessionFile(path);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _configStore.LogWarning("Legacy login sessions could not be enumerated.");
            }
        }

        private void DeleteSessionFile(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (DirectoryNotFoundException)
            {
                // There is no session to clear before first use.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _configStore.LogWarning("Stored login session could not be deleted.");
            }
        }

        private static bool IsUsable(RememberedSession saved) =>
            saved.SessionId > 0 &&
            saved.DeploymentId != Guid.Empty &&
            (saved.ConfirmedCustomOrigin is null || IsVerifiedOrigin(saved.ConfirmedCustomOrigin)) &&
            !string.IsNullOrWhiteSpace(saved.CanonicalUsername) &&
            saved.Session?.Actor is not null &&
            string.Equals(saved.CanonicalUsername, saved.Session.Actor.Username, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(saved.Session.Token) &&
            saved.Session.ExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static bool IsVerifiedOrigin(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out Uri? origin) && origin.Scheme == Uri.UriSchemeHttps &&
            origin.UserInfo.Length == 0 && origin.Query.Length == 0 && origin.Fragment.Length == 0 &&
            origin.AbsolutePath == "/";
    }
}
