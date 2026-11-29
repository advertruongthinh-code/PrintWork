using System;

namespace PrintWork.Deployer.Core.Contracts
{
    public sealed class ReleaseInfo
    {
        public ReleaseInfo(string version, bool isPrerelease, DateTime publishedUtc)
        {
            Version = version;
            IsPrerelease = isPrerelease;
            PublishedUtc = publishedUtc;
        }

        public string Version { get; }

        public bool IsPrerelease { get; }

        public DateTime PublishedUtc { get; }
    }
}
