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
                        TrustedEndpointCatalog machine = Parse(reader.ReadToEnd());
                        if (machine.CatalogVersion > embedded.CatalogVersion && machine.Endpoints.Count != 0)
                        {
                            return machine;
                        }

                        diagnostic = "outdated_or_empty_machine_catalog";
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                    ex is System.Security.SecurityException || ex is InvalidDataException || ex is JsonException)
                {
                    diagnostic = "invalid_machine_catalog";
                }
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

        private static bool IsVersion4(Guid value)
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
        public bool DeploymentMatches => ObservedDeploymentId == Endpoint.ExpectedDeploymentId;
    }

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
    }

    public sealed class RouteSelector
    {
        private readonly HttpClient _http;
        private readonly object _stateLock = new();
        private long _generation;
        private ActiveEndpointState _state = new(null, null, Array.Empty<EndpointProbeResult>());

        internal RouteSelector(ITrustedEndpointCatalog catalog, HttpClient http)
        {
            Endpoints = catalog.Endpoints;
            CatalogDiagnostic = catalog.Diagnostic;
            _http = http;
        }

        public IReadOnlyList<TrustedEndpoint> Endpoints { get; }
        public bool IsConfigured => Endpoints.Count != 0;
        public string? CatalogDiagnostic { get; }
        public ActiveEndpointState State => Volatile.Read(ref _state);

        public TrustedEndpoint? GetEndpoint(Uri requestUri)
            => Endpoints.FirstOrDefault(endpoint => SameOrigin(endpoint.Origin, requestUri));

        internal static bool SameOrigin(Uri left, Uri right)
            => string.Equals(left.GetLeftPart(UriPartial.Authority), right.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase);

        internal async Task<ActiveEndpointState> RefreshAsync(string? selectedId, Guid? sessionDeploymentId, CancellationToken ct)
        {
            long generation;
            lock (_stateLock)
            {
                generation = ++_generation;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            EndpointProbeResult[] probes = await Task.WhenAll(Endpoints.Select(endpoint => ProbeAsync(endpoint, deadline.Token)));
            ct.ThrowIfCancellationRequested();

            TrustedEndpoint? requested = Endpoints.FirstOrDefault(endpoint => endpoint.Id == selectedId);
            Guid? deployment = sessionDeploymentId ?? requested?.ExpectedDeploymentId ?? Endpoints.FirstOrDefault()?.ExpectedDeploymentId;
            var reachable = probes.Where(probe => probe.RoundtripMs.HasValue).OrderBy(probe => probe.RoundtripMs);
            var dataCandidates = reachable.Where(probe => probe.DeploymentMatches && probe.Endpoint.ExpectedDeploymentId == deployment);
            TrustedEndpoint? data = dataCandidates.FirstOrDefault(probe => probe.Endpoint == requested)?.Endpoint ??
                dataCandidates.FirstOrDefault(probe => probe.Endpoint == State.ActiveDataEndpoint)?.Endpoint ??
                dataCandidates.FirstOrDefault()?.Endpoint;
            TrustedEndpoint? update = reachable.FirstOrDefault(probe => probe.Endpoint == requested)?.Endpoint ??
                reachable.FirstOrDefault()?.Endpoint;
            var result = new ActiveEndpointState(data, update, Array.AsReadOnly(probes));
            lock (_stateLock)
            {
                if (generation != _generation)
                {
                    throw new HttpRequestException("Server route verification was superseded.");
                }

                Volatile.Write(ref _state, result);
            }

            return result;
        }

        internal bool HasDeploymentMismatch(ActiveEndpointState state, string? selectedId, Guid? sessionDeploymentId)
        {
            Guid? deployment = sessionDeploymentId ??
                Endpoints.FirstOrDefault(endpoint => endpoint.Id == selectedId)?.ExpectedDeploymentId ??
                Endpoints.FirstOrDefault()?.ExpectedDeploymentId;
            return state.Probes.Any(probe => probe.Endpoint.ExpectedDeploymentId == deployment &&
                probe.ObservedDeploymentId.HasValue && !probe.DeploymentMatches);
        }

        internal void InvalidateDataEndpoint(Uri uri)
        {
            lock (_stateLock)
            {
                ++_generation;
                ActiveEndpointState state = State;
                if (state.ActiveDataEndpoint != null && SameOrigin(state.ActiveDataEndpoint.Origin, uri))
                {
                    Volatile.Write(ref _state, new ActiveEndpointState(null, state.ActiveUpdateEndpoint, state.Probes));
                }
            }
        }

        private async Task<EndpointProbeResult> ProbeAsync(TrustedEndpoint endpoint, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(1200));
            var stopwatch = Stopwatch.StartNew();
            long? roundtrip = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint.Origin, "/api/health"));
                using HttpResponseMessage response = await _http.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                roundtrip = stopwatch.ElapsedMilliseconds;
                if (!response.IsSuccessStatusCode)
                {
                    return new EndpointProbeResult(endpoint, roundtrip, null);
                }

                using Stream stream = await response.Content.ReadAsStreamAsync();
                using var body = new MemoryStream();
                byte[] buffer = new byte[1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, timeout.Token)) != 0)
                {
                    if (body.Length + read > 16 * 1024)
                    {
                        return new EndpointProbeResult(endpoint, roundtrip, null);
                    }

                    body.Write(buffer, 0, read);
                }

                body.Position = 0;
                HealthResponse? health = await JsonSerializer.DeserializeAsync<HealthResponse>(body, ApiClient.JsonOptions, timeout.Token);
                return new EndpointProbeResult(endpoint, roundtrip, health?.DeploymentId);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException ||
                ex is OperationCanceledException || ex is JsonException || ex is WebException)
            {
                return new EndpointProbeResult(endpoint, roundtrip, null);
            }
        }
    }
}
