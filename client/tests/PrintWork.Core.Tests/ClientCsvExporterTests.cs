using System;
using System.IO;
using System.Linq;
using System.Text;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class ClientCsvExporterTests
    {
        [Fact]
        public void ExportWritesUtf8BomAndEscapesSpreadsheetText()
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".csv");
            var document = new FilteredExportDocument
            {
                Columns = new[] { new FilteredExportColumn("Kh\u00e1ch h\u00e0ng"), new FilteredExportColumn("Value", isNumeric: true) },
                Rows = new[]
                {
                    new[] { FilteredExportCell.Text("A,\"B\"\r\nC"), FilteredExportCell.Number(-2.5m) },
                    new[] { FilteredExportCell.Text("  =1+1"), FilteredExportCell.Number(null) },
                },
            };

            try
            {
                File.WriteAllText(path, "previous export");
                ClientCsvExporter.Export(document, path);

                byte[] data = File.ReadAllBytes(path);
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, data.Take(3).ToArray());
                Assert.Equal(
                    "\"Kh\u00e1ch h\u00e0ng\",\"Value\"\r\n\"A,\"\"B\"\"\r\nC\",-2.5\r\n\"'  =1+1\",\r\n",
                    Encoding.UTF8.GetString(data, 3, data.Length - 3));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData("abc;=1+1;x", "abc;'=1+1;x")]
        [InlineData("a;+1;-2;@x", "a;'+1;'-2;'@x")]
        [InlineData("a\t=1", "a\t'=1")]
        [InlineData("a\r\n=1\n-2", "a\r\n'=1\n'-2")]
        [InlineData("a; =1", "a; '=1")]
        [InlineData("a;\"=1+1", "a;\"'=1+1")]
        [InlineData("=1;=2", "'=1;'=2")]
        [InlineData("A-B", "A-B")]
        [InlineData("3+1", "3+1")]
        [InlineData("a, -5 = b@c", "a, -5 = b@c")]
        [InlineData("a; b-c\n3+1", "a; b-c\n3+1")]
        public void ExportKeepsFormulasInertAfterAnotherSeparator(string value, string expected)
        {
            using var tmp = new TempDirScope();
            string path = Path.Combine(tmp.Path, "out.csv");
            ClientCsvExporter.Export(new FilteredExportDocument
            {
                Columns = new[] { new FilteredExportColumn("H") },
                Rows = new[] { new[] { FilteredExportCell.Text(value) } },
            }, path);
            Assert.Equal("\"H\"\r\n\"" + expected.Replace("\"", "\"\"") + "\"\r\n", File.ReadAllText(path));
        }
    }
}
