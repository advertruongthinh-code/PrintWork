using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>
    /// Reads contracts/api/*.json, which server/tests/api_contract.rs writes from real responses, and checks that every
    /// field the client declares is one the server sends, with a type and nullability the client can read.
    /// </summary>
    public sealed class ApiContractTests
    {
        private static readonly Dictionary<string, Type> ClientTypes = new(StringComparer.Ordinal)
        {
            ["error"] = typeof(ApiErrorResponse),
            ["GET /api/health"] = typeof(HealthResponse),
            ["GET /api/version"] = typeof(ReleaseManifestResponse),
            ["POST /api/auth/login"] = typeof(LoginResponse),
            ["GET /api/auth/me"] = typeof(MeResponse),
            ["GET /api/dropzone/files"] = typeof(DropzoneFilesResponse),
            ["POST /api/dropzone/files"] = typeof(StageDropzoneFilesResponse),
            ["POST /api/dropzone/files/remove"] = typeof(RemoveDropzoneFilesResponse),
            ["GET /api/orders"] = typeof(OrderListResponse),
            ["GET /api/order-statistics"] = typeof(OrderListResponse),
            ["POST /api/orders"] = typeof(OrderDetailResponse),
            ["POST /api/orders/batch-draft"] = typeof(BatchDraftResponse),
            ["GET /api/orders/{id}"] = typeof(OrderDetailResponse),
            ["PATCH /api/orders/{id}"] = typeof(OrderDetailResponse),
            ["POST /api/orders/{id}/duplicate"] = typeof(OrderDetailResponse),
            ["POST /api/orders/{id}/publish"] = typeof(OrderDetailResponse),
            ["POST /api/orders/{id}/replace-file"] = typeof(OrderDetailResponse),
            ["POST /api/orders/{id}/change-printer"] = typeof(OrderDetailResponse),
            ["POST /api/orders/{id}/seen"] = typeof(SeenResult),
            ["POST /api/orders/{id}/complete"] = typeof(OrderDetailResponse),
            ["PATCH /api/orders/{id}/done-at"] = typeof(OrderDetailResponse),
            ["POST /api/orders/{id}/reopen"] = typeof(OrderDetailResponse),
            ["POST /api/orders/{id}/cancel"] = typeof(OrderDetailResponse),
            ["POST /api/orders/batch/publish"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/complete"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/reopen"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/cancel"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/delete-drafts"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/soft-delete"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/duplicate"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/change-printer"] = typeof(BatchOrderResponse),
            ["POST /api/orders/batch/patch-fields"] = typeof(BatchOrderResponse),
            ["GET /api/reports/monthly"] = typeof(MonthlyReportsView),
            ["POST /api/reports/monthly/{year_month}/finalize"] = typeof(MonthlyReportDetail),
            ["GET /api/export-templates"] = typeof(PageExportTemplates),
            ["PUT /api/export-templates/{id}"] = typeof(PageExportTemplates),
            ["DELETE /api/export-templates/{id}"] = typeof(PageExportTemplates),
            ["GET /api/catalogs/printers"] = typeof(CatalogListResponse<PrinterRecord>),
            ["GET /api/catalogs/materials"] = typeof(CatalogListResponse<SimpleCatalogRecord>),
            ["POST /api/catalogs/printers"] = typeof(PrinterRecord),
            ["POST /api/catalogs/materials"] = typeof(SimpleCatalogRecord),
            ["PATCH /api/catalogs/printers/{id}"] = typeof(PrinterRecord),
            ["PATCH /api/catalogs/materials/{id}"] = typeof(SimpleCatalogRecord),
            ["DELETE /api/catalogs/printers/{id}"] = typeof(CatalogDeleteResult),
            ["DELETE /api/catalogs/materials/{id}"] = typeof(CatalogDeleteResult),
            ["GET /api/catalogs/printers/{id}/materials"] = typeof(PrinterMaterialsPayload),
            ["PUT /api/catalogs/printers/{id}/materials"] = typeof(PrinterMaterialsPayload),
            ["GET /api/admin/settings"] = typeof(AdminSettingsPayload),
            ["PUT /api/admin/settings"] = typeof(AdminSettingsPayload),
            ["GET /api/admin/sessions"] = typeof(SessionsListResponse),
            ["POST /api/admin/sessions/revoke-all"] = typeof(RevokeAllResponse),
            ["POST /api/admin/sessions/batch-revoke"] = typeof(BatchRevokeSessionsResponse),
            ["GET /api/admin/diagnostics"] = typeof(AdminDiagnosticsResponse),
            ["GET /api/admin/role-mapping"] = typeof(RoleMappingResponse),
            ["PUT /api/admin/role-mapping"] = typeof(PutRoleMappingResponse),
            ["POST /api/deliveries/ack"] = typeof(DeliveryAckResponse),
        };

        // Declared by the client but in no response, with the reason.
        private static readonly Dictionary<string, string> NeverSent = new(StringComparer.Ordinal)
        {
            ["PrinterMaterialsPayload.expected_token"] = "sent only in the request",
            ["OrderFileVersionRecord.last_network_zone"] = "client bug #216: the server sends network_zone",
            ["PutRoleMappingResponse.revokes_changed_only"] = "only the GET says it",
        };

        private static readonly Dictionary<string, JsonNode> Contracts = LoadContracts();

        public static IEnumerable<object[]> Names() => Contracts.Keys.OrderBy(k => k, StringComparer.Ordinal).Select(k => new object[] { k });

        [Fact]
        public void Every_contract_has_a_client_type()
        {
            string[] endpoints = Contracts.Keys.Where(k => !IsEvent(k)).ToArray();
            Assert.Empty(endpoints.Except(ClientTypes.Keys));
            Assert.Empty(ClientTypes.Keys.Except(endpoints));
            Assert.Contains(Contracts.Keys, IsEvent);
        }

        [Theory]
        [MemberData(nameof(Names))]
        public void Client_reads_every_shape_the_server_sends(string name)
        {
            Type type = TypeOf(name);
            JsonNode shape = Contracts[name];
            var problems = new List<string>();
            CheckFields(type, shape, problems);
            Assert.True(problems.Count == 0, name + ": " + string.Join("; ", problems));

            // Full: every field present with a value. Minimal: optional fields absent, nullable fields null.
            Assert.NotNull(JsonSerializer.Deserialize(Sample(shape, full: true)!.ToJsonString(), type, ApiClient.JsonOptions));
            Assert.NotNull(JsonSerializer.Deserialize(Sample(shape, full: false)!.ToJsonString(), type, ApiClient.JsonOptions));
        }

        [Fact]
        public void Every_field_the_client_declares_is_sent_somewhere()
        {
            // One type serves several endpoints, so a nullable field may be missing from some of them, not from all.
            var sent = new HashSet<string>(StringComparer.Ordinal);
            var declared = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode> contract in Contracts)
            {
                CheckFields(TypeOf(contract.Key), contract.Value, new List<string>(), sent, declared);
            }
            Assert.Empty(declared.Except(sent).Except(NeverSent.Keys));
            Assert.Empty(NeverSent.Keys.Intersect(sent));
        }

        [Theory]
        [InlineData("GET /api/orders", "orders?limit=500")]
        [InlineData("GET /api/orders/{id}", "orders/1")]
        [InlineData("GET /api/orders/{id}", "orders/3")]
        [InlineData("GET /api/order-statistics", "order-statistics?limit=500&from=2026-12-01&through=2026-12-31")]
        [InlineData("GET /api/reports/monthly", "reports/monthly?year_month=2026-11")]
        [InlineData("GET /api/reports/monthly", "reports/monthly?year_month=2026-12")]
        [InlineData("GET /api/catalogs/printers", "catalogs/printers")]
        [InlineData("GET /api/catalogs/materials", "catalogs/materials")]
        [InlineData("GET /api/catalogs/printers/{id}/materials", "catalogs/printers/1/materials")]
        [InlineData("GET /api/dropzone/files", "dropzone/files")]
        [InlineData("GET /api/admin/settings", "admin/settings")]
        [InlineData("GET /api/admin/sessions", "admin/sessions")]
        [InlineData("GET /api/admin/diagnostics", "admin/diagnostics")]
        [InlineData("GET /api/admin/role-mapping", "admin/role-mapping")]
        public async Task The_mock_server_sends_no_null_where_the_server_sends_a_value(string name, string path)
        {
            QaOrdersFixture fixture = QaOrdersFixture.LoadEmbedded();
            foreach (Func<OfficeQaDatasetResult>? data in new Func<OfficeQaDatasetResult>?[] { fixture.CreateDataset, null })
            {
                foreach (string role in name.Contains("/admin/") ? new[] { "manager" } : new[] { "manager", "operator" })
                {
                    var server = new QaOfficeServer(data, fixture);
                    server.SignIn(role == "manager" ? "ha.lt" : "an.nv", "QA", role, 1);
                    using var http = new HttpClient(server) { BaseAddress = new Uri("http://qa.test/api/") };
                    using HttpResponseMessage response = await http.GetAsync(path);
                    if (role == "operator" && response.StatusCode == HttpStatusCode.NotFound)
                    {
                        continue; // not an order of theirs
                    }
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    var problems = new HashSet<string>(StringComparer.Ordinal);
                    CheckNulls(Contracts[name], JsonNode.Parse(await response.Content.ReadAsStringAsync()), role, problems);
                    Assert.Empty(problems);
                }
            }
        }

        [Theory]
        [InlineData("""{"error_code":"string"}""", "message: not sent")]
        [InlineData("""{"error_code":"string","Message":"string"}""", "message: not sent")]
        [InlineData("""{"error_code":"string","message|null":"string"}""", "message: may be null")]
        [InlineData("""{"error_code":"string","message?":"string"}""", "message: may be null")]
        public void A_removed_renamed_or_nullable_field_is_reported(string shape, string expected)
        {
            var problems = new List<string>();
            CheckFields(typeof(ApiErrorResponse), JsonNode.Parse(shape)!, problems);
            Assert.Contains(problems, p => p.Contains(expected));
        }

        [Fact]
        public void A_changed_type_does_not_deserialize()
        {
            JsonNode sample = Sample(JsonNode.Parse("""{"revoked_count":"string"}""")!, full: true)!;
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RevokeAllResponse>(sample.ToJsonString(), ApiClient.JsonOptions));
        }

        private static bool IsEvent(string name) => name.StartsWith("event ", StringComparison.Ordinal);

        private static Type TypeOf(string name)
        {
            if (IsEvent(name))
            {
                return typeof(ServerEventMessage);
            }
            Assert.True(ClientTypes.TryGetValue(name, out Type? type), "No client type for " + name);
            return type!;
        }

        private static Dictionary<string, JsonNode> LoadContracts()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "contracts", "api")))
            {
                dir = dir.Parent;
            }
            if (dir is null)
            {
                throw new DirectoryNotFoundException("Could not locate contracts/api.");
            }
            var result = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            foreach (string file in Directory.GetFiles(Path.Combine(dir.FullName, "contracts", "api"), "*.json"))
            {
                JsonNode doc = JsonNode.Parse(File.ReadAllText(file))!;
                if (Path.GetFileName(file) == "version.json")
                {
                    continue;
                }
                string name = doc["event"] is JsonNode ev ? "event " + ev : doc["endpoint"]?.ToString() ?? Path.GetFileNameWithoutExtension(file);
                result.Add(name, doc["response"] ?? throw new InvalidDataException(file + " has no response"));
            }
            return result;
        }

        // A contract key is name[?][|null]: "?" when the field may be absent, "|null" when it may be null.
        private static string FieldName(string key) => key.Split('|')[0].TrimEnd('?');

        private static bool MayBeNull(string key) => key.EndsWith("|null", StringComparison.Ordinal);

        private static bool MayBeAbsent(string key) => key.Split('|')[0].EndsWith("?", StringComparison.Ordinal);

        private static Dictionary<string, KeyValuePair<string, JsonNode?>> Fields(JsonNode shape) =>
            shape.AsObject().ToDictionary(f => FieldName(f.Key), f => f, StringComparer.Ordinal);

        private static IEnumerable<(string Name, PropertyInfo Property)> WireProperties(Type type) =>
            type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
                .Select(p => (p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name, p));

        private static void CheckFields(
            Type type, JsonNode shape, List<string> problems, HashSet<string>? sent = null, HashSet<string>? declared = null)
        {
            if (shape is JsonArray list)
            {
                if (list.Count > 0)
                {
                    CheckFields(type.GetGenericArguments().Single(), list[0]!, problems, sent, declared);
                }
                return;
            }
            if (shape is not JsonObject)
            {
                return;
            }
            Dictionary<string, KeyValuePair<string, JsonNode?>> fields = Fields(shape);
            foreach ((string name, PropertyInfo property) in WireProperties(type))
            {
                string where = type.Name + "." + name;
                declared?.Add(where);
                if (!fields.TryGetValue(name, out KeyValuePair<string, JsonNode?> field))
                {
                    if (!AcceptsNull(property) && !NeverSent.ContainsKey(where))
                    {
                        problems.Add(where + ": not sent by the server");
                    }
                    continue;
                }
                sent?.Add(where);
                if ((MayBeNull(field.Key) || MayBeAbsent(field.Key)) && !AcceptsNull(property))
                {
                    problems.Add(where + ": may be null or absent, but the property is not nullable");
                }
                CheckFields(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType, field.Value!, problems, sent, declared);
            }
        }

        private static void CheckNulls(JsonNode shape, JsonNode? sent, string where, HashSet<string> problems)
        {
            if (shape is JsonArray list && list.Count > 0 && sent is JsonArray items)
            {
                foreach (JsonNode? item in items)
                {
                    CheckNulls(list[0]!, item, where, problems);
                }
            }
            if (shape is not JsonObject || sent is not JsonObject answer)
            {
                return;
            }
            foreach ((string name, KeyValuePair<string, JsonNode?> field) in Fields(shape).Select(f => (f.Key, f.Value)))
            {
                if (!answer.TryGetPropertyValue(name, out JsonNode? value))
                {
                    continue; // the client type does not read it
                }
                if (value is null && !MayBeNull(field.Key) && !MayBeAbsent(field.Key))
                {
                    problems.Add(where + "." + name);
                }
                CheckNulls(field.Value!, value, where + "." + name, problems);
            }
        }

        // net48 has no NullabilityInfoContext: read what the compiler emits. 2 means "?" on a reference type.
        private static bool AcceptsNull(PropertyInfo property)
        {
            if (property.PropertyType.IsValueType)
            {
                return Nullable.GetUnderlyingType(property.PropertyType) is not null;
            }
            object? flag = property.CustomAttributes.Concat(property.DeclaringType!.CustomAttributes)
                .First(a => a.AttributeType.Name is "NullableAttribute" or "NullableContextAttribute")
                .ConstructorArguments[0].Value;
            return flag is byte one ? one == 2 : (byte)((IEnumerable<CustomAttributeTypedArgument>)flag!).First().Value! == 2;
        }

        private static JsonNode? Sample(JsonNode shape, bool full)
        {
            switch (shape)
            {
                case JsonArray list:
                    return list.Count == 0 ? new JsonArray() : new JsonArray(Sample(list[0]!, full));
                case JsonObject:
                    var result = new JsonObject();
                    foreach (KeyValuePair<string, JsonNode?> field in shape.AsObject())
                    {
                        if (full || !MayBeAbsent(field.Key))
                        {
                            string name = FieldName(field.Key);
                            result[name] = !full && MayBeNull(field.Key) ? null
                                : name == "deployment_id" ? JsonValue.Create(Guid.Empty.ToString())
                                : Sample(field.Value!, full);
                        }
                    }
                    return result;
            }
            return shape.ToString() switch
            {
                "string" => JsonValue.Create("x"),
                "integer" => JsonValue.Create(1),
                "number" => JsonValue.Create(1.5),
                "boolean" => JsonValue.Create(true),
                "null" => null,
                _ => throw new InvalidDataException("Unknown contract type " + shape),
            };
        }
    }

    // Core passes export templates on as raw JSON; these are the fields WebUI/js/views/export-dialog.js reads.
    internal sealed class PageExportTemplates
    {
        [JsonPropertyName("templates")]
        public List<PageExportTemplate> Templates { get; set; } = new();
    }

    internal sealed class PageExportTemplate
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("screen")]
        public string Screen { get; set; } = string.Empty;

        [JsonPropertyName("filter")]
        public string Filter { get; set; } = string.Empty;

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }

        [JsonPropertyName("sort")]
        public List<ExportSortLevel> Sort { get; set; } = new();

        [JsonPropertyName("columns")]
        public List<string> Columns { get; set; } = new();
    }
}
