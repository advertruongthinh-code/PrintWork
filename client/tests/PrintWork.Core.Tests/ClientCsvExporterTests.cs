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
    }
}
