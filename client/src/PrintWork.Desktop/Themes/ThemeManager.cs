using System;
using System.Windows;
using Microsoft.Win32;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Themes
{
    public static class ThemeManager
    {
        private static readonly Uri LightUri = new("/PrintWork.Desktop;component/Themes/Light.xaml", UriKind.Relative);
        private static readonly Uri DarkUri = new("/PrintWork.Desktop;component/Themes/Dark.xaml", UriKind.Relative);

        private static ResourceDictionary? _activePalette;

        public static void ApplyTheme(ThemeMode requestedMode)
        {
            Application? app = Application.Current;
            if (app is null)
            {
                return;
            }

            ThemeMode normalized = ThemePolicy.NormalizeThemeMode(requestedMode, Environment.OSVersion.Version);
            bool useDark = normalized switch
            {
                ThemeMode.Dark => true,
                ThemeMode.Auto => IsWindowsDarkModeEnabled(),
                _ => false,
            };

            var nextDict = new ResourceDictionary { Source = useDark ? DarkUri : LightUri };
            if (_activePalette is not null)
            {
                app.Resources.MergedDictionaries.Remove(_activePalette);
            }
            app.Resources.MergedDictionaries.Insert(0, nextDict);
            _activePalette = nextDict;
        }

        private static bool IsWindowsDarkModeEnabled()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                object? val = key?.GetValue("AppsUseLightTheme");
                if (val is int dword)
                {
                    return dword == 0;
                }
            }
            catch
            {
                // Fallback to light invoice palette if registry key is unreadable.
            }
            return false;
        }
    }
}
