using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    /// <summary>
    /// Runs the NAS scripts in a real sh (the one that comes with Git for Windows), quoted exactly as they go over SSH. Two tools are
    /// replaced: sync, which Windows refuses for a file that is open for reading and which a test has to make fail, and stat, because
    /// nothing belongs to root here: a folder is root's 0700 unless it holds a file named .foreign.
    /// </summary>
    public sealed class StateScriptTests : IDisposable
    {
        private readonly string _root = Path.Combine(AppContext.BaseDirectory, "sh-" + Guid.NewGuid().ToString("N"));
        private readonly string _home;
        private readonly LocalShell _ssh;
        private readonly NasLayout _layout;
        private readonly NasShell _shell;

        public StateScriptTests()
        {
            _home = Path.Combine(_root, "volume", "PrintWork");
            Directory.CreateDirectory(_home);
            string tools = Path.Combine(_root, "tools");
            Directory.CreateDirectory(tools);
            File.WriteAllText(Path.Combine(tools, "sync"),
                "#!/bin/sh\necho \"$1\" >> '" + Posix(Path.Combine(_root, "synced")) + "'\n[ ! -e '" + Posix(Path.Combine(_root, "sync-fails")) + "' ]\n");
            File.WriteAllText(Path.Combine(tools, "stat"),
                "#!/bin/sh\nu=0; [ ! -e \"$3/.foreign\" ] || u=1026\n[ \"$2\" = %u ] && echo $u || echo \"$u 700\"\n");
            _ssh = new LocalShell(tools);
            _layout = new NasLayout(Posix(_home), Posix(Path.Combine(_root, "volume")));
            _shell = new NasShell(_ssh, _layout, new RemoteCapabilities());
        }

        public void Dispose()
        {
            foreach (string file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, true);
        }

        private string State => Path.Combine(_home, "deploy-state");

        private string[] Synced => File.Exists(Path.Combine(_root, "synced")) ? File.ReadAllLines(Path.Combine(_root, "synced")) : Array.Empty<string>();

        private static string Posix(string path) => "/" + char.ToLowerInvariant(path[0]) + path.Substring(2).Replace('\\', '/');

        private static DeploymentJournalRecord Record(string completed) => new DeploymentJournalRecord(
            "0123456789abcdef0123456789abcdef", "Upgrade", StatefulNas.DeploymentId, "1.0.0", "1.1.0", new string('a', 64), "P5", completed, false,
            7, 8, true, null, null, null, null, 3, "2026-12-25T00:00:00Z");

        [Fact]
        public async Task A_journal_is_written_synced_and_read_back_and_a_newer_one_replaces_it()
        {
            var journal = new DeploymentJournal(_shell, _layout);
            await _shell.MakeStateDirectoryAsync(CancellationToken.None);
            await journal.WriteIntentAsync(Record("P3"), CancellationToken.None);
            await journal.WriteCompletedAsync(Record("P4"), CancellationToken.None);

            DeploymentJournalRecord read = Assert.Single(await journal.FindIncompleteJournalsAsync(CancellationToken.None));
            Assert.Equal(Record("P4").ToJson(), read.ToJson());
            Assert.Equal("journal-" + read.RunId + ".json", Path.GetFileName(Assert.Single(Directory.GetFiles(State))));

            // Each write syncs the new file under its temporary name first and the folder after the rename.
            Assert.Equal(4, Synced.Length);
            Assert.StartsWith(".pw-state.", Synced[0], StringComparison.Ordinal);
            Assert.Equal(".", Synced[1]);
        }

        [Fact]
        public async Task A_failing_sync_keeps_the_previous_journal_and_leaves_no_temporary_file()
        {
            var journal = new DeploymentJournal(_shell, _layout);
            await _shell.MakeStateDirectoryAsync(CancellationToken.None);
            await journal.WriteIntentAsync(Record("P3"), CancellationToken.None);
            File.WriteAllText(Path.Combine(_root, "sync-fails"), string.Empty);

            await Assert.ThrowsAsync<DeployerException>(() => journal.WriteCompletedAsync(Record("P4"), CancellationToken.None));

            Assert.Equal("P3", Assert.Single(await journal.FindIncompleteJournalsAsync(CancellationToken.None)).CompletedPhase);
            Assert.Single(Directory.GetFiles(State));
        }

        [Fact]
        public async Task A_planted_link_is_refused_as_journal_folder_and_copy_source()
        {
            string victim = Path.Combine(_root, "victim");
            File.WriteAllText(victim, "untouched");
            string journalPath = new DeploymentJournal(_shell, _layout).PathFor(Record("P3").RunId);
            await _shell.MakeStateDirectoryAsync(CancellationToken.None);
            await _ssh.LinkAsync(Posix(victim), journalPath);
            await Assert.ThrowsAsync<DeployerException>(() => new DeploymentJournal(_shell, _layout).WriteIntentAsync(Record("P3"), CancellationToken.None));

            await _ssh.LinkAsync(Posix(victim), Posix(_home) + "/linked.json");
            await Assert.ThrowsAsync<DeployerException>(() => _shell.CopyToStateAsync(Posix(_home) + "/linked.json", _layout.DeployStateDir + "/copy", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => _shell.SecureAsync(Posix(_home) + "/linked.json", "0600", 1026, 100, CancellationToken.None));
            Assert.Equal("untouched", File.ReadAllText(victim));

            Directory.Delete(State, true);
            string elsewhere = Path.Combine(_root, "elsewhere");
            Directory.CreateDirectory(elsewhere);
            await _ssh.LinkAsync(Posix(elsewhere), _layout.DeployStateDir);
            await Assert.ThrowsAsync<DeployerException>(() => new DeploymentJournal(_shell, _layout).WriteIntentAsync(Record("P3"), CancellationToken.None));
            Assert.False(await _shell.IsStateDirectoryTrustedAsync(CancellationToken.None));
            await _shell.MakeStateDirectoryAsync(CancellationToken.None);
            Assert.True(await _shell.IsStateDirectoryTrustedAsync(CancellationToken.None));
            Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
        }

        [Fact]
        public async Task A_deploy_state_of_another_account_is_moved_aside_and_nothing_in_it_is_taken_over()
        {
            Directory.CreateDirectory(State);
            File.WriteAllText(Path.Combine(State, ".foreign"), string.Empty);
            File.WriteAllText(Path.Combine(State, "journal-planted.json"), "planted");
            await Assert.ThrowsAsync<DeployerException>(() => new DeploymentJournal(_shell, _layout).WriteIntentAsync(Record("P3"), CancellationToken.None));
            Assert.Equal(2, Directory.GetFiles(State).Length);

            await _shell.MakeStateDirectoryAsync(CancellationToken.None);
            Assert.Empty(Directory.GetFileSystemEntries(State));
            string aside = Assert.Single(Directory.GetDirectories(_home, "deploy-state.before-*"));
            Assert.Matches(@"deploy-state\.before-[0-9]{8}T[0-9]{6}Z\z", aside);
            Assert.Equal("planted", File.ReadAllText(Path.Combine(aside, "journal-planted.json")));

            // Root's own folder stays where it is.
            await _shell.WriteStateFileAsync(_layout.DeployLogFile, "line\n", CancellationToken.None);
            await _shell.MakeStateDirectoryAsync(CancellationToken.None);
            Assert.Equal("line\n", File.ReadAllText(Path.Combine(State, "deploy.log")));
            Assert.Single(Directory.GetDirectories(_home, "deploy-state.before-*"));
        }

        [Fact]
        public async Task A_folder_that_is_slipped_in_after_the_move_is_not_taken_for_roots()
        {
            Directory.CreateDirectory(State);
            File.WriteAllText(Path.Combine(State, ".foreign"), string.Empty);
            File.WriteAllText(Path.Combine(_root, "tools", "mv"), "#!/bin/sh\n/usr/bin/mv \"$@\"\nmkdir '" + _layout.DeployStateDir + "'\n: > '" + _layout.DeployStateDir + "/.foreign'\n");
            await Assert.ThrowsAsync<DeployerException>(() => _shell.MakeStateDirectoryAsync(CancellationToken.None));
        }

        [Fact]
        public async Task A_source_that_becomes_a_link_after_it_was_checked_is_not_followed()
        {
            string victim = Path.Combine(_root, "victim");
            File.WriteAllText(victim, "secret");
            string source = Posix(_home) + "/source";
            File.WriteAllText(Path.Combine(_home, "source"), "own");
            File.WriteAllText(Path.Combine(_root, "tools", "mktemp"), "#!/bin/sh\nrm -f '" + source + "'\nln -s '" + Posix(victim) + "' '" + source + "'\nexec /usr/bin/mktemp \"$@\"\n");
            await Assert.ThrowsAsync<DeployerException>(() => _shell.CopyAsync(source, Posix(_home) + "/copy", "0640", 1026, 100, CancellationToken.None));
            Assert.False(File.Exists(Path.Combine(_home, "copy")));
            Assert.Equal("secret", File.ReadAllText(victim));
        }

        [Fact]
        public async Task Content_that_was_cut_off_on_the_way_never_replaces_the_file()
        {
            await _shell.MakeStateDirectoryAsync(CancellationToken.None);
            await _shell.WriteStateFileAsync(_layout.DeployLogFile, "whole\n", CancellationToken.None);
            _ssh.CutInputAfter = 3;
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => _shell.WriteStateFileAsync(_layout.DeployLogFile, "a longer text\n", CancellationToken.None));
            Assert.Contains("exit 5", ex.Message, StringComparison.Ordinal);
            Assert.Equal("whole\n", File.ReadAllText(Path.Combine(State, "deploy.log")));
        }

        [Fact]
        public async Task A_missing_deploy_state_is_reported_as_missing_and_never_made_by_a_write()
        {
            Assert.Null(await _shell.IsStateDirectoryTrustedAsync(CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => _shell.WriteStateFileAsync(_layout.DeployLogFile, "x", CancellationToken.None));
            Assert.False(Directory.Exists(State));
            await Assert.ThrowsAsync<DeployerException>(() => _shell.WriteStateFileAsync(_layout.DataDir + "/x", "x", CancellationToken.None));
        }

        [Fact]
        public async Task A_copy_and_a_move_are_synced_and_a_missing_source_or_an_existing_target_is_told_apart()
        {
            string home = Posix(_home);
            File.WriteAllText(Path.Combine(_home, "a"), "a");
            Assert.True(await _shell.CopyAsync(home + "/a", home + "/b", "0640", 1026, 100, CancellationToken.None));
            Assert.False(await _shell.CopyAsync(home + "/none", home + "/b", "0640", 1026, 100, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => _shell.MoveAsync(home + "/a", home + "/b", CancellationToken.None));
            await _shell.MoveAsync(home + "/a", home + "/c", CancellationToken.None);
            Assert.Equal(new[] { "b", "c" }, Directory.GetFiles(_home).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal));
            Assert.Equal(new[] { home, home + "/a", home }, Synced.Skip(1));

            File.WriteAllText(Path.Combine(_root, "sync-fails"), string.Empty);
            await Assert.ThrowsAsync<DeployerException>(() => _shell.CopyAsync(home + "/c", home + "/d", "0640", 1026, 100, CancellationToken.None));
            Assert.Equal(2, Directory.GetFiles(_home).Length);
        }

        [Fact]
        public async Task The_p5_config_files_are_synced_before_the_rename_and_a_failing_sync_keeps_the_old_ones()
        {
            var files = new SshRemoteFileSystem(_ssh);
            string compose = Path.Combine(_home, "docker-compose.yml");
            string environment = _layout.EnvFile;
            string token = new string('t', 24);
            await files.WriteAtomicAsync(_layout.ComposeFile, Encoding.UTF8.GetBytes("one\n"), "0644", 1026, 100, CancellationToken.None);
            await _shell.WriteEnvironmentPreservingTunnelAsync("A=1\nCLOUDFLARE_TUNNEL_TOKEN=\n", 1026, 100, CancellationToken.None);
            Assert.Equal(4, Synced.Length);
            Assert.Equal(new[] { _layout.Home, _layout.Home }, new[] { Synced[1], Synced[3] });
            Assert.All(new[] { Synced[0], Synced[2] }, s => Assert.Contains(".pw-", s, StringComparison.Ordinal));

            // The tunnel token that is already on the NAS survives the next write.
            await files.WriteAtomicAsync(environment, Encoding.UTF8.GetBytes("A=1\nCLOUDFLARE_TUNNEL_TOKEN=" + token + "\n"), "0600", 1026, 100, CancellationToken.None);
            await _shell.WriteEnvironmentPreservingTunnelAsync("A=2\nCLOUDFLARE_TUNNEL_TOKEN=\n", 1026, 100, CancellationToken.None);
            Assert.Equal("A=2\nCLOUDFLARE_TUNNEL_TOKEN=" + token + "\n", await _shell.ReadTextAsync(environment, 4096, CancellationToken.None));

            File.WriteAllText(Path.Combine(_root, "sync-fails"), string.Empty);
            await Assert.ThrowsAsync<DeployerException>(() => files.WriteAtomicAsync(_layout.ComposeFile, Encoding.UTF8.GetBytes("two\n"), "0644", 1026, 100, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => _shell.WriteEnvironmentPreservingTunnelAsync("A=3\nCLOUDFLARE_TUNNEL_TOKEN=\n", 1026, 100, CancellationToken.None));
            Assert.Equal("one\n", File.ReadAllText(compose));
            Assert.StartsWith("A=2\n", await _shell.ReadTextAsync(environment, 4096, CancellationToken.None), StringComparison.Ordinal);
            Assert.Equal(2, Directory.GetFiles(_home).Length);
        }

        [Theory]
        [InlineData("A=1\n", "")]
        [InlineData("MONTHLY_AUTO_CLOSE=\n", "")]
        [InlineData("A=1\nMONTHLY_AUTO_CLOSE=false\nB=2\n", "false")]
        [InlineData("MONTHLY_AUTO_CLOSE=true", "true")]
        [InlineData("MONTHLY_AUTO_CLOSE=false \r\n", "false")]
        [InlineData("# MONTHLY_AUTO_CLOSE=off\nMONTHLY_AUTO_CLOSE_OLD=off\n", "")]
        [InlineData("MONTHLY_AUTO_CLOSE=off\n", null)]
        [InlineData("MONTHLY_AUTO_CLOSE=False\n", null)]
        [InlineData("MONTHLY_AUTO_CLOSE=\"false\"\n", null)]
        [InlineData("MONTHLY_AUTO_CLOSE=false # note\n", null)]
        [InlineData("MONTHLY_AUTO_CLOSE: false\n", null)]
        [InlineData("export MONTHLY_AUTO_CLOSE=false\n", null)]
        [InlineData("MONTHLY_AUTO_CLOSE=false\nMONTHLY_AUTO_CLOSE=true\n", null)]
        public async Task The_automatic_closing_value_is_read_exactly_or_refused_and_nothing_else_leaves_the_nas(string content, string? expected)
        {
            Assert.Equal(string.Empty, await _shell.ReadAutoCloseAsync(CancellationToken.None));
            await new SshRemoteFileSystem(_ssh).WriteAtomicAsync(_layout.EnvFile, Encoding.UTF8.GetBytes(content), "0600", 1026, 100, CancellationToken.None);
            if (expected is not null)
            {
                Assert.Equal(expected, await _shell.ReadAutoCloseAsync(CancellationToken.None));
                return;
            }

            Assert.Equal(DeployerErrorCode.AutoCloseInvalid, (await Assert.ThrowsAsync<DeployerException>(() => _shell.ReadAutoCloseAsync(CancellationToken.None))).Code);
        }

        private sealed class LocalShell : ISshSession
        {
            private readonly string _sh;
            private readonly string _tools;

            public LocalShell(string tools)
            {
                _tools = tools;
                _sh = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';')
                    .Where(d => d.Length > 0 && d.IndexOfAny(Path.GetInvalidPathChars()) < 0)
                    .Select(d => Path.Combine(d, "git.exe")).Where(File.Exists)
                    .Select(git => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(git))!, "usr", "bin", "sh.exe"))
                    .Concat(new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "usr", "bin", "sh.exe") })
                    .FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("this test needs the sh.exe of Git for Windows");
            }

            /// <summary>Only this many characters of the input arrive, as when the connection drops.</summary>
            public int? CutInputAfter { get; set; }

            public Task LinkAsync(string target, string link) => RunAsync(new RemoteCommand("ln", new[] { "-s", target, link }), CancellationToken.None);

            public async Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct)
            {
                // The quoted line is what SshNetSession sends; sudo is left out because this account already owns the folder.
                string line = Path.Combine(Path.GetDirectoryName(_tools)!, "line.sh");
                File.WriteAllText(line, ShellQuote.BuildLine(new RemoteCommand(cmd.Program, cmd.Args)) + "\n", new UTF8Encoding(false));
                var start = new ProcessStartInfo(_sh, "\"" + line.Replace('\\', '/') + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                start.EnvironmentVariables["PATH"] = _tools + ";" + Path.GetDirectoryName(_sh);

                // Lets this shell make links without administrator rights; it still sees them as links.
                start.EnvironmentVariables["MSYS"] = "winsymlinks:sys";
                using Process p = Process.Start(start)!;
                Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                Task<string> stderr = p.StandardError.ReadToEndAsync();
                byte[] input = new UTF8Encoding(false).GetBytes(cmd.Stdin ?? string.Empty);
                p.StandardInput.BaseStream.Write(input, 0, Math.Min(input.Length, CutInputAfter ?? input.Length));
                p.StandardInput.Close();
                Assert.True(p.WaitForExit(30_000), "sh did not finish");
                return new CommandResult(p.ExitCode, await stdout, await stderr);
            }

            public Task UploadAsync(string localPath, string remotePath, CancellationToken ct) => throw new NotSupportedException();

            public Task<string> ReadAllTextAsync(string remotePath, CancellationToken ct) => throw new NotSupportedException();
        }
    }
}
