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
        public void Light_And_Dark_Themes_Contain_All_Section_2_2_Tokens_And_Freeze_Every_Brush()
        {
            string themesDir = Path.Combine(FindDesktopDir(), "Themes");
            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";
            XNamespace presNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace poNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation/options";

            var expectedLight = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PaperBg"] = "#F9F9F9",
                ["ReceiptSurface"] = "#FFFFFF",
                ["StubSurface"] = "#FAFAFA",
                ["KanbanCardSurface"] = "#F3F3F2",
                ["KanbanCardHeader"] = "#E9E9E7",
                ["KanbanCardOverdueHeader"] = "#FADBD8",
                ["PopoverSurface"] = "#FFFFFF",
                ["SelectionRow"] = "#EBF3FC",
                ["SelectedRowBg"] = "#EBF3FC",
                ["SelectionBadgeInk"] = "#1B365D",
                ["InkPrimary"] = "#141413",
                ["InkSecondary"] = "#4D4D4A",
                ["InkMuted"] = "#666662",
                ["BrandNavy"] = "#1B365D",
                ["BrandNavyInk"] = "#FFFFFF",
                ["BrandOrange"] = "#C24E0E",
                ["WordmarkPrimary"] = "#1B365D",
                ["WordmarkAccent"] = "#C24E0E",
                ["ResizeAccent"] = "#257DE0",
                ["StatusReadyBg"] = "#E7F1FC",
                ["StatusReadyInk"] = "#1456A3",
                ["StatusSyncBg"] = "#FAEDE4",
                ["StatusSyncInk"] = "#9E3E08",
                ["StatusDoneBg"] = "#E6F4ED",
                ["StatusDoneInk"] = "#115738",
                ["StatusCancelBg"] = "#FCEAE8",
                ["StatusCancelInk"] = "#9E1F16",
                ["StatusDraftBg"] = "#EFEFED",
                ["StatusDraftInk"] = "#4D4D4A",
                ["HeatLevel1"] = "#EEF4FB",
                ["HeatLevel2"] = "#FDF3DC",
                ["HeatLevel3"] = "#FBE6D6",
                ["HeatLevel4"] = "#FADBD8",
                ["HeatLevel5"] = "#F5B7B1",
            };

            var expectedDark = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PaperBg"] = "#0B0B0B",
                ["ReceiptSurface"] = "#191919",
                ["StubSurface"] = "#1F1F1F",
                ["KanbanCardSurface"] = "#232322",
                ["KanbanCardHeader"] = "#2C2C2A",
                ["KanbanCardOverdueHeader"] = "#4A1D1B",
                ["PopoverSurface"] = "#303030",
                ["SelectionRow"] = "#1D2F45",
                ["SelectedRowBg"] = "#1D2F45",
                ["SelectionBadgeInk"] = "#93C5FD",
                ["InkPrimary"] = "#F2F2F0",
                ["InkSecondary"] = "#B8B8B3",
                ["InkMuted"] = "#9A9A94",
                ["BrandNavy"] = "#2D5A9E",
                ["BrandNavyInk"] = "#FFFFFF",
                ["BrandOrange"] = "#F0803C",
                ["WordmarkPrimary"] = "#FFFFFF",
                ["WordmarkAccent"] = "#FFFFFF",
                ["ResizeAccent"] = "#257DE0",
                ["StatusReadyBg"] = "#1D3552",
                ["StatusReadyInk"] = "#8CC2FF",
                ["StatusSyncBg"] = "#3D2415",
                ["StatusSyncInk"] = "#F5A673",
                ["StatusDoneBg"] = "#163829",
                ["StatusDoneInk"] = "#6EE7B7",
                ["StatusCancelBg"] = "#441B19",
                ["StatusCancelInk"] = "#FCA5A5",
                ["StatusDraftBg"] = "#2A2A28",
                ["StatusDraftInk"] = "#B8B8B3",
                ["HeatLevel1"] = "#1B2A3D",
                ["HeatLevel2"] = "#362B14",
                ["HeatLevel3"] = "#422514",
                ["HeatLevel4"] = "#4A1D1B",
                ["HeatLevel5"] = "#5C1F1D",
            };

            foreach (var (fileName, expected) in new[] { ("Light.xaml", expectedLight), ("Dark.xaml", expectedDark) })
            {
                string path = Path.Combine(themesDir, fileName);
                Dictionary<string, string> colors = ParseThemeColors(path);
                foreach (var kv in expected)
                {
                    Assert.True(colors.ContainsKey(kv.Key), $"{fileName} missing Color key '{kv.Key}'.");
                    Assert.Equal(kv.Value, colors[kv.Key], ignoreCase: true);
                }

                XDocument doc = XDocument.Load(path);
                var brushKeys = new HashSet<string>(StringComparer.Ordinal);
                int brushCount = 0;
                foreach (XElement brush in doc.Descendants(presNs + "SolidColorBrush"))
                {
                    brushCount++;
                    string? key = brush.Attribute(xNs + "Key")?.Value;
                    Assert.False(string.IsNullOrWhiteSpace(key), $"{fileName} has SolidColorBrush without x:Key.");
                    brushKeys.Add(key!);
                    string? freeze = brush.Attribute(poNs + "Freeze")?.Value;
                    Assert.Equal("True", freeze);
                }
                Assert.True(brushCount >= 60, $"{fileName} should declare all legacy and Section 2.2 frozen brushes.");

                foreach (string requiredBrush in new[]
                {
                    "PaperBgBrush", "ReceiptSurfaceBrush", "StubSurfaceBrush",
                    "KanbanCardSurfaceBrush", "KanbanCardHeaderBrush", "KanbanCardOverdueHeaderBrush",
                    "PopoverSurfaceBrush", "SelectionRowBrush", "SelectedRowBgBrush", "SelectionBadgeInkBrush",
                    "InkPrimaryBrush", "InkSecondaryBrush", "InkMutedBrush",
                    "BrandNavyBrush", "BrandNavyInkBrush", "BrandOrangeBrush",
                    "WordmarkPrimaryBrush", "WordmarkAccentBrush", "ResizeAccentBrush",
                    "StatusReadyBgBrush", "StatusReadyInkBrush",
                    "StatusSyncBgBrush", "StatusSyncInkBrush",
                    "StatusDoneBgBrush", "StatusDoneInkBrush",
                    "StatusCancelBgBrush", "StatusCancelInkBrush",
                    "StatusDraftBgBrush", "StatusDraftInkBrush",
                    "HeatLevel1Brush", "HeatLevel2Brush", "HeatLevel3Brush", "HeatLevel4Brush", "HeatLevel5Brush",
                    "ScrollbarThumbBrush", "ScrollbarThumbHoverBrush", "ScrollbarThumbDragBrush",
                    "ChipDraftBgBrush", "ChipPendingBgBrush", "ChipSyncingBgBrush", "ChipDoneBgBrush", "ChipCancelBgBrush",
                })
                {
                    Assert.Contains(requiredBrush, brushKeys);
                }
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

            // Section 2.2 Claude Code 1:1 WCAG AA >= 4.5:1 checks
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["KanbanCardSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["KanbanCardHeader"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["KanbanCardOverdueHeader"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["PopoverSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["SelectionRow"]) >= 4.5);

            Assert.True(ContrastRatio(colors["InkSecondary"], colors["PaperBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkSecondary"], colors["ReceiptSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkSecondary"], colors["StubSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkSecondary"], colors["KanbanCardSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkSecondary"], colors["KanbanCardHeader"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkSecondary"], colors["PopoverSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkSecondary"], colors["SelectionRow"]) >= 4.5);

            Assert.True(ContrastRatio(colors["InkMuted"], colors["KanbanCardSurface"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkMuted"], colors["PopoverSurface"]) >= 4.5);

            Assert.True(ContrastRatio(colors["SelectionBadgeInk"], colors["SelectionRow"]) >= 4.5);
            Assert.True(ContrastRatio(colors["BrandNavyInk"], colors["BrandNavy"]) >= 4.5);
            Assert.True(ContrastRatio(colors["WordmarkPrimary"], colors["PaperBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["WordmarkAccent"], colors["PaperBg"]) >= 4.5);

            Assert.True(ContrastRatio(colors["StatusReadyInk"], colors["StatusReadyBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StatusSyncInk"], colors["StatusSyncBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StatusDoneInk"], colors["StatusDoneBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StatusCancelInk"], colors["StatusCancelBg"]) >= 4.5);
            Assert.True(ContrastRatio(colors["StatusDraftInk"], colors["StatusDraftBg"]) >= 4.5);

            Assert.True(ContrastRatio(colors["InkPrimary"], colors["HeatLevel1"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["HeatLevel2"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["HeatLevel3"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["HeatLevel4"]) >= 4.5);
            Assert.True(ContrastRatio(colors["InkPrimary"], colors["HeatLevel5"]) >= 4.5);
        }

        [Fact]
        public void UiPreferences_Clamps_FrozenColumnCount_And_Defaults_Workshop_Cards()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            UiPreferences defaults = store.LoadUiPreferences();
            Assert.Equal(WorkshopViewMode.Cards, defaults.WorkshopViewMode);
            Assert.Equal(RowAlternationMode.None, defaults.RowAlternationMode);
            Assert.Equal(2, defaults.FrozenColumnCount);
            Assert.True(defaults.ShowHorizontalGridLines);
            Assert.True(defaults.ShowVerticalGridLines);

            defaults.FrozenColumnCount = 9;
            defaults.WorkshopViewMode = WorkshopViewMode.Table;
            defaults.RowAlternationMode = RowAlternationMode.Zebra;
            defaults.ShowVerticalGridLines = false;
            store.SaveUiPreferences(defaults);

            UiPreferences reloaded = store.LoadUiPreferences();
            Assert.Equal(3, reloaded.FrozenColumnCount);
            Assert.Equal(WorkshopViewMode.Table, reloaded.WorkshopViewMode);
            Assert.Equal(RowAlternationMode.Zebra, reloaded.RowAlternationMode);
            Assert.False(reloaded.ShowVerticalGridLines);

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

        [Fact]
        public void BaseStyles_Enforces_Slice_S2_Component_And_GridSplitter_Contracts()
        {
            string desktopDir = FindDesktopDir();
            string baseStylesPath = Path.Combine(desktopDir, "Themes", "BaseStyles.xaml");
            string baseStyles = File.ReadAllText(baseStylesPath);
            XDocument doc = XDocument.Load(baseStylesPath);
            XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace xNs = "http://schemas.microsoft.com/winfx/2006/xaml";

            Assert.Contains("x:Key=\"StatusBadgeStyle\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("IsHitTestVisible\" Value=\"False\"", baseStyles, StringComparison.Ordinal);
            foreach (string tag in new[] { "ready", "pending", "syncing", "done", "cancelled", "draft" })
            {
                Assert.Contains($"Value=\"{tag}\"", baseStyles, StringComparison.Ordinal);
            }

            Assert.Contains("x:Key=\"ChromeIconButtonStyle\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("x:Key=\"AdaptiveToolbarButtonStyle\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("x:Key=\"AdaptivePrimaryToolbarButtonStyle\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("controls:AdaptiveButton.IsCompact", baseStyles, StringComparison.Ordinal);
            Assert.Contains("x:Key=\"ClaudePopoverStyle\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("x:Key=\"ClaudeSearchTextBoxStyle\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("ScrollbarThumbBrush", baseStyles, StringComparison.Ordinal);
            Assert.Contains("ScrollbarThumbHoverBrush", baseStyles, StringComparison.Ordinal);
            Assert.Contains("ScrollbarThumbDragBrush", baseStyles, StringComparison.Ordinal);
            Assert.Contains("SelectionRowBrush", baseStyles, StringComparison.Ordinal);

            // GridSplitter 100ms delay #257DE0 using frozen brush + ObjectAnimationUsingKeyFrames (never ColorAnimation)
            Assert.Contains("BeginTime=\"0:0:0.1\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("#257DE0", baseStyles, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ObjectAnimationUsingKeyFrames", baseStyles, StringComparison.Ordinal);
            Assert.DoesNotContain("ColorAnimation", baseStyles, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(desktopDir, "Controls", "ClaudeResizeHandle.cs")));

            // Default DataGridRow has neutral BorderThickness="0"
            XElement rowStyle = Assert.Single(doc.Root!.Elements(wpf + "Style"),
                el => (string?)el.Attribute("TargetType") == "DataGridRow" && el.Attribute(xNs + "Key") is null);
            XElement borderThickness = Assert.Single(rowStyle.Elements(wpf + "Setter"),
                el => (string?)el.Attribute("Property") == "BorderThickness");
            Assert.Equal("0", (string?)borderThickness.Attribute("Value"));

            // ComboBox dropdown uses 14px PopoverSurfaceBrush
            Assert.Contains("Background=\"{DynamicResource PopoverSurfaceBrush}\"", baseStyles, StringComparison.Ordinal);
            Assert.Contains("CornerRadius=\"14\"", baseStyles, StringComparison.Ordinal);

            // AdaptiveButton attached properties exist
            string adaptiveCs = File.ReadAllText(Path.Combine(desktopDir, "Controls", "AdaptiveButton.cs"));
            Assert.Contains("IconKindProperty", adaptiveCs, StringComparison.Ordinal);
            Assert.Contains("LabelProperty", adaptiveCs, StringComparison.Ordinal);
            Assert.Contains("IsCompactProperty", adaptiveCs, StringComparison.Ordinal);
        }

        [Fact]
        public void InlineConfirmBar_Enforces_Keyboard_Reason_And_No_Suppression_Contracts()
        {
            string desktopDir = FindDesktopDir();
            string xamlPath = Path.Combine(desktopDir, "Controls", "InlineConfirmBar.xaml");
            string csPath = Path.Combine(desktopDir, "Controls", "InlineConfirmBar.xaml.cs");
            Assert.True(File.Exists(xamlPath));
            Assert.True(File.Exists(csPath));

            string xaml = File.ReadAllText(xamlPath);
            string cs = File.ReadAllText(csPath);

            Assert.Contains("Key.Enter", cs, StringComparison.Ordinal);
            Assert.Contains("Key.Escape", cs, StringComparison.Ordinal);
            Assert.Contains("char.IsLetterOrDigit", cs, StringComparison.Ordinal);
            Assert.Contains("MinCustomReasonAlphanumericChars = 5", cs, StringComparison.Ordinal);
            Assert.Contains("ConfirmCommandProperty", cs, StringComparison.Ordinal);
            Assert.Contains("CancelCommandProperty", cs, StringComparison.Ordinal);
            Assert.Contains("IsDestructiveProperty", cs, StringComparison.Ordinal);
            Assert.Contains("RequiresReasonProperty", cs, StringComparison.Ordinal);
            Assert.Contains("ReasonChoicesProperty", cs, StringComparison.Ordinal);
            Assert.Contains("SelectedReasonCodeProperty", cs, StringComparison.Ordinal);
            Assert.Contains("ReasonTextProperty", cs, StringComparison.Ordinal);
            Assert.Contains("ValidationMessageProperty", cs, StringComparison.Ordinal);
            Assert.Contains("event EventHandler<InlineConfirmEventArgs>? Confirmed", cs, StringComparison.Ordinal);
            Assert.Contains("event EventHandler? Cancelled", cs, StringComparison.Ordinal);

            Assert.DoesNotContain("suppressed_confirmations", xaml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("suppressed_confirmations", cs, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CheckBox", xaml, StringComparison.Ordinal);

            // Zero Vietnamese diacritics in .xaml or .cs
            foreach (char ch in xaml + cs)
            {
                Assert.True(ch < 128, $"Non-ASCII character U+{(int)ch:X4} found in InlineConfirmBar source.");
            }
        }

        [Fact]
        public void UiPreferences_Persists_And_Normalizes_All_Ten_Slice_S2_Fields()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);

            UiPreferences defaults = store.LoadUiPreferences();
            Assert.Equal("docked", defaults.InspectorDockMode);
            Assert.Equal("docked", defaults.DropzoneDockMode);
            Assert.Equal("mm", defaults.DisplayDimUnit);
            Assert.Equal("m2", defaults.DisplayAreaUnit);
            Assert.Empty(defaults.KanbanPinnedOrderIds);
            Assert.Empty(defaults.KanbanCollapsedColumns);
            Assert.Empty(defaults.KanbanCollapsedGroups);
            Assert.Equal("none", defaults.KanbanGroupBy);
            Assert.Equal("updated_at", defaults.KanbanSortBy);
            Assert.Equal("desc", defaults.KanbanSortDirection);

            store.SaveUiPreferences(new UiPreferences
            {
                InspectorDockMode = "float",
                DropzoneDockMode = "float",
                DisplayDimUnit = "cm",
                DisplayAreaUnit = "cm2",
                KanbanPinnedOrderIds = new List<string> { "ord-2", "ord-1", "ord-2", "  " },
                KanbanCollapsedColumns = new List<string> { "done", "done" },
                KanbanCollapsedGroups = new List<string> { "printer-a", "" },
                KanbanGroupBy = "printer",
                KanbanSortBy = "area_m2",
                KanbanSortDirection = "desc",
            });

            string rawJson = File.ReadAllText(Path.Combine(tmp.Path, "ui_prefs.json"));
            foreach (string snakeKey in new[]
            {
                "\"inspector_dock_mode\"",
                "\"dropzone_dock_mode\"",
                "\"display_dim_unit\"",
                "\"display_area_unit\"",
                "\"kanban_pinned_order_ids\"",
                "\"kanban_collapsed_columns\"",
                "\"kanban_collapsed_groups\"",
                "\"kanban_group_by\"",
                "\"kanban_sort_by\"",
                "\"kanban_sort_direction\"",
            })
            {
                Assert.Contains(snakeKey, rawJson, StringComparison.Ordinal);
            }

            UiPreferences loaded = store.LoadUiPreferences();
            Assert.Equal("float", loaded.InspectorDockMode);
            Assert.Equal("float", loaded.DropzoneDockMode);
            Assert.Equal("cm", loaded.DisplayDimUnit);
            Assert.Equal("cm2", loaded.DisplayAreaUnit);
            Assert.Equal(new[] { "ord-2", "ord-1" }, loaded.KanbanPinnedOrderIds);
            Assert.Equal(new[] { "done" }, loaded.KanbanCollapsedColumns);
            Assert.Equal(new[] { "printer-a" }, loaded.KanbanCollapsedGroups);
            Assert.Equal("printer", loaded.KanbanGroupBy);
            Assert.Equal("area_m2", loaded.KanbanSortBy);
            Assert.Equal("desc", loaded.KanbanSortDirection);

            // Invalid values normalize to safe defaults
            store.SaveUiPreferences(new UiPreferences
            {
                InspectorDockMode = "sideways",
                DropzoneDockMode = "popup",
                DisplayDimUnit = "inch",
                DisplayAreaUnit = "ft2",
                KanbanGroupBy = "bad value!",
                KanbanSortBy = "",
                KanbanSortDirection = "random",
                KanbanPinnedOrderIds = null!,
                KanbanCollapsedColumns = null!,
                KanbanCollapsedGroups = null!,
            });

            UiPreferences normalized = store.LoadUiPreferences();
            Assert.Equal("docked", normalized.InspectorDockMode);
            Assert.Equal("docked", normalized.DropzoneDockMode);
            Assert.Equal("mm", normalized.DisplayDimUnit);
            Assert.Equal("m2", normalized.DisplayAreaUnit);
            Assert.Equal("none", normalized.KanbanGroupBy);
            Assert.Equal("updated_at", normalized.KanbanSortBy);
            Assert.Equal("desc", normalized.KanbanSortDirection);
            Assert.Empty(normalized.KanbanPinnedOrderIds);
            Assert.Empty(normalized.KanbanCollapsedColumns);
            Assert.Empty(normalized.KanbanCollapsedGroups);

            // Corrupt JSON falls back safely to defaults
            File.WriteAllText(Path.Combine(tmp.Path, "ui_prefs.json"), "{ invalid json");
            UiPreferences recovered = store.LoadUiPreferences();
            Assert.Equal("docked", recovered.InspectorDockMode);
            Assert.Equal("mm", recovered.DisplayDimUnit);
            Assert.Equal("m2", recovered.DisplayAreaUnit);
        }
    }
}
