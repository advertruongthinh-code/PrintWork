using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>
    /// deploy.lock on the NAS. The interfaces have no exclusive-create, so acquiring is write, read back, compare
    /// (a narrow race remains between two Deployers; the read-back catches all but a write that lands after it).
    /// </summary>
    public sealed class DeployLockService
    {
        public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan RenewInterval = TimeSpan.FromMinutes(5);

        private readonly ISshSession _ssh;
        private readonly IRemoteFileSystem _fs;
        private readonly string _lockPath;
        private readonly string _host;
        private readonly string _user;
        private readonly int _pid;
        private readonly int _ownerUid;
        private readonly int _ownerGid;
        private readonly Func<DateTime> _utcNow;

        public DeployLockService(
            ISshSession ssh,
            IRemoteFileSystem fs,
            string lockPath,
            string host,
            string user,
            int pid,
            int ownerUid,
            int ownerGid,
            Func<DateTime> utcNow)
        {
            _ssh = ssh;
            _fs = fs;
            _lockPath = lockPath;
            _host = host;
            _user = user;
            _pid = pid;
            _ownerUid = ownerUid;
            _ownerGid = ownerGid;
            _utcNow = utcNow;
        }

        public async Task<DeployLockHandle> AcquireAsync(CancellationToken ct)
        {
            if (await _fs.ExistsAsync(_lockPath, ct).ConfigureAwait(false))
            {
                string existingText = await _ssh.ReadAllTextAsync(_lockPath, ct).ConfigureAwait(false);
                DeployLock? existing = DeployLock.TryParse(existingText);
                if (existing is null)
                {
                    throw new DeployerException(DeployerErrorCode.DeployLockHeld, "deploy lock exists but cannot be read; remove it by hand after checking", DeployPhase.P2);
                }

                if (_utcNow() < existing.ExpiresUtc)
                {
                    throw new DeployerException(
                        DeployerErrorCode.DeployLockHeld,
                        "deploy lock is held by " + existing.User + " on " + existing.Host + " until " + existing.ExpiresUtc.ToString("O"),
                        DeployPhase.P2);
                }
            }

            DateTime started = Truncate(_utcNow());
            var mine = new DeployLock(_host, _user, _pid, started, started + Ttl);
            await WriteAsync(mine, ct).ConfigureAwait(false);

            DeployLock? readBack;
            try
            {
                readBack = DeployLock.TryParse(await _ssh.ReadAllTextAsync(_lockPath, ct).ConfigureAwait(false));
            }
            catch (Exception)
            {
                // The write landed but the read-back failed (cancel, timeout): do not leave our own lock behind.
                await TryRemoveAsync().ConfigureAwait(false);
                throw;
            }

            if (readBack is null || !readBack.SameOwner(mine))
            {
                throw new DeployerException(DeployerErrorCode.DeployLockHeld, "another Deployer took the lock first", DeployPhase.P2);
            }

            return new DeployLockHandle(this, mine, started);
        }

        internal async Task<DeployLock> RenewAsync(DeployLock current, CancellationToken ct)
        {
            await EnsureOwnedAsync(current, ct).ConfigureAwait(false);
            DateTime now = _utcNow();
            var renewed = new DeployLock(current.Host, current.User, current.Pid, current.StartedUtc, now + Ttl);
            await WriteAsync(renewed, ct).ConfigureAwait(false);
            return renewed;
        }

        internal async Task ReleaseAsync(DeployLock current, CancellationToken ct)
        {
            await EnsureOwnedAsync(current, ct).ConfigureAwait(false);
            CommandResult result = await _ssh.RunAsync(new RemoteCommand("rm", new[] { "-f", _lockPath }), ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.DeployLockHeld, "the deploy lock could not be removed; it expires on its own", DeployPhase.None);
            }
        }

        internal DateTime Now() => _utcNow();

        private async Task EnsureOwnedAsync(DeployLock current, CancellationToken ct)
        {
            DeployLock? onDisk = null;
            if (await _fs.ExistsAsync(_lockPath, ct).ConfigureAwait(false))
            {
                onDisk = DeployLock.TryParse(await _ssh.ReadAllTextAsync(_lockPath, ct).ConfigureAwait(false));
            }

            if (onDisk is null || !onDisk.SameOwner(current))
            {
                throw new DeployerException(DeployerErrorCode.DeployLockLost, "the deploy lock is no longer ours");
            }
        }

        private async Task TryRemoveAsync()
        {
            try
            {
                await _ssh.RunAsync(new RemoteCommand("rm", new[] { "-f", _lockPath }), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort only: the lock expires on its own after the TTL.
            }
        }

        private Task WriteAsync(DeployLock content, CancellationToken ct) =>
            _fs.WriteAtomicAsync(_lockPath, new UTF8Encoding(false).GetBytes(content.ToJson()), "0600", _ownerUid, _ownerGid, ct);

        private static DateTime Truncate(DateTime utc) => new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }

    /// <summary>Not thread-safe: call renew and release from one flow, never from a parallel timer.</summary>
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

        /// <summary>Extends the lock at every phase boundary.</summary>
        public async Task RenewAsync(CancellationToken ct)
        {
            _current = await _service.RenewAsync(_current, ct).ConfigureAwait(false);
            _lastRenew = _service.Now();
        }

        /// <summary>Extends the lock only when the renew interval has passed (every 5 minutes during P4).</summary>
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
