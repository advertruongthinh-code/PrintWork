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

        public static bool IsDarkActive { get; private set; }
        public static ThemeMode CurrentRequestedMode { get; private set; } = ThemeMode.Light;
        public static event EventHandler? ThemeChanged;

        public static void ApplyTheme(ThemeMode requestedMode)
        {
            Application? app = Application.Current;
            if (app is null)
            {
                return;
            }

            ThemeMode normalized = ThemePolicy.NormalizeThemeMode(requestedMode, Environment.OSVersion.Version);
            bool useDark = IsDark(normalized);

            var merged = app.Resources.MergedDictionaries;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                ResourceDictionary existing = merged[i];
                string? src = existing.Source?.OriginalString;
                if (ReferenceEquals(existing, _activePalette) ||
                    (!string.IsNullOrEmpty(src) &&
                     (src!.EndsWith("Themes/Light.xaml", StringComparison.OrdinalIgnoreCase) ||
                      src.EndsWith("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase))))
                {
                    merged.RemoveAt(i);
                }
            }

            var nextPalette = new ResourceDictionary { Source = useDark ? DarkUri : LightUri };
            merged.Insert(0, nextPalette);
            _activePalette = nextPalette;

            IsDarkActive = useDark;
            CurrentRequestedMode = normalized;
            ThemeChanged?.Invoke(null, EventArgs.Empty);
        }

        public static bool IsDark(ThemeMode normalized) => normalized switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Auto => IsWindowsDarkModeEnabled(),
            _ => false,
        };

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
                // Fallback to light palette if registry key is unreadable.
            }
            return false;
        }
    }
}
