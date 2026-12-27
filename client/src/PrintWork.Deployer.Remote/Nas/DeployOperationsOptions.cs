using System;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>What one deployment run needs besides the request: the .env template, the role mapping, the secrets and the local spool folder.</summary>
    public sealed class DeployOperationsOptions
    {
        /// <summary>The .env template. Version, threshold and DEPLOYMENT_ID are filled in per run; an empty tunnel token means no tunnel container.</summary>
        public EnvSettings Env { get; set; } = new EnvSettings();

        /// <summary>The role-mapping.json to write (Bootstrap only; must be null in Upgrade mode).</summary>
        public string? RoleMappingJson { get; set; }

        /// <summary>Optional deterministic 32-hex run identifier for DeploymentJournal (tests); generated when null.</summary>
        public string? RunId { get; set; }

        /// <summary>Service passwords for Bootstrap; null makes a Bootstrap fail before anything is written.</summary>
        public NasSecrets? Secrets { get; set; }

        /// <summary>Private local folder where a package is spooled before it is checked and uploaded; the spool file is always deleted.</summary>
        public string LocalSpoolDir { get; set; } = string.Empty;

        /// <summary>Author name written into backup descriptors.</summary>
        public string CreatedBy { get; set; } = "deployer";

        /// <summary>Wait between two health checks after the container is created.</summary>
        public TimeSpan HealthPollInterval { get; set; } = TimeSpan.FromSeconds(3);

        /// <summary>How many health checks are made before the wait gives up (60 checks of 3 s is 3 minutes).</summary>
        public int HealthMaxAttempts { get; set; } = 60;

        /// <summary>The health wait also gives up after this long, so slow answers cannot outlast the planner's recovery time limit.</summary>
        public TimeSpan HealthMaxWait { get; set; } = TimeSpan.FromMinutes(4);

        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = (span, ct) => Task.Delay(span, ct);
    }
}
