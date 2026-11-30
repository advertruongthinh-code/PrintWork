using System;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class DeployLockTests
    {
        private const string Path = "/volume1/PrintWork/deploy.lock";
        private DateTime _now = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

        private DeployLockService Service(FakeNas nas, string user = "admin", int pid = 1) =>
            new DeployLockService(nas, Path, "pc1", user, pid, () => _now);

        private static Task<DeployerException> Fails(Func<Task> action) =>
            Assert.ThrowsAsync<DeployerException>(action);

        [Fact]
        public async Task A_lease_change_uses_one_elevated_compare_and_swap()
        {
            var nas = new FakeNas();
            await Service(nas).AcquireAsync(CancellationToken.None);
            Assert.Contains(nas.LeaseCommands, cmd => cmd.Elevate && cmd.Args.Count == 6 && cmd.Args[3] == Path && cmd.Args[4] == "missing");
        }

        [Fact]
        public async Task Acquire_on_a_free_nas_writes_a_lock_that_expires_in_thirty_minutes()
        {
            var nas = new FakeNas();
            DeployLockHandle handle = await Service(nas).AcquireAsync(CancellationToken.None);
            Assert.Equal(_now.AddMinutes(30), handle.ExpiresUtc);
            Assert.True(nas.Files.ContainsKey(Path));
        }

        [Fact]
        public async Task A_live_lock_of_someone_else_stops_the_deployment()
        {
            var nas = new FakeNas();
            await Service(nas, "other", 9).AcquireAsync(CancellationToken.None);
            _now = _now.AddMinutes(29);
            DeployerException ex = await Fails(() => Service(nas).AcquireAsync(CancellationToken.None));
            Assert.Equal(DeployerErrorCode.DeployLockHeld, ex.Code);
            Assert.Equal(DeployPhase.P2, ex.Phase);
        }

        [Fact]
        public async Task An_expired_lock_is_taken_over_even_if_the_pid_looks_alive()
        {
            var nas = new FakeNas();
            await Service(nas, "other", 9).AcquireAsync(CancellationToken.None);
            _now = _now.AddMinutes(31);
            DeployLockHandle handle = await Service(nas).AcquireAsync(CancellationToken.None);
            Assert.Equal(_now.AddMinutes(30), handle.ExpiresUtc);
        }

        [Fact]
        public async Task A_damaged_lock_is_never_treated_as_free()
        {
            var nas = new FakeNas();
            nas.Files[Path] = "garbage";
            DeployerException ex = await Fails(() => Service(nas).AcquireAsync(CancellationToken.None));
            Assert.Equal(DeployerErrorCode.DeployLockHeld, ex.Code);
        }

        [Fact]
        public async Task Losing_the_race_does_not_overwrite_the_other_lock()
        {
            var nas = new FakeNas();
            var other = new DeployLock("pc2", "other", 5, _now.AddMilliseconds(1), _now.AddMinutes(30));
            nas.BeforeLeaseSwap = _ => nas.Files[Path] = other.ToJson();
            DeployerException ex = await Fails(() => Service(nas).AcquireAsync(CancellationToken.None));
            Assert.Equal(DeployerErrorCode.DeployLockHeld, ex.Code);
            Assert.Equal(other.ToJson(), nas.Files[Path]);
        }

        [Fact]
        public async Task Renew_extends_the_expiry_and_keeps_the_owner()
        {
            var nas = new FakeNas();
            DeployLockHandle handle = await Service(nas).AcquireAsync(CancellationToken.None);
            _now = _now.AddMinutes(10);
            await handle.RenewAsync(CancellationToken.None);
            Assert.Equal(_now.AddMinutes(30), handle.ExpiresUtc);
            DeployLock? onDisk = DeployLock.TryParse(nas.Files[Path]);
            Assert.Equal(_now.AddMinutes(30), onDisk!.ExpiresUtc);
        }

        [Fact]
        public async Task RenewIfDue_waits_for_the_five_minute_interval()
        {
            var nas = new FakeNas();
            DeployLockHandle handle = await Service(nas).AcquireAsync(CancellationToken.None);
            DateTime first = handle.ExpiresUtc;
            _now = _now.AddMinutes(4);
            await handle.RenewIfDueAsync(CancellationToken.None);
            Assert.Equal(first, handle.ExpiresUtc);
            _now = _now.AddMinutes(1);
            await handle.RenewIfDueAsync(CancellationToken.None);
            Assert.Equal(_now.AddMinutes(30), handle.ExpiresUtc);
        }

        [Fact]
        public async Task Renew_and_release_fail_when_the_lock_was_taken_over()
        {
            var nas = new FakeNas();
            DeployLockHandle handle = await Service(nas).AcquireAsync(CancellationToken.None);
            nas.Files[Path] = new DeployLock("pc2", "other", 5, _now.AddMinutes(1), _now.AddMinutes(31)).ToJson();
            Assert.Equal(DeployerErrorCode.DeployLockLost, (await Fails(() => handle.RenewAsync(CancellationToken.None))).Code);
            Assert.Equal(DeployerErrorCode.DeployLockLost, (await Fails(() => handle.ReleaseAsync(CancellationToken.None))).Code);
            Assert.True(nas.Files.ContainsKey(Path));
        }

        [Fact]
        public async Task A_failed_remove_is_reported_not_ignored()
        {
            var nas = new FakeNas();
            DeployLockHandle handle = await Service(nas).AcquireAsync(CancellationToken.None);
            nas.CommandExitCode = 1;
            await Fails(() => handle.ReleaseAsync(CancellationToken.None));
            Assert.True(nas.Files.ContainsKey(Path));
        }

        [Fact]
        public async Task An_unreadable_lease_never_allows_a_new_writer()
        {
            var nas = new FakeNas { ReadFailure = new TimeoutException("nas slow") };
            await Assert.ThrowsAsync<TimeoutException>(() => Service(nas).AcquireAsync(CancellationToken.None));
            Assert.False(nas.Files.ContainsKey(Path));
            Assert.DoesNotContain(nas.LeaseCommands, cmd => cmd.Args.Count == 6);
        }

        [Fact]
        public async Task Release_removes_only_our_own_lock()
        {
            var nas = new FakeNas();
            DeployLockHandle handle = await Service(nas).AcquireAsync(CancellationToken.None);
            await handle.ReleaseAsync(CancellationToken.None);
            Assert.False(nas.Files.ContainsKey(Path));
            Assert.Contains(nas.LeaseCommands, cmd => cmd.Args.Count == 6 && cmd.Args[5] == "release");
        }
    }
}
