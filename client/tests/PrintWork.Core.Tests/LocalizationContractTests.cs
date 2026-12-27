using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PrintWork.Core.Contracts;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class LocalizationContractTests
    {
        private static string FindDesktopProjectDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "src", "PrintWork.Desktop");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                string nested = Path.Combine(dir.FullName, "client", "src", "PrintWork.Desktop");
                if (Directory.Exists(nested))
                {
                    return nested;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate PrintWork.Desktop directory.");
        }

        private static Dictionary<string, string> LoadStringsResx(string desktopDir)
        {
            string resxPath = Path.Combine(desktopDir, "Resources", "Strings.resx");
            Assert.True(File.Exists(resxPath), $"Missing Strings.resx at {resxPath}");

            XDocument doc = XDocument.Load(resxPath);
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (XElement dataEl in doc.Descendants("data"))
            {
                string? name = dataEl.Attribute("name")?.Value;
                string? val = dataEl.Element("value")?.Value;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    map[name!] = val ?? string.Empty;
                }
            }
            return map;
        }

        [Fact]
        public void All_LocalizationKeys_Have_NonEmpty_Entries_In_StringsResx()
        {
            string desktopDir = FindDesktopProjectDir();
            Dictionary<string, string> resx = LoadStringsResx(desktopDir);

            foreach (string key in LocalizationKeys.GetAllKeys())
            {
                Assert.True(resx.ContainsKey(key), $"Missing key in Strings.resx: {key}");
                Assert.False(string.IsNullOrWhiteSpace(resx[key]), $"Empty translation in Strings.resx for key: {key}");
            }
        }

        [Fact]
        public void All_Closed_Server_Codes_Have_Translations()
        {
            string desktopDir = FindDesktopProjectDir();
            Dictionary<string, string> resx = LoadStringsResx(desktopDir);

            Assert.Equal(39, ServerCodes.ErrorCodes.Count);
            Assert.Equal(11, ServerCodes.EventTypes.Count);
            Assert.Equal(5, ServerCodes.DropzoneFileStates.Count);
            Assert.Equal(5, ServerCodes.AlertKinds.Count);
            foreach (string err in ServerCodes.ErrorCodes)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.ErrorKey(err)), $"Missing error translation: {err}");
            }
            foreach (string role in ServerCodes.RoleCodes)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.RoleKey(role)), $"Missing role translation: {role}");
            }
            foreach (string nas in ServerCodes.NasStates)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.NasStateKey(nas)), $"Missing nas_state translation: {nas}");
            }
            foreach (string reason in ServerCodes.ReasonCodes)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.ReasonKey(reason)), $"Missing reason translation: {reason}");
            }
            foreach (string status in ServerCodes.OrderStatuses)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.OrderStatusKey(status)), $"Missing status translation: {status}");
            }
            foreach (string ev in ServerCodes.EventTypes)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.EventTypeKey(ev)), $"Missing event translation: {ev}");
            }
            foreach (string dz in ServerCodes.DropzoneFileStates)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.DropzoneStateKey(dz)), $"Missing dropzone state translation: {dz}");
            }
            foreach (string alert in ServerCodes.AlertKinds)
            {
                Assert.True(resx.ContainsKey(LocalizationKeys.AlertKindKey(alert)), $"Missing alert translation: {alert}");
            }
        }

        [Fact]
        public void All_Xaml_Loc_Keys_Exist_In_StringsResx()
        {
            string desktopDir = FindDesktopProjectDir();
            Dictionary<string, string> resx = LoadStringsResx(desktopDir);

            var locRegex = new Regex(@"\{res:Loc\s+Key=([A-Za-z0-9_]+)\}", RegexOptions.CultureInvariant);
            string[] xamlFiles = Directory.GetFiles(desktopDir, "*.xaml", SearchOption.AllDirectories);
            Assert.NotEmpty(xamlFiles);

            foreach (string file in xamlFiles)
            {
                string content = File.ReadAllText(file);
                foreach (Match match in locRegex.Matches(content))
                {
                    string key = match.Groups[1].Value;
                    Assert.True(
                        resx.ContainsKey(key) && !string.IsNullOrWhiteSpace(resx[key]),
                        $"XAML '{Path.GetFileName(file)}' references missing Strings.resx key '{key}'.");
                }
            }
        }

        [Fact]
        public void StringsResx_Has_No_Orphan_Keys_Outside_Contracts_And_Xaml()
        {
            string desktopDir = FindDesktopProjectDir();
            Dictionary<string, string> resx = LoadStringsResx(desktopDir);

            Assert.DoesNotContain("Btn_CreateOrder", resx.Keys);
            Assert.DoesNotContain("Admin_AccessDenied", resx.Keys);
            Assert.DoesNotContain("Dialog_ManualOrderTitle", resx.Keys);
            Assert.DoesNotContain("Btn_NewManualOrder", resx.Keys);
            foreach (string removedWave2Key in new[]
            {
                "Filter_Advanced", "Filter_AdvancedTitle", "Filter_AddOrRow", "Filter_RemoveOrRow",
                "Filter_LogicAnd", "Filter_LogicOr", "Filter_LogicNot", "AdminSubTab_Compat",
                "CrossStats_AnalyzePostProcess", "CrossStats_RetryFailed", "CrossStats_Stage2Progress",
                "CrossStats_LabelIncompletePostProcess", "CrossStats_Cancel",
            })
            {
                Assert.DoesNotContain(removedWave2Key, resx.Keys);
            }

            var validKeys = new HashSet<string>(LocalizationKeys.GetAllKeys(), StringComparer.Ordinal);
            var locRegex = new Regex(@"\{res:Loc\s+Key=([A-Za-z0-9_]+)\}", RegexOptions.CultureInvariant);
            foreach (string file in Directory.GetFiles(desktopDir, "*.xaml", SearchOption.AllDirectories))
            {
                string content = File.ReadAllText(file);
                foreach (Match match in locRegex.Matches(content))
                {
                    validKeys.Add(match.Groups[1].Value);
                }
            }

            foreach (string resxKey in resx.Keys)
            {
                Assert.True(validKeys.Contains(resxKey), $"Orphan key in Strings.resx not referenced by LocalizationKeys or XAML: {resxKey}");
            }
        }

        [Fact]
        public void Excel_Export_Labels_Build_From_StringsResx()
        {
            string desktopDir = FindDesktopProjectDir();
            Dictionary<string, string> resx = LoadStringsResx(desktopDir);
            var provider = new DictionaryLocProvider(resx);

            ExportLabels labels = LocalizationKeys.BuildExportLabels(provider);
            Assert.Equal(resx[LocalizationKeys.ExcelSheetSummary], labels.SheetSummary);
            Assert.Equal(resx[LocalizationKeys.ExcelSheetDetails], labels.SheetDetails);
            Assert.Equal(resx[LocalizationKeys.ExcelColNotes], labels.ColNotes);
            Assert.Equal(resx[LocalizationKeys.ColPostProcesses], labels.ColPostProcesses);
            Assert.Equal(resx[LocalizationKeys.ColExpectedDelivery], labels.ColExpectedDelivery);
            // The server has an English name for every label the client leaves out.
            Assert.All(typeof(ExportLabels).GetProperties(), p => Assert.Contains((string)p.GetValue(labels), resx.Values));
            Assert.False(string.Equals(labels.SheetSummary, "Summary", StringComparison.Ordinal));
        }

        [Fact]
        public void FormatVietnamTime_Uses_12h_AmPm()
        {
            long amEpochMs = new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            long pmEpochMs = new DateTimeOffset(2026, 12, 2, 7, 15, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

            Assert.Equal("-", LocalizationKeys.FormatVietnamTime(null));
            Assert.Equal("02/12/2026 12:30 AM", LocalizationKeys.FormatVietnamTime(amEpochMs));
            Assert.Equal("02/12/2026 02:15 PM", LocalizationKeys.FormatVietnamTime(pmEpochMs));
        }

        private sealed class DictionaryLocProvider : ILocalizationProvider
        {
            private readonly IReadOnlyDictionary<string, string> _map;

            public DictionaryLocProvider(IReadOnlyDictionary<string, string> map) => _map = map;
            public string Get(string key) => _map[key];
            public string Format(string key, params object[] args) => string.Format(CultureInfo.InvariantCulture, _map[key], args);
        }
    }
}
