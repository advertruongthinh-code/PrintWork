using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public interface IServerProbe
    {
        Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct);

        Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct);

        /// <summary>
        /// Logs in with the approved manager canary account, verifies GET /api/admin/role-mapping matches the P3/P5
        /// revision, canonical hash and entry count, and always closes the session in finally.
        /// </summary>
        Task<AdminRoleMappingProbeResult> VerifyAdminRoleMappingAsync(
            CanaryAccount account,
            RoleMappingExpectation expectation,
            CancellationToken ct);

        Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct);
    }
}
