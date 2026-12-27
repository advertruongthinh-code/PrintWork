using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class ClientXlsxExporterTests
    {
        private static readonly XNamespace NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        [Fact]
        public void FormatExpectedDelivery12h_Null_ReturnsEmptyString()
        {
            Assert.Equal(string.Empty, ClientXlsxExporter.FormatExpectedDelivery12h(null));
        }

        [Fact]
        public void FormatExpectedDelivery12h_RollsOverToNextDayInUtcPlus7_AndUsesAm()
        {
            long epoch = new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            Assert.Equal("02/12/2026 12:30 AM", ClientXlsxExporter.FormatExpectedDelivery12h(epoch));
        }

        [Fact]
        public void FormatExpectedDelivery12h_UsesPmForAfternoonAndPadsHour()
        {
            long epoch = new DateTimeOffset(2026, 12, 1, 6, 5, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            Assert.Equal("01/12/2026 01:05 PM", ClientXlsxExporter.FormatExpectedDelivery12h(epoch));
        }

        [Fact]
        public void ResolveContextualRows_PrefersSelectedRows_WhenAnySelected()
        {
            string[] filtered = { "a", "b", "c" };
            string[] selected = { "b" };
            Assert.Equal(selected, ClientXlsxExporter.ResolveContextualRows(selected, filtered));
        }

        [Fact]
        public void ResolveContextualRows_FallsBackToFilteredRows_WhenNothingSelected()
        {
            string[] filtered = { "a", "b", "c" };
            Assert.Equal(filtered, ClientXlsxExporter.ResolveContextualRows(Array.Empty<string>(), filtered));
            Assert.Equal(filtered, ClientXlsxExporter.ResolveContextualRows(null, filtered));
        }

        [Fact]
        public void Export_WritesExpectedDeliveryColumnHeader()
        {
            var doc = new FilteredExportDocument
            {
                Columns = new[] { new FilteredExportColumn("Giao d\u1ef1 ki\u1ebfn (12h)") },
                Rows = new IReadOnlyList<FilteredExportCell>[]
                {
                    new[] { FilteredExportCell.Text(ClientXlsxExporter.FormatExpectedDelivery12h(
                        new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds())) },
                },
            };

            byte[] bytes = ClientXlsxExporter.BuildXlsxBytes(doc);
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
            string sheet = reader.ReadToEnd();
            Assert.Contains("Giao d\u1ef1 ki\u1ebfn (12h)", sheet);
            Assert.Contains("02/12/2026 12:30 AM", sheet);
        }

        [Fact]
        public void Export_Creates_TwoSheets_MandatoryStyles_And_TypedNumericAndNullCells()
        {
            string outPath = Path.Combine(Path.GetTempPath(), $"printwork_xlsx_{Guid.NewGuid():N}.xlsx");
            try
            {
                var doc = new FilteredExportDocument
                {
                    Columns = new[]
                    {
                        new FilteredExportColumn("M\u00e3 l\u1ec7nh"),
                        new FilteredExportColumn("Kh\u00e1ch h\u00e0ng"),
                        new FilteredExportColumn("S\u1ed1 l\u01b0\u1ee3ng", isNumeric: true),
                        new FilteredExportColumn("Di\u1ec7n t\u00edch (m2)", isNumeric: true),
                    },
                    Rows = new IReadOnlyList<FilteredExportCell>[]
                    {
                        new[]
                        {
                            FilteredExportCell.Text("PW-2026-000001"),
                            FilteredExportCell.Text("  =SUM(A1)"),
                            FilteredExportCell.Number(3, isInteger: true),
                            FilteredExportCell.Number(4.5678m),
                        },
                        new[]
                        {
                            FilteredExportCell.Text("PW-2026-000002"),
                            FilteredExportCell.Text("Cty A\x0000B\x000BC\x001F"),
                            FilteredExportCell.Number(null, isInteger: true),
                            FilteredExportCell.Number(null),
                        },
                    },
                    MetadataRows = new[]
                    {
                        new KeyValuePair<string, string>("B\u1ea3ng ngu\u1ed3n", "OfficeOrdersGrid"),
                        new KeyValuePair<string, string>("Ph\u1ea1m vi d\u00f2ng", "2 / 250 d\u00f2ng \u0111\u00e3 t\u1ea3i (HasMoreOrders=true)"),
                    },
                };

                ClientXlsxExporter.Export(doc, outPath);
                Assert.True(File.Exists(outPath));

                using var fs = new FileStream(outPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

                XDocument workbook = LoadXml(zip, "xl/workbook.xml");
                string[] sheetNames = workbook.Descendants(NsMain + "sheet")
                    .Select(s => s.Attribute("name")?.Value ?? string.Empty)
                    .ToArray();
                Assert.Equal(new[] { "DuLieuLoc", "ThongTinBoLoc" }, sheetNames);

                XDocument styles = LoadXml(zip, "xl/styles.xml");
                string[] fillPatterns = styles.Descendants(NsMain + "patternFill")
                    .Select(p => p.Attribute("patternType")?.Value ?? string.Empty)
                    .ToArray();
                Assert.Contains("none", fillPatterns);
                Assert.Contains("gray125", fillPatterns);

                XDocument sheet1 = LoadXml(zip, "xl/worksheets/sheet1.xml");
                List<XElement> rows = sheet1.Descendants(NsMain + "row").ToList();
                Assert.Equal(3, rows.Count);

                List<XElement> row2Cells = rows[1].Elements(NsMain + "c").ToList();
                Assert.Equal("B2", row2Cells[1].Attribute("r")?.Value);
                Assert.Equal("'  =SUM(A1)", row2Cells[1].Descendants(NsMain + "t").First().Value);
                Assert.Equal("n", row2Cells[2].Attribute("t")?.Value);
                Assert.Equal("3", row2Cells[2].Element(NsMain + "v")?.Value);
                Assert.Equal("n", row2Cells[3].Attribute("t")?.Value);
                Assert.Equal("4.5678", row2Cells[3].Element(NsMain + "v")?.Value);

                // Row 3 has null numeric cells: must omit numeric cells (no empty t="n" cells).
                List<XElement> row3Cells = rows[2].Elements(NsMain + "c").ToList();
                Assert.Equal(2, row3Cells.Count);
                Assert.DoesNotContain(row3Cells, c => string.Equals(c.Attribute("t")?.Value, "n", StringComparison.Ordinal));
                Assert.Equal("Cty ABC", row3Cells[1].Descendants(NsMain + "t").First().Value);

                XDocument sheet2 = LoadXml(zip, "xl/worksheets/sheet2.xml");
                string metaJoined = string.Join(" | ", sheet2.Descendants(NsMain + "t").Select(t => t.Value));
                Assert.Contains("OfficeOrdersGrid", metaJoined);
                Assert.Contains("HasMoreOrders=true", metaJoined);
            }
            finally
            {
                if (File.Exists(outPath))
                {
                    File.Delete(outPath);
                }
            }
        }

        [Fact]
        public void Export_WithZeroDataRows_StillProducesValidWorkbookWithHeaders()
        {
            var doc = new FilteredExportDocument
            {
                Columns = new[] { new FilteredExportColumn("Col1"), new FilteredExportColumn("Col2", isNumeric: true) },
                Rows = Array.Empty<IReadOnlyList<FilteredExportCell>>(),
                MetadataRows = new[] { new KeyValuePair<string, string>("Count", "0") },
            };

            byte[] bytes = ClientXlsxExporter.BuildXlsxBytes(doc);
            using var ms = new MemoryStream(bytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

            XDocument sheet1 = LoadXml(zip, "xl/worksheets/sheet1.xml");
            List<XElement> rows = sheet1.Descendants(NsMain + "row").ToList();
            Assert.Single(rows);
            Assert.Equal("1", rows[0].Attribute("r")?.Value);
        }

        [Theory]
        [InlineData("=SUM(A1)", "'=SUM(A1)")]
        [InlineData("  =SUM(A1)", "'  =SUM(A1)")]
        [InlineData("+cmd", "'+cmd")]
        [InlineData("-1+2", "'-1+2")]
        [InlineData("@SUM", "'@SUM")]
        [InlineData("\t=1", "'\t=1")]
        [InlineData("\r=1", "'\r=1")]
        [InlineData("\n=1", "'\n=1")]
        [InlineData("Normal Text", "Normal Text")]
        public void SanitizeExcelText_Neutralizes_FormulaPrefixes_And_LeadingWhitespace(string input, string expected)
        {
            Assert.Equal(expected, ClientXlsxExporter.SanitizeExcelText(input));
        }

        [Fact]
        public void SanitizeExcelText_Cuts_At_The_Cell_Limit_Like_The_Server()
        {
            const int max = 32_767;
            string full = new('n', max);
            Assert.Equal(full, ClientXlsxExporter.SanitizeExcelText(full));
            Assert.Equal(full, ClientXlsxExporter.SanitizeExcelText(full + "n"));

            // The added quote counts, after leading whitespace and after a control character too.
            Assert.Equal("'=" + new string('a', max - 2), ClientXlsxExporter.SanitizeExcelText("=" + new string('a', max)));
            Assert.Equal("'\t" + new string('a', max - 2), ClientXlsxExporter.SanitizeExcelText("\t" + new string('a', max)));

            // An emoji takes two units: it stays when both fit and goes whole when only one does.
            string fits = new string('n', max - 2) + "\U0001F600";
            Assert.Equal(fits, ClientXlsxExporter.SanitizeExcelText(fits + "n"));
            Assert.Equal(new string('n', max - 1), ClientXlsxExporter.SanitizeExcelText(new string('n', max - 1) + "\U0001F600"));
        }

        [Fact]
        public void Export_WhenDestinationIsLocked_PreservesExistingFileAndCleansUpTempFile()
        {
            using var tmp = new TempDirScope();
            string outputPath = Path.Combine(tmp.Path, "locked.xlsx");
            File.WriteAllText(outputPath, "keep-existing");

            var doc = new FilteredExportDocument
            {
                Columns = new[] { new FilteredExportColumn("Col1") },
                Rows = new IReadOnlyList<FilteredExportCell>[] { new[] { FilteredExportCell.Text("v1") } },
            };

            using (new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Throws<IOException>(() => ClientXlsxExporter.Export(doc, outputPath));
            }

            Assert.Equal("keep-existing", File.ReadAllText(outputPath));
            Assert.Empty(Directory.GetFiles(tmp.Path, "*.tmp.*"));
        }

        private static XDocument LoadXml(ZipArchive zip, string entryName)
        {
            ZipArchiveEntry? entry = zip.GetEntry(entryName);
            Assert.NotNull(entry);
            using Stream stream = entry!.Open();
            return XDocument.Load(stream);
        }
    }
}
