using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class OfficeBridgeTests : IDisposable
    {
        private static readonly Guid Deployment = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        private readonly TempDirScope _tmp = new();
        private readonly LocalConfigStore _store;
        private readonly RecordingHandler _http = new();
        private readonly ApiClient _api;
        private readonly OfficeNative _native = new();
        private readonly OfficeBridge _bridge;
        private readonly ThumbnailFetchScheduler _thumbs;
        private readonly AlertCatchUpService _alerts;
        private readonly List<(string Name, JsonElement Data)> _pushed = new();
        private ActorInfo? _actor;
        private DateTimeOffset _now = new(2026, 12, 25, 1, 0, 0, TimeSpan.Zero);
        private Func<TimeSpan, Task> _delay = _ => Task.CompletedTask;
        private bool _documentAlive = true;

        public OfficeBridgeTests()
        {
            _store = new LocalConfigStore(_tmp.Path);
            _api = new ApiClient(_store, "1.0.0", _http);
            _thumbs = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(_api), new ThumbnailByteCacheService(_store));
            _alerts = new AlertCatchUpService(_api);
            _bridge = new OfficeBridge(_api, _store, () => _actor, _alerts, new OfficeDuplicateBatchService(_api, _store), _thumbs,
                DesktopLocalizationProvider.Instance, _native, () => _now, (span, _) => _delay(span));
            _bridge.Push += (name, data) =>
            {
                lock (_pushed)
                {
                    _pushed.Add((name, JsonDocument.Parse(JsonSerializer.Serialize(data, data.GetType(), LocalResponse.JsonOptions)).RootElement.Clone()));
                }
            };
            SignIn("coordinator");
        }

        public void Dispose()
        {
            _thumbs.Dispose();
            _api.Dispose();
            _tmp.Dispose();
        }

        // ---- lists and detail ----------------------------------------------------------------------------------------

        [Fact]
        public async Task All_orders_come_through_the_three_paged_status_streams_with_the_web_row_contract()
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);

            Assert.Equal(new[] { "complete", "generation", "load_id", "rows", "truncated", "unsynced" }, Names(list));
            Assert.True(list.GetProperty("complete").GetBoolean());
            Assert.StartsWith("orders-", list.GetProperty("load_id").GetString());
            List<JsonElement> rows = list.GetProperty("rows").EnumerateArray().ToList();
            Assert.Equal(2000, rows.Select(r => r.GetProperty("id").GetInt64()).Distinct().Count());
            foreach (string field in WebOrderProjector.ColumnKeys.Where(k => k != "zone").Concat(new[]
            {
                "id", "revision", "file_version", "file_generation", "path_source_type", "performer_username", "assignee_username",
            }))
            {
                Assert.True(rows[0].TryGetProperty(field, out _), field);
            }
            Assert.All(rows, r => Assert.False(r.TryGetProperty("zone", out _)));
            List<string> reads = _http.Paths("GET /api/orders?");
            Assert.All(reads, p => Assert.Contains("limit=200", p));
            foreach (string status in new[] { "pending", "done", "cancelled" })
            {
                Assert.Contains(reads, p => p.Contains("status=" + status));
            }
        }

        [Fact]
        public async Task Only_a_manager_gets_the_zone_column()
        {
            SignIn("manager");
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            Assert.Contains(list.GetProperty("rows").EnumerateArray(), r => r.TryGetProperty("zone", out _));
        }

        [Fact]
        public async Task Period_goes_to_order_statistics_and_bad_days_are_refused()
        {
            JsonElement list = await SendAsync("GET", "order-statistics?from=2026-12-14&through=2026-12-20", null, 200);
            Assert.StartsWith("order-statistics-", list.GetProperty("load_id").GetString());
            Assert.NotEqual(0, list.GetProperty("rows").GetArrayLength());
            Assert.Empty(_http.Paths("GET /api/orders?"));
            Assert.All(_http.Paths("GET /api/order-statistics"), p => Assert.DoesNotContain("status", p));

            await SendAsync("GET", "order-statistics?from=2026-12-14", null, 400);
            await SendAsync("GET", "order-statistics?from=14/12/2026&through=2026-12-20", null, 400);
            await SendAsync("GET", "order-statistics?from=2026-12-20&through=2026-12-14", null, 400);
        }

        [Fact]
        public async Task Calendar_all_set_leaves_the_table_period_exportable()
        {
            JsonElement period = await SendAsync("GET", "order-statistics?from=2026-12-14&through=2026-12-20", null, 200);
            await SendAsync("GET", "orders", null, 200);
            string target = Path.Combine(_tmp.Path, "week.xlsx");
            _native.PickSavePath = _ => Task.FromResult<string?>(target);
            Assert.True((await SendAsync("POST", "exports/xlsx", Export(period), 200)).GetProperty("saved").GetBoolean());
        }

        [Fact]
        public async Task Re_reads_within_five_seconds_come_from_memory()
        {
            await SendAsync("GET", "orders", null, 200);
            int loads = _http.Paths("GET /api/orders?").Count;
            _now = _now.AddSeconds(4);
            await SendAsync("GET", "orders", null, 200);
            Assert.Equal(loads, _http.Paths("GET /api/orders?").Count);
            _now = _now.AddSeconds(2);
            await SendAsync("GET", "orders", null, 200);
            Assert.True(_http.Paths("GET /api/orders?").Count > loads);
        }

        [Fact]
        public async Task Detail_is_the_server_record_plus_its_table_row()
        {
            JsonElement row = await FirstRowAsync("ready");
            JsonElement detail = await SendAsync("GET", "orders/" + Id(row), null, 200);
            Assert.Equal(new[]
            {
                "deliveries", "delivery_summary", "events", "file_generation", "file_versions", "my_delivery", "nas_status", "order", "post_process_ids", "row",
            }, Names(detail));
            Assert.Equal(row.GetRawText(), detail.GetProperty("row").GetRawText());
            JsonElement missing = await SendAsync("GET", "orders/999999", null, 404);
            Assert.Equal("order_not_found", missing.GetProperty("error_code").GetString());
            Assert.Equal("Err_order_not_found", missing.GetProperty("message").GetString());
        }

        // ---- rights --------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("GET", "orders")]
        [InlineData("GET", "orders/1")]
        [InlineData("POST", "orders/1/publish")]
        [InlineData("POST", "orders/batch/complete")]
        [InlineData("GET", "dropzone/files")]
        [InlineData("POST", "smb/open")]
        [InlineData("POST", "exports/xlsx")]
        [InlineData("GET", "orders/1/thumbnail")]
        public async Task Without_an_office_session_nothing_reaches_the_server(string method, string path)
        {
            SignIn("operator");
            Assert.Equal("forbidden_role", (await SendAsync(method, path, new { }, 403)).GetProperty("error_code").GetString());
            _api.SetBearerToken(null);
            Assert.Equal("session_expired", (await SendAsync(method, path, new { }, 401)).GetProperty("error_code").GetString());
            Assert.Empty(_http.All());
        }

        [Fact]
        public async Task Unlisted_paths_and_methods_are_never_proxied()
        {
            await SendAsync("GET", "orders/0", null, 404);
            await SendAsync("GET", "orders/1/../../admin/settings", null, 404);
            await SendAsync("GET", "admin/unknown", null, 404);
            await SendAsync("GET", "catalogs/users", null, 404);
            await SendAsync("PUT", "orders/1", new { }, 405);
            await SendAsync("GET", "exports/xlsx", null, 405);
            Assert.Empty(_http.All());
        }

        [Fact]
        public async Task A_new_session_never_sees_rows_or_load_ids_of_the_previous_one()
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            SignIn("manager", session: 2);
            await SendAsync("POST", "exports/xlsx", Export(list), 409);
            _bridge.EndSession();
            Assert.Contains(_pushed, p => p.Name == "session_revoked");
        }

        [Fact]
        public async Task Layout_is_kept_per_account_and_survives_a_new_session()
        {
            var columns = new { columns = new object[] { new { key = "code", width = 9999, visible = true, frozen = true }, new { key = "zone", width = 100, visible = true, frozen = false } } };
            SignIn("manager");
            JsonElement saved = await SendAsync("PUT", "ui-layout", new { table_id = "orders", patch = columns }, 200);
            Assert.Equal(780, saved.GetProperty("tables").GetProperty("orders").GetProperty("columns")[0].GetProperty("width").GetDouble());
            await SendAsync("PUT", "ui-layout", new { patch = new { display_dim_unit = "cm" } }, 200);

            // Same account as coordinator: same file, without the manager-only column.
            SignIn("coordinator", session: 2);
            JsonElement again = await SendAsync("GET", "ui-layout", null, 200);
            Assert.Equal("cm", again.GetProperty("display_dim_unit").GetString());
            JsonElement column = Assert.Single(again.GetProperty("tables").GetProperty("orders").GetProperty("columns").EnumerateArray());
            Assert.Equal("code", column.GetProperty("key").GetString());

            _actor = new ActorInfo { Username = "lan.nt", DisplayName = "QA", RoleCode = "coordinator" };
            JsonElement other = await SendAsync("GET", "ui-layout", null, 200);
            Assert.Empty(other.GetProperty("tables").EnumerateObject());
            Assert.Equal("mm", other.GetProperty("display_dim_unit").GetString());
        }

        [Fact]
        public async Task Shell_layout_is_kept_per_account_checked_and_reset()
        {
            // What WebUI/js/views/shell.js sends after a drag.
            var shell = new { sidebar_mode = "slim", sidebar_width = 300, inspector_pinned = false, inspector_width = 420.5, dropzone_pinned = true, dropzone_height = 200 };
            string[] fields = Names(JsonDocument.Parse(JsonSerializer.Serialize(shell)).RootElement);
            string Values(JsonElement e) => string.Join(" ", fields.Select(f => e.GetProperty(f).GetRawText()));
            string defaults = Values(await SendAsync("GET", "ui-layout", null, 200));
            Assert.Equal("164 false true 364 \"open\" 248", defaults);

            string saved = Values(await SendAsync("PUT", "ui-layout", new { patch = shell }, 200));
            Assert.Equal("200 true false 420.5 \"slim\" 300", saved);
            foreach (string bad in new[]
            {
                "\"sidebar_mode\":\"wide\"", "\"sidebar_width\":231", "\"sidebar_width\":361", "\"inspector_width\":299", "\"inspector_width\":541",
                "\"dropzone_height\":135", "\"dropzone_height\":4001", "\"inspector_pinned\":\"yes\"", "\"sidebar_width\":300,\"dropzone_height\":0", "\"other\":1", "\"sidebar_closed_groups\":[\"orders\"]",
            })
            {
                await SendJsonAsync("PUT", "ui-layout", "{\"patch\":{" + bad + "}}", 400);
            }
            await SendAsync("PUT", "ui-layout", new { patch = new { display_dim_unit = "cm" } }, 200);

            SignIn("coordinator", session: 2);
            Assert.Equal(saved, Values(await SendAsync("GET", "ui-layout", null, 200)));
            _actor = new ActorInfo { Username = "lan.nt", DisplayName = "QA", RoleCode = "coordinator" };
            Assert.Equal(defaults, Values(await SendAsync("GET", "ui-layout", null, 200)));

            // A file changed by hand: each bad value falls back alone.
            SignIn("coordinator", session: 3);
            string path = _store.GetUiPrefsPath(Deployment, "ha.lt");
            string text = File.ReadAllText(path);
            string broken = text.Replace("\"slim\"", "\"wide\"").Replace("\"sidebar_width\": 300", "\"sidebar_width\": 9000");
            Assert.NotEqual(text, broken);
            File.WriteAllText(path, broken);
            Assert.Equal("200 true false 420.5 \"open\" 248", Values(await SendAsync("GET", "ui-layout", null, 200)));

            JsonElement reset = await SendAsync("DELETE", "ui-layout", null, 200);
            Assert.Equal(defaults, Values(reset));
            Assert.Equal("cm", reset.GetProperty("display_dim_unit").GetString());
        }

        [Fact]
        public async Task Calendar_report_and_catalog_panes_are_kept_checked_and_reset()
        {
            // What calendar-view.js, reports-view.js and catalog-admin-view.js send, each on its own.
            const string defaults = "{\"mode\":\"month\",\"split_dir\":\"top\",\"left_size\":null,\"hidden\":\"none\"} {\"snap_open\":true,\"split_dir\":\"bottom\",\"snap_size\":192,\"charts_open\":false} {\"split_dir\":\"top\",\"top_size\":58,\"hidden\":\"none\"}";
            const string saved = "{\"mode\":\"week\",\"split_dir\":\"right\",\"left_size\":316,\"hidden\":\"second\"} {\"snap_open\":false,\"split_dir\":\"left\",\"snap_size\":900,\"charts_open\":true} {\"split_dir\":\"bottom\",\"top_size\":35,\"hidden\":\"first\"}";
            static string Panes(JsonElement e) => string.Join(" ", new[] { "calendar_layout", "reports_layout", "catalog_layout" }.Select(k => e.GetProperty(k).GetRawText()));
            Assert.Equal(defaults, Panes(await SendAsync("GET", "ui-layout", null, 200)));

            await SendAsync("PUT", "ui-layout", new { patch = new { calendar_layout = new { mode = "week", split_dir = "right", left_size = 316, hidden = "second" } } }, 200);
            await SendAsync("PUT", "ui-layout", new { patch = new { reports_layout = new { snap_open = false, split_dir = "left", snap_size = 900, charts_open = true } } }, 200);
            Assert.Equal(saved, Panes(await SendAsync("PUT", "ui-layout", new { patch = new { catalog_layout = new { split_dir = "bottom", top_size = 35, hidden = "first" } } }, 200)));
            foreach (string bad in new[]
            {
                "\"calendar_layout\":{\"mode\":\"day\",\"split_dir\":\"top\",\"hidden\":\"none\"}", "\"calendar_layout\":{\"split_dir\":\"top\",\"hidden\":\"none\"}",
                "\"calendar_layout\":{\"mode\":\"month\",\"split_dir\":\"top\",\"hidden\":\"both\"}", "\"calendar_layout\":{\"mode\":\"month\",\"split_dir\":\"top\",\"hidden\":\"none\",\"left_size\":119}",
                "\"reports_layout\":{\"snap_open\":true,\"split_dir\":\"middle\",\"snap_size\":184}", "\"reports_layout\":{\"snap_open\":true,\"split_dir\":\"top\",\"snap_size\":119}",
                "\"reports_layout\":{\"snap_open\":true,\"split_dir\":\"top\",\"snap_size\":4001}", "\"reports_layout\":{\"split_dir\":\"top\",\"snap_size\":184}",
                "\"reports_layout\":{\"snap_open\":true,\"snap_size\":184}", "\"reports_layout\":{\"snap_open\":true,\"split_dir\":\"top\"}",
                "\"reports_layout\":null",
                "\"catalog_layout\":{\"split_dir\":\"top\",\"top_size\":4,\"hidden\":\"none\"}", "\"catalog_layout\":{\"split_dir\":\"top\",\"top_size\":96,\"hidden\":\"none\"}",
                "\"catalog_layout\":{\"split_dir\":\"vertical\",\"top_size\":50,\"hidden\":\"none\"}", "\"catalog_layout\":{\"split_dir\":\"top\",\"top_size\":50}",
            })
            {
                await SendJsonAsync("PUT", "ui-layout", "{\"patch\":{" + bad + "}}", 400);
            }
            Assert.Equal(saved, Panes(await SendAsync("GET", "ui-layout", null, 200)));

            // A bad group in the file falls back alone, and a file written before these fields still opens with its other values.
            string path = _store.GetUiPrefsPath(Deployment, "ha.lt");
            string text = File.ReadAllText(path);
            string broken = text.Replace("\"snap_size\": 900", "\"snap_size\": 9000");
            Assert.NotEqual(text, broken);
            File.WriteAllText(path, broken);
            Assert.Equal(saved.Split(' ')[0] + " " + defaults.Split(' ')[1] + " " + saved.Split(' ')[2], Panes(await SendAsync("GET", "ui-layout", null, 200)));
            File.WriteAllText(path, "{\"sidebar_mode\":\"slim\",\"reports_layout\":null}");
            JsonElement old = await SendAsync("GET", "ui-layout", null, 200);
            Assert.Equal(defaults, Panes(old));
            Assert.Equal("slim", old.GetProperty("sidebar_mode").GetString());

            // Written before the charts could be folded: they start folded, the rest of the group stays.
            File.WriteAllText(path, "{\"reports_layout\":{\"snap_open\":false,\"split_dir\":\"left\",\"snap_size\":900}}");
            Assert.Equal(saved.Split(' ')[1].Replace("true", "false"), (await SendAsync("GET", "ui-layout", null, 200)).GetProperty("reports_layout").GetRawText());

            File.WriteAllText(path, text);
            Assert.Equal(defaults, Panes(await SendAsync("DELETE", "ui-layout", null, 200)));
        }

        [Fact]
        public async Task Layout_reset_keeps_the_units_and_bad_or_late_saves_write_nothing()
        {
            object orders = new { table_id = "orders", patch = new { columns = new[] { new { key = "code", width = 150, visible = true, frozen = true } } } };
            await SendAsync("PUT", "ui-layout", orders, 200);
            await SendAsync("PUT", "ui-layout", new { patch = new { display_area_unit = "cm2" } }, 200);
            await SendAsync("PUT", "ui-layout", new { patch = new { display_area_unit = "ha" } }, 400);
            await SendAsync("PUT", "ui-layout", new { patch = new { } }, 400);
            await SendAsync("PUT", "ui-layout", new { table_id = "../orders", patch = new { columns = Array.Empty<object>() } }, 400);
            await SendAsync("PUT", "ui-layout", new { table_id = "orders", patch = new { columns = Enumerable.Range(0, 65).Select(i => new { key = "c" + i }) } }, 400);

            JsonElement reset = await SendAsync("DELETE", "ui-layout", null, 200);
            Assert.Empty(reset.GetProperty("tables").EnumerateObject());
            Assert.Equal("cm2", reset.GetProperty("display_area_unit").GetString());

            _documentAlive = false;
            await SendAsync("PUT", "ui-layout", orders, 409);
            _documentAlive = true;
            Assert.Empty((await SendAsync("GET", "ui-layout", null, 200)).GetProperty("tables").EnumerateObject());
            Assert.Empty(_http.All());
        }

        // ---- writes --------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("draft", "PATCH", "", "{\"expected_revision\":R,\"customer_name\":\"QA\"}", 200, "customer", "QA")]
        [InlineData("draft", "POST", "/publish", "{\"expected_revision\":R,\"expected_file_version\":0}", 200, "status", "sync")]
        [InlineData("ready", "POST", "/change-printer", "{\"expected_revision\":R,\"printer_id\":2,\"reason_code\":\"printer_load_balance\"}", 200, "printer", "Mimaki JV100")]
        [InlineData("ready", "POST", "/replace-file", "{\"expected_revision\":R,\"dropzone_rel_path\":\"QA/poster-01.tif\",\"reason_code\":\"customer_file_updated\"}", 200, "status", "sync")]
        [InlineData("ready", "POST", "/cancel", "{\"expected_revision\":R,\"reason_code\":\"customer_cancelled\"}", 200, "status", "cancelled")]
        [InlineData("done", "POST", "/reopen", "{\"expected_revision\":R,\"reason_code\":\"data_entry_correction\"}", 200, "status", "ready")]
        [InlineData("done", "PATCH", "/done-at", "{\"expected_revision\":R,\"done_at\":1797300000000,\"reason_text\":\"wrong day\"}", 200, "status", "done")]
        public async Task Single_writes_answer_with_the_new_row_and_refresh_only_that_order(
            string status, string method, string suffix, string body, int expected, string field, string value)
        {
            JsonElement row = await FirstRowAsync(status);
            int loads = _http.Paths("GET /api/orders?").Count;
            JsonElement changed = await SendJsonAsync(method, "orders/" + Id(row) + suffix, body.Replace("R", Revision(row).ToString()), expected);
            if (field != "status" || value != "ready")
            {
                Assert.Equal(value, changed.GetProperty("row").GetProperty(field).GetString());
            }
            Assert.Equal(Revision(row) + 1, Revision(changed.GetProperty("row")));

            await WaitForPushAsync("local.refresh", scope: "orders");
            JsonElement after = (await SendAsync("GET", "orders", null, 200)).GetProperty("rows").EnumerateArray().Single(r => Id(r) == Id(row));
            Assert.Equal(Revision(row) + 1, Revision(after));
            Assert.Equal(loads, _http.Paths("GET /api/orders?").Count);

            JsonElement stale = await SendJsonAsync(method, "orders/" + Id(row) + suffix, body.Replace("R", Revision(row).ToString()), 409);
            Assert.Equal("revision_conflict", stale.GetProperty("error_code").GetString());
        }

        [Fact]
        public async Task Reopening_keeps_the_completion_time_and_asks_the_workshop_to_look_again()
        {
            Assert.Contains("status = 'pending', seen_at = NULL", File.ReadAllText(Path.Combine(RepoRoot(), "server", "src", "db", "orders.rs")));
            OrderListItemResponse done = OfficeQaDataset.Generate().Orders.First(o => o.Status == "done" && o.SeenAt is not null);
            var server = new QaOfficeServer();
            server.SignIn("ha.lt", "QA", "manager", 1);
            using var http = new HttpClient(server) { BaseAddress = new Uri("http://qa.test") };
            using var body = new StringContent("{\"expected_revision\":" + done.Revision + "}", Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await http.PostAsync($"/api/orders/{done.Id}/reopen", body);
            JsonElement order = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("order");
            Assert.Equal(done.DoneAt, order.GetProperty("done_at").GetInt64());
            Assert.Equal(JsonValueKind.Null, order.GetProperty("seen_at").ValueKind);
        }

        [Fact]
        public async Task The_mock_opens_the_delivery_waves_of_the_server_and_counts_a_cancel_and_a_delete_as_two_revisions()
        {
            JsonElement row = await FirstRowAsync("draft");
            long id = Id(row), revision = Revision(row);
            const string Reason = ",\"reason_code\":\"data_entry_correction\"";
            async Task<string> WaveAsync(string method, string suffix, string body)
            {
                await SendJsonAsync(method, "orders/" + id + suffix, "{\"expected_revision\":" + revision++ + body + "}", 200);
                JsonElement order = (await SendAsync("GET", "orders/" + id, null, 200)).GetProperty("row");
                JsonElement summary = order.GetProperty("delivery_summary");
                return order.GetProperty("delivery_seq").GetInt32() + " " +
                    (summary.ValueKind == JsonValueKind.Null ? "-" : summary.GetProperty("aggregate_state").GetString() + " " + summary.GetProperty("wave_reason").GetString());
            }
            Assert.Equal("1 waiting_device ", await WaveAsync("POST", "/publish", ""));
            Assert.Equal("1 waiting_device ", await WaveAsync("PATCH", "", ",\"notes\":\"x\"" + Reason));
            Assert.Equal("2 waiting_device spec_changed", await WaveAsync("PATCH", "", ",\"quantity\":77" + Reason));
            Assert.Equal("3 waiting_device reassigned", await WaveAsync("PATCH", "", ",\"quantity\":78,\"performer_username\":\"other\"" + Reason));
            Assert.Equal("4 waiting_device printer_changed", await WaveAsync("POST", "/change-printer", ",\"printer_id\":3" + Reason));
            Assert.Equal("4 -", await WaveAsync("POST", "/complete", ",\"expected_file_version\":1" + Reason));
            Assert.Equal("5 waiting_device reopened", await WaveAsync("POST", "/reopen", Reason));

            string body = "{\"cancel_first\":true,\"items\":[{\"id\":" + id + ",\"expected_revision\":" + revision + "}]" + Reason + "}";
            JsonElement deleted = Assert.Single((await SendJsonAsync("POST", "orders/batch/soft-delete", body, 200)).GetProperty("succeeded").EnumerateArray());
            Assert.Equal((revision + 2, "cancelled"), (deleted.GetProperty("revision").GetInt64(), deleted.GetProperty("status").GetString()));
        }

        [Fact]
        public async Task Patch_forwards_only_known_fields_and_keeps_null_apart_from_missing()
        {
            JsonElement row = await FirstRowAsync("draft");
            string path = "orders/" + Id(row);
            await SendJsonAsync("PATCH", path, "{\"expected_revision\":" + Revision(row) + ",\"expected_delivery_at\":null,\"status\":\"done\"}", 200);
            await SendJsonAsync("PATCH", path, "{\"expected_revision\":" + (Revision(row) + 1) + ",\"notes\":\"x\"}", 200);
            List<string> sent = _http.Bodies("PATCH /api/" + path);
            Assert.Contains("\"expected_delivery_at\":null", sent[0]);
            Assert.DoesNotContain("status", sent[0]);
            Assert.DoesNotContain("expected_delivery_at", sent[1]);
        }

        [Fact]
        public async Task A_null_material_empties_a_draft_only_and_a_printer_change_takes_a_material()
        {
            JsonElement draft = await FirstRowAsync("draft");
            string path = "orders/" + Id(draft);
            JsonElement emptied = await SendJsonAsync("PATCH", path, "{\"expected_revision\":" + Revision(draft) + ",\"material_id\":null}", 200);
            Assert.Equal(JsonValueKind.Null, emptied.GetProperty("row").GetProperty("material").ValueKind);
            await SendJsonAsync("PATCH", path, "{\"expected_revision\":" + (Revision(draft) + 1) + ",\"material_id\":2}", 200);
            await SendJsonAsync("PATCH", path, "{\"expected_revision\":" + (Revision(draft) + 2) + ",\"notes\":\"x\"}", 200);
            List<string> sent = _http.Bodies("PATCH /api/" + path);
            Assert.Contains("\"material_id\":null", sent[0]);
            Assert.Contains("\"material_id\":2", sent[1]);
            Assert.DoesNotContain("material_id", sent[2]);

            JsonElement ready = await FirstRowAsync("ready");
            path = "orders/" + Id(ready);
            await SendJsonAsync("PATCH", path, "{\"expected_revision\":" + Revision(ready) + ",\"material_id\":null,\"reason_code\":\"data_entry_correction\"}", 400);
            string change = ",\"reason_code\":\"printer_load_balance\"";
            JsonElement both = await SendJsonAsync("POST", path + "/change-printer", "{\"expected_revision\":" + Revision(ready) + ",\"printer_id\":2,\"material_id\":3" + change + "}", 200);
            Assert.Equal(3, both.GetProperty("order").GetProperty("material_id").GetInt64());
            JsonElement printer = await SendJsonAsync("POST", path + "/change-printer", "{\"expected_revision\":" + (Revision(ready) + 1) + ",\"printer_id\":3" + change + "}", 200);
            Assert.Equal(3, printer.GetProperty("order").GetProperty("material_id").GetInt64());
            await SendJsonAsync("POST", path + "/change-printer", "{\"expected_revision\":" + (Revision(ready) + 2) + ",\"printer_id\":3,\"material_id\":2" + change + "}", 400); // a material alone goes through PATCH
            sent = _http.Bodies("POST /api/" + path + "/change-printer");
            Assert.Contains("\"material_id\":3", sent[0]);
            Assert.DoesNotContain("material_id", sent[1]);
        }

        [Theory]
        [InlineData("\"2\"")]
        [InlineData("true")]
        [InlineData("1.5")]
        [InlineData("[2]")]
        [InlineData("{}")]
        public async Task A_material_that_is_no_number_or_null_never_leaves_the_client(string value)
        {
            JsonElement draft = await FirstRowAsync("draft");
            string path = "orders/" + Id(draft);
            await SendJsonAsync("PATCH", path, "{\"expected_revision\":" + Revision(draft) + ",\"material_id\":" + value + "}", 400);
            Assert.Empty(_http.Bodies("PATCH /api/" + path));
        }

        [Fact]
        public async Task Create_duplicate_and_drafts_answer_201_and_deletes_answer_204()
        {
            Assert.Equal("QA", (await SendAsync("POST", "orders", new { customer_name = "QA", file_rel_path = "a/b.tif" }, 201))
                .GetProperty("order").GetProperty("customer_name").GetString());
            JsonElement drafts = await SendAsync("POST", "orders/batch-draft",
                new { dropzone_rel_paths = new[] { "QA/poster-01.tif", "QA/poster-02.tif" }, common = new { customer_name = "X" } }, 201);
            Assert.Equal(2, drafts.GetProperty("items").GetArrayLength());
            Assert.All(drafts.GetProperty("items").EnumerateArray(), // the table shows a draft from this answer, before Core has read it
                d => Assert.Equal(Id(d.GetProperty("order")), Id(d.GetProperty("row"))));
            await SendAsync("POST", "orders/batch-draft", new { rel_paths = new[] { "QA/poster-01.tif" } }, 400);

            JsonElement draft = await FirstRowAsync("draft");
            await SendAsync("POST", $"orders/{Id(draft)}/duplicate", null, 201);
            await SendAsync("DELETE", $"orders/{Id(draft)}", null, 400);
            await SendAsync("DELETE", $"orders/{Id(draft)}?expected_revision={Revision(draft)}", null, 204);
            JsonElement cancelled = await FirstRowAsync("cancelled");
            await SendAsync("POST", $"orders/{Id(cancelled)}/soft-delete", new { expected_revision = Revision(cancelled), reason_code = "duplicate_order" }, 204);
            await SendAsync("POST", $"orders/{Id(await FirstRowAsync("ready"))}/cancel", new { reason_code = "customer_cancelled" }, 400);
        }

        [Theory]
        [InlineData("ready")]
        [InlineData("done")]
        public async Task An_order_that_is_not_cancelled_is_deleted_only_when_the_page_says_cancel_first(string status)
        {
            List<JsonElement> rows = await RowsAsync(status);
            string one = $"orders/{Id(rows[0])}/soft-delete";
            Assert.Equal("order_immutable_in_status", (await SendAsync("POST", one, new { expected_revision = Revision(rows[0]), reason_code = "duplicate_order" }, 422)).GetProperty("error_code").GetString());
            await SendAsync("POST", one, new { expected_revision = Revision(rows[0]), reason_code = "duplicate_order", cancel_first = true }, 204);

            var items = new[] { new { id = Id(rows[1]), expected_revision = Revision(rows[1]) } };
            JsonElement refused = await SendAsync("POST", "orders/batch/soft-delete", new { items, reason_code = "duplicate_order" }, 200);
            Assert.Equal("order_immutable_in_status", refused.GetProperty("failed")[0].GetProperty("error_code").GetString());
            JsonElement done = await SendAsync("POST", "orders/batch/soft-delete", new { items, reason_code = "duplicate_order", cancel_first = true }, 200);
            Assert.Equal(Id(rows[1]), done.GetProperty("succeeded")[0].GetProperty("id").GetInt64());

            // Unset stays off the wire, as from the WPF screens, which use the same request types.
            foreach (string path in new[] { one, "orders/batch/soft-delete" })
            {
                Assert.Equal(new[] { false, true }, _http.Bodies("POST /api/" + path).Select(b => b.Contains("\"cancel_first\":true")));
                Assert.DoesNotContain("cancel_first", _http.Bodies("POST /api/" + path)[0]);
            }
        }

        [Fact]
        public async Task A_draft_without_a_file_is_created_refused_for_publishing_and_takes_a_path_later()
        {
            JsonElement created = await SendAsync("POST", "orders", new { received_date = "2026-12-16" }, 201);
            JsonElement row = created.GetProperty("row");
            Assert.False(row.TryGetProperty("path_source_type", out JsonElement source) && source.ValueKind != JsonValueKind.Null);
            Assert.Equal("awaiting_file", row.GetProperty("ds923").GetString());
            Assert.Equal("in_dropzone", row.GetProperty("ds918").GetString()); // shown as never released, not as contact lost
            Assert.DoesNotContain("file_rel_path", Assert.Single(_http.Bodies("POST /api/orders")));
            string path = "orders/" + Id(row);
            await SendAsync("POST", path + "/publish", new { expected_revision = Revision(row) }, 400);
            JsonElement attached = await SendAsync("PATCH", path, new { expected_revision = Revision(row), manual_file_rel_path = "2026-12-16/a.tif" }, 200);
            Assert.Equal("manual", attached.GetProperty("row").GetProperty("path_source_type").GetString());
            Assert.NotEqual("awaiting_file", attached.GetProperty("row").GetProperty("ds923").GetString());
        }

        [Fact]
        public async Task Complete_goes_through_the_batch_route_with_the_file_generation_core_loaded()
        {
            JsonElement row = await FirstRowAsync("ready");
            // The page's own file version is ignored: the pinned values are those of the loaded row.
            JsonElement result = (await SendAsync("POST", $"orders/{Id(row)}/complete",
                new { expected_revision = Revision(row), expected_file_version = 99, reason_code = "late_completion_cover" }, 200)).GetProperty("results")[0];
            Assert.Equal(new[] { "client_op_id", "current_file_version", "current_revision", "error_code", "id", "status" }, Names(result));
            Assert.Equal("completed", result.GetProperty("status").GetString());
            Assert.Equal(Revision(row) + 1, result.GetProperty("current_revision").GetInt64());

            Assert.Empty(_http.Paths($"POST /api/orders/{Id(row)}/complete"));
            JsonElement sent = JsonDocument.Parse(_http.Bodies("POST /api/orders/batch/complete").Single()).RootElement.GetProperty("items")[0];
            Assert.Equal(row.GetProperty("file_version").GetInt32(), sent.GetProperty("expected_file_version").GetInt32());
            Assert.Equal(row.GetProperty("file_generation").GetString(), sent.GetProperty("expected_file_generation").GetString());
            Assert.False(sent.TryGetProperty("client_op_id", out _));
        }

        [Fact]
        public async Task Batch_complete_reports_each_item_and_keeps_the_server_limit()
        {
            List<JsonElement> ready = await RowsAsync("ready");
            JsonElement results = (await SendAsync("POST", "orders/batch/complete", new
            {
                reason_code = "late_completion_cover",
                items = new[]
                {
                    new { id = Id(ready[0]), expected_revision = Revision(ready[0]) },
                    new { id = Id(ready[1]), expected_revision = Revision(ready[1]) + 5 },
                    new { id = 999999L, expected_revision = 1L },
                },
            }, 200)).GetProperty("results");
            Assert.Equal(new[] { "completed", "conflict", "rejected" }, results.EnumerateArray().Select(r => r.GetProperty("status").GetString()));
            Assert.Equal(new[] { null, "revision_conflict", "order_not_found" }, results.EnumerateArray().Select(r => r.GetProperty("error_code").GetString()));

            var tooMany = ready.Take(51).Select(r => new { id = Id(r), expected_revision = Revision(r) }).ToArray();
            await SendAsync("POST", "orders/batch/complete", new { items = tooMany }, 400);
            await SendAsync("POST", "orders/batch/complete", new { items = new[] { tooMany[0], tooMany[0] } }, 400);
            await SendAsync("POST", "orders/batch/complete", new { items = Array.Empty<object>() }, 400);
        }

        [Fact]
        public async Task Manual_order_without_a_generation_is_rejected_before_sending()
        {
            _http.Override = r => r.RequestUri.AbsolutePath == "/api/orders/7"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order\":{\"id\":7,\"revision\":3,\"file_version\":1,\"path_source_type\":\"manual\"}}")
                : null;
            JsonElement result = (await SendAsync("POST", "orders/7/complete", new { expected_revision = 3 }, 200)).GetProperty("results")[0];
            Assert.Equal("rejected", result.GetProperty("status").GetString());
            Assert.Equal("file_missing_for_operation", result.GetProperty("error_code").GetString());
            Assert.Empty(_http.Paths("POST /api/orders/batch/complete"));
        }

        [Theory]
        [InlineData("publish", "draft", "{\"items\":I}")]
        [InlineData("cancel", "ready", "{\"items\":I,\"reason_code\":\"customer_cancelled\"}")]
        [InlineData("reopen", "done", "{\"items\":I,\"reason_code\":\"data_entry_correction\"}")]
        [InlineData("soft-delete", "cancelled", "{\"items\":I,\"reason_code\":\"duplicate_order\"}")]
        [InlineData("delete-drafts", "draft", "{\"items\":I}")]
        [InlineData("change-printer", "draft", "{\"items\":I,\"printer_id\":3}")]
        [InlineData("patch-fields", "draft", "{\"items\":I,\"customer_name\":\"Z\",\"draft_only\":true}")]
        public async Task Batch_writes_keep_the_server_reply(string action, string status, string body)
        {
            List<JsonElement> rows = await RowsAsync(status);
            string items = $"[{{\"id\":{Id(rows[0])},\"expected_revision\":{Revision(rows[0])}}},{{\"id\":{Id(rows[1])},\"expected_revision\":999}}]";
            JsonElement reply = await SendJsonAsync("POST", "orders/batch/" + action, body.Replace("I", items), 200);
            Assert.Equal(Id(rows[0]), reply.GetProperty("succeeded")[0].GetProperty("id").GetInt64());
            Assert.Equal("revision_conflict", reply.GetProperty("failed")[0].GetProperty("error_code").GetString());
            await SendJsonAsync("POST", "orders/batch/" + action, "{}", 400);
        }

        [Fact]
        public async Task Duplicates_are_split_by_fifty_and_a_lost_reply_stays_pending_until_replayed()
        {
            List<JsonElement> rows = await RowsAsync("done");
            var items = rows.Take(51).Select(r => new { id = Id(r), expected_revision = Revision(r) }).ToArray();
            JsonElement reply = await SendAsync("POST", "orders/batch/duplicate", new { received_date = "2026-12-16", items }, 200);
            Assert.Equal(51, reply.GetProperty("succeeded").GetArrayLength());
            Assert.Equal(0, reply.GetProperty("batches").GetArrayLength());
            Assert.Equal(2, _http.Bodies("POST /api/orders/batch/duplicate").Count);

            _http.Override = r => r.RequestUri.AbsolutePath.EndsWith("/batch/duplicate", StringComparison.Ordinal)
                ? StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{\"error_code\":\"internal_error\",\"message\":\"x\"}") : null;
            JsonElement lost = await SendAsync("POST", "orders/batch/duplicate", new { items = items.Take(1) }, 200);
            Assert.Equal("internal_error", lost.GetProperty("last_error_code").GetString());
            JsonElement pending = (await SendAsync("GET", "orders/batch/duplicate/pending", null, 200)).GetProperty("batches")[0];
            Assert.Equal("pending", pending.GetProperty("status").GetString());
            Assert.False(pending.TryGetProperty("payload_utf8_base64", out _));

            // The user presses again: refused as a whole and nothing is sent.
            JsonElement again = await SendAsync("POST", "orders/batch/duplicate", new { items = items.Take(2) }, 409);
            Assert.Equal("duplicate_in_progress", again.GetProperty("error_code").GetString());
            Assert.Equal("Err_duplicate_in_progress", again.GetProperty("message").GetString());
            Assert.Equal(new[] { items[0].id }, again.GetProperty("order_ids").EnumerateArray().Select(i => i.GetInt64()));
            Assert.Equal(3, _http.Bodies("POST /api/orders/batch/duplicate").Count);

            _http.Override = null;
            await _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 1 });
            Assert.Equal(0, (await SendAsync("GET", "orders/batch/duplicate/pending", null, 200)).GetProperty("batches").GetArrayLength());
            List<string> bodies = _http.Bodies("POST /api/orders/batch/duplicate");
            Assert.Equal(bodies[2], bodies[3]);
            JsonElement outcome = Assert.Single(_pushed, p => p.Name == "duplicates").Data;
            Assert.Equal(new[] { "failed", "last_error", "succeeded" }, Names(outcome));
            Assert.Equal(items[0].id, outcome.GetProperty("succeeded")[0].GetProperty("source_id").GetInt64());
            Assert.Equal(JsonValueKind.Null, outcome.GetProperty("last_error").ValueKind);
        }

        [Theory]
        [InlineData("refused", "validation_failed")]
        [InlineData("unreadable", "duplicate_pending_unreadable")]
        [InlineData("account switched", null)]
        public async Task A_replay_tells_the_page_why_a_batch_ended_but_never_the_next_account(string change, string? expected)
        {
            JsonElement row = await FirstRowAsync("done");
            HttpStatusCode reply = HttpStatusCode.ServiceUnavailable;
            _http.Override = r =>
            {
                if (!r.RequestUri.AbsolutePath.EndsWith("/batch/duplicate", StringComparison.Ordinal))
                {
                    return null;
                }
                if (change == "account switched" && reply != HttpStatusCode.ServiceUnavailable)
                {
                    SignIn("coordinator", session: 2);
                }
                return StubHttpHandler.JsonResponse(reply, "{\"error_code\":\"validation_failed\",\"message\":\"x\"}");
            };
            await SendAsync("POST", "orders/batch/duplicate", new { items = new[] { new { id = Id(row), expected_revision = Revision(row) } } }, 200);
            reply = (HttpStatusCode)422;
            if (change == "unreadable")
            {
                File.WriteAllBytes(_store.GetDuplicatePendingPath(Deployment, "ha.lt"), new byte[] { 1 });
                File.WriteAllBytes(_store.GetDuplicatePendingPath(Deployment, "ha.lt") + ".bak", new byte[] { 1 });
            }
            await _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 1 });
            List<JsonElement> told = _pushed.Where(p => p.Name == "duplicates").Select(p => p.Data).ToList();
            if (expected is null)
            {
                Assert.Empty(told);
                Assert.DoesNotContain(_pushed, p => p.Name == "local.refresh" && p.Data.GetProperty("scope").GetString() == "duplicates");
                return;
            }
            Assert.Equal(expected, Assert.Single(told).GetProperty("last_error").GetString());
        }

        [Fact]
        public async Task An_explicit_repeat_makes_a_second_batch()
        {
            JsonElement row = await FirstRowAsync("done");
            _http.Override = r => r.RequestUri.AbsolutePath.EndsWith("/batch/duplicate", StringComparison.Ordinal)
                ? StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{\"error_code\":\"internal_error\",\"message\":\"x\"}") : null;
            var items = new[] { new { id = Id(row), expected_revision = Revision(row) } };
            await SendAsync("POST", "orders/batch/duplicate", new { items }, 200);
            await SendAsync("POST", "orders/batch/duplicate", new { items }, 409);
            Assert.Equal(2, (await SendAsync("POST", "orders/batch/duplicate", new { items, allow_repeat = true }, 200)).GetProperty("batches").GetArrayLength());
        }

        [Fact]
        public async Task Seen_is_written_only_for_the_performer_of_a_pending_published_order()
        {
            JsonElement other = await FirstRowAsync("ready");
            await SendAsync("POST", $"orders/{Id(other)}/seen", new { expected_file_version = 1 }, 403);
            Assert.Empty(_http.Bodies($"POST /api/orders/{Id(other)}/seen"));

            _actor!.Username = "an.nv";
            JsonElement mine = (await RowsAsync("ready")).First(r => r.GetProperty("performer_username").GetString() == "an.nv" &&
                r.GetProperty("seenAt_sort").ValueKind == JsonValueKind.Null);
            int version = mine.GetProperty("file_version").GetInt32();
            Assert.True((await SendAsync("POST", $"orders/{Id(mine)}/seen", new { expected_file_version = version + 1 }, 200)).GetProperty("ignored_stale").GetBoolean());
            Assert.Empty(_http.Bodies($"POST /api/orders/{Id(mine)}/seen"));
            Assert.Equal(JsonValueKind.Number,
                (await SendAsync("POST", $"orders/{Id(mine)}/seen", new { expected_file_version = version }, 200)).GetProperty("seen_at").ValueKind);
        }

        [Theory]
        [InlineData("complete")]
        [InlineData("seen")]
        public async Task A_document_replaced_while_the_order_is_read_writes_nothing(string action)
        {
            JsonElement row = (await RowsAsync("ready")).First(r => r.GetProperty("performer_username").GetString() == "an.nv" &&
                r.GetProperty("seenAt_sort").ValueKind == JsonValueKind.Null);
            _actor!.Username = "an.nv"; // new session: no loaded rows, so both actions read the order first
            _http.Gate = r =>
            {
                _documentAlive &= r.RequestUri.AbsolutePath != $"/api/orders/{Id(row)}";
                return Task.CompletedTask;
            };
            var body = new { expected_revision = Revision(row), expected_file_version = row.GetProperty("file_version").GetInt32() };
            Assert.Equal("stale_window", (await SendAsync("POST", $"orders/{Id(row)}/{action}", body, 409)).GetProperty("error_code").GetString());
            Assert.Empty(_http.Paths("POST "));
        }

        // ---- catalogs and dropzone -----------------------------------------------------------------------------------

        [Fact]
        public async Task Catalogs_merge_the_four_lists_with_their_tokens()
        {
            JsonElement catalogs = await SendAsync("GET", "catalogs", null, 200);
            Assert.Equal(new[] { "materials", "post_processes", "printer_materials", "printers" }, Names(catalogs));
            foreach (string field in new[] { "id", "read_token", "delete_action" })
            {
                Assert.True(catalogs.GetProperty("printers")[0].TryGetProperty(field, out _), field);
            }
            Assert.Equal(new[] { "material_ids", "printer_id", "read_token" }, Names(catalogs.GetProperty("printer_materials")[0]));
        }

        [Fact]
        public async Task Catalogs_read_for_the_previous_session_do_not_count_as_fresh_and_reads_take_turns()
        {
            int open = 0;
            int most = 0;
            bool switched = false;
            _http.Gate = async r =>
            {
                if (r.RequestUri.AbsolutePath != "/api/catalogs/printers")
                {
                    return;
                }
                most = Math.Max(most, Interlocked.Increment(ref open));
                await Task.Delay(30);
                if (!switched)
                {
                    switched = true;
                    SignIn("manager", session: 2);
                    Assert.True(_bridge.HasSession);
                }
                Interlocked.Decrement(ref open);
            };
            await SendAsync("GET", "catalogs", null, 200);
            await SendAsync("GET", "orders", null, 200);
            Assert.Equal(2, _http.Paths("GET /api/catalogs/printers").Count(p => !p.Contains("/materials")));
            await Task.WhenAll(SendAsync("GET", "catalogs", null, 200), SendAsync("GET", "catalogs", null, 200));
            Assert.Equal(1, most);
        }

        [Fact]
        public async Task Unreadable_catalogs_never_hide_the_rows_or_a_finished_save()
        {
            bool down = true;
            _http.Override = r => down && r.RequestUri.AbsolutePath.StartsWith("/api/catalogs/", StringComparison.Ordinal)
                ? StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{\"error_code\":\"internal_error\",\"message\":\"x\"}") : null;
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            Assert.True(list.GetProperty("catalogs_unavailable").GetBoolean());
            JsonElement row = list.GetProperty("rows").EnumerateArray().First(r => r.GetProperty("status").GetString() == "draft" && r.GetProperty("finishes").GetArrayLength() != 0);
            Assert.StartsWith("#", row.GetProperty("finishes")[0].GetString());

            JsonElement saved = await SendAsync("PATCH", "orders/" + Id(row), new { expected_revision = Revision(row), customer_name = "QA" }, 200);
            Assert.True(saved.GetProperty("catalogs_unavailable").GetBoolean());
            Assert.Equal("QA", saved.GetProperty("row").GetProperty("customer").GetString());
            Assert.Equal(Revision(row) + 1, Revision(saved.GetProperty("row")));
            Assert.True((await SendAsync("GET", "orders/" + Id(row), null, 200)).GetProperty("catalogs_unavailable").GetBoolean());

            // The page's retry: once the catalogs read again, the names are back and the field is gone.
            await SendAsync("GET", "catalogs", null, 503);
            down = false;
            await SendAsync("GET", "catalogs", null, 200);
            list = await SendAsync("GET", "orders", null, 200);
            Assert.False(list.TryGetProperty("catalogs_unavailable", out _));
            Assert.DoesNotContain(list.GetProperty("rows").EnumerateArray().SelectMany(r => r.GetProperty("finishes").EnumerateArray()), f => f.GetString()!.StartsWith("#"));
        }

        [Fact]
        public void A_reconnected_page_hears_that_its_session_is_over()
        {
            _bridge.OnStreamOpened();
            Assert.DoesNotContain(_pushed, p => p.Name == "session_revoked");
            _api.SetBearerToken(null);
            _bridge.OnStreamOpened();
            Assert.Single(_pushed, p => p.Name == "session_revoked");
            Assert.Equal(2, _pushed.Count(p => p.Name == "local.nas_status"));
        }

        [Theory]
        [InlineData("orders/batch/complete", "{\"items\":[null]}")]
        [InlineData("orders/batch/duplicate", "{\"items\":[null]}")]
        [InlineData("exports/xlsx", "{\"load_id\":\"L\",\"scope\":\"filtered\",\"rows\":[null],\"selected_ids\":[],\"columns\":[\"code\"]}")]
        public async Task A_null_list_item_is_a_bad_request(string path, string body)
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            JsonElement error = await SendJsonAsync("POST", path, body.Replace("\"L\"", "\"" + list.GetProperty("load_id").GetString() + "\""), 400);
            Assert.Equal("validation_failed", error.GetProperty("error_code").GetString());
            Assert.Empty(_http.Paths("POST "));
        }

        [Fact]
        public async Task Picked_files_are_checked_staged_and_returned_as_items()
        {
            _native.PickFiles = root => Task.FromResult<IReadOnlyList<string>?>(new[]
            {
                root + @"\2026\a.tif", root + @"\2026\A.TIF", @"\\10.0.0.10\SanXuat\b.tif", root + @"\#recycle\c.tif", root + @"\notes.txt",
            });
            JsonElement picked = await SendAsync("POST", "dropzone/pick", null, 200);
            Assert.Equal(new[] { "2026/a.tif" }, picked.GetProperty("added").EnumerateArray().Select(p => p.GetString()));
            Assert.Equal(new[] { "outside_xuat_file", "forbidden_system_segment", "unsupported_extension" },
                picked.GetProperty("rejected").EnumerateArray().Select(p => p.GetProperty("reason").GetString()));
            Assert.Contains(picked.GetProperty("items").EnumerateArray(), i => i.GetProperty("rel_path").GetString() == "2026/a.tif");

            JsonElement removed = await SendAsync("POST", "dropzone/files/remove", new { rel_paths = new[] { "2026/a.tif" } }, 200);
            Assert.DoesNotContain(removed.GetProperty("items").EnumerateArray(), i => i.GetProperty("rel_path").GetString() == "2026/a.tif");

            _native.PickFiles = _ => Task.FromResult<IReadOnlyList<string>?>(null);
            await SendAsync("POST", "dropzone/pick", null, 204);
        }

        [Fact]
        public async Task Dropped_files_are_staged_by_the_host_and_the_page_hears_only_their_tray_names()
        {
            string root = _store.LoadConfig().OfficeDropzoneUncRoot;
            StageDropzoneFilesResponse staged = (await _bridge.DropAsync(new[] { root + @"\2026\a.tif", @"C:\Users\qa\private.tif" }))!;
            Assert.Equal(new[] { "2026/a.tif" }, staged.Added);
            Assert.Equal("private.tif", Assert.Single(staged.Rejected).RelPath);
            await WaitForPushAsync("local.refresh", scope: "dropzone");
            // The tray is shared: the page picks the files of its own drop, so it has to hear which ones they are.
            (string Name, JsonElement Data) own = Assert.Single(_pushed, p => p.Name == "local.tray_added");
            Assert.Equal("2026/a.tif", Assert.Single(own.Data.GetProperty("added").EnumerateArray()).GetString());
            Assert.Contains(own.Data.GetProperty("items").EnumerateArray(), f => f.GetProperty("rel_path").GetString() == "2026/a.tif");
            Assert.All(_pushed, p => Assert.DoesNotContain("private", p.Data.GetRawText()));
            Assert.All(_pushed, p => Assert.DoesNotContain("\\\\", p.Data.GetRawText()));

            _http.Clear();
            SignIn("operator");
            Assert.Null(await _bridge.DropAsync(new[] { root + @"\2026\b.tif" }));
            _api.SetBearerToken(null);
            Assert.Null(await _bridge.DropAsync(new[] { root + @"\2026\b.tif" }));
            Assert.Empty(_http.All());
        }

        [Fact]
        public async Task Files_dropped_before_another_sign_in_are_not_announced_to_the_next_person()
        {
            bool switched = false;
            _http.Gate = r =>
            {
                if (!switched && r.Method == HttpMethod.Post && r.RequestUri.AbsolutePath == "/api/dropzone/files")
                {
                    switched = true;
                    SignIn("manager", session: 2);
                }
                return Task.CompletedTask;
            };
            string root = _store.LoadConfig().OfficeDropzoneUncRoot;
            await _bridge.DropAsync(new[] { root + @"\2026\a.tif" });
            Assert.True(switched);
            await WaitForPushAsync("local.refresh", scope: "dropzone"); // the shared tray still changed
            Assert.DoesNotContain(_pushed, p => p.Name == "local.tray_added");
        }

        // ---- images --------------------------------------------------------------------------------------------------

        [Fact]
        public async Task Order_image_uses_the_loaded_key_and_the_seventh_parallel_image_is_told_to_retry()
        {
            List<JsonElement> rows = await RowsAsync("ready");
            LocalResponse one = await RawAsync("GET", $"orders/{Id(rows[0])}/thumbnail", null);
            Assert.Equal(200, one.Status);
            Assert.Equal("image/jpeg", one.ContentType);
            Assert.Equal(new byte[] { 0xFF, 0xD8 }, one.Body.Take(2).ToArray());

            var gate = new TaskCompletionSource<bool>();
            _http.Gate = r => r.RequestUri.AbsolutePath.EndsWith("/thumbnail", StringComparison.Ordinal) ? gate.Task : Task.CompletedTask;
            List<Task<LocalResponse>> six = rows.Skip(1).Take(OfficeBridge.MaxConcurrentImages)
                .Select(r => RawAsync("GET", $"orders/{Id(r)}/thumbnail", null)).ToList();
            LocalResponse seventh = await RawAsync("GET", $"orders/{Id(rows[8])}/thumbnail", null);
            Assert.Equal(503, seventh.Status);
            Assert.Contains("thumbnail_queue_full", Encoding.UTF8.GetString(seventh.Body));
            Assert.Contains(seventh.ExtraHeaders, h => h.Key == "Retry-After");
            gate.SetResult(true);
            Assert.All(await Task.WhenAll(six), r => Assert.Equal(200, r.Status));
            Assert.Equal(200, (await RawAsync("GET", $"orders/{Id(rows[8])}/thumbnail", null)).Status);
        }

        [Fact]
        public async Task Dropzone_image_needs_a_path_and_a_key()
        {
            Assert.Equal(200, (await RawAsync("GET", "dropzone/files/thumbnail?rel_path=QA/poster-01.tif&v=qa-dz-1&view=detail", null)).Status);
            await SendAsync("GET", "dropzone/files/thumbnail?rel_path=QA/poster-01.tif", null, 400);
            await SendAsync("GET", "dropzone/files/thumbnail?rel_path=QA/poster-01.tif&v=../x", null, 404);
        }

        // ---- SMB -----------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("manual", "a/b.tif", null, true, @"\\10.0.0.10\SanXuat\a\b.tif")]
        [InlineData("manual", "1/2/3/4/5/b.tif", null, true, @"\\10.0.0.10\SanXuat\1\2\3\4\5\b.tif")]
        [InlineData("manual", "b.tif", null, true, null)]
        [InlineData("manual", "1/2/3/4/5/6/b.tif", null, true, null)]
        [InlineData("manual", "../b.tif", null, true, null)]
        [InlineData("manual", "a/b.exe", null, true, null)]
        [InlineData("dropzone", "2026-12-16/PW-1_v2_x.tif", null, true, @"\\10.0.0.10\SanXuat\2026-12-16\PW-1_v2_x.tif")]
        [InlineData("dropzone", "2026-12-16/PW-1_v1_x.tif", null, true, null)]
        [InlineData("dropzone", "2026-12-16/sub/PW-1_v2_x.tif", null, true, null)]
        [InlineData("dropzone", null, "khach/in.pdf", false, @"\\10.0.0.10\XuatFile\khach\in.pdf")]
        [InlineData("dropzone", null, "1/2/3/4/5/6/7/8/9/10/in.pdf", false, null)]
        [InlineData("dropzone", null, "CON.tif", false, null)]
        [InlineData(null, "a/b.tif", null, true, null)]
        public void Smb_target_follows_the_record_source(string? source, string? file, string? dropzone, bool published, string? expected)
        {
            var order = new OrderRecord
            {
                Code = "PW-1", FileVersion = 2, PathSourceType = source, FileRelPath = file, DropzoneRelPath = dropzone, PublishedAt = published ? 1 : null,
            };
            Assert.Equal(expected, OfficeBridge.ResolveTarget(new ClientConfig(), order)?.FullPath);
        }

        [Theory]
        [InlineData(160, true)]
        [InlineData(161, false)]
        public void Managed_file_path_stops_at_160_utf16_units(int length, bool accepted)
        {
            const string prefix = "2026-12-16/PW-1_v2_";
            string rel = prefix + new string('x', length - "SanXuat/".Length - prefix.Length - 4) + ".tif";
            var order = new OrderRecord { Code = "PW-1", FileVersion = 2, PathSourceType = "dropzone", FileRelPath = rel, PublishedAt = 1 };
            Assert.Equal(accepted, OfficeBridge.ResolveTarget(new ClientConfig(), order) is not null);
        }

        [Fact]
        public async Task Smb_open_takes_the_path_from_the_record_and_maps_every_result()
        {
            JsonElement row = await FirstRowAsync("ready");
            var opened = new List<string>();
            SmbOpenResult result = SmbOpenResult.Opened;
            _native.Open = (target, mode, _) =>
            {
                opened.Add(mode + " " + target.FullPath);
                return Task.FromResult(result);
            };
            var body = new { order_id = Id(row), file_version = row.GetProperty("file_version").GetInt32() };
            await SendAsync("POST", "smb/open", body, 204);
            Assert.StartsWith(@"Open \\10.0.0.10\SanXuat\", opened.Single());
            await SendAsync("POST", "smb/reveal", body, 204);
            Assert.StartsWith("Reveal ", opened[1]);
            await SendAsync("POST", "smb/open", new { rel_path = "QA/poster-01.tif" }, 204);
            Assert.Equal(@"Open \\10.0.0.10\XuatFile\QA\poster-01.tif", opened[2]);
            JsonElement draft = await FirstRowAsync("draft");
            await SendAsync("POST", "smb/open", new { order_id = Id(draft), file_version = 0 }, 204);
            Assert.StartsWith(@"Open \\10.0.0.10\XuatFile\", opened[3]);

            result = SmbOpenResult.FileMissing;
            Assert.Equal("file_missing", (await SendAsync("POST", "smb/open", body, 404)).GetProperty("error_code").GetString());
            result = SmbOpenResult.SmbUnreachable;
            Assert.Equal("smb_unreachable", (await SendAsync("POST", "smb/open", body, 503)).GetProperty("error_code").GetString());

            opened.Clear();
            Assert.Equal("file_version_conflict", (await SendAsync("POST", "smb/open",
                new { body.order_id, file_version = body.file_version + 1 }, 409)).GetProperty("error_code").GetString());
            await SendAsync("POST", "smb/open", new { rel_path = "QA/not-staged.tif" }, 404);
            await SendAsync("POST", "smb/open", new { rel_path = "QA/poster-01.tif", body.order_id }, 400);
            await SendAsync("POST", "smb/open", new { }, 400);
            _documentAlive = false;
            Assert.Equal("stale_window", (await SendAsync("POST", "smb/open", body, 409)).GetProperty("error_code").GetString());
            Assert.Empty(opened);
        }

        // ---- Excel export --------------------------------------------------------------------------------------------

        [Fact]
        public async Task Export_writes_the_selection_and_reports_a_cancelled_dialog()
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            Assert.False((await SendAsync("POST", "exports/xlsx", Export(list), 200)).GetProperty("saved").GetBoolean());

            string target = Path.Combine(_tmp.Path, "orders.xlsx");
            File.WriteAllText(target, "old");
            _native.PickSavePath = _ => Task.FromResult<string?>(target);
            long[] selected = list.GetProperty("rows").EnumerateArray().Take(3).Select(Id).ToArray();
            JsonElement saved = await SendAsync("POST", "exports/xlsx", Export(list, "selection", selected), 200);
            Assert.True(saved.GetProperty("saved").GetBoolean());
            Assert.Equal(new[] { "saved" }, Names(saved));
            Assert.Equal((byte)'P', File.ReadAllBytes(target)[0]);
            Assert.Empty(Directory.GetFiles(_tmp.Path, "*.tmp.*"));
        }

        [Fact]
        public async Task Export_names_the_file_states_of_a_draft_as_the_table_does()
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            long draft = Id(list.GetProperty("rows").EnumerateArray().First(r => r.GetProperty("status").GetString() == "draft"));
            string target = Path.Combine(_tmp.Path, "draft.xlsx");
            _native.PickSavePath = _ => Task.FromResult<string?>(target);
            await SendAsync("POST", "exports/xlsx", Export(list, new[] { "code", "customer", "status", "ds923", "ds918" }, "selection", draft), 200);
            using var zip = System.IO.Compression.ZipFile.OpenRead(target);
            string text = string.Concat(zip.Entries.Where(e => e.Name.EndsWith(".xml", StringComparison.Ordinal)).Select(e =>
            {
                using var reader = new StreamReader(e.Open());
                return reader.ReadToEnd();
            }));
            Assert.Contains("Trong khay nh\u1eadp", text);
            Assert.Contains("Ch\u01b0a ph\u00e1t h\u00e0nh", text);
            Assert.DoesNotContain("Kh\u00f4ng ki\u1ec3m tra \u0111\u01b0\u1ee3c", text);
        }

        [Fact]
        public async Task Export_refuses_bad_requests_before_any_dialog()
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            _native.PickSavePath = _ => throw new InvalidOperationException("dialog must stay closed");
            long first = Id(list.GetProperty("rows")[0]);
            await SendAsync("POST", "exports/xlsx", Export(list, "selection"), 400);
            await SendAsync("POST", "exports/xlsx", Export(list, "selection", 999999), 400);
            await SendAsync("POST", "exports/xlsx", Export(list, "filtered", first), 400);
            await SendAsync("POST", "exports/xlsx", Export(list, columns: new[] { "code", "customer", "status", "nope" }), 400);
            await SendAsync("POST", "exports/xlsx", Export(list, columns: new[] { "code", "customer", "status", "zone" }), 403);
            string loadId = list.GetProperty("load_id").GetString()!;
            var row = new { id = first, revision = Revision(list.GetProperty("rows")[0]) };
            object Body(string id, params object[] rows) => new { load_id = id, scope = "filtered", rows, selected_ids = Array.Empty<long>(), columns = new[] { "code", "customer", "status" } };
            await SendAsync("POST", "exports/xlsx", Body(loadId), 400);
            await SendAsync("POST", "exports/xlsx", Body(loadId, row, row), 400);
            Assert.Equal("stale_view", (await SendAsync("POST", "exports/xlsx", Body(loadId, new { row.id, revision = row.revision + 1 }), 409)).GetProperty("error_code").GetString());
            await SendAsync("POST", "exports/xlsx", Body("orders-999", row), 409);
            await SendAsync("POST", "exports/xlsx", Body("1", row), 409);
        }

        [Theory]
        [InlineData("order changed", 409, "stale_view")]
        [InlineData("page reloaded", 409, "stale_window")]
        [InlineData("connection lost", 409, "stale_view")]
        [InlineData("role changed", 403, "forbidden_role")]
        public async Task Anything_that_changes_while_the_dialog_is_open_leaves_the_target_untouched(string change, int status, string code)
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            _bridge.SetLive(true);
            string target = Path.Combine(_tmp.Path, "orders.xlsx");
            File.WriteAllText(target, "old");
            _native.PickSavePath = async _ =>
            {
                _now = _now.AddSeconds(1);
                switch (change)
                {
                    case "order changed":
                        await _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderId = Id(list.GetProperty("rows")[0]) });
                        break;
                    case "page reloaded":
                        _documentAlive = false;
                        break;
                    case "connection lost":
                        _bridge.SetLive(false);
                        break;
                    default:
                        _http.Server.SignIn("ha.lt", "QA", "operator", 1);
                        break;
                }
                return target;
            };
            JsonElement error = await SendAsync("POST", "exports/xlsx", Export(list), status);
            Assert.Equal(code, error.GetProperty("error_code").GetString());
            Assert.Equal("old", File.ReadAllText(target));
            Assert.Empty(Directory.GetFiles(_tmp.Path, "*.tmp.*"));
        }

        [Fact]
        public async Task A_file_that_appears_after_the_dialog_is_not_overwritten()
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            string target = Path.Combine(_tmp.Path, "new.xlsx");
            _native.PickSavePath = _ =>
            {
                // The next server read is the last look before the file appears.
                _http.Gate = r =>
                {
                    File.WriteAllText(target, "someone else");
                    return Task.CompletedTask;
                };
                return Task.FromResult<string?>(target);
            };
            Assert.Equal("export_write_failed", (await SendAsync("POST", "exports/xlsx", Export(list), 500)).GetProperty("error_code").GetString());
            Assert.Equal("someone else", File.ReadAllText(target));
            Assert.Empty(Directory.GetFiles(_tmp.Path, "*.tmp.*"));
        }

        [Fact]
        public async Task Second_dialog_and_locked_target_have_their_own_codes()
        {
            JsonElement list = await SendAsync("GET", "orders", null, 200);
            string target = Path.Combine(_tmp.Path, "locked.xlsx");
            File.WriteAllText(target, "old");
            _native.PickSavePath = async _ =>
            {
                Assert.Equal("dialog_open", (await SendAsync("POST", "dropzone/pick", null, 409)).GetProperty("error_code").GetString());
                return target;
            };
            using (File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Equal("export_write_failed", (await SendAsync("POST", "exports/xlsx", Export(list), 500)).GetProperty("error_code").GetString());
            }
            Assert.Equal("old", File.ReadAllText(target));
        }

        // ---- events --------------------------------------------------------------------------------------------------

        [Fact]
        public async Task Event_with_ids_re_reads_only_those_orders_and_reaches_the_page_after_the_rows()
        {
            JsonElement row = await FirstRowAsync("ready");
            _http.Clear();
            await _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { Id(row) } });
            Assert.Equal(new[] { $"GET /api/orders/{Id(row)}" }, _http.All());
            Assert.Equal(new[] { "local.refresh", "orders_changed" }, _pushed.Select(p => p.Name));
            Assert.Equal("orders", _pushed[0].Data.GetProperty("scope").GetString());
            Assert.False(_pushed[1].Data.TryGetProperty("order_id", out _));
            JsonElement again = await SendAsync("GET", "orders", null, 200);
            Assert.Equal(_pushed[0].Data.GetProperty("generation").GetInt64(), again.GetProperty("generation").GetInt64());
        }

        [Fact]
        public async Task A_batch_event_reads_each_order_once_for_both_tables_and_shows_rows_as_they_arrive()
        {
            await SendAsync("GET", "order-statistics?from=2026-01-01&through=2026-12-31", null, 200);
            List<long> ids = (await SendAsync("GET", "orders", null, 200)).GetProperty("rows").EnumerateArray().Take(50).Select(Id).ToList();
            _http.Clear();
            int open = 0;
            int most = 0;
            var last = new TaskCompletionSource<bool>();
            _http.Gate = async r =>
            {
                most = Math.Max(most, Interlocked.Increment(ref open));
                await (r.RequestUri.AbsolutePath == "/api/orders/" + ids[0] ? last.Task : Task.Delay(5));
                Interlocked.Decrement(ref open);
            };
            Task handled = _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = ids });
            for (int i = 0; i < 500 && RefreshCount() < 2; i++)
            {
                await Task.Delay(10);
            }
            // One order is still being read, yet the other 49 are already on screen, in a few steps instead of 49.
            Assert.False(handled.IsCompleted);
            Assert.InRange(RefreshCount(), 2, 5);
            last.SetResult(true);
            await handled;
            Assert.Equal(ids.Select(id => "GET /api/orders/" + id).OrderBy(l => l), _http.All().OrderBy(l => l));
            Assert.InRange(most, 2, OfficeBridge.MaxConcurrentReads);

            int RefreshCount()
            {
                lock (_pushed)
                {
                    return _pushed.Count(p => p.Name == "local.refresh" && p.Data.GetProperty("scope").GetString() == "orders");
                }
            }
        }

        [Fact]
        public async Task An_unexpected_error_in_one_row_update_does_not_stop_the_next_ones()
        {
            JsonElement row = await FirstRowAsync("ready");
            bool thrown = false;
            _bridge.Push += (name, _) =>
            {
                if (!thrown && name == "local.refresh")
                {
                    thrown = true;
                    throw new InvalidOperationException("unexpected");
                }
            };
            var changed = new ServerEventMessage { Type = "orders_changed", OrderId = Id(row) };
            await _bridge.HandleServerEventAsync(changed);
            Assert.True(thrown);
            _http.Clear();
            await _bridge.HandleServerEventAsync(changed);
            Assert.Contains($"GET /api/orders/{Id(row)}", _http.All());
        }

        [Fact]
        public async Task Events_without_ids_touch_only_the_dropzone_and_operator_copies_are_dropped()
        {
            await SendAsync("GET", "orders", null, 200);
            _http.Clear();
            var window = new TaskCompletionSource<bool>();
            _delay = span =>
            {
                Assert.Equal(OrderSnapshotStore.CoalesceWindow, span);
                return window.Task;
            };
            await _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", TargetUsername = "an.nv" });
            Assert.Empty(_pushed);
            for (int i = 0; i < 20; i++)
            {
                await _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed" });
            }
            window.SetResult(true);
            await WaitForPushAsync("local.refresh");
            Assert.Equal("dropzone", Assert.Single(_pushed, p => p.Name == "local.refresh").Data.GetProperty("scope").GetString());
            Assert.Empty(_http.All());
        }

        [Fact]
        public async Task A_burst_of_reload_requests_makes_one_full_load_five_seconds_after_the_last()
        {
            await SendAsync("GET", "orders", null, 200);
            int perLoad = _http.Paths("GET /api/orders?").Count;
            _http.Clear();
            var spans = new List<TimeSpan>();
            var window = new TaskCompletionSource<bool>();
            _delay = span =>
            {
                lock (spans)
                {
                    spans.Add(span);
                }
                return window.Task;
            };
            for (int i = 0; i < 10; i++)
            {
                _bridge.OnFallbackPoll();
            }
            window.SetResult(true);
            await WaitForPushAsync("local.refresh", scope: "orders");
            Assert.Equal(perLoad, _http.Paths("GET /api/orders?").Count);
            Assert.Contains(OrderSnapshotStore.MinFullReloadInterval, spans);
        }

        [Fact]
        public async Task Deleted_orders_leave_the_rows_without_a_server_read()
        {
            JsonElement row = await FirstRowAsync("draft");
            _http.Clear();
            await _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "order_deleted", OrderId = Id(row) });
            Assert.DoesNotContain((await SendAsync("GET", "orders", null, 200)).GetProperty("rows").EnumerateArray(), r => Id(r) == Id(row));
            Assert.Empty(_http.All());
            Assert.Contains(_pushed, p => p.Name == "order_deleted");
        }

        [Fact]
        public async Task Missed_offline_conflicts_arrive_once_however_they_come()
        {
            _http.Override = r => r.RequestUri.Query.Contains("alert_after_event_id")
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"alert_has_more\":false,\"alert_events\":[" +
                    "{\"event_id\":11,\"order_id\":5,\"alert_kind\":\"offline_conflict\"},{\"event_id\":12,\"order_id\":6,\"alert_kind\":\"offline_conflict\"}," +
                    "{\"event_id\":13,\"order_id\":7,\"alert_kind\":\"file_replaced\"}]}")
                : null;
            Task Ready(long through) => _bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = through });
            await Ready(10);
            var live = new ServerEventMessage { Type = "order_urgent_alert", EventId = 11, OrderId = 5, AlertKind = "offline_conflict" };
            await _bridge.HandleServerEventAsync(live);
            await _bridge.HandleServerEventAsync(live);
            await Ready(13);
            await Ready(13);
            Assert.Equal(new long[] { 11, 12 }, _pushed.Where(p => p.Name == "order_urgent_alert").Select(p => p.Data.GetProperty("event_id").GetInt64()));
            // The WPF shell shares the service: it would see the same alerts as already delivered.
            Assert.False(_alerts.TryAcceptLive("ha.lt", 12, "offline_conflict"));
        }

        [Fact]
        public void Nas_status_follows_the_event_connection()
        {
            _bridge.SetLive(true);
            _bridge.SetLive(false);
            Assert.Equal(new[] { "online", "offline" }, _pushed.Select(p => p.Data.GetProperty("ds923").GetString()));
            Assert.All(_pushed, p => Assert.Equal("unknown", p.Data.GetProperty("ds918").GetString()));
        }

        [Fact]
        public void A_route_to_another_server_group_is_named_until_a_stream_connects()
        {
            Assert.True(_bridge.HasSession);
            _bridge.SetLive(false);
            _bridge.OnDeploymentMismatch();
            _bridge.SetLive(null); // the listener keeps trying
            _bridge.OnStreamOpened(); // a reloaded page hears it too
            _bridge.SetLive(true);
            Assert.Equal(new[] { null, "deployment_mismatch", "deployment_mismatch", "deployment_mismatch", null },
                _pushed.Where(p => p.Name == "local.nas_status").Select(p => p.Data.GetProperty("error").GetString()));
        }

        [Fact]
        public void Nas_status_stays_unknown_until_the_first_connection_attempt_of_a_session_ends()
        {
            List<string?> Seen()
            {
                List<string?> seen = _pushed.Where(p => p.Name == "local.nas_status").Select(p => p.Data.GetProperty("ds923").GetString()).ToList();
                _pushed.Clear();
                return seen;
            }
            _bridge.OnStreamOpened();
            _bridge.SetLive(null);
            _bridge.SetLive(false);
            _bridge.SetLive(null);
            _bridge.SetLive(true);
            _bridge.SetLive(null);
            Assert.Equal(new[] { "unknown", "unknown", "offline", "offline", "online", "offline" }, Seen());

            // Logout stops the stream; the next login starts without the old red line.
            _bridge.SetLive(false);
            SignIn("coordinator", session: 2);
            _pushed.Clear();
            _bridge.OnStreamOpened();
            Assert.Equal(new[] { "unknown" }, Seen());
        }

        // ---- --qa --mock ---------------------------------------------------------------------------------------------

        [Fact]
        public async Task Office_2000_starts_signed_in_and_is_identical_on_every_run()
        {
            async Task<string[]> RunAsync(string actor)
            {
                using var dir = new TempDirScope();
                var backend = new QaMockBackend("1.0.0", "office-2000", new LocalConfigStore(dir.Path), actor);
                var controller = new NativeBridgeController(backend, (_, _) => true);
                async Task<string> Get(string path)
                {
                    LocalResponse response = await controller.HandleAsync(Request("GET", path, null), CancellationToken.None);
                    Assert.Equal(200, response.Status);
                    return Encoding.UTF8.GetString(response.Body);
                }
                return new[]
                {
                    await Get("auth/me"), await Get("orders"), await Get("order-statistics?from=2026-12-14&through=2026-12-20"),
                    await Get("orders/17"), await Get("dropzone/files"), await Get("catalogs"),
                };
            }
            string[] first = await RunAsync("coord-1");
            Assert.Equal(first, await RunAsync("coord-1"));
            JsonElement list = JsonDocument.Parse(first[1]).RootElement;
            Assert.True(list.GetProperty("complete").GetBoolean());
            Assert.Equal(2000, list.GetProperty("rows").GetArrayLength());
            Assert.Equal(5, list.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("status").GetString()).Distinct().Count());
            Assert.Contains("\"role\":\"manager\"", (await RunAsync("mgr-1"))[0]);
        }

        [Fact]
        public async Task Qa_actor_signs_in_on_the_embedded_fixture_the_filter_suite_uses()
        {
            var backend = new QaMockBackend("1.0.0", null, _store, "coord-1");
            var controller = new NativeBridgeController(backend, (_, _) => true);
            async Task<JsonElement> Get(string path)
            {
                LocalResponse response = await controller.HandleAsync(Request("GET", path, null), CancellationToken.None);
                Assert.Equal(200, response.Status);
                return JsonDocument.Parse(response.Body).RootElement.Clone();
            }
            byte[] file = File.ReadAllBytes(FixturePath());
            using var sha = System.Security.Cryptography.SHA256.Create();
            Assert.Equal(BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant(), (await Get("qa/fixture")).GetProperty("sha256").GetString());
            Assert.Equal("ha.lt", (await Get("auth/me")).GetProperty("user").GetProperty("username").GetString());

            // The projected rows give the stored results of the filter cases, not values computed here.
            List<JsonElement> rows = (await Get("orders")).GetProperty("rows").EnumerateArray().ToList();
            JsonElement cases = JsonDocument.Parse(file).RootElement.GetProperty("cases");
            foreach (string status in new[] { "draft", "sync", "ready", "done", "cancelled" })
            {
                JsonElement expected = cases.EnumerateArray().Single(c => c.GetProperty("id").GetString() == "status-" + status).GetProperty("expected_ids");
                Assert.Equal(expected.EnumerateArray().Select(i => i.GetInt64()), rows.Where(r => r.GetProperty("status").GetString() == status).Select(Id));
            }
            Assert.Equal(16, rows.Count);

            // Only the QA backend answers the fixture route.
            await SendAsync("GET", "qa/fixture", null, 404);
        }

        [Theory]
        [InlineData(null, null, "missing")]
        [InlineData("\"schema_version\": 1", "\"schema_version\": 2", "schema_version")]
        [InlineData("\"todayIso\": \"2026-12-16\"", "\"todayIso\": \"2026-12-17\"", "todayIso")]
        [InlineData("\"role\": \"operator\"", "\"role\": \"guest\"", "actors")]
        [InlineData("\"orders\": [", "\"orders\": [{", "json")]
        public void A_missing_or_broken_fixture_stops_with_a_named_reason(string? from, string? to, string reason)
        {
            Stream? stream = null;
            if (from is not null)
            {
                string text = File.ReadAllText(FixturePath());
                Assert.Contains(from, text);
                stream = new MemoryStream(Encoding.UTF8.GetBytes(text.Replace(from, to)));
            }
            string message = Assert.Throws<InvalidDataException>(() => QaOrdersFixture.Load(stream)).Message;
            Assert.StartsWith("QA fixture is ", message);
            Assert.True(reason == "json" || message.Contains(reason), message);
        }

        private static string FixturePath() => Path.Combine(RepoRoot(), "client", "tests", "fixtures", "gh-filter-orders-fixture.json");

        private static string RepoRoot()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            while (!Directory.Exists(Path.Combine(dir, "client", "tests", "fixtures")))
            {
                dir = Path.GetDirectoryName(dir)!;
            }
            return dir;
        }

        // Expected codes per state (draft, published, done, cancelled), read from server/src/db/orders.rs. "asked" is a coordinator
        // without a reason, "free" a coordinator with one or a manager without. The last column is the refusal text of that rule in the
        // server source: when it changes there, this row has to be read again.
        [Theory]
        [InlineData("publish", "ok 422 422 422", "ok 422 422 422", "order is already published or not pending")]
        [InlineData("delete", "ok 422 422 422", "ok 422 422 422", "only unpublished pending v0 drafts without version or report dependencies can be hard-deleted")]
        [InlineData("patch", "ok 400 422 422", "ok ok 422 422", "cannot edit done or cancelled order")]
        [InlineData("replace-file", "400 400 400 400", "422 ok 422 422", "replace-file requires a published pending order")]
        [InlineData("change-printer", "400 400 400 400", "422 ok 422 422", "change-printer requires a published pending order")]
        [InlineData("complete", "422 400 422 422", "422 ok 422 422", "only published pending orders can be completed")]
        [InlineData("done-at", "422 422 400 422", "422 422 ok 422", "only done orders can edit completion time")]
        [InlineData("reopen", "400 400 400 400", "422 422 ok 422", "only done orders can be reopened")]
        [InlineData("cancel", "ok 400 400 422", "ok ok ok 422", "order is already cancelled")]
        [InlineData("soft-delete", "400 400 400 400", "422 422 422 ok", "only cancelled orders can be soft-deleted")]
        [InlineData("soft-delete cancel_first", "400 400 400 400", "422 ok ok ok", "only cancelled orders can be soft-deleted")]
        [InlineData("batch/publish", "ok 422 422 422", "ok 422 422 422", "order is already published or not pending")]
        [InlineData("batch/delete-drafts", "ok 422 422 422", "ok 422 422 422", "only unpublished pending v0 drafts without version or report dependencies can be hard-deleted")]
        [InlineData("batch/patch-fields", "ok 400 422 422", "ok ok 422 422", "cannot edit done or cancelled order")]
        [InlineData("batch/change-printer", "ok 400 422 422", "ok ok 422 422", "change-printer requires a pending order")]
        [InlineData("batch/complete", "422 400 ok 422", "422 ok ok 422", "cannot complete unpublished draft order")]
        [InlineData("batch/reopen", "400 400 400 400", "422 422 ok 422", "only done orders can be reopened")]
        [InlineData("batch/cancel", "ok 400 400 422", "ok ok ok 422", "order is already cancelled")]
        [InlineData("batch/soft-delete", "400 400 400 400", "422 422 422 ok", "only cancelled orders can be soft-deleted")]
        [InlineData("batch/soft-delete cancel_first", "400 400 400 400", "422 ok ok ok", "only cancelled orders can be soft-deleted")]
        public async Task Qa_server_answers_each_action_like_the_real_one(string action, string asked, string free, string serverText)
        {
            Assert.Contains("\"" + serverText + "\"", File.ReadAllText(Path.Combine(RepoRoot(), "server", "src", "db", "orders.rs")));

            bool cancelFirst = action.EndsWith(" cancel_first", StringComparison.Ordinal);
            action = action.Split(' ')[0];

            async Task<string> CodesAsync(string role, bool reason)
            {
                var codes = new List<string>();
                foreach (Func<OrderListItemResponse, bool> state in new Func<OrderListItemResponse, bool>[]
                {
                    o => o.Status == "pending" && o.PublishedAt is null, o => o.Status == "pending" && o.PublishedAt is not null, o => o.Status == "done", o => o.Status == "cancelled",
                })
                {
                    var server = new QaOfficeServer();
                    server.SignIn("ha.lt", "QA", role, 1);
                    using var http = new HttpClient(server) { BaseAddress = new Uri("http://qa.test") };
                    OrderListItemResponse order = OfficeQaDataset.Generate().Orders.First(state);
                    bool batch = action.StartsWith("batch/", StringComparison.Ordinal);
                    var body = new Dictionary<string, object?>
                    {
                        ["expected_revision"] = order.Revision, ["customer_name"] = "QA", ["dropzone_rel_path"] = "QA/poster-01.tif", ["done_at"] = 1797300000000,
                        ["reason_code"] = reason ? "data_entry_correction" : null, ["reason_text"] = reason ? "wrong day" : null, ["cancel_first"] = cancelFirst,
                        ["items"] = new[] { new { id = order.Id, expected_revision = order.Revision, expected_file_version = order.FileVersion, expected_file_generation = order.FileGeneration } },
                    };
                    if (action.EndsWith("change-printer", StringComparison.Ordinal))
                    {
                        body["printer_id"] = 2;
                    }
                    string path = "/api/orders/" + (batch ? action : action is "patch" or "delete" ? $"{order.Id}?expected_revision={order.Revision}" : $"{order.Id}/{action}");
                    using var request = new HttpRequestMessage(new HttpMethod(action switch { "patch" or "done-at" => "PATCH", "delete" => "DELETE", _ => "POST" }), path)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                    };
                    using HttpResponseMessage response = await http.SendAsync(request);
                    string text = await response.Content.ReadAsStringAsync();
                    Assert.Equal(response.IsSuccessStatusCode && action is "delete" or "soft-delete", text.Length == 0); // StatusCode::OK of the server
                    JsonElement reply = JsonDocument.Parse(text.Length == 0 ? "{}" : text).RootElement;
                    JsonElement error = batch && response.IsSuccessStatusCode ? reply.GetProperty("failed").EnumerateArray().FirstOrDefault() : reply;
                    int status = !batch || !response.IsSuccessStatusCode ? (int)response.StatusCode : error.ValueKind == JsonValueKind.Undefined ? 200 : error.GetProperty("status_code").GetInt32();
                    codes.Add(status == 200 ? "ok" : status.ToString());
                    string? expected = status switch { 200 => null, 400 => "validation_failed", 403 => "forbidden_role", _ => "order_immutable_in_status" };
                    Assert.Equal(expected, status == 200 ? null : error.GetProperty("error_code").GetString());
                }
                return string.Join(" ", codes);
            }

            Assert.Equal(asked, await CodesAsync("coordinator", reason: false));
            Assert.Equal(free, await CodesAsync("coordinator", reason: true));
            Assert.Equal(free, await CodesAsync("manager", reason: false));
            if (!action.EndsWith("complete", StringComparison.Ordinal))
            {
                Assert.Equal("403 403 403 403", await CodesAsync("operator", reason: true));
            }
        }

        [Fact]
        public async Task Mock_login_opens_the_office_routes_and_logout_closes_them()
        {
            var backend = new QaMockBackend("1.0.0", null, _store);
            var controller = new NativeBridgeController(backend, (_, _) => true);
            async Task<int> Status() => (await controller.HandleAsync(Request("GET", "dropzone/files", null), CancellationToken.None)).Status;
            Assert.Equal(401, await Status());
            await backend.LoginAsync("public-tunnel", "qa.office", "x", false, CancellationToken.None);
            Assert.Equal(200, await Status());
            await backend.LogoutAsync(CancellationToken.None);
            Assert.Equal(401, await Status());
        }

        // ---- helpers -------------------------------------------------------------------------------------------------

        private void SignIn(string role, long session = 1)
        {
            _actor = new ActorInfo { Username = "ha.lt", DisplayName = "QA", RoleCode = role };
            _http.Server.SignIn("ha.lt", "QA", role, session);
            _api.SetBearerToken("t" + session, Deployment, session);
            _thumbs.ResetScope(Deployment, "ha.lt");
        }

        private static long Id(JsonElement row) => row.GetProperty("id").GetInt64();

        private static long Revision(JsonElement row) => row.GetProperty("revision").GetInt64();

        private static string[] Names(JsonElement e) => e.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        private async Task<List<JsonElement>> RowsAsync(string status) =>
            (await SendAsync("GET", "orders", null, 200)).GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("status").GetString() == status).ToList();

        private async Task<JsonElement> FirstRowAsync(string status) => (await RowsAsync(status))[0];

        private static object Export(JsonElement list, string scope = "filtered", params long[] selected) => Export(list, new[] { "code", "customer", "status", "area", "due" }, scope, selected);

        private static object Export(JsonElement list, string[] columns, string scope = "filtered", params long[] selected) => new
        {
            load_id = list.GetProperty("load_id").GetString(),
            scope,
            rows = list.GetProperty("rows").EnumerateArray().Select(r => new { id = Id(r), revision = Revision(r) }).ToArray(),
            selected_ids = selected,
            columns,
        };

        private async Task WaitForPushAsync(string name, string? scope = null)
        {
            for (int i = 0; i < 500; i++)
            {
                lock (_pushed)
                {
                    if (_pushed.Any(p => p.Name == name && (scope is null || p.Data.GetProperty("scope").GetString() == scope)))
                    {
                        return;
                    }
                }
                await Task.Delay(10);
            }
            Assert.Fail("No " + name + " event.");
        }

        private Task<JsonElement> SendAsync(string method, string path, object? body, int status) =>
            SendJsonAsync(method, path, body is null ? null : JsonSerializer.Serialize(body), status);

        private async Task<JsonElement> SendJsonAsync(string method, string path, string? body, int status)
        {
            LocalResponse response = await RawAsync(method, path, body);
            Assert.True(status == response.Status,
                $"{method} {path}: {response.Status} {Encoding.UTF8.GetString(response.Body, 0, Math.Min(300, response.Body.Length))}");
            return response.Body.Length == 0 ? default : JsonDocument.Parse(response.Body).RootElement.Clone();
        }

        private async Task<LocalResponse> RawAsync(string method, string path, string? body)
        {
            var backend = new CoreBridgeBackend(_api, _store, new UpdateService(_api, _store), () => null, () => { }, office: _bridge);
            return await new NativeBridgeController(backend, (_, _) => _documentAlive).HandleAsync(Request(method, path, body), CancellationToken.None);
        }

        internal static LocalRequest Request(string method, string path, string? body)
        {
            string[] parts = path.Split('?');
            Dictionary<string, string> query = parts.Length == 1 ? new() : parts[1].Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
            return new LocalRequest(method, "/local/api/" + parts[0], query, new List<KeyValuePair<string, string>>(), Encoding.UTF8.GetBytes(body ?? string.Empty));
        }

        /// <summary>QaOfficeServer plus a request log, an optional canned reply and an optional gate.</summary>
        internal sealed class RecordingHandler : DelegatingHandler
        {
            private readonly List<(string Line, string Body)> _requests = new();

            public RecordingHandler(QaOfficeServer? server = null)
                : base(server ?? new QaOfficeServer())
            {
            }

            public QaOfficeServer Server => (QaOfficeServer)InnerHandler;
            public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }
            public Func<HttpRequestMessage, Task>? Gate { get; set; }

            public List<string> All() => Lines(_ => true).Select(r => r.Line).ToList();
            public List<string> Paths(string prefix) => Lines(l => l.StartsWith(prefix, StringComparison.Ordinal)).Select(r => r.Line).ToList();
            public List<string> Bodies(string line) => Lines(l => l == line).Select(r => r.Body).ToList();

            public void Clear()
            {
                lock (_requests)
                {
                    _requests.Clear();
                }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
                lock (_requests)
                {
                    _requests.Add((request.Method + " " + request.RequestUri.PathAndQuery, body));
                }
                if (Gate is not null)
                {
                    await Gate(request);
                }
                return Override?.Invoke(request) ?? await base.SendAsync(request, cancellationToken);
            }

            private List<(string Line, string Body)> Lines(Func<string, bool> match)
            {
                lock (_requests)
                {
                    return _requests.Where(r => match(r.Line)).ToList();
                }
            }
        }
    }
}
