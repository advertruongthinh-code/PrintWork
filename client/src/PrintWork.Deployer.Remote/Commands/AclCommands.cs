using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>Read-only Synology permission commands. The Deployer never writes share permissions; ACL writes belong to the confirmed standard (Lat 5).</summary>
    public sealed class AclCommands
    {
        private readonly RemoteCapabilities _caps;

        public AclCommands(RemoteCapabilities caps)
        {
            _caps = caps ?? throw new System.ArgumentNullException(nameof(caps));
        }

        public RemoteCommand GetAcl(string folder) =>
            new RemoteCommand(_caps.SynoAclToolPath, new[] { "-get", Arg.AbsolutePath(folder, "folder") }, null, _caps.ElevateSynoTools);

        public RemoteCommand GetShare(string shareName) =>
            new RemoteCommand(_caps.SynoSharePath, new[] { "--get", Arg.Name(shareName, "share") }, null, _caps.ElevateSynoTools);
    }
}
