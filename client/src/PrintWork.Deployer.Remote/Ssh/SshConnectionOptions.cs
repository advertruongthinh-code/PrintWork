using System;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Ssh
{
    /// <summary>
    /// Where and how to connect. The password is the administrator password: it logs in and answers sudo. ToString never shows it.
    /// </summary>
    public sealed class SshConnectionOptions
    {
        private static readonly Regex HostPattern = new Regex(@"\A[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant);
        private static readonly Regex UserPattern = new Regex(@"\A[A-Za-z0-9_][A-Za-z0-9_.@\\-]{0,63}\z", RegexOptions.CultureInvariant);

        public SshConnectionOptions(string host, int port, string username, string password)
        {
            if (host is null || !HostPattern.IsMatch(host))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "the NAS address is not valid");
            }

            if (port < 1 || port > 65535)
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "the SSH port is not valid");
            }

            if (username is null || !UserPattern.IsMatch(username))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "the SSH account name is not valid");
            }

            if (string.IsNullOrEmpty(password) || password.IndexOf('\0') >= 0 || password.IndexOf('\n') >= 0 || password.IndexOf('\r') >= 0)
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "the administrator password is required");
            }

            Host = host;
            Port = port;
            Username = username;
            Password = password;
        }

        public string Host { get; }

        public int Port { get; }

        public string Username { get; }

        public string Password { get; }

        public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(20);

        /// <summary>Longest a single command may run (a docker load of a large image is the slow case).</summary>
        public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromMinutes(15);

        public override string ToString() => Username + "@" + Host + ":" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
