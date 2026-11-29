using System;
using System.Security.Cryptography;
using System.Text;

namespace PrintWork.Deployer.Remote.Probe
{
    /// <summary>
    /// The release signature check when only the version and the SHA-256 are known on this side (the package itself was hashed on the NAS).
    /// It must agree with UpdateService.VerifyPackageIntegrity in PrintWork.Core (payload "version:sha256", RSA PKCS#1 v1.5 with SHA-256, key of at least
    /// 3072 bits); a test compares both on the same inputs so they cannot drift apart.
    /// </summary>
    internal static class UpdateSignature
    {
        private const int MinimumRsaKeySizeBits = 3072;

        public static bool Verify(string version, string sha256Hex, string base64Signature, string publicKeyXml)
        {
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(sha256Hex) || string.IsNullOrWhiteSpace(base64Signature) || string.IsNullOrWhiteSpace(publicKeyXml))
            {
                return false;
            }

            string sha = sha256Hex.Trim().ToLowerInvariant();
            if (sha.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(sha, "\\A[0-9a-f]{64}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            {
                return false;
            }

            byte[] signature;
            try
            {
                signature = Convert.FromBase64String(base64Signature.Trim());
            }
            catch (FormatException)
            {
                return false;
            }

            byte[] payload = Encoding.UTF8.GetBytes(version.Trim() + ":" + sha);
            var csp = new CspParameters(24);
            using var rsa = new RSACryptoServiceProvider(csp) { PersistKeyInCsp = false };
            rsa.FromXmlString(publicKeyXml);
            if (rsa.KeySize < MinimumRsaKeySizeBits)
            {
                return false;
            }

            string? oid = CryptoConfig.MapNameToOID("SHA256");
            return !string.IsNullOrEmpty(oid) && rsa.VerifyData(payload, oid, signature);
        }
    }
}
