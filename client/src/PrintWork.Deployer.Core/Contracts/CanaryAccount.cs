using System;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>AD account used for the login canary. The password stays in memory only and is never printed.</summary>
    public sealed class CanaryAccount
    {
        public CanaryAccount(string username, string password)
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new ArgumentException("username is required", nameof(username));
            }

            Username = username;
            Password = password ?? throw new ArgumentNullException(nameof(password));
        }

        public string Username { get; }

        public string Password { get; }

        public override string ToString() => Username + " (password redacted)";
    }
}
