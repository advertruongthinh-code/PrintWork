using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace PrintWork.Core.Services
{
    /// <summary>A LAN certificate seen during a handshake that was not trusted; shown to the user before TOFU.</summary>
    public sealed class ObservedLanCertificate
    {
        internal ObservedLanCertificate(X509Certificate2 leaf, string certSha256, string? pinnedSha256)
        {
            CertSha256 = certSha256;
            Subject = leaf.Subject;
            Issuer = leaf.Issuer;
            NotBeforeUtc = leaf.NotBefore.ToUniversalTime();
            NotAfterUtc = leaf.NotAfter.ToUniversalTime();
            PinnedSha256 = pinnedSha256;
        }

        public string CertSha256 { get; }
        public string Subject { get; }
        public string Issuer { get; }
        public DateTime NotBeforeUtc { get; }
        public DateTime NotAfterUtc { get; }

        /// <summary>Previously pinned digest when the certificate changed (lan_cert_mismatch); null for a first-time offer.</summary>
        public string? PinnedSha256 { get; }
        public bool IsMismatch => PinnedSha256 is not null;
    }

    public static class CertificatePinValidator
    {
        private const string ServerAuth = "1.3.6.1.5.5.7.3.1";

        public static bool IsLanHost(string? host) => LocalConfigStore.IsPrivateOrLocalHost(host);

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

        internal delegate bool PublicChainCheck(X509Certificate2 leaf, X509Chain? offeredChain, bool checkRevocation, out bool untrustedRoot);

        /// <summary>
        /// <paramref name="builtIn"/>: the address comes from the trusted catalog, so its name and its chain decide and nobody is asked. The chain
        /// has to end at a root that Windows trusts for the whole machine: a public one, or one that an administrator installed.
        /// Only tests pass <paramref name="publicChain"/>: an invented certificate has no such chain.
        /// </summary>
        internal static bool ValidateCertificate(TrustedEndpoint endpoint, X509Certificate? cert, X509Chain? offeredChain,
            LocalConfigStore? pinStore = null, Action<TrustedEndpoint, ObservedLanCertificate>? observeLanCertificate = null,
            Action<TrustedEndpoint>? observeUntrustedRoot = null, bool builtIn = false, PublicChainCheck? publicChain = null)
        {
            publicChain ??= HasTrustedPublicChain;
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

                if (!endpoint.IsLanRoute)
                {
                    bool trusted = publicChain(leaf, offeredChain, true, out bool untrustedRoot);
                    if (!trusted && untrustedRoot)
                    {
                        observeUntrustedRoot?.Invoke(endpoint);
                    }
                    return trusted;
                }
                if (matchedPin)
                {
                    return true;
                }
                string digest = ComputeCertificateSha256Hex(leaf);
                TofuPinEntry? pin = null;
                bool pinned = pinStore?.TryGetTofuPin(GetPinKey(endpoint.Origin), out pin) == true && pin is not null;
                bool samePin = pinned && FixedTimeAsciiEquals(pin!.CertSha256, digest);
                // The user can write the pin file, so for a built-in address a pin neither lets a certificate in nor keeps a valid renewal out.
                if (samePin && !builtIn)
                {
                    return true;
                }
                bool missingRoot = false;
                if ((builtIn || !pinned) && publicChain(leaf, offeredChain, false, out missingRoot))
                {
                    return true;
                }
                if (builtIn && missingRoot)
                {
                    observeUntrustedRoot?.Invoke(endpoint);
                    return false;
                }
                if (pinned && !samePin)
                {
                    observeLanCertificate?.Invoke(endpoint, new ObservedLanCertificate(leaf, digest, pin!.CertSha256));
                    return false;
                }
                if (builtIn)
                {
                    return false;
                }
                if (pinStore?.AllowsFirstUseTrust(endpoint.Origin.DnsSafeHost) != true)
                {
                    return false;
                }
                // Self-signed and internal-CA (Synology/AD) LAN certificates both go to the TOFU offer.
                observeLanCertificate?.Invoke(endpoint, new ObservedLanCertificate(leaf, digest, null));
                return false;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        public static string GetPinKey(Uri origin) => new UriBuilder(origin).Host + ":" +
            origin.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);

        internal static WebRequestHandler CreatePinnedHandler(ITrustedEndpointCatalog catalog,
            Func<TrustedEndpoint, X509Certificate?, X509Chain?, bool> validate)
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
                    return endpoint != null && validate(endpoint, cert, chain);
                },
            };
        }

        private static bool HasTrustedPublicChain(
            X509Certificate2 leaf, X509Chain? offeredChain, bool checkRevocation, out bool untrustedRoot)
        {
            untrustedRoot = false;
            using var verified = new X509Chain(true);
            verified.ChainPolicy.RevocationMode = checkRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
            verified.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromMilliseconds(500);
            verified.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuth));
            if (offeredChain != null)
            {
                foreach (X509ChainElement element in offeredChain.ChainElements)
                {
                    verified.ChainPolicy.ExtraStore.Add(element.Certificate);
                }
            }

            if (verified.Build(leaf) && verified.ChainElements.Count > 0)
            {
                return true;
            }
            const X509ChainStatusFlags missingTrust =
                X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain;
            untrustedRoot = verified.ChainStatus.Any(status => (status.Status & missingTrust) != 0);
            const X509ChainStatusFlags unavailable =
                X509ChainStatusFlags.OfflineRevocation | X509ChainStatusFlags.RevocationStatusUnknown;
            if (!checkRevocation || verified.ChainStatus.Length == 0 ||
                verified.ChainStatus.Any(status => (status.Status & ~unavailable) != X509ChainStatusFlags.NoError))
            {
                return false;
            }
            verified.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return verified.Build(leaf) && verified.ChainElements.Count > 0;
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

            IPAddress.TryParse(expectedDnsName, out IPAddress? expectedIp);
            bool matched = false;
            offset = contents;
            while (offset < end)
            {
                if (!TryReadDer(der, ref offset, end, out tag, out int start, out int nameEnd))
                {
                    return false;
                }

                if (expectedIp is not null)
                {
                    matched |= tag == 0x87 && der.Skip(start).Take(nameEnd - start)
                        .SequenceEqual(expectedIp.GetAddressBytes());
                    continue;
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
