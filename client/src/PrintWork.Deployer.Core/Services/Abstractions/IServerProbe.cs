using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public interface IServerProbe
    {
        Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct);

        Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct);

        Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct);
    }
}
