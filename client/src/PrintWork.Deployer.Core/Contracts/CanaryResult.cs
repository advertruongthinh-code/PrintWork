namespace PrintWork.Deployer.Core.Contracts
{
    public sealed class CanaryResult
    {
        public CanaryResult(bool loggedIn, string? role, string? errorCode)
        {
            LoggedIn = loggedIn;
            Role = role;
            ErrorCode = errorCode;
        }

        public bool LoggedIn { get; }

        /// <summary>Role code the server returned (for example manager), when the login worked.</summary>
        public string? Role { get; }

        /// <summary>Server error code when the login failed (for example ad_role_unmapped).</summary>
        public string? ErrorCode { get; }
    }
}
