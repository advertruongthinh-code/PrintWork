using System;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Ssh
{
    public enum HostKeyDecision
    {
        /// <summary>The key is the one on record: connect.</summary>
        Proceed,

        /// <summary>First time this host is seen: show the fingerprint and let the owner decide.</summary>
        AskOwner,

        /// <summary>A different key than on record: stop, the owner must remove the old entry first.</summary>
        Refuse,
    }

    /// <summary>What the owner is asked to trust on first use.</summary>
    public sealed class HostKeyOffer
    {
        public HostKeyOffer(string host, int port, string algorithm, string fingerprint)
        {
            Host = host;
            Port = port;
            Algorithm = algorithm;
            Fingerprint = fingerprint;
        }

        public string Host { get; }

        public int Port { get; }

        public string Algorithm { get; }

        /// <summary>SHA256:&lt;base64&gt;, the same text ssh prints.</summary>
        public string Fingerprint { get; }
    }

    public static class HostKeyGate
    {
        private static readonly Regex Base64Sha256 = new Regex(@"\A[A-Za-z0-9+/]{43}\z", RegexOptions.CultureInvariant);

        public static HostKeyDecision Decide(HostKeyStatus status)
        {
            switch (status)
            {
                case HostKeyStatus.Trusted:
                    return HostKeyDecision.Proceed;
                case HostKeyStatus.Unknown:
                    return HostKeyDecision.AskOwner;
                default:
                    return HostKeyDecision.Refuse;
            }
        }

        /// <summary>SSH.NET gives the SHA-256 fingerprint without the SHA256: prefix and without padding; the store keeps the ssh form.</summary>
        public static string FromSshNet(string fingerprintSha256)
        {
            string value = (fingerprintSha256 ?? string.Empty).Trim();
            if (value.StartsWith("SHA256:", StringComparison.Ordinal))
            {
                value = value.Substring("SHA256:".Length);
            }

            value = value.TrimEnd('=');
            if (!Base64Sha256.IsMatch(value))
            {
                throw new DeployerException(DeployerErrorCode.ConnectionFailed, "the server host key fingerprint is not valid");
            }

            return "SHA256:" + value;
        }
    }
}
