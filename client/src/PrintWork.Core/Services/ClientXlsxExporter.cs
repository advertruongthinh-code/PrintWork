using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.ViewModels;

namespace PrintWork.Core.Services
{
    public sealed class FilteredExportColumn
    {
        public FilteredExportColumn(string header, bool isNumeric = false, string? numberFormat = null)
        {
            Header = header ?? string.Empty;
            IsNumeric = isNumeric;
            NumberFormat = numberFormat;
        }

        public string Header { get; }
        public bool IsNumeric { get; }
        public string? NumberFormat { get; }
    }

    public sealed class FilteredExportCell
    {
        private FilteredExportCell(bool isNumeric, string? textValue, decimal? numericValue, bool isInteger)
        {
            IsNumeric = isNumeric;
            TextValue = textValue;
            NumericValue = numericValue;
            IsInteger = isInteger;
        }

        public bool IsNumeric { get; }
        public string? TextValue { get; }
        public decimal? NumericValue { get; }
        public bool IsInteger { get; }

        public static FilteredExportCell Text(string? value)
            => new(false, value, null, false);

        public static FilteredExportCell Number(decimal? value, bool isInteger = false)
            => new(true, null, value, isInteger);
    }

    public sealed class FilteredExportDocument
    {
        public IReadOnlyList<FilteredExportColumn> Columns { get; set; } = Array.Empty<FilteredExportColumn>();
        public IReadOnlyList<IReadOnlyList<FilteredExportCell>> Rows { get; set; } = Array.Empty<IReadOnlyList<FilteredExportCell>>();
        public IReadOnlyList<KeyValuePair<string, string>> MetadataRows { get; set; } = Array.Empty<KeyValuePair<string, string>>();
    }

    public static class ClientXlsxExporter
    {
        private const string NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string NsRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string NsPkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";
        private const string NsContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

        /// <summary>Column keys no export of the order table may leave out.</summary>
        public static readonly IReadOnlyList<string> RequiredOrderColumns = Array.AsReadOnly(new[] { "code", "customer", "status" });

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static string FormatExpectedDelivery12h(long? epochSeconds)
        {
            if (!epochSeconds.HasValue)
            {
                return string.Empty;
            }
            DateTimeOffset vn = DateTimeOffset.FromUnixTimeSeconds(epochSeconds.Value).ToOffset(FilterValueHelper.VietnamOffset);
            return vn.ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture);
        }

        public static IEnumerable<T> ResolveContextualRows<T>(IEnumerable<T>? selectedRows, IEnumerable<T> filteredRows)
        {
            if (filteredRows is null)
            {
                throw new ArgumentNullException(nameof(filteredRows));
            }
            if (selectedRows is not null)
            {
                List<T> selected = selectedRows.ToList();
                if (selected.Count > 0)
                {
                    return selected;
                }
            }
            return filteredRows;
        }

        // Web table export: rows come from the published snapshot in the order the table shows them (selection or filtered set),
        // texts, headers and display units are those of the table, and the area total sums integer mm2 before rounding.
        public static FilteredExportDocument BuildOrderSnapshotDocument(
            OrderSnapshot snapshot,
            IReadOnlyList<long> orderedIds,
            IReadOnlyList<string> columnKeys,
            WebOrderProjector projector,
            ILocalizationProvider loc,
            string exportedBy,
            DateTimeOffset now,
            string dimUnit = "mm",
            string areaUnit = "m2")
        {
            if (snapshot.LoadId is null)
            {
                throw new OrderSnapshotException("stale_view");
            }
            if (RequiredOrderColumns.Except(columnKeys).Any() ||
                columnKeys.Distinct(StringComparer.Ordinal).Count() != columnKeys.Count ||
                columnKeys.Any(k => !WebOrderProjector.ColumnKeys.Contains(k) || (k == "zone" && !projector.IncludeZone)))
            {
                throw new OrderSnapshotException("invalid_export_request");
            }
            var byId = snapshot.Items.ToDictionary(o => o.Id);
            if (orderedIds.Distinct().Count() != orderedIds.Count || orderedIds.Any(id => !byId.ContainsKey(id)))
            {
                throw new OrderSnapshotException("invalid_export_request");
            }

            long totalMm2 = 0;
            var rows = new List<IReadOnlyList<FilteredExportCell>>(orderedIds.Count);
            foreach (long id in orderedIds)
            {
                OrderListItemResponse src = byId[id];
                totalMm2 += src.AreaMm2 ?? 0;
                WebOrderRow row = projector.Project(src);
                rows.Add(columnKeys.Select(k => OrderCell(src, row, k, loc, dimUnit, areaUnit)).ToArray());
            }
            return new FilteredExportDocument
            {
                Columns = columnKeys.Select(k => new FilteredExportColumn(
                    k == "area"
                        ? loc.Format(LocalizationKeys.OfficeAreaColUnit, loc.Get(OrderColumnHeaderKey(k)), areaUnit == "cm2" ? "cm\u00b2" : "m\u00b2")
                        : loc.Get(OrderColumnHeaderKey(k)),
                    isNumeric: k is "area" or "qty")).ToArray(),
                Rows = rows,
                MetadataRows = new[]
                {
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaExportedBy), exportedBy),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaExportedAt),
                        now.ToOffset(FilterValueHelper.VietnamOffset).ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaSourceTable), loc.Get(LocalizationKeys.TabOrders)),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaRowScope), $"{orderedIds.Count} / {snapshot.Items.Count}"),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaTotalAreaM2), WebOrderProjector.FormatAreaM2(totalMm2)),
                },
            };
        }

        private static FilteredExportCell OrderCell(
            OrderRecord src, WebOrderRow row, string key, ILocalizationProvider loc, string dimUnit, string areaUnit) => key switch
        {
            "code" => FilteredExportCell.Text(row.Code),
            "version" => FilteredExportCell.Text(row.VersionSort > 0 ? FormattableString.Invariant($"v{row.VersionSort}") : "\u2014"),
            "customer" => FilteredExportCell.Text(row.Customer),
            "status" => FilteredExportCell.Text(loc.Get(StatusGroupKey(row.Status))),
            "delivery" => FilteredExportCell.Text(DeliveryText(row.DeliverySummary, loc)),
            "printer" => FilteredExportCell.Text(row.Printer),
            "material" => FilteredExportCell.Text(row.Material),
            "performer" => FilteredExportCell.Text(row.Performer),
            "area" => FilteredExportCell.Number(row.AreaSort / (areaUnit == "cm2" ? 100m : 1_000_000m)),
            "due" => FilteredExportCell.Text(row.Due),
            "seenAt" => FilteredExportCell.Text(row.SeenAt),
            "zone" => FilteredExportCell.Text(loc.Get(LocalizationKeys.NetworkZoneKey(row.Zone))),
            "received" => FilteredExportCell.Text(row.Received),
            "doneAt" => FilteredExportCell.Text(row.DoneAt),
            "dims" => FilteredExportCell.Text(row.Dims is null ? null :
                $"{ViewModelHelpers.FormatMmInUnit(src.WidthMm, dimUnit)}\u00d7{ViewModelHelpers.FormatMmInUnit(src.HeightMm, dimUnit)} {dimUnit}"),
            "qty" => FilteredExportCell.Number(row.Qty, isInteger: true),
            "finishes" => FilteredExportCell.Text(string.Join(", ", row.Finishes)),
            "assignee" => FilteredExportCell.Text(row.Assignee),
            "ds923" => FilteredExportCell.Text(loc.Get(LocalizationKeys.NasStateKey(row.Ds923))),
            "ds918" => FilteredExportCell.Text(loc.Get(row.Ds918 == "in_dropzone" ? LocalizationKeys.NasNotPublished : LocalizationKeys.NasStateKey(row.Ds918))),
            _ => FilteredExportCell.Text(row.Note),
        };

        internal static string? DeliveryText(DeliverySummary? summary, ILocalizationProvider loc) => summary?.AggregateState switch
        {
            null => null,
            "waiting_device" => loc.Get(LocalizationKeys.DeliveryStateWaitingDevice),
            "received" => loc.Format(LocalizationKeys.DeliveryStateReceivedMachineCount, summary.ReceivedDeviceCount, summary.TargetDeviceCount),
            "seen" => loc.Get(LocalizationKeys.DeliveryStateSeen) +
                (summary.SeenQueuedOffline ? ", " + loc.Get(LocalizationKeys.DeliverySeenQueuedOffline) : string.Empty),
            _ => loc.Get(LocalizationKeys.DeliveryStateSent),
        };

        private static string StatusGroupKey(string group) => group switch
        {
            "draft" => LocalizationKeys.StatusDraft,
            "sync" => LocalizationKeys.StatusPendingSync,
            "ready" => LocalizationKeys.KanbanReady,
            _ => LocalizationKeys.OrderStatusKey(group),
        };

        // The COLS table of WebUI/js/views/orders-view.js; a test compares the two.
        private static string OrderColumnHeaderKey(string key) => key switch
        {
            "code" => LocalizationKeys.ColCode,
            "version" => LocalizationKeys.ColFileVersion,
            "customer" => LocalizationKeys.ColCustomer,
            "status" => LocalizationKeys.ColStatus,
            "delivery" => LocalizationKeys.ColDelivery,
            "printer" => LocalizationKeys.ColPrinter,
            "material" => LocalizationKeys.ColMaterial,
            "performer" => LocalizationKeys.ColPerformer,
            "area" => LocalizationKeys.KpiTotalAreaShort,
            "due" => LocalizationKeys.OfficeColDue,
            "seenAt" => LocalizationKeys.OfficeColSeenAt,
            "zone" => LocalizationKeys.ColLastNetworkZone,
            "received" => LocalizationKeys.ColReceivedDate,
            "doneAt" => LocalizationKeys.ColDoneAt,
            "dims" => LocalizationKeys.ColDimensions,
            "qty" => LocalizationKeys.DetailQuantity,
            "finishes" => LocalizationKeys.ColPostProcesses,
            "assignee" => LocalizationKeys.KanbanAssignee,
            "ds923" => LocalizationKeys.OfficeColDs923,
            "ds918" => LocalizationKeys.OfficeColDs918,
            _ => LocalizationKeys.DetailNotes,
        };

        public static void Export(FilteredExportDocument document, string outputPath)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path is required.", nameof(outputPath));
            }

            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] bytes = BuildXlsxBytes(document);
            string tmpPath = $"{outputPath}.tmp.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(tmpPath, bytes);
                if (File.Exists(outputPath))
                {
                    File.Replace(tmpPath, outputPath, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(tmpPath, outputPath);
                }
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
        }

        public static byte[] BuildXlsxBytes(FilteredExportDocument document)
        {
            if (document is null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteEntry(zip, "[Content_Types].xml", WriteContentTypes);
                WriteEntry(zip, "_rels/.rels", WriteRootRels);
                WriteEntry(zip, "xl/workbook.xml", WriteWorkbook);
                WriteEntry(zip, "xl/_rels/workbook.xml.rels", WriteWorkbookRels);
                WriteEntry(zip, "xl/styles.xml", WriteStyles);
                WriteEntry(zip, "xl/worksheets/sheet1.xml", w => WriteDataSheet(w, document));
                WriteEntry(zip, "xl/worksheets/sheet2.xml", w => WriteMetadataSheet(w, document));
            }
            return ms.ToArray();
        }

        public static string StripInvalidXmlChars(string? input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return string.Empty;
            }

            var sb = new StringBuilder(input!.Length);
            foreach (char ch in input)
            {
                if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20)
                {
                    if (ch != 0xFFFE && ch != 0xFFFF)
                    {
                        sb.Append(ch);
                    }
                }
            }
            return sb.ToString();
        }

        public static string SanitizeExcelText(string? input)
        {
            string clean = StripInvalidXmlChars(input);
            if (clean.Length == 0)
            {
                return string.Empty;
            }

            char rawFirst = clean[0];
            if (rawFirst == '\t' || rawFirst == '\r' || rawFirst == '\n')
            {
                return CutToCell("'" + clean);
            }

            string trimmedStart = clean.TrimStart();
            if (trimmedStart.Length > 0)
            {
                char firstNonWs = trimmedStart[0];
                if (firstNonWs == '=' || firstNonWs == '+' || firstNonWs == '-' || firstNonWs == '@')
                {
                    return CutToCell("'" + clean);
                }
            }

            return CutToCell(clean);
        }

        /// <summary>Cuts at Excel's cell limit without splitting a surrogate pair, as the server does.</summary>
        private static string CutToCell(string text)
        {
            const int maxCellUtf16 = 32_767;
            return text.Length <= maxCellUtf16
                ? text
                : text.Substring(0, char.IsHighSurrogate(text[maxCellUtf16 - 1]) ? maxCellUtf16 - 1 : maxCellUtf16);
        }

        private static void WriteEntry(ZipArchive zip, string entryName, Action<XmlWriter> writerAction)
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            using Stream stream = entry.Open();
            var settings = new XmlWriterSettings
            {
                Encoding = Utf8NoBom,
                Indent = false,
                CloseOutput = false,
            };
            using XmlWriter writer = XmlWriter.Create(stream, settings);
            writerAction(writer);
            writer.Flush();
        }

        private static void WriteContentTypes(XmlWriter w)
        {
            w.WriteStartDocument(standalone: true);
            w.WriteStartElement("Types", NsContentTypes);

            WriteDefaultType(w, "rels", "application/vnd.openxmlformats-package.relationships+xml");
            WriteDefaultType(w, "xml", "application/xml");

            WriteOverrideType(w, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
            WriteOverrideType(w, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
            WriteOverrideType(w, "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
            WriteOverrideType(w, "/xl/worksheets/sheet2.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");

            w.WriteEndElement();
            w.WriteEndDocument();
        }

        private static void WriteDefaultType(XmlWriter w, string ext, string contentType)
        {
            w.WriteStartElement("Default", NsContentTypes);
            w.WriteAttributeString("Extension", ext);
            w.WriteAttributeString("ContentType", contentType);
            w.WriteEndElement();
        }

        private static void WriteOverrideType(XmlWriter w, string partName, string contentType)
        {
            w.WriteStartElement("Override", NsContentTypes);
            w.WriteAttributeString("PartName", partName);
            w.WriteAttributeString("ContentType", contentType);
            w.WriteEndElement();
        }

        private static void WriteRootRels(XmlWriter w)
        {
            w.WriteStartDocument(standalone: true);
            w.WriteStartElement("Relationships", NsPkgRel);
            w.WriteStartElement("Relationship", NsPkgRel);
            w.WriteAttributeString("Id", "rId1");
            w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
            w.WriteAttributeString("Target", "xl/workbook.xml");
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndDocument();
        }

        private static void WriteWorkbook(XmlWriter w)
        {
            w.WriteStartDocument(standalone: true);
            w.WriteStartElement("workbook", NsMain);
            w.WriteAttributeString("xmlns", "r", null, NsRel);

            w.WriteStartElement("sheets", NsMain);
            WriteSheetElement(w, "DuLieuLoc", "1", "rId1");
            WriteSheetElement(w, "ThongTinBoLoc", "2", "rId2");
            w.WriteEndElement();

            w.WriteEndElement();
            w.WriteEndDocument();
        }

        private static void WriteSheetElement(XmlWriter w, string name, string sheetId, string relId)
        {
            w.WriteStartElement("sheet", NsMain);
            w.WriteAttributeString("name", name);
            w.WriteAttributeString("sheetId", sheetId);
            w.WriteAttributeString("id", NsRel, relId);
            w.WriteEndElement();
        }

        private static void WriteWorkbookRels(XmlWriter w)
        {
            w.WriteStartDocument(standalone: true);
            w.WriteStartElement("Relationships", NsPkgRel);

            WriteWorkbookRel(w, "rId1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet", "worksheets/sheet1.xml");
            WriteWorkbookRel(w, "rId2", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet", "worksheets/sheet2.xml");
            WriteWorkbookRel(w, "rId3", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles", "styles.xml");

            w.WriteEndElement();
            w.WriteEndDocument();
        }

        private static void WriteWorkbookRel(XmlWriter w, string id, string type, string target)
        {
            w.WriteStartElement("Relationship", NsPkgRel);
            w.WriteAttributeString("Id", id);
            w.WriteAttributeString("Type", type);
            w.WriteAttributeString("Target", target);
            w.WriteEndElement();
        }

        private static void WriteStyles(XmlWriter w)
        {
            w.WriteStartDocument(standalone: true);
            w.WriteStartElement("styleSheet", NsMain);

            w.WriteStartElement("numFmts", NsMain);
            w.WriteAttributeString("count", "2");
            WriteNumFmt(w, "164", "0");
            WriteNumFmt(w, "165", "0.00");
            w.WriteEndElement();

            w.WriteStartElement("fonts", NsMain);
            w.WriteAttributeString("count", "2");
            WriteFont(w, bold: false);
            WriteFont(w, bold: true);
            w.WriteEndElement();

            // Excel requires at least the two default pattern fills ("none" and "gray125").
            w.WriteStartElement("fills", NsMain);
            w.WriteAttributeString("count", "2");
            WritePatternFill(w, "none");
            WritePatternFill(w, "gray125");
            w.WriteEndElement();

            w.WriteStartElement("borders", NsMain);
            w.WriteAttributeString("count", "1");
            w.WriteStartElement("border", NsMain);
            w.WriteElementString("left", NsMain, string.Empty);
            w.WriteElementString("right", NsMain, string.Empty);
            w.WriteElementString("top", NsMain, string.Empty);
            w.WriteElementString("bottom", NsMain, string.Empty);
            w.WriteElementString("diagonal", NsMain, string.Empty);
            w.WriteEndElement();
            w.WriteEndElement();

            w.WriteStartElement("cellStyleXfs", NsMain);
            w.WriteAttributeString("count", "1");
            WriteXf(w, numFmtId: "0", fontId: "0", applyNumberFormat: false, applyFont: false);
            w.WriteEndElement();

            // Style indices: 0 = default text, 1 = bold header, 2 = integer ("0"), 3 = decimal ("0.00").
            w.WriteStartElement("cellXfs", NsMain);
            w.WriteAttributeString("count", "4");
            WriteXf(w, numFmtId: "0", fontId: "0", applyNumberFormat: false, applyFont: false);
            WriteXf(w, numFmtId: "0", fontId: "1", applyNumberFormat: false, applyFont: true);
            WriteXf(w, numFmtId: "164", fontId: "0", applyNumberFormat: true, applyFont: false);
            WriteXf(w, numFmtId: "165", fontId: "0", applyNumberFormat: true, applyFont: false);
            w.WriteEndElement();

            w.WriteEndElement();
            w.WriteEndDocument();
        }

        private static void WriteNumFmt(XmlWriter w, string id, string code)
        {
            w.WriteStartElement("numFmt", NsMain);
            w.WriteAttributeString("numFmtId", id);
            w.WriteAttributeString("formatCode", code);
            w.WriteEndElement();
        }

        private static void WriteFont(XmlWriter w, bool bold)
        {
            w.WriteStartElement("font", NsMain);
            if (bold)
            {
                w.WriteElementString("b", NsMain, string.Empty);
            }
            w.WriteStartElement("sz", NsMain);
            w.WriteAttributeString("val", "11");
            w.WriteEndElement();
            w.WriteStartElement("name", NsMain);
            w.WriteAttributeString("val", "Calibri");
            w.WriteEndElement();
            w.WriteEndElement();
        }

        private static void WritePatternFill(XmlWriter w, string patternType)
        {
            w.WriteStartElement("fill", NsMain);
            w.WriteStartElement("patternFill", NsMain);
            w.WriteAttributeString("patternType", patternType);
            w.WriteEndElement();
            w.WriteEndElement();
        }

        private static void WriteXf(XmlWriter w, string numFmtId, string fontId, bool applyNumberFormat, bool applyFont)
        {
            w.WriteStartElement("xf", NsMain);
            w.WriteAttributeString("numFmtId", numFmtId);
            w.WriteAttributeString("fontId", fontId);
            w.WriteAttributeString("fillId", "0");
            w.WriteAttributeString("borderId", "0");
            w.WriteAttributeString("xfId", "0");
            if (applyNumberFormat)
            {
                w.WriteAttributeString("applyNumberFormat", "1");
            }
            if (applyFont)
            {
                w.WriteAttributeString("applyFont", "1");
            }
            w.WriteEndElement();
        }

        private static void WriteDataSheet(XmlWriter w, FilteredExportDocument doc)
        {
            w.WriteStartDocument(standalone: true);
            w.WriteStartElement("worksheet", NsMain);
            w.WriteStartElement("sheetData", NsMain);

            int rowIdx = 1;
            w.WriteStartElement("row", NsMain);
            w.WriteAttributeString("r", "1");
            for (int c = 0; c < doc.Columns.Count; c++)
            {
                WriteInlineStringCell(w, ToCellRef(c, rowIdx), SanitizeExcelText(doc.Columns[c].Header), styleIndex: "1");
            }
            w.WriteEndElement();

            foreach (IReadOnlyList<FilteredExportCell> row in doc.Rows)
            {
                rowIdx++;
                w.WriteStartElement("row", NsMain);
                w.WriteAttributeString("r", rowIdx.ToString(CultureInfo.InvariantCulture));
                int colCount = Math.Min(doc.Columns.Count, row.Count);
                for (int c = 0; c < colCount; c++)
                {
                    FilteredExportCell cell = row[c];
                    string cellRef = ToCellRef(c, rowIdx);
                    if (cell.IsNumeric)
                    {
                        if (cell.NumericValue.HasValue)
                        {
                            string styleIdx = cell.IsInteger ? "2" : "3";
                            WriteNumericCell(w, cellRef, cell.NumericValue.Value, styleIdx);
                        }
                    }
                    else
                    {
                        WriteInlineStringCell(w, cellRef, SanitizeExcelText(cell.TextValue), styleIndex: "0");
                    }
                }
                w.WriteEndElement();
            }

            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndDocument();
        }

        private static void WriteMetadataSheet(XmlWriter w, FilteredExportDocument doc)
        {
            w.WriteStartDocument(standalone: true);
            w.WriteStartElement("worksheet", NsMain);
            w.WriteStartElement("sheetData", NsMain);

            int rowIdx = 0;
            foreach (KeyValuePair<string, string> kv in doc.MetadataRows)
            {
                rowIdx++;
                w.WriteStartElement("row", NsMain);
                w.WriteAttributeString("r", rowIdx.ToString(CultureInfo.InvariantCulture));
                WriteInlineStringCell(w, ToCellRef(0, rowIdx), SanitizeExcelText(kv.Key), styleIndex: "1");
                WriteInlineStringCell(w, ToCellRef(1, rowIdx), SanitizeExcelText(kv.Value), styleIndex: "0");
                w.WriteEndElement();
            }

            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndDocument();
        }

        private static void WriteInlineStringCell(XmlWriter w, string cellRef, string value, string styleIndex)
        {
            w.WriteStartElement("c", NsMain);
            w.WriteAttributeString("r", cellRef);
            w.WriteAttributeString("s", styleIndex);
            w.WriteAttributeString("t", "inlineStr");
            w.WriteStartElement("is", NsMain);
            w.WriteStartElement("t", NsMain);
            w.WriteAttributeString("xml", "space", null, "preserve");
            w.WriteString(value);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
        }

        private static void WriteNumericCell(XmlWriter w, string cellRef, decimal value, string styleIndex)
        {
            w.WriteStartElement("c", NsMain);
            w.WriteAttributeString("r", cellRef);
            w.WriteAttributeString("s", styleIndex);
            w.WriteAttributeString("t", "n");
            w.WriteElementString("v", NsMain, value.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }

        private static string ToCellRef(int zeroBasedCol, int oneBasedRow)
        {
            int col = zeroBasedCol + 1;
            var letters = new StringBuilder(4);
            while (col > 0)
            {
                int rem = (col - 1) % 26;
                letters.Insert(0, (char)('A' + rem));
                col = (col - 1) / 26;
            }
            return letters.ToString() + oneBasedRow.ToString(CultureInfo.InvariantCulture);
        }
    }
}
