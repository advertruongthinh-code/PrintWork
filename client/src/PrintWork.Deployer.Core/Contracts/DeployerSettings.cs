using System.Collections.Generic;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>settings.json of the Deployer on the admin PC (hand-editable, strict).</summary>
    public sealed class DeployerSettings
    {
        public const string DefaultGitHubRepo = "advertruongthinh-code/PrintWork";
        public const string DefaultSamLdbPath = "/var/packages/DirectoryServerForWindowsDomain/var/private/sam.ldb";

        public DeployerSettings(
            bool enableHighRiskFeatures,
            string gitHubRepo,
            string samLdbPath,
            IReadOnlyList<string> officeLanCidrs,
            string? externalHealthUrl)
        {
            EnableHighRiskFeatures = enableHighRiskFeatures;
            GitHubRepo = gitHubRepo;
            SamLdbPath = samLdbPath;
            OfficeLanCidrs = officeLanCidrs;
            ExternalHealthUrl = externalHealthUrl;
        }

        public static DeployerSettings Defaults { get; } =
            new DeployerSettings(false, DefaultGitHubRepo, DefaultSamLdbPath, new string[0], null);

        /// <summary>Shows the Level 3 and restore buttons; releases always default to false.</summary>
        public bool EnableHighRiskFeatures { get; }

        public string GitHubRepo { get; }

        public string SamLdbPath { get; }

        /// <summary>Office LAN ranges such as 192.168.1.0/24, for the advisory LanGuard check.</summary>
        public IReadOnlyList<string> OfficeLanCidrs { get; }

        /// <summary>Public HTTPS URL checked for external_internet; null means skip.</summary>
        public string? ExternalHealthUrl { get; }
    }
}
