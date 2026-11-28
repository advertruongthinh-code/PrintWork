using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class OrderDetailViewModel : ObservableObject
    {
        private readonly ILocalizationProvider _loc;
        private OrderDetailResponse? _detail;
        private bool _isManager;
        private bool _isOperator;
        private bool _isDirty;
        private bool _suppressDirty;
        private bool _isRefreshingMaterials;

        private IReadOnlyList<PrinterRecord> _allPrinters = Array.Empty<PrinterRecord>();
        private IReadOnlyList<SimpleCatalogRecord> _allMaterials = Array.Empty<SimpleCatalogRecord>();
        private IReadOnlyDictionary<long, List<long>> _printerMaterialMatrix = new Dictionary<long, List<long>>();

        private string _customerName = string.Empty;
        private string _performerUsername = string.Empty;
        private string _performerDisplayName = string.Empty;
        private string _receivedDate = string.Empty;
        private long? _selectedPrinterId;
        private long? _selectedMaterialId;
        private string _widthInput = string.Empty;
        private string _heightInput = string.Empty;
        private string _dimUnit = "mm";
        private string _quantityInput = "1";
        private string _notes = string.Empty;
        private string _manualFileRelPath = string.Empty;
        private string _localSmbStatusText = string.Empty;
        private string _localSmbTone = "draft";

        public OrderDetailViewModel(ILocalizationProvider loc)
        {
            _loc = loc;
            _localSmbStatusText = loc.Get(LocalizationKeys.SmbStatusIdle);
            _localSmbTone = "draft";
        }

        public ObservableCollection<SimpleCatalogRecord> CompatibleMaterials { get; } = new();
        public ObservableCollection<SelectableIdItem> PostProcessSelections { get; } = new();
        public ObservableCollection<FileVersionDisplayItem> FileVersions { get; } = new();
        public ObservableCollection<OrderEventDisplayItem> Events { get; } = new();

        public OrderDetailResponse? CurrentDetail => _detail;
        public long? OrderId => _detail?.Order.Id;
        public string OrderCode => _detail?.Order.Code ?? "-";
        public string AssigneeDisplay => _detail?.Order.AssigneeDisplayName ?? "-";

        public bool IsDirty
        {
            get => _isDirty;
            private set => SetProperty(ref _isDirty, value);
        }

        public bool HasOrder => _detail is not null;
        public bool IsDraft => _detail is not null && _detail.Order.PublishedAt is null;
        public bool IsPublished => _detail is not null && _detail.Order.PublishedAt.HasValue;
        public bool IsPending => _detail is not null && _detail.Order.Status == "pending";
        public bool IsDone => _detail is not null && _detail.Order.Status == "done";
        public bool IsCancelled => _detail is not null && _detail.Order.Status == "cancelled";

        public bool IsOfficeEditable => HasOrder && !_isOperator && IsPending;
        public bool IsPrinterEditable => IsOfficeEditable && IsDraft;
        public bool IsManualPathEditable => IsOfficeEditable && IsDraft;

        public bool CanSavePatch => IsOfficeEditable;
        public bool CanPublish => HasOrder && !_isOperator && IsPending && IsDraft;
        public bool CanDuplicate => HasOrder && !_isOperator;
        public bool CanReplaceFile => HasOrder && !_isOperator && IsPending && IsPublished;
        public bool CanChangePrinter => HasOrder && !_isOperator && IsPending && IsPublished;
        public bool CanComplete => HasOrder && IsPending && IsPublished;
        public bool CanReopen => HasOrder && !_isOperator && IsDone;
        public bool CanCancel => HasOrder && !_isOperator && !IsCancelled;
        public bool CanSoftDelete => HasOrder && !_isOperator && IsCancelled;
        public bool CanDeleteDraft => HasOrder && !_isOperator && IsDraft && IsPending && (_detail?.Order.FileVersion ?? 0) == 0;
        public bool CanOpenWorkshopFile => HasOrder && IsPublished && !string.IsNullOrWhiteSpace(_detail?.Order.FileRelPath);
        public bool CanOpenAnyFile => HasOrder && (!string.IsNullOrWhiteSpace(_detail?.Order.FileRelPath) || !string.IsNullOrWhiteSpace(_detail?.Order.DropzoneRelPath));
        public string? ThumbKey => _detail?.Order.ThumbKey;
        public int CurrentFileVersion => _detail?.Order.FileVersion ?? 0;
        public string? DropzoneRelPath => _detail?.Order.DropzoneRelPath;
        public string? FileRelPath => _detail?.Order.FileRelPath;

        public bool IsManager => _isManager;
        public bool ShowNetworkZone => _isManager && HasOrder;
        public string LastNetworkZoneLabel => _detail is null
            ? "-"
            : _loc.Get(LocalizationKeys.NetworkZoneKey(_detail.Order.LastNetworkZone));

        public bool RequiresReasonForPatch => IsPublished && !_isManager;
        public bool RequiresReasonForComplete => !_isManager && !_isOperator;
        public bool RequiresReasonForLifecycle => !_isManager;

        public string AssigneeFieldLabel => _loc.Get(LocalizationKeys.ColAssignee);
        public string PerformerFieldLabel => _loc.Get(_isOperator ? LocalizationKeys.ColPerformer : LocalizationKeys.DetailPerformerDisplay);

        public string StatusBadgeText => _detail is null
            ? "-"
            : (_detail.Order.PublishedAt is null
                ? _loc.Get(LocalizationKeys.StatusDraft)
                : _loc.Get(LocalizationKeys.OrderStatusKey(_detail.Order.Status)));

        public string StatusTone => _detail is null
            ? "draft"
            : (_detail.Order.PublishedAt is null ? "draft" : _detail.Order.Status);

        public string Ds923Text => _detail is null
            ? "-"
            : _loc.Get(LocalizationKeys.NasStateKey(_detail.NasStatus.Ds923));

        public string Ds918Text => _detail is null
            ? "-"
            : _loc.Get(LocalizationKeys.NasStateKey(_detail.NasStatus.Ds918));

        public string Ds923Tone => _detail is null
            ? "draft"
            : OrderRowItem.MapNasTone(_detail.NasStatus.Ds923);

        public string Ds918Tone => _detail is null
            ? "draft"
            : OrderRowItem.MapNasTone(_detail.NasStatus.Ds918);

        public string LocalSmbTone
        {
            get => _localSmbTone;
            private set => SetProperty(ref _localSmbTone, value);
        }

        public int FileVersionsCount => FileVersions.Count;
        public int EventsCount => Events.Count;

        public string FileVersionBadgeText => _detail is null
            ? "-"
            : (_detail.Order.PublishedAt is null || _detail.Order.FileVersion < 1
                ? _loc.Get(LocalizationKeys.StatusDraft)
                : $"V{_detail.Order.FileVersion}");

        public string FilePublishedAtText => _detail is null
            ? "-"
            : LocalizationKeys.FormatVietnamTime(_detail.Order.FilePublishedAt);

        public string NasStatusSummaryText => _detail is null
            ? "-"
            : $"DS923+: {_loc.Get(LocalizationKeys.NasStateKey(_detail.NasStatus.Ds923))} | DS918+: {_loc.Get(LocalizationKeys.NasStateKey(_detail.NasStatus.Ds918))}";

        public string CurrentFilePathDisplay => _detail is null
            ? "-"
            : (_detail.Order.FileRelPath ?? _detail.Order.DropzoneRelPath ?? "-");

        public string CustomerName
        {
            get => _customerName;
            set
            {
                if (SetProperty(ref _customerName, value))
                {
                    MarkDirty();
                }
            }
        }

        public string PerformerUsername
        {
            get => _performerUsername;
            set
            {
                if (SetProperty(ref _performerUsername, value))
                {
                    MarkDirty();
                }
            }
        }

        public string PerformerDisplayName
        {
            get => _performerDisplayName;
            set
            {
                if (SetProperty(ref _performerDisplayName, value))
                {
                    MarkDirty();
                }
            }
        }

        public string ReceivedDate
        {
            get => _receivedDate;
            set
            {
                if (SetProperty(ref _receivedDate, value))
                {
                    MarkDirty();
                }
            }
        }

        public long? SelectedPrinterId
        {
            get => _selectedPrinterId;
            set
            {
                if (SetProperty(ref _selectedPrinterId, value))
                {
                    RefreshCompatibleMaterials();
                    MarkDirty();
                }
            }
        }

        public long? SelectedMaterialId
        {
            get => _selectedMaterialId;
            set
            {
                // Ignore transient resets pushed back by WPF TwoWay ComboBox bindings while rebuilding CompatibleMaterials.
                if (_isRefreshingMaterials)
                {
                    return;
                }
                if (SetProperty(ref _selectedMaterialId, value))
                {
                    MarkDirty();
                }
            }
        }

        public string WidthInput
        {
            get => _widthInput;
            set
            {
                if (SetProperty(ref _widthInput, value))
                {
                    MarkDirty();
                    OnPropertyChanged(nameof(AreaPreviewText));
                }
            }
        }

        public string HeightInput
        {
            get => _heightInput;
            set
            {
                if (SetProperty(ref _heightInput, value))
                {
                    MarkDirty();
                    OnPropertyChanged(nameof(AreaPreviewText));
                }
            }
        }

        public string DimUnit
        {
            get => _dimUnit;
            set
            {
                string nextUnit = string.IsNullOrWhiteSpace(value) ? "mm" : value.Trim();
                string prevUnit = _dimUnit;
                if (SetProperty(ref _dimUnit, nextUnit))
                {
                    if (!_suppressDirty && !string.Equals(prevUnit, nextUnit, StringComparison.Ordinal))
                    {
                        ConvertDimensionsBetweenUnits(prevUnit, nextUnit);
                        MarkDirty();
                    }
                    OnPropertyChanged(nameof(AreaPreviewText));
                }
            }
        }

        public string QuantityInput
        {
            get => _quantityInput;
            set
            {
                if (SetProperty(ref _quantityInput, value))
                {
                    MarkDirty();
                    OnPropertyChanged(nameof(AreaPreviewText));
                }
            }
        }

        public string Notes
        {
            get => _notes;
            set
            {
                if (SetProperty(ref _notes, value))
                {
                    MarkDirty();
                }
            }
        }

        public string ManualFileRelPath
        {
            get => _manualFileRelPath;
            set
            {
                if (SetProperty(ref _manualFileRelPath, value))
                {
                    MarkDirty();
                }
            }
        }

        public string LocalSmbStatusText
        {
            get => _localSmbStatusText;
            set => SetProperty(ref _localSmbStatusText, value);
        }

        public string AreaPreviewText
        {
            get
            {
                if (!ViewModelHelpers.TryParseDimensionToMm(WidthInput, DimUnit, out long w) ||
                    !ViewModelHelpers.TryParseDimensionToMm(HeightInput, DimUnit, out long h) ||
                    !long.TryParse(QuantityInput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long q) ||
                    q <= 0)
                {
                    return "0.00 m\u00B2";
                }

                try
                {
                    long areaMm2 = checked(w * h * q);
                    return $"{(areaMm2 / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture)} m\u00B2";
                }
                catch (OverflowException)
                {
                    return "-";
                }
            }
        }

        public void SetRole(string roleCode)
        {
            _isManager = string.Equals(roleCode, "manager", StringComparison.Ordinal);
            _isOperator = string.Equals(roleCode, "operator", StringComparison.Ordinal);
            RaiseStateProperties();
        }

        public void UpdateCatalogs(
            IReadOnlyList<PrinterRecord> printers,
            IReadOnlyList<SimpleCatalogRecord> materials,
            IReadOnlyList<SimpleCatalogRecord> postProcesses,
            IReadOnlyDictionary<long, List<long>> printerMaterialMatrix)
        {
            _allPrinters = printers;
            _allMaterials = materials;
            _printerMaterialMatrix = printerMaterialMatrix;

            HashSet<long> selectedIds = _detail is null
                ? new HashSet<long>()
                : new HashSet<long>(_detail.PostProcessIds);

            bool prevSuppress = _suppressDirty;
            _suppressDirty = true;
            try
            {
                foreach (SelectableIdItem existing in PostProcessSelections)
                {
                    existing.PropertyChanged -= OnPostProcessSelectionChanged;
                }
                PostProcessSelections.Clear();
                foreach (SimpleCatalogRecord pp in postProcesses)
                {
                    if (pp.Active || selectedIds.Contains(pp.Id))
                    {
                        var item = new SelectableIdItem
                        {
                            Id = pp.Id,
                            Name = pp.Name,
                            IsSelected = selectedIds.Contains(pp.Id),
                        };
                        item.PropertyChanged += OnPostProcessSelectionChanged;
                        PostProcessSelections.Add(item);
                    }
                }

                RefreshCompatibleMaterials();
            }
            finally
            {
                _suppressDirty = prevSuppress;
            }
        }

        public void LoadDetail(OrderDetailResponse? detail)
        {
            _detail = detail;
            _suppressDirty = true;
            try
            {
                if (detail is null)
                {
                    CustomerName = string.Empty;
                    PerformerUsername = string.Empty;
                    PerformerDisplayName = string.Empty;
                    ReceivedDate = string.Empty;
                    _selectedPrinterId = null;
                    OnPropertyChanged(nameof(SelectedPrinterId));
                    _selectedMaterialId = null;
                    RefreshCompatibleMaterials();
                    OnPropertyChanged(nameof(SelectedMaterialId));
                    WidthInput = string.Empty;
                    HeightInput = string.Empty;
                    DimUnit = "mm";
                    QuantityInput = "1";
                    Notes = string.Empty;
                    ManualFileRelPath = string.Empty;
                    LocalSmbStatusText = _loc.Get(LocalizationKeys.SmbStatusIdle);
                    LocalSmbTone = "draft";
                    FileVersions.Clear();
                    Events.Clear();
                    foreach (SelectableIdItem item in PostProcessSelections)
                    {
                        item.IsSelected = false;
                    }
                    RaiseStateProperties();
                    return;
                }

                OrderRecord o = detail.Order;
                CustomerName = o.CustomerName ?? string.Empty;
                PerformerUsername = o.PerformerUsername ?? string.Empty;
                PerformerDisplayName = o.PerformerDisplayName ?? string.Empty;
                ReceivedDate = o.ReceivedDate ?? string.Empty;
                _dimUnit = string.IsNullOrWhiteSpace(o.DimUnit) ? "mm" : o.DimUnit;
                OnPropertyChanged(nameof(DimUnit));
                _selectedPrinterId = o.PrinterId;
                OnPropertyChanged(nameof(SelectedPrinterId));
                _selectedMaterialId = o.MaterialId;
                RefreshCompatibleMaterials();
                OnPropertyChanged(nameof(SelectedMaterialId));
                WidthInput = ViewModelHelpers.FormatMmInUnit(o.WidthMm, _dimUnit);
                HeightInput = ViewModelHelpers.FormatMmInUnit(o.HeightMm, _dimUnit);
                QuantityInput = o.Quantity.HasValue ? o.Quantity.Value.ToString(CultureInfo.InvariantCulture) : "1";
                Notes = o.Notes ?? string.Empty;
                ManualFileRelPath = o.PathSourceType == "manual" ? (o.FileRelPath ?? string.Empty) : string.Empty;

                var selectedPp = new HashSet<long>(detail.PostProcessIds);
                foreach (SelectableIdItem item in PostProcessSelections)
                {
                    item.IsSelected = selectedPp.Contains(item.Id);
                }

                FileVersions.Clear();
                foreach (OrderFileVersionRecord fv in detail.FileVersions)
                {
                    FileVersions.Add(new FileVersionDisplayItem(fv, _loc));
                }

                Events.Clear();
                foreach (OrderEventRecord ev in detail.Events)
                {
                    Events.Add(new OrderEventDisplayItem(ev, _loc));
                }

                if (_isOperator)
                {
                    LocalSmbStatusText = o.PublishedAt is null
                        ? _loc.Get(LocalizationKeys.SmbStatusDropzone)
                        : _loc.Get(LocalizationKeys.SmbStatusChecking);
                    LocalSmbTone = o.PublishedAt is null ? "draft" : "syncing";
                }
                else
                {
                    LocalSmbStatusText = NasStatusSummaryText;
                    LocalSmbTone = OrderRowItem.MapNasTone(detail.NasStatus.Ds918);
                }

                RaiseStateProperties();
            }
            finally
            {
                _suppressDirty = false;
                IsDirty = false;
            }
        }

        public void SetLocalSmbResult(LocalSmbCheckResult result)
        {
            LocalSmbStatusText = result switch
            {
                LocalSmbCheckResult.Exists => _loc.Get(LocalizationKeys.SmbStatusExists),
                LocalSmbCheckResult.Missing => _loc.Get(LocalizationKeys.SmbStatusMissing),
                LocalSmbCheckResult.TimedOut => _loc.Get(LocalizationKeys.SmbStatusTimedOut),
                LocalSmbCheckResult.Unverified => _loc.Get(LocalizationKeys.SmbStatusUnverified),
                _ => _loc.Get(LocalizationKeys.SmbStatusInvalidPath),
            };
            LocalSmbTone = result switch
            {
                LocalSmbCheckResult.Exists => "done",
                LocalSmbCheckResult.Missing => "cancelled",
                LocalSmbCheckResult.TimedOut or LocalSmbCheckResult.Unverified => "syncing",
                _ => "cancelled",
            };
        }

        public OrderPatchRequest? BuildPatchRequest(string? reasonCode, string? reasonText, out string? validationError)
        {
            validationError = null;
            if (_detail is null)
            {
                return null;
            }

            long? widthMm = null;
            if (!string.IsNullOrWhiteSpace(WidthInput))
            {
                if (!ViewModelHelpers.TryParseDimensionToMm(WidthInput, DimUnit, out long w))
                {
                    validationError = _loc.Get(LocalizationKeys.MsgInvalidNumber);
                    return null;
                }
                widthMm = w;
            }

            long? heightMm = null;
            if (!string.IsNullOrWhiteSpace(HeightInput))
            {
                if (!ViewModelHelpers.TryParseDimensionToMm(HeightInput, DimUnit, out long h))
                {
                    validationError = _loc.Get(LocalizationKeys.MsgInvalidNumber);
                    return null;
                }
                heightMm = h;
            }

            long? qty = null;
            if (!string.IsNullOrWhiteSpace(QuantityInput))
            {
                if (!long.TryParse(QuantityInput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long q) || q <= 0)
                {
                    validationError = _loc.Get(LocalizationKeys.MsgInvalidNumber);
                    return null;
                }
                qty = q;
            }

            // Never send printer_id after publish; Rust enforces ChangePrinter via its dedicated route.
            long? printerIdToSend = IsPublished ? null : SelectedPrinterId;
            string? manualPathToSend = IsDraft && !string.IsNullOrWhiteSpace(ManualFileRelPath)
                ? ManualFileRelPath.Trim()
                : null;

            return new OrderPatchRequest
            {
                ExpectedRevision = _detail.Order.Revision,
                CustomerName = CustomerName.Trim(),
                PerformerUsername = PerformerUsername.Trim(),
                PerformerDisplayName = string.IsNullOrWhiteSpace(PerformerDisplayName)
                    ? PerformerUsername.Trim()
                    : PerformerDisplayName.Trim(),
                ReceivedDate = ReceivedDate.Trim(),
                PrinterId = printerIdToSend,
                MaterialId = SelectedMaterialId,
                WidthMm = widthMm,
                HeightMm = heightMm,
                Quantity = qty,
                DimUnit = DimUnit,
                AreaUnit = "m2",
                ManualFileRelPath = manualPathToSend,
                Notes = Notes.Trim(),
                PostProcessIds = PostProcessSelections.Where(p => p.IsSelected).Select(p => p.Id).ToList(),
                ReasonCode = reasonCode,
                ReasonText = reasonText,
            };
        }

        private void OnPostProcessSelectionChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SelectableIdItem.IsSelected))
            {
                MarkDirty();
            }
        }

        private void ConvertDimensionsBetweenUnits(string prevUnit, string nextUnit)
        {
            if (ViewModelHelpers.TryParseDimensionToMm(WidthInput, prevUnit, out long wMm))
            {
                _widthInput = ViewModelHelpers.FormatMmInUnit(wMm, nextUnit);
                OnPropertyChanged(nameof(WidthInput));
            }
            if (ViewModelHelpers.TryParseDimensionToMm(HeightInput, prevUnit, out long hMm))
            {
                _heightInput = ViewModelHelpers.FormatMmInUnit(hMm, nextUnit);
                OnPropertyChanged(nameof(HeightInput));
            }
        }

        private void RefreshCompatibleMaterials()
        {
            long? curMat = _selectedMaterialId;
            List<long>? compatIds = null;
            bool hasPrinterMatrix = SelectedPrinterId.HasValue &&
                _printerMaterialMatrix.TryGetValue(SelectedPrinterId.Value, out compatIds);

            _isRefreshingMaterials = true;
            try
            {
                CompatibleMaterials.Clear();
                foreach (SimpleCatalogRecord mat in _allMaterials)
                {
                    bool allowed = !hasPrinterMatrix || (compatIds is not null && compatIds.Contains(mat.Id));
                    if ((mat.Active && allowed) || (_suppressDirty && curMat == mat.Id))
                    {
                        CompatibleMaterials.Add(mat);
                    }
                }
            }
            finally
            {
                _isRefreshingMaterials = false;
            }

            if (!_suppressDirty && curMat.HasValue && !CompatibleMaterials.Any(m => m.Id == curMat.Value))
            {
                _selectedMaterialId = null;
            }
            else
            {
                _selectedMaterialId = curMat;
            }
            OnPropertyChanged(nameof(SelectedMaterialId));
        }

        private void MarkDirty()
        {
            if (!_suppressDirty)
            {
                IsDirty = true;
            }
        }

        private void RaiseStateProperties()
        {
            OnPropertyChanged(nameof(OrderId));
            OnPropertyChanged(nameof(OrderCode));
            OnPropertyChanged(nameof(AssigneeDisplay));
            OnPropertyChanged(nameof(AssigneeFieldLabel));
            OnPropertyChanged(nameof(PerformerFieldLabel));
            OnPropertyChanged(nameof(HasOrder));
            OnPropertyChanged(nameof(IsDraft));
            OnPropertyChanged(nameof(IsPublished));
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(IsDone));
            OnPropertyChanged(nameof(IsCancelled));
            OnPropertyChanged(nameof(IsOfficeEditable));
            OnPropertyChanged(nameof(IsPrinterEditable));
            OnPropertyChanged(nameof(IsManualPathEditable));
            OnPropertyChanged(nameof(CanSavePatch));
            OnPropertyChanged(nameof(CanPublish));
            OnPropertyChanged(nameof(CanDuplicate));
            OnPropertyChanged(nameof(CanReplaceFile));
            OnPropertyChanged(nameof(CanChangePrinter));
            OnPropertyChanged(nameof(CanComplete));
            OnPropertyChanged(nameof(CanReopen));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanSoftDelete));
            OnPropertyChanged(nameof(CanDeleteDraft));
            OnPropertyChanged(nameof(CanOpenWorkshopFile));
            OnPropertyChanged(nameof(CanOpenAnyFile));
            OnPropertyChanged(nameof(ThumbKey));
            OnPropertyChanged(nameof(CurrentFileVersion));
            OnPropertyChanged(nameof(DropzoneRelPath));
            OnPropertyChanged(nameof(FileRelPath));
            OnPropertyChanged(nameof(IsManager));
            OnPropertyChanged(nameof(ShowNetworkZone));
            OnPropertyChanged(nameof(LastNetworkZoneLabel));
            OnPropertyChanged(nameof(RequiresReasonForPatch));
            OnPropertyChanged(nameof(RequiresReasonForComplete));
            OnPropertyChanged(nameof(RequiresReasonForLifecycle));
            OnPropertyChanged(nameof(StatusBadgeText));
            OnPropertyChanged(nameof(StatusTone));
            OnPropertyChanged(nameof(FileVersionBadgeText));
            OnPropertyChanged(nameof(FilePublishedAtText));
            OnPropertyChanged(nameof(NasStatusSummaryText));
            OnPropertyChanged(nameof(Ds923Text));
            OnPropertyChanged(nameof(Ds918Text));
            OnPropertyChanged(nameof(Ds923Tone));
            OnPropertyChanged(nameof(Ds918Tone));
            OnPropertyChanged(nameof(FileVersionsCount));
            OnPropertyChanged(nameof(EventsCount));
            OnPropertyChanged(nameof(CurrentFilePathDisplay));
            OnPropertyChanged(nameof(AreaPreviewText));
        }
    }
}
