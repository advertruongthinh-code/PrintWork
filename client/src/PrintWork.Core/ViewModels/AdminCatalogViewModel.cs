using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class SessionDisplayItem
    {
        public SessionDisplayItem(SessionRecord src, ILocalizationProvider loc)
        {
            Source = src;
            Id = src.Id;
            Username = src.Username;
            DisplayName = src.DisplayName;
            RoleText = loc.Get(LocalizationKeys.RoleKey(src.RoleCode));
            DeviceId = src.DeviceId;
            CreatedAtText = LocalizationKeys.FormatVietnamTime(src.CreatedAt);
            ExpiresAtText = LocalizationKeys.FormatVietnamTime(src.ExpiresAt);
            IsActive = src.RevokedAt is null;
            RevokedInfoText = src.RevokedAt.HasValue
                ? $"{LocalizationKeys.FormatVietnamTime(src.RevokedAt)} ({src.RevokedBy ?? "-"})"
                : "-";
        }

        public SessionRecord Source { get; }
        public long Id { get; }
        public string Username { get; }
        public string DisplayName { get; }
        public string RoleText { get; }
        public string DeviceId { get; }
        public string CreatedAtText { get; }
        public string ExpiresAtText { get; }
        public bool IsActive { get; }
        public string RevokedInfoText { get; }
    }

    public sealed class AdminCatalogViewModel : ObservableObject
    {
        private readonly ApiClient _apiClient;
        private readonly ILocalizationProvider _loc;

        private bool _isManager;
        private bool _isBusy;
        private string _statusMessage = string.Empty;

        private string _newPrinterCode = string.Empty;
        private string _newPrinterName = string.Empty;
        private string _newPrinterMaxWidth = "3200";
        private string _newMaterialName = string.Empty;
        private string _newPostProcessName = string.Empty;
        private PrinterRecord? _selectedCompatPrinter;
        private string _fileRetentionDaysText = "14";
        private bool _isLoadingAdminData;

        public AdminCatalogViewModel(ApiClient apiClient, ILocalizationProvider loc)
        {
            _apiClient = apiClient;
            _loc = loc;
        }

        public event EventHandler? CatalogsUpdated;

        public bool IsLoadingAdminData => _isLoadingAdminData;

        public ObservableCollection<PrinterRecord> Printers { get; } = new();
        public ObservableCollection<SimpleCatalogRecord> Materials { get; } = new();
        public ObservableCollection<SimpleCatalogRecord> PostProcesses { get; } = new();
        public ObservableCollection<SelectableIdItem> CompatMaterialChoices { get; } = new();
        public ObservableCollection<SessionDisplayItem> Sessions { get; } = new();

        public bool IsManager
        {
            get => _isManager;
            private set => SetProperty(ref _isManager, value);
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set => SetProperty(ref _isBusy, value);
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public string NewPrinterCode
        {
            get => _newPrinterCode;
            set => SetProperty(ref _newPrinterCode, value);
        }

        public string NewPrinterName
        {
            get => _newPrinterName;
            set => SetProperty(ref _newPrinterName, value);
        }

        public string NewPrinterMaxWidth
        {
            get => _newPrinterMaxWidth;
            set => SetProperty(ref _newPrinterMaxWidth, value);
        }

        public string NewMaterialName
        {
            get => _newMaterialName;
            set => SetProperty(ref _newMaterialName, value);
        }

        public string NewPostProcessName
        {
            get => _newPostProcessName;
            set => SetProperty(ref _newPostProcessName, value);
        }

        public PrinterRecord? SelectedCompatPrinter
        {
            get => _selectedCompatPrinter;
            set => SetProperty(ref _selectedCompatPrinter, value);
        }

        public string FileRetentionDaysText
        {
            get => _fileRetentionDaysText;
            set => SetProperty(ref _fileRetentionDaysText, value);
        }

        public void SetRole(string roleCode)
        {
            IsManager = string.Equals(roleCode, "manager", StringComparison.Ordinal);
        }

        public async Task LoadAdminDataAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            _isLoadingAdminData = true;
            StatusMessage = string.Empty;
            try
            {
                List<PrinterRecord> printers = await _apiClient.ListPrintersAsync(ct);
                List<SimpleCatalogRecord> materials = await _apiClient.ListMaterialsAsync(ct);
                List<SimpleCatalogRecord> pps = await _apiClient.ListPostProcessesAsync(ct);

                Printers.Clear();
                foreach (PrinterRecord p in printers)
                {
                    Printers.Add(p);
                }

                Materials.Clear();
                foreach (SimpleCatalogRecord m in materials)
                {
                    Materials.Add(m);
                }

                PostProcesses.Clear();
                foreach (SimpleCatalogRecord pp in pps)
                {
                    PostProcesses.Add(pp);
                }

                if (SelectedCompatPrinter is null && Printers.Count > 0)
                {
                    SelectedCompatPrinter = Printers[0];
                }
                if (SelectedCompatPrinter is not null)
                {
                    await LoadPrinterMaterialsAsync(SelectedCompatPrinter.Id, ct);
                }

                if (IsManager)
                {
                    AdminSettingsPayload settings = await _apiClient.GetAdminSettingsAsync(ct);
                    FileRetentionDaysText = settings.FileRetentionDays.ToString(CultureInfo.InvariantCulture);

                    List<SessionRecord> sessions = await _apiClient.ListSessionsAsync(ct);
                    Sessions.Clear();
                    foreach (SessionRecord s in sessions)
                    {
                        Sessions.Add(new SessionDisplayItem(s, _loc));
                    }
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
            finally
            {
                _isLoadingAdminData = false;
                IsBusy = false;
            }
        }

        public async Task AddPrinterAsync(CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return;
            }
            if (!uint.TryParse(NewPrinterMaxWidth.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint maxW) || maxW == 0)
            {
                StatusMessage = _loc.Get(LocalizationKeys.MsgInvalidNumber);
                return;
            }

            try
            {
                await _apiClient.CreatePrinterAsync(
                    new CreateCatalogPayload
                    {
                        Code = NewPrinterCode.Trim(),
                        Name = NewPrinterName.Trim(),
                        MaxWidthMm = maxW,
                        SortOrder = Printers.Count + 1,
                    },
                    ct);
                NewPrinterCode = string.Empty;
                NewPrinterName = string.Empty;
                await LoadAdminDataAsync(ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task TogglePrinterActiveAsync(PrinterRecord printer, CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return;
            }
            try
            {
                await _apiClient.UpdatePrinterAsync(
                    printer.Id,
                    new UpdateCatalogPayload { Active = !printer.Active },
                    ct);
                await LoadAdminDataAsync(ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task AddMaterialAsync(CancellationToken ct = default)
        {
            if (!IsManager || string.IsNullOrWhiteSpace(NewMaterialName))
            {
                return;
            }
            try
            {
                await _apiClient.CreateSimpleCatalogAsync(
                    "materials",
                    new CreateCatalogPayload
                    {
                        Name = NewMaterialName.Trim(),
                        SortOrder = Materials.Count + 1,
                    },
                    ct);
                NewMaterialName = string.Empty;
                await LoadAdminDataAsync(ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task ToggleSimpleItemActiveAsync(string kind, SimpleCatalogRecord item, CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return;
            }
            try
            {
                await _apiClient.UpdateSimpleCatalogAsync(
                    kind,
                    item.Id,
                    new UpdateCatalogPayload { Active = !item.Active },
                    ct);
                await LoadAdminDataAsync(ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task AddPostProcessAsync(CancellationToken ct = default)
        {
            if (!IsManager || string.IsNullOrWhiteSpace(NewPostProcessName))
            {
                return;
            }
            try
            {
                await _apiClient.CreateSimpleCatalogAsync(
                    "post-processes",
                    new CreateCatalogPayload
                    {
                        Name = NewPostProcessName.Trim(),
                        SortOrder = PostProcesses.Count + 1,
                    },
                    ct);
                NewPostProcessName = string.Empty;
                await LoadAdminDataAsync(ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task LoadPrinterMaterialsAsync(long printerId, CancellationToken ct = default)
        {
            try
            {
                List<long> ids = await _apiClient.GetPrinterMaterialsAsync(printerId, ct);
                var selectedSet = new HashSet<long>(ids);
                CompatMaterialChoices.Clear();
                foreach (SimpleCatalogRecord mat in Materials)
                {
                    CompatMaterialChoices.Add(new SelectableIdItem
                    {
                        Id = mat.Id,
                        Name = mat.Name,
                        IsSelected = selectedSet.Contains(mat.Id),
                    });
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task SavePrinterMaterialsAsync(CancellationToken ct = default)
        {
            if (!IsManager || SelectedCompatPrinter is null)
            {
                return;
            }
            try
            {
                List<long> selectedIds = CompatMaterialChoices
                    .Where(m => m.IsSelected)
                    .Select(m => m.Id)
                    .ToList();
                await _apiClient.PutPrinterMaterialsAsync(SelectedCompatPrinter.Id, selectedIds, ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task SaveRetentionDaysAsync(CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return;
            }
            if (!long.TryParse(FileRetentionDaysText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long days) ||
                days < 0 ||
                days > 365)
            {
                StatusMessage = _loc.Get(LocalizationKeys.MsgInvalidNumber);
                return;
            }

            try
            {
                AdminSettingsPayload updated = await _apiClient.PutAdminSettingsAsync(days, ct);
                FileRetentionDaysText = updated.FileRetentionDays.ToString(CultureInfo.InvariantCulture);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task RevokeSessionAsync(long sessionId, CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return;
            }
            try
            {
                await _apiClient.RevokeSessionAsync(sessionId, ct);
                await LoadAdminDataAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task RevokeAllSessionsAsync(CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return;
            }
            try
            {
                await _apiClient.RevokeAllSessionsAsync(ct);
                await LoadAdminDataAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }
    }
}
