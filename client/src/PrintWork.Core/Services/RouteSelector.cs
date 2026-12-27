using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public interface ITrustedEndpointCatalog
    {
        IReadOnlyList<TrustedEndpoint> Endpoints { get; }
        string? Diagnostic { get; }
    }

    public sealed class TrustedEndpoint
    {
        internal TrustedEndpoint(string id, string label, Uri origin, string expectedDnsName,
            Guid expectedDeploymentId, IReadOnlyList<TrustedCertificatePin> pins)
        {
            Id = id;
            Label = label;
            Origin = origin;
            ExpectedDnsName = expectedDnsName;
            ExpectedDeploymentId = expectedDeploymentId;
            Pins = pins;
        }

        public string Id { get; }
        public string Label { get; }
        public Uri Origin { get; }
        public string ExpectedDnsName { get; }
        public Guid ExpectedDeploymentId { get; }
        public IReadOnlyList<TrustedCertificatePin> Pins { get; }
        public bool IsLanRoute => LocalConfigStore.IsPrivateOrLocalHost(Origin.DnsSafeHost);
    }

    public sealed class TrustedCertificatePin
    {
        internal TrustedCertificatePin(string type, string value)
        {
            Type = type;
            Value = value;
        }

        public string Type { get; }
        public string Value { get; }
    }

    public sealed class TrustedEndpointCatalog : ITrustedEndpointCatalog
    {
        private const int MaxCatalogBytes = 64 * 1024;
        private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

        private TrustedEndpointCatalog(int version, IReadOnlyList<TrustedEndpoint> endpoints, string? diagnostic = null)
        {
            CatalogVersion = version;
            Endpoints = endpoints;
            Diagnostic = diagnostic;
        }

        internal static TrustedEndpointCatalog Empty { get; } = new(0, Array.Empty<TrustedEndpoint>());
        public int CatalogVersion { get; }
        public IReadOnlyList<TrustedEndpoint> Endpoints { get; }
        public string? Diagnostic { get; }

        public static TrustedEndpointCatalog Load(Assembly assembly, string resourceName)
        {
            TrustedEndpointCatalog embedded;
            string? diagnostic = null;
            try
            {
                using Stream? stream = assembly.GetManifestResourceStream(resourceName);
                if (stream is null || stream.Length > MaxCatalogBytes)
                {
                    throw new InvalidDataException("Embedded endpoint catalog is missing or too large.");
                }

                using var reader = new StreamReader(stream);
                embedded = Parse(reader.ReadToEnd());
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is JsonException)
            {
                embedded = Empty;
                diagnostic = "invalid_embedded_catalog";
            }

            TrustedEndpointCatalog? machine = null;
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrWhiteSpace(programData))
            {
                string parent = Path.Combine(programData, "PrintWork");
                string path = Path.Combine(parent, "trusted-endpoints.json");
                try
                {
                    if (File.Exists(path))
                    {
                        ValidateMachinePath(programData, parent, path);
                        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (file.Length > MaxCatalogBytes)
                        {
                            throw new InvalidDataException("Machine endpoint catalog is too large.");
                        }

                        using var reader = new StreamReader(file);
                        machine = Parse(reader.ReadToEnd());
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                    ex is System.Security.SecurityException || ex is InvalidDataException || ex is JsonException)
                {
                    diagnostic = "invalid_machine_catalog";
                }
            }

            return MergeCatalogs(embedded, machine, diagnostic);
        }

        public static TrustedEndpointCatalog MergeCatalogs(
            TrustedEndpointCatalog embedded,
            TrustedEndpointCatalog? machine,
            string? embeddedDiagnostic = null)
        {
            string? diagnostic = embeddedDiagnostic;
            if (machine is not null)
            {
                bool versionAllowed = embedded.Endpoints.Count == 0
                    ? machine.CatalogVersion >= embedded.CatalogVersion
                    : machine.CatalogVersion > embedded.CatalogVersion;
                if (versionAllowed && machine.Endpoints.Count != 0)
                {
                    return machine;
                }

                diagnostic = "outdated_or_empty_machine_catalog";
            }

            return new TrustedEndpointCatalog(embedded.CatalogVersion, embedded.Endpoints,
                diagnostic ?? (embedded.Endpoints.Count == 0 ? "endpoint_catalog_empty" : null));
        }

        public static TrustedEndpointCatalog Parse(string json)
        {
            CatalogDocument? document = JsonSerializer.Deserialize<CatalogDocument>(json);
            if (document is null || document.Version < 1 || document.Endpoints is null || document.Endpoints.Count > 16)
            {
                throw new InvalidDataException("Invalid endpoint catalog.");
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var endpoints = new List<TrustedEndpoint>(document.Endpoints.Count);
            foreach (EndpointDocument endpoint in document.Endpoints)
            {
                if (endpoint is null || endpoint.Id is null || string.IsNullOrWhiteSpace(endpoint.Id) || endpoint.Id.Length > 48 ||
                    !endpoint.Id.All(ch => IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_') || !ids.Add(endpoint.Id) ||
                    endpoint.Label is null || string.IsNullOrWhiteSpace(endpoint.Label) || endpoint.Label.Length > 80 || endpoint.Label.Any(char.IsControl) ||
                    !Uri.TryCreate(endpoint.Origin, UriKind.Absolute, out Uri? origin) || origin.Scheme != Uri.UriSchemeHttps ||
                    origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0 ||
                    origin.UserInfo.Length != 0 || !origins.Add(origin.GetLeftPart(UriPartial.Authority)) ||
                    endpoint.DnsName is null || string.IsNullOrWhiteSpace(endpoint.DnsName) || endpoint.DnsName.Length > 253 ||
                    Uri.CheckHostName(endpoint.DnsName) != UriHostNameType.Dns ||
                    !endpoint.DnsName.All(ch => IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '.') ||
                    !Guid.TryParseExact(endpoint.DeploymentId, "D", out Guid deploymentId) || !IsVersion4(deploymentId) ||
                    endpoint.Pins is null || endpoint.Pins.Count > 8)
                {
                    throw new InvalidDataException("Invalid trusted endpoint entry.");
                }

                var pins = new List<TrustedCertificatePin>(endpoint.Pins.Count);
                foreach (PinDocument pin in endpoint.Pins)
                {
                    if (pin is null || (pin.Type != "spki_sha256" && pin.Type != "leaf_sha256") ||
                        pin.Value is null || pin.Value.Length != 64 || !pin.Value.All(Uri.IsHexDigit))
                    {
                        throw new InvalidDataException("Invalid trusted certificate pin.");
                    }

                    pins.Add(new TrustedCertificatePin(pin.Type, pin.Value));
                }

                endpoints.Add(new TrustedEndpoint(endpoint.Id, endpoint.Label, origin, endpoint.DnsName,
                    deploymentId, pins.AsReadOnly()));
            }
            return new TrustedEndpointCatalog(document.Version, endpoints.AsReadOnly());
        }

        private static bool IsAsciiLetterOrDigit(char ch)
            => (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9');

        internal static bool IsVersion4(Guid value)
        {
            byte[] bytes = value.ToByteArray();
            return (bytes[7] & 0xf0) == 0x40 && (bytes[8] & 0xc0) == 0x80;
        }

        private static void ValidateMachinePath(string programData, string parent, string path)
        {
            for (DirectoryInfo? directory = new DirectoryInfo(parent); directory is not null; directory = directory.Parent)
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("Endpoint catalog path crosses a reparse point.");
                }
            }

            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            {
                throw new IOException("Endpoint catalog is not a regular file.");
            }

            const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
            const FileSystemRights changes = FileSystemRights.WriteData | FileSystemRights.AppendData |
                FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            ValidateAccess(Directory.GetAccessControl(parent, sections), changes);
            ValidateAccess(File.GetAccessControl(path, sections), changes);
            ValidateAccess(Directory.GetAccessControl(programData, sections),
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership);
        }

        private static void ValidateAccess(FileSystemSecurity security, FileSystemRights forbidden)
        {
            if (!IsAdministrator(security.GetOwner(typeof(SecurityIdentifier))))
            {
                throw new UnauthorizedAccessException("Endpoint catalog path must be administrator owned.");
            }

            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow &&
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                    (rule.FileSystemRights & forbidden) != 0 && !IsAdministrator(rule.IdentityReference))
                {
                    throw new UnauthorizedAccessException("Endpoint catalog path allows non-administrator write access.");
                }
            }
        }

        private static bool IsAdministrator(IdentityReference identity)
            => Administrators.Equals(identity) || LocalSystem.Equals(identity);

        private sealed class CatalogDocument
        {
            [JsonPropertyName("catalog_version")]
            public int Version { get; set; }

            [JsonPropertyName("endpoints")]
            public List<EndpointDocument>? Endpoints { get; set; }
        }

        private sealed class EndpointDocument
        {
            [JsonPropertyName("id")]
            public string? Id { get; set; }

            [JsonPropertyName("label")]
            public string? Label { get; set; }

            [JsonPropertyName("origin")]
            public string? Origin { get; set; }

            [JsonPropertyName("expected_dns_name")]
            public string? DnsName { get; set; }

            [JsonPropertyName("expected_deployment_id")]
            public string? DeploymentId { get; set; }

            [JsonPropertyName("pins")]
            public List<PinDocument>? Pins { get; set; }
        }

        private sealed class PinDocument
        {
            [JsonPropertyName("type")]
            public string? Type { get; set; }

            [JsonPropertyName("value")]
            public string? Value { get; set; }
        }
    }

    public sealed class ConfiguredEndpointCatalog : ITrustedEndpointCatalog
    {
        private readonly LocalConfigStore _store;
        private readonly TrustedEndpointCatalog _protectedCatalog;
        private readonly object _sync = new();
        private IReadOnlyList<TrustedEndpoint> _endpoints = Array.Empty<TrustedEndpoint>();

        public ConfiguredEndpointCatalog(TrustedEndpointCatalog protectedCatalog, LocalConfigStore store)
        {
            _protectedCatalog = protectedCatalog;
            _store = store;
            _store.SetEndpointDefaults(protectedCatalog.Endpoints);
            Reload();
        }

        public IReadOnlyList<TrustedEndpoint> Endpoints => Volatile.Read(ref _endpoints);
        public string? Diagnostic => _protectedCatalog.Diagnostic;

        internal bool Reload()
        {
            lock (_sync)
            {
                IReadOnlyList<TrustedEndpoint> previous = Endpoints;
                TrustedEndpoint[] updated = _store.LoadUserEndpoints().Select(entry =>
                {
                    var origin = new Uri(entry.BaseUrl);
                    TrustedEndpoint? seed = _protectedCatalog.Endpoints.FirstOrDefault(
                        endpoint => RouteSelector.SameOrigin(endpoint.Origin, origin));
                    TrustedEndpoint? existing = previous.FirstOrDefault(endpoint => endpoint.Id == entry.Id &&
                        RouteSelector.SameOrigin(endpoint.Origin, origin));
                    string name = seed?.ExpectedDnsName ?? origin.DnsSafeHost;
                    Guid deployment = seed?.ExpectedDeploymentId ?? existing?.ExpectedDeploymentId ?? Guid.Empty;
                    return existing is not null && existing.Label == entry.Label && existing.ExpectedDeploymentId == deployment
                        ? existing
                        : new TrustedEndpoint(entry.Id, entry.Label, origin, name, deployment,
                            seed?.Pins ?? Array.Empty<TrustedCertificatePin>());
                }).ToArray();
                if (previous.SequenceEqual(updated))
                {
                    return false;
                }
                Volatile.Write(ref _endpoints, Array.AsReadOnly(updated));
                return true;
            }
        }

        internal bool IsAdministratorOrigin(Uri origin) =>
            _protectedCatalog.Endpoints.Any(endpoint => RouteSelector.SameOrigin(endpoint.Origin, origin));

        internal bool RestoreConfirmedOrigin(Uri origin, Guid deployment)
        {
            TrustedEndpoint? current = Endpoints.FirstOrDefault(endpoint => RouteSelector.SameOrigin(endpoint.Origin, origin));
            return current is not null && (current.ExpectedDeploymentId == deployment || Approve(current, deployment) is not null);
        }

        internal TrustedEndpoint? Approve(TrustedEndpoint offered, Guid deployment)
        {
            if (offered.ExpectedDeploymentId != Guid.Empty || !TrustedEndpointCatalog.IsVersion4(deployment))
            {
                return null;
            }
            lock (_sync)
            {
                TrustedEndpoint[] endpoints = Endpoints.ToArray();
                int index = Array.IndexOf(endpoints, offered);
                if (index < 0)
                {
                    return null;
                }
                var approved = new TrustedEndpoint(offered.Id, offered.Label, offered.Origin, offered.ExpectedDnsName,
                    deployment, offered.Pins);
                endpoints[index] = approved;
                Volatile.Write(ref _endpoints, Array.AsReadOnly(endpoints));
                return approved;
            }
        }
    }

    public sealed class EndpointProbeResult
    {
        internal EndpointProbeResult(TrustedEndpoint endpoint, long? roundtripMs, Guid? observedDeploymentId)
        {
            Endpoint = endpoint;
            RoundtripMs = roundtripMs;
            ObservedDeploymentId = observedDeploymentId;
        }

        public TrustedEndpoint Endpoint { get; }
        public long? RoundtripMs { get; }
        public Guid? ObservedDeploymentId { get; }
        public bool DeploymentMatches => Endpoint.ExpectedDeploymentId != Guid.Empty &&
            ObservedDeploymentId == Endpoint.ExpectedDeploymentId;
    }

    public enum ActiveTransportKind { Offline, Lan, Tunnel }

    public sealed class ActiveEndpointState
    {
        internal ActiveEndpointState(TrustedEndpoint? dataEndpoint, TrustedEndpoint? updateEndpoint,
            IReadOnlyList<EndpointProbeResult> probes)
        {
            ActiveDataEndpoint = dataEndpoint;
            ActiveUpdateEndpoint = updateEndpoint;
            Probes = probes;
        }

        public TrustedEndpoint? ActiveDataEndpoint { get; }
        public TrustedEndpoint? ActiveUpdateEndpoint { get; }
        public IReadOnlyList<EndpointProbeResult> Probes { get; }
        public ActiveTransportKind TransportKind => ActiveDataEndpoint is null ? ActiveTransportKind.Offline :
            ActiveDataEndpoint.IsLanRoute ? ActiveTransportKind.Lan : ActiveTransportKind.Tunnel;
    }

    public sealed class RouteSelector
    {
        private readonly HttpClient _http;
        private readonly ITrustedEndpointCatalog _catalog;
        private readonly object _stateLock = new();
        private long _generation;
        private ActiveEndpointState _state = new(null, null, Array.Empty<EndpointProbeResult>());

        internal RouteSelector(ITrustedEndpointCatalog catalog, HttpClient http)
        {
            _catalog = catalog;
            _http = http;
        }

        /// <summary>Test hook: how long one server may take to answer.</summary>
        internal TimeSpan ProbeTimeLimit { get; set; } = TimeSpan.FromMilliseconds(1200);

        public IReadOnlyList<TrustedEndpoint> Endpoints => _catalog.Endpoints;
        public bool IsConfigured => Endpoints.Count != 0;
        public string? CatalogDiagnostic => _catalog.Diagnostic;
        public ActiveEndpointState State => Volatile.Read(ref _state);
        public ActiveTransportKind ActiveTransportKind => State.TransportKind;
        public event EventHandler? ActiveTransportChanged;

        public TrustedEndpoint? GetEndpoint(Uri requestUri)
            => Endpoints.FirstOrDefault(endpoint => SameOrigin(endpoint.Origin, requestUri));

        internal static bool SameOrigin(Uri left, Uri right)
            => string.Equals(left.GetLeftPart(UriPartial.Authority), right.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase);

        internal Task<ActiveEndpointState> RefreshAsync(string? selectedId, Guid? sessionDeploymentId,
            CancellationToken ct, bool requireSelected = false)
            => RefreshCoreAsync(selectedId, sessionDeploymentId, ct, requireSelected);

        internal Task<EndpointProbeResult[]> ProbeRecoveryRoutesAsync(IEnumerable<TrustedEndpoint> candidates,
            CancellationToken ct)
            => Task.WhenAll(candidates.Select(endpoint => ProbeAsync(endpoint, ct)));

        private async Task<ActiveEndpointState> RefreshCoreAsync(string? selectedId, Guid? sessionDeploymentId,
            CancellationToken ct, bool requireSelected)
        {
            IReadOnlyList<TrustedEndpoint> catalogSnapshot;
            long generation;
            lock (_stateLock)
            {
                generation = ++_generation;
                catalogSnapshot = Endpoints;
            }

            IReadOnlyList<TrustedEndpoint> endpoints = requireSelected
                ? catalogSnapshot.Where(endpoint => endpoint.Id == selectedId).ToArray()
                : catalogSnapshot;
            TrustedEndpoint? requested = endpoints.FirstOrDefault(endpoint => endpoint.Id == selectedId);
            Guid? deployment = sessionDeploymentId ?? requested?.ExpectedDeploymentId ??
                endpoints.FirstOrDefault(endpoint => endpoint.ExpectedDeploymentId != Guid.Empty)?.ExpectedDeploymentId;
            bool CanUse(TrustedEndpoint endpoint) => deployment.HasValue && deployment.Value != Guid.Empty &&
                endpoint.ExpectedDeploymentId == deployment && (!requireSelected || endpoint == requested);

            using var batch = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = endpoints.Select(endpoint => ProbeAsync(endpoint, batch.Token)).ToArray();
            var observed = new EndpointProbeResult?[pending.Length];
            Task? lanGrace = null;
            TrustedEndpoint? data = null;
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    for (int i = 0; i < pending.Length; i++)
                    {
                        if (observed[i] is null && pending[i].IsCompleted)
                        {
                            observed[i] = await pending[i].ConfigureAwait(false);
                        }
                    }

                    var verified = observed.OfType<EndpointProbeResult>().Where(
                        probe => probe.DeploymentMatches && CanUse(probe.Endpoint));
                    data = verified.Where(probe => probe.Endpoint.IsLanRoute)
                               .OrderBy(probe => probe.RoundtripMs).FirstOrDefault()?.Endpoint ??
                           verified.OrderBy(probe => probe.RoundtripMs).FirstOrDefault()?.Endpoint;
                    bool waitingForLan = endpoints.Where((_, i) => observed[i] is null)
                        .Any(endpoint => endpoint.IsLanRoute && CanUse(endpoint));

                    Task[] unfinished = pending.Where((_, i) => observed[i] is null).Cast<Task>().ToArray();
                    if (unfinished.Length == 0 || data?.IsLanRoute == true ||
                        (data is not null && (!waitingForLan || lanGrace?.IsCompleted == true)))
                    {
                        break;
                    }
                    if (data is not null)
                    {
                        lanGrace ??= Task.Delay(TimeSpan.FromMilliseconds(300), batch.Token);
                        await Task.WhenAny(unfinished.Append(lanGrace)).ConfigureAwait(false);
                    }
                    else
                    {
                        await Task.WhenAny(unfinished).ConfigureAwait(false);
                    }
                }

                EndpointProbeResult[] probes = endpoints.Select((endpoint, i) =>
                    observed[i] ?? new EndpointProbeResult(endpoint, null, null)).ToArray();
                // A route confirmed for this deployment may still bring an update when its server answers with another id, but only when no
                // matching one answers. A route confirmed for another deployment never does: its minimum version would lock this client.
                TrustedEndpoint? update = data ?? probes.Where(probe => probe.RoundtripMs.HasValue && CanUse(probe.Endpoint))
                    .OrderByDescending(probe => probe.DeploymentMatches).ThenByDescending(probe => probe.Endpoint == requested)
                    .ThenBy(probe => probe.RoundtripMs).FirstOrDefault()?.Endpoint;
                ct.ThrowIfCancellationRequested();
                var result = new ActiveEndpointState(data, update, Array.AsReadOnly(probes));
                bool changed;
                lock (_stateLock)
                {
                    if (generation != _generation || !ReferenceEquals(catalogSnapshot, Endpoints))
                    {
                        throw new HttpRequestException("Server route verification was superseded.");
                    }
                    changed = !ReferenceEquals(State.ActiveDataEndpoint, result.ActiveDataEndpoint);
                    Volatile.Write(ref _state, result);
                }
                if (changed)
                {
                    ActiveTransportChanged?.Invoke(this, EventArgs.Empty);
                }
                return result;
            }
            finally
            {
                batch.Cancel();
            }
        }

        internal bool HasDeploymentMismatch(ActiveEndpointState state, string? selectedId, Guid? sessionDeploymentId)
        {
            Guid? deployment = sessionDeploymentId ??
                Endpoints.FirstOrDefault(endpoint => endpoint.Id == selectedId)?.ExpectedDeploymentId ??
                Endpoints.FirstOrDefault()?.ExpectedDeploymentId;
            return deployment != Guid.Empty && state.Probes.Any(probe => probe.Endpoint.ExpectedDeploymentId == deployment &&
                probe.ObservedDeploymentId.HasValue && !probe.DeploymentMatches);
        }

        internal void ResetCatalogState()
        {
            lock (_stateLock)
            {
                ++_generation;
                Volatile.Write(ref _state, new ActiveEndpointState(null, null, Array.Empty<EndpointProbeResult>()));
            }
            ActiveTransportChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void InvalidateDataEndpoint(Uri uri)
        {
            lock (_stateLock)
            {
                ++_generation;
                ActiveEndpointState state = State;
                if (state.ActiveDataEndpoint is null || !SameOrigin(state.ActiveDataEndpoint.Origin, uri))
                {
                    return;
                }
                Volatile.Write(ref _state, new ActiveEndpointState(null, state.ActiveUpdateEndpoint, state.Probes));
            }
            ActiveTransportChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void PinDataEndpoint(TrustedEndpoint endpoint)
        {
            bool changed;
            lock (_stateLock)
            {
                ++_generation;
                ActiveEndpointState state = State;
                changed = !ReferenceEquals(state.ActiveDataEndpoint, endpoint);
                Volatile.Write(ref _state, new ActiveEndpointState(endpoint, state.ActiveUpdateEndpoint, state.Probes));
            }
            if (changed)
            {
                ActiveTransportChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private async Task<EndpointProbeResult> ProbeAsync(TrustedEndpoint endpoint, CancellationToken ct)
        {
            Task<EndpointProbeResult> request = ReadHealthAsync(endpoint, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task deadline = Task.Delay(ProbeTimeLimit, timeout.Token);
            if (await Task.WhenAny(request, deadline).ConfigureAwait(false) == request)
            {
                timeout.Cancel();
                return await request.ConfigureAwait(false);
            }

            // The operation owns its cancellation token and may still finish after a hard timeout.
            _ = request.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new EndpointProbeResult(endpoint, null, null);
        }

        private async Task<EndpointProbeResult> ReadHealthAsync(TrustedEndpoint endpoint, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProbeTimeLimit);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint.Origin, "/api/health"));
                using HttpResponseMessage response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new EndpointProbeResult(endpoint, null, null);
                }

                using Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var body = new MemoryStream();
                byte[] buffer = new byte[1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) != 0)
                {
                    if (body.Length + read > 16 * 1024)
                    {
                        return new EndpointProbeResult(endpoint, null, null);
                    }

                    body.Write(buffer, 0, read);
                }

                body.Position = 0;
                HealthResponse? health = await JsonSerializer.DeserializeAsync<HealthResponse>(body, ApiClient.JsonOptions, timeout.Token).ConfigureAwait(false);
                // An empty or non-v4 deployment id is not a valid health answer: report no measurement.
                return health?.DeploymentId is Guid observed && TrustedEndpointCatalog.IsVersion4(observed)
                    ? new EndpointProbeResult(endpoint, stopwatch.ElapsedMilliseconds, observed)
                    : new EndpointProbeResult(endpoint, null, null);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException ||
                ex is OperationCanceledException || ex is JsonException || ex is WebException)
            {
                return new EndpointProbeResult(endpoint, null, null);
            }
        }
    }
}
