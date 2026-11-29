using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public interface ISshSession
    {
        Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct);

        Task UploadAsync(string localPath, string remotePath, CancellationToken ct);

        Task<string> ReadAllTextAsync(string remotePath, CancellationToken ct);
    }
}
