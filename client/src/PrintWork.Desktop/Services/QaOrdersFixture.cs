using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    /// <summary>
    /// The embedded copy of client/tests/fixtures/gh-filter-orders-fixture.json, read by --qa --mock only. A missing or broken file
    /// stops the run with a named reason, so nothing is tested on a page without its data.
    /// </summary>
    internal sealed class QaOrdersFixture
    {
        public const string ResourceName = "PrintWork.Qa.OrdersFixture.json";
        private readonly byte[] _json;

        private QaOrdersFixture(byte[] json, List<Actor> actors)
        {
            _json = json;
            Actors = actors.ToDictionary(a => a.Id, StringComparer.Ordinal);
            using var sha = SHA256.Create();
            Sha256 = BitConverter.ToString(sha.ComputeHash(json)).Replace("-", string.Empty).ToLowerInvariant();
        }

        public IReadOnlyDictionary<string, Actor> Actors { get; }
        public string Sha256 { get; }

        public static QaOrdersFixture LoadEmbedded()
        {
            using Stream? stream = typeof(QaOrdersFixture).Assembly.GetManifestResourceStream(ResourceName);
            return Load(stream);
        }

        internal static QaOrdersFixture Load(Stream? stream)
        {
            if (stream is null)
            {
                throw new InvalidDataException("QA fixture is missing.");
            }
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            byte[] json = copy.ToArray();
            Document doc = Parse(json);
            string? broken =
                doc.SchemaVersion != 1 ? "schema_version" :
                // One fixed day for the page, the mock server and the expected results.
                doc.TodayIso != OfficeQaDataset.DefaultAnchorDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ? "todayIso" :
                doc.Actors.Count == 0 || doc.Actors.Select(a => a.Id).Distinct().Count() != doc.Actors.Count ||
                    doc.Actors.Any(a => a.Id.Length == 0 || a.Username.Length == 0 || a.Role is not ("manager" or "coordinator" or "operator")) ? "actors" :
                doc.Orders.Count == 0 || doc.Orders.Any(o => o.Id <= 0 || o.Code.Length == 0 || o.Revision <= 0) ||
                    doc.Orders.Select(o => o.Id).Distinct().Count() != doc.Orders.Count ? "orders" :
                doc.Orders.Any(o => (o.PrinterId is long p && doc.Catalogs.Printers.All(x => x.Id != p)) ||
                    (o.MaterialId is long m && doc.Catalogs.Materials.All(x => x.Id != m)) ||
                    o.PostProcessIds.Any(id => doc.Catalogs.PostProcesses.All(x => x.Id != id))) ? "catalogs" :
                doc.RoleMapping.Revision.Length == 0 || doc.RoleMapping.Entries.All(e => e.Role != "manager") ? "role_mapping" :
                doc.Archives.Select(a => a.ArchiveId).Distinct().Count() != doc.Archives.Count ||
                    doc.Archives.Any(a => a.ArchiveId.Length == 0 || a.Orders.Any(o => !a.Details.ContainsKey(o.Id.ToString(CultureInfo.InvariantCulture)))) ? "archives" : null;
            return broken is null ? new QaOrdersFixture(json, doc.Actors) : throw new InvalidDataException("QA fixture is broken: " + broken + ".");
        }

        /// <summary>A fresh copy per sign-in: the mock server changes its orders.</summary>
        public OfficeQaDatasetResult CreateDataset()
        {
            Document doc = Parse(_json);
            var data = new OfficeQaDatasetResult();
            data.Orders.AddRange(doc.Orders);
            data.Printers.AddRange(doc.Catalogs.Printers);
            data.Materials.AddRange(doc.Catalogs.Materials);
            data.PostProcesses.AddRange(doc.Catalogs.PostProcesses);
            return data;
        }

        public RoleMappingResponse CreateRoleMapping() => Parse(_json).RoleMapping;

        /// <summary>Both synthetic archives: table rows as the page shows orders, plus the full detail and history of each order.</summary>
        public object CreateArchives(string role)
        {
            Document doc = Parse(_json);
            bool manager = role == "manager";
            var projector = new WebOrderProjector(manager, doc.Catalogs.PostProcesses.ToDictionary(p => p.Id, p => p.Name));
            foreach (OrderDetailResponse detail in doc.Archives.SelectMany(a => a.Details.Values).Where(_ => !manager))
            {
                detail.Order.LastNetworkZone = null;
                detail.Events.ForEach(e => e.NetworkZone = null);
            }
            DateTime month = OfficeQaDataset.DefaultAnchorDay.AddDays(1 - OfficeQaDataset.DefaultAnchorDay.Day);
            return new
            {
                archives = doc.Archives.Select((a, i) =>
                {
                    // Two closed months each, older than the two the page offers to pack first.
                    DateTime from = month.AddMonths(-4 - 2 * i);
                    DateTime to = from.AddMonths(1);
                    return new
                    {
                        archive_id = a.ArchiveId,
                        file = FormattableString.Invariant($"archive-{from:yyyy-MM}_{to:yyyy-MM}.zip"),
                        range = FormattableString.Invariant($"{from:MM/yyyy} \u2013 {to:MM/yyyy}"),
                        created_at = new DateTimeOffset(to.AddMonths(1).AddDays(4), TimeSpan.FromHours(7)).AddHours(9).ToUnixTimeMilliseconds(),
                        created_by = doc.Actors.Find(x => x.Role == "manager")?.DisplayName,
                        rows = a.Orders.Select(projector.Project).ToList(),
                        details = a.Details,
                    };
                }).ToList(),
            };
        }

        private static Document Parse(byte[] json)
        {
            try
            {
                return JsonSerializer.Deserialize<Document>(json) ?? throw new InvalidDataException("QA fixture is broken: empty.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("QA fixture is broken: " + (ex.Path ?? "json") + ".", ex);
            }
        }

        internal sealed class Actor
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = string.Empty;

            [JsonPropertyName("username")]
            public string Username { get; set; } = string.Empty;

            [JsonPropertyName("display_name")]
            public string DisplayName { get; set; } = string.Empty;

            [JsonPropertyName("role")]
            public string Role { get; set; } = string.Empty;
        }

        private sealed class Document
        {
            [JsonPropertyName("schema_version")]
            public int SchemaVersion { get; set; }

            [JsonPropertyName("todayIso")]
            public string TodayIso { get; set; } = string.Empty;

            [JsonPropertyName("actors")]
            public List<Actor> Actors { get; set; } = new();

            [JsonPropertyName("orders")]
            public List<OrderListItemResponse> Orders { get; set; } = new();

            [JsonPropertyName("catalogs")]
            public CatalogLists Catalogs { get; set; } = new();

            [JsonPropertyName("role_mapping")]
            public RoleMappingResponse RoleMapping { get; set; } = new();

            [JsonPropertyName("archives")]
            public List<Archive> Archives { get; set; } = new();
        }

        private sealed class Archive
        {
            [JsonPropertyName("archive_id")]
            public string ArchiveId { get; set; } = string.Empty;

            [JsonPropertyName("orders")]
            public List<OrderListItemResponse> Orders { get; set; } = new();

            [JsonPropertyName("details")]
            public Dictionary<string, OrderDetailResponse> Details { get; set; } = new();
        }

        private sealed class CatalogLists
        {
            [JsonPropertyName("printers")]
            public List<PrinterRecord> Printers { get; set; } = new();

            [JsonPropertyName("materials")]
            public List<SimpleCatalogRecord> Materials { get; set; } = new();

            [JsonPropertyName("post_processes")]
            public List<SimpleCatalogRecord> PostProcesses { get; set; } = new();
        }
    }
}
