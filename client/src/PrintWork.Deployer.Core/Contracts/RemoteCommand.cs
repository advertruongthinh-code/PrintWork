using System;
using System.Collections.Generic;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>
    /// One command to run on the NAS. Secrets only travel through <see cref="Stdin"/>, never through <see cref="Args"/>.
    /// A class (not a record) so ToString can never print the stdin content.
    /// </summary>
    public sealed class RemoteCommand
    {
        public RemoteCommand(string program, IReadOnlyList<string>? args = null, string? stdin = null, bool elevate = false)
        {
            if (string.IsNullOrWhiteSpace(program))
            {
                throw new ArgumentException("program is required", nameof(program));
            }

            Program = program;
            Args = args is null ? Array.Empty<string>() : new List<string>(args).ToArray();
            Stdin = stdin;
            Elevate = elevate;
        }

        public string Program { get; }

        public IReadOnlyList<string> Args { get; }

        /// <summary>Standard input for the command; may hold a secret, so it is never logged.</summary>
        public string? Stdin { get; }

        /// <summary>Run through sudo with the administrator password supplied by the SSH layer.</summary>
        public bool Elevate { get; }

        public override string ToString() =>
            Program + " (args=" + Args.Count + ", stdin=" + (Stdin is null ? "none" : "redacted") + ", elevate=" + Elevate + ")";
    }
}
