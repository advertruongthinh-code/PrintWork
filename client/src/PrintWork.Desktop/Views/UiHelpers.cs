using System;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Views
{
    public sealed class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return !(value is bool b && b);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return !(value is bool b && b);
        }
    }

    public sealed class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool flag = value is bool b && b;
            return flag ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is Visibility v && v != Visibility.Visible;
        }
    }

    public static class DataGridColumnPersistence
    {
        public static void Attach(DataGrid grid, string gridPrefix, LocalConfigStore store)
        {
            UiPreferences prefs = store.LoadUiPreferences();
            var dpd = DependencyPropertyDescriptor.FromProperty(DataGridColumn.ActualWidthProperty, typeof(DataGridColumn));

            for (int i = 0; i < grid.Columns.Count; i++)
            {
                DataGridColumn col = grid.Columns[i];
                string key = $"{gridPrefix}.{i}";
                if (prefs.ColumnWidths.TryGetValue(key, out double width) && width >= 30.0)
                {
                    col.Width = new DataGridLength(width);
                }

                if (dpd is not null)
                {
                    dpd.AddValueChanged(col, (_, _) =>
                    {
                        if (!grid.IsLoaded)
                        {
                            return;
                        }
                        SaveGridWidths(grid, gridPrefix, store);
                    });
                }
            }
        }

        public static void SaveGridWidths(DataGrid grid, string gridPrefix, LocalConfigStore store)
        {
            UiPreferences prefs = store.LoadUiPreferences();
            for (int i = 0; i < grid.Columns.Count; i++)
            {
                double w = grid.Columns[i].ActualWidth;
                if (w >= 30.0)
                {
                    prefs.ColumnWidths[$"{gridPrefix}.{i}"] = Math.Round(w, 1);
                }
            }
            store.SaveUiPreferences(prefs);
        }
    }
}
