using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Resources;
using System.Text.Json;

namespace PrintWork.Desktop.Services
{
    /// <summary>Builds the synchronous /local/i18n.js ES module from the neutral Strings.resx, read once at startup.</summary>
    internal static class LocalizationJsBuilder
    {
        public static string Build() =>
            Build(new ResourceManager("PrintWork.Desktop.Resources.Strings", typeof(LocalizationJsBuilder).Assembly));

        public static string Build(ResourceManager resources)
        {
            var entries = new SortedDictionary<string, string>(System.StringComparer.Ordinal);
            ResourceSet? set = resources.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: true);
            if (set is not null)
            {
                foreach (DictionaryEntry entry in set)
                {
                    if (entry.Key is string key && entry.Value is string value)
                    {
                        entries[key] = value;
                    }
                }
            }
            // The default encoder escapes non-ASCII and HTML-sensitive characters, so the module is plain ASCII.
            return "export const I18N = " + JsonSerializer.Serialize(entries) + ";\n";
        }
    }
}
