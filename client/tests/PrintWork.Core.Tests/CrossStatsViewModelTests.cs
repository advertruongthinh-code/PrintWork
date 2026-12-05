using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class CrossStatsViewModelTests
    {
        [Fact]
        public async Task QuarterUsesVietnamTimeAndExcelUsesEveryPageAndTheColumnFilter()
        {
            using var tmp = new TempDirScope();
            int requests = 0;
            using var handler = new StubHttpHandler((request, _) =>
            {
                Uri uri = request.RequestUri!;
                Assert.Equal("/api/order-statistics", uri.AbsolutePath);
                Assert.Contains("from=2026-10-01", uri.Query);
                Assert.Contains("through=2026-12-31", uri.Query);
                requests++;
                bool last = uri.Query.Contains("cursor=second");
                var items = last
                    ? new[] { new OrderListItemResponse { Id = 201, Code = "LAST", CustomerName = "Viet Nam" } }
                    : Enumerable.Range(1, 200).Select(id => new OrderListItemResponse
                    {
                        Id = id, Code = "PW-" + id, CustomerName = id == 1 ? "Viet Nam" : "Other",
                    }).ToArray();
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    JsonSerializer.Serialize(new OrderListResponse { Items = items.ToList(), NextCursor = last ? null : "second" }));
            });
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new CrossStatsViewModel(api, new CatalogStore(), loc,
                () => new DateTimeOffset(2026, 9, 30, 18, 0, 0, TimeSpan.Zero));

            Assert.False(vm.CanExport);
            await vm.LoadAsync();
            Assert.True(vm.CanExport);
            Assert.Equal(2, requests);
            Assert.Equal(201, vm.Rows.Count);

            vm.FilterEngine.SetColumnFilter(new ColumnFilterCriterion
            {
                ColumnKey = "Customer",
                ExpressionText = "Viet",
                ParsedExpression = FilterExpressionParser.Parse("Viet", FilterColumnDataType.Text).Node,
            });

            Assert.Equal(new[] { "PW-1", "LAST" }, vm.BuildExportDocument("QA", Array.Empty<long>())!.Rows
                .Select(row => row[0].TextValue));
            Assert.Equal("LAST", Assert.Single(vm.BuildExportDocument("QA", new long[] { 2, 201 })!.Rows)[0].TextValue);
            Assert.Null(vm.BuildExportDocument("QA", new long[] { 2 }));
            Assert.Equal(loc.Get(LocalizationKeys.StatisticsNoRowsToExport), vm.StatusMessage);
            vm.ThroughDate = vm.ThroughDate!.Value.AddDays(-1);
            Assert.False(vm.CanExport);
        }

        [Fact]
        public async Task LatePageFailureNeverPublishesPartialRowsOrEnablesExcel()
        {
            using var tmp = new TempDirScope();
            using var handler = new StubHttpHandler((request, _) =>
                request.RequestUri!.Query.Contains("cursor=")
                    ? StubHttpHandler.JsonResponse(HttpStatusCode.BadRequest, "{\"error_code\":\"validation_failed\"}")
                    : StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":1,\"code\":\"PARTIAL\"}],\"next_cursor\":\"more\"}"));
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, new CatalogStore(), new TestLocalizationProvider(), () => DateTimeOffset.UtcNow);
            await vm.LoadAsync();
            Assert.False(vm.IsLoading);
            Assert.False(vm.CanExport);
            Assert.Empty(vm.Rows);
            Assert.Null(vm.BuildExportDocument("QA", Array.Empty<long>()));
            Assert.NotEmpty(vm.StatusMessage);
        }
    }
}
