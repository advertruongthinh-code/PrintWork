using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Controls
{
    public sealed class InlineConfirmEventArgs : EventArgs
    {
        public InlineConfirmEventArgs(string reasonCode, string reasonText)
        {
            ReasonCode = reasonCode;
            ReasonText = reasonText;
        }

        public string ReasonCode { get; }
        public string ReasonText { get; }
    }

    public partial class InlineConfirmBar : UserControl, INotifyPropertyChanged
    {
        public const int MinCustomReasonAlphanumericChars = 5;

        public static readonly DependencyProperty IsDestructiveProperty = DependencyProperty.Register(
            nameof(IsDestructive),
            typeof(bool),
            typeof(InlineConfirmBar),
            new PropertyMetadata(false));

        public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(
            nameof(Message),
            typeof(string),
            typeof(InlineConfirmBar),
            new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty ConfirmTextProperty = DependencyProperty.Register(
            nameof(ConfirmText),
            typeof(string),
            typeof(InlineConfirmBar),
            new PropertyMetadata(string.Empty, OnButtonTextChanged));

        public static readonly DependencyProperty CancelTextProperty = DependencyProperty.Register(
            nameof(CancelText),
            typeof(string),
            typeof(InlineConfirmBar),
            new PropertyMetadata(string.Empty, OnButtonTextChanged));

        public static readonly DependencyProperty RequiresReasonProperty = DependencyProperty.Register(
            nameof(RequiresReason),
            typeof(bool),
            typeof(InlineConfirmBar),
            new PropertyMetadata(false, OnReasonConfigurationChanged));

        public static readonly DependencyProperty ReasonChoicesProperty = DependencyProperty.Register(
            nameof(ReasonChoices),
            typeof(IEnumerable),
            typeof(InlineConfirmBar),
            new PropertyMetadata(null, OnReasonConfigurationChanged));

        public static readonly DependencyProperty SelectedReasonCodeProperty = DependencyProperty.Register(
            nameof(SelectedReasonCode),
            typeof(string),
            typeof(InlineConfirmBar),
            new FrameworkPropertyMetadata("custom", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnReasonInputChanged));

        public static readonly DependencyProperty ReasonTextProperty = DependencyProperty.Register(
            nameof(ReasonText),
            typeof(string),
            typeof(InlineConfirmBar),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnReasonInputChanged));

        public static readonly DependencyProperty ValidationMessageProperty = DependencyProperty.Register(
            nameof(ValidationMessage),
            typeof(string),
            typeof(InlineConfirmBar),
            new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty ConfirmCommandProperty = DependencyProperty.Register(
            nameof(ConfirmCommand),
            typeof(ICommand),
            typeof(InlineConfirmBar),
            new PropertyMetadata(null));

        public static readonly DependencyProperty ConfirmCommandParameterProperty = DependencyProperty.Register(
            nameof(ConfirmCommandParameter),
            typeof(object),
            typeof(InlineConfirmBar),
            new PropertyMetadata(null));

        public static readonly DependencyProperty CancelCommandProperty = DependencyProperty.Register(
            nameof(CancelCommand),
            typeof(ICommand),
            typeof(InlineConfirmBar),
            new PropertyMetadata(null));

        public static readonly DependencyProperty CancelCommandParameterProperty = DependencyProperty.Register(
            nameof(CancelCommandParameter),
            typeof(object),
            typeof(InlineConfirmBar),
            new PropertyMetadata(null));

        private IReadOnlyList<LocalizedChoice>? _defaultReasonChoices;

        public InlineConfirmBar()
        {
            InitializeComponent();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public event EventHandler<InlineConfirmEventArgs>? Confirmed;
        public event EventHandler? Cancelled;

        public bool IsDestructive
        {
            get => (bool)GetValue(IsDestructiveProperty);
            set => SetValue(IsDestructiveProperty, value);
        }

        public string Message
        {
            get => (string)GetValue(MessageProperty);
            set => SetValue(MessageProperty, value);
        }

        public string ConfirmText
        {
            get => (string)GetValue(ConfirmTextProperty);
            set => SetValue(ConfirmTextProperty, value);
        }

        public string CancelText
        {
            get => (string)GetValue(CancelTextProperty);
            set => SetValue(CancelTextProperty, value);
        }

        public bool RequiresReason
        {
            get => (bool)GetValue(RequiresReasonProperty);
            set => SetValue(RequiresReasonProperty, value);
        }

        public IEnumerable? ReasonChoices
        {
            get => (IEnumerable?)GetValue(ReasonChoicesProperty);
            set => SetValue(ReasonChoicesProperty, value);
        }

        public string SelectedReasonCode
        {
            get => (string)GetValue(SelectedReasonCodeProperty);
            set => SetValue(SelectedReasonCodeProperty, value);
        }

        public string ReasonText
        {
            get => (string)GetValue(ReasonTextProperty);
            set => SetValue(ReasonTextProperty, value);
        }

        public string ValidationMessage
        {
            get => (string)GetValue(ValidationMessageProperty);
            set => SetValue(ValidationMessageProperty, value);
        }

        public ICommand? ConfirmCommand
        {
            get => (ICommand?)GetValue(ConfirmCommandProperty);
            set => SetValue(ConfirmCommandProperty, value);
        }

        public object? ConfirmCommandParameter
        {
            get => GetValue(ConfirmCommandParameterProperty);
            set => SetValue(ConfirmCommandParameterProperty, value);
        }

        public ICommand? CancelCommand
        {
            get => (ICommand?)GetValue(CancelCommandProperty);
            set => SetValue(CancelCommandProperty, value);
        }

        public object? CancelCommandParameter
        {
            get => GetValue(CancelCommandParameterProperty);
            set => SetValue(CancelCommandParameterProperty, value);
        }

        public string EffectiveConfirmText =>
            string.IsNullOrWhiteSpace(ConfirmText)
                ? DesktopLocalizationProvider.Instance.Get(LocalizationKeys.BtnConfirm)
                : ConfirmText;

        public string EffectiveCancelText =>
            string.IsNullOrWhiteSpace(CancelText)
                ? DesktopLocalizationProvider.Instance.Get(LocalizationKeys.BtnCancel)
                : CancelText;

        public IEnumerable EffectiveReasonChoices
        {
            get
            {
                if (ReasonChoices is not null)
                {
                    return ReasonChoices;
                }
                _defaultReasonChoices ??= BuildDefaultReasonChoices();
                return _defaultReasonChoices;
            }
        }

        public bool HasReasonChoices
        {
            get
            {
                IEnumerable choices = EffectiveReasonChoices;
                IEnumerator enumerator = choices.GetEnumerator();
                try
                {
                    return enumerator.MoveNext();
                }
                finally
                {
                    if (enumerator is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
            }
        }

        public static bool IsCustomReasonTextValid(string? reasonText)
        {
            if (string.IsNullOrWhiteSpace(reasonText))
            {
                return false;
            }
            return reasonText!.Trim().Count(char.IsLetterOrDigit) >= MinCustomReasonAlphanumericChars;
        }

        public bool ValidateInput()
        {
            if (!RequiresReason)
            {
                ValidationMessage = string.Empty;
                return true;
            }

            string code = (SelectedReasonCode ?? string.Empty).Trim();
            bool requiresCustomText = !HasReasonChoices ||
                                      code.Length == 0 ||
                                      string.Equals(code, "custom", StringComparison.OrdinalIgnoreCase);

            if (requiresCustomText && !IsCustomReasonTextValid(ReasonText))
            {
                ValidationMessage = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.DialogReasonRequired);
                return false;
            }

            ValidationMessage = string.Empty;
            return true;
        }

        public void FocusPrimaryInput()
        {
            if (RequiresReason)
            {
                ReasonTextBox.Focus();
                return;
            }
            ConfirmButton.Focus();
        }

        public bool TryConfirm()
        {
            if (!ValidateInput())
            {
                if (RequiresReason)
                {
                    ReasonTextBox.Focus();
                }
                return false;
            }

            string normalizedCode = string.IsNullOrWhiteSpace(SelectedReasonCode) ? "custom" : SelectedReasonCode.Trim();
            string normalizedText = (ReasonText ?? string.Empty).Trim();
            Confirmed?.Invoke(this, new InlineConfirmEventArgs(normalizedCode, normalizedText));

            ICommand? command = ConfirmCommand;
            object? parameter = ConfirmCommandParameter;
            if (command is not null && command.CanExecute(parameter))
            {
                command.Execute(parameter);
            }
            return true;
        }

        public void Cancel()
        {
            ValidationMessage = string.Empty;
            Cancelled?.Invoke(this, EventArgs.Empty);

            ICommand? command = CancelCommand;
            object? parameter = CancelCommandParameter;
            if (command is not null && command.CanExecute(parameter))
            {
                command.Execute(parameter);
            }
        }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            TryConfirm();
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            Cancel();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Cancel();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter && !CancelButton.IsKeyboardFocused)
            {
                TryConfirm();
                e.Handled = true;
            }
        }

        private static IReadOnlyList<LocalizedChoice> BuildDefaultReasonChoices()
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            return ServerCodes.SelectableReasonCodes
                .Select(code => new LocalizedChoice(code, loc.Get(LocalizationKeys.ReasonKey(code))))
                .ToList();
        }

        private static void OnButtonTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is InlineConfirmBar bar)
            {
                bar.RaisePropertyChanged(nameof(EffectiveConfirmText));
                bar.RaisePropertyChanged(nameof(EffectiveCancelText));
            }
        }

        private static void OnReasonConfigurationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is InlineConfirmBar bar)
            {
                bar.RaisePropertyChanged(nameof(EffectiveReasonChoices));
                bar.RaisePropertyChanged(nameof(HasReasonChoices));
            }
        }

        private static void OnReasonInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is InlineConfirmBar bar && !string.IsNullOrEmpty(bar.ValidationMessage))
            {
                bar.ValidationMessage = string.Empty;
            }
        }

        private void RaisePropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
