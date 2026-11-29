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

        private readonly ISshSession _ssh;
        private readonly IRemoteFileSystem _fs;
        private readonly string _path;
        private readonly int _ownerUid;
        private readonly int _ownerGid;
        private readonly Func<DateTime> _utcNow;

        public PermissionMatrixStore(ISshSession ssh, IRemoteFileSystem fs, string path, int ownerUid, int ownerGid, Func<DateTime> utcNow)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _fs = fs ?? throw new ArgumentNullException(nameof(fs));
            _path = path ?? throw new ArgumentNullException(nameof(path));
            _ownerUid = ownerUid;
            _ownerGid = ownerGid;
            _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        }

        /// <summary>True only when the stored confirmation is intact and was given for exactly this matrix: unlocks "apply standard".</summary>
        public async Task<bool> IsConfirmedAsync(PermissionStandard matrix, CancellationToken ct)
        {
            if (matrix is null)
            {
                throw new ArgumentNullException(nameof(matrix));
            }

            if (!await _fs.ExistsAsync(_path, ct).ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                string text = await _ssh.ReadAllTextAsync(_path, ct).ConfigureAwait(false);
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
            return _fs.WriteAtomicAsync(_path, content, "0640", _ownerUid, _ownerGid, ct);
        }
    }
}
