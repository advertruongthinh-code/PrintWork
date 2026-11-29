using System.IO;
using System.Text;
using System.Text.Json;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>Rewrites min_supported_version in a release-manifest.json and keeps every other field as it is.</summary>
    public static class ReleaseManifestEditor
    {
        /// <summary>The value never exceeds latest_version; a missing field is added. The result ends with one line feed.</summary>
        public static byte[] WithMinSupportedVersion(string json, PrintWorkSemVer wanted) => Rewrite(json, wanted);

        private static byte[] Rewrite(string json, PrintWorkSemVer wanted)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the release manifest is not a JSON object");
                }

                if (!doc.RootElement.TryGetProperty("latest_version", out JsonElement latest)
                    || latest.ValueKind != JsonValueKind.String
                    || !PrintWorkSemVer.TryParse(latest.GetString(), out PrintWorkSemVer? latestVersion)
                    || latestVersion is null)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the release manifest has no valid latest_version");
                }

                if (wanted.CompareTo(latestVersion) > 0)
                {
                    throw new DeployerException(DeployerErrorCode.VersionInvalid, "min_supported_version cannot exceed latest_version");
                }

                using var stream = new MemoryStream();
                using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
                {
                    w.WriteStartObject();
                    bool written = false;
                    foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                    {
                        if (p.NameEquals("min_supported_version"))
                        {
                            w.WriteString("min_supported_version", wanted.Raw);
                            written = true;
                        }
                        else
                        {
                            p.WriteTo(w);
                        }
                    }

                    if (!written)
                    {
                        w.WriteString("min_supported_version", wanted.Raw);
                    }

                    w.WriteEndObject();
                }

                return new UTF8Encoding(false).GetBytes(new UTF8Encoding(false).GetString(stream.ToArray()) + "\n");
            }
            catch (JsonException)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the release manifest is not valid JSON");
            }
        }
    }
}
