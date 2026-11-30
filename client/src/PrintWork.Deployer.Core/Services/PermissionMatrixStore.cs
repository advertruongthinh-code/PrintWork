using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>
    /// deploy-state/permission-matrix-confirmed.json on the NAS: the owner's confirmation of the matrix. It names the
    /// matrix hash, so changing any cell invalidates it; a missing or damaged file simply means "not confirmed".
    /// </summary>
    public sealed class PermissionMatrixStore
    {
        private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

        private readonly Func<CancellationToken, Task<string?>> _read;
        private readonly Func<byte[], CancellationToken, Task> _write;
        private readonly Func<DateTime> _utcNow;

        public PermissionMatrixStore(ISshSession ssh, IRemoteFileSystem fs, string path, int ownerUid, int ownerGid, Func<DateTime> utcNow)
            : this(async ct => await fs.ExistsAsync(path, ct).ConfigureAwait(false)
                ? await ssh.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null,
                (content, ct) => fs.WriteAtomicAsync(path, content, "0640", ownerUid, ownerGid, ct), utcNow)
        {
            if (ssh is null) throw new ArgumentNullException(nameof(ssh));
            if (fs is null) throw new ArgumentNullException(nameof(fs));
            if (path is null) throw new ArgumentNullException(nameof(path));
        }

        public PermissionMatrixStore(Func<CancellationToken, Task<string?>> read,
            Func<byte[], CancellationToken, Task> write, Func<DateTime> utcNow)
        {
            _read = read ?? throw new ArgumentNullException(nameof(read));
            _write = write ?? throw new ArgumentNullException(nameof(write));
            _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        }

        /// <summary>True only when the stored confirmation is intact and was given for exactly this matrix: unlocks "apply standard".</summary>
        public async Task<bool> IsConfirmedAsync(PermissionStandard matrix, CancellationToken ct)
        {
            if (matrix is null)
            {
                throw new ArgumentNullException(nameof(matrix));
            }

            try
            {
                string? text = await _read(ct).ConfigureAwait(false);
                if (text is null)
                {
                    return false;
                }

                JsonFields f = JsonFields.Read(text, DeployerErrorCode.SettingsInvalid, "permission matrix confirmation");
                string hash = f.String("matrix_sha256");
                string confirmed = f.String("confirmed_utc");
                return DateTime.TryParseExact(confirmed, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out _)
                    && string.Equals(hash, matrix.Hash(), StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is DeployerException || (ex is not OperationCanceledException && ex is not ArgumentNullException))
            {
                // A missing, unreadable or damaged file simply means "not confirmed"; cancellation still propagates.
                return false;
            }
        }

        /// <summary>Records the owner's confirmation of the matrix as it is now.</summary>
        public Task ConfirmAsync(PermissionStandard matrix, CancellationToken ct)
        {
            if (matrix is null)
            {
                throw new ArgumentNullException(nameof(matrix));
            }

            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream))
            {
                w.WriteStartObject();
                w.WriteString("matrix_sha256", matrix.Hash());
                w.WriteString("confirmed_utc", _utcNow().ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture));
                w.WriteEndObject();
            }

            byte[] json = stream.ToArray();
            byte[] content = new byte[json.Length + 1];
            Array.Copy(json, content, json.Length);
            content[json.Length] = (byte)'\n';
            return _write(content, ct);
        }
    }
}
