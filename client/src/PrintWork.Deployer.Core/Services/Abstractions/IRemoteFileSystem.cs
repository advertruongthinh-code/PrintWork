using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public interface IRemoteFileSystem
    {
        Task<bool> ExistsAsync(string path, CancellationToken ct);

        /// <summary>Uploads to a temporary folder, then installs with the given mode and owner and renames atomically.</summary>
        Task WriteAtomicAsync(string path, byte[] content, string mode, int ownerUid, int ownerGid, CancellationToken ct);

        Task<IReadOnlyList<RemoteFileInfo>> ListAsync(string dir, CancellationToken ct);
    }
}
