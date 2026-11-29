using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PrintWork.Deployer.Remote.Ssh
{
    /// <summary>
    /// Opens a pinned SSH session. The host key is read first, before any password is sent: unknown means the owner is asked once (trust
    /// on first use), a changed key stops the connection. The login then runs with exactly that key pinned, so the key cannot be swapped between the
    /// check and the login.
    /// </summary>
    public sealed class SshConnector
    {
        private readonly HostKeyStore _store;
        private readonly Func<HostKeyOffer, CancellationToken, Task<bool>> _askOwner;

        /// <param name="store">The known_hosts.json of the Deployer.</param>
        /// <param name="askOwner">Shows the fingerprint and returns true only when the owner trusts it.</param>
        public SshConnector(HostKeyStore store, Func<HostKeyOffer, CancellationToken, Task<bool>> askOwner)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _askOwner = askOwner ?? throw new ArgumentNullException(nameof(askOwner));
        }

        public async Task<SshNetSession> ConnectAsync(SshConnectionOptions options, CancellationToken ct)
        {
            if (options is null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            HostKeyOffer offer = await ReadHostKeyAsync(options, ct).ConfigureAwait(false);
            HostKeyCheck check = _store.Check(options.Host, options.Port, offer.Fingerprint);
            switch (HostKeyGate.Decide(check.Status))
            {
                case HostKeyDecision.Refuse:
                    throw new DeployerException(DeployerErrorCode.HostKeyChanged, "the NAS presented a different host key than the one on record");
                case HostKeyDecision.AskOwner:
                    if (!await _askOwner(offer, ct).ConfigureAwait(false))
                    {
                        throw new DeployerException(DeployerErrorCode.HostKeyRejected, "the host key was not trusted");
                    }

                    _store.Pin(offer.Host, offer.Port, offer.Algorithm, offer.Fingerprint);
                    break;
            }

            return await LoginAsync(options, offer.Fingerprint, ct).ConfigureAwait(false);
        }

        private static async Task<HostKeyOffer> ReadHostKeyAsync(SshConnectionOptions options, CancellationToken ct)
        {
            string? algorithm = null;
            string? fingerprint = null;

            // The handler refuses the key, so the connection stops right after the key exchange, before any authentication: the dummy value below is never sent.
            var info = new ConnectionInfo(options.Host, options.Port, options.Username, new PasswordAuthenticationMethod(options.Username, "x"))
            {
                Timeout = options.ConnectTimeout,
            };
            using var client = new SshClient(info);
            client.HostKeyReceived += (_, e) =>
            {
                algorithm = e.HostKeyName;
                fingerprint = e.FingerPrintSHA256;
                e.CanTrust = false;
            };

            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SshException || ex is SocketException || ex is TimeoutException)
            {
                // Expected when the key was seen and refused. Anything else leaves the fields empty and is reported below.
                ct.ThrowIfCancellationRequested();
            }

            if (algorithm is null || fingerprint is null)
            {
                throw new DeployerException(DeployerErrorCode.ConnectionFailed, "the NAS could not be reached over SSH");
            }

            return new HostKeyOffer(options.Host, options.Port, algorithm, HostKeyGate.FromSshNet(fingerprint));
        }

        private static async Task<SshNetSession> LoginAsync(SshConnectionOptions options, string pinnedFingerprint, CancellationToken ct)
        {
            var password = new PasswordAuthenticationMethod(options.Username, options.Password);
            var interactive = new KeyboardInteractiveAuthenticationMethod(options.Username);
            string secret = options.Password;
            interactive.AuthenticationPrompt += (_, e) =>
            {
                // Only a prompt that asks for the password gets it (never an OTP, user name or other question).
                foreach (AuthenticationPrompt prompt in e.Prompts)
                {
                    if ((prompt.Request ?? string.Empty).IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        prompt.Response = secret;
                    }
                }
            };

            var info = new ConnectionInfo(options.Host, options.Port, options.Username, password, interactive)
            {
                Timeout = options.ConnectTimeout,
            };
            var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
            bool keyChanged = false;
            client.HostKeyReceived += (_, e) =>
            {
                bool same = string.Equals(HostKeyGate.FromSshNet(e.FingerPrintSHA256), pinnedFingerprint, StringComparison.Ordinal);
                keyChanged |= !same;
                e.CanTrust = same;
            };

            try
            {
                await client.ConnectAsync(ct).ConfigureAwait(false);
            }
            catch (SshAuthenticationException)
            {
                client.Dispose();
                throw new DeployerException(DeployerErrorCode.AuthenticationFailed, "the NAS refused the account or password");
            }
            catch (Exception ex) when (ex is SshException || ex is SocketException || ex is TimeoutException)
            {
                client.Dispose();
                ct.ThrowIfCancellationRequested();
                if (keyChanged)
                {
                    // The key was different from the one just read and pinned: a possible man in the middle, never a plain network error.
                    throw new DeployerException(DeployerErrorCode.HostKeyChanged, "the NAS presented a different host key than the one the owner trusted");
                }

                throw new DeployerException(DeployerErrorCode.ConnectionFailed, "the NAS could not be reached over SSH");
            }
            catch
            {
                client.Dispose();
                throw;
            }

            return new SshNetSession(client, options.Password, options.CommandTimeout);
        }
    }
}
