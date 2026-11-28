using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public sealed class ManifestVerification
    {
        public ManifestVerification(DeployManifest manifest, string payloadSha256)
        {
            Manifest = manifest;
            PayloadSha256 = payloadSha256;
        }

        public DeployManifest Manifest { get; }

        /// <summary>SHA-256 of the signing payload; stored as last_payload_sha256 once the manifest is used.</summary>
        public string PayloadSha256 { get; }
    }

    /// <summary>Verifies deploy-manifest.json: signature, replay, minimum Deployer version and package hashes.</summary>
    public sealed class ManifestVerifier
    {
        private readonly string _publicKeyXml;
        private readonly PrintWorkSemVer _deployerVersion;

        public ManifestVerifier(string publicKeyXml, PrintWorkSemVer deployerVersion)
        {
            _publicKeyXml = publicKeyXml;
            _deployerVersion = deployerVersion;
        }

        /// <summary>Verifier bound to the key pinned in PrintWork.Core.</summary>
        public static ManifestVerifier CreatePinned(PrintWorkSemVer deployerVersion) =>
            new ManifestVerifier(TrustedUpdateKeys.RsaPublicKeyXml, deployerVersion);

        public ManifestVerification Verify(string manifestJson, SeenManifest? seen)
        {
            DeployManifest manifest = DeployManifest.Parse(manifestJson);
            string payload = manifest.BuildSigningPayload();
            byte[] payloadBytes = new UTF8Encoding(false).GetBytes(payload);

            if (!SignatureMatches(payloadBytes, manifest.Signature))
            {
                throw new DeployerException(
                    DeployerErrorCode.ManifestSignatureInvalid, "deploy manifest signature does not match the pinned key");
            }

            string payloadSha = Sha256Hex(payloadBytes);

            if (seen is not null)
            {
                if (manifest.Sequence < seen.LastSequence)
                {
                    throw new DeployerException(DeployerErrorCode.ManifestReplay, "manifest sequence is lower than the last seen one");
                }

                if (manifest.Sequence == seen.LastSequence
                    && !string.Equals(payloadSha, seen.LastPayloadSha256, StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.ManifestReplay, "manifest sequence was already used for different content");
                }
            }

            if (!PrintWorkSemVer.TryParse(manifest.MinDeployerVersion, out PrintWorkSemVer? minVersion) || minVersion is null)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "min_deployer_version is not a supported version");
            }

            if (_deployerVersion.CompareTo(minVersion) < 0)
            {
                throw new DeployerException(DeployerErrorCode.DeployerTooOld, "this Deployer is older than min_deployer_version");
            }

            return new ManifestVerification(manifest, payloadSha);
        }

        /// <summary>Checks one package stream against the size and SHA-256 listed in the (already verified) manifest.</summary>
        public static void VerifyPackage(ManifestVerification verified, string packageName, Stream content)
        {
            DeployManifestPackage? entry = verified.Manifest.FindPackage(packageName);
            if (entry is null)
            {
                throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "package is not listed in the manifest");
            }

            long total = 0;
            using SHA256 sha = SHA256.Create();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = content.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > entry.Size)
                {
                    throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "package is larger than the manifest says");
                }

                sha.TransformBlock(buffer, 0, read, null, 0);
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (total != entry.Size)
            {
                throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "package size does not match the manifest");
            }

            byte[] hash = sha.Hash ?? Array.Empty<byte>();
            if (!string.Equals(ToHex(hash), entry.Sha256, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "package SHA-256 does not match the manifest");
            }
        }

        private bool SignatureMatches(byte[] payload, string signatureBase64)
        {
            byte[] signature;
            try
            {
                signature = Convert.FromBase64String(signatureBase64);
            }
            catch (FormatException)
            {
                return false;
            }

            using RSA rsa = RSA.Create();
            try
            {
                rsa.FromXmlString(_publicKeyXml);
                return rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        private static string Sha256Hex(byte[] data)
        {
            using SHA256 sha = SHA256.Create();
            return ToHex(sha.ComputeHash(data));
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
            {
                sb.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }
    }
}
