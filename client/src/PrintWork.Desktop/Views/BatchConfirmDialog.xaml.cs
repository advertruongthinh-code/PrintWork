using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public enum BatchDialogMode
    {
        Publish,
        Complete,
        Reopen,
        Cancel,
        DeleteDrafts,
        SoftDelete,
        Duplicate,
        ChangePrinter,
        FillDrafts,
        AssignPerformer,
        EditCustomer,
        EditReceivedDate,
        EditMaterialPostProcess,
        EditNotes,
        RevokeSessions,
    }

    public sealed class BatchDialogRowModel
    {
        public long ItemId { get; set; }
        public string OrderCode { get; set; } = string.Empty;
        public string CustomerName { get; set; } = "-";
        public string FileVersionBadge { get; set; } = string.Empty;
        public string StatusText { get; set; } = string.Empty;
        public string StatusTone { get; set; } = "pending";
        public bool IsHidden { get; set; }
        public bool HasVersionChange { get; set; }
        public bool HasFileWarning { get; set; }
        public StagedOrderSnapshot Snapshot { get; set; } = new();
    }

    public sealed class BatchPostProcessChoice
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsSelected { get; set; }
    }

    public sealed class BatchConfirmResult
    {
        public List<StagedOrderSnapshot> ConfirmedSnapshots { get; set; } = new();
        public List<long> ConfirmedSessionIds { get; set; } = new();
        public string? CustomerName { get; set; }
        public string? PerformerUsername { get; set; }
        public string? PerformerDisplayName { get; set; }
        public string? ReceivedDate { get; set; }
        public long? PrinterId { get; set; }
        public long? MaterialId { get; set; }
        public List<long>? PostProcessIds { get; set; }
        public string? PostProcessMode { get; set; }
        public string? Notes { get; set; }
        public string? NotesMode { get; set; }
        public string? ReasonCode { get; set; }
        public string? ReasonText { get; set; }
    }

    public partial class BatchConfirmDialog : Window
    {
        private readonly BatchDialogMode _mode;
        private readonly bool _requireReason;
        private readonly string _titleLabel;
        private readonly ILocalizationProvider _loc = DesktopLocalizationProvider.Instance;
        private readonly ObservableCollection<BatchDialogRowModel> _rows = new();
        private readonly List<BatchPostProcessChoice> _ppChoices = new();
        private readonly List<RecentPerformerEntry> _recentPerformers = new();

        public BatchConfirmResult? Result { get; private set; }

        public BatchConfirmDialog(
            BatchDialogMode mode,
            string titleLabel,
            IReadOnlyList<OrderRowItem> stagedRows,
            bool requireReason,
            IReadOnlyList<PrinterRecord> activePrinters,
            IReadOnlyList<SimpleCatalogRecord> activeMaterials,
            IReadOnlyList<SimpleCatalogRecord> postProcesses,
            IReadOnlyList<RecentPerformerEntry> recentPerformers,
            IReadOnlyCollection<StagedOrderSnapshot>? stagedSnapshots = null,
            Func<OrderRowItem, bool>? isHidden = null,
            IReadOnlyDictionary<long, string>? workshopFileStates = null,
            int unavailableCount = 0)
        {
            InitializeComponent();
            _mode = mode;
            _requireReason = requireReason;
            _titleLabel = titleLabel;
            _recentPerformers = recentPerformers.ToList();

            var originals = stagedSnapshots?.ToDictionary(s => s.OrderId);
            int excludedPublished = 0;
            foreach (OrderRowItem row in stagedRows)
            {
                if (mode == BatchDialogMode.FillDrafts && !row.IsDraft)
                {
                    excludedPublished++;
                    continue;
                }
                StagedOrderSnapshot? original = null;
                originals?.TryGetValue(row.Id, out original);
                string? fileState = null;
                workshopFileStates?.TryGetValue(row.Id, out fileState);
                _rows.Add(new BatchDialogRowModel
                {
                    ItemId = row.Id,
                    OrderCode = row.Code,
                    CustomerName = row.CustomerName,
                    FileVersionBadge = row.FileVersionBadge,
                    StatusText = fileState is null ? row.StatusText : _loc.Get(LocalizationKeys.NasStateKey(fileState)),
                    StatusTone = fileState switch
                    {
                        "ready" => "done",
                        "syncing" => "syncing",
                        null => row.StatusTone,
                        _ => "conflict",
                    },
                    IsHidden = isHidden?.Invoke(row) == true,
                    HasFileWarning = fileState is not null && fileState != "ready",
                    HasVersionChange = original is not null &&
                        (original.CheckedRevision != row.Revision || original.CheckedFileVersion != row.FileVersion ||
                         original.CheckedManualGeneration != row.Source.FileGeneration),
                    Snapshot = new StagedOrderSnapshot
                    {
                        OrderId = row.Id,
                        OrderCode = row.Code,
                        CheckedRevision = row.Revision,
                        CheckedFileVersion = row.FileVersion,
                        CheckedManualGeneration = row.Source.FileGeneration,
                    },
                });
            }

            ItemsList.ItemsSource = _rows;
            var notices = new List<string>();
            if (excludedPublished > 0)
            {
                notices.Add(_loc.Format(LocalizationKeys.BatchExcludedPublishedFormat, excludedPublished));
            }
            if (unavailableCount > 0)
            {
                notices.Add(_loc.Format(LocalizationKeys.BatchExcludedUnavailableFormat, unavailableCount));
            }
            ExcludedNoticeText.Text = string.Join(Environment.NewLine, notices);
            ExcludedNoticeText.Visibility = notices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            ConfigureInputs(activePrinters, activeMaterials, postProcesses);
            RefreshSelectionSummary();
        }

        public BatchConfirmDialog(string titleLabel, IReadOnlyList<SessionDisplayItem> sessions)
        {
            InitializeComponent();
            _mode = BatchDialogMode.RevokeSessions;
            _titleLabel = titleLabel;
            foreach (SessionDisplayItem session in sessions)
            {
                _rows.Add(new BatchDialogRowModel
                {
                    ItemId = session.Id,
                    OrderCode = $"#{session.Id}",
                    CustomerName = session.Username,
                    FileVersionBadge = session.DeviceId,
                    StatusText = session.StatusText,
                    StatusTone = session.StatusTone,
                });
            }
            ItemsList.ItemsSource = _rows;
            RefreshSelectionSummary();
        }

        private void ConfigureInputs(
            IReadOnlyList<PrinterRecord> activePrinters,
            IReadOnlyList<SimpleCatalogRecord> activeMaterials,
            IReadOnlyList<SimpleCatalogRecord> postProcesses)
        {
            PrinterComboBox.ItemsSource = activePrinters;
            if (activePrinters.Count > 0)
            {
                PrinterComboBox.SelectedIndex = 0;
            }
            MaterialComboBox.ItemsSource = activeMaterials;
            if (activeMaterials.Count > 0)
            {
                MaterialComboBox.SelectedIndex = 0;
            }
            PerformerComboBox.ItemsSource = _recentPerformers;
            foreach (SimpleCatalogRecord pp in postProcesses)
            {
                _ppChoices.Add(new BatchPostProcessChoice { Id = pp.Id, Name = pp.Name });
            }
            PostProcessChecks.ItemsSource = _ppChoices;
            ReceivedDatePicker.SelectedDate = DateTimeOffset.UtcNow.ToOffset(FilterValueHelper.VietnamOffset).Date;

            if (_requireReason)
            {
                ReasonPanel.Visibility = Visibility.Visible;
                ReasonCodeCombo.ItemsSource = ServerCodes.SelectableReasonCodes
                    .Select(c => new ReasonChoice(c, _loc.Get(LocalizationKeys.ReasonKey(c))))
                    .ToList();
            }

            bool isFillDrafts = _mode == BatchDialogMode.FillDrafts;
            ApplyCustomerCheck.Visibility = isFillDrafts ? Visibility.Visible : Visibility.Collapsed;
            ApplyPerformerCheck.Visibility = isFillDrafts ? Visibility.Visible : Visibility.Collapsed;
            ApplyReceivedDateCheck.Visibility = isFillDrafts ? Visibility.Visible : Visibility.Collapsed;
            ApplyPrinterCheck.Visibility = isFillDrafts ? Visibility.Visible : Visibility.Collapsed;
            ApplyMaterialCheck.Visibility = isFillDrafts ? Visibility.Visible : Visibility.Collapsed;
            ApplyPostProcessCheck.Visibility = isFillDrafts ? Visibility.Visible : Visibility.Collapsed;
            ApplyNotesCheck.Visibility = isFillDrafts ? Visibility.Visible : Visibility.Collapsed;

            switch (_mode)
            {
                case BatchDialogMode.FillDrafts:
                    CustomerPanel.Visibility = Visibility.Visible;
                    PerformerPanel.Visibility = Visibility.Visible;
                    ReceivedDatePanel.Visibility = Visibility.Visible;
                    PrinterPanel.Visibility = Visibility.Visible;
                    MaterialPanel.Visibility = Visibility.Visible;
                    PostProcessPanel.Visibility = Visibility.Visible;
                    NotesPanel.Visibility = Visibility.Visible;
                    ApplyCustomerCheck.IsChecked = false;
                    ApplyPerformerCheck.IsChecked = false;
                    ApplyReceivedDateCheck.IsChecked = false;
                    ApplyPrinterCheck.IsChecked = false;
                    ApplyMaterialCheck.IsChecked = false;
                    ApplyPostProcessCheck.IsChecked = false;
                    ApplyNotesCheck.IsChecked = false;
                    break;
                case BatchDialogMode.AssignPerformer:
                    PerformerPanel.Visibility = Visibility.Visible;
                    break;
                case BatchDialogMode.EditCustomer:
                    CustomerPanel.Visibility = Visibility.Visible;
                    break;
                case BatchDialogMode.EditReceivedDate:
                    ReceivedDatePanel.Visibility = Visibility.Visible;
                    break;
                case BatchDialogMode.Duplicate:
                    ReceivedDatePanel.Visibility = Visibility.Visible;
                    KeepSourceDateCheck.Visibility = Visibility.Visible;
                    break;
                case BatchDialogMode.ChangePrinter:
                    PrinterPanel.Visibility = Visibility.Visible;
                    break;
                case BatchDialogMode.EditMaterialPostProcess:
                    MaterialPanel.Visibility = Visibility.Visible;
                    PostProcessPanel.Visibility = Visibility.Visible;
                    ApplyMaterialCheck.Visibility = Visibility.Visible;
                    ApplyPostProcessCheck.Visibility = Visibility.Visible;
                    ApplyMaterialCheck.IsChecked = false;
                    ApplyPostProcessCheck.IsChecked = false;
                    MaterialComboBox.SelectedIndex = -1;
                    break;
                case BatchDialogMode.EditNotes:
                    NotesPanel.Visibility = Visibility.Visible;
                    break;
            }
        }

        private void OnRemoveItemClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is long id)
            {
                BatchDialogRowModel? found = _rows.FirstOrDefault(r => r.ItemId == id);
                if (found is not null)
                {
                    _rows.Remove(found);
                    RefreshSelectionSummary();
                }
            }
        }

        private void RefreshSelectionSummary()
        {
            Title = _loc.Format(LocalizationKeys.BatchDialogTitleFormat, _titleLabel, _rows.Count);
            TitleHeaderText.Text = Title;
            int hiddenCount = _rows.Count(r => r.IsHidden);
            HiddenNoticeText.Text = _loc.Format(LocalizationKeys.BatchHiddenCountFormat, hiddenCount);
            HiddenNoticeText.Visibility = hiddenCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            VersionWarningCheckBox.Visibility = _rows.Any(r => r.HasVersionChange) ? Visibility.Visible : Visibility.Collapsed;
            PrintedWarningCheckBox.Visibility = _rows.Any(r => r.HasFileWarning) ? Visibility.Visible : Visibility.Collapsed;
            UpdateConfirmEnabled();
        }

        private void OnWarningCheckChanged(object sender, RoutedEventArgs e) => UpdateConfirmEnabled();

        private void UpdateConfirmEnabled()
        {
            ConfirmBtn.IsEnabled = _rows.Count > 0 &&
                (VersionWarningCheckBox.Visibility != Visibility.Visible || VersionWarningCheckBox.IsChecked == true) &&
                (PrintedWarningCheckBox.Visibility != Visibility.Visible || PrintedWarningCheckBox.IsChecked == true);
        }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            ValidationErrorText.Visibility = Visibility.Collapsed;
            var res = new BatchConfirmResult
            {
                ConfirmedSnapshots = _mode != BatchDialogMode.RevokeSessions ? _rows.Select(r => r.Snapshot).ToList() : new(),
                ConfirmedSessionIds = _mode == BatchDialogMode.RevokeSessions ? _rows.Select(r => r.ItemId).ToList() : new(),
            };

            if (ReasonPanel.Visibility == Visibility.Visible)
            {
                res.ReasonCode = ReasonCodeCombo.SelectedValue as string;
                res.ReasonText = string.IsNullOrWhiteSpace(ReasonTextBox.Text) ? null : ReasonTextBox.Text.Trim();
                if (res.ReasonCode is null || (res.ReasonCode == "custom" && res.ReasonText is null))
                {
                    ShowError(_loc.Get(LocalizationKeys.DialogReasonRequired));
                    return;
                }
            }

            if (CustomerPanel.Visibility == Visibility.Visible && ApplyCustomerCheck.IsChecked == true)
            {
                string c = CustomerTextBox.Text.Trim();
                if (c.Length == 0 || c.Length > 200)
                {
                    ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                    return;
                }
                res.CustomerName = c;
            }

            if (PerformerPanel.Visibility == Visibility.Visible && ApplyPerformerCheck.IsChecked == true)
            {
                if (PerformerComboBox.SelectedItem is RecentPerformerEntry entry)
                {
                    res.PerformerUsername = entry.Username;
                    res.PerformerDisplayName = entry.DisplayName;
                }
                else
                {
                    string raw = PerformerComboBox.Text.Trim();
                    if (string.IsNullOrEmpty(raw))
                    {
                        ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                        return;
                    }
                    RecentPerformerEntry? match = _recentPerformers.FirstOrDefault(r =>
                        string.Equals(r.Username, raw, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(r.DisplayName, raw, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(r.DisplayLabel, raw, StringComparison.OrdinalIgnoreCase));
                    res.PerformerUsername = match?.Username ?? raw;
                    res.PerformerDisplayName = match?.DisplayName ?? raw;
                }
            }

            if (ReceivedDatePanel.Visibility == Visibility.Visible && ApplyReceivedDateCheck.IsChecked == true)
            {
                if (KeepSourceDateCheck.Visibility == Visibility.Visible && KeepSourceDateCheck.IsChecked == true)
                {
                    res.ReceivedDate = null;
                }
                else if (ReceivedDatePicker.SelectedDate is DateTime dt)
                {
                    res.ReceivedDate = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
                else
                {
                    ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                    return;
                }
            }

            if (PrinterPanel.Visibility == Visibility.Visible && ApplyPrinterCheck.IsChecked == true)
            {
                if (PrinterComboBox.SelectedValue is not long pid)
                {
                    ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                    return;
                }
                res.PrinterId = pid;
            }

            if (MaterialPanel.Visibility == Visibility.Visible && ApplyMaterialCheck.IsChecked == true)
            {
                if (MaterialComboBox.SelectedValue is not long mid)
                {
                    ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                    return;
                }
                res.MaterialId = mid;
            }

            if (PostProcessPanel.Visibility == Visibility.Visible && ApplyPostProcessCheck.IsChecked == true)
            {
                res.PostProcessIds = _ppChoices.Where(p => p.IsSelected).Select(p => p.Id).ToList();
                res.PostProcessMode = PpModeAddRadio.IsChecked == true
                    ? "add"
                    : (PpModeRemoveRadio.IsChecked == true ? "remove" : "replace");
                if (res.PostProcessMode != "replace" && res.PostProcessIds.Count == 0)
                {
                    ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                    return;
                }
            }

            if (NotesPanel.Visibility == Visibility.Visible && ApplyNotesCheck.IsChecked == true)
            {
                res.NotesMode = NotesModeReplaceRadio.IsChecked == true ? "replace" : "append";
                string n = NotesTextBox.Text.Trim();
                if (res.NotesMode == "append" && n.Length == 0)
                {
                    ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                    return;
                }
                res.Notes = n;
            }

            bool noMaterialsOrFinishing = res.MaterialId is null && res.PostProcessIds is null;
            bool noDraftFields = res.CustomerName is null && res.PerformerUsername is null &&
                res.ReceivedDate is null && res.PrinterId is null && res.Notes is null;
            if (noMaterialsOrFinishing && (_mode == BatchDialogMode.EditMaterialPostProcess ||
                (_mode == BatchDialogMode.FillDrafts && noDraftFields)))
            {
                ShowError(_loc.Get(LocalizationKeys.ErrorKey("validation_failed")));
                return;
            }
            Result = res;
            DialogResult = true;
        }

        private void ShowError(string msg)
        {
            ValidationErrorText.Text = msg;
            ValidationErrorText.Visibility = Visibility.Visible;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private sealed class ReasonChoice
        {
            public ReasonChoice(string code, string label)
            {
                Code = code;
                Label = label;
            }

            public string Code { get; }
            public string Label { get; }
        }
    }
}
