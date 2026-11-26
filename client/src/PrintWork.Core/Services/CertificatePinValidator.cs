using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PrintWork.Core.Services
{
    public static class CertificatePinValidator
    {
        private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
        private const string IsrgRootX1 = "96BCEC06264976F37460779ACF28C5A7CFE8A3C0AAE11A8FFCEE05C0BDDF08C6";
        private const string IsrgRootX2 = "69729B8E15A86EFC177A57AFB7171DFC64ADD28C2FCA8CF1507E34453CCB1470";

        public static string ComputeCertificateSha256Hex(X509Certificate cert)
        {
            byte[] der = cert.GetRawCertData();
            return ComputeSha256Hex(der, 0, der.Length);
        }

        public static string ComputeSpkiSha256Hex(X509Certificate cert)
        {
            byte[] der = cert.GetRawCertData();
            int offset = 0;
            if (!TryReadDer(der, ref offset, der.Length, out byte tag, out int certificateStart, out int certificateEnd) ||
                tag != 0x30 || offset != der.Length)
            {
                throw new CryptographicException("Invalid DER certificate.");
            }

            offset = certificateStart;
            if (!TryReadDer(der, ref offset, certificateEnd, out tag, out int tbsStart, out int tbsEnd) || tag != 0x30)
            {
                throw new CryptographicException("Invalid DER certificate body.");
            }

            offset = tbsStart;
            if (offset < tbsEnd && der[offset] == 0xa0 &&
                !TryReadDer(der, ref offset, tbsEnd, out _, out _, out _))
            {
                throw new CryptographicException("Invalid DER certificate version.");
            }

            foreach (byte fieldTag in new byte[] { 0x02, 0x30, 0x30, 0x30, 0x30 })
            {
                if (!TryReadDer(der, ref offset, tbsEnd, out tag, out _, out _) || tag != fieldTag)
                {
                    throw new CryptographicException("Invalid DER certificate fields.");
                }
            }

            int spkiStart = offset;
            if (!TryReadDer(der, ref offset, tbsEnd, out tag, out _, out _) || tag != 0x30)
            {
                throw new CryptographicException("Invalid DER subject public key info.");
            }

            return ComputeSha256Hex(der, spkiStart, offset - spkiStart);
        }

        private static string ComputeSha256Hex(byte[] bytes, int offset, int count)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes, offset, count)).Replace("-", string.Empty);
        }

        public static bool ValidateCertificate(TrustedEndpoint endpoint, X509Certificate? cert, X509Chain? offeredChain)
        {
            if (cert is null)
            {
                return false;
            }

            try
            {
                using var leaf = new X509Certificate2(cert);
                DateTime now = DateTime.UtcNow;
                if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime() ||
                    !HasServerAuthenticationPurpose(leaf) || !MatchesDnsSubjectAlternateName(leaf, endpoint.ExpectedDnsName))
                {
                    return false;
                }

                bool matchedPin = endpoint.Pins.Any(pin => FixedTimeAsciiEquals(pin.Value, pin.Type == "spki_sha256"
                    ? ComputeSpkiSha256Hex(leaf)
                    : ComputeCertificateSha256Hex(leaf)));
                if (endpoint.Pins.Count != 0 && !matchedPin)
                {
                    return false;
                }

                bool isFunnel = endpoint.Origin.DnsSafeHost.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase);
                return (matchedPin && !isFunnel) || HasTrustedPublicChain(leaf, offeredChain);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        internal static WebRequestHandler CreatePinnedHandler(ITrustedEndpointCatalog catalog)
        {
            return new WebRequestHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ServerCertificateValidationCallback = (sender, cert, chain, _) =>
                {
                    Uri? uri = (sender as WebRequest)?.RequestUri;
                    if (uri is null)
                    {
                        return false;
                    }

                    TrustedEndpoint? endpoint = catalog.Endpoints.FirstOrDefault(
                        candidate => RouteSelector.SameOrigin(candidate.Origin, uri));
                    return endpoint != null && ValidateCertificate(endpoint, cert, chain);
                },
            };
        }

        private static bool HasTrustedPublicChain(X509Certificate2 leaf, X509Chain? offeredChain)
        {
            using var verified = new X509Chain(true);
            verified.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            verified.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromMilliseconds(500);
            verified.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuth));
            if (offeredChain != null)
            {
                foreach (X509ChainElement element in offeredChain.ChainElements)
                {
                    verified.ChainPolicy.ExtraStore.Add(element.Certificate);
                }
            }

            if (!verified.Build(leaf) || verified.ChainElements.Count == 0)
            {
                return false;
            }

            string root = ComputeCertificateSha256Hex(verified.ChainElements[verified.ChainElements.Count - 1].Certificate);
            return root == IsrgRootX1 || root == IsrgRootX2;
        }

        private static bool HasServerAuthenticationPurpose(X509Certificate2 leaf)
        {
            X509Extension? eku = leaf.Extensions["2.5.29.37"];
            return eku != null && new X509EnhancedKeyUsageExtension(eku, eku.Critical)
                .EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == ServerAuth);
        }

        private static bool MatchesDnsSubjectAlternateName(X509Certificate2 leaf, string expectedDnsName)
        {
            X509Extension? alternativeName = leaf.Extensions["2.5.29.17"];
            if (alternativeName is null)
            {
                return false;
            }

            byte[] der = alternativeName.RawData;
            int offset = 0;
            if (!TryReadDer(der, ref offset, der.Length, out byte tag, out int contents, out int end) ||
                tag != 0x30 || offset != der.Length)
            {
                return false;
            }

            bool matched = false;
            offset = contents;
            while (offset < end)
            {
                if (!TryReadDer(der, ref offset, end, out tag, out int start, out int nameEnd))
                {
                    return false;
                }

                if (tag != 0x82)
                {
                    continue;
                }

                string dns = Encoding.ASCII.GetString(der, start, nameEnd - start);
                int dot = expectedDnsName.IndexOf('.');
                matched |= string.Equals(dns, expectedDnsName, StringComparison.OrdinalIgnoreCase) ||
                    (dns.StartsWith("*.", StringComparison.Ordinal) && dot > 0 &&
                    string.Equals(dns.Substring(1), expectedDnsName.Substring(dot), StringComparison.OrdinalIgnoreCase));
            }

            return matched;
        }

        private static bool TryReadDer(byte[] bytes, ref int offset, int end, out byte tag, out int start, out int next)
        {
            tag = 0;
            start = 0;
            next = 0;
            if (end - offset < 2)
            {
                return false;
            }

            tag = bytes[offset++];
            int length = bytes[offset++];
            if ((length & 0x80) != 0)
            {
                int lengthBytes = length & 0x7f;
                if (lengthBytes == 0 || lengthBytes > 3 || end - offset < lengthBytes)
                {
                    return false;
                }

                length = 0;
                for (int index = 0; index < lengthBytes; index++)
                {
                    length = (length << 8) | bytes[offset++];
                }
            }

            if (length > end - offset)
            {
                return false;
            }

            start = offset;
            next = offset + length;
            offset = next;
            return true;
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
