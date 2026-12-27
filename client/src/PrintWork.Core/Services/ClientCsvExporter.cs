using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PrintWork.Core.Services
{
    public static class ClientCsvExporter
    {
        public static void Export(FilteredExportDocument document, string outputPath)
        {
            string temporaryPath = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temporaryPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
                {
                    writer.NewLine = "\r\n";
                    writer.WriteLine(string.Join(",", document.Columns.Select(column => QuoteText(column.Header))));
                    foreach (var row in document.Rows)
                    {
                        writer.WriteLine(string.Join(",", row.Select(cell => cell.IsNumeric
                            ? cell.NumericValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty
                            : QuoteText(cell.TextValue ?? string.Empty))));
                    }
                }

                if (File.Exists(outputPath))
                {
                    File.Replace(temporaryPath, outputPath, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(temporaryPath, outputPath);
                }
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        private static string QuoteText(string value)
        {
            // Quoting protects the field boundary, and the apostrophe keeps spreadsheet formulas inert.
            string trimmed = value.TrimStart();
            if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@')
            {
                value = "'" + value;
            }
            // Excel set to split columns at ; or a tab starts a new cell inside this field.
            value = Regex.Replace(value, "([;\\t\\r\\n][\\s\"]*)(?=[=+\\-@])", "$1'");

            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
