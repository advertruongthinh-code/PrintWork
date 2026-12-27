using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class SessionDisplayItem : ObservableObject
    {
        private bool _isStaged;

        public SessionDisplayItem(SessionRecord src, ILocalizationProvider loc, long? nowEpochMs = null, long? currentSessionId = null)
        {
            Source = src;
            Id = src.Id;
            Username = src.Username;
            DisplayName = src.DisplayName;
            RoleText = loc.Get(LocalizationKeys.RoleKey(src.RoleCode));
            DeviceId = src.DeviceId;
            CreatedAtMs = src.CreatedAt;
            ExpiresAtMs = src.ExpiresAt;
            RevokedAtMs = src.RevokedAt;
            IsCurrentSession = currentSessionId == src.Id;
            CreatedAtText = LocalizationKeys.FormatVietnamTime(src.CreatedAt);
            ExpiresAtText = LocalizationKeys.FormatVietnamTime(src.ExpiresAt);

            long effectiveNow = nowEpochMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (src.RevokedAt.HasValue)
            {
                IsActive = false;
                StatusTone = "cancelled";
                StatusText = loc.Get(LocalizationKeys.SessionStatusRevoked);
            }
            else if (src.ExpiresAt <= effectiveNow)
            {
                IsActive = false;
                StatusTone = "draft";
                StatusText = loc.Get(LocalizationKeys.SessionStatusExpired);
            }
            else
            {
                IsActive = true;
                StatusTone = "done";
                StatusText = loc.Get(IsCurrentSession ? LocalizationKeys.AdminCurrentSession : LocalizationKeys.SessionStatusActive);
            }

            RevokedInfoText = src.RevokedAt.HasValue
                ? $"{LocalizationKeys.FormatVietnamTime(src.RevokedAt)} ({src.RevokedBy ?? "-"})"
                : "-";
            CreatedNetworkZoneLabel = loc.Get(LocalizationKeys.NetworkZoneKey(src.CreatedNetworkZone));
            LastNetworkZoneLabel = loc.Get(LocalizationKeys.NetworkZoneKey(src.LastNetworkZone));
        }

        public SessionRecord Source { get; }
        public long Id { get; }
        public string Username { get; }
        public string DisplayName { get; }
        public string RoleText { get; }
        public string DeviceId { get; }
        public long CreatedAtMs { get; }
        public long ExpiresAtMs { get; }
        public long? RevokedAtMs { get; }
        public string CreatedAtText { get; }
        public string ExpiresAtText { get; }
        public bool IsActive { get; }
        public bool IsCurrentSession { get; }
        public bool IsStaged
        {
            get => _isStaged;
            set => SetProperty(ref _isStaged, value);
        }
        public string StatusText { get; }
        public string StatusTone { get; }
        public string CreatedNetworkZoneLabel { get; }
        public string LastNetworkZoneLabel { get; }
        public string RevokedInfoText { get; }
    }

    public sealed class CatalogMaterialChoice : ObservableObject
    {
        private bool _isSelected;
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool Active { get; set; }
        public bool IsEditable { get; set; }
        public bool CanToggle => IsEditable && (Active || IsSelected);
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (SetProperty(ref _isSelected, value))
                {
                    OnPropertyChanged(nameof(CanToggle));
                }
            }
        }
    }

    public sealed class AdminCatalogViewModel : ObservableObject
    {
        private readonly ApiClient _apiClient;
        private readonly ILocalizationProvider _loc;
        private readonly CatalogStore _catalogStore;
        private readonly Func<DateTimeOffset> _clock;
        private readonly HashSet<long> _compatBaselineIds = new();
        private readonly HashSet<long> _stagedSessionIds = new();
        private long? _loadedCompatPrinterId;
        private bool _savingCompat;
        private string _compatReadToken = string.Empty;
        public bool LastCompatibilitySaveSucceeded { get; private set; }
        private bool _isSubmittingBatchRevoke;

        private bool _isManager;
        private bool _isBusy;
        private string _statusMessage = string.Empty;
        private string _connectionDiagnostics = string.Empty;

        private PrinterRecord? _selectedCompatPrinter;
        private string _fileRetentionDaysText = "14";
        private bool _isLoadingAdminData;
        private bool _showInactiveCatalogItems;
        private int _unsavedCompatChangeCount;

        public AdminCatalogViewModel(
            ApiClient apiClient,
            ILocalizationProvider loc,
            CatalogStore? catalogStore = null,
            Func<DateTimeOffset>? clock = null)
        {
            _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
            _catalogStore = catalogStore ?? new CatalogStore();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);

            NewPrinterRow = new InlineNewPrinterViewModel(_catalogStore, _loc);
            NewMaterialRow = new InlineNewSimpleCatalogViewModel("materials", _catalogStore, _loc);
            NewPostProcessRow = new InlineNewSimpleCatalogViewModel("post-processes", _catalogStore, _loc);

            PrintersFilterEngine = CreatePrintersFilterEngine(_loc, _clock);
            MaterialsFilterEngine = CreateSimpleFilterEngine(_loc, _clock);
            PostProcessesFilterEngine = CreateSimpleFilterEngine(_loc, _clock);
            SessionsFilterEngine = CreateSessionsFilterEngine(_clock);

            RevertCompatChangesCommand = new RelayCommand(RevertCompatChanges);
        }

        public event EventHandler? CatalogsUpdated;

        public CatalogStore CatalogStore => _catalogStore;
        public bool IsLoadingAdminData => _isLoadingAdminData;
        public bool IsCoordinatorReadOnly => !IsManager;

        public InlineNewPrinterViewModel NewPrinterRow { get; }
        public InlineNewSimpleCatalogViewModel NewMaterialRow { get; }
        public InlineNewSimpleCatalogViewModel NewPostProcessRow { get; }

        public TableFilterEngine<PrinterRecord> PrintersFilterEngine { get; }
        public TableFilterEngine<SimpleCatalogRecord> MaterialsFilterEngine { get; }
        public TableFilterEngine<SimpleCatalogRecord> PostProcessesFilterEngine { get; }
        public TableFilterEngine<SessionDisplayItem> SessionsFilterEngine { get; }

        public IRelayCommand RevertCompatChangesCommand { get; }

        public ObservableCollection<PrinterRecord> Printers { get; } = new();
        public ObservableCollection<SimpleCatalogRecord> Materials { get; } = new();
        public ObservableCollection<SimpleCatalogRecord> PostProcesses { get; } = new();
        public ObservableCollection<CatalogMaterialChoice> CompatMaterialChoices { get; } = new();
        public ObservableCollection<SessionDisplayItem> Sessions { get; } = new();
        public bool HasCurrentSession => _apiClient.SessionId.HasValue;

        public string ConnectionDiagnostics
        {
            get => _connectionDiagnostics;
            private set => SetProperty(ref _connectionDiagnostics, value);
        }

        public bool IsManager
        {
            get => _isManager;
            private set
            {
                if (SetProperty(ref _isManager, value))
                {
                    OnPropertyChanged(nameof(IsCoordinatorReadOnly));
                    SyncFromCatalogStore();
                }
            }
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

        public bool ShowInactiveCatalogItems
        {
            get => _showInactiveCatalogItems;
            set => SetProperty(ref _showInactiveCatalogItems, value);
        }

        public int UnsavedCompatChangeCount
        {
            get => _unsavedCompatChangeCount;
            private set
            {
                if (SetProperty(ref _unsavedCompatChangeCount, value))
                {
                    OnPropertyChanged(nameof(HasUnsavedCompatChanges));
                    OnPropertyChanged(nameof(UnsavedCompatBannerText));
                }
            }
        }

        public bool HasUnsavedCompatChanges => _unsavedCompatChangeCount > 0;

        public string UnsavedCompatBannerText => _loc.Format(LocalizationKeys.AdminUnsavedCompatBanner, _unsavedCompatChangeCount);

        public void SetRole(string roleCode)
        {
            IsManager = string.Equals(roleCode, "manager", StringComparison.Ordinal);
        }

        public void SyncFromCatalogStore() => SyncFromCatalogStore(rebaseCompatibility: false);

        private void SyncFromCatalogStore(bool rebaseCompatibility)
        {
            long? prevCompatPrinterId = _selectedCompatPrinter?.Id;

            IReadOnlyList<PrinterRecord> printers = _catalogStore.Printers;
            if (!Printers.SequenceEqual(printers))
            {
                Printers.Clear();
                foreach (PrinterRecord p in printers)
                {
                    Printers.Add(p);
                }
            }

            Materials.Clear();
            foreach (SimpleCatalogRecord m in _catalogStore.Materials)
            {
                Materials.Add(m);
            }

            PostProcesses.Clear();
            foreach (SimpleCatalogRecord pp in _catalogStore.PostProcesses)
            {
                PostProcesses.Add(pp);
            }

            PrinterRecord? matchedPrinter = prevCompatPrinterId.HasValue
                ? Printers.FirstOrDefault(p => p.Id == prevCompatPrinterId.Value)
                : null;
            SelectedCompatPrinter = matchedPrinter ?? Printers.FirstOrDefault();

            if (SelectedCompatPrinter is not null &&
                _catalogStore.PrinterMaterials.TryGetValue(SelectedCompatPrinter.Id, out IReadOnlyList<long>? ids))
            {
                PopulateCompatChoices(ids, preserveChanges: _loadedCompatPrinterId == SelectedCompatPrinter.Id,
                    rebase: rebaseCompatibility);
            }
            else if (SelectedCompatPrinter is null)
            {
                PopulateCompatChoices(Array.Empty<long>());
            }
        }

        public Task RefreshAllCatalogsAsync(CancellationToken ct = default)
            => LoadAdminDataAsync(ct);

        public async Task LoadAdminDataAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            _isLoadingAdminData = true;
            StatusMessage = string.Empty;
            try
            {
                await _catalogStore.RefreshAsync(_apiClient, ct);
                SyncFromCatalogStore();

                if (SelectedCompatPrinter is not null &&
                    !_catalogStore.PrinterMaterials.ContainsKey(SelectedCompatPrinter.Id))
                {
                    await LoadPrinterMaterialsAsync(SelectedCompatPrinter.Id, ct);
                }

                if (IsManager)
                {
                    await LoadManagerOnlyPanelsAsync(ct);
                }
                else
                {
                    Sessions.Clear();
                    ConnectionDiagnostics = string.Empty;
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

        public async Task LoadManagerOnlyPanelsAsync(CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return;
            }

            AdminSettingsPayload settings = await _apiClient.GetAdminSettingsAsync(ct);
            FileRetentionDaysText = settings.FileRetentionDays?.ToString(CultureInfo.InvariantCulture) ?? FileRetentionDaysText;

            List<SessionRecord> sessions = await _apiClient.ListSessionsAsync(ct);
            long nowMs = _clock().ToUnixTimeMilliseconds();
            Sessions.Clear();
            foreach (SessionRecord s in sessions)
            {
                var item = new SessionDisplayItem(s, _loc, nowMs, _apiClient.SessionId)
                {
                    IsStaged = _stagedSessionIds.Contains(s.Id),
                };
                Sessions.Add(item);
            }
            var validIds = new HashSet<long>(sessions.Select(s => s.Id));
            if (_stagedSessionIds.RemoveWhere(id => !validIds.Contains(id)) > 0)
            {
                NotifySessionStagingChanged();
            }

            try
            {
                AdminDiagnosticsResponse diagnostics = await _apiClient.GetAdminDiagnosticsAsync(ct);
                string thumbsKey = diagnostics.ThumbsStatus switch
                {
                    "ok" => LocalizationKeys.AdminDiagnosticsThumbsReady,
                    "unreachable" => LocalizationKeys.AdminDiagnosticsThumbsUnreachable,
                    _ => LocalizationKeys.AdminDiagnosticsThumbsNotConfigured,
                };
                string thumbsCache = diagnostics.ThumbsCacheBytes is long bytes
                    ? $"{bytes.ToString("N0", CultureInfo.InvariantCulture)} B"
                    : "-";
                ConnectionDiagnostics = string.Join(Environment.NewLine,
                    _loc.Format(LocalizationKeys.AdminDiagnosticsBuild, diagnostics.ServerVersion, diagnostics.DeploymentId),
                    _loc.Format(LocalizationKeys.AdminDiagnosticsStreams, diagnostics.ActiveSseConnections, diagnostics.ActiveWsConnections),
                    _loc.Format(LocalizationKeys.AdminDiagnosticsDirectory, diagnostics.AdRealm, _loc.Get(
                        diagnostics.AdLdapConfigured ? LocalizationKeys.AdminDiagnosticsEnabled : LocalizationKeys.AdminDiagnosticsUnavailable)),
                    _loc.Format(LocalizationKeys.AdminDiagnosticsNas, _loc.Get(LocalizationKeys.NasStateKey(diagnostics.NasState)),
                        LocalizationKeys.FormatVietnamTime(diagnostics.NasLastProbeMs)),
                    _loc.Format(LocalizationKeys.AdminDiagnosticsThumbs, _loc.Get(thumbsKey), thumbsCache));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                ConnectionDiagnostics = _loc.Get(LocalizationKeys.AdminDiagnosticsUnavailable);
            }
        }

        public async Task<PrinterRecord?> CreatePrinterInlineAsync(CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return null;
            }
            PrinterRecord? created = await NewPrinterRow.SubmitAsync(async (payload, token) =>
            {
                PrinterRecord res = await _apiClient.CreatePrinterAsync(payload, token);
                _catalogStore.UpsertPrinter(res);
                return res;
            }, ct);

            if (created is not null)
            {
                SyncFromCatalogStore();
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            return created;
        }

        public async Task<SimpleCatalogRecord?> CreateSimpleCatalogInlineAsync(string kind, CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return null;
            }
            InlineNewSimpleCatalogViewModel vm = string.Equals(kind, "materials", StringComparison.Ordinal)
                ? NewMaterialRow
                : NewPostProcessRow;

            long? compatiblePrinter = null;
            SimpleCatalogRecord? created = await vm.SubmitAsync(async (payload, token) =>
            {
                compatiblePrinter = await ReadCompatibilityBeforeMaterialWriteAsync(kind, token);
                SimpleCatalogRecord res = await _apiClient.CreateSimpleCatalogAsync(kind, payload, token);
                _catalogStore.UpsertSimple(kind, res);
                return res;
            }, ct);

            if (created is not null)
            {
                await RefreshAfterMaterialWriteAsync(kind, compatiblePrinter, ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
            }
            return created;
        }

        public async Task<string?> UpdatePrinterAsync(long id, string name, uint maxWidthMm, CancellationToken ct = default, string? expectedToken = null)
        {
            if (!IsManager)
            {
                return null;
            }
            string trimmedName = (name ?? string.Empty).Trim();
            if (trimmedName.Length == 0)
            {
                return _loc.Get(LocalizationKeys.NewRecordNameRequired);
            }
            if (maxWidthMm < 1 || maxWidthMm > 100_000)
            {
                return _loc.Get(LocalizationKeys.NewRecordMaxWidthInvalid);
            }

            try
            {
                PrinterRecord updated = await _apiClient.UpdatePrinterAsync(
                    id,
                    new UpdateCatalogPayload { Name = trimmedName, MaxWidthMm = maxWidthMm, ExpectedToken = expectedToken ?? _catalogStore.FindPrinter(id)?.ReadToken ?? string.Empty },
                    ct);
                _catalogStore.UpsertPrinter(updated);
                SyncFromCatalogStore();
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
                return null;
            }
            catch (Exception ex)
            {
                return await TranslateCatalogFailureAsync(ex, ct);
            }
        }

        public async Task<string?> UpdateSimpleCatalogAsync(string kind, long id, string name, CancellationToken ct = default, string? expectedToken = null)
        {
            if (!IsManager)
            {
                return null;
            }
            string trimmedName = (name ?? string.Empty).Trim();
            if (trimmedName.Length == 0)
            {
                return _loc.Get(LocalizationKeys.NewRecordNameRequired);
            }

            try
            {
                long? compatiblePrinter = await ReadCompatibilityBeforeMaterialWriteAsync(kind, ct);
                SimpleCatalogRecord updated = await _apiClient.UpdateSimpleCatalogAsync(
                    kind,
                    id,
                    new UpdateCatalogPayload { Name = trimmedName, ExpectedToken = expectedToken ?? (kind == "materials" ? _catalogStore.FindMaterial(id)?.ReadToken : _catalogStore.FindPostProcess(id)?.ReadToken) ?? string.Empty },
                    ct);
                _catalogStore.UpsertSimple(kind, updated);
                await RefreshAfterMaterialWriteAsync(kind, compatiblePrinter, ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                return null;
            }
            catch (Exception ex)
            {
                return await TranslateCatalogFailureAsync(ex, ct);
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
                PrinterRecord updated = await _apiClient.UpdatePrinterAsync(
                    printer.Id,
                    new UpdateCatalogPayload { Active = !printer.Active, ExpectedToken = printer.ReadToken },
                    ct);
                _catalogStore.UpsertPrinter(updated);
                SyncFromCatalogStore();
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                StatusMessage = await TranslateCatalogFailureAsync(ex, ct);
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
                long? compatiblePrinter = await ReadCompatibilityBeforeMaterialWriteAsync(kind, ct);
                SimpleCatalogRecord updated = await _apiClient.UpdateSimpleCatalogAsync(
                    kind,
                    item.Id,
                    new UpdateCatalogPayload { Active = !item.Active, ExpectedToken = item.ReadToken },
                    ct);
                _catalogStore.UpsertSimple(kind, updated);
                await RefreshAfterMaterialWriteAsync(kind, compatiblePrinter, ct);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                StatusMessage = await TranslateCatalogFailureAsync(ex, ct);
            }
        }

        public async Task<bool> LoadPrinterMaterialsAsync(long printerId, CancellationToken ct = default)
        {
            if (SelectedCompatPrinter?.Id != printerId)
            {
                return false;
            }
            if (_loadedCompatPrinterId == printerId && HasUnsavedCompatChanges)
            {
                return true;
            }
            try
            {
                PrinterMaterialsPayload snapshot = await _apiClient.GetPrinterMaterialsSnapshotAsync(printerId, ct);
                _catalogStore.SetPrinterMaterials(printerId, snapshot.MaterialIds, snapshot.ReadToken);
                if (SelectedCompatPrinter?.Id == printerId)
                {
                    PopulateCompatChoices(snapshot.MaterialIds);
                    _compatReadToken = snapshot.ReadToken;
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                return false;
            }
        }

        public async Task SavePrinterMaterialsAsync(CancellationToken ct = default)
        {
            LastCompatibilitySaveSucceeded = false;
            long? printerId = SelectedCompatPrinter?.Id;
            if (!IsManager || !printerId.HasValue || _loadedCompatPrinterId != printerId || _savingCompat)
            {
                return;
            }
            _savingCompat = true;
            try
            {
                List<long> selectedIds = CompatMaterialChoices.Where(m => m.IsSelected).Select(m => m.Id).ToList();
                PrinterMaterialsPayload saved = await _apiClient.PutPrinterMaterialsSnapshotAsync(printerId.Value, selectedIds, _compatReadToken, ct);
                _catalogStore.SetPrinterMaterials(printerId.Value, saved.MaterialIds, saved.ReadToken);
                if (SelectedCompatPrinter?.Id == printerId && _loadedCompatPrinterId == printerId)
                {
                    _compatBaselineIds.Clear();
                    _compatBaselineIds.UnionWith(saved.MaterialIds);
                    _compatReadToken = saved.ReadToken;
                    RecomputeUnsavedCompatCount();
                }
                LastCompatibilitySaveSucceeded = true;
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = await TranslateCatalogFailureAsync(ex, ct, rebaseCompatibility: SelectedCompatPrinter?.Id == printerId);
            }
            finally
            {
                _savingCompat = false;
            }
        }

        public async Task<bool> DeleteCatalogItemAsync(string kind, long id, string expectedToken, string expectedAction, CancellationToken ct = default)
        {
            if (!IsManager)
            {
                return false;
            }
            try
            {
                long? compatiblePrinter = await ReadCompatibilityBeforeMaterialWriteAsync(kind, ct);
                await _apiClient.DeleteCatalogItemAsync(kind, id, expectedToken, expectedAction, ct);
                await _catalogStore.RefreshAsync(_apiClient, ct);
                SyncFromCatalogStore(CanAdvanceCompatibility(compatiblePrinter));
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage = await TranslateCatalogFailureAsync(ex, ct);
                return false;
            }
        }

        private static bool IsCatalogConflict(Exception ex)
            => ex is ApiException api && (int)api.StatusCode == 409 && api.ErrorCode != "deployment_mismatch";

        private async Task<string> TranslateCatalogFailureAsync(Exception ex, CancellationToken ct, bool rebaseCompatibility = false)
        {
            if (!IsCatalogConflict(ex))
            {
                return ViewModelHelpers.TranslateException(ex, _loc);
            }
            try
            {
                await _catalogStore.RefreshAsync(_apiClient, ct);
                SyncFromCatalogStore(rebaseCompatibility);
                CatalogsUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception refreshError)
            {
                return _loc.Get("Admin_CatalogConflict") + Environment.NewLine + ViewModelHelpers.TranslateException(refreshError, _loc);
            }
            return _loc.Get("Admin_CatalogConflict");
        }

        public bool IsReloadedCatalogConflict(string error) => error == _loc.Get("Admin_CatalogConflict");

        public PrinterRecord? TryGetEscalatedPrinterDelete(PrinterRecord previous)
            => IsReloadedCatalogConflict(StatusMessage) &&
               !string.Equals(previous.DeleteAction, "hard_deleted", StringComparison.Ordinal) &&
               _catalogStore.FindPrinter(previous.Id) is { DeleteAction: "hard_deleted" } latest
                ? latest
                : null;

        public SimpleCatalogRecord? TryGetEscalatedSimpleDelete(string kind, SimpleCatalogRecord previous)
        {
            if (!IsReloadedCatalogConflict(StatusMessage) ||
                string.Equals(previous.DeleteAction, "hard_deleted", StringComparison.Ordinal))
            {
                return null;
            }
            SimpleCatalogRecord? latest = string.Equals(kind, "materials", StringComparison.Ordinal)
                ? _catalogStore.FindMaterial(previous.Id)
                : _catalogStore.FindPostProcess(previous.Id);
            return latest is { DeleteAction: "hard_deleted" } ? latest : null;
        }

        private async Task<long?> ReadCompatibilityBeforeMaterialWriteAsync(string kind, CancellationToken ct)
        {
            if (kind != "materials" || _loadedCompatPrinterId is not long printerId ||
                SelectedCompatPrinter?.Id != printerId)
            {
                return null;
            }
            string token = _compatReadToken;
            PrinterMaterialsPayload current = await _apiClient.GetPrinterMaterialsSnapshotAsync(printerId, ct);
            return current.ReadToken == token ? printerId : null;
        }

        private bool CanAdvanceCompatibility(long? printerId)
            => printerId is long id && _loadedCompatPrinterId == id && SelectedCompatPrinter?.Id == id &&
                _catalogStore.PrinterMaterials.TryGetValue(id, out IReadOnlyList<long>? ids) &&
                _compatBaselineIds.SetEquals(ids);

        private async Task RefreshAfterMaterialWriteAsync(string kind, long? compatiblePrinter, CancellationToken ct)
        {
            StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            if (kind == "materials")
            {
                try
                {
                    await _catalogStore.RefreshAsync(_apiClient, ct);
                }
                catch (Exception ex)
                {
                    StatusMessage += Environment.NewLine + ViewModelHelpers.TranslateException(ex, _loc);
                }
            }
            SyncFromCatalogStore(CanAdvanceCompatibility(compatiblePrinter));
        }

        public async Task<SimpleCatalogRecord?> CreateAndSelectMaterialAsync(CancellationToken ct = default)
        {
            long? printerId = SelectedCompatPrinter?.Id;
            SimpleCatalogRecord? created = await CreateSimpleCatalogInlineAsync("materials", ct);
            if (created is not null && printerId == SelectedCompatPrinter?.Id)
            {
                CatalogMaterialChoice? choice = CompatMaterialChoices.FirstOrDefault(m => m.Id == created.Id);
                if (choice is not null)
                {
                    choice.IsSelected = true;
                }
                StatusMessage = _loc.Get("Admin_MaterialCreatedLinkPending");
            }
            return created;
        }

        public void RevertCompatChanges()
        {
            foreach (CatalogMaterialChoice choice in CompatMaterialChoices)
            {
                choice.IsSelected = _compatBaselineIds.Contains(choice.Id);
            }
            RecomputeUnsavedCompatCount();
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
                FileRetentionDaysText = updated.FileRetentionDays?.ToString(CultureInfo.InvariantCulture) ?? FileRetentionDaysText;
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
                await LoadManagerOnlyPanelsAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public int StagedSessionCount => _stagedSessionIds.Count;
        public bool HasStagedSessions => _stagedSessionIds.Count > 0;
        public IReadOnlyCollection<long> StagedSessionIds => _stagedSessionIds;

        public bool IsSubmittingBatchRevoke
        {
            get => _isSubmittingBatchRevoke;
            private set => SetProperty(ref _isSubmittingBatchRevoke, value);
        }

        public bool StagedIncludesCurrentSession(long? currentSessionId)
            => currentSessionId.HasValue && _stagedSessionIds.Contains(currentSessionId.Value);

        public void ToggleStageSession(long sessionId, bool? forceStaged = null)
        {
            bool next = forceStaged ?? !_stagedSessionIds.Contains(sessionId);
            if (next)
            {
                _stagedSessionIds.Add(sessionId);
            }
            else
            {
                _stagedSessionIds.Remove(sessionId);
            }
            SyncSessionStagedFlags();
            NotifySessionStagingChanged();
        }

        public void SetStagedSessions(IEnumerable<long> activeSessionIds)
        {
            var next = new HashSet<long>(activeSessionIds);
            if (_stagedSessionIds.SetEquals(next))
            {
                return;
            }
            _stagedSessionIds.Clear();
            foreach (long id in next)
            {
                _stagedSessionIds.Add(id);
            }
            SyncSessionStagedFlags();
            NotifySessionStagingChanged();
        }

        public void ClearStagedSessions()
        {
            if (_stagedSessionIds.Count == 0)
            {
                return;
            }
            _stagedSessionIds.Clear();
            SyncSessionStagedFlags();
            NotifySessionStagingChanged();
        }

        public async Task<BatchRevokeSessionsResponse?> BatchRevokeStagedSessionsAsync(
            CancellationToken ct = default, IReadOnlyCollection<long>? confirmedIds = null)
        {
            if (!IsManager || _stagedSessionIds.Count == 0 || _isSubmittingBatchRevoke)
            {
                return null;
            }
            IsSubmittingBatchRevoke = true;
            try
            {
                List<long> ids = (confirmedIds ?? _stagedSessionIds)
                    .Where(_stagedSessionIds.Contains).Distinct().Take(100).ToList();
                if (ids.Count == 0)
                {
                    return null;
                }
                BatchRevokeSessionsResponse resp = await _apiClient.BatchRevokeSessionsAsync(
                    new BatchRevokeSessionsRequest { SessionIds = ids },
                    ct);
                foreach (BatchRevokeSessionOutcome ok in resp.Succeeded)
                {
                    _stagedSessionIds.Remove(ok.SessionId);
                }
                SyncSessionStagedFlags();
                NotifySessionStagingChanged();
                await LoadManagerOnlyPanelsAsync(ct);
                StatusMessage = string.Format(
                    CultureInfo.InvariantCulture,
                    _loc.Get(LocalizationKeys.MsgBatchSummaryFormat),
                    resp.Succeeded.Count,
                    resp.Failed.Count);
                return resp;
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                return null;
            }
            finally
            {
                IsSubmittingBatchRevoke = false;
            }
        }

        private void SyncSessionStagedFlags()
        {
            foreach (SessionDisplayItem item in Sessions)
            {
                item.IsStaged = _stagedSessionIds.Contains(item.Id);
            }
        }

        private void NotifySessionStagingChanged()
        {
            OnPropertyChanged(nameof(StagedSessionCount));
            OnPropertyChanged(nameof(HasStagedSessions));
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
                await LoadManagerOnlyPanelsAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        private void PopulateCompatChoices(IEnumerable<long> selectedIds, bool preserveChanges = false, bool rebase = false)
        {
            var pending = new Dictionary<long, bool>();
            foreach (CatalogMaterialChoice prev in CompatMaterialChoices)
            {
                if (preserveChanges && prev.IsSelected != _compatBaselineIds.Contains(prev.Id))
                {
                    pending[prev.Id] = prev.IsSelected;
                }
                prev.PropertyChanged -= OnCompatChoicePropertyChanged;
                prev.PropertyChanged -= OnCompatChoicePropertyChanged;
            }
            _loadedCompatPrinterId = SelectedCompatPrinter?.Id;
            CompatMaterialChoices.Clear();

            if (!preserveChanges || rebase)
            {
                _compatBaselineIds.Clear();
                _compatBaselineIds.UnionWith(selectedIds);
                _compatReadToken = _loadedCompatPrinterId.HasValue
                    ? _catalogStore.GetPrinterMaterialsReadToken(_loadedCompatPrinterId.Value) : string.Empty;
            }

            foreach (SimpleCatalogRecord mat in Materials)
            {
                var item = new CatalogMaterialChoice
                {
                    Id = mat.Id,
                    Name = mat.Name + (mat.Active ? string.Empty : _loc.Get("Admin_ArchivedSuffix")),
                    Active = mat.Active,
                    IsEditable = IsManager,
                    IsSelected = pending.TryGetValue(mat.Id, out bool selected)
                        ? selected && (mat.Active || _compatBaselineIds.Contains(mat.Id))
                        : _compatBaselineIds.Contains(mat.Id),
                };
                item.PropertyChanged += OnCompatChoicePropertyChanged;
                CompatMaterialChoices.Add(item);
            }
            RecomputeUnsavedCompatCount();
        }

        private void OnCompatChoicePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, nameof(CatalogMaterialChoice.IsSelected), StringComparison.Ordinal))
            {
                if (sender is CatalogMaterialChoice item && item.IsSelected && !item.Active && !_compatBaselineIds.Contains(item.Id))
                {
                    item.IsSelected = false;
                }
                RecomputeUnsavedCompatCount();
            }
        }

        private void RecomputeUnsavedCompatCount()
        {
            int count = 0;
            foreach (CatalogMaterialChoice choice in CompatMaterialChoices)
            {
                if (choice.IsSelected != _compatBaselineIds.Contains(choice.Id))
                {
                    count++;
                }
            }
            UnsavedCompatChangeCount = count;
        }

        private static TableFilterEngine<PrinterRecord> CreatePrintersFilterEngine(
            ILocalizationProvider loc,
            Func<DateTimeOffset> clock)
        {
            var statusMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["True"] = loc.Get(LocalizationKeys.AdminStateOn),
                ["False"] = loc.Get(LocalizationKeys.AdminStateOff),
            };
            var descriptors = new ColumnFilterDescriptor<PrinterRecord>[]
            {
                new("Code", LocalizationKeys.AdminPrinterCode, FilterColumnDataType.Text, p => p.Code),
                new("Name", LocalizationKeys.AdminPrinterName, FilterColumnDataType.Text, p => p.Name),
                new("MaxWidthMm", LocalizationKeys.AdminPrinterMaxWidth, FilterColumnDataType.Number, p => p.MaxWidthMm),
                new("Status", LocalizationKeys.AdminStatusCol, FilterColumnDataType.Enum, p => p.Active ? "True" : "False", enumCodeToLabel: statusMap),
            };
            return new TableFilterEngine<PrinterRecord>(
                descriptors,
                p => new[] { p.Code, p.Name },
                (p, chip) => chip switch
                {
                    "active" => p.Active,
                    "inactive" => !p.Active,
                    _ => true,
                },
                clock);
        }

        private static TableFilterEngine<SimpleCatalogRecord> CreateSimpleFilterEngine(
            ILocalizationProvider loc,
            Func<DateTimeOffset> clock)
        {
            var statusMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["True"] = loc.Get(LocalizationKeys.AdminStateOn),
                ["False"] = loc.Get(LocalizationKeys.AdminStateOff),
            };
            var descriptors = new ColumnFilterDescriptor<SimpleCatalogRecord>[]
            {
                new("Name", LocalizationKeys.AdminItemName, FilterColumnDataType.Text, m => m.Name),
                new("Status", LocalizationKeys.AdminStatusCol, FilterColumnDataType.Enum, m => m.Active ? "True" : "False", enumCodeToLabel: statusMap),
            };
            return new TableFilterEngine<SimpleCatalogRecord>(
                descriptors,
                m => new[] { m.Name },
                (m, chip) => chip switch
                {
                    "active" => m.Active,
                    "inactive" => !m.Active,
                    _ => true,
                },
                clock);
        }

        private static TableFilterEngine<SessionDisplayItem> CreateSessionsFilterEngine(Func<DateTimeOffset> clock)
        {
            var descriptors = new ColumnFilterDescriptor<SessionDisplayItem>[]
            {
                new("Status", LocalizationKeys.ColStatus, FilterColumnDataType.Text, s => s.StatusText),
                new("Username", LocalizationKeys.LoginUsername, FilterColumnDataType.Text, s => s.Username),
                new("DisplayName", LocalizationKeys.AdminSessionDisplayName, FilterColumnDataType.Text, s => s.DisplayName),
                new("Role", LocalizationKeys.AdminSessionRole, FilterColumnDataType.Text, s => s.RoleText),
                new("DeviceId", LocalizationKeys.LoginDeviceId, FilterColumnDataType.Text, s => s.DeviceId),
                new("CreatedAt", LocalizationKeys.AdminSessionCreatedAt, FilterColumnDataType.Date, s => s.CreatedAtMs, displaySelector: s => s.CreatedAtText),
                new("ExpiresAt", LocalizationKeys.AdminSessionExpiresAt, FilterColumnDataType.Date, s => s.ExpiresAtMs, displaySelector: s => s.ExpiresAtText),
                new("RevokedInfo", LocalizationKeys.ColRevokedInfo, FilterColumnDataType.Text, s => s.RevokedInfoText),
                new("CreatedNetworkZone", LocalizationKeys.ColCreatedNetworkZone, FilterColumnDataType.Text, s => s.CreatedNetworkZoneLabel),
                new("LastNetworkZone", LocalizationKeys.ColLastActivityNetworkZone, FilterColumnDataType.Text, s => s.LastNetworkZoneLabel),
            };
            return new TableFilterEngine<SessionDisplayItem>(
                descriptors,
                s => new[] { s.Username, s.DisplayName, s.RoleText, s.DeviceId, s.CreatedNetworkZoneLabel, s.LastNetworkZoneLabel },
                quickStatusMatcher: null,
                clock: clock);
        }
    }
}
