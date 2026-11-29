using System.IO;
using System.Reflection;
using System.Text;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// The compose files from deploy/ that were built into this Deployer. They are not part of the signed release packages, so the
    /// Deployer carries the copy that matches its own version (the NAS gets them with LF line endings).
    /// </summary>
    public static class EmbeddedCompose
    {
        private const string BaseResource = "PrintWork.Deployer.Remote.compose.base.yml";
        private const string ProductionResource = "PrintWork.Deployer.Remote.compose.production.yml";

        public static string Base => Read(BaseResource);

        public static string Production => Read(ProductionResource);

        private static string Read(string resource)
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
            if (stream is null)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the compose file is not built into this Deployer");
            }

            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            return reader.ReadToEnd().Replace("\r\n", "\n");
        }
    }
}
