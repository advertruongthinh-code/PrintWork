using System;
using System.IO;
using System.Linq;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class AdminLogTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "pw-adminlog-" + Guid.NewGuid().ToString("N"));
        private DateTime _now = new DateTime(2026, 11, 29, 3, 4, 5, DateTimeKind.Utc);

        public void Dispose()
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, true);
            }
        }

        private AdminLog Log() => new AdminLog(_dir, () => _now);

        [Fact]
        public void A_line_goes_into_the_file_of_the_utc_day_with_a_fixed_format()
        {
            Assert.True(Log().Write("INFO", "P1 started"));
            string text = File.ReadAllText(Path.Combine(_dir, "deployer-20261129.log"));
            Assert.Equal("2026-11-29T03:04:05Z INFO P1 started\n", text);
        }

        [Fact]
        public void A_new_day_starts_a_new_file()
        {
            AdminLog log = Log();
            log.Write("INFO", "a");
            _now = _now.AddDays(1);
            log.Write("WARN", "b");
            Assert.True(File.Exists(Path.Combine(_dir, "deployer-20261130.log")));
        }

        [Fact]
        public void Registered_secrets_never_reach_the_file_even_when_the_line_is_cut()
        {
            AdminLog log = Log();
            log.AddSecret("hunter2-pass");
            // The secret straddles the 1000-character cut: only masking before truncating keeps it out.
            log.Write("ERROR", new string('x', 995) + "hunter2-pass tail");
            string text = File.ReadAllText(Path.Combine(_dir, "deployer-20261129.log"));
            Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
            Assert.Contains("***", text, StringComparison.Ordinal);
        }

        [Fact]
        public void Newlines_cannot_forge_a_second_line_and_the_level_is_checked()
        {
            AdminLog log = Log();
            log.Write("INFO", "one\n2026-11-29T00:00:00Z ERROR forged");
            Assert.Single(File.ReadAllLines(Path.Combine(_dir, "deployer-20261129.log")));
            Assert.Throws<ArgumentException>(() => log.Write("DEBUG", "x"));
        }

        [Fact]
        public void A_log_that_cannot_be_written_returns_false_instead_of_throwing()
        {
            File.WriteAllText(_dir, "a file where the folder should be");
            Assert.False(Log().Write("INFO", "x"));
            File.Delete(_dir);
        }

        [Fact]
        public void Pruning_removes_only_old_deployer_logs()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, "deployer-20261001.log"), "old");
            File.WriteAllText(Path.Combine(_dir, "deployer-20261120.log"), "recent");
            File.WriteAllText(Path.Combine(_dir, "notes.txt"), "keep");
            File.WriteAllText(Path.Combine(_dir, "deployer-old.log"), "keep");
            File.WriteAllText(Path.Combine(_dir, "deployer-20261030.log"), "exactly 30 days old");
            Assert.Equal(1, Log().PruneOlderThan(30));
            Assert.Equal(new[] { "deployer-20261030.log", "deployer-20261120.log", "deployer-old.log", "notes.txt" }, Directory.GetFiles(_dir).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        }
    }
}
