using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Series;
using PrintWork.Core.ViewModels;

namespace PrintWork.Desktop.Views
{
    internal static class ReportChartBuilder
    {
        public static PlotModel BuildHorizontalBarModel(
            string title,
            IReadOnlyList<ChartBucket> buckets,
            bool useAccentBarColor)
        {
            OxyColor inkPrimary = ResolveOxyColor("InkPrimary", OxyColor.FromRgb(17, 24, 39));
            OxyColor inkMuted = ResolveOxyColor("InkMuted", OxyColor.FromRgb(82, 92, 106));
            OxyColor gridColor = ResolveOxyColor("BorderSubtle", OxyColor.FromRgb(232, 236, 240));
            OxyColor barColor = useAccentBarColor
                ? ResolveOxyColor("StampAccent", OxyColor.FromRgb(29, 95, 167))
                : ResolveOxyColor("StampOk", OxyColor.FromRgb(30, 112, 75));

            var model = new PlotModel
            {
                Title = title,
                TitleFontSize = 13,
                TitleFontWeight = OxyPlot.FontWeights.Bold,
                TitleColor = inkPrimary,
                Background = OxyColors.Transparent,
                PlotAreaBorderThickness = new OxyThickness(0),
                TextColor = inkPrimary,
                DefaultFont = "Segoe UI",
                Padding = new OxyThickness(4, 4, 16, 4),
            };

            var categoryAxis = new CategoryAxis
            {
                Position = AxisPosition.Left,
                TextColor = inkPrimary,
                TicklineColor = OxyColors.Transparent,
                AxislineColor = gridColor,
                AxislineStyle = LineStyle.Solid,
                GapWidth = 0.38,
                IsZoomEnabled = false,
                IsPanEnabled = false,
                FontSize = 11.5,
            };

            var valueAxis = new LinearAxis
            {
                Position = AxisPosition.Bottom,
                Minimum = 0,
                AbsoluteMinimum = 0,
                MinimumPadding = 0,
                MaximumPadding = 0.22,
                TextColor = inkMuted,
                TicklineColor = OxyColors.Transparent,
                MajorGridlineStyle = LineStyle.Dot,
                MajorGridlineColor = gridColor,
                StringFormat = "0.##",
                IsZoomEnabled = false,
                IsPanEnabled = false,
                FontSize = 11,
            };

            var series = new BarSeries
            {
                FillColor = barColor,
                StrokeThickness = 0,
                BarWidth = 0.62,
                LabelFormatString = "{0:0.00} m\u00B2",
                LabelPlacement = LabelPlacement.Outside,
                LabelMargin = 6,
                TextColor = inkPrimary,
                FontSize = 11,
            };

            // BarSeries renders CategoryAxis items bottom-to-top; iterate in reverse so top item has largest m2.
            for (int i = buckets.Count - 1; i >= 0; i--)
            {
                ChartBucket b = buckets[i];
                categoryAxis.Labels.Add(TruncateLabel(b.Label, 22));
                series.Items.Add(new BarItem { Value = Math.Round(b.AreaM2, 2) });
            }

            model.Axes.Add(categoryAxis);
            model.Axes.Add(valueAxis);
            model.Series.Add(series);
            return model;
        }

        private static string TruncateLabel(string label, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(label))
            {
                return "-";
            }
            string clean = label.Trim();
            return clean.Length <= maxChars ? clean : clean.Substring(0, maxChars - 3) + "...";
        }

        private static OxyColor ResolveOxyColor(string resourceKey, OxyColor fallback)
        {
            if (Application.Current?.TryFindResource(resourceKey) is Color c)
            {
                return OxyColor.FromArgb(c.A, c.R, c.G, c.B);
            }
            return fallback;
        }
    }
}
