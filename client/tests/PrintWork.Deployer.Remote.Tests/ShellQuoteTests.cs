using System;
using System.Collections.Generic;
using System.Text;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class ShellQuoteTests
    {
        // A small POSIX reader: what a shell would make of one quoted word. Proves the quoting round-trips for hostile text.
        private static string Unquote(string quoted)
        {
            var sb = new StringBuilder();
            int i = 0;
            while (i < quoted.Length)
            {
                char c = quoted[i];
                if (c == '\'')
                {
                    int end = quoted.IndexOf('\'', i + 1);
                    Assert.True(end > 0, "unterminated quote");
                    sb.Append(quoted, i + 1, end - i - 1);
                    i = end + 1;
                }
                else if (c == '\\')
                {
                    Assert.True(i + 1 < quoted.Length, "dangling backslash");
                    sb.Append(quoted[i + 1]);
                    i += 2;
                }
                else
                {
                    Assert.DoesNotContain(c, " \t\n;&|<>()$\u0060\"*?[]#~{}!");
                    sb.Append(c);
                    i++;
                }
            }

            return sb.ToString();
        }

        [Theory]
        [InlineData("plain", "plain")]
        [InlineData("/volume1/Setup/PrintWork", "/volume1/Setup/PrintWork")]
        [InlineData("a-b_c.d=e:f,g@h%i+j", "a-b_c.d=e:f,g@h%i+j")]
        [InlineData("", "''")]
        [InlineData("two words", "'two words'")]
        [InlineData("it's", "'it'\\''s'")]
        public void Known_values_quote_as_expected(string value, string expected)
        {
            Assert.Equal(expected, ShellQuote.Quote(value));
        }

        [Theory]
        [InlineData("'")]
        [InlineData("''")]
        [InlineData("a'b'c")]
        [InlineData("line1\nline2")]
        [InlineData("$(reboot)")]
        [InlineData("\u0060id\u0060")]
        [InlineData("a; rm -rf /")]
        [InlineData("a && b || c")]
        [InlineData("a | b > c < d")]
        [InlineData("\"double\" and \\back")]
        [InlineData("*?[x]~{a,b}#!")]
        [InlineData("  leading and trailing  ")]
        [InlineData("tab\there")]
        [InlineData("un\u00efc\u00f6de v\u00e0 ti\u1ebfng Vi\u1ec7t")]
        public void Hostile_text_round_trips_as_one_literal_word(string value)
        {
            Assert.Equal(value, Unquote(ShellQuote.Quote(value)));
        }

        [Fact]
        public void A_nul_character_is_refused()
        {
            Assert.Throws<ArgumentException>(() => ShellQuote.Quote("a\0b"));
        }

        [Fact]
        public void The_command_line_quotes_every_argument_and_never_the_stdin()
        {
            var cmd = new RemoteCommand("docker", new[] { "exec", "c", "sh", "-c", "echo 'x'; id" }, "SECRET-IN-STDIN");
            string line = ShellQuote.BuildLine(cmd);
            Assert.Equal("docker exec c sh -c 'echo '\\''x'\\''; id'", line);
            Assert.DoesNotContain("SECRET", line, StringComparison.Ordinal);
        }

        [Fact]
        public void An_elevated_command_reads_the_password_line_itself_so_the_command_never_sees_it()
        {
            var cmd = new RemoteCommand("synoacltool", new[] { "-get", "/volume1/x" }, null, elevate: true);
            Assert.Equal("IFS= read -r PW && printf '%s\\n' \"$PW\" | sudo -S -p '' -v && sudo -n synoacltool -get /volume1/x; exit $?", ShellQuote.BuildLine(cmd));
        }

        [Fact]
        public void The_sudo_password_is_the_first_stdin_line_and_the_command_input_follows()
        {
            var cmd = new RemoteCommand("curl", new[] { "--data-binary", "@-" }, "{\"u\":1}", elevate: true);
            Assert.Equal("adminpw\n{\"u\":1}", ShellQuote.BuildStdin(cmd, "adminpw"));
            Assert.Equal("{\"u\":1}", ShellQuote.BuildStdin(new RemoteCommand("curl", new[] { "@-" }, "{\"u\":1}"), "ignored"));
            Assert.Equal(string.Empty, ShellQuote.BuildStdin(new RemoteCommand("ls"), null));
        }

        [Theory]
        [InlineData("ab\ncd")]
        [InlineData("ab\rcd")]
        public void A_password_with_a_line_break_is_refused_so_its_tail_cannot_become_the_command_input(string password)
        {
            var cmd = new RemoteCommand("ls", null, null, elevate: true);
            Assert.Equal(DeployerErrorCode.ConfigInvalid, Assert.Throws<DeployerException>(() => ShellQuote.BuildStdin(cmd, password)).Code);
        }

        [Fact]
        public void An_elevated_command_without_a_password_is_refused()
        {
            var cmd = new RemoteCommand("ls", null, null, elevate: true);
            Assert.Equal(DeployerErrorCode.ConfigInvalid, Assert.Throws<DeployerException>(() => ShellQuote.BuildStdin(cmd, null)).Code);
        }

        [Theory]
        [InlineData("rm -rf /")]
        [InlineData("a;b")]
        [InlineData("-rf")]
        [InlineData("$(x)")]
        [InlineData("a b")]
        public void A_program_that_is_not_a_plain_name_or_path_is_refused(string program)
        {
            var cmd = new RemoteCommand(program);
            Assert.Throws<ArgumentException>(() => ShellQuote.BuildLine(cmd));
        }

        [Fact]
        public void Args_come_from_an_array_so_a_value_with_spaces_stays_one_argument()
        {
            var args = new List<string> { "a b", "c" };
            string line = ShellQuote.BuildLine(new RemoteCommand("echo", args));
            Assert.Equal("echo 'a b' c", line);
        }
    }
}
