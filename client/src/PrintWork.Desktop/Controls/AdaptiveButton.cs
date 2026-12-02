using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MahApps.Metro.IconPacks;

namespace PrintWork.Desktop.Controls
{
    /// <summary>
    /// Attached properties that drive the 3-mode toolbar buttons (Icon + Text, Text only, Icon only).
    /// Used by AdaptiveToolbarButtonStyle and AdaptivePrimaryToolbarButtonStyle in BaseStyles.xaml.
    /// Set IsCompact once on a toolbar container; it inherits down to every adaptive button.
    /// </summary>
    public static class AdaptiveButton
    {
        public static readonly DependencyProperty IconKindProperty = DependencyProperty.RegisterAttached(
            "IconKind",
            typeof(PackIconLucideKind),
            typeof(AdaptiveButton),
            new FrameworkPropertyMetadata(PackIconLucideKind.None));

        public static readonly DependencyProperty LabelProperty = DependencyProperty.RegisterAttached(
            "Label",
            typeof(string),
            typeof(AdaptiveButton),
            new FrameworkPropertyMetadata(string.Empty));

        public static readonly DependencyProperty IsCompactProperty = DependencyProperty.RegisterAttached(
            "IsCompact",
            typeof(bool),
            typeof(AdaptiveButton),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

        /// <summary>
        /// When false the icon is only shown in compact mode (Text-only buttons that fall back to Icon only).
        /// </summary>
        public static readonly DependencyProperty ShowIconWhenExpandedProperty = DependencyProperty.RegisterAttached(
            "ShowIconWhenExpanded",
            typeof(bool),
            typeof(AdaptiveButton),
            new FrameworkPropertyMetadata(true));

        public static PackIconLucideKind GetIconKind(DependencyObject element)
        {
            return (PackIconLucideKind)element.GetValue(IconKindProperty);
        }

        public static void SetIconKind(DependencyObject element, PackIconLucideKind value)
        {
            element.SetValue(IconKindProperty, value);
        }

        public static string GetLabel(DependencyObject element)
        {
            return (string)element.GetValue(LabelProperty);
        }

        public static void SetLabel(DependencyObject element, string value)
        {
            element.SetValue(LabelProperty, value);
        }

        public static bool GetIsCompact(DependencyObject element)
        {
            return (bool)element.GetValue(IsCompactProperty);
        }

        public static void SetIsCompact(DependencyObject element, bool value)
        {
            element.SetValue(IsCompactProperty, value);
        }

        public static readonly DependencyProperty ClearTextBoxOnClickProperty = DependencyProperty.RegisterAttached(
            "ClearTextBoxOnClick",
            typeof(bool),
            typeof(AdaptiveButton),
            new PropertyMetadata(false, OnClearTextBoxOnClickChanged));

        public static bool GetShowIconWhenExpanded(DependencyObject element)
        {
            return (bool)element.GetValue(ShowIconWhenExpandedProperty);
        }

        public static void SetShowIconWhenExpanded(DependencyObject element, bool value)
        {
            element.SetValue(ShowIconWhenExpandedProperty, value);
        }

        public static bool GetClearTextBoxOnClick(DependencyObject element)
        {
            return (bool)element.GetValue(ClearTextBoxOnClickProperty);
        }

        public static void SetClearTextBoxOnClick(DependencyObject element, bool value)
        {
            element.SetValue(ClearTextBoxOnClickProperty, value);
        }

        private static void OnClearTextBoxOnClickChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not Button btn)
            {
                return;
            }
            btn.Click -= OnClearButtonClick;
            if (e.NewValue is true)
            {
                btn.Click += OnClearButtonClick;
            }
        }

        private static void OnClearButtonClick(object sender, RoutedEventArgs e)
        {
            if (sender is not DependencyObject current)
            {
                return;
            }
            DependencyObject? parent = current;
            while (parent is not null)
            {
                if (parent is FrameworkElement fe && fe.TemplatedParent is TextBox templatedBox)
                {
                    templatedBox.Clear();
                    templatedBox.Focus();
                    e.Handled = true;
                    return;
                }
                if (parent is TextBox box)
                {
                    box.Clear();
                    box.Focus();
                    e.Handled = true;
                    return;
                }
                parent = VisualTreeHelper.GetParent(parent);
            }
        }
    }
}
