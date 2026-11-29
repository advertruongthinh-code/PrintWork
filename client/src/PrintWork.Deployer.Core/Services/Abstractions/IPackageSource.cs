using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public interface IPackageSource
    {
        Task<IReadOnlyList<ReleaseInfo>> ListVersionsAsync(CancellationToken ct);

        /// <summary>
        /// Raw deploy-manifest.json text. It is deliberately not a parsed manifest: callers must pass it through
        /// ManifestVerifier.Verify, so an unverified manifest cannot reach the planners.
        /// </summary>
        Task<string> GetManifestJsonAsync(string version, CancellationToken ct);

        Task<Stream> OpenPackageAsync(string version, string name, CancellationToken ct);
    }
}
