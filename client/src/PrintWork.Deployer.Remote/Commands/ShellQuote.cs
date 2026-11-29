using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>
    /// The SSH exec channel takes one string, so the argument array of a RemoteCommand is POSIX-quoted here. This is the only
    /// place where an argument becomes shell text.
    /// </summary>
    public static class ShellQuote
    {
        private static readonly Regex Safe = new Regex(@"\A[A-Za-z0-9_@%+=:,./-]+\z", RegexOptions.CultureInvariant);
        private static readonly Regex ProgramPattern = new Regex(@"\A[A-Za-z0-9_./-]+\z", RegexOptions.CultureInvariant);

        public static string Quote(string value)
        {
            if (value is null)
            {
                throw new ArgumentNullException(nameof(value));
            }

            if (value.IndexOf('\0') >= 0)
            {
                throw new ArgumentException("a command argument cannot contain NUL", nameof(value));
            }

            if (value.Length == 0)
            {
                return "''";
            }

            if (Safe.IsMatch(value))
            {
                return value;
            }

            return "'" + value.Replace("'", "'\\''") + "'";
        }

        /// <summary>
        /// The command line to send. With Elevate the shell first reads the password from the first stdin line and hands it to sudo -v,
        /// then runs the command with the cached ticket. So the password line is always consumed, even when sudo would not ask for it
        /// (NOPASSWD or a fresh ticket), and never reaches the command's own stdin.
        /// </summary>
        public static string BuildLine(RemoteCommand command)
        {
            if (command is null)
            {
                throw new ArgumentNullException(nameof(command));
            }

            if (!ProgramPattern.IsMatch(command.Program) || command.Program[0] == '-')
            {
                throw new ArgumentException("program must be a plain name or path", nameof(command));
            }

            var sb = new StringBuilder();
            if (command.Elevate)
            {
                // A trailing "; exit $?" (added below) keeps sudo -n from being the last command, so the shell forks it like the first sudo and both
                // share a parent process (without a tty the sudo ticket is keyed by the parent PID). Needs a smoke test on the real DSM shell (QA step).
                sb.Append("IFS= read -r PW && printf '%s\\n' \"$PW\" | sudo -S -p '' -v && sudo -n ");
            }

            sb.Append(command.Program);
            foreach (string arg in command.Args)
            {
                sb.Append(' ').Append(Quote(arg));
            }

            if (command.Elevate)
            {
                sb.Append("; exit $?");
            }

            return sb.ToString();
        }

        /// <summary>What goes to the command's stdin: the sudo password line first (only when elevating), then the command's own input.</summary>
        public static string BuildStdin(RemoteCommand command, string? sudoPassword)
        {
            var parts = new List<string>();
            if (command.Elevate)
            {
                if (string.IsNullOrEmpty(sudoPassword))
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "an elevated command needs the administrator password");
                }

                if (sudoPassword!.IndexOf('\n') >= 0 || sudoPassword.IndexOf('\r') >= 0)
                {
                    // Only the first stdin line is the password; the rest would become the command's input.
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the administrator password cannot contain a line break");
                }

                parts.Add(sudoPassword + "\n");
            }

            if (command.Stdin is not null)
            {
                parts.Add(command.Stdin);
            }

            return string.Concat(parts);
        }
    }
}
