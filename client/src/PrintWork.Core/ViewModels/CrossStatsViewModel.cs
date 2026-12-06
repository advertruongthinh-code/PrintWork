using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class CrossStatsViewModel : ObservableObject
    {
        private readonly ApiClient _api;
        private readonly CatalogStore _catalog;
        private readonly ILocalizationProvider _loc;
        private readonly Func<DateTimeOffset> _clock;
        private readonly HashSet<long> _selectedIds = new();
        private CancellationTokenSource? _load;
        private DateTime? _fromDate;
        private DateTime? _throughDate;
        private DateTime? _appliedFrom;
        private DateTime? _appliedThrough;
        private IReadOnlyList<OrderRowItem> _rows = Array.Empty<OrderRowItem>();
        private bool _isLoading;
        private string _statusMessage = string.Empty;

        public CrossStatsViewModel(ApiClient api, CatalogStore catalog, ILocalizationProvider loc,
            Func<DateTimeOffset> clock)
        {
            _api = api;
            _catalog = catalog;
            _loc = loc;
            _clock = clock;
            DateTime today = clock().ToOffset(FilterValueHelper.VietnamOffset).Date;
            int quarterMonth = ((today.Month - 1) / 3) * 3 + 1;
            _fromDate = new DateTime(today.Year, quarterMonth, 1);
            _throughDate = _fromDate.Value.AddMonths(3).AddDays(-1);
            FilterEngine = new TableFilterEngine<OrderRowItem>(
                new ColumnFilterDescriptor<OrderRowItem>[]
                {
                    new("Code", LocalizationKeys.ColCode, FilterColumnDataType.Text, row => row.Code),
                    new("Customer", LocalizationKeys.ColCustomer, FilterColumnDataType.Text, row => row.CustomerName),
                    new("Status", LocalizationKeys.ColStatus, FilterColumnDataType.Text, row => row.StatusText),
                    new("ReceivedDate", LocalizationKeys.ColReceivedDate, FilterColumnDataType.Date, row => row.ReceivedDate,
                        displaySelector: row => row.ReceivedDateText),
                    new("DoneAt", LocalizationKeys.ColDoneAt, FilterColumnDataType.Date, row => row.Source.DoneAt,
                        displaySelector: row => row.DoneAtText),
                    new("ExpectedDelivery", LocalizationKeys.ColExpectedDelivery, FilterColumnDataType.Date,
                        row => row.ExpectedDeliveryAt.HasValue ? DateTimeOffset.FromUnixTimeSeconds(row.ExpectedDeliveryAt.Value) : (DateTimeOffset?)null,
                        displaySelector: row => row.ExpectedDeliveryText),
                    new("Printer", LocalizationKeys.ColPrinter, FilterColumnDataType.Text, row => row.PrinterDisplay),
                    new("Material", LocalizationKeys.ColMaterial, FilterColumnDataType.Text, row => row.MaterialDisplay),
                    new("PostProcesses", LocalizationKeys.ColPostProcesses, FilterColumnDataType.Text, row => row.PostProcessDisplay),
                    new("Quantity", LocalizationKeys.ColQuantity, FilterColumnDataType.Number, row => row.QuantityValue),
                    new("AreaM2", LocalizationKeys.ColAreaM2, FilterColumnDataType.Number, row => row.AreaM2),
                },
                row => new[] { row.Code, row.CustomerName, row.PrinterDisplay, row.MaterialDisplay, row.PostProcessDisplay },
                quickStatusMatcher: null,
                clock: clock);
        }

        public TableFilterEngine<OrderRowItem> FilterEngine { get; }
        public IReadOnlyList<OrderRowItem> Rows
        {
            get => _rows;
            private set => SetProperty(ref _rows, value);
        }

        public DateTime? FromDate
        {
            get => _fromDate;
            set
            {
                if (SetProperty(ref _fromDate, value?.Date)) OnPropertyChanged(nameof(CanExport));
            }
        }

        public DateTime? ThroughDate
        {
            get => _throughDate;
            set
            {
                if (SetProperty(ref _throughDate, value?.Date)) OnPropertyChanged(nameof(CanExport));
            }
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set
            {
                if (SetProperty(ref _isLoading, value)) OnPropertyChanged(nameof(CanExport));
            }
        }

        public bool CanExport => !IsLoading && _appliedFrom.HasValue &&
            FromDate == _appliedFrom && ThroughDate == _appliedThrough;

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public IReadOnlyCollection<long> SelectedIds => _selectedIds;

        public void SetSelection(IEnumerable<long> selectedIds)
        {
            _selectedIds.Clear();
            foreach (long id in selectedIds)
            {
                _selectedIds.Add(id);
            }
        }

        public void UpdateSelection(IEnumerable<long> addedIds, IEnumerable<long> removedIds)
        {
            foreach (long id in removedIds)
            {
                _selectedIds.Remove(id);
            }
            foreach (long id in addedIds)
            {
                _selectedIds.Add(id);
            }
        }

        public void ClearSelection() => _selectedIds.Clear();

        public void CancelBackgroundWork() => _load?.Cancel();

        public async Task LoadAsync(CancellationToken ct = default)
        {
            CancelBackgroundWork();
            _appliedFrom = null;
            _appliedThrough = null;
            OnPropertyChanged(nameof(CanExport));
            if (FromDate is not DateTime from || ThroughDate is not DateTime through || from > through)
            {
                StatusMessage = _loc.Get(LocalizationKeys.StatisticsInvalidRange);
                return;
            }

            using var load = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _load = load;
            IsLoading = true;
            StatusMessage = string.Empty;
            try
            {
                var rows = new List<OrderListItemResponse>();
                var ids = new HashSet<long>();
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                do
                {
                    OrderListResponse page = await _api.ListOrderStatisticsAsync(from, through, cursor, load.Token);
                    load.Token.ThrowIfCancellationRequested();
                    rows.AddRange(page.Items.Where(row => ids.Add(row.Id)));
                    cursor = page.NextCursor;
                    if (!string.IsNullOrEmpty(cursor) && !cursors.Add(cursor!))
                    {
                        throw new InvalidOperationException("Statistics returned a repeated cursor.");
                    }
                }
                while (!string.IsNullOrEmpty(cursor));

                Dictionary<long, string> postProcesses = _catalog.PostProcesses.ToDictionary(item => item.Id, item => item.Name);
                _selectedIds.Clear();
                Rows = rows.Select(row => new OrderRowItem(row, _loc, false, postProcessNames: postProcesses)).ToArray();
                _appliedFrom = from;
                _appliedThrough = through;
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(_load, load))
                {
                    StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                }
            }
            finally
            {
                if (ReferenceEquals(_load, load))
                {
                    _load = null;
                    IsLoading = false;
                }
            }
        }

        public FilteredExportDocument? BuildExportDocument(string exportedBy, IReadOnlyCollection<long>? selectedIds = null)
        {
            if (!CanExport)
            {
                return null;
            }
            var selected = new HashSet<long>(selectedIds ?? _selectedIds);
            OrderRowItem[] rows = Rows.Where(row => (selected.Count == 0 || selected.Contains(row.Id)) &&
                FilterEngine.Matches(row)).ToArray();
            if (rows.Length == 0)
            {
                StatusMessage = _loc.Get(LocalizationKeys.StatisticsNoRowsToExport);
                return null;
            }
            StatusMessage = string.Empty;
            return new FilteredExportDocument
            {
                Columns = new[]
                {
                    Column(LocalizationKeys.ColCode), Column(LocalizationKeys.ColCustomer), Column(LocalizationKeys.ColStatus),
                    Column(LocalizationKeys.ColReceivedDate), Column(LocalizationKeys.ColDoneAt), Column(LocalizationKeys.ColExpectedDelivery),
                    Column(LocalizationKeys.ColPrinter), Column(LocalizationKeys.ColMaterial), Column(LocalizationKeys.ColPostProcesses),
                    Column(LocalizationKeys.ColQuantity, true), Column(LocalizationKeys.ColAreaM2, true),
                },
                Rows = rows.Select(row => (IReadOnlyList<FilteredExportCell>)new[]
                {
                    FilteredExportCell.Text(row.Code), FilteredExportCell.Text(row.CustomerName), FilteredExportCell.Text(row.StatusText),
                    FilteredExportCell.Text(row.ReceivedDateText), FilteredExportCell.Text(ViewModelHelpers.FormatDoneAt(row.Source.DoneAt)),
                    FilteredExportCell.Text(row.ExpectedDeliveryText), FilteredExportCell.Text(row.PrinterDisplay),
                    FilteredExportCell.Text(row.MaterialDisplay), FilteredExportCell.Text(row.PostProcessDisplay),
                    row.QuantityValue is long quantity ? FilteredExportCell.Number(quantity, isInteger: true) : FilteredExportCell.Text(string.Empty),
                    row.AreaM2 is decimal area ? FilteredExportCell.Number(area) : FilteredExportCell.Text(string.Empty),
                }).ToArray(),
                MetadataRows = new[]
                {
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedBy), exportedBy),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedAt),
                        _clock().ToOffset(FilterValueHelper.VietnamOffset).ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaSourceTable), _loc.Get(LocalizationKeys.AdminSubTabCrossStats)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaServerFilters),
                        string.Format(CultureInfo.InvariantCulture, "{0:yyyy-MM-dd} / {1:yyyy-MM-dd}", _appliedFrom, _appliedThrough)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaClientFilters),
                        string.Join("; ", FilterEngine.BuildActiveChips(_loc).Select(chip => chip.Label))),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaRowScope), $"{rows.Length} / {Rows.Count}"),
                },
            };
        }

        private FilteredExportColumn Column(string key, bool numeric = false) => new(_loc.Get(key), numeric);
    }
}
