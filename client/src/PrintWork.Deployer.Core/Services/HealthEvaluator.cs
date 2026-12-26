using System;
using System.Collections.Generic;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>
    /// Judges the /api/health fields field by field (never the overall status text, which is "degraded" whenever
    /// the manifest is missing). Returns the names of the fields that failed; empty means healthy.
    /// </summary>
    public static class HealthEvaluator
    {
        public static IReadOnlyList<string> Evaluate(
            HealthSnapshot health,
            DeployMode mode,
            string targetVersion,
            int expectedRoleMappingEntries,
            string? expectedDeploymentId,
            bool requireManifest,
            string? expectedRoleMappingHashPrefix = null)
        {
            if (health is null)
            {
                throw new ArgumentNullException(nameof(health));
            }

            var failed = new List<string>();
            if (!health.DbOk)
            {
                failed.Add("db_ok");
            }

            if (requireManifest && !health.ManifestOk)
            {
                failed.Add("manifest_ok");
            }

            if (health.RoleMappingLoaded != true)
            {
                failed.Add("role_mapping.loaded");
            }

            if (health.RoleMappingEntries != expectedRoleMappingEntries)
            {
                failed.Add("role_mapping.entries");
            }

            if (!string.IsNullOrWhiteSpace(expectedRoleMappingHashPrefix)
                && (string.IsNullOrWhiteSpace(health.RoleMappingHashPrefix)
                    || !string.Equals(health.RoleMappingHashPrefix, expectedRoleMappingHashPrefix, StringComparison.Ordinal)))
            {
                failed.Add("role_mapping.hash_prefix");
            }

            if (!string.Equals(health.Version, targetVersion, StringComparison.Ordinal))
            {
                failed.Add("version");
            }

            bool idKnown = !string.IsNullOrWhiteSpace(expectedDeploymentId);
            bool idMatches = idKnown && string.Equals(health.DeploymentId, expectedDeploymentId, StringComparison.Ordinal);
            if (mode == DeployMode.Bootstrap ? !idMatches : idKnown && !idMatches)
            {
                failed.Add("deployment_id");
            }

            return failed;
        }
    }
}
