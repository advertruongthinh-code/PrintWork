using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Tests
{
    /// <summary>Serves package bytes from memory; the manifest and the version list are not part of what these tests exercise.</summary>
    internal sealed class FakePackageSource : IPackageSource
    {
        public Dictionary<string, byte[]> Packages { get; } = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        public List<string> Opened { get; } = new List<string>();

        public Task<IReadOnlyList<ReleaseInfo>> ListVersionsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<string> GetManifestJsonAsync(string version, CancellationToken ct) => throw new NotSupportedException();

        public Task<Stream> OpenPackageAsync(string version, string name, CancellationToken ct)
        {
            Opened.Add(name);
            return Task.FromResult<Stream>(new MemoryStream(Packages[name], false));
        }
    }
}
