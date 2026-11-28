using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class Wave7ColumnAndExportTests
    {
        [Fact]
        public void OrderRowAndDetailProjectNetworkZoneForManagerOnly()
        {
            var loc = new TestLocalizationProvider();
            var item = new OrderListItemResponse
            {
                Id = 1,
                Code = "DH-001",
                Status = "pending",
                UpdatedAt = 1700000000000,
                LastNetworkZone = "office_lan",
            };
            var row = new OrderRowItem(item, loc, isAlertHighlighted: false);
            Assert.Equal("office_lan", row.LastNetworkZone);
            Assert.Equal(loc.Get(LocalizationKeys.ZoneOfficeLan), row.LastNetworkZoneLabel);

            var detailVm = new OrderDetailViewModel(loc);
            detailVm.LoadDetail(new OrderDetailResponse { Order = new OrderRecord { Id = 1, Code = "DH-001", Status = "pending", LastNetworkZone = "external_internet" } });
            detailVm.SetRole("coordinator");
            Assert.False(detailVm.ShowNetworkZone);

            detailVm.SetRole("manager");
            Assert.True(detailVm.ShowNetworkZone);
            Assert.Equal(loc.Get(LocalizationKeys.ZoneExternalInternet), detailVm.LastNetworkZoneLabel);
        }

        [Fact]
        public async Task LocalXlsxExportIncludesNetworkZoneOnlyForManager()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "0.7.0", handler);
            var loc = new TestLocalizationProvider();

            var vm = new OfficeShellViewModel(api, store, new LocalSmbProbe(store), loc);
            var sampleRow = new OrderRowItem(
                new OrderListItemResponse
                {
                    Id = 10,
                    Code = "DH-010",
                    Status = "pending",
                    UpdatedAt = 1700000000000,
                    LastNetworkZone = "workshop_lan",
                },
                loc,
                isAlertHighlighted: false);

            vm.SetActor(new ActorInfo { Username = "coord01", DisplayName = "Coordinator", RoleCode = "coordinator" });
            string coordPath = Path.Combine(tmp.Path, "coord.xlsx");
            vm.ExportFilteredOrdersToXlsx(coordPath, new[] { sampleRow });
            string coordSheet = ReadSheetXml(coordPath);
            Assert.DoesNotContain(loc.Get(LocalizationKeys.ColLastNetworkZone), coordSheet);
            Assert.DoesNotContain(loc.Get(LocalizationKeys.ZoneWorkshopLan), coordSheet);

            vm.SetActor(new ActorInfo { Username = "mgr01", DisplayName = "Manager", RoleCode = "manager" });
            string mgrPath = Path.Combine(tmp.Path, "mgr.xlsx");
            vm.ExportFilteredOrdersToXlsx(mgrPath, new[] { sampleRow });
            string mgrSheet = ReadSheetXml(mgrPath);
            Assert.Contains(loc.Get(LocalizationKeys.ColLastNetworkZone), mgrSheet);
            Assert.Contains(loc.Get(LocalizationKeys.ZoneWorkshopLan), mgrSheet);
            await Task.CompletedTask;
        }

        [Fact]
        public void UpdateColumnPreferencesUpgradesToSchemaV3AndPreservesV2Entries()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            UiPreferences initial = store.LoadUiPreferences();
            initial.ColumnLayoutSchemaVersion = 2;
            initial.ColumnLayouts["office.orders.Customer"] = new ColumnLayoutEntry { Width = 148, DisplayIndex = 3 };
            store.SaveUiPreferences(initial);

            UiPreferences loadedV2 = store.LoadUiPreferences();
            Assert.Null(loadedV2.ColumnLayouts["office.orders.Customer"].IsVisible);

            UiPreferences updated = store.UpdateColumnPreferences(prefs =>
            {
                prefs.ColumnLayouts["office.orders.Printer"] = new ColumnLayoutEntry { Width = 130, DisplayIndex = 4, IsVisible = false };
            });

            Assert.Equal(3, updated.ColumnLayoutSchemaVersion);
            Assert.Equal(148, updated.ColumnLayouts["office.orders.Customer"].Width);
            Assert.Null(updated.ColumnLayouts["office.orders.Customer"].IsVisible);
            Assert.False(updated.ColumnLayouts["office.orders.Printer"].IsVisible);
        }

        private static string ReadSheetXml(string xlsxPath)
        {
            using ZipArchive zip = ZipFile.OpenRead(xlsxPath);
            ZipArchiveEntry entry = zip.Entries.First(e => e.FullName.EndsWith("sheet1.xml", StringComparison.OrdinalIgnoreCase));
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }
    }
}
