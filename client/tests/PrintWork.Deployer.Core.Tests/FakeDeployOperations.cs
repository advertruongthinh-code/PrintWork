using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.Services.Abstractions;

namespace PrintWork.Deployer.Core.Tests
{
    /// <summary>NAS actions and server probe in one fake; every call is recorded in order in Calls.</summary>
    internal sealed class FakeDeploy : IDeployOperations, IServerProbe
    {
        public List<string> Calls { get; } = new List<string>();

        /// <summary>Method name to exception; each entry fires once, on the first call of that name.</summary>
        public Dictionary<string, Exception> Fail { get; } = new Dictionary<string, Exception>(StringComparer.Ordinal);

        /// <summary>Runs at the start of every call with its name.</summary>
        public Action<string>? OnCall { get; set; }

        public CheckReport PreflightReport { get; set; } = CheckReport.Ok;

        public CheckReport ProbeReport { get; set; } = CheckReport.Ok;

        public CheckReport WorkshopReport { get; set; } = CheckReport.Ok;

        public bool ImageNewlyLoaded { get; set; } = true;

        public string BootstrapId { get; set; } = "11111111-2222-4333-8444-555555555555";

        public DeploySnapshot Snapshot { get; set; } = new DeploySnapshot("20261129T030000Z", "printwork-db-1.0.0-s5-20261129T030000Z.sqlite", true, true);

        /// <summary>Health answers for office_lan, in call order; the last one repeats.</summary>
        public List<HealthSnapshot> OfficeHealth { get; } = new List<HealthSnapshot>();

        public Func<NetworkZone, HealthSnapshot>? OtherZoneHealth { get; set; }

        public Queue<CanaryResult> CanaryResults { get; } = new Queue<CanaryResult>();

        public UpdateProbeResult Update { get; set; } = new UpdateProbeResult(true, true, true, null);

        public Action? BeforeKeepAlive { get; set; }

        public string? PublishedMin { get; private set; }

        public List<string> SetMinValues { get; } = new List<string>();

        public DeploySnapshot? RestoredManifestSnapshot { get; private set; }

        public Dictionary<string, bool> TokenCancelled { get; } = new Dictionary<string, bool>(StringComparer.Ordinal);

        public DeployResult? SavedResult { get; private set; }

        private int _officeHealthCalls;

        private Task Step(string name, CancellationToken ct = default(CancellationToken))
        {
            Calls.Add(name);
            OnCall?.Invoke(name);
            TokenCancelled[name] = ct.IsCancellationRequested;
            if (Fail.TryGetValue(name, out Exception? ex))
            {
                Fail.Remove(name);
                throw ex;
            }

            return Task.CompletedTask;
        }

        public async Task<CheckReport> PreflightAsync(DeployRequest request, CancellationToken ct)
        {
            await Step(nameof(PreflightAsync), ct);
            return PreflightReport;
        }

        public async Task<DeploySnapshot> BackUpAsync(DeployRequest request, CancellationToken ct)
        {
            await Step(nameof(BackUpAsync), ct);
            return Snapshot;
        }

        public async Task<string> PrepareBootstrapAsync(DeployRequest request, CancellationToken ct)
        {
            await Step(nameof(PrepareBootstrapAsync), ct);
            return BootstrapId;
        }

        public async Task DownloadAndVerifyPackagesAsync(DeployRequest request, Func<CancellationToken, Task> keepAlive, CancellationToken ct)
        {
            await Step(nameof(DownloadAndVerifyPackagesAsync), ct);
            BeforeKeepAlive?.Invoke();
            await keepAlive(ct);
        }

        public async Task<ImageLoadResult> LoadImageAsync(DeployRequest request, Func<CancellationToken, Task> keepAlive, CancellationToken ct)
        {
            await Step(nameof(LoadImageAsync), ct);
            return new ImageLoadResult(ImageNewlyLoaded);
        }

        public async Task<CheckReport> ProbePermissionsAsync(DeployRequest request, CancellationToken ct)
        {
            await Step(nameof(ProbePermissionsAsync), ct);
            return ProbeReport;
        }

        public Task WriteConfigAsync(DeployRequest request, DeploySnapshot? snapshot, CancellationToken ct) =>
            Step(nameof(WriteConfigAsync), ct);

        public Task StartNewVersionAsync(DeployRequest request, CancellationToken ct) =>
            Step(nameof(StartNewVersionAsync), ct);

        public async Task PublishClientPackageAsync(DeployRequest request, string minSupportedVersion, CancellationToken ct)
        {
            await Step(nameof(PublishClientPackageAsync), ct);
            PublishedMin = minSupportedVersion;
        }

        public async Task<CheckReport> CheckWorkshopNasAsync(DeployRequest request, CancellationToken ct)
        {
            await Step(nameof(CheckWorkshopNasAsync), ct);
            return WorkshopReport;
        }

        public async Task SetMinSupportedVersionAsync(string version, CancellationToken ct)
        {
            await Step(nameof(SetMinSupportedVersionAsync), ct);
            SetMinValues.Add(version);
        }

        public Task UnloadImageAsync(DeployRequest request, CancellationToken ct) => Step(nameof(UnloadImageAsync), ct);

        public Task RestoreConfigAsync(DeployRequest request, DeploySnapshot snapshot, CancellationToken ct) =>
            Step(nameof(RestoreConfigAsync), ct);

        public Task RollBackToPreviousAsync(DeployRequest request, DeploySnapshot snapshot, CancellationToken ct) =>
            Step(nameof(RollBackToPreviousAsync), ct);

        public Task RemoveNewContainerAsync(DeployRequest request, CancellationToken ct) =>
            Step(nameof(RemoveNewContainerAsync), ct);

        public async Task RestoreReleaseManifestAsync(DeploySnapshot? snapshot, CancellationToken ct)
        {
            await Step(nameof(RestoreReleaseManifestAsync), ct);
            RestoredManifestSnapshot = snapshot;
        }

        public Task CleanTempAsync(CancellationToken ct) => Step(nameof(CleanTempAsync), ct);

        public async Task SaveFinalStateAsync(DeployResult result, CancellationToken ct)
        {
            SavedResult = result;
            await Step(nameof(SaveFinalStateAsync), ct);
        }

        public async Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct)
        {
            await Step("GetHealth:" + zone, ct);
            if (zone == NetworkZone.OfficeLan)
            {
                int i = Math.Min(_officeHealthCalls++, OfficeHealth.Count - 1);
                return OfficeHealth[i];
            }

            if (OtherZoneHealth is null)
            {
                throw new InvalidOperationException("no health fake for " + zone);
            }

            return OtherZoneHealth(zone);
        }

        public async Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct)
        {
            await Step("LoginCanary", ct);
            return CanaryResults.Count > 0 ? CanaryResults.Dequeue() : new CanaryResult(true, "manager", null);
        }

        public async Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct)
        {
            await Step("TryDownload:" + zone, ct);
            return Update;
        }
    }
}
