using System;
using System.Globalization;
using System.Resources;
using System.Windows.Data;
using System.Windows.Markup;

namespace PrintWork.Deployer.Resources
{
    [MarkupExtensionReturnType(typeof(string))]
    public sealed class LocExtension : MarkupExtension
    {
        private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("vi-VN");
        private static readonly ResourceManager Resources = new(
            "PrintWork.Deployer.Resources.Strings", typeof(LocExtension).Assembly);

        public LocExtension(string key) => Key = key;

        public string Key { get; }

        public static string Get(string key) => Resources.GetString(key, Culture) ?? key;

        public static string Format(string key, params object[] values) => string.Format(Culture, Get(key), values);

        public static string Status(string? code) =>
            string.IsNullOrEmpty(code) ? string.Empty : Resources.GetString("Status_" + code, Culture) ?? Get("Status_StepFailed");

        public override object ProvideValue(IServiceProvider serviceProvider) => Get(Key);
    }

    public sealed class StatusConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            LocExtension.Status(value?.ToString());

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
