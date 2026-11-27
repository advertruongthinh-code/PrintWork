using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class ThemePolicyTests
    {
        private static string FindDesktopDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, "src", "PrintWork.Desktop");
                if (Directory.Exists(direct))
                {
                    return direct;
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

        private static Dictionary<string, string> ParseThemeColors(string xamlPath)
        {
            XDocument doc = XDocument.Load(xamlPath);
            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
            XNamespace presNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (XElement colorEl in doc.Descendants(presNs + "Color"))
            {
                string? key = colorEl.Attribute(xNs + "Key")?.Value;
                if (!string.IsNullOrWhiteSpace(key))
                {
                    map[key!] = colorEl.Value.Trim();
                }
            }
            foreach (XElement brushEl in doc.Descendants(presNs + "SolidColorBrush"))
            {
                string? key = brushEl.Attribute(xNs + "Key")?.Value;
                string? hex = brushEl.Attribute("Color")?.Value;
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(hex) && hex!.StartsWith("#", StringComparison.Ordinal))
                {
                    map[key!] = hex.Trim();
                }
            }
            return map;
        }

        private static double RelativeLuminance(string hex)
        {
            string clean = hex.Trim().TrimStart('#');
            if (clean.Length == 8)
            {
                clean = clean.Substring(2);
            }
            double r = SrgbChannel(int.Parse(clean.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
            double g = SrgbChannel(int.Parse(clean.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
            double b = SrgbChannel(int.Parse(clean.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
            return (0.2126 * r) + (0.7152 * g) + (0.0722 * b);
        }

        private static double SrgbChannel(double c)
        {
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        private static double ContrastRatio(string hexFg, string hexBg)
        {
            double l1 = RelativeLuminance(hexFg);
            double l2 = RelativeLuminance(hexBg);
            double lighter = Math.Max(l1, l2);
            double darker = Math.Min(l1, l2);
            return (lighter + 0.05) / (darker + 0.05);
        }

        [Fact]
        public void ComboBoxItems_Keep_Their_Alignment_When_Detached_From_The_List()
        {
            var styles = XDocument.Load(Path.Combine(FindDesktopDir(), "Themes", "BaseStyles.xaml"));
            XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XElement style = Assert.Single(styles.Root!.Elements(wpf + "Style"),
                element => (string?)element.Attribute("TargetType") == "ComboBoxItem");
            foreach (var alignment in new[] { ("HorizontalContentAlignment", "Left"), ("VerticalContentAlignment", "Center") })
            {
                XElement setter = Assert.Single(style.Elements(wpf + "Setter"),
                    element => (string?)element.Attribute("Property") == alignment.Item1);
                Assert.Equal(alignment.Item2, (string?)setter.Attribute("Value"));
            }
        }

        [Fact]
        public void Windows7_Disables_Auto_Theme_And_Coerces_To_Light()
        {
            var win7 = new Version(6, 1, 7601);
            Assert.False(ThemePolicy.IsAutoThemeSupported(win7));
            Assert.Equal(ThemeMode.Light, ThemePolicy.NormalizeThemeMode(ThemeMode.Auto, win7));
            Assert.Equal(ThemeMode.Light, ThemePolicy.NormalizeThemeMode(ThemeMode.Light, win7));
            Assert.Equal(ThemeMode.Dark, ThemePolicy.NormalizeThemeMode(ThemeMode.Dark, win7));
        }

        [Fact]
        public void Windows10_And_Windows11_Allow_Auto_Theme()
        {
            var win10 = new Version(10, 0, 19045);
            var win11 = new Version(10, 0, 22631);
            Assert.True(ThemePolicy.IsAutoThemeSupported(win10));
            Assert.True(ThemePolicy.IsAutoThemeSupported(win11));
            Assert.Equal(ThemeMode.Auto, ThemePolicy.NormalizeThemeMode(ThemeMode.Auto, win10));
            Assert.Equal(ThemeMode.Auto, ThemePolicy.NormalizeThemeMode(ThemeMode.Auto, win11));
        }

        [Fact]
        public void Persisted_Auto_Preference_Loads_As_Light_On_Windows7()
        {
            using var tmp = new TempDirScope();
            var win10Store = new LocalConfigStore(tmp.Path, new Version(10, 0, 19045));
            win10Store.SaveUiPreferences(new UiPreferences { ThemeMode = ThemeMode.Auto });

            var win7Store = new LocalConfigStore(tmp.Path, new Version(6, 1, 7601));
            UiPreferences loaded = win7Store.LoadUiPreferences();
            Assert.Equal(ThemeMode.Light, loaded.ThemeMode);
        }

        [Fact]
        public void Light_Theme_Contains_All_Nine_Locked_Cool_Palette_Colors()
        {
            string lightXamlPath = Path.Combine(FindDesktopDir(), "Themes", "Light.xaml");
            string xaml = File.ReadAllText(lightXamlPath);
            foreach (string hex in new[] { "#F8F8F8", "#FFFFFF", "#F3F3F3", "#8A8A8A", "#1F1F1F", "#595959", "#005FB8", "#C72E2E", "#107C41" })
            {
                Assert.Contains(hex, xaml, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Theory]
        [InlineData("Light.xaml")]
        [InlineData("Dark.xaml")]
        public void Theme_Palettes_Meet_Wcag_UI_Contrast_On_Borders_And_Splitters(string themeFile)
        {
            string path = Path.Combine(FindDesktopDir(), "Themes", themeFile);
            Dictionary<string, string> colors = ParseThemeColors(path);

            Assert.True(ContrastRatio(colors["RuleBorder"], colors["PaperBg"]) >= 3.0);
            Assert.True(ContrastRatio(colors["RuleBorder"], colors["ReceiptSurface"]) >= 3.0);
            Assert.True(ContrastRatio(colors["StampAccent"], colors["PaperBg"]) >= 3.0);
            Assert.True(ContrastRatio(colors["StampAccent"], colors["ReceiptSurface"]) >= 3.0);
        }

        [Fact]
        public void UiPreferences_Clamps_Splitter_Dimensions_And_Handles_NaN()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path, new Version(10, 0, 19045));
            store.SaveUiPreferences(new UiPreferences
            {
                AdminPrintersPanelWidth = double.NaN,
                ReportsSnapshotsRowHeight = 9999.0,
            });

            UiPreferences loaded = store.LoadUiPreferences();
            Assert.Equal(340.0, loaded.AdminPrintersPanelWidth);
            Assert.Equal(420.0, loaded.ReportsSnapshotsRowHeight);
        }

        [Theory]
        [InlineData("Light.xaml")]
        [InlineData("Dark.xaml")]
        public void Theme_Palettes_Meet_Wcag_AA_Contrast_On_All_Semantic_Pairs(string themeFile)
        {
            string path = Path.Combine(FindDesktopDir(), "Themes", themeFile);
            Dictionary<string, string> colors = ParseThemeColors(path);

            Assert.True(ContrastRatio(colors["InkPrimary"], colors["PaperBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["ReceiptSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["StubSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["AlertRowBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["HoverSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["SelectedRowBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["KpiSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["DropzoneBg"]) >= 4.5);

            Assert.True(ContrastRatio(colors["InkMuted"], colors["PaperBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["ReceiptSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["StubSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["KpiSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["DropzoneBg"]) >= 4.5);

            Assert.True(ContrastRatio(colors["InverseInkBrush"], colors["StampAccent"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InverseInkBrush"], colors["StampOk"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InverseInkBrush"], colors["StampAlert"]) >= 4.5);

            Assert.True(ContrastRatio(colors["StampAccent"], colors["ReceiptSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StampAlert"], colors["ReceiptSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StampOk"], colors["ReceiptSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StampWarn"], colors["ReceiptSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StampWarn"], colors["PaperBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InverseInkBrush"], colors["StampWarn"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["ActivityBarBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["ActivityBarBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StampAccent"], colors["ActivityBarBg"]) >= 4.5);

            Assert.True(ContrastRatio(colors["ChipDraftFg"], colors["ChipDraftBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["ChipPendingFg"], colors["ChipPendingBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["ChipSyncingFg"], colors["ChipSyncingBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["ChipDoneFg"], colors["ChipDoneBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["ChipCancelFg"], colors["ChipCancelBg"]) >= 4.5);

            Assert.True(ContrastRatio(colors["InkPrimary"], colors["NewRecordRowBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["NewRecordRowBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["TableZebraRowBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["TableZebraRowBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["FilterActiveFg"], colors["FilterActiveBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["HiddenAlertBannerFg"], colors["HiddenAlertBannerBg"]) >= 4.5);
        }

        [Fact]
        public void UiPreferences_Clamps_FrozenColumnCount_And_Defaults_Workshop_Cards()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            UiPreferences defaults = store.LoadUiPreferences();
            Assert.Equal(WorkshopViewMode.Cards, defaults.WorkshopViewMode);
            Assert.Equal(RowAlternationMode.Zebra, defaults.RowAlternationMode);
            Assert.Equal(2, defaults.FrozenColumnCount);
            Assert.True(defaults.ShowHorizontalGridLines);
            Assert.False(defaults.ShowVerticalGridLines);

            defaults.FrozenColumnCount = 9;
            defaults.WorkshopViewMode = WorkshopViewMode.Table;
            defaults.RowAlternationMode = RowAlternationMode.None;
            store.SaveUiPreferences(defaults);

            UiPreferences reloaded = store.LoadUiPreferences();
            Assert.Equal(3, reloaded.FrozenColumnCount);
            Assert.Equal(WorkshopViewMode.Table, reloaded.WorkshopViewMode);
            Assert.Equal(RowAlternationMode.None, reloaded.RowAlternationMode);

            reloaded.FrozenColumnCount = -2;
            store.SaveUiPreferences(reloaded);
            Assert.Equal(0, store.LoadUiPreferences().FrozenColumnCount);
        }

        [Fact]
        public void Xaml_Static_Contracts_Enforce_WindowStyle_ButtonTemplates_And_ZeroTouch_Login()
        {
            string desktopDir = FindDesktopDir();
            string baseStyles = File.ReadAllText(Path.Combine(desktopDir, "Themes", "BaseStyles.xaml"));
            Assert.Contains("x:Key=\"PrintWorkWindowStyle\"", baseStyles, StringComparison.Ordinal);
            Assert.DoesNotContain("<Style TargetType=\"TextBlock\">", baseStyles, StringComparison.Ordinal);
            Assert.Contains("<ControlTemplate TargetType=\"Button\">", baseStyles, StringComparison.Ordinal);
            Assert.Contains("<ControlTemplate TargetType=\"TabItem\">", baseStyles, StringComparison.Ordinal);
            Assert.Contains("<ControlTemplate TargetType=\"ComboBox\">", baseStyles, StringComparison.Ordinal);
            Assert.Contains("<ControlTemplate TargetType=\"DatePicker\">", baseStyles, StringComparison.Ordinal);
            Assert.Contains("<ControlTemplate TargetType=\"CalendarItem\">", baseStyles, StringComparison.Ordinal);
            Assert.Contains("x:Key=\"ThemePillRadioButton\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("<Setter Property=\"ShowsPreview\" Value=\"False\" />", baseStyles, StringComparison.Ordinal);

            string viewsDir = Path.Combine(desktopDir, "Views");
            string[] expectedWindows =
            {
                "Views/LoginWindow.xaml",
                "Views/OfficeShellWindow.xaml",
                "Views/WorkshopShellWindow.xaml",
                "Views/SettingsDialog.xaml",
                "Views/UpdateGateWindow.xaml",
                "Views/CatalogItemEditDialog.xaml",
                "Views/ReasonDialog.xaml",
                "Views/ReplaceFileDialog.xaml",
                "Views/ChangePrinterDialog.xaml",
            };
            foreach (string winFile in expectedWindows)
            {
                string xaml = File.ReadAllText(Path.Combine(desktopDir, winFile));
                Assert.Contains("Style=\"{StaticResource PrintWorkWindowStyle}\"", xaml, StringComparison.Ordinal);
            }

            string desktopCsproj = File.ReadAllText(Path.Combine(desktopDir, "PrintWork.Desktop.csproj"));
            Assert.DoesNotContain("DataGridExtensions", desktopCsproj, StringComparison.OrdinalIgnoreCase);

            string loginXaml = File.ReadAllText(Path.Combine(viewsDir, "LoginWindow.xaml"));
            string settingsXaml = File.ReadAllText(Path.Combine(viewsDir, "SettingsDialog.xaml"));
            string gateXaml = File.ReadAllText(Path.Combine(viewsDir, "UpdateGateWindow.xaml"));
            Assert.DoesNotContain("DeviceKey", loginXaml, StringComparison.Ordinal);
            Assert.DoesNotContain("DeviceId", loginXaml, StringComparison.Ordinal);
            Assert.DoesNotContain("DeviceKey", settingsXaml, StringComparison.Ordinal);
            Assert.DoesNotContain("DeviceId", settingsXaml, StringComparison.Ordinal);
            Assert.Contains("LastChildFill=\"False\"", loginXaml, StringComparison.Ordinal);
            Assert.Contains("LastChildFill=\"False\"", settingsXaml, StringComparison.Ordinal);
            Assert.Contains("LastChildFill=\"False\"", gateXaml, StringComparison.Ordinal);

            string themeMgr = File.ReadAllText(Path.Combine(desktopDir, "Themes", "ThemeManager.cs"));
            Assert.Contains("Themes/Light.xaml", themeMgr, StringComparison.Ordinal);
            Assert.Contains("Themes/Dark.xaml", themeMgr, StringComparison.Ordinal);
        }

        [Fact]
        public void Xaml_Input_Templates_Avoid_DoublePadding_And_Escaped_Placeholders()
        {
            string desktopDir = FindDesktopDir();
            XDocument baseDoc = XDocument.Load(Path.Combine(desktopDir, "Themes", "BaseStyles.xaml"));
            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
            foreach (XElement el in baseDoc.Descendants())
            {
                if (!string.Equals(el.Attribute(xNs + "Name")?.Value, "PART_ContentHost", StringComparison.Ordinal))
                {
                    continue;
                }
                string? margin = el.Attribute("Margin")?.Value;
                Assert.False(
                    string.Equals(margin, "{TemplateBinding Padding}", StringComparison.Ordinal),
                    "PART_ContentHost must not bind Margin to Padding because WPF TextBoxView already applies Padding internally.");
            }

            foreach (string xamlFile in Directory.GetFiles(desktopDir, "*.xaml", SearchOption.AllDirectories))
            {
                string normalized = xamlFile.Replace('\\', '/');
                if (normalized.Contains("/bin/") || normalized.Contains("/obj/"))
                {
                    continue;
                }
                XDocument doc = XDocument.Load(xamlFile);
                foreach (XElement el in doc.Descendants())
                {
                    foreach (XAttribute attr in el.Attributes())
                    {
                        if (attr.Name.LocalName.EndsWith("Placeholder", StringComparison.Ordinal))
                        {
                            Assert.DoesNotContain(@"\\", attr.Value);
                        }
                    }

                    if (el.Name.LocalName == "PackIconLucide")
                    {
                        string? kind = el.Attribute("Kind")?.Value;
                        Assert.NotEqual("Filter", kind);
                    }

                    if (el.Name.LocalName == "DataGrid")
                    {
                        string? gridStyle = el.Attribute("Style")?.Value;
                        if (string.Equals(gridStyle, "{StaticResource InlineCreateDataGridStyle}", StringComparison.Ordinal))
                        {
                            string? headerStyle = el.Attribute("ColumnHeaderStyle")?.Value;
                            Assert.Equal("{StaticResource AccessDataGridColumnHeaderStyle}", headerStyle);
                        }
                    }
                }
            }
        }
    }
}
