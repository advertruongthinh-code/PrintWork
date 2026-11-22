using System;
using System.IO;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class ThemePolicyTests
    {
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
        public void Light_Theme_Contains_All_Nine_Locked_Receipt_Palette_Colors()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? lightXamlPath = null;
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, "src", "PrintWork.Desktop", "Themes", "Light.xaml");
                string nested = Path.Combine(dir.FullName, "client", "src", "PrintWork.Desktop", "Themes", "Light.xaml");
                if (File.Exists(direct))
                {
                    lightXamlPath = direct;
                    break;
                }
                if (File.Exists(nested))
                {
                    lightXamlPath = nested;
                    break;
                }
                dir = dir.Parent;
            }

            Assert.NotNull(lightXamlPath);
            string xaml = File.ReadAllText(lightXamlPath!);
            foreach (string hex in new[] { "#F7F4EC", "#FFFDF8", "#EFE9DC", "#D8D1C5", "#1E1D1A", "#5C5850", "#2E5A88", "#9E3B33", "#2D6A4F" })
            {
                Assert.Contains(hex, xaml, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
