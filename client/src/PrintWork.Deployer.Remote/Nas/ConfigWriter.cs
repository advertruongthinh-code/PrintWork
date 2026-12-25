using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>Passwords for the two service accounts. Only ever written to /secrets; never printed or logged.</summary>
    public sealed class NasSecrets
    {
        public NasSecrets(string? smbPassword, string? workshopProbePassword)
        {
            SmbPassword = Check(smbPassword);
            WorkshopProbePassword = Check(workshopProbePassword);
        }

        public string? SmbPassword { get; }

        public string? WorkshopProbePassword { get; }

        public override string ToString() => "NasSecrets (redacted)";

        private static string? Check(string? value)
        {
            if (value is null)
            {
                return null;
            }

            if (value.Length == 0 || value.IndexOf('\0') >= 0 || value.IndexOf('\n') >= 0 || value.IndexOf('\r') >= 0)
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "a service password must be one line and not empty");
            }

            return value;
        }
    }

    /// <summary>
    /// P5 and the Bootstrap preparation: writes .env, the compose files, role-mapping.json, krb5.conf and the service secrets with the
    /// right owner and mode. Secrets travel only as stdin of the install step (see SshRemoteFileSystem).
    /// </summary>
    public sealed class ConfigWriter
    {
        private readonly IRemoteFileSystem _files;
        private readonly NasShell _shell;
        private readonly NasLayout _layout;
        private readonly int _uid;
        private readonly int _gid;

        public ConfigWriter(IRemoteFileSystem files, NasShell shell, NasLayout layout, int uid, int gid)
        {
            _files = files ?? throw new ArgumentNullException(nameof(files));
            _shell = shell ?? throw new ArgumentNullException(nameof(shell));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _uid = uid;
            _gid = gid;
        }

        /// <summary>
        /// P5. role-mapping.json is rejected in Upgrade mode (must be null) and only written in Bootstrap when content changed.
        /// Returns true when role-mapping.json was actually written by this call.
        /// </summary>
        public async Task<bool> WriteAsync(EnvSettings env, string? roleMappingJson, DeployMode mode, CancellationToken ct)
        {
            if (env is null)
            {
                throw new ArgumentNullException(nameof(env));
            }

            if (mode == DeployMode.Upgrade && roleMappingJson is not null)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "role-mapping.json cannot be written during an Upgrade", DeployPhase.P5);
            }

            bool roleChanged = false;
            if (roleMappingJson is not null)
            {
                byte[] role = Utf8(roleMappingJson);
                string newHash = Sha256Hex(role);
                bool same = await _shell.ExistsAsync(_layout.RoleMappingFile, ct).ConfigureAwait(false)
                    && string.Equals(await _shell.Sha256Async(_layout.RoleMappingFile, ct).ConfigureAwait(false), newHash, StringComparison.Ordinal);
                if (!same)
                {
                    await _files.WriteAtomicAsync(_layout.RoleMappingFile, role, "0640", _uid, _gid, ct).ConfigureAwait(false);
                    roleChanged = true;
                }
                else
                {
                    // Same content: only make sure the owner and mode are the ones the server needs.
                    await _shell.SecureAsync(_layout.RoleMappingFile, "0640", _uid, _gid, ct).ConfigureAwait(false);
                }
            }

            string environment = ConfigGenerator.GenerateEnv(env);
            if (string.IsNullOrEmpty(env.CloudflareTunnelToken))
            {
                await _shell.WriteEnvironmentPreservingTunnelAsync(environment, _uid, _gid, ct).ConfigureAwait(false);
            }
            else
            {
                await _files.WriteAtomicAsync(_layout.EnvFile, Utf8(environment), "0600", _uid, _gid, ct).ConfigureAwait(false);
            }
            await _files.WriteAtomicAsync(_layout.ComposeFile, Utf8(EmbeddedCompose.Base), "0644", _uid, _gid, ct).ConfigureAwait(false);
            await _files.WriteAtomicAsync(_layout.ComposeProductionFile, Utf8(EmbeddedCompose.Production), "0644", _uid, _gid, ct).ConfigureAwait(false);
            return roleChanged;
        }

        /// <summary>Bootstrap: the folder tree, krb5.conf and the service secrets (a null password leaves that file out).</summary>
        public async Task PrepareTreeAsync(string realm, string dcHost, NasSecrets secrets, CancellationToken ct)
        {
            if (secrets is null)
            {
                throw new ArgumentNullException(nameof(secrets));
            }

            await _shell.MakeDirectoryAsync(_layout.Home, "0755", _uid, _gid, ct).ConfigureAwait(false);
            foreach (string dir in new[] { _layout.DataDir, _layout.BackupDir, _layout.UpdatesDir, _layout.ConfigDir, _layout.ThumbsCacheDir })
            {
                await _shell.MakeDirectoryAsync(dir, "0750", _uid, _gid, ct).ConfigureAwait(false);
            }

            foreach (string dir in new[] { _layout.SecretsDir, _layout.DeployStateDir, _layout.TmpDir })
            {
                await _shell.MakeDirectoryAsync(dir, "0700", _uid, _gid, ct).ConfigureAwait(false);
            }

            await _files.WriteAtomicAsync(_layout.Krb5File, Utf8(ConfigGenerator.GenerateKrb5Conf(realm, dcHost)), "0644", _uid, _gid, ct).ConfigureAwait(false);
            if (secrets.SmbPassword is not null)
            {
                await _files.WriteAtomicAsync(_layout.SecretsDir + "/ds923_smb_password.txt", Utf8(secrets.SmbPassword), "0400", _uid, _gid, ct).ConfigureAwait(false);
            }

            if (secrets.WorkshopProbePassword is not null)
            {
                await _files.WriteAtomicAsync(_layout.SecretsDir + "/workshop_probe_password.txt", Utf8(secrets.WorkshopProbePassword), "0400", _uid, _gid, ct).ConfigureAwait(false);
            }
        }

        private static byte[] Utf8(string text) => new UTF8Encoding(false).GetBytes(text);

        private static string Sha256Hex(byte[] data)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var sb = new StringBuilder();
            foreach (byte b in sha.ComputeHash(data))
            {
                sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }
    }
}
