using System;
using System.Windows;
using Microsoft.Win32;
using PrintWork.Core.Services;

namespace PrintWork.Deployer.Themes
{
    public static class DeployerThemeManager
    {
        public static bool IsDark { get; private set; }

        public static void Apply(ThemeMode mode)
        {
            var dictionaries = Application.Current.Resources.MergedDictionaries;
            ThemeMode normalized = ThemePolicy.NormalizeThemeMode(mode, Environment.OSVersion.Version);
            IsDark = normalized == ThemeMode.Dark || (normalized == ThemeMode.Auto && PreferDark());
            string palette = IsDark ? "Dark" : "Light";
            dictionaries[0] = new ResourceDictionary
            {
                Source = new Uri("/PrintWork.Deployer;component/Themes/" + palette + ".xaml", UriKind.Relative),
            };
        }

        private static bool PreferDark()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int preference && preference == 0;
            }
            catch (System.Security.SecurityException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
