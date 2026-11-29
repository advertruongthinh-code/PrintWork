using System;

namespace PrintWork.Deployer.Core.Contracts
{
    public sealed class RemoteFileInfo
    {
        public RemoteFileInfo(string name, long size, DateTime modifiedUtc, bool isDirectory)
        {
            Name = name;
            Size = size;
            ModifiedUtc = modifiedUtc;
            IsDirectory = isDirectory;
        }

        /// <summary>File or directory name without the parent path.</summary>
        public string Name { get; }

        public long Size { get; }

        public DateTime ModifiedUtc { get; }

        public bool IsDirectory { get; }
    }
}
