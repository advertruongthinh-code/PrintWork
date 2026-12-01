using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class WizardViewModelTests
    {
        private sealed class Step : CommunityToolkit.Mvvm.ComponentModel.ObservableObject, IWizardStep
        {
            private bool _complete;

            public bool IsComplete
            {
                get => _complete;
                set => SetProperty(ref _complete, value);
            }

            public int Resets { get; private set; }

            public void Reset() => Resets++;
        }

        [Fact]
        public void When_an_earlier_step_is_withdrawn_every_later_step_is_reset()
        {
            var a = new Step { IsComplete = true };
            var b = new Step();
            var c = new Step();
            var main = new MainViewModel(new IWizardStep[] { a, b, c });
            Assert.NotNull(main);
            b.IsComplete = true;
            a.IsComplete = false;
            Assert.Equal(0, a.Resets);
            Assert.Equal(1, b.Resets);
            Assert.Equal(1, c.Resets);
        }

        [Fact]
        public async Task A_change_while_a_connect_is_in_flight_discards_its_result()
        {
            var release = new TaskCompletionSource<string>();
            var started = new TaskCompletionSource<bool>();
            ConnectViewModel vm = Connect((_, __) =>
            {
                started.SetResult(true);
                return release.Task;
            });
            Task run = vm.ConnectCommand.ExecuteAsync(null);
            await started.Task;
            vm.Host = "192.168.1.9";
            release.SetResult("OLD-NAS");
            await run;
            Assert.False(vm.IsConnected);
            Assert.Equal(string.Empty, vm.NasName);
            Assert.False(vm.IsComplete);
        }

        [Fact]
        public async Task An_unexpected_exception_shows_a_code_only_and_never_the_password()
        {
            ConnectViewModel vm = Connect((input, _) => throw new InvalidOperationException("login failed for " + input.Password));
            await vm.ConnectCommand.ExecuteAsync(null);
            Assert.Equal(nameof(DeployerErrorCode.StepFailed), vm.Status);
            Assert.DoesNotContain("secret-pass", vm.Status, StringComparison.Ordinal);
            Assert.False(vm.IsBusy);
        }

        [Fact]
        public async Task The_password_is_cleared_once_connected()
        {
            ConnectViewModel vm = Connect();
            await vm.ConnectCommand.ExecuteAsync(null);
            Assert.True(vm.IsConnected);
            Assert.Equal(string.Empty, vm.Password);
        }

        [Fact]
        public async Task A_second_connect_while_one_runs_is_ignored()
        {
            int calls = 0;
            var release = new TaskCompletionSource<string>();
            ConnectViewModel vm = Connect((_, __) =>
            {
                calls++;
                return release.Task;
            });
            Task first = vm.ConnectCommand.ExecuteAsync(null);
            Task second = vm.ConnectCommand.ExecuteAsync(null);
            release.SetResult("N");
            await Task.WhenAll(first, second);
            Assert.Equal(1, calls);
        }

        [Fact]
        public async Task Choosing_another_version_clears_the_mode_and_unknown_versions_are_refused()
        {
            var vm = new PackageViewModel(Source());
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.SelectedVersion = vm.Versions[0];
            vm.Mode = VersionPolicy.DecideMode(false, false, false);
            Assert.True(vm.IsComplete);
            vm.SelectedVersion = vm.Versions[1];
            Assert.Null(vm.Mode);
            Assert.False(vm.IsComplete);

            vm.SelectedVersion = new ReleaseInfo("9.9.9", false, DateTime.UtcNow);
            Assert.Equal(vm.Versions[1], vm.SelectedVersion);
        }

        [Fact]
        public async Task A_mode_assigned_from_the_selected_version_notification_is_kept_and_enables_next()
        {
            var connect = new Step { IsComplete = true };
            var pkg = new PackageViewModel(Source());
            var next = new Step();
            var wizard = new MainViewModel(new IWizardStep[] { connect, pkg, next });
            wizard.NextCommand.Execute(null);
            Assert.Same(pkg, wizard.Current);

            await pkg.RefreshCommand.ExecuteAsync(null);
            pkg.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(PackageViewModel.SelectedVersion) && pkg.SelectedVersion is not null)
                {
                    pkg.Mode = VersionPolicy.DecideMode(false, false, false);
                }
            };

            pkg.SelectedVersion = pkg.Versions[0];

            Assert.NotNull(pkg.Mode);
            Assert.True(pkg.IsComplete);
            Assert.True(wizard.NextCommand.CanExecute(null));
        }

        [Fact]
        public async Task A_non_deployer_exception_from_the_source_shows_a_code_only()
        {
            FakeSource s = Source();
            s.Failure = new System.Net.WebException("token=abc");
            var vm = new PackageViewModel(s);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(nameof(DeployerErrorCode.StepFailed), vm.Status);
            Assert.DoesNotContain("abc", vm.Status, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_second_deploy_while_one_runs_is_ignored_and_other_exceptions_become_a_code()
        {
            int calls = 0;
            var release = new TaskCompletionSource<DeployResult>();
            var vm = new ReviewDeployViewModel((_, __) => { calls++; return release.Task; }, () => true, _ => { });
            Task first = vm.DeployCommand.ExecuteAsync(null);
            Task second = vm.DeployCommand.ExecuteAsync(null);
            release.SetResult(Result(DeployOutcome.Succeeded));
            await Task.WhenAll(first, second);
            Assert.Equal(1, calls);

            var boom = new ReviewDeployViewModel((_, __) => throw new System.Net.Sockets.SocketException(), () => true, _ => { });
            await boom.DeployCommand.ExecuteAsync(null);
            Assert.Equal(DeployerErrorCode.StepFailed, boom.Result!.Code);
        }

        private sealed class QueueContext : SynchronizationContext
        {
            public Queue<(SendOrPostCallback, object?)> Posted { get; } = new Queue<(SendOrPostCallback, object?)>();

            public override void Post(SendOrPostCallback d, object? state) => Posted.Enqueue((d, state));
        }

        [Fact]
        public async Task Progress_is_posted_to_the_context_that_started_the_deploy()
        {
            var ctx = new QueueContext();
            SynchronizationContext? old = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(ctx);
            try
            {
                var vm = new ReviewDeployViewModel(
                    (progress, _) =>
                    {
                        progress.Report("P1");
                        return Task.FromResult(Result(DeployOutcome.Succeeded));
                    },
                    () => true,
                    _ => { });
                Task run = vm.DeployCommand.ExecuteAsync(null);
                while (ctx.Posted.Count > 0)
                {
                    (SendOrPostCallback cb, object? st) = ctx.Posted.Dequeue();
                    cb(st);
                }

                await run;
                while (ctx.Posted.Count > 0)
                {
                    (SendOrPostCallback cb, object? st) = ctx.Posted.Dequeue();
                    cb(st);
                }

                Assert.Equal(new[] { "P1" }, vm.Log.ToArray());
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(old);
            }
        }

        // ---- MainViewModel --------------------------------------------------------------------------------

        [Fact]
        public void Next_stays_off_until_the_current_step_is_complete()
        {
            var a = new Step();
            var b = new Step();
            var main = new MainViewModel(new IWizardStep[] { a, b });
            Assert.False(main.CanNext);
            Assert.False(main.NextCommand.CanExecute(null));

            a.IsComplete = true;
            Assert.True(main.CanNext);
            Assert.True(main.NextCommand.CanExecute(null));

            main.NextCommand.Execute(null);
            Assert.Equal(1, main.CurrentIndex);
            Assert.Same(b, main.Current);
            Assert.True(main.CanBack);
            Assert.False(main.CanNext);
        }

        [Fact]
        public void Back_returns_and_the_first_step_cannot_go_back()
        {
            var a = new Step { IsComplete = true };
            var main = new MainViewModel(new IWizardStep[] { a, new Step() });
            Assert.False(main.CanBack);
            main.NextCommand.Execute(null);
            main.BackCommand.Execute(null);
            Assert.Equal(0, main.CurrentIndex);
        }

        [Fact]
        public void Navigation_is_locked_while_busy_and_the_last_step_has_no_next()
        {
            var a = new Step { IsComplete = true };
            var b = new Step { IsComplete = true };
            var main = new MainViewModel(new IWizardStep[] { a, b });
            main.IsBusy = true;
            Assert.False(main.CanNext);
            main.NextCommand.Execute(null);
            Assert.Equal(0, main.CurrentIndex);

            main.IsBusy = false;
            main.NextCommand.Execute(null);
            Assert.False(main.CanNext);
            main.IsBusy = true;
            Assert.False(main.CanBack);
        }

        [Fact]
        public void A_wizard_needs_at_least_one_step()
        {
            Assert.Throws<ArgumentException>(() => new MainViewModel(new IWizardStep[0]));
        }

        // ---- ConnectViewModel -----------------------------------------------------------------------------

        private static ConnectViewModel Connect(Func<ConnectionInput, CancellationToken, Task<string>>? connect = null)
        {
            var vm = new ConnectViewModel(connect ?? ((_, __) => Task.FromResult("DS923")));
            vm.Host = "192.168.1.5";
            vm.Username = "admin";
            vm.Password = "secret-pass";
            return vm;
        }

        [Theory]
        [InlineData("", 22, "admin", "p", false)]
        [InlineData("nas.local", 0, "admin", "p", false)]
        [InlineData("nas.local", 65536, "admin", "p", false)]
        [InlineData("nas.local", 22, "", "p", false)]
        [InlineData("nas.local", 22, "admin", "", false)]
        [InlineData("bad host", 22, "admin", "p", false)]
        [InlineData("-nas", 22, "admin", "p", false)]
        [InlineData("nas.local", 22, "admin", "p", true)]
        [InlineData("192.168.1.5", 2222, "admin", "p", true)]
        public void Connect_is_offered_only_for_complete_valid_input(string host, int port, string user, string pass, bool expected)
        {
            var vm = new ConnectViewModel((_, __) => Task.FromResult("x"))
            {
                Host = host,
                Port = port,
                Username = user,
                Password = pass,
            };
            Assert.Equal(expected, vm.CanConnect);
            Assert.Equal(expected, vm.ConnectCommand.CanExecute(null));
        }

        [Fact]
        public async Task A_successful_connect_completes_the_step_and_keeps_the_nas_name()
        {
            ConnectionInput? seen = null;
            ConnectViewModel vm = Connect((input, _) =>
            {
                seen = input;
                return Task.FromResult("DS923-NAS");
            });
            await vm.ConnectCommand.ExecuteAsync(null);
            Assert.True(vm.IsConnected);
            Assert.True(vm.IsComplete);
            Assert.Equal("DS923-NAS", vm.NasName);
            Assert.Equal("admin", seen!.Username);
            Assert.Equal(22, seen.Port);
            Assert.DoesNotContain("secret-pass", seen.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task Editing_a_field_after_connecting_withdraws_the_connection()
        {
            ConnectViewModel vm = Connect();
            await vm.ConnectCommand.ExecuteAsync(null);
            Assert.True(vm.IsComplete);
            vm.Host = "192.168.1.6";
            Assert.False(vm.IsConnected);
            Assert.False(vm.IsComplete);
            Assert.Equal(string.Empty, vm.NasName);
        }

        [Fact]
        public async Task A_failed_connect_shows_the_error_code_and_does_not_complete()
        {
            ConnectViewModel vm = Connect((_, __) => throw new DeployerException(DeployerErrorCode.StepFailed, "key"));
            await vm.ConnectCommand.ExecuteAsync(null);
            Assert.False(vm.IsComplete);
            Assert.Equal(nameof(DeployerErrorCode.StepFailed), vm.Status);
            Assert.False(vm.IsBusy);
        }

        [Fact]
        public async Task Cancelling_a_connect_reports_cancelled_and_frees_the_button()
        {
            var started = new TaskCompletionSource<bool>();
            ConnectViewModel vm = Connect(async (_, ct) =>
            {
                started.SetResult(true);
                await Task.Delay(Timeout.Infinite, ct);
                return "never";
            });
            Task run = vm.ConnectCommand.ExecuteAsync(null);
            await started.Task;
            Assert.True(vm.IsBusy);
            Assert.True(vm.CancelCommand.CanExecute(null));
            vm.CancelCommand.Execute(null);
            await run;
            Assert.Equal(nameof(DeployerErrorCode.Cancelled), vm.Status);
            Assert.False(vm.IsBusy);
            Assert.False(vm.IsConnected);
        }

        // ---- PackageViewModel -----------------------------------------------------------------------------

        private sealed class FakeSource : IPackageSource
        {
            public List<ReleaseInfo> Releases { get; } = new List<ReleaseInfo>();

            public Exception? Failure { get; set; }

            public Task<IReadOnlyList<ReleaseInfo>> ListVersionsAsync(CancellationToken ct)
            {
                if (Failure is not null)
                {
                    throw Failure;
                }

                return Task.FromResult<IReadOnlyList<ReleaseInfo>>(Releases.ToArray());
            }

            public Task<string> GetManifestJsonAsync(string version, CancellationToken ct) => throw new NotSupportedException();

            public Task<Stream> OpenPackageAsync(string version, string name, CancellationToken ct) => throw new NotSupportedException();
        }

        private static FakeSource Source()
        {
            var s = new FakeSource();
            s.Releases.Add(new ReleaseInfo("1.0.0", false, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
            s.Releases.Add(new ReleaseInfo("1.2.0-rc.1", true, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)));
            s.Releases.Add(new ReleaseInfo("1.1.0", false, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)));
            return s;
        }

        [Fact]
        public async Task Versions_are_newest_first_and_release_candidates_stay_hidden_until_asked()
        {
            var vm = new PackageViewModel(Source());
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(new[] { "1.1.0", "1.0.0" }, vm.Versions.Select(v => v.Version).ToArray());
            vm.ShowPrereleases = true;
            Assert.Equal(new[] { "1.2.0-rc.1", "1.1.0", "1.0.0" }, vm.Versions.Select(v => v.Version).ToArray());
        }

        [Fact]
        public async Task A_selected_release_candidate_is_dropped_when_the_filter_hides_it()
        {
            var vm = new PackageViewModel(Source());
            vm.ShowPrereleases = true;
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.SelectedVersion = vm.Versions.First(v => v.IsPrerelease);
            vm.ShowPrereleases = false;
            Assert.Null(vm.SelectedVersion);
        }

        [Fact]
        public async Task The_package_step_needs_both_a_version_and_a_mode()
        {
            var vm = new PackageViewModel(Source());
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.SelectedVersion = vm.Versions[0];
            Assert.False(vm.IsComplete);
            vm.Mode = VersionPolicy.DecideMode(false, false, false);
            Assert.True(vm.IsComplete);
            Assert.Equal(DeployMode.Bootstrap, vm.Mode!.Mode);
        }

        [Fact]
        public async Task A_source_failure_shows_the_code_and_clears_the_list()
        {
            FakeSource s = Source();
            var vm = new PackageViewModel(s);
            await vm.RefreshCommand.ExecuteAsync(null);
            s.Failure = new DeployerException(DeployerErrorCode.ManifestInvalid, "rate limit");
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Empty(vm.Versions);
            Assert.Equal(nameof(DeployerErrorCode.ManifestInvalid), vm.Status);
        }

        // ---- ReviewDeployViewModel ------------------------------------------------------------------------

        private static DeployResult Result(DeployOutcome outcome) =>
            new DeployResult(outcome, DeployPhase.P10, null, null, null, null, null, null);

        [Fact]
        public async Task Deploy_logs_lines_in_order_locks_navigation_while_running_and_keeps_the_result()
        {
            var busy = new List<bool>();
            var vm = new ReviewDeployViewModel(
                (progress, _) =>
                {
                    progress.Report("P1");
                    progress.Report("P2");
                    return Task.FromResult(Result(DeployOutcome.Succeeded));
                },
                () => true,
                busy.Add);
            // With no synchronization context the progress lines are written inline and in order. Under xUnit's own context they were
            // posted to a multi-threaded queue, so the assertions below could run before them (flaky).
            SynchronizationContext? previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                await vm.DeployCommand.ExecuteAsync(null);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }

            Assert.Equal(new[] { "P1", "P2" }, vm.Log.ToArray());
            Assert.True(vm.Result!.Succeeded);
            Assert.Equal(new[] { true, false }, busy.ToArray());
            Assert.False(vm.IsRunning);
            Assert.False(vm.CanDeploy);
        }

        [Fact]
        public async Task Deploy_does_not_start_while_an_earlier_screen_is_incomplete()
        {
            bool ready = false;
            int calls = 0;
            var vm = new ReviewDeployViewModel((_, __) => { calls++; return Task.FromResult(Result(DeployOutcome.Succeeded)); }, () => ready, _ => { });
            Assert.False(vm.DeployCommand.CanExecute(null));
            await vm.DeployCommand.ExecuteAsync(null);
            Assert.Equal(0, calls);
            ready = true;
            vm.Refresh();
            Assert.True(vm.DeployCommand.CanExecute(null));
        }

        [Fact]
        public async Task A_failed_run_can_be_tried_again()
        {
            var vm = new ReviewDeployViewModel((_, __) => Task.FromResult(Result(DeployOutcome.RolledBack)), () => true, _ => { });
            await vm.DeployCommand.ExecuteAsync(null);
            Assert.Equal(DeployOutcome.RolledBack, vm.Result!.Outcome);
            Assert.True(vm.CanDeploy);
        }

        [Fact]
        public async Task An_exception_from_the_run_becomes_a_failed_result_with_its_code_and_phase()
        {
            var vm = new ReviewDeployViewModel((_, __) => throw new DeployerException(DeployerErrorCode.PreflightFailed, "x", DeployPhase.P1), () => true, _ => { });
            await vm.DeployCommand.ExecuteAsync(null);
            Assert.Equal(DeployOutcome.Failed, vm.Result!.Outcome);
            Assert.Equal(DeployerErrorCode.PreflightFailed, vm.Result.Code);
            Assert.Equal(DeployPhase.P1, vm.Result.LastPhase);
            Assert.False(vm.IsRunning);
        }

        [Fact]
        public async Task Cancel_stops_the_run_and_reports_cancelled()
        {
            var started = new TaskCompletionSource<bool>();
            var vm = new ReviewDeployViewModel(
                async (_, ct) =>
                {
                    started.SetResult(true);
                    await Task.Delay(Timeout.Infinite, ct);
                    return Result(DeployOutcome.Succeeded);
                },
                () => true,
                _ => { });
            Task run = vm.DeployCommand.ExecuteAsync(null);
            await started.Task;
            Assert.True(vm.CancelCommand.CanExecute(null));
            vm.CancelCommand.Execute(null);
            await run;
            Assert.Equal(DeployerErrorCode.Cancelled, vm.Result!.Code);
            Assert.False(vm.IsRunning);
        }
    }
}
