namespace PrintWork.Deployer.Core.Contracts
{
    public sealed class UpdateProbeResult
    {
        public UpdateProbeResult(bool downloaded, bool sha256Matches, bool signatureValid, string? detail)
        {
            Downloaded = downloaded;
            Sha256Matches = sha256Matches;
            SignatureValid = signatureValid;
            Detail = detail;
        }

        public bool Downloaded { get; }

        public bool Sha256Matches { get; }

        public bool SignatureValid { get; }

        public string? Detail { get; }

        public bool Succeeded => Downloaded && Sha256Matches && SignatureValid;
    }
}
