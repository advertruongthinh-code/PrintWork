using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>What the export dialog asks of the local API: chosen columns, saved templates and the orders not finished yet (#223).</summary>
    public sealed class ExportDialogTests
    {
        private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly string[] ClosedKeys =
        {
            "code", "customer", "assignee", "performer", "printer", "material", "finishes", "dims", "qty", "area", "version", "received", "due", "doneAt", "note",
        };

        private static string[] ReportColumns => LiveReportExportService.RequiredColumns.ToArray();

        private static string Loc(string key) => DesktopLocalizationProvider.Instance.Get(key);

        /// <summary>Signed in; a save dialog that opens answers with <paramref name="target"/> and is counted.</summary>
        private static BridgeFixture Office(out string target, out Func<int> dialogs, string actor = "coord-1", Action<OfficeQaDatasetResult>? change = null)
        {
            var f = new BridgeFixture(change);
            f.SignIn(actor);
            string path = target = Path.Combine(f.Folder.Path, "export.out");
            int opened = 0;
            dialogs = () => opened;
            f.Native.PickSavePath = _ =>
            {
                opened++;
                return Task.FromResult<string?>(path);
            };
            return f;
        }

        private static List<string[]> Sheet(string path)
        {
            using ZipArchive zip = ZipFile.OpenRead(path);
            using Stream s = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            return XDocument.Load(s).Descendants(Ns + "row").Select(r => r.Elements(Ns + "c").Select(c => c.Value).ToArray()).ToList();
        }

        // ---- required columns ----------------------------------------------------------------------------------------

        [Theory]
        [InlineData("code")]
        [InlineData("customer")]
        [InlineData("status")]
        public async Task An_order_file_without_a_required_column_is_refused_before_the_dialog(string missing)
        {
            using BridgeFixture f = Office(out _, out Func<int> dialogs);
            JsonElement list = await f.SendAsync("GET", "orders", null, 200);
            object Body(IEnumerable<string> columns) => new
            {
                load_id = list.GetProperty("load_id").GetString(),
                scope = "filtered",
                rows = list.GetProperty("rows").EnumerateArray().Select(r => new { id = r.GetProperty("id").GetInt64(), revision = r.GetProperty("revision").GetInt64() }),
                selected_ids = Array.Empty<long>(),
                columns,
            };
            string[] all = { "due", "status", "code", "customer" };
            Assert.Equal("validation_failed", await f.ErrorAsync("POST", "exports/xlsx", Body(all.Where(c => c != missing)), 400));
            Assert.Equal(0, dialogs());
            await f.SendAsync("POST", "exports/xlsx", Body(all), 200);
            Assert.Equal(1, dialogs());
        }

        // ---- open month ----------------------------------------------------------------------------------------------

        private static async Task<Func<string, IEnumerable<string?>?, object>> MonthAsync(BridgeFixture f)
        {
            JsonElement month = await f.SendAsync("GET", "reports/monthly?year_month=2026-12", null, 200);
            return (format, columns) =>
            {
                var body = new Dictionary<string, object?>
                {
                    ["format"] = format, ["load_id"] = month.GetProperty("load_id").GetString(), ["scope"] = "filtered",
                    ["order_ids"] = new long[] { 9, 4 }, ["selected_ids"] = Array.Empty<long>(),
                };
                if (columns is not null)
                {
                    body["columns"] = columns;
                }
                return body;
            };
        }

        [Theory]
        [InlineData("csv")]
        [InlineData("xlsx")]
        public async Task An_open_month_file_has_the_chosen_columns_in_the_chosen_order(string format)
        {
            using BridgeFixture f = Office(out string target, out _);
            Func<string, IEnumerable<string?>?, object> body = await MonthAsync(f);
            await f.SendAsync("POST", "reports/monthly/live/export", body(format, new[] { "area", "assignee", "doneAt", "code", "performer", "customer" }), 200);

            List<string[]> rows = format == "xlsx" ? Sheet(target) : File.ReadAllLines(target)
                .Select(l => l.Split(new[] { "," }, StringSplitOptions.None).Select(c => c.Trim('"')).ToArray()).ToList();
            Assert.Equal(new[]
            {
                LocalizationKeys.ColAreaM2, LocalizationKeys.KanbanAssignee, LocalizationKeys.ColDoneAt, LocalizationKeys.ColCode, LocalizationKeys.ColPerformer, LocalizationKeys.ColCustomer,
            }.Select(Loc), rows[0]);
            OrderListItemResponse first = f.Data.Orders.Single(o => o.Id == 9);
            Assert.Equal(new[] { first.AssigneeDisplayName, "PW-009", first.PerformerDisplayName, first.CustomerName }, new[] { rows[1][1], rows[1][3], rows[1][4], rows[1][5] });
            Assert.Equal(12m, decimal.Parse(rows[1][0], System.Globalization.CultureInfo.InvariantCulture));
            Assert.Equal("PW-004", rows[2][3]);
            Assert.Equal(3, rows.Count);
        }

        [Fact]
        public async Task An_open_month_file_refuses_bad_columns_before_the_dialog()
        {
            using BridgeFixture f = Office(out _, out Func<int> dialogs);
            Func<string, IEnumerable<string?>?, object> body = await MonthAsync(f);
            var bad = ReportColumns.Select(missing => ReportColumns.Where(c => c != missing).Cast<string?>().ToArray()).ToList();
            bad.Add(new string?[0]);
            foreach (string? extra in new[] { "code", "nope", "status", "Printer", null })
            {
                bad.Add(ReportColumns.Append(extra).ToArray());
            }
            foreach (string?[] columns in bad)
            {
                Assert.Equal("validation_failed", await f.ErrorAsync("POST", "reports/monthly/live/export", body("csv", columns), 400));
            }
            Assert.Equal("forbidden_role", await f.ErrorAsync("POST", "reports/monthly/live/export", body("csv", ReportColumns.Append("zone")), 403));
            Assert.Equal(0, dialogs());

            f.SignIn("mgr-1");
            body = await MonthAsync(f);
            await f.SendAsync("POST", "reports/monthly/live/export", body("csv", ReportColumns.Append("zone")), 200);
            Assert.Equal(1, dialogs());
        }

        // ---- closed month --------------------------------------------------------------------------------------------

        private static JsonElement ClosedBody(BridgeFixture f) =>
            JsonDocument.Parse(f.Http.Bodies("POST /api/reports/monthly/2/xlsx").Last()).RootElement;

        [Fact]
        public async Task Columns_and_sort_of_a_closed_month_go_to_the_server_beside_the_labels()
        {
            using BridgeFixture f = Office(out _, out _);
            await f.SendAsync("GET", "reports/monthly?year_month=2026-11", null, 200);
            foreach (object? nothing in new[] { null, new { } })
            {
                await f.SendAsync("POST", "reports/monthly/2/xlsx", nothing, 200);
                Assert.Equal(new[] { "labels" }, ClosedBody(f).EnumerateObject().Select(p => p.Name));
            }

            string[] columns = Enumerable.Reverse(ReportColumns).Append("note").ToArray();
            await f.SendAsync("POST", "reports/monthly/2/xlsx", new
            {
                columns,
                sort = new[] { new { key = "performer", dir = "asc" }, new { key = "doneAt", dir = "desc" } },
                labels = new { col_customer = "from the page" },
            }, 200);
            JsonElement sent = ClosedBody(f);
            Assert.Equal(columns, sent.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
            Assert.Equal("[{\"key\":\"performer\",\"dir\":\"asc\"},{\"key\":\"doneAt\",\"dir\":\"desc\"}]", sent.GetProperty("sort").GetRawText());
            JsonElement labels = sent.GetProperty("labels");
            Assert.Equal(Loc(LocalizationKeys.ExcelColCustomer), labels.GetProperty("col_customer").GetString());
            Assert.Equal("Gia c\u00f4ng", labels.GetProperty("col_post_processes").GetString());
            Assert.Equal("Th\u1eddi \u0111i\u1ec3m giao d\u1ef1 ki\u1ebfn", labels.GetProperty("col_expected_delivery").GetString());
        }

        [Fact]
        public async Task A_closed_month_without_a_required_column_is_refused_before_the_dialog_and_the_rest_by_the_server()
        {
            using BridgeFixture f = Office(out string target, out Func<int> dialogs);
            await f.SendAsync("GET", "reports/monthly?year_month=2026-11", null, 200);
            foreach (string missing in ReportColumns)
            {
                Assert.Equal("validation_failed", await f.ErrorAsync("POST", "reports/monthly/2/xlsx", new { columns = ReportColumns.Where(c => c != missing) }, 400));
            }
            Assert.Equal("validation_failed", await f.ErrorAsync("POST", "reports/monthly/2/xlsx", new[] { "code" }, 400));
            Assert.Equal(0, dialogs());
            Assert.Empty(f.Http.Paths("POST /api/reports/monthly/2/xlsx"));

            File.WriteAllText(target, "old");
            var level = new { key = "qty", dir = "asc" };
            foreach (object bad in new object[]
            {
                new { columns = ReportColumns.Append("zone") },
                new { columns = ReportColumns.Append("status") },
                new { columns = ReportColumns.Append("code") },
                new { sort = new[] { new { key = "zone", dir = "asc" } } },
                new { sort = new[] { new { key = "qty", dir = "ASC" } } },
                new { sort = new[] { level, level } },
            })
            {
                Assert.Equal("validation_failed", await f.ErrorAsync("POST", "reports/monthly/2/xlsx", bad, 400));
            }
            Assert.Equal("old", File.ReadAllText(target));
        }

        [Fact]
        public async Task The_mock_writes_a_closed_month_as_the_server_does()
        {
            long at = DateTimeOffset.Parse("2026-11-05T09:30:00+07:00").ToUnixTimeMilliseconds();
            var names = new[] { "\u0110\u00f4ng", "dz", "", "\u00c1nh", "an", "E" };
            using BridgeFixture f = Office(out string target, out _, change: d =>
            {
                List<OrderListItemResponse> orders = d.Orders.Take(names.Length).ToList();
                for (int i = 0; i < orders.Count; i++)
                {
                    (orders[i].Status, orders[i].DoneAt, orders[i].CustomerName, orders[i].WidthMm, orders[i].HeightMm) = ("done", at + i, names[i], 2000, 3000 + i);
                    orders[i].ExpectedDeliveryAt = i == 0 ? null : 1_797_390_000 - i;
                }
            });
            await f.SendAsync("GET", "reports/monthly?year_month=2026-11", null, 200);

            await f.SendAsync("POST", "reports/monthly/2/xlsx", null, 200);
            List<string[]> usual = Sheet(target);
            Assert.Equal(16, usual[0].Length);
            Assert.Equal(new[] { "PW-001", "PW-002", "PW-003", "PW-004", "PW-005", "PW-006" }, usual.Skip(1).Select(r => r[0]));
            await f.SendAsync("POST", "reports/monthly/2/xlsx", new { columns = ClosedKeys }, 200);
            Assert.Equal(usual, Sheet(target));

            async Task<string> OrderAsync(string key, string dir)
            {
                await f.SendAsync("POST", "reports/monthly/2/xlsx", new
                {
                    columns = new[] { "dims", "customer", "area", "code", "doneAt", "performer" }, sort = new[] { new { key, dir } },
                }, 200);
                List<string[]> rows = Sheet(target);
                Assert.Equal(new[] { LocalizationKeys.ExcelColWidthMm, LocalizationKeys.ExcelColHeightMm, LocalizationKeys.ExcelColCustomer }.Select(Loc), rows[0].Take(3));
                Assert.Equal("2000", rows[1][0]);
                Assert.Equal("05/11/2026 09:30 AM", rows[1][5]);
                return string.Concat(rows.Skip(1).Select(r => r[4].Last()));
            }
            // The cases of server/tests/export_closed_month.rs: no diacritics, the crossed d after d, blanks last both ways.
            Assert.Equal("542163", await OrderAsync("customer", "asc"));
            Assert.Equal("612453", await OrderAsync("customer", "desc"));
            Assert.Equal("654321", await OrderAsync("dims", "desc"));
            Assert.Equal("654321", await OrderAsync("due", "asc"));
            Assert.Equal("234561", await OrderAsync("due", "desc"));
        }

        // ---- templates -----------------------------------------------------------------------------------------------

        private const string Id1 = "0b6f0c4e-7d5a-4f0e-9a39-6f1f4c1f0a01";
        private const string Id2 = "0b6f0c4e-7d5a-4f0e-9a39-6f1f4c1f0a02";

        private static Dictionary<string, object?> Template(string name) => new()
        {
            ["name"] = name, ["screen"] = "orders", ["filter"] = "trang_thai:done", ["scope"] = null,
            ["sort"] = new[] { new { key = "due", dir = "asc" } }, ["columns"] = new[] { "code", "customer", "status" },
        };

        private static Dictionary<string, object?> With(string field, object? value) => new(Template("T")) { [field] = value };

        private static string Names(JsonElement reply)
        {
            Assert.True(reply.GetProperty("supported").GetBoolean());
            return string.Join(",", reply.GetProperty("templates").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        }

        [Fact]
        public async Task Templates_belong_to_the_account_and_keep_their_place()
        {
            using BridgeFixture f = Office(out _, out _);
            Assert.Equal("", Names(await f.SendAsync("GET", "export-templates", null, 200)));
            await f.SendAsync("PUT", "export-templates/" + Id1, Template("A"), 200);
            Assert.Equal("A,B", Names(await f.SendAsync("PUT", "export-templates/" + Id2, Template("B"), 200)));
            JsonElement edited = await f.SendAsync("PUT", "export-templates/" + Id1.ToUpperInvariant(), Template(" A2 "), 200);
            Assert.Equal("A2,B", Names(edited));
            Assert.Equal(Id1, edited.GetProperty("templates")[0].GetProperty("id").GetString());

            f.SignIn("mgr-1");
            Assert.Equal("", Names(await f.SendAsync("GET", "export-templates", null, 200)));
            Assert.Equal("", Names(await f.SendAsync("DELETE", "export-templates/" + Id1, null, 200)));
            Assert.Equal("M", Names(await f.SendAsync("PUT", "export-templates/" + Id1, Template("M"), 200)));

            QaOrdersFixture.Actor coord = f.Fixture.Actors["coord-1"];
            f.SignInAs(coord.Username.ToUpperInvariant(), coord.DisplayName, coord.Role);
            Assert.Equal("A2,B", Names(await f.SendAsync("GET", "export-templates", null, 200)));
            Assert.Equal("B", Names(await f.SendAsync("DELETE", "export-templates/" + Id1, null, 200)));
            Assert.Equal("B", Names(await f.SendAsync("DELETE", "export-templates/" + Id1, null, 200)));
        }

        [Fact]
        public async Task A_template_travels_whole_with_fields_this_client_does_not_know()
        {
            using BridgeFixture f = Office(out _, out _);
            Dictionary<string, object?> template = With("filter", "may_in:=\"Taimes T5\" \\ '; DROP <script> kh\u00e1ch:\u0110\u1eb7ng");
            template["future"] = new { widths = new object?[] { 1, 2.5, null }, note = (string?)null };
            JsonElement saved = await f.SendAsync("PUT", "export-templates/" + Id1, template, 200);

            JsonElement sent = JsonDocument.Parse(f.Http.Bodies("PUT /api/export-templates/" + Id1).Single()).RootElement;
            Assert.Equal(JsonSerializer.Serialize(template), JsonSerializer.Serialize(sent));
            template["id"] = Id1;
            Assert.Equal(JsonSerializer.Serialize(template), JsonSerializer.Serialize(saved.GetProperty("templates")[0]));
            Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(await f.SendAsync("GET", "export-templates", null, 200)));
        }

        [Theory]
        [InlineData("GET", "export-templates")]
        [InlineData("PUT", "export-templates/" + Id1)]
        [InlineData("DELETE", "export-templates/" + Id1)]
        public async Task An_old_server_has_no_templates_and_an_operator_no_route(string method, string path)
        {
            using BridgeFixture f = Office(out _, out _);
            object? body = method == "PUT" ? Template("A") : null;
            f.Reply = r => r.RequestUri.AbsolutePath.StartsWith("/api/export-templates", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) } : null;
            Assert.Equal("{\"supported\":false,\"templates\":[]}", (await f.SendAsync(method, path, body, 200)).GetRawText());
            // Any other failure is no old server.
            f.Reply = r => r.RequestUri.AbsolutePath.StartsWith("/api/export-templates", StringComparison.Ordinal)
                ? StubHttpHandler.JsonResponse(HttpStatusCode.InternalServerError, "{\"error_code\":\"internal_error\",\"message\":\"x\"}") : null;
            Assert.Equal("internal_error", await f.ErrorAsync(method, path, body, 500));
            f.Reply = null;

            f.SignIn("op-1");
            f.Http.Clear();
            Assert.Equal("forbidden_role", await f.ErrorAsync(method, path, body, 403));
            Assert.Empty(f.Http.All());
        }

        [Fact]
        public async Task A_page_that_is_gone_saves_no_template_and_a_wrong_path_or_body_is_refused()
        {
            using BridgeFixture f = Office(out _, out _);
            f.DocumentAlive = false;
            Assert.Equal("stale_window", await f.ErrorAsync("PUT", "export-templates/" + Id1, Template("A"), 409));
            Assert.Equal("stale_window", await f.ErrorAsync("DELETE", "export-templates/" + Id1, null, 409));
            f.DocumentAlive = true;
            Assert.Equal("validation_failed", await f.ErrorAsync("PUT", "export-templates/" + Id1, new[] { 1 }, 400));
            await f.SendAsync("PUT", "export-templates/not-a-uuid", Template("A"), 404);
            await f.SendAsync("POST", "export-templates", Template("A"), 405);
            Assert.DoesNotContain(f.Http.All(), l => l.Contains("export-templates"));
        }

        // The limits of server/tests/export_templates.rs, through the bridge and the mock server.
        [Fact]
        public async Task The_mock_accepts_the_last_value_of_every_limit_and_refuses_the_next()
        {
            using BridgeFixture f = Office(out _, out _);
            static string Wide(int n) => string.Concat(Enumerable.Repeat("\U00020000", n));
            static string[] Keys(int n) => Enumerable.Range(0, n).Select(i => i.ToString("00000000000000000000000000000000")).ToArray();
            static object[] Sort(int n) => Keys(n).Select(key => (object)new { key, dir = "desc" }).ToArray();
            string key = new('k', 32);
            foreach ((string field, object? good, object? bad) in new (string, object?, object?)[]
            {
                ("name", Wide(60), Wide(61)), ("name", "x", "  "), ("name", "a b", "a\nb"),
                ("screen", key, key + "k"), ("screen", "a_B9", "a-b"), ("screen", "reports", ""),
                ("filter", Wide(2000), Wide(2001)), ("filter", "", "a\0b"),
                ("scope", key, key + "k"), ("scope", null, ""),
                ("sort", Sort(32), Sort(33)), ("sort", Sort(0), Sort(1).Concat(Sort(1))),
                ("sort", Sort(1), new[] { new { key = "a", dir = "ASC" } }), ("sort", Sort(1), new[] { new { key = "a b", dir = "asc" } }),
                ("columns", Keys(32), Keys(33)), ("columns", Keys(1), Keys(0)), ("columns", Keys(2), Keys(1).Concat(Keys(1))),
                ("columns", new[] { "doneAt" }, new[] { "done.at" }), ("columns", Keys(1), new[] { 1 }),
            })
            {
                JsonElement saved = await f.SendAsync("PUT", "export-templates/" + Id1, With(field, good), 200);
                Assert.Equal(JsonSerializer.Serialize(good), JsonSerializer.Serialize(saved.GetProperty("templates")[0].GetProperty(field)));
                Assert.Equal("validation_failed", await f.ErrorAsync("PUT", "export-templates/" + Id1, With(field, bad), 400));
            }
            foreach (string field in new[] { "name", "screen", "filter", "sort", "columns" })
            {
                Dictionary<string, object?> body = Template("T");
                body.Remove(field);
                Assert.Equal("validation_failed", await f.ErrorAsync("PUT", "export-templates/" + Id1, body, 400));
            }

            // Fields the server does not know: 16 KiB of UTF-8 as it stores them, 16 levels with the template itself.
            static object Nested(int levels) => levels == 0 ? 1 : new[] { Nested(levels - 1) };
            int free = 16 * 1024 - Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new Dictionary<string, object?>(Template("T")) { ["id"] = Id1, ["future"] = "" }));
            string wide = Wide(100) + new string('\u1ebf', 100);
            free -= Encoding.UTF8.GetByteCount(wide);
            foreach ((object good, object bad) in new (object, object)[] { (Nested(15), Nested(16)), (wide + new string('x', free), wide + new string('x', free + 1)) })
            {
                await f.SendAsync("PUT", "export-templates/" + Id1, With("future", good), 200);
                Assert.Equal("validation_failed", await f.ErrorAsync("PUT", "export-templates/" + Id1, With("future", bad), 400));
            }

            var largest = new Dictionary<string, object?>
            {
                ["name"] = Wide(60), ["screen"] = key, ["filter"] = Wide(2000), ["scope"] = key, ["sort"] = Sort(32), ["columns"] = Keys(32),
            };
            await f.SendAsync("PUT", "export-templates/" + Id1, largest, 200);
            // Serialize escapes every character, which no page does: twelve bytes each, still inside the limit of the host.
            Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(largest).Length, 20_000, LocalWebHost.BodyLimitFor("PUT", "/local/api/export-templates/" + Id1));

            for (int i = 1; i < 50; i++)
            {
                await f.SendAsync("PUT", "export-templates/" + Guid.NewGuid(), Template("T" + i), 200);
            }
            await f.SendAsync("PUT", "export-templates/" + Guid.NewGuid(), Template("T50"), 400);
            Assert.StartsWith("Again,", Names(await f.SendAsync("PUT", "export-templates/" + Id1, Template("Again"), 200)));
        }

        [Fact]
        public void The_largest_closed_month_request_fits_its_body_limit() =>
            Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(new { columns = ClosedKeys, sort = ClosedKeys.Select(key => new { key, dir = "desc" }) }).Length,
                500, LocalWebHost.BodyLimitFor("POST", "/local/api/reports/monthly/2/xlsx"));

        // ---- orders not finished yet ---------------------------------------------------------------------------------

        private static long[] Ids(JsonElement list) => list.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetInt64()).OrderBy(id => id).ToArray();

        [Fact]
        public async Task Open_orders_come_from_one_pending_stream_however_old_they_are()
        {
            using BridgeFixture f = Office(out _, out Func<int> dialogs, change: d => d.Orders.Single(o => o.Id == 2).ReceivedDate = "2026-09-17");
            JsonElement open = await f.SendAsync("GET", "order-statistics?open=1", null, 200);

            Assert.Equal(new long[] { 1, 2, 3, 7, 8, 10, 11, 13, 14, 16 }, Ids(open));
            Assert.StartsWith("order-statistics-", open.GetProperty("load_id").GetString());
            Assert.All(f.Http.All().Where(l => l.Contains("/api/order")), l => Assert.StartsWith("GET /api/orders?", l));
            Assert.All(f.Http.Paths("GET /api/orders?"), l => Assert.Contains("status=pending", l));

            // The calendar keeps its own set: the file still comes from the open orders.
            Assert.Equal(16, Ids(await f.SendAsync("GET", "orders", null, 200)).Length);
            JsonElement row = open.GetProperty("rows")[0];
            await f.SendAsync("POST", "exports/xlsx", new
            {
                load_id = open.GetProperty("load_id").GetString(), scope = "filtered", selected_ids = Array.Empty<long>(), columns = ClientXlsxExporter.RequiredOrderColumns,
                rows = new[] { new { id = row.GetProperty("id").GetInt64(), revision = row.GetProperty("revision").GetInt64() } },
            }, 200);
            Assert.Equal(1, dialogs());
            foreach (string bad in new[] { "0", "true", "" })
            {
                await f.SendAsync("GET", "order-statistics?open=" + bad, null, 400);
            }
        }

        [Fact]
        public async Task Reading_the_open_orders_again_tells_no_page_to_read_again()
        {
            using BridgeFixture f = Office(out _, out _);
            await f.SendAsync("GET", "order-statistics?open=1", null, 200);
            f.Now += TimeSpan.FromSeconds(6);
            await f.SendAsync("GET", "order-statistics?open=1", null, 200);
            Assert.Equal(2, f.Http.Paths("GET /api/orders?").Count);
            Assert.Empty(f.Pushed("local.refresh"));
        }

        [Fact]
        public async Task An_order_that_completes_leaves_the_open_orders()
        {
            using BridgeFixture f = Office(out _, out _);
            JsonElement before = await f.SendAsync("GET", "order-statistics?open=1", null, 200);
            Assert.Contains(3L, Ids(before));
            OrderListItemResponse order = f.Data.Orders.Single(o => o.Id == 3);
            (order.Status, order.DoneAt, order.Revision) = ("done", 1_797_354_000_000, order.Revision + 1);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { 3 } });
            await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => p.GetProperty("scope").GetString() == "order-statistics"), "table refresh");

            JsonElement after = await f.SendAsync("GET", "order-statistics?open=1", null, 200);
            Assert.Equal(Ids(before).Where(id => id != 3), Ids(after));
            Assert.NotEqual(before.GetProperty("load_id").GetString(), after.GetProperty("load_id").GetString());
        }
    }
}
