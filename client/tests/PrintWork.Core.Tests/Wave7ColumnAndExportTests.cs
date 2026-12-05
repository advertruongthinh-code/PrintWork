using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Xml.Linq;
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

        [Fact]
        public void OrderRecordDeserializesExpectedDeliveryAndRowItemPropagatesIt()
        {
            const string json = "{\"id\":7,\"code\":\"DH-007\",\"status\":\"pending\",\"expected_delivery_at\":1796146200}";
            OrderListItemResponse? dto = System.Text.Json.JsonSerializer.Deserialize<OrderListItemResponse>(json);
            Assert.NotNull(dto);
            Assert.Equal(1796146200L, dto!.ExpectedDeliveryAt);

            var row = new OrderRowItem(dto, new TestLocalizationProvider(), isAlertHighlighted: false);
            Assert.Equal(1796146200L, row.ExpectedDeliveryAt);
        }

        [Fact]
        public void LocalXlsxExportContainsExpectedDeliveryColumnAndUtcPlus7Value()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "0.7.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, store, new LocalSmbProbe(store), loc);
            vm.SetActor(new ActorInfo { Username = "coord01", DisplayName = "Coordinator", RoleCode = "coordinator" });

            long epoch = new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            OrderRowItem withDelivery = BuildRow(loc, 11, "DH-011", epoch);
            OrderRowItem withoutDelivery = BuildRow(loc, 12, "DH-012", null);

            string path = Path.Combine(tmp.Path, "delivery.xlsx");
            vm.ExportFilteredOrdersToXlsx(path, new[] { withDelivery, withoutDelivery });
            string sheet = ReadSheetXml(path);
            Assert.Contains(loc.Get(LocalizationKeys.ColExpectedDelivery), sheet);
            Assert.Contains("02/12/2026 12:30 AM", sheet);
        }

        [Fact]
        public void LocalXlsxExportUsesSelectedRowsWhenAnySelectedElseFilteredRows()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "0.7.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, store, new LocalSmbProbe(store), loc);
            vm.SetActor(new ActorInfo { Username = "coord01", DisplayName = "Coordinator", RoleCode = "coordinator" });

            OrderRowItem a = BuildRow(loc, 21, "DH-AAA", null);
            OrderRowItem b = BuildRow(loc, 22, "DH-BBB", null);

            string selectedPath = Path.Combine(tmp.Path, "selected.xlsx");
            vm.ExportFilteredOrdersToXlsx(selectedPath, new[] { a, b }, new[] { b });
            string selectedSheet = ReadSheetXml(selectedPath);
            Assert.Contains("DH-BBB", selectedSheet);
            Assert.DoesNotContain("DH-AAA", selectedSheet);

            string filteredPath = Path.Combine(tmp.Path, "filtered.xlsx");
            vm.ExportFilteredOrdersToXlsx(filteredPath, new[] { a, b }, Array.Empty<OrderRowItem>());
            string filteredSheet = ReadSheetXml(filteredPath);
            Assert.Contains("DH-AAA", filteredSheet);
            Assert.Contains("DH-BBB", filteredSheet);
        }

        [Theory]
        [InlineData(LocalizationKeys.ColExpectedDelivery, "Th\u1eddi \u0111i\u1ec3m giao d\u1ef1 ki\u1ebfn")]
        [InlineData(LocalizationKeys.ColDoneAt, "Th\u1eddi \u0111i\u1ec3m ho\u00e0n th\u00e0nh")]
        public void OrderTimeColumnLabelsMatchTheApprovedNames(string key, string expected)
        {
            XDocument resx = XDocument.Load(Path.Combine(FindDesktopDir(), "Resources", "Strings.resx"));
            string? value = resx.Descendants("data")
                .Where(d => (string?)d.Attribute("name") == key)
                .Select(d => d.Element("value")?.Value)
                .FirstOrDefault();
            Assert.Equal(expected, value);
        }

        [Fact]
        public void CompletionTimeRemainsVisibleAfterReopenAndKeepsOriginalPrecisionUntilEdited()
        {
            var localMidnight = new DateTimeOffset(2026, 12, 2, 0, 30, 0, TimeSpan.FromHours(7));
            long originalMs = localMidnight.ToUnixTimeMilliseconds() + 42_123;
            var order = new OrderRecord { Id = 11, Status = "done", DoneAt = originalMs };
            var detail = new OrderDetailResponse { Order = order };
            var vm = new OrderDetailViewModel(new TestLocalizationProvider());
            vm.SetRole("coordinator");
            vm.LoadDetail(detail);
            Assert.True(vm.ShowCompletionTime);
            Assert.True(vm.CanEditCompletionTime);
            Assert.True(vm.RequiresCompletionEditReason);
            Assert.Equal("02/12/2026 12:30 AM", vm.CompletionTimeText);
            Assert.Equal(localMidnight.ToUnixTimeSeconds(), vm.CompletionEditSeconds);
            Assert.False(vm.HasCompletionEdit);
            Assert.Equal(originalMs, vm.CurrentDetail?.Order.DoneAt);
            vm.CompletionEditSeconds += 60;
            Assert.True(vm.HasCompletionEdit);

            vm.SetRole("manager");
            Assert.False(vm.RequiresCompletionEditReason);
            vm.SetRole("operator");
            Assert.False(vm.CanEditCompletionTime);
            vm.SetRole("coordinator");
            order.Status = "pending";
            vm.LoadDetail(detail);
            Assert.True(vm.ShowCompletionTime);
            Assert.False(vm.CanEditCompletionTime);

            order.Status = "done";
            order.DoneAt = null;
            vm.LoadDetail(detail);
            Assert.True(vm.ShowCompletionTime);
            Assert.Equal("-", vm.CompletionTimeText);
            Assert.Null(vm.CompletionEditSeconds);
            Assert.False(vm.HasCompletionEdit);
        }

        [Fact]
        public void ColumnFilterPopupUsesClaudePopoverStyling()
        {
            string xaml = File.ReadAllText(Path.Combine(FindDesktopDir(), "Controls", "ColumnFilterPopup.xaml"));
            string styles = File.ReadAllText(Path.Combine(FindDesktopDir(), "Themes", "BaseStyles.xaml"));
            Assert.Contains("Width=\"282\"", xaml);
            Assert.Contains("Style=\"{StaticResource TablePopoverFrameStyle}\"", xaml);
            int frameStart = styles.IndexOf("x:Key=\"TablePopoverFrameStyle\"", StringComparison.Ordinal);
            Assert.True(frameStart >= 0);
            int frameEnd = styles.IndexOf("</Style>", frameStart, StringComparison.Ordinal);
            Assert.True(frameEnd > frameStart);
            string frame = styles.Substring(frameStart, frameEnd - frameStart);
            Assert.Contains("Property=\"CornerRadius\" Value=\"14\"", frame);
            Assert.Contains("ElevatedSurfaceBrush", frame);
            Assert.Contains("BorderSubtleBrush", frame);
        }

        [Fact]
        public void TableFilterControllerAnchorsPopupToClickedTriggerAndClosesOnOutsideClick()
        {
            string cs = File.ReadAllText(Path.Combine(FindDesktopDir(), "Controls", "TableFilterController.cs"));
            Assert.Contains("PlacementTarget = e.Anchor", cs);
            Assert.Contains("PlacementMode.Bottom", cs);
            Assert.Contains("StaysOpen = false", cs);
        }

        [Fact]
        public void ExplorerSelectionBehaviorContract()
        {
            string controls = Path.Combine(FindDesktopDir(), "Controls");
            string cs = File.ReadAllText(Path.Combine(controls, "ExplorerSelectionBehavior.cs"));
            Assert.Contains("RegisterAttached", cs);
            Assert.Contains("DataGridSelectionMode.Extended", cs);
            Assert.Contains("DataGridSelectionUnit.FullRow", cs);
            Assert.Contains("list.SelectionMode = SelectionMode.Extended", cs);
            Assert.Contains("selector.Loaded += OnSelectorLoaded", cs);
            Assert.Contains("selector.Loaded -= OnSelectorLoaded", cs);
            Assert.Contains("PreviewKeyDown", cs);
            Assert.Contains("Key.Escape", cs);
            Assert.Contains("UnselectAll()", cs);
            Assert.Contains("PreviewMouseLeftButtonDown", cs);
            Assert.Contains("PreviewMouseRightButtonDown", cs);
            Assert.Contains("DataGridRow", cs);
            Assert.Contains("DataGridColumnHeader", cs);
            Assert.Contains("ListBoxItem", cs);
            Assert.Contains("GridViewColumnHeader", cs);
            Assert.Contains("ScrollBar", cs);
            Assert.Contains("Thumb", cs);
            Assert.Contains("ButtonBase", cs);

            Assert.False(File.Exists(Path.Combine(controls, "MarqueeSelectionAdorner.cs")));
            Assert.False(File.Exists(Path.Combine(controls, "IPlaceholderRow.cs")));

            string baseStyles = File.ReadAllText(Path.Combine(FindDesktopDir(), "Themes", "BaseStyles.xaml"));
            Assert.Contains("ExplorerSelectionBehavior.IsEnabled", baseStyles);

            string dropzoneView = File.ReadAllText(Path.Combine(controls, "DropzoneExplorerView.xaml"));
            string dropzoneCode = File.ReadAllText(Path.Combine(controls, "DropzoneExplorerView.xaml.cs"));
            Assert.Contains("ExplorerSelectionBehavior.IsEnabled=\"True\"", dropzoneView);
            Assert.Contains("Key.Delete", dropzoneCode);
            Assert.Contains("await ExecuteRemoveFromSelectionAsync()", dropzoneCode);
        }

        [Fact]
        public void QuickAddRowPresenterStaysOutsideDataGridItemsSource()
        {
            string cs = File.ReadAllText(Path.Combine(FindDesktopDir(), "Controls", "QuickAddRowPresenter.cs"));
            Assert.Contains("class QuickAddRowPresenter : Panel", cs);
            Assert.DoesNotContain("ItemsSource =", cs);
            Assert.DoesNotContain("SelectedItems.Add", cs);
        }

        private static OrderRowItem BuildRow(TestLocalizationProvider loc, long id, string code, long? expectedDeliveryAt)
        {
            return new OrderRowItem(
                new OrderListItemResponse
                {
                    Id = id,
                    Code = code,
                    Status = "pending",
                    UpdatedAt = 1700000000000,
                    ExpectedDeliveryAt = expectedDeliveryAt,
                },
                loc,
                isAlertHighlighted: false);
        }

        private static string FindDesktopDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, "src", "PrintWork.Desktop");
                if (Directory.Exists(direct))
                {
                    return direct;
                }
                string nested = Path.Combine(dir.FullName, "client", "src", "PrintWork.Desktop");
                if (Directory.Exists(nested))
                {
                    return nested;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate PrintWork.Desktop directory.");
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
