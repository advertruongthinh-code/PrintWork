using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public sealed class CatalogStore
    {
        private readonly object _sync = new();
        private IReadOnlyList<PrinterRecord> _printers = Array.Empty<PrinterRecord>();
        private IReadOnlyList<SimpleCatalogRecord> _materials = Array.Empty<SimpleCatalogRecord>();
        private IReadOnlyList<SimpleCatalogRecord> _postProcesses = Array.Empty<SimpleCatalogRecord>();
        private IReadOnlyDictionary<long, IReadOnlyList<long>> _printerMaterials =
            new Dictionary<long, IReadOnlyList<long>>();

        private IReadOnlyDictionary<long, string> _printerMaterialTokens = new Dictionary<long, string>();

        public string GetPrinterMaterialsReadToken(long printerId)
        {
            lock (_sync)
            {
                return _printerMaterialTokens.TryGetValue(printerId, out string? token) ? token : string.Empty;
            }
        }

        public event EventHandler? CatalogsChanged;

        public IReadOnlyList<PrinterRecord> Printers
        {
            get { lock (_sync) { return _printers; } }
        }

        public IReadOnlyList<SimpleCatalogRecord> Materials
        {
            get { lock (_sync) { return _materials; } }
        }

        public IReadOnlyList<SimpleCatalogRecord> PostProcesses
        {
            get { lock (_sync) { return _postProcesses; } }
        }

        public IReadOnlyDictionary<long, IReadOnlyList<long>> PrinterMaterials
        {
            get { lock (_sync) { return _printerMaterials; } }
        }

        public Dictionary<long, List<long>> ToMutablePrinterMaterialsDictionary()
        {
            lock (_sync)
            {
                var copy = new Dictionary<long, List<long>>(_printerMaterials.Count);
                foreach (KeyValuePair<long, IReadOnlyList<long>> kv in _printerMaterials)
                {
                    copy[kv.Key] = new List<long>(kv.Value);
                }
                return copy;
            }
        }

        public async Task RefreshAsync(ApiClient apiClient, CancellationToken ct = default)
        {
            if (apiClient is null)
            {
                throw new ArgumentNullException(nameof(apiClient));
            }

            Task<List<PrinterRecord>> printersTask = apiClient.ListPrintersAsync(ct);
            Task<List<SimpleCatalogRecord>> materialsTask = apiClient.ListMaterialsAsync(ct);
            Task<List<SimpleCatalogRecord>> postProcessesTask = apiClient.ListPostProcessesAsync(ct);
            await Task.WhenAll(printersTask, materialsTask, postProcessesTask);

            List<PrinterRecord> printers = (await printersTask)
                .OrderBy(p => p.SortOrder)
                .ThenBy(p => p.Id)
                .ToList();
            List<SimpleCatalogRecord> materials = (await materialsTask)
                .OrderBy(m => m.SortOrder)
                .ThenBy(m => m.Id)
                .ToList();
            List<SimpleCatalogRecord> postProcesses = (await postProcessesTask)
                .OrderBy(pp => pp.SortOrder)
                .ThenBy(pp => pp.Id)
                .ToList();

            Task<KeyValuePair<long, PrinterMaterialsPayload>>[] matrixTasks = printers
                .Select(async p =>
                {
                    PrinterMaterialsPayload snapshot = await apiClient.GetPrinterMaterialsSnapshotAsync(p.Id, ct);
                    return new KeyValuePair<long, PrinterMaterialsPayload>(p.Id, snapshot);
                })
                .ToArray();
            KeyValuePair<long, PrinterMaterialsPayload>[] matrixPairs = await Task.WhenAll(matrixTasks);

            var nextMatrix = new Dictionary<long, IReadOnlyList<long>>(matrixPairs.Length);
            var nextTokens = new Dictionary<long, string>(matrixPairs.Length);
            foreach (KeyValuePair<long, PrinterMaterialsPayload> pair in matrixPairs)
            {
                nextMatrix[pair.Key] = pair.Value.MaterialIds.Distinct().ToArray();
                nextTokens[pair.Key] = pair.Value.ReadToken;
            }

            lock (_sync)
            {
                var previousPrinters = _printers.ToDictionary(printer => printer.Id);
                for (int i = 0; i < printers.Count; i++)
                {
                    PrinterRecord current = printers[i];
                    if (!string.IsNullOrEmpty(current.ReadToken) &&
                        previousPrinters.TryGetValue(current.Id, out PrinterRecord? previous) &&
                        previous.ReadToken == current.ReadToken)
                    {
                        printers[i] = previous;
                    }
                }
                _printers = printers.AsReadOnly();
                _materials = materials.AsReadOnly();
                _postProcesses = postProcesses.AsReadOnly();
                _printerMaterials = nextMatrix;
                _printerMaterialTokens = nextTokens;
            }

            CatalogsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetSnapshot(
            IEnumerable<PrinterRecord> printers,
            IEnumerable<SimpleCatalogRecord> materials,
            IEnumerable<SimpleCatalogRecord> postProcesses,
            IDictionary<long, List<long>> printerMaterials)
        {
            var pList = printers.OrderBy(p => p.SortOrder).ThenBy(p => p.Id).ToList().AsReadOnly();
            var mList = materials.OrderBy(m => m.SortOrder).ThenBy(m => m.Id).ToList().AsReadOnly();
            var ppList = postProcesses.OrderBy(pp => pp.SortOrder).ThenBy(pp => pp.Id).ToList().AsReadOnly();
            var matrix = new Dictionary<long, IReadOnlyList<long>>(printerMaterials.Count);
            foreach (KeyValuePair<long, List<long>> kv in printerMaterials)
            {
                matrix[kv.Key] = kv.Value.Distinct().ToArray();
            }

            lock (_sync)
            {
                _printers = pList;
                _materials = mList;
                _postProcesses = ppList;
                _printerMaterials = matrix;
                _printerMaterialTokens = new Dictionary<long, string>();
            }

            CatalogsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void UpsertPrinter(PrinterRecord printer)
        {
            if (printer is null)
            {
                throw new ArgumentNullException(nameof(printer));
            }

            lock (_sync)
            {
                var next = _printers.Where(p => p.Id != printer.Id).ToList();
                next.Add(printer);
                _printers = next.OrderBy(p => p.SortOrder).ThenBy(p => p.Id).ToList().AsReadOnly();
            }

            CatalogsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void UpsertSimple(string kind, SimpleCatalogRecord item)
        {
            if (item is null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            lock (_sync)
            {
                if (string.Equals(kind, "materials", StringComparison.Ordinal))
                {
                    var next = _materials.Where(m => m.Id != item.Id).ToList();
                    next.Add(item);
                    _materials = next.OrderBy(m => m.SortOrder).ThenBy(m => m.Id).ToList().AsReadOnly();
                }
                else if (string.Equals(kind, "post-processes", StringComparison.Ordinal))
                {
                    var next = _postProcesses.Where(pp => pp.Id != item.Id).ToList();
                    next.Add(item);
                    _postProcesses = next.OrderBy(pp => pp.SortOrder).ThenBy(pp => pp.Id).ToList().AsReadOnly();
                }
                else
                {
                    throw new ArgumentException($"Unsupported catalog kind: {kind}", nameof(kind));
                }
            }

            CatalogsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetPrinterMaterials(long printerId, IEnumerable<long> materialIds, string readToken = "")
        {
            long[] distinct = materialIds?.Distinct().ToArray() ?? Array.Empty<long>();
            lock (_sync)
            {
                var next = new Dictionary<long, IReadOnlyList<long>>(_printerMaterials.Count);
                foreach (KeyValuePair<long, IReadOnlyList<long>> kv in _printerMaterials)
                {
                    next[kv.Key] = kv.Value;
                }
                next[printerId] = distinct;
                _printerMaterials = next;
                var tokens = _printerMaterialTokens.ToDictionary(pair => pair.Key, pair => pair.Value);
                tokens[printerId] = readToken;
                _printerMaterialTokens = tokens;
            }

            CatalogsChanged?.Invoke(this, EventArgs.Empty);
        }

        public PrinterRecord? FindPrinter(long? printerId)
        {
            if (!printerId.HasValue)
            {
                return null;
            }
            lock (_sync)
            {
                return _printers.FirstOrDefault(p => p.Id == printerId.Value);
            }
        }

        public SimpleCatalogRecord? FindMaterial(long? materialId)
        {
            if (!materialId.HasValue)
            {
                return null;
            }
            lock (_sync)
            {
                return _materials.FirstOrDefault(m => m.Id == materialId.Value);
            }
        }

        public SimpleCatalogRecord? FindPostProcess(long postProcessId)
        {
            lock (_sync)
            {
                return _postProcesses.FirstOrDefault(pp => pp.Id == postProcessId);
            }
        }
    }
}
