using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// The read-only checks of a deployment (P1, the P4 permission probe and P10). They are separate from the steps that change the NAS
    /// because they use other tools (AD queries, ACL listings, the probe container) and are tested on their own.
    /// </summary>
    public interface IDeployChecks
    {
        /// <summary>P1: LAN, SSH, directory permissions, Upgrade role-mapping preservation guard, role-mapping SIDs against AD, DSM base packages.</summary>
        Task<CheckReport> PreflightAsync(DeployRequest request, CancellationToken ct);

        /// <summary>P4: FICLONE and read/write probe in a temporary container from the image this run loaded.</summary>
        Task<CheckReport> ProbePermissionsAsync(DeployRequest request, CancellationToken ct);

        /// <summary>P10: DS918+ SMB, ACL, Tailscale peer and health.</summary>
        Task<CheckReport> CheckWorkshopNasAsync(DeployRequest request, CancellationToken ct);
    }
}
