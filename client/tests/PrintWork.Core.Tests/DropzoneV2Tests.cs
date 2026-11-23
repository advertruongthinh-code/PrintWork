using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class DropzoneV2Tests
    {
        [Fact]
        public void DropzonePathResolver_Supports_Unc_And_MappedDrives_And_Rejects_Recycle_Or_Outside()
        {
            const string configuredRoot = @"\\10.0.0.10\XuatFile";

            Assert.True(DropzonePathResolver.TryResolve(
                @"\\10.0.0.10\XuatFile\ThietKe01\KhachA\banner.tif",
                configuredRoot,
                out string rel1,
                out DropzonePathRejectionReason r1,
                _ => null,
                _ => false));
            Assert.Equal("ThietKe01/KhachA/banner.tif", rel1);
            Assert.Equal(DropzonePathRejectionReason.None, r1);

            Assert.True(DropzonePathResolver.TryResolve(
                @"\\NAS\XuatFile\Sub\a.PDF",
                configuredRoot,
                out string rel2,
                out _,
                _ => null,
                _ => false));
            Assert.Equal("Sub/a.PDF", rel2);

            Assert.True(DropzonePathResolver.TryResolve(
                @"Z:\Taimes\poster.jpg",
                configuredRoot,
                out string rel3,
                out _,
                drive => drive == "Z:" ? @"\\10.0.0.10\XuatFile" : null,
                _ => false));
            Assert.Equal("Taimes/poster.jpg", rel3);

            Assert.True(DropzonePathResolver.TryResolve(
                @"Y:\Taimes\poster.jpg",
                configuredRoot,
                out string rel4,
                out _,
                drive => drive == "Y:" ? @"\\10.0.0.10\XuatFile\ThietKe01" : null,
                _ => false));
            Assert.Equal("ThietKe01/Taimes/poster.jpg", rel4);

            Assert.False(DropzonePathResolver.TryResolve(
                @"C:\Users\a\test.tif",
                configuredRoot,
                out _,
                out DropzonePathRejectionReason rLocal,
                _ => null,
                _ => false));
            Assert.Equal(DropzonePathRejectionReason.OutsideXuatFile, rLocal);

            Assert.False(DropzonePathResolver.TryResolve(
                @"\\10.0.0.10\SanXuat\2026\a.tif",
                configuredRoot,
                out _,
                out DropzonePathRejectionReason rSanXuat,
                _ => null,
                _ => false));
            Assert.Equal(DropzonePathRejectionReason.OutsideXuatFile, rSanXuat);

            foreach (string junk in new[]
            {
                @"\\10.0.0.10\XuatFile\#recycle\a.tif",
                @"\\10.0.0.10\XuatFile\@eaDir\a.tif",
                @"\\10.0.0.10\XuatFile\~$temp.tif",
                @"\\10.0.0.10\XuatFile\.hidden.tif",
            })
            {
                Assert.False(DropzonePathResolver.TryResolve(
                    junk,
                    configuredRoot,
                    out _,
                    out DropzonePathRejectionReason rSys,
                    _ => null,
                    _ => false));
                Assert.Equal(DropzonePathRejectionReason.ForbiddenSystemSegment, rSys);
            }

            Assert.False(DropzonePathResolver.TryResolve(
                @"\\10.0.0.10\XuatFile\design.cdr",
                configuredRoot,
                out _,
                out DropzonePathRejectionReason rExt,
                _ => null,
                _ => false));
            Assert.Equal(DropzonePathRejectionReason.UnsupportedExtension, rExt);

            Assert.False(DropzonePathResolver.TryResolve(
                @"\\10.0.0.10\XuatFile\ThietKe01",
                configuredRoot,
                out _,
                out DropzonePathRejectionReason rDir,
                _ => null,
                _ => true));
            Assert.Equal(DropzonePathRejectionReason.DirectoryNotAllowed, rDir);
        }

        [Fact]
        public async Task OfficeShellViewModel_Stages_Removes_Tracks_Missing_And_Initializes_In_Parallel()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();
            var dropzoneStateJson = new[]
            {
                "{\"items\":[]}",
            };

            using var handler = new StubHttpHandler((req, body) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/dropzone/files" && req.Method.Method == "POST")
                {
                    dropzoneStateJson[0] = "{\"items\":[{\"rel_path\":\"ThietKe01/banner.tif\",\"size_bytes\":1024,\"modified_at\":1795300000000,\"state\":\"ready\",\"attached_order_code\":null},{\"rel_path\":\"ThietKe01/deleted.tif\",\"size_bytes\":0,\"modified_at\":0,\"state\":\"missing\",\"attached_order_code\":null}]}";
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        "{\"added\":[\"ThietKe01/banner.tif\",\"ThietKe01/deleted.tif\"],\"already_present\":[],\"rejected\":[]," + dropzoneStateJson[0].Substring(1));
                }
                if (path == "/api/dropzone/files/remove" && req.Method.Method == "POST")
                {
                    dropzoneStateJson[0] = "{\"items\":[{\"rel_path\":\"ThietKe01/banner.tif\",\"size_bytes\":1024,\"modified_at\":1795300000000,\"state\":\"ready\",\"attached_order_code\":null}]}";
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        "{\"removed\":[\"ThietKe01/deleted.tif\"],\"skipped_attached\":[]," + dropzoneStateJson[0].Substring(1));
                }
                if (path == "/api/dropzone/files")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, dropzoneStateJson[0]);
                }
                if (path == "/api/catalogs/printers")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":1,\"code\":\"T1\",\"name\":\"Taimes\",\"max_width_mm\":3200,\"active\":true}]}");
                }
                if (path == "/api/catalogs/printers/1/materials")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"material_ids\":[10]}");
                }
                if (path == "/api/reports/monthly")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"year_month\":\"2026-11\",\"live_total_orders\":0,\"live_total_area_mm2\":0,\"reports\":[],\"live_items\":[]}");
                }
                if (path == "/api/admin/settings")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"file_retention_days\":14}");
                }
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"next_cursor\":null}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            await vm.InitializeAsync(new ActorInfo { Username = "boss", DisplayName = "Boss", RoleCode = "manager" });
            Assert.Empty(vm.DropzoneFiles);
            Assert.Single(vm.Printers);

            bool staged = await vm.StageDropzoneLocalPathsAsync(
                new[]
                {
                    @"\\10.0.0.10\XuatFile\ThietKe01\banner.tif",
                    @"Z:\ThietKe01\deleted.tif",
                    @"\\10.0.0.10\XuatFile\#recycle\junk.tif",
                    @"C:\local\bad.tif",
                },
                drive => drive == "Z:" ? @"\\10.0.0.10\XuatFile" : null,
                _ => false);

            Assert.True(staged);
            Assert.Equal(2, vm.DropzoneFiles.Count);
            Assert.True(vm.DropzoneFiles[0].IsSelectableForDraft);
            Assert.False(vm.DropzoneFiles[0].IsMissing);

            DropzoneRowItem missingRow = vm.DropzoneFiles[1];
            Assert.True(missingRow.IsMissing);
            Assert.True(missingRow.IsAlertHighlighted);
            Assert.False(missingRow.IsSelectableForDraft);
            Assert.Equal("-", missingRow.SizeText);

            RecordedRequest? stageReq = handler.Requests.Find(r => r.PathAndQuery == "/api/dropzone/files" && r.Method.Method == "POST");
            Assert.NotNull(stageReq);
            using (JsonDocument doc = JsonDocument.Parse(stageReq!.Body))
            {
                JsonElement arr = doc.RootElement.GetProperty("rel_paths");
                Assert.Equal(2, arr.GetArrayLength());
            }

            bool removed = await vm.RemoveDropzoneFilesAsync(new List<string> { "ThietKe01/deleted.tif" });
            Assert.True(removed);
            Assert.Single(vm.DropzoneFiles);

            dropzoneStateJson[0] = "{\"items\":[]}";
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed" });
            Assert.Empty(vm.DropzoneFiles);
        }
    }
}
