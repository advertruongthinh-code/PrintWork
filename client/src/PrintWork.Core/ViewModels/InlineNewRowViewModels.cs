using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class InlineNewOrderViewModel : ObservableObject
    {
        private static readonly Regex PerformerParenRegex = new(
            @"^(.*)\(([^()\s]+)\)\s*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly CatalogStore _catalogStore;
        private readonly LocalConfigStore _configStore;
        private readonly ILocalizationProvider _loc;
        private readonly Func<DateTimeOffset> _clock;

        private bool _isOpen;
        private bool _isSubmitting;
        private string _validationError = string.Empty;
        private string _invalidFieldKey = string.Empty;
        private string _receivedDateText = string.Empty;
        private string _customerName = string.Empty;
        private long? _selectedPrinterId;
        private long? _selectedMaterialId;
        private string _performerInput = string.Empty;

        public InlineNewOrderViewModel(
            CatalogStore catalogStore,
            LocalConfigStore configStore,
            ILocalizationProvider loc,
            Func<DateTimeOffset>? clock = null)
        {
            _catalogStore = catalogStore ?? throw new ArgumentNullException(nameof(catalogStore));
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _catalogStore.CatalogsChanged += (_, _) => SyncCatalogChoices();
            SyncCatalogChoices();
        }

        public ObservableCollection<PrinterRecord> ActivePrinters { get; } = new();
        public ObservableCollection<SimpleCatalogRecord> FilteredMaterials { get; } = new();
        public ObservableCollection<RecentPerformerEntry> RecentPerformers { get; } = new();

        public bool IsOpen
        {
            get => _isOpen;
            private set => SetProperty(ref _isOpen, value);
        }

        public bool IsSubmitting
        {
            get => _isSubmitting;
            private set => SetProperty(ref _isSubmitting, value);
        }

        public string ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrWhiteSpace(_validationError);

        public string InvalidFieldKey
        {
            get => _invalidFieldKey;
            private set => SetProperty(ref _invalidFieldKey, value);
        }

        public string ReceivedDateText
        {
            get => _receivedDateText;
            set => SetProperty(ref _receivedDateText, value ?? string.Empty);
        }

        public string CustomerName
        {
            get => _customerName;
            set => SetProperty(ref _customerName, value ?? string.Empty);
        }

        public long? SelectedPrinterId
        {
            get => _selectedPrinterId;
            set
            {
                if (SetProperty(ref _selectedPrinterId, value))
                {
                    RefreshFilteredMaterials();
                }
            }
        }

        public long? SelectedMaterialId
        {
            get => _selectedMaterialId;
            set => SetProperty(ref _selectedMaterialId, value);
        }

        public string PerformerInput
        {
            get => _performerInput;
            set => SetProperty(ref _performerInput, value ?? string.Empty);
        }

        public void Open()
        {
            SyncCatalogChoices();
            ReloadRecentPerformers();
            if (string.IsNullOrWhiteSpace(_receivedDateText))
            {
                ReceivedDateText = _clock().ToOffset(FilterValueHelper.VietnamOffset).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            }
            ValidationError = string.Empty;
            InvalidFieldKey = string.Empty;
            IsOpen = true;
        }

        public void CancelAndCollapse()
        {
            ReceivedDateText = string.Empty;
            CustomerName = string.Empty;
            SelectedPrinterId = null;
            SelectedMaterialId = null;
            PerformerInput = string.Empty;
            ValidationError = string.Empty;
            InvalidFieldKey = string.Empty;
            IsOpen = false;
        }

        public static (string? Username, string? DisplayName) ParsePerformer(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return (null, null);
            }

            string trimmed = raw!.Trim();
            Match m = PerformerParenRegex.Match(trimmed);
            if (m.Success)
            {
                string username = m.Groups[2].Value.Trim();
                string rawDisplay = m.Groups[1].Value.Trim();
                string displayName = rawDisplay.Length > 0 ? rawDisplay : username;
                return (username, displayName);
            }

            return (trimmed, trimmed);
        }

        public bool TryBuildRequest(out CreateManualOrderRequest? request, out string errorMessage, out string invalidFieldKey)
        {
            request = null;
            errorMessage = string.Empty;
            invalidFieldKey = string.Empty;

            if (string.IsNullOrWhiteSpace(_customerName))
            {
                errorMessage = _loc.Get(LocalizationKeys.NewRecordCustomerRequired);
                invalidFieldKey = "Customer";
                return false;
            }

            string normalizedDate;
            if (string.IsNullOrWhiteSpace(_receivedDateText))
            {
                normalizedDate = _clock().ToOffset(FilterValueHelper.VietnamOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else if (FilterValueHelper.TryParseVietnamDate(_receivedDateText, out DateTimeOffset parsedDate, out bool hasTime) && !hasTime)
            {
                normalizedDate = parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            else
            {
                errorMessage = _loc.Get(LocalizationKeys.NewRecordReceivedDateInvalid);
                invalidFieldKey = "ReceivedDate";
                return false;
            }

            (string? performerUser, string? performerDisplay) = ParsePerformer(_performerInput);
            if (!string.IsNullOrEmpty(performerUser))
            {
                string trimmedPerformer = _performerInput.Trim();
                RecentPerformerEntry? matched = RecentPerformers.FirstOrDefault(r =>
                    string.Equals(r.DisplayLabel, trimmedPerformer, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.DisplayName, trimmedPerformer, StringComparison.OrdinalIgnoreCase));
                if (matched is not null && !string.IsNullOrWhiteSpace(matched.Username))
                {
                    performerUser = matched.Username;
                    performerDisplay = string.IsNullOrWhiteSpace(matched.DisplayName) ? matched.Username : matched.DisplayName;
                }
            }
            request = new CreateManualOrderRequest
            {
                CustomerName = _customerName.Trim(),
                ReceivedDate = normalizedDate,
                PrinterId = _selectedPrinterId,
                MaterialId = _selectedMaterialId,
                PerformerUsername = performerUser,
                PerformerDisplayName = performerDisplay,
            };
            return true;
        }

        public async Task<OrderDetailResponse?> SubmitAsync(
            Func<CreateManualOrderRequest, CancellationToken, Task<OrderDetailResponse?>> submitCallback,
            CancellationToken ct = default)
        {
            if (submitCallback is null)
            {
                throw new ArgumentNullException(nameof(submitCallback));
            }
            if (IsSubmitting)
            {
                return null;
            }

            if (!TryBuildRequest(out CreateManualOrderRequest? request, out string errorMsg, out string invalidField) || request is null)
            {
                ValidationError = errorMsg;
                InvalidFieldKey = invalidField;
                return null;
            }

            IsSubmitting = true;
            ValidationError = string.Empty;
            InvalidFieldKey = string.Empty;
            try
            {
                OrderDetailResponse? created = await submitCallback(request, ct);
                if (created is null)
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(request.PerformerUsername))
                {
                    _configStore.AddRecentPerformer(
                        request.PerformerUsername!,
                        request.PerformerDisplayName ?? request.PerformerUsername!);
                    ReloadRecentPerformers();
                }

                CancelAndCollapse();
                return created;
            }
            catch (Exception ex)
            {
                ValidationError = ViewModelHelpers.TranslateException(ex, _loc);
                return null;
            }
            finally
            {
                IsSubmitting = false;
            }
        }

        public void SyncCatalogChoices()
        {
            ActivePrinters.Clear();
            foreach (PrinterRecord p in _catalogStore.Printers)
            {
                if (p.Active)
                {
                    ActivePrinters.Add(p);
                }
            }

            if (_selectedPrinterId.HasValue && ActivePrinters.All(p => p.Id != _selectedPrinterId.Value))
            {
                SelectedPrinterId = null;
            }
            else
            {
                RefreshFilteredMaterials();
            }
        }

        private void RefreshFilteredMaterials()
        {
            FilteredMaterials.Clear();
            IReadOnlyList<long>? compatIds = null;
            if (_selectedPrinterId.HasValue &&
                _catalogStore.PrinterMaterials.TryGetValue(_selectedPrinterId.Value, out IReadOnlyList<long>? ids))
            {
                compatIds = ids;
            }

            HashSet<long>? allowed = compatIds is null ? null : new HashSet<long>(compatIds);
            foreach (SimpleCatalogRecord m in _catalogStore.Materials)
            {
                if (!m.Active)
                {
                    continue;
                }
                if (allowed is not null && !allowed.Contains(m.Id))
                {
                    continue;
                }
                FilteredMaterials.Add(m);
            }

            if (_selectedMaterialId.HasValue && FilteredMaterials.All(m => m.Id != _selectedMaterialId.Value))
            {
                SelectedMaterialId = null;
            }
        }

        private void ReloadRecentPerformers()
        {
            RecentPerformers.Clear();
            UiPreferences prefs = _configStore.LoadUiPreferences();
            foreach (RecentPerformerEntry entry in prefs.RecentPerformers)
            {
                RecentPerformers.Add(entry);
            }
        }
    }

    public sealed class InlineNewPrinterViewModel : ObservableObject
    {
        private static readonly Regex CodeRegex = new("^[A-Za-z0-9_-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly CatalogStore _catalogStore;
        private readonly ILocalizationProvider _loc;

        private bool _isOpen;
        private bool _isSubmitting;
        private string _code = string.Empty;
        private string _name = string.Empty;
        private string _maxWidthMmText = string.Empty;
        private string _validationError = string.Empty;
        private string _invalidFieldKey = string.Empty;

        public InlineNewPrinterViewModel(CatalogStore catalogStore, ILocalizationProvider loc)
        {
            _catalogStore = catalogStore ?? throw new ArgumentNullException(nameof(catalogStore));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
        }

        public bool IsOpen
        {
            get => _isOpen;
            private set => SetProperty(ref _isOpen, value);
        }

        public bool IsSubmitting
        {
            get => _isSubmitting;
            private set => SetProperty(ref _isSubmitting, value);
        }

        public string Code
        {
            get => _code;
            set => SetProperty(ref _code, value ?? string.Empty);
        }

        public string Name
        {
            get => _name;
            set => SetProperty(ref _name, value ?? string.Empty);
        }

        public string MaxWidthMmText
        {
            get => _maxWidthMmText;
            set => SetProperty(ref _maxWidthMmText, value ?? string.Empty);
        }

        public string ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrWhiteSpace(_validationError);

        public string InvalidFieldKey
        {
            get => _invalidFieldKey;
            private set => SetProperty(ref _invalidFieldKey, value);
        }

        public void Open()
        {
            ValidationError = string.Empty;
            InvalidFieldKey = string.Empty;
            IsOpen = true;
        }

        public void CancelAndCollapse()
        {
            Code = string.Empty;
            Name = string.Empty;
            MaxWidthMmText = string.Empty;
            ValidationError = string.Empty;
            InvalidFieldKey = string.Empty;
            IsOpen = false;
        }

        public bool TryBuildPayload(out CreateCatalogPayload? payload, out string errorMsg, out string invalidFieldKey)
        {
            payload = null;
            errorMsg = string.Empty;
            invalidFieldKey = string.Empty;

            string trimmedCode = _code.Trim();
            if (trimmedCode.Length == 0 || !CodeRegex.IsMatch(trimmedCode))
            {
                errorMsg = _loc.Get(LocalizationKeys.NewRecordCodeRequired);
                invalidFieldKey = "Code";
                return false;
            }

            string trimmedName = _name.Trim();
            if (trimmedName.Length == 0)
            {
                errorMsg = _loc.Get(LocalizationKeys.NewRecordNameRequired);
                invalidFieldKey = "Name";
                return false;
            }

            if (!uint.TryParse(_maxWidthMmText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint maxW) ||
                maxW < 1 ||
                maxW > 100_000)
            {
                errorMsg = _loc.Get(LocalizationKeys.NewRecordMaxWidthInvalid);
                invalidFieldKey = "MaxWidthMm";
                return false;
            }

            long maxSort = _catalogStore.Printers.Count > 0
                ? _catalogStore.Printers.Max(p => p.SortOrder)
                : 0;
            payload = new CreateCatalogPayload
            {
                Code = trimmedCode,
                Name = trimmedName,
                MaxWidthMm = maxW,
                SortOrder = maxSort + 10,
            };
            return true;
        }

        public async Task<PrinterRecord?> SubmitAsync(
            Func<CreateCatalogPayload, CancellationToken, Task<PrinterRecord?>> submitCallback,
            CancellationToken ct = default)
        {
            if (submitCallback is null)
            {
                throw new ArgumentNullException(nameof(submitCallback));
            }
            if (IsSubmitting)
            {
                return null;
            }
            if (!TryBuildPayload(out CreateCatalogPayload? payload, out string errorMsg, out string invalidField) || payload is null)
            {
                ValidationError = errorMsg;
                InvalidFieldKey = invalidField;
                return null;
            }

            IsSubmitting = true;
            ValidationError = string.Empty;
            InvalidFieldKey = string.Empty;
            try
            {
                PrinterRecord? created = await submitCallback(payload, ct);
                if (created is null)
                {
                    return null;
                }
                CancelAndCollapse();
                return created;
            }
            catch (Exception ex)
            {
                ValidationError = ViewModelHelpers.TranslateException(ex, _loc);
                return null;
            }
            finally
            {
                IsSubmitting = false;
            }
        }
    }

    public sealed class InlineNewSimpleCatalogViewModel : ObservableObject
    {
        private readonly CatalogStore _catalogStore;
        private readonly ILocalizationProvider _loc;

        private bool _isOpen;
        private bool _isSubmitting;
        private string _name = string.Empty;
        private string _validationError = string.Empty;

        public InlineNewSimpleCatalogViewModel(string kind, CatalogStore catalogStore, ILocalizationProvider loc)
        {
            Kind = kind ?? throw new ArgumentNullException(nameof(kind));
            _catalogStore = catalogStore ?? throw new ArgumentNullException(nameof(catalogStore));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
        }

        public string Kind { get; }

        public bool IsOpen
        {
            get => _isOpen;
            private set => SetProperty(ref _isOpen, value);
        }

        public bool IsSubmitting
        {
            get => _isSubmitting;
            private set => SetProperty(ref _isSubmitting, value);
        }

        public string Name
        {
            get => _name;
            set => SetProperty(ref _name, value ?? string.Empty);
        }

        public string ValidationError
        {
            get => _validationError;
            private set
            {
                if (SetProperty(ref _validationError, value))
                {
                    OnPropertyChanged(nameof(HasValidationError));
                }
            }
        }

        public bool HasValidationError => !string.IsNullOrWhiteSpace(_validationError);

        public void Open()
        {
            ValidationError = string.Empty;
            IsOpen = true;
        }

        public void CancelAndCollapse()
        {
            Name = string.Empty;
            ValidationError = string.Empty;
            IsOpen = false;
        }

        public bool TryBuildPayload(out CreateCatalogPayload? payload, out string errorMsg)
        {
            payload = null;
            errorMsg = string.Empty;
            string trimmed = _name.Trim();
            if (trimmed.Length == 0)
            {
                errorMsg = _loc.Get(LocalizationKeys.NewRecordNameRequired);
                return false;
            }

            IReadOnlyList<SimpleCatalogRecord> source = string.Equals(Kind, "materials", StringComparison.Ordinal)
                ? _catalogStore.Materials
                : _catalogStore.PostProcesses;
            long maxSort = source.Count > 0 ? source.Max(i => i.SortOrder) : 0;
            payload = new CreateCatalogPayload
            {
                Name = trimmed,
                SortOrder = maxSort + 10,
            };
            return true;
        }

        public async Task<SimpleCatalogRecord?> SubmitAsync(
            Func<CreateCatalogPayload, CancellationToken, Task<SimpleCatalogRecord?>> submitCallback,
            CancellationToken ct = default)
        {
            if (submitCallback is null)
            {
                throw new ArgumentNullException(nameof(submitCallback));
            }
            if (IsSubmitting)
            {
                return null;
            }
            if (!TryBuildPayload(out CreateCatalogPayload? payload, out string errorMsg) || payload is null)
            {
                ValidationError = errorMsg;
                return null;
            }

            IsSubmitting = true;
            ValidationError = string.Empty;
            try
            {
                SimpleCatalogRecord? created = await submitCallback(payload, ct);
                if (created is null)
                {
                    return null;
                }
                CancelAndCollapse();
                return created;
            }
            catch (Exception ex)
            {
                ValidationError = ViewModelHelpers.TranslateException(ex, _loc);
                return null;
            }
            finally
            {
                IsSubmitting = false;
            }
        }
    }
}
