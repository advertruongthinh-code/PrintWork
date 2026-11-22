using System;
using System.Globalization;
using System.Resources;
using System.Windows.Markup;
using PrintWork.Core.Contracts;

namespace PrintWork.Desktop.Resources
{
    public sealed class DesktopLocalizationProvider : ILocalizationProvider
    {
        public static DesktopLocalizationProvider Instance { get; } = new();

        private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");
        private readonly ResourceManager _manager = new(
            "PrintWork.Desktop.Resources.Strings",
            typeof(DesktopLocalizationProvider).Assembly);

        public string Get(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return string.Empty;
            }
            string? val = _manager.GetString(key, ViCulture) ?? _manager.GetString(key, CultureInfo.InvariantCulture);
            return string.IsNullOrEmpty(val) ? key : val!;
        }

        public string Format(string key, params object[] args)
        {
            string pattern = Get(key);
            return string.Format(ViCulture, pattern, args);
        }
    }

    [MarkupExtensionReturnType(typeof(string))]
    public sealed class LocExtension : MarkupExtension
    {
        public LocExtension()
        {
        }

        public LocExtension(string key)
        {
            Key = key;
        }

        public string Key { get; set; } = string.Empty;

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            return DesktopLocalizationProvider.Instance.Get(Key);
        }
    }
}
