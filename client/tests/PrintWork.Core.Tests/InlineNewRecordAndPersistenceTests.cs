using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class InlineNewRecordAndPersistenceTests
    {
        [Fact]
        public async Task InlineNewOrder_StateMachine_FiltersMaterials_ParsesPerformer_UpdatesRecentLru_AndRetainsOnError()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catalog = new CatalogStore();
            catalog.SetSnapshot(
                new[]
                {
                    new PrinterRecord { Id = 1, Code = "P1", Name = "Taimes", Active = true, SortOrder = 10 },
                    new PrinterRecord { Id = 2, Code = "P2", Name = "Disabled", Active = false, SortOrder = 20 },
                },
                new[]
                {
                    new SimpleCatalogRecord { Id = 10, Name = "Hiflex", Active = true, SortOrder = 10 },
                    new SimpleCatalogRecord { Id = 11, Name = "Decal", Active = true, SortOrder = 20 },
                },
                Array.Empty<SimpleCatalogRecord>(),
                new Dictionary<long, List<long>> { [1] = new() { 10 } });

            var fixedNow = new DateTimeOffset(2026, 11, 24, 9, 0, 0, TimeSpan.FromHours(7));
            var vm = new InlineNewOrderViewModel(catalog, cfg, loc, () => fixedNow);

            // Collapsed by default
            Assert.False(vm.IsOpen);
            Assert.Single(vm.ActivePrinters);

            vm.Open();
            Assert.True(vm.IsOpen);
            Assert.Equal("24/11/2026", vm.ReceivedDateText);

            // Compatible materials filter when selecting Printer 1
            vm.SelectedMaterialId = 11;
            vm.SelectedPrinterId = 1;
            Assert.Single(vm.FilteredMaterials);
            Assert.Equal(10, vm.FilteredMaterials[0].Id);
            Assert.Null(vm.SelectedMaterialId);

            // Empty Customer blocks submission without firing callback
            int calls = 0;
            OrderDetailResponse? failedRes = await vm.SubmitAsync((_, _) =>
            {
                calls++;
                return Task.FromResult<OrderDetailResponse?>(null);
            });
            Assert.Null(failedRes);
            Assert.Equal(0, calls);
            Assert.Equal("Customer", vm.InvalidFieldKey);

            // Esc cancels & collapses cleanly
            vm.CustomerName = "Draft A";
            vm.CancelAndCollapse();
            Assert.False(vm.IsOpen);
            Assert.Equal(string.Empty, vm.CustomerName);

            // Retain input on callback failure
            vm.Open();
            vm.CustomerName = "Cty XYZ";
            vm.PerformerInput = "Nguyen Van A (nguyena)";
            await vm.SubmitAsync((_, _) => throw new InvalidOperationException("server rejected"));
            Assert.True(vm.IsOpen);
            Assert.Equal("Cty XYZ", vm.CustomerName);
            Assert.True(vm.HasValidationError);

            // Successful submission with Re-entrancy guard & Performer regex + RecentPerformers
            CreateManualOrderRequest? capturedReq = null;
            var blocker = new TaskCompletionSource<OrderDetailResponse?>();
            Task<OrderDetailResponse?> first = vm.SubmitAsync((req, _) =>
            {
                capturedReq = req;
                return blocker.Task;
            });
            Assert.True(vm.IsSubmitting);
            // Second Enter while submitting is ignored
            OrderDetailResponse? dup = await vm.SubmitAsync((_, _) => Task.FromResult<OrderDetailResponse?>(new OrderDetailResponse()));
            Assert.Null(dup);

            blocker.SetResult(new OrderDetailResponse { Order = new OrderRecord { Id = 99, Code = "PW-99" } });
            OrderDetailResponse? ok = await first;
            Assert.NotNull(ok);
            Assert.False(vm.IsOpen);
            Assert.False(vm.IsSubmitting);
            Assert.Equal("2026-11-24", capturedReq!.ReceivedDate);
            Assert.Equal("nguyena", capturedReq.PerformerUsername);
            Assert.Equal("Nguyen Van A", capturedReq.PerformerDisplayName);

            // Free-text performer without parentheses assigns trimmed to both Username & DisplayName
            (string? freeU, string? freeD) = InlineNewOrderViewModel.ParsePerformer("  tho-in-1  ");
            Assert.Equal("tho-in-1", freeU);
            Assert.Equal("tho-in-1", freeD);

            // Verify LRU cap of 30 RecentPerformers
            for (int i = 0; i < 35; i++)
            {
                cfg.AddRecentPerformer($"user{i}", $"User {i}");
            }
            UiPreferences savedPrefs = cfg.LoadUiPreferences();
            Assert.Equal(30, savedPrefs.RecentPerformers.Count);
            Assert.Equal("user34", savedPrefs.RecentPerformers[0].Username);
        }

        [Fact]
        public void InlineNewPrinter_And_SimpleCatalog_ValidateBounds_NoDefault3200_And_SortOrderPlus10()
        {
            using var tmp = new TempDirScope();
            var loc = new TestLocalizationProvider();
            var catalog = new CatalogStore();
            catalog.SetSnapshot(
                new[] { new PrinterRecord { Id = 1, Code = "P1", Name = "P1", SortOrder = 25 } },
                new[] { new SimpleCatalogRecord { Id = 1, Name = "Mat1", SortOrder = 40 } },
                new[] { new SimpleCatalogRecord { Id = 1, Name = "PP1", SortOrder = 30 } },
                new Dictionary<long, List<long>>());

            var printerVm = new InlineNewPrinterViewModel(catalog, loc);
            Assert.Equal(string.Empty, printerVm.MaxWidthMmText);
            printerVm.Open();
            printerVm.Code = "bad code!";
            printerVm.Name = "Valid Name";
            printerVm.MaxWidthMmText = "1600";
            Assert.False(printerVm.TryBuildPayload(out _, out _, out string badField));
            Assert.Equal("Code", badField);

            printerVm.Code = "P2";
            printerVm.MaxWidthMmText = "0";
            Assert.False(printerVm.TryBuildPayload(out _, out _, out badField));
            Assert.Equal("MaxWidthMm", badField);

            printerVm.MaxWidthMmText = "100001";
            Assert.False(printerVm.TryBuildPayload(out _, out _, out badField));

            printerVm.MaxWidthMmText = "3200";
            Assert.True(printerVm.TryBuildPayload(out CreateCatalogPayload? pPayload, out _, out _));
            Assert.Equal(3200u, pPayload!.MaxWidthMm);
            Assert.Equal(35, pPayload.SortOrder);

            var matVm = new InlineNewSimpleCatalogViewModel("materials", catalog, loc);
            matVm.Name = "PP Ngoai troi";
            Assert.True(matVm.TryBuildPayload(out CreateCatalogPayload? mPayload, out _));
            Assert.Equal(50, mPayload!.SortOrder);
        }

        [Fact]
        public void LocalConfigStore_CachesClientConfig_ReturnsDefensiveClones_And_PreservesLegacyColumnWidths()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);

            // Legacy v1 ui_prefs.json without ColumnLayoutSchemaVersion reads as 0 and keeps ColumnWidths
            const string legacyPrefsJson = "{\"ColumnWidths\":{\"office.0\":150,\"workshop.1\":120}}";
            File.WriteAllText(store.UiPrefsPath, legacyPrefsJson, Encoding.UTF8);

            UiPreferences legacy = store.LoadUiPreferences();
            Assert.Equal(0, legacy.ColumnLayoutSchemaVersion);
            Assert.Equal(150.0, legacy.ColumnWidths["office.0"]);

            legacy.ColumnLayoutSchemaVersion = 2;
            legacy.ColumnLayouts["office.orders.Code"] = new ColumnLayoutEntry { Width = 140, DisplayIndex = 0, IsVisible = true };
            store.SaveUiPreferences(legacy);

            UiPreferences upgraded = store.LoadUiPreferences();
            Assert.Equal(2, upgraded.ColumnLayoutSchemaVersion);
            Assert.Equal(150.0, upgraded.ColumnWidths["office.0"]);
            Assert.Equal(140.0, upgraded.ColumnLayouts["office.orders.Code"].Width);

            // ClientConfig RAM cache + defensive Clone() isolation
            ClientConfig c1 = store.LoadConfig();
            c1.DeviceId = "MUTATED-IN-MEMORY";
            ClientConfig c2 = store.LoadConfig();
            Assert.NotEqual("MUTATED-IN-MEMORY", c2.DeviceId);

            c2.ServerBaseUrl = "https://updated.local:8443";
            store.SaveConfig(c2);
            ClientConfig c3 = store.LoadConfig();
            Assert.Equal("https://updated.local:8443", c3.ServerBaseUrl);

            // RecentPerformerEntry DisplayLabel round-trips cleanly via ParsePerformer
            var entry = new RecentPerformerEntry { Username = "tho01", DisplayName = "Tho In 01" };
            Assert.Equal("Tho In 01 (tho01)", entry.DisplayLabel);
            (string? u, string? d) = InlineNewOrderViewModel.ParsePerformer(entry.DisplayLabel);
            Assert.Equal("tho01", u);
            Assert.Equal("Tho In 01", d);
        }
    }
}
