namespace PrintWork.Deployer.Core.Contracts
{
    public sealed class CommandResult
    {
        public CommandResult(int exitCode, string stdout, string stderr)
        {
            ExitCode = exitCode;
            Stdout = stdout;
            Stderr = stderr;
        }

        public int ExitCode { get; }

        public string Stdout { get; }

        public string Stderr { get; }

        public bool Succeeded => ExitCode == 0;

        /// <summary>Output can contain remote data, so only the exit code is printed.</summary>
        public override string ToString() => "exit " + ExitCode;
    }
}
