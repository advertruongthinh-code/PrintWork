using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Services
{
    /// <summary>What the export dialog needs from the mock server: files of closed months and saved templates, with the refusals of the real one.</summary>
    internal sealed partial class QaOfficeServer
    {
        /// <summary>By lower-case account; another sign-in keeps them, as the database of the server does.</summary>
        private readonly Dictionary<string, JsonArray> _templates = new(StringComparer.Ordinal);

        /// <summary>Label is the field of ExportLabels. dims is two columns in the file, and sorts by area of one piece.</summary>
        private (string Key, string Label, Func<OrderListItemResponse, FilteredExportCell> Cell, Func<OrderListItemResponse, object?> Sort)[] ClosedColumns()
        {
            static FilteredExportCell Text(string? value) => FilteredExportCell.Text(value);
            static FilteredExportCell Whole(long? value) => FilteredExportCell.Number(value, isInteger: true);
            string Finishes(OrderRecord o) => string.Join(", ", _data.PostProcesses.Where(p => o.PostProcessIds.Contains(p.Id)).Select(p => p.Name));
            return new (string, string, Func<OrderListItemResponse, FilteredExportCell>, Func<OrderListItemResponse, object?>)[]
            {
                ("code", "col_order_code", o => Text(o.Code), o => o.Code),
                ("customer", "col_customer", o => Text(o.CustomerName), o => o.CustomerName),
                ("assignee", "col_coordinator", o => Text(o.AssigneeDisplayName), o => o.AssigneeDisplayName),
                ("performer", "col_operator", o => Text(o.PerformerDisplayName), o => o.PerformerDisplayName),
                ("printer", "col_printer", o => Text(o.PrinterName), o => o.PrinterName),
                ("material", "col_material", o => Text(o.MaterialName), o => o.MaterialName),
                ("finishes", "col_post_processes", o => Text(Finishes(o)), Finishes),
                ("dims", "col_width_mm", o => Whole(o.WidthMm), o => o.WidthMm * o.HeightMm),
                ("dims", "col_height_mm", o => Whole(o.HeightMm), o => null),
                ("qty", "col_quantity", o => Whole(o.Quantity), o => o.Quantity),
                ("area", "col_area_m2", o => FilteredExportCell.Number(o.AreaMm2 / 1_000_000m), o => o.AreaMm2),
                ("version", "col_file_version", o => Text("V" + o.FileVersion), o => (long)o.FileVersion),
                ("received", "col_received_date", o => Text(o.ReceivedDate), o => o.ReceivedDate),
                ("due", "col_expected_delivery", o => Text(ClientXlsxExporter.FormatExpectedDelivery12h(o.ExpectedDeliveryAt)), o => o.ExpectedDeliveryAt),
                ("doneAt", "col_completed_at", o => Text(LocalizationKeys.FormatVietnamTime(o.DoneAt)), o => o.DoneAt),
                ("note", "col_notes", o => Text(o.Notes), o => o.Notes),
            };
        }

        private HttpResponseMessage ClosedXlsx(long id, JsonObject body)
        {
            RequireOffice();
            var all = ClosedColumns();
            List<string> keys = all.Select(c => c.Key).Distinct().ToList();
            List<string> columns = body["columns"] is JsonNode chosen ? Keys(chosen) : keys;
            List<(string Key, bool Desc)> sort = body["sort"] is JsonNode levels ? SortLevels(levels) : new();
            Require(!columns.Except(keys).Any() && !LiveReportExportService.RequiredColumns.Except(columns).Any() && !sort.Select(s => s.Key).Except(keys).Any());
            MonthlyReportRecord report = _reports.Find(r => r.Id == id) ?? throw new BridgeException(404, "not_found");

            IOrderedEnumerable<OrderListItemResponse> rows = _data.Orders.Where(o => o.Status == "done" && MonthOf(o.DoneAt) == report.YearMonth).OrderBy(_ => 0);
            foreach ((string key, bool desc) in sort)
            {
                Func<OrderListItemResponse, object?> value = all.First(c => c.Key == key).Sort;
                object? Sorted(OrderListItemResponse o) => value(o) is string text ? TextOrder(text, key == "performer" ? o.PerformerUsername : null) : value(o);
                rows = rows.ThenBy(o => Sorted(o) is null);
                rows = desc ? rows.ThenByDescending(Sorted, SortValues) : rows.ThenBy(Sorted, SortValues);
            }
            List<OrderListItemResponse> sorted = rows.ThenBy(o => o.DoneAt).ThenBy(o => o.Id).ToList();

            // The second sheet stays the one of an open month; the server has a summary by performer there.
            FilteredExportDocument document = LiveReportExportService.BuildDocument(Month(report.YearMonth).LiveItems, (int)report.TotalOrders,
                report.YearMonth, _me.RoleCode == "manager", DesktopLocalizationProvider.Instance, _me.DisplayName,
                DateTimeOffset.FromUnixTimeMilliseconds(_nowMs)); // the file does not say who closed the month, or when
            var written = columns.SelectMany(key => all.Where(c => c.Key == key)).ToList();
            document.Columns = written.Select(c => new FilteredExportColumn((string?)body["labels"]?[c.Label] ?? c.Label, c.Key is "dims" or "qty" or "area")).ToList();
            document.Rows = sorted.Select(o => (IReadOnlyList<FilteredExportCell>)written.Select(c => c.Cell(o)).ToList()).ToList();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ClientXlsxExporter.BuildXlsxBytes(document)) };
        }

        private static readonly Comparer<object?> SortValues = Comparer<object?>.Create((a, b) =>
            a is string text ? string.CompareOrdinal(text, (string?)b) : Comparer<long?>.Default.Compare((long?)a, (long?)b));

        /// <summary>Without diacritics, the crossed d after d; equal texts then by their real spelling and by account. Null for a blank.</summary>
        private static string? TextOrder(string text, string? username) => string.IsNullOrWhiteSpace(text) ? null :
            VietnameseTextNormalizer.Normalize(text.Replace("\u0111", "d\ue000").Replace("\u0110", "d\ue000")) + "\0" + text + "\0" + username;

        // ---- templates -----------------------------------------------------------------------------------------------

        private HttpResponseMessage Templates(string method, string? id, JsonObject body)
        {
            RequireOffice();
            string account = _me.Username.ToLowerInvariant();
            if (!_templates.TryGetValue(account, out JsonArray? saved))
            {
                _templates[account] = saved = new JsonArray();
            }
            if (id is not null)
            {
                Require(Guid.TryParse(id, out Guid key));
                int at = saved.Select(t => (string?)t!["id"]).ToList().IndexOf(key.ToString("D"));
                if (method == "PUT")
                {
                    JsonNode template = Checked(body, key.ToString("D"));
                    Require(at >= 0 || saved.Count < 50);
                    if (at < 0)
                    {
                        saved.Add(template);
                    }
                    else
                    {
                        saved[at] = template;
                    }
                }
                else if (at >= 0)
                {
                    saved.RemoveAt(at);
                }
            }
            return Json(200, new JsonObject { ["templates"] = saved.DeepClone() });
        }

        /// <summary>The limits of the server; lengths count characters, not UTF-16 units. Fields it does not know are kept.</summary>
        private static JsonNode Checked(JsonObject body, string id)
        {
            JsonNode template = body.DeepClone();
            string name = Text(body["name"]).Trim();
            Require(name.Length != 0 && Length(name) <= 60 && Length(Text(body["filter"])) <= 2000 && IsKey(Text(body["screen"])));
            Require(body["scope"] is null || IsKey(Text(body["scope"])));
            Require(SortLevels(body["sort"]).Count <= 32 && Keys(body["columns"]).Count is >= 1 and <= 32);
            template["name"] = name;
            template["scope"] ??= null;
            template["id"] = id;
            // The encoder still writes a character outside the BMP as twelve bytes; the server stores four.
            string stored = Regex.Replace(template.ToJsonString(Unescaped), @"\\uD[89AB]..\\uD[C-F]..", "1234");
            Require(Depth(template) <= 16 && Encoding.UTF8.GetByteCount(stored) <= 16 * 1024);
            return template;
        }

        private static readonly JsonSerializerOptions Unescaped = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static int Depth(JsonNode? node) => node switch
        {
            JsonArray items => 1 + items.Select(Depth).DefaultIfEmpty().Max(),
            JsonObject fields => 1 + fields.Select(f => Depth(f.Value)).DefaultIfEmpty().Max(),
            _ => 0,
        };

        private static int Length(string text)
        {
            Require(!text.Any(char.IsControl));
            return text.Count(c => !char.IsLowSurrogate(c));
        }

        private static bool IsKey(string text) => Regex.IsMatch(text, "\\A[A-Za-z0-9_]{1,32}\\z");

        private static List<string> Keys(JsonNode? node)
        {
            List<string> keys = (node as JsonArray)?.Select(Text).ToList() ?? throw new BridgeException(400, "validation_failed");
            Require(keys.All(IsKey) && keys.Distinct().Count() == keys.Count);
            return keys;
        }

        private static List<(string Key, bool Desc)> SortLevels(JsonNode? node)
        {
            JsonArray levels = node as JsonArray ?? throw new BridgeException(400, "validation_failed");
            Keys(new JsonArray(levels.Select(l => (l as JsonObject)?["key"]?.DeepClone()).ToArray()));
            Require(levels.All(l => Text(l!["dir"]) is "asc" or "desc"));
            return levels.Select(l => (Text(l!["key"]), Text(l["dir"]) == "desc")).ToList();
        }

        private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text! : throw new BridgeException(400, "validation_failed");

        private static void Require(bool valid)
        {
            if (!valid)
            {
                throw new BridgeException(400, "validation_failed");
            }
        }

        private void RequireOffice()
        {
            if (_me.RoleCode == "operator")
            {
                throw new BridgeException(403, "forbidden_role");
            }
        }
    }
}
