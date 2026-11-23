using System;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PrintWork.Core.Services
{
    public static class CertificatePinValidator
    {
        public static string ComputeCertificateSha256Hex(X509Certificate cert)
        {
            byte[] der = cert.GetRawCertData();
            using var sha = SHA256.Create();
            byte[] digest = sha.ComputeHash(der);
            char[] chars = new char[digest.Length * 2];
            const string hex = "0123456789ABCDEF";
            for (int i = 0; i < digest.Length; i++)
            {
                byte b = digest[i];
                chars[i * 2] = hex[b >> 4];
                chars[(i * 2) + 1] = hex[b & 0x0F];
            }
            return new string(chars);
        }

        public static bool ValidateCertificate(
            string? targetAuthority,
            ClientConfig cfg,
            X509Certificate? cert,
            SslPolicyErrors sslPolicyErrors)
        {
            if (string.IsNullOrWhiteSpace(cfg.PinnedCertHost) ||
                string.IsNullOrWhiteSpace(cfg.PinnedCertSha256) ||
                string.IsNullOrWhiteSpace(targetAuthority) ||
                !string.Equals(targetAuthority!.Trim(), cfg.PinnedCertHost.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return sslPolicyErrors == SslPolicyErrors.None;
            }

            if (cert is null)
            {
                return false;
            }

            const SslPolicyErrors allowedPinnedErrors =
                SslPolicyErrors.RemoteCertificateChainErrors |
                SslPolicyErrors.RemoteCertificateNameMismatch;
            if ((sslPolicyErrors & ~allowedPinnedErrors) != SslPolicyErrors.None)
            {
                return false;
            }

            string actualSha = ComputeCertificateSha256Hex(cert);
            string[] expectedPins = cfg.PinnedCertSha256.Split(',');
            foreach (string rawPin in expectedPins)
            {
                string candidate = rawPin.Trim();
                if (candidate.Length == 64 && FixedTimeAsciiEquals(actualSha, candidate))
                {
                    return true;
                }
            }
            return false;
        }

        public static WebRequestHandler CreatePinnedHandler(LocalConfigStore configStore)
        {
            return new WebRequestHandler
            {
                AllowAutoRedirect = false,
                ServerCertificateValidationCallback = (sender, cert, _, sslPolicyErrors) =>
                {
                    string? authority = (sender as WebRequest)?.RequestUri?.Authority;
                    ClientConfig cfg = configStore.LoadConfig();
                    return ValidateCertificate(authority, cfg, cert, sslPolicyErrors);
                },
            };
        }

        private static bool FixedTimeAsciiEquals(string left, string right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }
            int diff = 0;
            for (int i = 0; i < left.Length; i++)
            {
                diff |= char.ToUpperInvariant(left[i]) ^ char.ToUpperInvariant(right[i]);
            }
            return diff == 0;
        }
    }
}
