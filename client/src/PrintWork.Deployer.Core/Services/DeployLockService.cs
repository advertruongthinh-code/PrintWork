using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>Uses one NAS-side compare-and-swap for each change to deploy.lock.</summary>
    public sealed class DeployLockService
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan RenewInterval = TimeSpan.FromMinutes(5);
        private const int Missing = 44;
        private const int Contended = 75;
        private const string ReadLock =
            "if [ -L \"$1\" ]; then exit 74; fi; [ -f \"$1\" ] || { [ ! -e \"$1\" ] && exit 44; exit 74; }; head -c 8193 -- \"$1\"";
        private const string CompareAndSwap =
            "set -eu; umask 077; p=$1; guard=$p.guard; [ ! -L \"$guard\" ]; exec 9>>\"$guard\"; flock -n 9 || exit 75; " +
            "[ ! -L \"$p\" ]; if [ -f \"$p\" ]; then h=$(sha256sum -- \"$p\"); h=${h%% *}; " +
            "elif [ ! -e \"$p\" ]; then h=missing; else exit 74; fi; [ \"$h\" = \"$2\" ] || exit 75; " +
            "if [ \"$3\" = release ]; then rm -f -- \"$p\"; else t=$(mktemp \"$p.new.XXXXXXXX\"); " +
            "trap 'rm -f -- \"$t\"' EXIT; cat >\"$t\"; mv -f -- \"$t\" \"$p\"; fi";

        private readonly ISshSession _ssh;
        private readonly string _lockPath;
        private readonly string _host;
        private readonly string _user;
        private readonly int _pid;
        private readonly Func<DateTime> _utcNow;

        public DeployLockService(ISshSession ssh, string lockPath, string host, string user, int pid, Func<DateTime> utcNow)
        {
            _ssh = ssh;
            _lockPath = lockPath;
            _host = host;
            _user = user;
            _pid = pid;
            _utcNow = utcNow;
        }

        public async Task<DeployLockHandle> AcquireAsync(CancellationToken ct)
        {
            string? previous = await ReadAsync(ct).ConfigureAwait(false);
            if (previous is not null)
            {
                DeployLock? existing = DeployLock.TryParse(previous);
                if (existing is null || _utcNow() < existing.ExpiresUtc)
                {
                    throw Held("the NAS already has an active or invalid deploy lock");
                }
            }

            DateTime started = _utcNow();
            var mine = new DeployLock(_host, _user, _pid, started, started + Ttl);
            await SwapAsync(previous, mine, DeployerErrorCode.DeployLockHeld, ct).ConfigureAwait(false);
            return new DeployLockHandle(this, mine, started);
        }

        internal async Task<DeployLock> RenewAsync(DeployLock current, CancellationToken ct)
        {
            string observed = await ReadOwnedAsync(current, ct).ConfigureAwait(false);
            var renewed = new DeployLock(current.Host, current.User, current.Pid, current.StartedUtc, _utcNow() + Ttl);
            await SwapAsync(observed, renewed, DeployerErrorCode.DeployLockLost, ct).ConfigureAwait(false);
            return renewed;
        }

        internal async Task ReleaseAsync(DeployLock current, CancellationToken ct)
        {
            string observed = await ReadOwnedAsync(current, ct).ConfigureAwait(false);
            await SwapAsync(observed, null, DeployerErrorCode.DeployLockLost, ct).ConfigureAwait(false);
        }

        internal DateTime Now() => _utcNow();

        private async Task<string?> ReadAsync(CancellationToken ct)
        {
            var read = new RemoteCommand("sh", new[] { "-c", ReadLock, "sh", _lockPath }, elevate: true);
            CommandResult result = await _ssh.RunAsync(read, ct).ConfigureAwait(false);
            if (result.ExitCode == Missing)
            {
                return null;
            }

            if (!result.Succeeded || result.Stdout.Length > 8192)
            {
                throw Held("the NAS lock could not be read");
            }

            return result.Stdout;
        }

        private async Task<string> ReadOwnedAsync(DeployLock current, CancellationToken ct)
        {
            try
            {
                string? text = await ReadAsync(ct).ConfigureAwait(false);
                DeployLock? observed = DeployLock.TryParse(text);
                if (text is not null && observed is not null && observed.SameOwner(current))
                {
                    return text;
                }
            }
            catch (DeployerException)
            {
                // An unreadable lease cannot authorize further NAS changes.
            }

            throw new DeployerException(DeployerErrorCode.DeployLockLost, "the deploy lock is no longer ours");
        }

        private async Task SwapAsync(string? previous, DeployLock? next, DeployerErrorCode code, CancellationToken ct)
        {
            string hash = previous is null ? "missing" : Hash(previous);
            var args = new[] { "-c", CompareAndSwap, "sh", _lockPath, hash, next is null ? "release" : "write" };
            CommandResult result = await _ssh.RunAsync(new RemoteCommand("sh", args, next?.ToJson(), elevate: true), ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                string message = result.ExitCode == Contended ? "the deploy lock changed on the NAS" : "the NAS could not change the deploy lock";
                throw code == DeployerErrorCode.DeployLockHeld ? Held(message) : new DeployerException(code, message);
            }
        }

        private static string Hash(string value)
        {
            using SHA256 sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static DeployerException Held(string message) =>
            new DeployerException(DeployerErrorCode.DeployLockHeld, message, DeployPhase.P2);
    }

    /// <summary>Call renew and release from one flow, never from a parallel timer.</summary>
    public sealed class DeployLockHandle
    {
        private readonly DeployLockService _service;
        private DeployLock _current;
        private DateTime _lastRenew;

        internal DeployLockHandle(DeployLockService service, DeployLock current, DateTime acquiredAt)
        {
            _service = service;
            _current = current;
            _lastRenew = acquiredAt;
        }

        public DateTime ExpiresUtc => _current.ExpiresUtc;

        public async Task RenewAsync(CancellationToken ct)
        {
            _current = await _service.RenewAsync(_current, ct).ConfigureAwait(false);
            _lastRenew = _service.Now();
        }

        public async Task RenewIfDueAsync(CancellationToken ct)
        {
            if (_service.Now() - _lastRenew >= DeployLockService.RenewInterval)
            {
                await RenewAsync(ct).ConfigureAwait(false);
            }
        }

        public Task ReleaseAsync(CancellationToken ct) => _service.ReleaseAsync(_current, ct);
    }
}
