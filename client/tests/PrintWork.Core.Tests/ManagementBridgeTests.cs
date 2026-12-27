using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class ManagementBridgeTests
    {
        private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();
        private static List<JsonElement> Items(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().ToList();
        private static JsonElement Named(JsonElement e, string list, long id) => Items(e, list).Single(i => i.GetProperty("id").GetInt64() == id);

        private static Task<JsonElement> MonthAsync(BridgeFixture f, string month = "2026-12") =>
            f.SendAsync("GET", "reports/monthly?year_month=" + month, null, 200);

        private static object Live(JsonElement month, string format, string scope, long[] rows, params long[] selected) =>
            new { format, load_id = Text(month, "load_id"), scope, order_ids = rows, selected_ids = selected };

        /// <summary>Signed in, with every save dialog answered by one path in the test folder.</summary>
        private static BridgeFixture Office(out string target, string actor = "coord-1", string? existing = null)
        {
            var f = new BridgeFixture();
            f.SignIn(actor);
            string path = target = Path.Combine(f.Folder.Path, "report.out");
            f.Native.PickSavePath = _ => Task.FromResult<string?>(path);
            if (existing is not null)
            {
                File.WriteAllText(path, existing);
            }
            return f;
        }

        // ---- reports -------------------------------------------------------------------------------------------------

        [Fact]
        public async Task Month_has_live_rows_totals_buckets_and_closed_versions_with_zones_for_the_manager_only()
        {
            using BridgeFixture f = Office(out _);
            JsonElement month = await MonthAsync(f);
            Assert.Equal(new long[] { 15, 9, 5, 4 }, Items(month, "live_items").Select(i => i.GetProperty("order_id").GetInt64()));
            Assert.Equal(23_900_000, month.GetProperty("live_total_area_mm2").GetInt64());
            Assert.Equal("not_finalized", Text(month, "reconciliation"));
            Assert.Equal(23.9, Items(month, "printer_area").Sum(b => b.GetProperty("area_m2").GetDouble()), 3);
            Assert.All(Items(month, "live_items"), i => Assert.False(i.TryGetProperty("last_network_zone", out _)));
            Assert.Equal(new long[] { 1, 3, 1, 2 }, Items(month, "live_items").Select(i => i.GetProperty("file_version").GetInt64()));
            Assert.Equal(new long?[] { 1796871600, 1796443200, null, 1797242400 },
                Items(month, "live_items").Select(i => i.TryGetProperty("expected_delivery_at", out JsonElement due) && due.ValueKind == JsonValueKind.Number ? due.GetInt64() : (long?)null));

            JsonElement previous = await MonthAsync(f, "2026-11");
            Assert.Equal(new long[] { 2, 1 }, Items(previous, "reports").Select(r => r.GetProperty("revision_no").GetInt64()));
            Assert.Equal(new[] { "manual", "auto" }, Items(previous, "reports").Select(r => Text(r, "kind")));
            Assert.Equal(new long[] { 0, 1 }, Items(previous, "reports").Select(r => r.GetProperty("changed_orders").GetInt64()));
            // Only the older version is out of date, and only the newest counts.
            Assert.Equal("matched", Text(previous, "reconciliation"));
            Assert.All(Items(previous, "reports"), r => Assert.False(r.TryGetProperty("network_zone", out _)));

            f.SignIn("mgr-1");
            Assert.All(Items(await MonthAsync(f), "live_items"), i => Assert.True(i.TryGetProperty("last_network_zone", out _)));
            // The server closed the first version itself, so from no network.
            Assert.Equal(new[] { "office_lan", null }, Items(await MonthAsync(f, "2026-11"), "reports")
                .Select(r => r.TryGetProperty("network_zone", out JsonElement zone) ? zone.GetString() : null));
            foreach (string bad in new[] { "2026-13", "2026-1", "12-2026", "all" })
            {
                Assert.Equal("validation_failed", await f.ErrorAsync("GET", "reports/monthly?year_month=" + bad, null, 400));
            }
            await f.SendAsync("GET", "reports/monthly", null, 400);
        }

        [Fact]
        public async Task Closing_a_month_answers_201_and_kills_the_load_the_page_still_shows()
        {
            using BridgeFixture f = Office(out string target);
            JsonElement month = await MonthAsync(f);
            f.DocumentAlive = false;
            Assert.Equal("stale_window", await f.ErrorAsync("POST", "reports/monthly/2026-12/finalize", null, 409));
            f.DocumentAlive = true;
            JsonElement closed = await f.SendAsync("POST", "reports/monthly/2026-12/finalize", null, 201);
            Assert.Equal(4, closed.GetProperty("report").GetProperty("total_orders").GetInt64());
            Assert.Equal("manual", Text(closed.GetProperty("report"), "kind"));
            Assert.Equal(4, closed.GetProperty("items").GetArrayLength());
            Assert.Single(f.Http.Paths("POST /api/reports/monthly/2026-12/finalize"));

            Assert.Equal("stale_view", await f.ErrorAsync("POST", "reports/monthly/live/export", Live(month, "csv", "filtered", new long[] { 15 }), 409));
            Assert.False(File.Exists(target));
            Assert.Equal("matched", Text(await MonthAsync(f), "reconciliation"));
            await f.SendAsync("POST", "reports/monthly/2026-99/finalize", null, 404);
        }

        // The cases of server/tests/monthly_closing.rs.
        [Fact]
        public async Task The_mock_counts_a_changed_order_once_in_the_versions_the_server_does()
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            async Task ChangeAsync(string method, long id, string action, string extra = "", int expected = 200)
            {
                long revision = (await f.SendAsync("GET", "orders/" + id, null, 200)).GetProperty("row").GetProperty("revision").GetInt64();
                await f.SendAsync(method, "orders/" + id + action, JsonDocument.Parse("{\"expected_revision\":" + revision + extra + "}").RootElement, expected);
            }
            async Task<string> CountsAsync(string month = "2026-12") => string.Join(" ", Items(await MonthAsync(f, month), "reports")
                .Select(r => r.GetProperty("changed_orders").GetInt64() + (r.GetProperty("has_post_finalize_changes").GetBoolean() ? "!" : "")));

            await ChangeAsync("POST", 15, "/reopen");
            await f.SendAsync("POST", "reports/monthly/2026-12/finalize", null, 201);
            await ChangeAsync("PATCH", 15, "", ",\"notes\":\"x\"");
            await ChangeAsync("POST", 15, "/cancel");
            Assert.Equal("0", await CountsAsync()); // reopened before the closing: no version holds it

            await ChangeAsync("POST", 9, "/reopen");
            await ChangeAsync("PATCH", 9, "", ",\"notes\":\"x\"");
            Assert.Equal("1!", await CountsAsync());
            await f.SendAsync("POST", "reports/monthly/2026-12/finalize", null, 201);
            await ChangeAsync("POST", 9, "/cancel");
            Assert.Equal("0 1!", await CountsAsync());

            await ChangeAsync("POST", 5, "/soft-delete", ",\"cancel_first\":true", 204);
            Assert.Equal("1! 2!", await CountsAsync());
            await ChangeAsync("PATCH", 4, "/done-at", ",\"done_at\":" + DateTimeOffset.Parse("2026-11-20T10:00:00+07:00").ToUnixTimeMilliseconds());
            Assert.Equal("2! 3!", await CountsAsync());
            Assert.Equal("1! 2!", await CountsAsync("2026-11"));
        }

        [Fact]
        public async Task A_closed_month_whose_answer_cannot_be_read_is_unknown_not_refused()
        {
            using BridgeFixture f = Office(out _);
            f.Reply = r => r.Method == HttpMethod.Post ? StubHttpHandler.JsonResponse(HttpStatusCode.Created, "{\"report\":") : null;
            Assert.Equal("server_unreachable", await f.ErrorAsync("POST", "reports/monthly/2026-12/finalize", null, 502));
            Assert.Single(f.Http.Paths("POST /api/reports/monthly/2026-12/finalize"));
        }

        [Theory]
        [InlineData("csv")]
        [InlineData("xlsx")]
        public async Task Live_export_keeps_the_table_order_and_the_selection(string format)
        {
            using BridgeFixture f = Office(out string target, existing: "old");
            JsonElement month = await MonthAsync(f);
            Assert.True((await f.SendAsync("POST", "reports/monthly/live/export",
                Live(month, format, "selection", new long[] { 4, 9, 15 }, 15, 4), 200)).GetProperty("saved").GetBoolean());

            byte[] bytes = File.ReadAllBytes(target);
            if (format == "csv")
            {
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3));
                string text = File.ReadAllText(target);
                Assert.True(text.IndexOf("PW-004", StringComparison.Ordinal) is int first and > 0 && first < text.IndexOf("PW-015", StringComparison.Ordinal));
                Assert.DoesNotContain("PW-009", text);
            }
            else
            {
                Assert.Equal(new[] { (byte)'P', (byte)'K' }, bytes.Take(2));
            }
            Assert.Empty(Directory.GetFiles(f.Folder.Path, "*.tmp.*"));
        }

        [Fact]
        public async Task Live_export_refuses_bad_requests_before_any_dialog()
        {
            using BridgeFixture f = Office(out _);
            f.Native.PickSavePath = _ => throw new InvalidOperationException("dialog");
            JsonElement month = await MonthAsync(f);
            foreach (object body in new[]
            {
                Live(month, "pdf", "filtered", new long[] { 4 }),
                Live(month, "csv", "selected", new long[] { 4 }, 4),
                Live(month, "csv", "filtered", new long[] { 4 }, 4),
                Live(month, "csv", "selection", new long[] { 4 }),
                Live(month, "csv", "selection", new long[] { 4 }, 9),
                Live(month, "csv", "filtered", new long[] { 4, 4 }),
                Live(month, "csv", "filtered", new long[] { 1 }),
                Live(month, "csv", "filtered", new long[0]),
            })
            {
                Assert.Equal("validation_failed", await f.ErrorAsync("POST", "reports/monthly/live/export", body, 400));
            }
            await MonthAsync(f, "2026-11");
            Assert.Equal("stale_view", await f.ErrorAsync("POST", "reports/monthly/live/export", Live(month, "csv", "filtered", new long[] { 4 }), 409));
        }

        [Theory]
        [InlineData("month", 409, "stale_view")]
        [InlineData("document", 409, "stale_window")]
        [InlineData("role", 403, "forbidden_role")]
        public async Task What_changes_while_the_dialog_is_open_leaves_the_target_alone(string change, int status, string code)
        {
            using BridgeFixture f = Office(out string target, existing: "old");
            JsonElement month = await MonthAsync(f);
            f.Native.PickSavePath = async _ =>
            {
                switch (change)
                {
                    case "month": await MonthAsync(f, "2026-11"); break;
                    case "document": f.DocumentAlive = false; break;
                    default: f.Http.Server.SignIn("ha.lt", "QA", "operator", 1); break;
                }
                return target;
            };
            Assert.Equal(code, await f.ErrorAsync("POST", "reports/monthly/live/export", Live(month, "xlsx", "filtered", new long[] { 4 }), status));
            Assert.Equal("old", File.ReadAllText(target));
            Assert.Empty(Directory.GetFiles(f.Folder.Path, "*.tmp.*"));
        }

        [Fact]
        public async Task A_closed_version_is_saved_by_id_and_only_from_the_list_the_page_has()
        {
            using BridgeFixture f = Office(out string target);
            Assert.Equal("not_found", await f.ErrorAsync("POST", "reports/monthly/1/xlsx", null, 404));
            await MonthAsync(f, "2026-11");
            string? suggested = null;
            f.Native.PickSavePath = name =>
            {
                suggested = name;
                return Task.FromResult<string?>(target);
            };
            // Closing or changing the live month does not touch a closed version.
            await MonthAsync(f, "2026-11");
            await f.SendAsync("POST", "reports/monthly/1/xlsx", null, 200);
            Assert.Equal("printwork-report-2026-11-r1.xlsx", suggested);
            Assert.Single(f.Http.Paths("POST /api/reports/monthly/1/xlsx"));
            Assert.Equal((byte)'P', File.ReadAllBytes(target)[0]);
            await f.SendAsync("POST", "reports/monthly/77/xlsx", null, 404);

            f.Native.PickSavePath = _ => Task.FromResult<string?>(null);
            Assert.False((await f.SendAsync("POST", "reports/monthly/2/xlsx", null, 200)).GetProperty("saved").GetBoolean());
        }

        [Theory]
        [InlineData("torn", 500, "export_write_failed")]
        [InlineData("refused", 403, "forbidden_role")]
        [InlineData("gone", 404, "not_found")]
        [InlineData("document", 409, "stale_window")]
        public async Task A_closed_version_that_cannot_be_finished_leaves_the_target_alone(string failure, int status, string code)
        {
            using BridgeFixture f = Office(out string target, existing: "old");
            await MonthAsync(f, "2026-11");
            bool downloaded = false;
            f.Reply = r =>
            {
                if (r.RequestUri.AbsolutePath == "/api/reports/monthly/1/xlsx")
                {
                    downloaded = true;
                    f.DocumentAlive = failure != "document";
                    return failure switch
                    {
                        "torn" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new TornStream()) },
                        "refused" => StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"forbidden_role\",\"message\":\"x\"}"),
                        _ => null,
                    };
                }
                return downloaded && failure == "gone" && r.RequestUri.AbsolutePath == "/api/reports/monthly"
                    ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"year_month\":\"2026-11\",\"reports\":[],\"live_items\":[]}")
                    : null;
            };
            Assert.Equal(code, await f.ErrorAsync("POST", "reports/monthly/1/xlsx", null, status));
            Assert.Equal("old", File.ReadAllText(target));
            Assert.Empty(Directory.GetFiles(f.Folder.Path, "*.tmp.*"));
        }

        [Fact]
        public async Task Only_an_order_of_the_open_month_makes_the_report_stale()
        {
            using BridgeFixture f = Office(out _);
            JsonElement month = await MonthAsync(f);
            object export = Live(month, "csv", "filtered", new long[] { 4 });
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { 2 } });
            await f.SendAsync("POST", "reports/monthly/live/export", export, 200);

            OrderListItemResponse order = f.Data.Orders.Single(o => o.Id == 2);
            order.Status = "done";
            order.DoneAt = 1_797_354_000_000;
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { 2 } });

            Assert.Equal("stale_view", await f.ErrorAsync("POST", "reports/monthly/live/export", export, 409));
            await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => Text(p, "scope") == "reports"), "report refresh");
            Assert.Equal(5, (await MonthAsync(f)).GetProperty("live_total_orders").GetInt64());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task An_order_that_changes_while_the_month_loads_is_never_missed(bool everyLoad)
        {
            using BridgeFixture f = Office(out string target);
            var ev = new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { 2 } };
            string old = JsonSerializer.Serialize(await f.Api.GetMonthlyReportsAsync("2026-12"), ApiClient.JsonOptions);
            int loads = 0;
            f.Http.Gate = async r =>
            {
                if (r.RequestUri.AbsolutePath != "/api/reports/monthly" || (++loads > 1 && !everyLoad))
                {
                    return;
                }
                // The server read the month first; the order is finished before its answer arrives.
                OrderListItemResponse order = f.Data.Orders.Single(o => o.Id == 2);
                order.Status = "done";
                order.DoneAt = 1_797_354_000_000;
                await f.Bridge.HandleServerEventAsync(ev);
            };
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/reports/monthly" && (loads == 1 || everyLoad)
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, old) : null;

            JsonElement month = await MonthAsync(f);

            if (!everyLoad)
            {
                Assert.Equal(2, loads);
                Assert.Equal(5, month.GetProperty("live_total_orders").GetInt64());
                await f.SendAsync("POST", "reports/monthly/live/export", Live(month, "csv", "filtered", new long[] { 2, 4 }), 200);
                return;
            }
            // Orders kept changing: the rows show without a load_id, nothing can be exported and the page is told to read again.
            Assert.Equal(3, loads);
            Assert.Equal(4, month.GetProperty("live_total_orders").GetInt64());
            Assert.Equal(JsonValueKind.Null, month.GetProperty("load_id").ValueKind);
            foreach (string id in new[] { "1", "2", "3" })
            {
                var export = new { format = "csv", load_id = id, scope = "filtered", order_ids = new[] { 4 }, selected_ids = Array.Empty<long>() };
                Assert.Equal("stale_view", await f.ErrorAsync("POST", "reports/monthly/live/export", export, 409));
            }
            Assert.False(File.Exists(target));
            await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => Text(p, "scope") == "reports"), "report refresh");
        }

        [Fact]
        public async Task The_next_account_cannot_use_a_load_or_a_closed_version_of_the_last_one()
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            JsonElement month = await MonthAsync(f, "2026-11");
            f.Bridge.EndSession();
            f.SignIn("coord-1");
            Assert.Equal("not_found", await f.ErrorAsync("POST", "reports/monthly/1/xlsx", null, 404));
            Assert.Equal("stale_view", await f.ErrorAsync("POST", "reports/monthly/live/export", Live(month, "csv", "filtered", new long[] { 4 }), 409));
        }

        // ---- catalogs ------------------------------------------------------------------------------------------------

        [Fact]
        public async Task Catalog_items_are_created_changed_hidden_and_restored_against_their_own_token()
        {
            using BridgeFixture f = Office(out _);
            JsonElement created = await f.SendAsync("POST", "catalogs/printers", new { code = "NEW", name = "New printer", max_width_mm = 1600, sort_order = 9 }, 201);
            long id = created.GetProperty("id").GetInt64();
            await f.SendAsync("POST", "catalogs/printers", new { name = "No code" }, 400);
            await f.SendAsync("POST", "catalogs/materials", new { name = "New material" }, 201);
            await f.SendAsync("POST", "catalogs/post-processes", new { name = "New step" }, 201);

            JsonElement renamed = await f.SendAsync("PATCH", "catalogs/printers/" + id, new { expected_token = Text(created, "read_token"), name = "Renamed" }, 200);
            Assert.Equal("Renamed", Text(renamed, "name"));
            Assert.Equal("revision_conflict", await f.ErrorAsync("PATCH", "catalogs/printers/" + id, new { expected_token = Text(created, "read_token"), name = "Late" }, 409));
            await f.SendAsync("PATCH", "catalogs/printers/" + id, new { name = "No token" }, 400);

            JsonElement material = Named(await f.SendAsync("GET", "catalogs", null, 200), "materials", 1);
            string delete = "catalogs/materials/1?expected_token=" + Text(material, "read_token") + "&expected_action=";
            // The confirmed action is part of the check: a hide never turns into a removal.
            Assert.Equal("revision_conflict", await f.ErrorAsync("DELETE", delete + "hard_deleted", null, 409));
            await f.SendAsync("DELETE", "catalogs/materials/1?expected_token=x", null, 400);
            Assert.Equal("archived", Text(await f.SendAsync("DELETE", delete + "archived", null, 200), "action"));
            Assert.False(Named(await f.SendAsync("GET", "catalogs", null, 200), "materials", 1).GetProperty("active").GetBoolean());
            // The token covers the active state: the one read before the hide is out of date.
            Assert.Equal("revision_conflict", await f.ErrorAsync("PATCH", "catalogs/materials/1", new { expected_token = Text(material, "read_token"), active = true }, 409));
            material = Named(await f.SendAsync("GET", "catalogs", null, 200), "materials", 1);
            Assert.True((await f.SendAsync("PATCH", "catalogs/materials/1", new { expected_token = Text(material, "read_token"), active = true }, 200))
                .GetProperty("active").GetBoolean());
            JsonElement printer = Named(await f.SendAsync("GET", "catalogs", null, 200), "printers", 1);
            await f.SendAsync("DELETE", "catalogs/printers/1?expected_token=" + Text(printer, "read_token") + "&expected_action=archived", null, 200);
            Assert.False(Named(await f.SendAsync("GET", "catalogs", null, 200), "printers", 1).GetProperty("active").GetBoolean());
            Assert.Equal("catalog_item_not_found", await f.ErrorAsync("PATCH", "catalogs/materials/999", new { expected_token = "x" }, 404));
            f.DocumentAlive = false;
            f.Http.Clear();
            Assert.Equal("stale_window", await f.ErrorAsync("POST", "catalogs/materials", new { name = "Late" }, 409));
            Assert.Empty(f.Http.All());
        }

        [Fact]
        public async Task The_matrix_has_its_own_token()
        {
            using BridgeFixture f = Office(out _);
            JsonElement catalogs = await f.SendAsync("GET", "catalogs", null, 200);
            string matrix = Text(Items(catalogs, "printer_materials").Single(p => p.GetProperty("printer_id").GetInt64() == 1), "read_token")!;
            Assert.Equal("revision_conflict", await f.ErrorAsync("PUT", "catalogs/printers/1/materials",
                new { material_ids = new[] { 1, 2 }, expected_token = Text(Named(catalogs, "printers", 1), "read_token") }, 409));
            JsonElement saved = await f.SendAsync("PUT", "catalogs/printers/1/materials", new { material_ids = new[] { 1, 2 }, expected_token = matrix }, 200);
            Assert.Equal(new[] { "material_ids", "read_token" }, saved.EnumerateObject().Select(p => p.Name).OrderBy(n => n));
            Assert.NotEqual(matrix, Text(saved, "read_token"));
            await f.SendAsync("PUT", "catalogs/materials/1/materials", new { }, 404);
        }

        // ---- system administration -----------------------------------------------------------------------------------

        [Theory]
        [InlineData("GET", "admin/settings")]
        [InlineData("PUT", "admin/settings")]
        [InlineData("GET", "admin/sessions")]
        [InlineData("POST", "admin/sessions/3/revoke")]
        [InlineData("POST", "admin/sessions/batch-revoke")]
        [InlineData("POST", "admin/sessions/revoke-all")]
        [InlineData("GET", "admin/diagnostics")]
        [InlineData("GET", "admin/role-mapping")]
        [InlineData("PUT", "admin/role-mapping")]
        public async Task System_administration_is_refused_to_a_coordinator_before_any_request(string method, string path)
        {
            using BridgeFixture f = Office(out _);
            Assert.Equal("forbidden_role", await f.ErrorAsync(method, path, new { }, 403));
            Assert.Empty(f.Http.All());
        }

        [Fact]
        public async Task A_manager_reads_and_changes_settings_and_sessions()
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            Assert.False((await f.SendAsync("GET", "admin/settings", null, 200)).GetProperty("monthly_auto_close").GetBoolean());
            Assert.Equal(45, (await f.SendAsync("PUT", "admin/settings", new { file_retention_days = 45 }, 200)).GetProperty("file_retention_days").GetInt64());
            JsonElement settings = await f.SendAsync("PUT", "admin/settings", new { monthly_auto_close = true }, 200);
            Assert.Equal((45, true), (settings.GetProperty("file_retention_days").GetInt64(), settings.GetProperty("monthly_auto_close").GetBoolean()));
            // Only what the page changes goes to the server, which keeps the rest.
            Assert.Equal(new[] { "{\"file_retention_days\":45}", "{\"monthly_auto_close\":true}" }, f.Http.Bodies("PUT /api/admin/settings"));
            await f.SendAsync("PUT", "admin/settings", new { }, 400);
            await f.SendAsync("PUT", "admin/settings", new { file_retention_days = 366, monthly_auto_close = false }, 400); // both or none
            Assert.True((await f.SendAsync("GET", "admin/settings", null, 200)).GetProperty("monthly_auto_close").GetBoolean());
            Assert.Equal("QA.LOCAL", Text(await f.SendAsync("GET", "admin/diagnostics", null, 200), "ad_realm"));

            JsonElement sessions = await f.SendAsync("GET", "admin/sessions", null, 200);
            JsonElement zones = sessions.GetProperty("active_by_zone");
            Assert.Equal((3, 1, 1), (zones.GetProperty("office_lan").GetInt32(), zones.GetProperty("workshop_lan").GetInt32(), zones.GetProperty("external_internet").GetInt32()));
            Assert.Equal(1, sessions.GetProperty("current_session_id").GetInt64());
            // Young enough for the page to offer saving the AD mapping (15 minutes on the clock of the PC).
            Assert.True(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Items(sessions, "items").Single(s => s.GetProperty("id").GetInt64() == 1).GetProperty("created_at").GetInt64() < 15 * 60_000);

            await f.SendAsync("POST", "admin/sessions/102/revoke", null, 204);
            JsonElement batch = await f.SendAsync("POST", "admin/sessions/batch-revoke", new { session_ids = new[] { 101, 102, 999 } }, 200);
            Assert.Equal(new[] { "revoked", "already_revoked" }, Items(batch, "succeeded").Select(s => Text(s, "outcome")));
            Assert.Equal(404, Items(batch, "failed").Single().GetProperty("status_code").GetInt32());
            // The manager's own session goes too, so the next request ends it here.
            Assert.Equal(3, (await f.SendAsync("POST", "admin/sessions/revoke-all", null, 200)).GetProperty("revoked_count").GetInt32());
            await f.SendAsync("GET", "admin/sessions", null, 401);
            Assert.Single(f.Pushed("session_revoked"));
        }

        private static object Mapping(JsonElement current, string label, bool addCoordinator = false)
        {
            var entries = Items(current, "entries").Select(e => new RoleMappingEntryRecord
            {
                Sid = Text(e, "sid")!,
                Kind = Text(e, "kind")!,
                Role = Text(e, "role")!,
                DisplayNameSnapshot = label,
            }).ToList();
            if (addCoordinator)
            {
                entries.Add(new RoleMappingEntryRecord { Sid = "S-1-5-21-1-2-3-2000", Kind = "group", Role = "coordinator" });
            }
            return new PutRoleMappingRequest { SchemaVersion = 1, ExpectedRevision = Text(current, "revision")!, Entries = entries };
        }

        [Theory]
        [InlineData("S-1-1-0", "x", 400)]
        [InlineData("S-1-5-11", "x", 400)]
        [InlineData("S-1-5-32-545", "x", 400)]
        [InlineData("S-1-5-21-1-2-3-513", "x", 400)]
        [InlineData("S-1-5-21-1-2-3-514", "x", 400)]
        [InlineData("S-1-5-21-1-2-3-2000", "a\u0007b", 400)]
        [InlineData("S-1-5-21-1-2-3-2000", "a\u200Bb", 400)]
        [InlineData("S-1-5-21-1-2-3-2000", "x", 200)]
        public async Task Qa_mapping_refuses_the_broad_groups_and_the_labels_the_server_refuses(string sid, string label, int status)
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            var body = (PutRoleMappingRequest)Mapping(await f.SendAsync("GET", "admin/role-mapping", null, 200), "x", addCoordinator: true);
            body.Entries.Last().Sid = sid;
            body.Entries.Last().DisplayNameSnapshot = label;
            await f.SendAsync("PUT", "admin/role-mapping", body, status);
        }

        [Fact]
        public async Task A_label_change_keeps_the_session_and_an_old_revision_is_a_conflict()
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            JsonElement before = await f.SendAsync("GET", "admin/role-mapping", null, 200);
            JsonElement saved = await f.SendAsync("PUT", "admin/role-mapping", Mapping(before, "New label"), 200);
            Assert.False(saved.GetProperty("reauth_required").GetBoolean());
            Assert.Equal(Text(before, "hash"), Text(saved, "hash"));
            Assert.NotEqual(Text(before, "revision"), Text(saved, "revision"));
            Assert.Equal("revision_conflict", await f.ErrorAsync("PUT", "admin/role-mapping", Mapping(before, "Late"), 409));
            Assert.True(f.Bridge.HasSession);
            Assert.Null(await f.Bridge.SignOutReasonAsync());
            Assert.Empty(f.Pushed("session_revoked"));
        }

        [Fact]
        public async Task A_rights_change_signs_out_only_the_people_it_changes_and_says_how_many()
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            JsonElement before = await f.SendAsync("GET", "admin/role-mapping", null, 200);
            Assert.True(before.GetProperty("revokes_changed_only").GetBoolean());
            JsonElement added = await f.SendAsync("PUT", "admin/role-mapping", Mapping(before, "x", addCoordinator: true), 200);
            Assert.Equal((false, 0), (added.GetProperty("reauth_required").GetBoolean(), added.GetProperty("sessions_revoked").GetInt32()));

            var body = (PutRoleMappingRequest)Mapping(added, "x");
            body.Entries.RemoveAll(e => e.Role == "coordinator");
            JsonElement saved = await f.SendAsync("PUT", "admin/role-mapping", body, 200);
            Assert.Equal((false, 1), (saved.GetProperty("reauth_required").GetBoolean(), saved.GetProperty("sessions_revoked").GetInt32()));
            JsonElement zones = (await f.SendAsync("GET", "admin/sessions", null, 200)).GetProperty("active_by_zone");
            Assert.Equal((2, 1), (zones.GetProperty("office_lan").GetInt32(), zones.GetProperty("workshop_lan").GetInt32()));
            Assert.True(f.Bridge.HasSession);
            Assert.Empty(f.Pushed("session_revoked"));
        }

        /// <summary>The answer of a server that ended the saver's own session, as every server before revokes_changed_only did.</summary>
        private static HttpResponseMessage? SaverSignedOut(HttpRequestMessage r) => r.Method != HttpMethod.Put ? null
            : StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"schema_version\":1,\"revision\":\"r2\",\"hash\":\"h2\",\"entries\":[],\"reauth_required\":true,\"sessions_revoked\":5}");

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_rights_change_ends_the_session_with_one_notice_whichever_message_comes_first(bool eventFirst)
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            int invalidated = 0;
            f.Api.SessionInvalidated += (_, _) => invalidated++;
            JsonElement before = await f.SendAsync("GET", "admin/role-mapping", null, 200);
            f.Http.Gate = r =>
            {
                if (eventFirst && r.Method == HttpMethod.Put)
                {
                    f.Api.InvalidateSession("session_revoked");
                }
                return Task.CompletedTask;
            };
            f.Reply = SaverSignedOut;
            JsonElement saved = await f.SendAsync("PUT", "admin/role-mapping", Mapping(before, "x", addCoordinator: true), 200);

            Assert.True(saved.GetProperty("reauth_required").GetBoolean());
            Assert.Equal(1, invalidated);
            Assert.Equal("role_mapping_changed", Text(Assert.Single(f.Pushed("session_revoked")), "reason"));
            Assert.False(f.Bridge.HasSession);
            // App reads this for its single tray notice; the next sign-in starts clean.
            Assert.Equal(LocalizationKeys.TrayRoleMappingReauth, OfficeBridge.SignOutTextKey(await f.Bridge.SignOutReasonAsync()));
            f.SignIn("coord-1");
            Assert.True(f.Bridge.HasSession);
            Assert.Null(await f.Bridge.SignOutReasonAsync());
        }

        [Theory]
        [InlineData("refused", false, "role_mapping_not_saved")]
        [InlineData("refused", true, "role_mapping_not_saved")]
        [InlineData("lost", true, "role_mapping_unknown")]
        public async Task A_save_that_was_refused_or_lost_is_never_announced_as_a_change(string reply, bool eventFirst, string reason)
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            JsonElement before = await f.SendAsync("GET", "admin/role-mapping", null, 200);
            f.Http.Gate = r =>
            {
                if (eventFirst && r.Method == HttpMethod.Put)
                {
                    f.Api.InvalidateSession("session_revoked");
                    Assert.False(f.Bridge.HasSession);
                    // The reason is not known yet, so nothing is said yet.
                    Assert.Empty(f.Pushed("session_revoked"));
                }
                return Task.CompletedTask;
            };
            f.Reply = r => r.Method != HttpMethod.Put ? null : reply == "lost" ? throw new HttpRequestException("lost")
                : StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_revoked\",\"message\":\"x\"}");
            await f.SendAsync("PUT", "admin/role-mapping", Mapping(before, "x", addCoordinator: true), reply == "lost" ? 502 : 401);

            Assert.Equal(reason, Text(Assert.Single(f.Pushed("session_revoked")), "reason"));
            Assert.Equal(reason, await f.Bridge.SignOutReasonAsync());
            Assert.NotEqual(LocalizationKeys.TrayRoleMappingReauth, OfficeBridge.SignOutTextKey(reason));
            Assert.False(f.Bridge.HasSession);
        }

        [Fact]
        public async Task A_lost_reply_is_remembered_until_the_mapping_was_read_again()
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            JsonElement before = await f.SendAsync("GET", "admin/role-mapping", null, 200);
            f.Reply = r => r.Method == HttpMethod.Put ? throw new HttpRequestException("lost") : null;
            await f.SendAsync("PUT", "admin/role-mapping", Mapping(before, "x"), 502);
            Assert.True(f.Bridge.HasSession);
            f.Api.InvalidateSession("session_revoked");
            Assert.Equal("role_mapping_unknown", Text(Assert.Single(f.Pushed("session_revoked")), "reason"));

            f.SignIn("mgr-1");
            f.ClearPushed();
            await f.SendAsync("PUT", "admin/role-mapping", Mapping(before, "x"), 502);
            await f.SendAsync("GET", "admin/role-mapping", null, 200);
            f.Api.InvalidateSession("session_revoked");
            Assert.False(Assert.Single(f.Pushed("session_revoked")).TryGetProperty("reason", out _));
        }

        [Fact]
        public async Task A_save_that_ends_after_the_next_sign_in_says_nothing_to_that_account()
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            JsonElement before = await f.SendAsync("GET", "admin/role-mapping", null, 200);
            f.Http.Gate = r =>
            {
                if (r.Method == HttpMethod.Put)
                {
                    f.ClearLogin();
                    f.SignIn("coord-1");
                }
                return Task.CompletedTask;
            };
            f.Reply = SaverSignedOut;
            await f.SendAsync("PUT", "admin/role-mapping", Mapping(before, "x", addCoordinator: true), 200);
            Assert.Empty(f.Pushed("session_revoked"));
            Assert.True(f.Bridge.HasSession);
        }

        [Theory]
        [InlineData(409, "role_mapping_drift")]
        [InlineData(403, "network_zone_forbidden")]
        [InlineData(400, "validation_failed")]
        public async Task Refused_role_mapping_saves_keep_the_server_code_and_are_sent_once(int status, string code)
        {
            using BridgeFixture f = Office(out _, "mgr-1");
            JsonElement before = await f.SendAsync("GET", "admin/role-mapping", null, 200);
            f.Reply = r => r.Method == HttpMethod.Put
                ? StubHttpHandler.JsonResponse((HttpStatusCode)status, "{\"error_code\":\"" + code + "\",\"message\":\"x\"}")
                : null;
            Assert.Equal(code, await f.ErrorAsync("PUT", "admin/role-mapping", Mapping(before, "x"), status));
            Assert.Single(f.Http.Paths("PUT "));
            Assert.Null(await f.Bridge.SignOutReasonAsync());
        }

        // ---- archives and help ---------------------------------------------------------------------------------------

        [Theory]
        [InlineData("GET", "archives/mock")]
        [InlineData("GET", "archives/12")]
        [InlineData("POST", "archives/capabilities")]
        [InlineData("DELETE", "archives/anything/else")]
        public async Task On_a_real_build_the_archive_group_checks_the_caller_first_and_then_has_no_route(string method, string path)
        {
            using BridgeFixture f = Office(out _);
            Assert.False((await f.SendAsync("GET", "archives/capabilities", null, 200)).GetProperty("supported").GetBoolean());
            await f.SendAsync(method, path, null, 404);
            f.SignIn("op-1");
            Assert.Equal("forbidden_role", await f.ErrorAsync(method, path, null, 403));
            f.Api.SetBearerToken(null);
            Assert.Equal("session_expired", await f.ErrorAsync(method, path, null, 401));
            Assert.Empty(f.Http.All());
        }

        [Theory]
        [InlineData("mgr-1", true)]
        [InlineData("coord-1", false)]
        public async Task The_qa_mock_serves_both_synthetic_archives_read_only(string actor, bool zones)
        {
            using var folder = new TempDirScope();
            var backend = new QaMockBackend("1.0.0", null, new LocalConfigStore(folder.Path), actor);
            var controller = new NativeBridgeController(backend, (_, _) => true);
            async Task<(int Status, JsonElement Body)> SendAsync(string method, string path)
            {
                LocalResponse r = await controller.HandleAsync(OfficeBridgeTests.Request(method, path, null), CancellationToken.None);
                return (r.Status, JsonDocument.Parse(r.Body).RootElement.Clone());
            }
            Assert.True((await SendAsync("GET", "archives/capabilities")).Body.GetProperty("supported").GetBoolean());
            Assert.Equal(404, (await SendAsync("POST", "archives/mock")).Status);
            List<JsonElement> archives = Items((await SendAsync("GET", "archives/mock")).Body, "archives");

            Assert.Equal(new[] { "arc-a", "arc-b" }, archives.Select(a => Text(a, "archive_id")));
            Assert.Equal(new[] { "archive-2026-08_2026-09.zip", "archive-2026-06_2026-07.zip" }, archives.Select(a => Text(a, "file")));
            Assert.Equal("08/2026 \u2013 09/2026", Text(archives[0], "range"));
            Assert.All(archives, a => Assert.True(a.GetProperty("created_at").GetInt64() > 0 && Text(a, "created_by")!.Length > 0));
            // The same order ID in two archives stays two different records.
            string[] customers = archives.Select(a => Text(Named(a, "rows", 101), "customer")!).ToArray();
            Assert.NotEqual(customers[0], customers[1]);
            Assert.Equal(customers, archives.Select(a => Text(a.GetProperty("details").GetProperty("101").GetProperty("order"), "customer_name")));
            Assert.Equal(zones, Named(archives[0], "rows", 101).TryGetProperty("zone", out _));
            Assert.Equal(zones, archives[0].GetProperty("details").GetProperty("101").GetProperty("order").GetProperty("last_network_zone").ValueKind == JsonValueKind.String);
        }

        [Fact]
        public async Task Help_follows_the_screen_and_the_role_of_the_session()
        {
            using var f = new BridgeFixture();
            JsonElement login = await f.SendAsync("GET", "help?screen=login", null, 200);
            Assert.Equal(new[] { "login-connect" }, Items(login, "chapters").Select(ch => Text(ch, "id")));
            Assert.Equal("session_expired", await f.ErrorAsync("GET", "help?screen=workshop&role=operator", null, 401));
            await f.SendAsync("GET", "help", null, 400);
            await f.SendAsync("POST", "help", null, 405);

            f.SignIn("op-1");
            JsonElement workshop = await f.SendAsync("GET", "help?screen=workshop&role=operator", null, 200);
            Assert.Equal("workshop-print", Text(workshop, "initial_chapter_id"));
            Assert.DoesNotContain(Items(workshop, "chapters"), ch => Text(ch, "id") is "office-orders" or "reports-area");
            Assert.NotEqual(0, Items(workshop, "chapters")[0].GetProperty("sections")[0].GetProperty("bullets").GetArrayLength());
            Assert.Equal("forbidden_role", await f.ErrorAsync("GET", "help?screen=workshop&role=manager", null, 403));

            f.SignIn("coord-1");
            Assert.Equal("reports-area", Text(await f.SendAsync("GET", "help?screen=office-reports", null, 200), "initial_chapter_id"));
            Assert.Equal("login-connect", Text(await f.SendAsync("GET", "help?screen=workshop", null, 200), "initial_chapter_id"));
            Assert.Empty(f.Http.All());

            // The Web never gets the chapters on WPF screens, and each subject comes once.
            List<JsonElement> office = Items(await f.SendAsync("GET", "help?screen=office-orders", null, 200), "chapters");
            Assert.Equal(new[] { "login-connect", "office-orders", "reports-area", "shortcuts-troubleshoot", "catalog-admin" }, office.Select(ch => Text(ch, "id")));
            Assert.Contains("'T\u1EA1o nh\u00E1p'", Text(office[1].GetProperty("sections")[0], "body"));
        }

        // ---- --qa --mock ---------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("mgr-1", null, "admin/role-mapping")]
        [InlineData("mgr-1", null, "admin/sessions")]
        [InlineData("coord-1", null, "reports/monthly?year_month=2026-11")]
        [InlineData("coord-1", null, "catalogs")]
        [InlineData("op-1", null, "orders")]
        [InlineData(null, "workshop-queue", "workshop/outbox")]
        public async Task Mock_data_is_the_same_on_every_run(string? actor, string? scenario, string path)
        {
            async Task<string> RunAsync()
            {
                using var folder = new TempDirScope();
                var backend = new QaMockBackend("1.0.0", scenario, new LocalConfigStore(folder.Path), actor);
                LocalResponse r = await new NativeBridgeController(backend, (_, _) => true)
                    .HandleAsync(OfficeBridgeTests.Request("GET", path, null), CancellationToken.None);
                await backend.LogoutAsync(CancellationToken.None);
                Assert.Equal(200, r.Status);
                return System.Text.Encoding.UTF8.GetString(r.Body);
            }
            string first = await RunAsync();
            Assert.Equal(first, await RunAsync());
        }

        [Fact]
        public async Task Workshop_queue_scenario_shows_a_queued_card_a_conflict_and_an_alert()
        {
            using var folder = new TempDirScope();
            var backend = new QaMockBackend("1.0.0", "workshop-queue", new LocalConfigStore(folder.Path));
            LocalResponse r = await new NativeBridgeController(backend, (_, _) => true)
                .HandleAsync(OfficeBridgeTests.Request("GET", "workshop/board", null), CancellationToken.None);
            JsonElement board = JsonDocument.Parse(r.Body).RootElement;
            Assert.Equal(new[] { "conflict", "pending_sync" }, Items(board, "rows").Select(o => o.GetProperty("outbox"))
                .Where(o => o.ValueKind == JsonValueKind.Object).Select(o => Text(o, "state")).OrderBy(s => s));
            Assert.Single(Items(board, "rows"), o => o.GetProperty("urgent").GetBoolean());
            await backend.LogoutAsync(CancellationToken.None);
        }

        private sealed class TornStream : MemoryStream
        {
            public TornStream()
                : base(new byte[] { 0x50, 0x4B, 3, 4 })
            {
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Position == Length ? throw new IOException("connection lost") : base.ReadAsync(buffer, offset, count, cancellationToken);
        }
    }
}
