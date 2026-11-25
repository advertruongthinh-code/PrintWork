# Nâng cấp PrintWork Client: Lọc kiểu Access, Quản trị danh mục, Dòng New Record và Sắp xếp cột

* **Tác giả:** advertruongthinh-code
* **Trạng thái:** Đã duyệt (2026-11-24 — hoàn tất Chặng 9 qua 2 vòng)
* **Ngày:** 2026-11-24
* **Phạm vi:** Thuần phía client (`PrintWork.Core`, `PrintWork.Desktop`, `PrintWork.Core.Tests`) — giữ nguyên server Rust và SQLite trên `DS923+`.

--------------------------------------------------------------------------------

## Tổng quan

Tài liệu này đặc tả đợt nâng cấp thuần phía client cho ứng dụng desktop WPF (`.NET Framework 4.8`), giải quyết 4 nhóm bài toán vận hành tại văn phòng và xưởng in:

1. **Lọc kiểu Microsoft Access và xuất Excel `.xlsx`:** Lọc trực tiếp theo kiểu dữ liệu cột (`Văn bản`, `Số`, `Ngày`, `Trạng thái`) trên tiêu đề 1 dòng (`34px`) và lưới `HOẶC` nhiều hàng ở các bảng phân tích Văn phòng, giữ thanh tìm nhanh và chip trạng thái cơ bản, kèm xuất `.xlsx` 2 sheet đúng dữ liệu đang lọc.
2. **Tái thiết kế Tab 3 (`Danh mục & Thống kê`):** Tách thành 6 mục con một hàng ngang (`Máy in`, `Vật liệu`, `Gia công`, `Tương thích`, `Thống kê chéo`, `Hệ thống & Phiên`), mở quyền chỉ đọc cho Điều phối viên trên 5 mục đầu và bổ sung Thống kê chéo 2 chặng `Máy in x Vật liệu x Gia công`.
3. **Chuẩn hóa luồng thêm mới qua dòng `New Record`:** Dùng chung `PART_NewRecordRow` ghim dưới tiêu đề cột (mặc định thu gọn `0px`, mở bằng `+ Thêm mới` hoặc `Ctrl+N`) trên cả 4 bảng cho phép thêm (`Lệnh sản xuất`, `Máy in`, `Vật liệu`, `Gia công`), gỡ bỏ `ManualOrderDialog` và 3 thanh nhập liệu rời cũ.
4. **Sắp xếp lại cột và lưu bố cục có phiên bản:** Tối ưu thứ tự cột cho màn `1280x1024` (Văn phòng) và `1366x768` (Xưởng), bổ sung `Ngày nhận` ở Tab 1, đưa `Phiên bản` và `DS918+` lên nhóm cột đầu bảng Xưởng, nâng cấp `DataGridColumnPersistence` sang schema v2.

## Vấn đề cần giải quyết

* **Lọc `DataGridExtensions` thiếu kiểu dữ liệu và lệch xuất Excel:** Thư viện hiện tại so khớp chuỗi định dạng (`"14.40"`, `"-"`, ngày `vi-VN`), không dựng được biểu thức `HOẶC` nhiều hàng kiểu Access và chiếm cố định ~67px cho 2 tầng tiêu đề. Bảng Văn phòng thiếu cột `Ngày nhận`, còn `POST /api/exports/xlsx` chỉ lọc theo 6 tham số server (`done`), dễ làm sai lệch tổng `m²` khi xuất bảng đang lọc hoặc làm ẩn lệnh khẩn nếu KPI cảnh báo chạy theo bộ lọc tạm.
* **Tab Quản trị chật hẹp, khóa Điều phối viên và thiếu thống kê sử dụng:** Toàn bộ danh mục bị nén trong trang cuộn dọc (`Height="104-120"`), không có lọc; Điều phối viên bị chặn qua `<StackPanel IsEnabled="False">` dù server cho đọc danh mục; văn phòng chưa có góc nhìn chéo `Máy in x Vật liệu x Gia công` và danh mục `0 lệnh`.
* **Luồng thêm mới rời rạc:** Ứng dụng đang trộn `ManualOrderDialog` (thiếu lọc Vật liệu theo Máy in và thiếu Gia công) với 3 thanh nhập rời ở Tab 3; nếu mở sẵn dòng `New Record` dưới tiêu đề cột sẽ dễ nhầm với ô lọc làm phát sinh mã nháp `PW-YYYY-NNNNNN` ngoài ý muốn.
* **Thứ tự cột và lưu độ rộng vị trí chưa an toàn:** Trên màn xưởng `1366x768`, cột `DS918+` bị đẩy ra cột thứ 11 ngoài khung nhìn; cơ chế lưu vị trí `office.0..11` / `workshop.0..12` sẽ áp sai độ rộng khi đổi thứ tự cột.

## Mục tiêu

1. Thu gọn tiêu đề cột còn 1 dòng `34px` gắn phễu lọc theo 4 kiểu dữ liệu thực (`Text`, `Number`, `Date`, `Enum`), hỗ trợ toán tử gõ nhanh (`=`, `!=`/`<>`, `>`, `>=`, `<`, `<=`, `a..b`, `*`, `?`, `trống`) và lưới `HOẶC` nhiều hàng ở 3 bảng Văn phòng; khóa bất biến `KpiAlertOrders`, `KpiUrgentAlertOrders` và 4 thẻ KPI tổng tháng Tab 2; xuất `.xlsx` khớp dòng lọc.
2. Chia Tab 3 thành 6 mục con một hàng tab kèm tìm kiếm/lọc; mở quyền chỉ đọc cho Điều phối viên trên 5 mục đầu đạt tương phản chữ/nền `WCAG 2.2 AA >= 4.5:1`, ẩn mục 6 và phát sinh `0` yêu cầu `403`; tính Thống kê chéo `YYYY-MM` không cộng trùng `m²` và không làm nghẽn SQLite `DS923+`.
3. Thống nhất `PART_NewRecordRow` mặc định thu gọn (`0px`) cho cả 4 bảng thêm mới (ẩn ở 3 danh mục với Điều phối viên), tách khỏi `ItemsSource` nên không mất dữ liệu khi lọc/sắp xếp/cuộn/SSE, không tự lưu khi `LostFocus`, gỡ bỏ `ManualOrderDialog` và giữ nguyên luồng kéo-thả Dropzone.
4. Hiển thị đủ nhóm cột ưu tiên không cuộn ngang trên `1280x1024` và `1366x768`, lưu độ rộng theo khóa ngữ nghĩa v2 tương thích hạ cấp, duy trì Working Set `< 150 MiB` trên Windows 7 SP1 x64.

## Ngoài phạm vi

* Thay đổi mã nguồn server Rust (`server/`), lược đồ SQLite, API endpoint hoặc cấu hình `DS923+` / `DS918+`.
* Xuất định dạng CSV (ứng dụng chỉ xuất Excel `.xlsx`).
* Thay đổi luồng kéo-thả / chọn nhiều tệp ở khay Dropzone (`XuatFile`).
* Sửa trực tiếp nội dung lệnh đã phát hành ngay trên các ô của `OfficeOrdersGrid` (vẫn qua ngăn Chi tiết và quy trình lý do theo [docs/domain.md](../domain.md)).
* Lọc nâng cao nhiều hàng `HOẶC` trên `WorkshopShellWindow` hoặc các bảng nhỏ (`MonthlyReports`, `Printers`, `Materials`, `PostProcesses`, `Sessions`).
* Thống kê tổng hợp đa kỳ không giới hạn hay tính lương.

## Câu hỏi mở

Không còn câu hỏi mở nào; 3 bổ sung kiến trúc đã được tác giả chốt trước khi đặc tả chi tiết:
1. Gỡ bỏ gói NuGet `DataGridExtensions` (`2.9.1`) khỏi `PrintWork.Desktop.csproj`, thay bằng `TableFilterEngine` + `ColumnFilterPopup`.
2. Bổ sung hộp thoại `CatalogItemEditDialog` (`PATCH /api/catalogs/{kind}/{id}`, khóa `Code`) cho Quản lý sửa `Tên` và `Khổ tối đa`.
3. Xuất `.xlsx` bảng đang lọc phía client gồm **2 sheet tách biệt** (`DuLieuLoc` từ hàng 1 + `ThongTinBoLoc`), dùng BCL `System.IO.Compression` + `System.Xml` trên `PrintWork.Core.csproj`.

## Hành trình người dùng cốt lõi

### CUJ 1: Điều phối viên lọc kiểu Access và xuất Excel bảng đang xem
* **Given:** Điều phối viên mở Tab 1 trên màn `1280x1024` (mặc định tải tối đa 200 lệnh/trang).
* **When:** Bấm phễu `Ngày nhận` chọn/gõ `24-11-2026`, bấm phễu `Diện tích m²` gõ `< 5` (hoặc mở lưới `HOẶC`), rồi bấm `Xuất Excel bảng đang lọc`.
* **Then:** Bảng lọc theo ngày trọn ngày UTC+7 và số `decimal` chính xác; thanh `ActiveFilterStrip` hiện chip lọc và `"Đang hiện X / Y dòng đã tải"`; KPI cảnh báo giữ nguyên giá trị gốc (hiện dải đỏ nếu có lệnh cảnh báo bị ẩn); tệp `.xlsx` mở trên Excel/LibreOffice khớp đúng `X` dòng và đã khử ký tự công thức đầu ô.

### CUJ 2: Thợ in kiểm tra file sẵn sàng và lọc không sót lệnh khẩn
* **Given:** Nhân viên in mở `WorkshopShellWindow` trên Windows 7 `1366x768` với ngăn Chi tiết đang mở.
* **When:** Quan sát hàng chờ rồi lọc 1 `Máy in`; trong lúc lọc, văn phòng thay tệp (`file_replaced`) ở một lệnh thuộc máy in khác.
* **Then:** 10 cột ưu tiên gồm `Phiên bản` và `DS918+` hiện gọn không cần cuộn ngang; `KpiUrgentAlertOrders` giữ nguyên và dải đỏ báo `"Có N lệnh cảnh báo đang bị ẩn — [Xem ngay]"` đưa ngay lệnh khẩn lên tầm mắt khi bấm.

### CUJ 3: Quản lý và Điều phối viên dùng Tab `Danh mục & Thống kê` và Thống kê chéo
* **Given:** Quản lý hoặc Điều phối viên mở Tab 3.
* **When:** Điều phối viên tra cứu 5 mục đầu và chọn tháng `YYYY-MM` trong `Thống kê chéo`; xem bảng 2D `Máy in x Vật liệu`, nạp chiều Gia công, đổi tiêu chí Nhiều nhất / Thấp nhất (`Số lệnh` / `Tổng m²`) và xuất `.xlsx`.
* **Then:** Với Điều phối viên: 5 mục đầu tương tác đầy đủ (cuộn, lọc, sắp xếp, sao chép) ở độ tương phản chữ/nền `WCAG 2.2 AA >= 4.5:1`, ẩn mục 6 `Hệ thống & Phiên` và mọi nút ghi/sửa/dòng `New Record`, phát sinh `0` yêu cầu `403`. Bảng 2D hiện sau khi tải danh sách `done`; nạp 3D dùng `SemaphoreSlim(4)` kèm tiến trình + Hủy, `Sum(combo.AreaMm2) == SampleTotalAreaMm2`; nếu mẫu `> 500` lệnh thì cảnh báo thiếu mẫu, khóa khẳng định `0 lệnh` và bật nút `"Tải tiếp"`.

### CUJ 4: Tạo mới đồng nhất qua dòng `New Record`
* **Given:** Điều phối viên ở `OfficeOrdersGrid` hoặc Quản lý ở `Printers` / `Materials` / `PostProcesses`.
* **When:** Gõ tìm kiếm bình thường (dòng `New Record` đang ẩn `0px`), sau đó bấm `+ Thêm mới` hoặc nhấn `Ctrl+N`, nhập trường (trên `OfficeOrdersGrid` chọn Máy in tự lọc Vật liệu tương thích; trên `Máy in` không có mặc định `MaxWidthMm = 3200 mm`), nhận SSE `orders_changed` giữa chừng rồi nhấn `Enter` hoặc `Esc`.
* **Then:** Dữ liệu đang nhập tách khỏi `ItemsSource` nên không mất khi SSE tải lại, không tự lưu khi `LostFocus`; `Esc` xóa trắng và thu gọn dòng (`0` yêu cầu server); `Enter` khóa bấm đúp (`IsSubmitting`), giữ nguyên dữ liệu khi lỗi validation/server; riêng `Lệnh sản xuất` tự chọn dòng Nháp mới, mở `DetailDrawer` và đặt focus vào `WidthInput`.

### CUJ 5: Nâng cấp máy trạm có `ui_prefs.json` cũ
* **Given:** Máy trạm `1280x1024` hoặc `1366x768` có sẵn khóa vị trí cũ `office.0..11` / `workshop.0..12`.
* **When:** Nâng cấp và khởi chạy bản mới.
* **Then:** Cửa sổ tự kẹp vừa `SystemParameters.WorkArea` không tràn mép; bảng áp dụng bố cục cột mới (bỏ qua khóa cũ nhưng giữ nguyên để hạ cấp an toàn), lưu chỉnh sửa mới theo khóa ngữ nghĩa v2 và cho phép `"Khôi phục cột mặc định"`.

--------------------------------------------------------------------------------

## Kế hoạch kỹ thuật

### 1. Ranh giới mô-đun, tách Shell Văn phòng và vòng đời sự kiện

Toàn bộ nâng cấp nằm trong `PrintWork.Core`, `PrintWork.Desktop` và `PrintWork.Core.Tests`. `OfficeShellWindow.xaml/.cs` (hiện 1.592 dòng XAML / 670 dòng code-behind) được rút gọn thành khung vỏ mỏng (~150–200 dòng: thanh tiêu đề, Activity Bar `50px`, thanh trạng thái, cầu nối SSE/Update, Theme, kẹp `WorkArea`) host 3 `UserControl` trong `Views/Tabs/` (`OrdersWorkspaceView`, `ReportsWorkspaceView`, `AdminWorkspaceView`) và 5 `UserControl` mục con trong `Views/Admin/` (`AdminPrintersView`, `SimpleCatalogView` dùng chung cho `Vật liệu` + `Gia công`, `AdminCompatMatrixView`, `AdminCrossStatsView`, `AdminSystemSessionsView`), dùng chung 5 thành phần (8 tệp) trong `Controls/`.

* **Vòng đời `TabControl` WPF (`Loaded`/`Unloaded` đối xứng):** Vì `OfficeMainTabs` và `AdminWorkspaceView` phát `Unloaded` khi chuyển tab và phát lại `Loaded` trên cùng thực thể `UserControl` khi quay lại, `DataGridColumnPersistence`, `TableFilterController`, `QuickAddRowPresenter` và cả 8 `UserControl` bắt buộc cài đặt cặp đối xứng `Loaded` (gắn lại lũy đẳng với cờ chống gắn trùng) và `Unloaded` (tạm gỡ `ThemeManager.ThemeChanged`, `ScrollChanged`, `DependencyPropertyDescriptor`, `ICollectionView`). Giải phóng dứt điểm thực hiện ở `Window.Closed`.

```mermaid
flowchart LR
    subgraph Server["DS923+ Server (Khong thay doi)"]
        API_Orders["GET/POST /api/orders + GET /api/orders/{id}"]
        API_Cat["GET/POST/PATCH /api/catalogs/* + matrix"]
        API_Admin["GET/PUT /api/admin/settings & sessions (Manager)"]
        API_Xlsx["POST /api/exports/xlsx (Server Done)"]
        SSE["SSE /api/events"]
    end

    subgraph Core["PrintWork.Core (.NET 4.8)"]
        CatStore["CatalogStore"]
        FilterEng["TableFilterEngine + FilterExpressionParser"]
        XlsxExp["ClientXlsxExporter (ZipArchive + XmlWriter)"]
        CrossVM["CrossStatsViewModel (2 chang + SemaphoreSlim 4)"]
        PPIndex["PostProcessIndexStore (%LOCALAPPDATA% JSON)"]
        ConfigStore["LocalConfigStore (UiPreferences v2 + Cache ClientConfig)"]
    end

    subgraph Desktop["PrintWork.Desktop (WPF .NET 4.8)"]
        Shell["OfficeShellWindow & WorkshopShellWindow"]
        Tabs["Views/Tabs: Orders, Reports, AdminWorkspace"]
        AdminViews["Views/Admin: Printers, SimpleCatalog, Compat, CrossStats, System"]
        SharedCtrls["Controls: TableFilterController, ColumnFilterPopup, AdvancedFilterDialog, ActiveFilterStrip, QuickAddRowPresenter"]
        EditDlg["CatalogItemEditDialog"]
    end

    API_Cat --> CatStore
    API_Orders --> CrossVM
    API_Orders --> Shell
    API_Admin --> AdminViews
    API_Xlsx --> Tabs
    SSE --> Shell
    CatStore --> Tabs
    CatStore --> AdminViews
    CatStore --> CrossVM
    FilterEng --> SharedCtrls
    XlsxExp --> Tabs
    XlsxExp --> AdminViews
    CrossVM <--> PPIndex
    ConfigStore <--> Shell
    Shell --> Tabs
    Tabs --> AdminViews
    Tabs --> SharedCtrls
    AdminViews --> SharedCtrls
    AdminViews --> EditDlg
```

### 2. Động cơ lọc kiểu Microsoft Access và khóa an toàn số liệu

* **Loại bỏ `DataGridExtensions`:** Xóa gói `DataGridExtensions` (`2.9.1`), style `dgx:DataGridFilterColumnControl`, khai báo `xmlns:dgx="urn:tom-englert.de/DataGridExtensions"` và toàn bộ thuộc tính `dgx:`; thay bằng `TableFilterEngine<TRow>` ở `PrintWork.Core/Filtering/` (tiêm `Func<DateTimeOffset> clock` để test xác định), gắn qua `TableFilterController<TRow>` nắm độc quyền `ICollectionView.Filter`.
* **Dữ liệu gốc và mô hình trình chiếu:** Mỗi cột lọc khai báo `ColumnFilterDescriptor<TRow>` (`ColumnKey`, `DataType = Text | Number | Date | Enum`, `IsFilterable`, `Func<TRow, object?>`).
  * `OrderRowItem` (`OrderPresentationModels.cs`): bổ sung `ReceivedDateText` (`string`, `dd/MM/yyyy`), `ReceivedDate` (`DateTimeOffset?`), `AreaM2` (`decimal?`, tính trên `src.AreaMm2.HasValue ? src.AreaMm2.Value / 1_000_000m : (decimal?)null`), `QuantityValue` (`long?`), `SeenAtUtc` (`long?`), `UpdatedAtUtc` (`long?`), `EffectiveOrderStatus` (`enum` gồm 6 trạng thái: `Draft`, `Pending`, `Done`, `Cancelled`, `SyncingOffline`, `Conflict`).
  * `ReportSnapshotDisplayItem`: giữ `Source` (`ReportSnapshotItem`), `OrderId` (`long`), `DoneAtMs` (`long`), `AreaM2Decimal` (`decimal`).
  * `MonthlyReportDisplayItem`: bổ sung `CreatedAtMs` (`long`), `RevisionNo` (`long`), `TotalAreaM2Decimal` (`decimal`).
  * `SessionDisplayItem` (giữ tại `AdminCatalogViewModel.cs`): bổ sung `CreatedAtMs` (`long`), `ExpiresAtMs` (`long`), `RevokedAtMs` (`long?`), `StatusText` (`string`), `StatusTone` (`string`) phân 3 mức (`RevokedAt != null` -> Đã thu hồi; `ExpiresAt <= now` -> Hết hạn; còn lại -> Đang hoạt động, tải nhãn từ `Strings.resx`).
* **Bảng toán tử `FilterOperator` và quy tắc phân tích:**
  * **Văn bản (`Text`):** Chuẩn hóa dấu tiếng Việt bằng `NormalizationForm.FormD` + bỏ `NonSpacingMark` + ánh xạ `\u0111`/`\u0110` sang `d` (dùng escape Unicode trong `.cs` đạt cổng `verify.ps1`) + `ToLowerInvariant()`. Toán tử: `Contains` (mặc định khi gõ chuỗi trần), `NotContains`, `Equals`, `NotEquals`, `StartsWith`, `EndsWith`, `Wildcard` (hỗ trợ `*` và `?`), `IsBlank`, `IsNotBlank`.
  * **Số (`Number`):** Chấp nhận 1 dấu thập phân `.` hoặc `,` (không nhận ngăn nghìn mơ hồ), so khớp trên `decimal` đầy đủ (`AreaM2` dùng 6 chữ số thập phân gốc, không ép làm tròn 2 số khi gõ). Toán tử: `Equals` (mặc định), `NotEquals`, `GreaterThan`, `GreaterOrEqual`, `LessThan`, `LessOrEqual`, `Between` (`a..b`), `IsBlank`, `IsNotBlank`.
  * **Ngày (`Date`, UTC+7 theo [LocalizationKeys.cs](../../client/src/PrintWork.Core/Contracts/LocalizationKeys.cs#L415-L424)):** `TryParseExact` theo `dd/MM/yyyy`, `d/M/yyyy`, `dd-MM-yyyy`, `d-M-yyyy`, `yyyy-MM-dd` (tùy chọn `HH:mm`). Toán tử: `OnDay` (mặc định, `[D 00:00:00.000, D 23:59:59.999]`), `NotOnDay`, `After`, `OnOrAfter`, `Before`, `OnOrBefore`, `Between`, `Today`, `Yesterday`, `Last7Days` (`[Today-6..Today]` UTC+7), `ThisMonth`, `LastMonth`, `IsBlank`, `IsNotBlank`. Khi nhập chỉ ngày không kèm `HH:mm`: `OnOrAfter`/`Before`/`Between.Start` lấy mốc `00:00:00.000` UTC+7; `After`/`OnOrBefore`/`Between.End` lấy mốc `23:59:59.999` UTC+7.
  * **Khoảng ngược `a..b`:** Với cả `Number` và `Date`, nếu `a > b` thì bộ phân tích trả về lỗi cú pháp nội tuyến (không tự hoán đổi và không âm thầm trả rỗng).
  * **Trạng thái (`Enum`):** `Equals`, `NotEquals`, `IsBlank`, `IsNotBlank`, khớp theo cả mã server lẫn nhãn bản địa hóa đã chuẩn hóa dấu.
  * **Quy tắc `null` & cú pháp biểu thức:** `IsBlank` khớp `null`/chuỗi trắng; `<, <=, >, >=, a..b, != X` trả `false` với `null`; từ khóa không phân biệt hoa/thường/dấu (lưu bảng từ khóa dùng escape `\uXXXX` trong `.cs`): `AND`/`VA`, `OR`/`HOAC`, `NOT`/`KHONG`, `BLANK`/`NULL`/`EMPTY`/`TRONG`, `NOT BLANK`/`KHONG TRONG`; ưu tiên `NOT > AND > OR`, hỗ trợ `"..."`, trả lỗi nội tuyến không ném ngoại lệ.
* **Hợp nhất DNF, `QuickSearch` và giao diện 0px chiều cao tĩnh:**
  `Match(row) = QuickSearch(row) AND QuickStatusChip(row) AND ColumnFiltersAnd(row) AND (AdvancedOrGroups.Count == 0 OR Any(group => All(rule in group)))`
  * Trong `ColumnFilterPopup`: lựa chọn tick checklist ghép `AND` với biểu thức gõ nhanh (khi cùng bật); danh sách giá trị duy nhất lọc chéo theo các cột khác đang lọc (trừ chính cột đang mở).
  * `QuickSearch` phía client theo bảng: trên Tab 1, tách thuộc tính mới `ClientQuickSearchText` trên `OfficeShellViewModel` gắn vào `OfficeQuickSearchBar` để lọc ngay phía client trên `[Code, Customer, Printer, Material, Performer, Source.FileRelPath ?? Source.DropzoneRelPath]`, còn `FilterQuery` (`?q=...` gửi server) chỉ cập nhật khi bấm nút `"Tìm trên máy chủ"`; `Xóa tất cả` trên `ActiveFilterStrip` chỉ xóa bộ lọc client, giữ nguyên Phạm vi máy chủ. Các bảng khác: `WorkshopOrdersGrid` `[Code, Customer, Printer, Material, Source.FileRelPath ?? Source.DropzoneRelPath]`; `Printers` `[Code, Name]`; `Materials`/`PostProcesses` `[Name]`; `LiveReportItems` `[OrderCode, Performer, Printer, Customer, Material]`; `CrossStats` `[Printer, Material, PostProcesses]`; `Sessions` `[Username, DisplayName, Role, DeviceId]`.
  * `BaseStyles.xaml` định nghĩa `ControlTemplate` 1 dòng (`34px`) cho `DataGridColumnHeader` (`[Tên cột | Mũi tên sắp xếp | Nút phễu PackIconLucide 14px]`), gắn qua attached property `ColumnFilterHeader.IsFilterable` / `ColumnFilterHeader.IsFilterActive` và routed event `ColumnFilterRequestedEvent` (khai báo trong `TableFilterController.cs`). Mỗi `DataGrid` giữ 1 thực thể `ColumnFilterPopup` khởi tạo lười (`PopupAnimation="None"`, viền phẳng `1px`, danh sách giá trị duy nhất `VirtualizingStackPanel`).
  * `AdvancedFilterDialog` (*Filter by Form* chuẩn `PrintWorkWindowStyle`) mở trên 3 bảng Văn phòng (`OfficeOrdersGrid`, `LiveReportItems`, `CrossStats`); `OfficeOrdersGrid` tách rõ khối Phạm vi máy chủ (giữ nguyên 6 thuộc tính và `ActiveAdvancedFilterCount` cho `OrderViewModelTests`) với Lọc bảng đã tải.
  * `ActiveFilterStrip` (`28px`, ẩn khi không lọc) hiện chip điều kiện, `Xóa tất cả`, `"Đang hiện X / Y dòng đã tải"` + `"Tải thêm"` khi `HasMoreOrders == true`.
* **Phân trang, đồng bộ SSE tại chỗ & khóa KPI:** Nâng `OrderListQuery.Limit` mặc định ở `OfficeShellViewModel` từ `50 -> 200` ([db.rs](../../server/src/db.rs#L825)). Khi nhận SSE `orders_changed`: nếu `Orders.Count <= 200`, cập nhật/chèn/xóa tại chỗ theo `Id`, giữ nguyên `SelectedOrder` (theo `Id`) và đồng bộ cờ `IsAlertHighlighted`; nếu `Orders.Count > 200`, bật `HasPendingRemoteUpdates = true` kèm `RefreshPendingUpdatesCommand` cho dải `"Có lệnh mới cập nhật — [Làm mới]"`. `KpiAlertOrders`, `KpiUrgentAlertOrders` và 4 thẻ KPI tháng Tab 2 + 2 biểu đồ `OxyPlot` luôn tính theo tập gốc; khi `HiddenAlertCount > 0`, hiện dải đỏ `"Có N lệnh cảnh báo đang bị ẩn bởi bộ lọc hiện tại — [Xem ngay]"` (bấm `[Xem ngay]` xóa `ClientQuickSearchText` + bộ lọc cột + lưới `HOẶC`, bật chip trạng thái `"alert"` và chọn/cuộn tới lệnh cảnh báo đầu tiên).

### 3. Xuất Excel `.xlsx` 2 sheet phía client

`ClientXlsxExporter.Export(FilteredExportDocument doc, string outputPath)` (`PrintWork.Core/Services/ClientXlsxExporter.cs`) dùng thuần `.NET Framework 4.8` BCL (`new ZipArchive(stream, ZipArchiveMode.Create)` trên `FileStream`/`MemoryStream` — không dùng `ZipFile`, kèm `System.Xml.XmlWriter`), tạo gói OOXML tương thích Excel và LibreOffice Calc gồm 2 sheet:
1. **`DuLieuLoc`:** Tiêu đề in đậm ở hàng 1 theo đúng các cột hiển thị hiện tại của bảng nguồn (`OfficeOrdersGrid`, `LiveReportItems` hoặc `CrossStats`), từ hàng 2 ghi các dòng đang hiển thị theo đúng thứ tự sắp xếp hiện tại. Dùng `t="inlineStr"` cho chuỗi (không cần `sharedStrings.xml`), `xl/styles.xml` có đủ 2 `<fill>` bắt buộc (`none` và `gray125`) + `<numFmt>` cho `0.00` và số nguyên, bỏ qua ô `t="n"` khi giá trị số `null`, lọc ký tự điều khiển XML 1.0 (`0x00..0x08`, `0x0B`, `0x0C`, `0x0E..0x1F`) và chạy `SanitizeExcelText` chèn `'` trước `=`, `+`, `-`, `@`, `\t`, `\r`, `\n` (kể cả sau khoảng trắng đầu chuỗi) khớp [reports.rs](../../server/src/reports.rs#L71-L80).
2. **`ThongTinBoLoc`:** Người xuất, thời điểm (UTC+7), bảng nguồn, tóm tắt bộ lọc server và bộ lọc Access, phạm vi dòng (`X / Y dòng đã tải`, ghi chú nếu `HasMoreOrders == true` hoặc mẫu Thống kê chéo chưa đủ), và tổng `m²`.

Trên `OfficeOrdersGrid`, tách rõ nút **Xuất Excel bảng đang lọc (`.xlsx` client)** và **Xuất Excel báo cáo máy chủ (`POST /api/exports/xlsx` — lệnh `done`)**, kèm hộp xác nhận khi người dùng bấm Xuất báo cáo máy chủ trong lúc có bộ lọc Access bật.

### 4. `CatalogStore` dùng chung, Tab 3 và Thống kê chéo 2 chặng

* **`CatalogStore` & phân quyền Tab 3 (`AdminWorkspaceView`):**
  * `CatalogStore` công khai `IReadOnlyList<PrinterRecord> Printers`, `IReadOnlyList<SimpleCatalogRecord> Materials`, `IReadOnlyList<SimpleCatalogRecord> PostProcesses`, `IReadOnlyDictionary<long, IReadOnlyList<long>> PrinterMaterials`, `ToMutablePrinterMaterialsDictionary()` (trả `Dictionary<long, List<long>>` truyền cho `Detail.UpdateCatalogs`), `RefreshAsync`, `UpsertPrinter`, `UpsertSimple`, `SetPrinterMaterials` và sự kiện `CatalogsChanged`. `OfficeShellViewModel` sở hữu các thuộc tính `CrossStats`, `NewOrderRow`, `FilteredLiveReportCount`, `FilteredLiveReportAreaM2Text`, nạp `CatalogStore` 1 lần cho cả Quản lý và Điều phối viên; chỉ gọi `GET /api/admin/settings` và `GET /api/admin/sessions` khi `IsManager == true`.
  * `AdminCatalogViewModel` đọc `PrinterMaterials` từ `CatalogStore`, ánh xạ lại `SelectedCompatPrinter` theo `Id` khi nạp lại danh sách, cung cấp `RefreshAllCatalogsAsync()`, sở hữu `NewPrinterRow`, `NewMaterialRow`, `NewPostProcessRow`, cùng thuộc tính theo dõi thay đổi ma trận `UnsavedCompatChangeCount`, `HasUnsavedCompatChanges`, `RevertCompatChangesCommand`, `ShowInactiveCatalogItems`. Khi Quản lý chọn đổi `SelectedCompatPrinter` trong lúc `HasUnsavedCompatChanges == true`, hộp thoại xác nhận thay đổi chưa lưu hiện lên và hoàn tác lại lựa chọn cũ qua cờ re-entrancy nếu bấm Hủy.
  * Thanh tab dùng `SubTabControlStyle` (`Height="34"`, 1 hàng ngang có cuộn ngang khi `< 960px`) gồm 6 mục: `Máy in`, `Vật liệu`, `Gia công`, `Tương thích`, `Thống kê chéo`, `Hệ thống & Phiên`.
  * Gỡ `<StackPanel IsEnabled="{Binding IsManager}">`; ẩn mục 6 qua `BoolToVis` kèm ép `SelectedIndex = 0` nếu `!IsManager`. Trên 5 mục đầu, Điều phối viên thấy huy hiệu `"Chỉ xem - Điều phối viên"`, ẩn `+ Thêm mới`/`PART_NewRecordRow`/`Sửa`/`Lưu ma trận`, giữ cuộn/lọc/sắp xếp/sao chép ở tương phản chữ/nền `WCAG 2.2 AA >= 4.5:1`.
  * Quản lý có cột `Sửa` + `Bật/Tắt`; bấm `Sửa` mở `CatalogItemEditDialog(CatalogEditModel item, Func<CatalogEditModel, Task<string?>> onSaveAsync)` (khóa `Code`), ủy quyền gọi `PATCH` qua `AdminCatalogViewModel` (`ApiClient.UpdatePrinterAsync` / `UpdateSimpleCatalogAsync`), giữ nguyên giá trị nhập khi lỗi `400` và cập nhật `CatalogStore`.
  * Bảo vệ rời tab: `OfficeMainTabs` và `AdminWorkspaceView` dùng cờ `_suppressTabGuard` hoàn tác `SelectedIndex` khi `HasUnsavedCompatChanges == true` và người dùng chọn hủy chuyển; rời Tab 3 hoặc `Window.Closed` gọi `CrossStats.CancelBackgroundWork()`; nút Refresh trên thanh công cụ gọi `Admin.RefreshAllCatalogsAsync()` khi đang ở Tab 3 (trừ mục `Thống kê chéo` giữ nút tải riêng theo tháng).
* **Thống kê chéo 2 chặng (`CrossStatsViewModel`) & bộ đệm cục bộ:**

```mermaid
sequenceDiagram
    participant User as Quan ly / Dieu phoi
    participant UI as AdminCrossStatsView
    participant VM as CrossStatsViewModel
    participant Cache as PostProcessIndexStore (Disk/RAM)
    participant API as DS923+ Server (Single Mutex)

    User->>UI: Chon thang YYYY-MM (^[0-9]{4}-(0[1-9]|1[0-2])$) & bam Tai thong ke
    UI->>VM: LoadStage1Async(yearMonth)
    loop Phan trang toi da 500 lenh (limit = Min(200, batchTarget - loaded.Count))
        VM->>API: GET /api/orders?scope=all&status=done&month=YYYY-MM&limit=..
        API-->>VM: OrderRecord[] (id, revision, printer_id, material_id, area_mm2, done_at)
    end
    VM-->>UI: Hien 2D May in x Vat lieu + danh muc 0 lenh (0 call chi tiet)

    alt missing == 0 -> Cap nhat 3D tu cache | 1..50 -> Tu nap | missing > 50 -> Bam "Phan tich Gia cong"
        VM->>Cache: Tra (order_id, revision, done_at)
        Cache-->>VM: Cache hit + danh sach missingIds
        loop SemaphoreSlim(4) + CancellationToken
            VM->>API: GET /api/orders/{id}
            API-->>VM: OrderDetailResponse
            VM->>VM: Trich long[] post_process_ids, huy Events & FileVersions
            VM->>Cache: Cap nhat micro-record (~48 byte) + Flush khi xong dot/huy
        end
        VM-->>UI: Cap nhat 3D + Failed bucket (neu co) + Log 1 dong
    end
```

* **`LocalConfigStore` & `PostProcessIndexStore`:** `LocalConfigStore` công khai `public void WriteBytesAtomic(string path, byte[] data)` và `public string PostProcessIndexPath`; `LoadConfig()` cache `ClientConfig` trên RAM (hủy cache khi `SaveConfig` chạy) và trả bản sao mới (`Clone`) mỗi lần đọc để tránh sửa nhầm cache. `PostProcessIndexStore(LocalConfigStore configStore)` lưu `%LOCALAPPDATA%\PrintWork\post_process_index.json` chỉ gồm `{ OrderId, Revision, DoneAtMs, PostProcessIds[] }` (~48 byte/mục, LRU tối đa `25.000` mục ~1.2 MiB, phục hồi rỗng an toàn nếu tệp JSON hỏng), thu hoạch thụ động khi xem chi tiết lệnh `done` ở Tab 1 (`SetPassiveEntry` flush ngay) và flush xuống đĩa khi kết thúc batch Chặng 2 hoặc khi hủy.
* **Quy tắc bảo vệ server & tổng hợp số liệu:** Không tự chạy lúc đăng nhập; hủy `CancellationTokenSource` cũ khi đổi tháng, chuyển tab hoặc đóng cửa sổ. Chặng 1 dùng `limit = Math.Min(200, batchTarget - loaded.Count)` (`200 + 200 + 100 = 500`, mỗi lần bấm `"Tải tiếp"` tăng `batchTarget` thêm `500`). Chặng 2 khóa `SemaphoreSlim(4)`, dùng lại `ApiClient.IsTransientNetworkOrGatewayError(ex)` để thử lại `1` lần với độ trễ ngẫu nhiên `300..700 ms` (`404` đưa thẳng vào `FailedOrderIds` không thử lại, `401`/`426` hủy cả lô).
  * **Chuẩn hóa tổ hợp, xếp hạng & đồng hạng xác định:** Các gia công của một lệnh được loại trùng, sắp theo `(SortOrder, Id)` và nối bằng `", "` (rỗng nạp qua `ILocalizationProvider` nhãn `"(Không gia công)"`). Các nhãn `"(Chưa tải được gia công)"`, `"(Không gia công)"`, `"(Chưa gán)"` (khi `PrinterId`/`MaterialId` rỗng; `PostProcessId` lạ hiển thị `"#{id}"`) đều nạp từ `Strings.resx` qua `ILocalizationProvider` để đạt `verify.ps1`. Hàng `FailedOrderIds` tách riêng thành bucket `"(Chưa tải được gia công)"` (`IsIncompletePostProcess = true`) giữ bất biến `Sum(combo.AreaMm2) == SampleTotalAreaMm2` và **luôn ghim ở cuối bảng với `Rank = "-"`**; các tổ hợp hợp lệ dùng khóa sắp xếp `(PrimaryMetric, SecondaryMetric, StringComparer.OrdinalIgnoreCase trên Printer -> Material -> PostProcesses)` với số thứ hạng `Rank` tuần tự `1, 2, 3...`. `SharePct` tính theo chỉ tiêu xếp hạng đang chọn (`AreaMm2 / SampleTotalAreaMm2` hoặc `OrderCount / SampleTotalOrders`, trả `0m` nếu mẫu số `0`). `"Thấp nhất"` chỉ xếp hạng tổ hợp có `>= 1` lệnh; danh mục `0 lệnh` liệt kê mục đang bật (khóa khẳng định khi `truncated` hoặc `FailedCount > 0`). Ghi 1 dòng log tiếng Anh qua `LocalConfigStore.LogInfo`: `CrossStats month={0} total={1} cache_hits={2} fetched_ok={3} failed={4} truncated={5} cancelled={6} elapsed_ms={7}`.

### 5. Dòng `New Record` đồng nhất và Sắp xếp cột v2

* **Kiến trúc `PART_NewRecordRow`:** `InlineCreateDataGridStyle` đặt `QuickAddRowPresenter` (`PART_NewRecordRow`) ngay dưới `PART_ColumnHeadersPresenter` và phía trên **`PART_ScrollContentPresenter`** (`ScrollContentPresenter` bọc `<ItemsPresenter />` trong `DG_ScrollViewer`), tách khỏi `ItemsSource` (`IsReadOnly="True"`, `VirtualizationMode="Recycling"`, `dd:DragDrop.IsDropTarget="True"`). Mỗi ô nhập gắn `QuickAddRowPresenter.TargetColumnKey="<ColumnKey>"`; cột đầu (`Code`/`Status`) hiện icon `+` + chữ mờ `"Thêm mới..."`. Nút `[+ Tạo nháp (Enter)] [X]` trên `OfficeOrdersGrid` đặt tại **`TargetColumnKey="AreaM2"`** (nằm gọn trong khung nhìn ~925px của `1280x1024`; các cột `Status`, `FileVersion`, `Ds918..Assignee` để ô trống), còn trên 3 bảng danh mục đặt tại **`TargetColumnKey="Actions"`**. `QuickAddRowPresenter` bám `Columns` (`ActualWidth`, `DisplayIndex`, `Visibility`) và `DG_ScrollViewer.ScrollChanged` (`TranslateTransform.X`).
* **Hành vi & validation trên 4 bảng (`InlineCreateBehavior.IsEnabled` khai báo trong `QuickAddRowPresenter.cs` giới hạn `Ctrl+N` trên 4 bảng):** Mặc định `IsNewRecordRowOpen = false` (`0px`), mở khi bấm `+ Thêm mới` hoặc `Ctrl+N` (ẩn với Điều phối viên ở 3 bảng danh mục); không lưu khi `LostFocus`; khóa `IsSubmitting`; `Esc` xóa trắng + thu gọn (`0` yêu cầu server); `Enter` nhảy ô bắt buộc thiếu hoặc gửi `POST`; giữ nguyên nội dung khi lỗi `400`/`422`.
  * `OfficeOrdersGrid`: 5 ô trái trong ~830px đầu (`ReceivedDate` mặc định hôm nay UTC+7 chuẩn hóa `yyyy-MM-dd`, nhận `dd/MM/yyyy`/`dd-MM-yyyy`/`yyyy-MM-dd`; `CustomerName` bắt buộc không rỗng; `PrinterId` chỉ máy đang bật; `MaterialId` lọc theo `CatalogStore`; `Performer` tách `"Tên hiển thị (username)"` theo regex `^(.*)\(([^()\s]+)\)\s*$`, nếu gõ tự do không ngoặc gán nguyên chuỗi `trimmed` cho cả `PerformerUsername` và `PerformerDisplayName`). Tạo thành công lưu tối đa `30` mục LRU `RecentPerformerEntry { Username, DisplayName }` vào `ui_prefs.json`, chọn dòng mới, mở `DetailDrawer` focus `WidthInput`, và nếu nháp mới bị bộ lọc che thì hiện qua `HiddenCreatedOrderCode` + `RevealCreatedOrderCommand` trong `ActiveFilterStrip`.
  * `Printers`: bắt buộc `Code` (ASCII chữ-số/`_`/`-`), `Name` không rỗng, `MaxWidthMm` số nguyên `1..100000` khớp `server/src/domain.rs:11,41` (không mặc định `MaxWidthMm = 3200 mm`).
  * `Materials` / `PostProcesses`: bắt buộc `Name` không rỗng, gán `SortOrder = (max SortOrder hiện có) + 10`.
  * Gỡ bỏ `ManualOrderDialog.xaml/.cs` và 3 thanh nhập cũ Tab 3.
* **Thứ tự cột chuẩn hóa, kẹp `WorkArea` & `DataGridColumnPersistence` v2:**

| Bảng | Thứ tự cột từ trái sang phải (`Key` / Độ rộng mặc định px) | Khung nhìn không cuộn ngang |
| --- | --- | --- |
| `OfficeOrdersGrid` | `Code`(124), `Status`(98), `FileVersion`(62), `ReceivedDate`(96), `Customer`(145), `Printer`(108), `Material`(98), `Performer`(102), `AreaM2`(92), `Ds918`(106), `Ds923`(102), `SeenAt`(108), `Assignee`(104) | 8–9 cột đầu (`~833–925px`) trên `1280x1024` |
| `WorkshopOrdersGrid` | `Code`(118), `FileVersion`(56), `Ds918`(102), `Status`(92), `Customer`(132), `Printer`(102), `Material`(90), `Dimensions`(106), `Quantity`(62), `AreaM2`(88), `Ds923`(104), `SeenAt`(108), `UpdatedAt`(108) | 10 cột đầu (`~948px`) gồm `Phiên bản` + `DS918+` trên `1366x768` |
| `LiveReportItems` | `OrderCode`(126), `DoneAt`(140), `Performer`(112), `Printer`(112), `Customer`(*, Min 145), `Material`(104), `Dimensions`(112), `Quantity`(64), `AreaM2`(96) | Toàn bộ vừa khung |
| `MonthlyReports` | `Revision`(76), `CreatedAt`(145), `CreatedBy`(150), `TotalOrders`(96), `TotalAreaM2`(112), `Divergence`(*, Min 130), `Action`(118, `IsFilterable=False`) | Toàn bộ vừa khung |
| `Printers` | `Code`(130), `Name`(*, Min 180), `MaxWidthMm`(135), `Status`(115), `Actions`(96, Manager only, `IsFilterable=False`) | Toàn bộ vừa khung |
| `Materials` / `PostProcesses` | `Name`(*, Min 220), `Status`(120), `Actions`(96, Manager only, `IsFilterable=False`) | Toàn bộ vừa khung |
| `CrossStats` | `Rank`(64), `Printer`(135), `Material`(125), `PostProcesses`(*, Min 170), `OrderCount`(96), `TotalAreaM2`(112), `SharePct`(88) | Toàn bộ vừa khung |
| `Sessions` | `Status`(96), `Username`(102), `DisplayName`(135), `Role`(120), `DeviceId`(120), `CreatedAt`(128), `ExpiresAt`(128), `RevokedInfo`(*, Min 120), `Action`(112, `IsFilterable=False`) | Toàn bộ vừa khung |

Cột số dùng chung `NumericCellElementStyle` (`Right` + `Tabular`). `UiPreferences` giữ nguyên `ColumnWidths` cũ, mặc định `ColumnLayoutSchemaVersion = 0` khi đọc JSON (`< 2` coi là v1 legacy bỏ qua khóa `office.0..11`/`workshop.0..12`, ghi `2` khi lưu), thêm `Dictionary<string, ColumnLayoutEntry> ColumnLayouts` khóa theo `$"{gridPrefix}.{columnKey}"` với 9 `gridPrefix` (`office.orders`, `workshop.orders`, `reports.live`, `reports.monthly`, `admin.printers`, `admin.materials`, `admin.postprocesses`, `admin.crossstats`, `admin.sessions`) và `List<RecentPerformerEntry> RecentPerformers`. `DataGridColumnPersistence` lắng nghe cả `DataGrid.ColumnReordered`, kiểm biên & khử trùng `DisplayIndex` (`0..Columns.Count - 1`) khi khôi phục, giữ overload `Attach(DataGrid, string, LocalConfigStore)` bên cạnh `Attach(..., Action? onReset)` và `ResetColumns`, khử rung ghi đĩa `400ms`, không ép `Width="*"` thành pixel cố định, thêm menu `"Khôi phục cột mặc định"`. `WindowWorkAreaHelper.ClampToWorkArea(Window)` **thoát sớm hoàn toàn** (bỏ qua kẹp cả kích thước lẫn vị trí) khi `!window.ShowInTaskbar || window.Left <= -10000`, bảo vệ ngưỡng `MinWidth`/`MinHeight` khi `workArea` quá nhỏ, đặt kích thước mặc định `OfficeShellWindow = 1240x860` (`MinWidth="1024"`) và `WorkshopShellWindow = 1260x720`.

--------------------------------------------------------------------------------

## Phương án đã cân nhắc

### Phương án A: Mở rộng server Rust thêm API lọc SQL và API thống kê `GROUP BY`
* **Ưu điểm:** Lọc toàn DB không phụ thuộc phân trang; thống kê chéo `< 10 ms` trong 1 request.
* **Nhược điểm:** Phải sửa Rust, kiểm thử lại server và triển khai container mới trên `DS923+`.
* **Lý do loại bỏ:** Bị tác giả loại bỏ theo ràng buộc phạm vi thuần client, giữ nguyên server đang vận hành.

### Phương án B: Giữ `DataGridExtensions` làm lõi lọc hoặc giữ NuGet ở trạng thái thụ động
* **Ưu điểm:** Không cần tháo gói NuGet trong `.csproj`.
* **Nhược điểm:** Chiếm độc quyền `ICollectionView.Filter`, thiếu nhóm `OR` nhiều hàng, lọc trên chuỗi định dạng, tốn ~67px chiều cao và mang DLL dư.
* **Lý do loại bỏ:** Xung đột kiến trúc lọc và bị tác giả chọn gỡ bỏ ở Quyết định 1/3.

### Phương án C: Xuất CSV UTF-8 BOM hoặc Excel 1 sheet kèm dòng metadata ở đầu
* **Ưu điểm:** CSV viết ngắn; Excel 1 sheet in ngay cả metadata lẫn bảng.
* **Nhược điểm:** CSV không khớp chuẩn Excel văn phòng; 1 sheet metadata ở đầu làm lệch hàng tiêu đề khỏi hàng 1, hỏng AutoFilter và PivotTable.
* **Lý do loại bỏ:** Yêu cầu chỉ xuất `.xlsx` và chốt cấu trúc 2 sheet tách biệt ở Quyết định 3/3.

### Phương án D: Dùng `NewItemPlaceholderPosition.AtBeginning` của WPF hoặc chèn giả vào `ObservableCollection`
* **Ưu điểm:** Không cần viết `ControlTemplate` và `QuickAddRowPresenter`.
* **Nhược điểm:** Không ghim khi cuộn dọc, lỗi khi `ICollectionView` cập nhật từ SSE, buộc tắt `IsReadOnly` và xung đột `VirtualizationMode="Recycling"` / `gong-wpf-dragdrop`.
* **Lý do loại bỏ:** Không đáp ứng ổn định trên WPF `.NET Framework 4.8`; thay bằng `PART_NewRecordRow` ngoài `ItemsSource`.

### Phương án E: Mở sẵn dòng `New Record` hoặc giữ lại `ManualOrderDialog` song song
* **Ưu điểm:** Bớt 1 thao tác bấm `+ Thêm mới` hoặc giữ form modal quen tay.
* **Nhược điểm:** Mở sẵn dễ nhầm thành ô lọc làm tạo mã `PW-YYYY-NNNNNN` nháp thừa và tốn ~40px chiều cao; giữ `ManualOrderDialog` làm lệch chuẩn đồng nhất.
* **Lý do loại bỏ:** Chốt mặc định thu gọn (`0px`) mở qua `+ Thêm mới` / `Ctrl+N` trên cả 4 bảng và gỡ `ManualOrderDialog`.

### Phương án F: Tính Thống kê chéo từ `GET /api/reports/monthly`, gọi 16 luồng hoặc bỏ chiều Gia công
* **Ưu điểm:** Không phân trang với `monthly` hoặc không cần gọi chi tiết lệnh.
* **Nhược điểm:** `ReportSnapshotItem` thiếu `revision`/`printer_id`/`material_id` gây lệch cache và tên danh mục; 16 luồng làm nghẽn SQLite `Mutex<Connection>` và đẩy RAM Win 7; bỏ Gia công không đạt yêu cầu 3 chiều.
* **Lý do loại bỏ:** Thay bằng mô hình 2 chặng (`GET /api/orders` 2D tức thì -> nạp 3D `SemaphoreSlim(4)` + cache ~48 byte/lệnh).

### Phương án G: Đưa `Thống kê chéo` sang Tab 2 và giữ Tab 3 không có nút Sửa danh mục
* **Ưu điểm:** Gom thống kê về Tab 2, bỏ 1 dialog chỉnh sửa.
* **Nhược điểm:** Tách rời hiệu suất sử dụng danh mục khỏi nơi quản trị và không sửa được tên/khổ máy dù API `PATCH` đã có sẵn.
* **Lý do loại bỏ:** Giữ `Thống kê chéo` trong Tab 3 và thêm `CatalogItemEditDialog` cho Quản lý ở Quyết định 2/3.

### Phương án H: Bật lưới lọc nâng cao nhiều hàng `HOẶC` trên `WorkshopShellWindow`
* **Ưu điểm:** Đồng nhất lọc `OR` ở cả Shell Xưởng.
* **Nhược điểm:** Thợ in trên màn `1366x768` thao tác chuột nhanh, không dùng biểu thức đa hàng `OR` và dễ quên tắt bộ lọc che lệnh gấp.
* **Lý do loại bỏ:** Cắt gọn theo phản biện YAGNI — Shell Xưởng dùng tìm nhanh + chip trạng thái + lọc cột đơn kiểu Access.

--------------------------------------------------------------------------------

## Yêu cầu phi chức năng

### Bảo mật và phân quyền
* Không gọi `GET /api/admin/settings` hoặc `GET /api/admin/sessions` khi `!IsManager`; ẩn nút ghi/sửa/xóa và mục 6 với Điều phối viên, kèm rào kiểm tra trong ViewModel để phát sinh `0` yêu cầu `HTTP 403`.
* Mọi ô chuỗi xuất từ `ClientXlsxExporter` chạy `SanitizeExcelText` chèn `'` trước `=`, `+`, `-`, `@`, `\t`, `\r`, `\n` (kể cả sau khoảng trắng đầu chuỗi) đồng bộ với [reports.rs](../../server/src/reports.rs#L71-L80).
* `post_process_index.json` chỉ lưu ID số nguyên (`OrderId`, `Revision`, `DoneAtMs`, `PostProcessIds[]`) tại `%LOCALAPPDATA%\PrintWork`, không lưu tên khách hàng, đường dẫn hay token.

### Hiệu năng và tài nguyên
* Giới hạn Working Set `< 150 MiB` trên Windows 7 SP1 x64: dùng chung `1` `ColumnFilterPopup` khởi tạo lười mỗi bảng (`PopupAnimation="None"`, không dùng `DropShadowEffect`/`BlurEffect`), hủy `OrderDetailResponse.Events`/`FileVersions` ngay sau khi trích xuất `PostProcessIndexEntry` (LRU `25.000` mục ~1.2 MiB), giữ `EnableRowVirtualization="True"` và `VirtualizationMode="Recycling"` (không bọc `DataGrid` trong `<ScrollViewer>` ngoài), thực hiện cặp đối xứng gắn/gỡ sự kiện tại `Loaded`/`Unloaded` và giải phóng tại `Window.Closed`.
* Bảo vệ SQLite `DS923+`: khóa Chặng 2 tối đa `SemaphoreSlim(4)` (chừa >= 12 kết nối trong `DefaultConnectionLimit = 16`), cache `ClientConfig` trên RAM ở `LocalConfigStore` (trả bản sao mới mỗi lần đọc), và khử rung `400ms` khi ghi `ui_prefs.json`.

### Triển khai, tương thích và hoàn tác
* Tương thích trực tiếp server `printwork-server:1.0.0-rc.1` / `1.0.0` trên `DS923+` không cần nâng cấp server.
* Giữ nguyên khóa `ColumnWidths` cũ trong `ui_prefs.json` cạnh các trường bổ sung (`ColumnLayoutSchemaVersion = 2`, `ColumnLayouts`, `RecentPerformers`) để hạ cấp an toàn.
* Kẹp kích thước cửa sổ khởi động theo `SystemParameters.WorkArea` (thoát sớm bỏ qua cửa sổ chụp ẩn ngoài màn hình); mọi cặp chữ/nền mới phải qua cổng `WCAG 2.2 AA >= 4.5:1` trong [ThemePolicyTests.cs](../../client/tests/PrintWork.Core.Tests/ThemePolicyTests.cs).
* Đồng bộ dòng 137 của [docs/domain.md](../domain.md#L137) khi triển khai để ghi nhận phạm vi Thống kê chéo 1 tháng phía client tại Tab 3.

--------------------------------------------------------------------------------

## Rủi ro và Giới hạn

| Rủi ro / Giới hạn | Tác động | Biện pháp giảm thiểu |
| --- | --- | --- |
| Bộ lọc client chỉ lọc tập dòng đã nạp (`200` dòng/trang) và Chặng 1 Thống kê chéo chặn ngưỡng `500` lệnh | Có thể hiểu nhầm thiếu dữ liệu hoặc kết luận sai mục `0 lệnh` trên tháng sản lượng lớn | Hiện rõ `"Đang hiện X / Y dòng đã tải"` + `"Tải thêm"`, nâng mặc định trang `50 -> 200`, cảnh báo mẫu cắt `500` và khóa khẳng định `0 lệnh` cho tới khi nạp đủ qua `"Tải tiếp"` |
| Gọi `GET /api/orders/{id}` ở Chặng 2 đi qua `Mutex<Connection>` đơn của SQLite trên `DS923+` | Có thể làm chậm thao tác xưởng nếu nạp ồ ạt | Tách 2 chặng (2D không gọi chi tiết), khóa `SemaphoreSlim(4)`, thu hoạch thụ động từ Tab 1 và cache cục bộ LRU `25.000` bản ghi |
| Tách Shell sang nhiều `UserControl` & gắn hook cột trên `.NET Framework 4.8` Win 7 | Nguy cơ rò rỉ bộ nhớ hoặc mất sự kiện khi chuyển Tab qua ca làm việc 8 giờ | Đối xứng `Loaded`/`Unloaded` (lũy đẳng) trên `DataGridColumnPersistence`, `TableFilterController`, `QuickAddRowPresenter` và cả 8 `UserControl`; chỉ giữ `1` popup mỗi bảng |
| Thay đổi thứ tự cột trên bảng đang chạy thực tế tại văn phòng/xưởng | Máy nâng cấp mang khóa vị trí `office.0..11` cũ bị co méo hoặc mất tùy biến khi hạ cấp | Mặc định đọc `ColumnLayoutSchemaVersion = 0`, nâng lên `2` theo `$"{gridPrefix}.{columnKey}"`, giữ nguyên `ColumnWidths` cũ và cấp nút `"Khôi phục cột mặc định"` |

--------------------------------------------------------------------------------

## Tài liệu tham chiếu

* Đặc tả nghiệp vụ đã duyệt: [docs/domain.md](../domain.md)
* Đặc tả kiến trúc PrintWork v1.0: [printwork-v1-rebuild.md](printwork-v1-rebuild.md)
* Nguyên tắc sản phẩm và vận hành: [PRODUCT.md](../../PRODUCT.md)

--------------------------------------------------------------------------------

## Cải tiến tương lai

* **Nâng cấp Thống kê chéo lên API server khi sản lượng vượt ngưỡng:** Khi số lệnh hoàn thành vượt đều `300–500` lệnh/tháng, bổ sung `GET /api/reports/catalog-stats?year_month=YYYY-MM` chạy SQL `GROUP BY` trực tiếp trên SQLite (`< 10 ms`) hoặc nhúng `post_process_ids` vào `OrderRecord`.
* **Lưu bộ lọc hay dùng (Saved Filter Views):** Lưu sẵn tổ hợp bộ lọc Access theo người dùng trong `ui_prefs.json`.

--------------------------------------------------------------------------------

## Kế hoạch triển khai chi tiết

### Thứ tự triển khai (4 đợt, mỗi đợt đạt build và kiểm thử `exit 0`)

1. **Đợt 1 — Lõi `PrintWork.Core`, Chuỗi `.resx` & Unit Test Core (`#1–#16`, `#18`, `#55–#58`, `#60`, `#64`):**
   * Xây dựng các dịch vụ nền (`CatalogStore`, `PostProcessIndexStore`, `LocalConfigStore` v2 + cache/clone `ClientConfig`, bộ lọc `Filtering/`, `ClientXlsxExporter`, `InlineNewRowViewModels`, `CrossStatsViewModel`) và thêm `<Reference Include="System.IO.Compression" />` + `<Reference Include="System.Xml" />` vào `#1` (`PrintWork.Core.csproj`) cùng `System.IO.Compression` vào `#64` (`PrintWork.Core.Tests.csproj`).
   * Cập nhật đồng bộ `LocalizationKeys.cs` + `Strings.resx` để `LocalizationContractTests` vượt qua ngay; giữ nguyên chữ ký mọi constructor hiện có bằng tham số tùy chọn (`4` cho Office/Workshop, `2` cho `AdminCatalogViewModel`), đồng thời giữ tạm các thuộc tính/lệnh thêm cũ trên `AdminCatalogViewModel` tới Đợt 3.
   * Checkpoint cuối Đợt 1: `dotnet build client/PrintWork.sln --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true && dotnet test client/PrintWork.sln --configuration Release --no-build`.
2. **Đợt 2 — Điều khiển dùng chung, Token màu & Lưu bố cục cột (`#19–#20`, phần mới `#21`, `#22–#30`, phần WCAG `#59`):**
   * Bổ sung 3 nhóm (7 token màu) sáng/tối + kiểm tra `WCAG 2.2 AA >= 4.5:1` cho các cặp chữ/nền ở `ThemePolicyTests`, nâng cấp `UiHelpers.cs` (`DataGridColumnPersistence` v2 + `WindowWorkAreaHelper`), bổ sung `xmlns:iconPacks`/`xmlns:controls` và style mới ở `#21` (`BaseStyles.xaml`), xây dựng 5 thành phần (8 tệp) trong `Controls/` với `Loaded`/`Unloaded` đối xứng.
   * Giữ nguyên `DataGridExtensions` và style `dgx:` tới Đợt 3; checkpoint cuối Đợt 2: `dotnet build client/PrintWork.sln --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true && dotnet test client/PrintWork.sln --configuration Release --no-build`.
3. **Đợt 3 — Tách Shell Văn phòng, 5 `UserControl` cho 6 mục con Tab 3, Xưởng & Hộp thoại (`#2`, `#14` dọn thanh cũ, `#17`, `#18` gỡ khóa cũ, `#21`, `#31–#54`, phần dialog + kiểm tra `.csproj` `#59`):**
   * Gỡ `ManualOrderDialog.xaml/.cs`, tách 3 `UserControl` Tab + 5 `UserControl` cho 6 mục con Admin, tạo `CatalogItemEditDialog`, cập nhật `WorkshopShellWindow`, dọn các thuộc tính/lệnh thêm cũ trên `AdminCatalogViewModel` (`#14`) và xóa 4 khóa `.resx` hết dùng (`DialogManualOrderTitle`, `BtnNewManualOrder`, `AdminAccessDenied`, `Btn_CreateOrder`) ở `#2` + `#18`.
   * Xóa gói `DataGridExtensions` ở `#17` cùng lúc với gỡ style `dgx:` + `xmlns:dgx` ở `#21`, `#35`, `#37`, cập nhật `ThemePolicyTests` (`Views/CatalogItemEditDialog.xaml`, `Controls/AdvancedFilterDialog.xaml`, kiểm tra `.csproj`), rồi chạy checkpoint `pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client`.
4. **Đợt 4 — Kiểm chứng UI offscreen & Đồng bộ tài liệu (`#61–#63`):**
   * Cập nhật `SmokeScreenshotRunner.cs` (lọc `?status=done`, `"done_at"` lệnh `102`, mock `/api/orders/102`, `actorCoord`, `await CrossStats.LoadStage1Async`, 8 ảnh mới ở `1280x1024`/`1366x768`), nâng timeout `ui-smoke.ps1` lên `45s`, cập nhật [docs/domain.md](../domain.md#L137), và chạy cổng `pwsh -File scripts/tooling/verify.ps1`, `pwsh -File scripts/tooling/ui-smoke.ps1` cùng kiểm chứng E2E thực địa. *(Đồng bộ tham chiếu `DataGridExtensions`/`ManualOrderDialog` trong [printwork-v1-rebuild.md](printwork-v1-rebuild.md) thuộc bước `/egm:egm-drift-report` sau triển khai.)*

### Danh mục tệp tác động (64 tệp)

#### Nhóm A — `PrintWork.Core` (16 tệp)

| # | Tệp | Thao tác | Thay đổi và lý do |
| --- | --- | --- | --- |
| 1 | `client/src/PrintWork.Core/PrintWork.Core.csproj` | Sửa | Thêm `<Reference Include="System.IO.Compression" />` và `<Reference Include="System.Xml" />` để `ClientXlsxExporter` đóng gói `.xlsx` bằng BCL `.NET Framework 4.8` không cần NuGet ngoài |
| 2 | `client/src/PrintWork.Core/Contracts/LocalizationKeys.cs` | Sửa (Đợt 1 + 3) | Thêm khóa cho bộ lọc Access (`Filter_*`), 6 mục con Tab 3 (`AdminSubTab_*`, `CrossStats_*` gồm 3 nhãn tổ hợp/trống/lỗi), dòng `New Record` (`NewRecord_*`), xuất `.xlsx` (`ExportClient_*`), cảnh báo bị ẩn (`HiddenAlert_*`), trạng thái phiên; gỡ 4 khóa cũ (`DialogManualOrderTitle`, `BtnNewManualOrder`, `AdminAccessDenied`, `Btn_CreateOrder`) ở Đợt 3 |
| 3 | `client/src/PrintWork.Core/Services/LocalConfigStore.cs` | Sửa | Công khai `public void WriteBytesAtomic(string, byte[])` và `PostProcessIndexPath`; giữ `UiPreferences.ColumnLayoutSchemaVersion` mặc định `0` (`< 2` coi là v1, lưu `2`), `Dictionary<string, ColumnLayoutEntry> ColumnLayouts` khóa `$"{gridPrefix}.{columnKey}"`, `List<RecentPerformerEntry> RecentPerformers` (`<= 30`), bảo toàn `ColumnWidths`; cache `ClientConfig` trên RAM và trả bản sao mới (`Clone`) mỗi lần `LoadConfig()` |
| 4 | `client/src/PrintWork.Core/Services/CatalogStore.cs` | Tạo mới | Kho dùng chung `Printers`, `Materials`, `PostProcesses`, `PrinterMaterials`, `ToMutablePrinterMaterialsDictionary()` (cho `Detail.UpdateCatalogs`), `RefreshAsync`, `UpsertPrinter`/`UpsertSimple`/`SetPrinterMaterials` và sự kiện `CatalogsChanged` |
| 5 | `client/src/PrintWork.Core/Services/PostProcessIndexStore.cs` | Tạo mới | Cache cục bộ theo khóa bất biến `(OrderId, Revision, DoneAtMs)` tại `%LOCALAPPDATA%\PrintWork\post_process_index.json` nhận `LocalConfigStore` ở constructor, chỉ lưu `PostProcessIds[]` (~48 byte/mục, LRU `25.000`, ghi nguyên tử khi xong batch/hủy/`SetPassiveEntry`, phục hồi rỗng khi JSON lỗi) |
| 6 | `client/src/PrintWork.Core/Services/ClientXlsxExporter.cs` | Tạo mới | `Export(FilteredExportDocument, string)` thuần BCL (`new ZipArchive(stream, ZipArchiveMode.Create)` + `XmlWriter`, không dùng `ZipFile`) tạo `DuLieuLoc` (`t="inlineStr"`, `styles.xml` có 2 fill `none`+`gray125`, `numFmt` `0.00`/nguyên, bỏ `t="n"` khi `null`, lọc control char XML 1.0, `SanitizeExcelText`) và `ThongTinBoLoc` |
| 7 | `client/src/PrintWork.Core/Filtering/FilterModels.cs` | Tạo mới | Định nghĩa `FilterColumnDataType`, bảng `FilterOperator` cho 4 kiểu, `ColumnFilterDescriptor<TRow>`, `ColumnFilterCriterion`, `AdvancedFilterOrGroup`, `FilterChipSummary` và chuẩn ngày UTC+7 |
| 8 | `client/src/PrintWork.Core/Filtering/VietnameseTextNormalizer.cs` | Tạo mới | Chuẩn hóa tiếng Việt không dấu và chữ thường (`FormD`, bỏ `NonSpacingMark`, ánh xạ `\u0111`/`\u0110` sang `d`; viết escape Unicode trong `.cs` để đạt cổng `verify.ps1`) |
| 9 | `client/src/PrintWork.Core/Filtering/FilterExpressionParser.cs` | Tạo mới | Phân tích biểu thức Access theo kiểu cột (`=`, `!=`/`<>`, `>`, `>=`, `<`, `<=`, `a..b` với `a > b` trả lỗi nội tuyến, ngày không `HH:mm` lấy `00:00:00.000`/`23:59:59.999` UTC+7, `*`, `?`, từ khóa `AND`/`VA`, `OR`/`HOAC`, `NOT`/`KHONG`, `TRONG`/`KHONG TRONG` dùng escape `\uXXXX`), không ném ngoại lệ |
| 10 | `client/src/PrintWork.Core/Filtering/TableFilterEngine.cs` | Tạo mới | Động cơ DNF (`QuickSearch AND QuickStatusChip AND ColumnFilters AND AdvancedOrGroups`) tiêm `Func<DateTimeOffset> clock`, lọc trên giá trị gốc, trích xuất giá trị duy nhất lọc chéo cho popup cột |
| 11 | `client/src/PrintWork.Core/ViewModels/OrderPresentationModels.cs` | Sửa | Bổ sung giá trị gốc trên `OrderRowItem` (`ReceivedDateText` `dd/MM/yyyy`, `ReceivedDate`, `AreaM2` dùng nullable `src.AreaMm2`, `QuantityValue`, `SeenAtUtc`, `UpdatedAtUtc`, `EffectiveOrderStatus` đủ 6 giá trị `Draft`/`Pending`/`Done`/`Cancelled`/`SyncingOffline`/`Conflict`, dùng `Source.FileRelPath ?? Source.DropzoneRelPath` cho `QuickSearch`), `ReportSnapshotDisplayItem` (`Source`, `OrderId`, `DoneAtMs`, `AreaM2Decimal`) và `MonthlyReportDisplayItem` (`CreatedAtMs`, `RevisionNo`, `TotalAreaM2Decimal`) |
| 12 | `client/src/PrintWork.Core/ViewModels/InlineNewRowViewModels.cs` | Tạo mới | `InlineNewOrderViewModel`, `InlineNewPrinterViewModel`, `InlineNewSimpleCatalogViewModel`: validation trường bắt buộc từng bảng (bỏ mặc định `MaxWidthMm = 3200 mm`, miền `1..100000`), tách Performer `"Tên hiển thị (username)"` (không ngoặc gán `trimmed` cho cả `Username` & `DisplayName`) + cập nhật `RecentPerformers`, khóa `IsSubmitting`, `Enter`/`Esc`, lọc Vật liệu theo `CatalogStore` |
| 13 | `client/src/PrintWork.Core/ViewModels/OfficeShellViewModel.cs` | Sửa | Giữ constructor 4 tham số (thêm tham số tùy chọn), tách `ClientQuickSearchText` khỏi server `FilterQuery`, công khai `CrossStats`, `NewOrderRow`, `FilteredLiveReportCount`, `FilteredLiveReportAreaM2Text`, nối `CatalogStore` (`ToMutablePrinterMaterialsDictionary()`), `SetPassiveEntry`, `TableFilterEngine` Tab 1/Tab 2, nâng `Limit = 200`, SSE merge (`<= 200` / `> 200`), khóa KPI, `[Xem ngay]`, `HiddenCreatedOrderCode`, giữ `ActiveAdvancedFilterCount` |
| 14 | `client/src/PrintWork.Core/ViewModels/AdminCatalogViewModel.cs` | Sửa (Đợt 1 + 3) | Giữ constructor 2 tham số (`CatalogStore? = null`), đọc `PrinterMaterials` từ `CatalogStore`, bổ sung `RefreshAllCatalogsAsync()`, `NewPrinterRow`, `NewMaterialRow`, `NewPostProcessRow`, sửa `SelectedCompatPrinter`, bổ sung `SessionDisplayItem` (`CreatedAtMs`, `ExpiresAtMs`, `RevokedAtMs`, `StatusText`/`StatusTone` 3 mức `Revoked`/`Expired`/`Active`), chế độ chỉ đọc Điều phối viên (`0` yêu cầu `/api/admin/*`), `PATCH` sửa danh mục, theo dõi thay đổi chưa lưu trên ma trận (`UnsavedCompatChangeCount`, `HasUnsavedCompatChanges`, `RevertCompatChangesCommand`, `ShowInactiveCatalogItems`), gỡ 3 thanh nhập cũ ở Đợt 3 và gắn `TableFilterEngine` |
| 15 | `client/src/PrintWork.Core/ViewModels/CrossStatsViewModel.cs` | Tạo mới | Điều phối 2 chặng (`limit = Min(200, batchTarget - loaded.Count)` ngưỡng `500` + `"Tải tiếp"` `+500`; Chặng 2 tự chạy `1..50`/nút `> 50` qua `SemaphoreSlim(4)` + dùng `ApiClient.IsTransientNetworkOrGatewayError` retry `300..700 ms` + hủy `401`/`426` + log 1 dòng), chuẩn hóa Gia công `(SortOrder, Id)`, xử lý đồng hạng xác định (`Primary`, `Secondary`, `OrdinalIgnoreCase`), hàng `"(Chưa tải được gia công)"` ghim cuối bảng `Rank = "-"`, nạp 3 nhãn tiếng Việt từ `ILocalizationProvider`, xuất `.xlsx` |
| 16 | `client/src/PrintWork.Core/ViewModels/WorkshopShellViewModel.cs` | Sửa | Giữ constructor 4 tham số (tùy chọn), gắn `TableFilterEngine` lọc cột đơn cho `WorkshopOrdersGrid` (tìm nhanh qua `Source.FileRelPath ?? Source.DropzoneRelPath`), giữ nguyên `KpiUrgentAlertOrders`, thêm `HiddenUrgentAlertCount` và lệnh `[Xem ngay]` |

#### Nhóm B — `PrintWork.Desktop`: Gói, Tài nguyên, Theme & Điều khiển dùng chung (14 tệp)

| # | Tệp | Thao tác | Thay đổi và lý do |
| --- | --- | --- | --- |
| 17 | `client/src/PrintWork.Desktop/PrintWork.Desktop.csproj` | Sửa | Gỡ bỏ `<PackageReference Include="DataGridExtensions" Version="2.9.1" />` ở Đợt 3 cùng lúc với sửa Shell để tránh xung đột `ICollectionView.Filter` |
| 18 | `client/src/PrintWork.Desktop/Resources/Strings.resx` | Sửa (Đợt 1 + 3) | Cập nhật `Tab_Admin` -> `"Danh mục & Thống kê"`, thêm chuỗi tiếng Việt cho toàn bộ khóa mới ở `LocalizationKeys.cs`; gỡ 4 khóa cũ (`DialogManualOrderTitle`, `BtnNewManualOrder`, `AdminAccessDenied`, `Btn_CreateOrder`) ở Đợt 3 |
| 19 | `client/src/PrintWork.Desktop/Themes/Light.xaml` | Sửa | Thêm 3 nhóm (7 token `<Color>`/`<SolidColorBrush>`) sáng (`NewRecordRowBg #EDF7F2`, `NewRecordRowBorder #86CFA9`, `FilterActiveBg #DCEBFB`, `FilterActiveFg #164B8A`, `HiddenAlertBannerBg #FDECEC`, `HiddenAlertBannerFg #9B1C1C`, `HiddenAlertBannerBorder #E5A5A5`), các cặp chữ/nền đạt `WCAG 2.2 AA >= 4.5:1` |
| 20 | `client/src/PrintWork.Desktop/Themes/Dark.xaml` | Sửa | Thêm 3 nhóm (7 token màu) tối tương ứng (`NewRecordRowBg #1B2D25`, `NewRecordRowBorder #2F6E51`, `FilterActiveBg #1D354D`, `FilterActiveFg #8EC0EE`, `HiddenAlertBannerBg #3F1F21`, `HiddenAlertBannerFg #F4A39D`, `HiddenAlertBannerBorder #8C3B3B`), các cặp chữ/nền đạt `WCAG 2.2 AA >= 4.5:1` |
| 21 | `client/src/PrintWork.Desktop/Themes/BaseStyles.xaml` | Sửa (Đợt 2 + 3) | Đợt 2 thêm `xmlns:iconPacks`/`xmlns:controls`, `DataGridColumnHeader` 1 dòng `34px` (`ColumnFilterHeader.*`), `InlineCreateDataGridStyle` (`PART_NewRecordRow` trên `PART_ScrollContentPresenter`), `SubTabControlStyle`, `NumericCellElementStyle`; Đợt 3 xóa style `dgx:DataGridFilterColumnControl` và `xmlns:dgx` |
| 22 | `client/src/PrintWork.Desktop/Views/UiHelpers.cs` | Sửa | Thêm `ColumnLayout.Key`, `DataGridColumnPersistence` giữ overload `Attach(DataGrid, string, LocalConfigStore)` + v2 khử rung `400ms`, nghe `DataGrid.ColumnReordered`, kiểm biên/khử trùng `DisplayIndex`, dùng 9 `gridPrefix`, bảo toàn `Width="*"` & `ColumnWidths` cũ, menu `"Khôi phục cột mặc định"`, `WindowWorkAreaHelper.ClampToWorkArea` (thoát sớm bỏ qua kẹp kích thước và vị trí khi offscreen smoke; bảo vệ `workArea < Min`), gắn/gỡ sự kiện đối xứng tại `Loaded`/`Unloaded` |
| 23 | `client/src/PrintWork.Desktop/Controls/TableFilterController.cs` | Tạo mới | Khai báo attached property `ColumnFilterHeader`, cầu nối `DataGrid` với `TableFilterEngine`, nắm `ICollectionView.Filter`, khởi tạo lười `1` `ColumnFilterPopup`/bảng, nghe `ColumnFilterRequestedEvent`, nối phím `Ctrl+N` theo `InlineCreateBehavior.IsEnabled`, gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |
| 24 | `client/src/PrintWork.Desktop/Controls/ColumnFilterPopup.xaml` | Tạo mới | Popup lọc Access (`PopupAnimation="None"`, viền phẳng `1px`): ô gõ toán tử, nút lọc nhanh theo kiểu cột, ô tìm nhanh và danh sách tick giá trị duy nhất ảo hóa `VirtualizingStackPanel` kèm `(Trống)` |
| 25 | `client/src/PrintWork.Desktop/Controls/ColumnFilterPopup.xaml.cs` | Tạo mới | Định vị popup tại tiêu đề cột, nạp lười giá trị lọc chéo, báo lỗi phân tích cú pháp nội tuyến, đóng popup khi bấm `Esc`/ra ngoài/Áp dụng và xóa trạng thái tạm |
| 26 | `client/src/PrintWork.Desktop/Controls/AdvancedFilterDialog.xaml` | Tạo mới | Hộp thoại lưới `HOẶC` nhiều hàng (*Filter by Form* chuẩn `PrintWorkWindowStyle`) cho 3 bảng Văn phòng |
| 27 | `client/src/PrintWork.Desktop/Controls/AdvancedFilterDialog.xaml.cs` | Tạo mới | Quản lý thêm/xóa dòng `HOẶC`, lọc danh sách toán tử theo kiểu cột và cập nhật câu tóm tắt tiếng Việt |
| 28 | `client/src/PrintWork.Desktop/Controls/ActiveFilterStrip.xaml` | Tạo mới | Thanh `28px` (ẩn khi không lọc) hiện chip xóa điều kiện, `Xóa tất cả`, `"Đang hiện X / Y dòng đã tải"`, `"Tải thêm"`, dải lệnh cảnh báo bị ẩn và dải mở khóa nháp mới bị lọc che |
| 29 | `client/src/PrintWork.Desktop/Controls/ActiveFilterStrip.xaml.cs` | Tạo mới | Ràng buộc điều kiện đang bật, xử lý xóa chip, bấm `[Xem ngay]` và `[Mở / Xóa lọc]` |
| 30 | `client/src/PrintWork.Desktop/Controls/QuickAddRowPresenter.cs` | Tạo mới | Khai báo `InlineCreateBehavior.IsEnabled` và `TargetColumnKey`, phần tử trong `PART_NewRecordRow` (trên `PART_ScrollContentPresenter`) đồng bộ `ActualWidth`, `DisplayIndex` và `HorizontalOffset` của cột; gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |

#### Nhóm C — `PrintWork.Desktop/Views`: Shell, Tab, Mục con Tab 3 & Hộp thoại (24 tệp)

| # | Tệp | Thao tác | Thay đổi và lý do |
| --- | --- | --- | --- |
| 31 | `client/src/PrintWork.Desktop/Views/ManualOrderDialog.xaml` | Xóa | Loại bỏ hộp thoại tạo lệnh thủ công cũ để thống nhất dùng dòng `New Record` trên `OfficeOrdersGrid` |
| 32 | `client/src/PrintWork.Desktop/Views/ManualOrderDialog.xaml.cs` | Xóa | Gỡ code-behind của `ManualOrderDialog` |
| 33 | `client/src/PrintWork.Desktop/Views/CatalogItemEditDialog.xaml` | Tạo mới | Hộp thoại Sửa danh mục cho Quản lý (`Tên`, `Khổ tối đa mm` với Máy in, `Mã` chỉ đọc) theo `PrintWorkWindowStyle` |
| 34 | `client/src/PrintWork.Desktop/Views/CatalogItemEditDialog.xaml.cs` | Tạo mới | Nhận delegate `onSaveAsync` từ `AdminCatalogViewModel`, giữ nội dung khi lỗi `400` và hiển thị lỗi tại trường |
| 35 | `client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml` | Sửa | Rút gọn còn khung vỏ chính (TitleBar, Activity Bar `50px`, StatusBar, host 3 Tab `UserControl`, mặc định `1240x860` `MinWidth="1024"`), xóa `xmlns:dgx` và mọi thuộc tính `dgx:` |
| 36 | `client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml.cs` | Sửa | Rút gọn xuống còn ~150–200 dòng điều phối shell: `ClampToWorkArea`, bảo vệ rời Tab khi có thay đổi chưa lưu trên ma trận (`_suppressTabGuard`), nút Refresh gọi `Admin.RefreshAllCatalogsAsync()` ở Tab 3, hủy `CrossStats` ở `Closed`, gỡ lời gọi `ManualOrderDialog`, giữ SSE/Update |
| 37 | `client/src/PrintWork.Desktop/Views/WorkshopShellWindow.xaml` | Sửa | Xóa `xmlns:dgx` và mọi `dgx:`, chỉnh 10 cột đầu `WorkshopOrdersGrid` còn `<= 948px` đưa `Phiên bản` + `DS918+` lên nhóm đầu cho `1366x768` (mặc định `1260x720`), gắn `ColumnLayout.Key`, `TableFilterController` và `ActiveFilterStrip` |
| 38 | `client/src/PrintWork.Desktop/Views/WorkshopShellWindow.xaml.cs` | Sửa | Khởi tạo `TableFilterController` cột đơn, nối `[Xem ngay]` lệnh cảnh báo bị ẩn, `ClampToWorkArea` và hủy đăng ký sự kiện tại `Closed`/`Unloaded` |
| 39 | `client/src/PrintWork.Desktop/Views/Tabs/OrdersWorkspaceView.xaml` | Tạo mới | Tab 1 tách khỏi Shell: Dropzone, Phạm vi server (`FilterQuery`) + `OfficeQuickSearchBar` (`ClientQuickSearchText`) + `Lọc nâng cao` + nút tách 2 kiểu xuất `.xlsx` (hộp nhắc xác nhận khi xuất server lúc đang lọc) + `+ Thêm mới`, `OfficeOrdersGrid` (`Ngày nhận`, `PART_NewRecordRow` đặt `[+]/[X]` tại `AreaM2`), `ActiveFilterStrip`, `DetailDrawer` |
| 40 | `client/src/PrintWork.Desktop/Views/Tabs/OrdersWorkspaceView.xaml.cs` | Tạo mới | Nối `OfficeDragDropHandler`, `TableFilterController`, `QuickAddRowPresenter`, phím `Ctrl+N`/`Enter`/`Esc`, chọn nháp mới mở `DetailDrawer` focus `WidthInput`, gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |
| 41 | `client/src/PrintWork.Desktop/Views/Tabs/ReportsWorkspaceView.xaml` | Tạo mới | Tab 2 tách khỏi Shell: khóa 4 KPI tháng và 2 biểu đồ `OxyPlot`, gắn sắp xếp cột mới + `TableFilterController` + `Lọc nâng cao` + `Xuất Excel bảng đang lọc` cho `LiveReportItems` và chân bảng (`FilteredLiveReportCount`, `FilteredLiveReportAreaM2Text`) |
| 42 | `client/src/PrintWork.Desktop/Views/Tabs/ReportsWorkspaceView.xaml.cs` | Tạo mới | Điều phối lọc 2 bảng Tab 2, xuất `.xlsx` qua `ClientXlsxExporter`, cập nhật biểu đồ `ReportChartBuilder`, gắn/gỡ `ThemeManager.ThemeChanged` đối xứng tại `Loaded`/`Unloaded` |
| 43 | `client/src/PrintWork.Desktop/Views/Tabs/AdminWorkspaceView.xaml` | Tạo mới | Khung Tab 3 `SubTabControlStyle` 1 hàng (`Máy in`, `Vật liệu`, `Gia công`, `Tương thích`, `Thống kê chéo`, `Hệ thống & Phiên`), huy hiệu chỉ đọc Điều phối viên, ẩn mục 6 |
| 44 | `client/src/PrintWork.Desktop/Views/Tabs/AdminWorkspaceView.xaml.cs` | Tạo mới | Điều phối 6 mục con, ép `SelectedIndex = 0` khi `!IsManager`, hoàn tác tab bằng `_suppressTabGuard` nếu rời ma trận còn thay đổi chưa lưu, hủy tác vụ nền của `CrossStatsViewModel` khi rời Tab 3, gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |
| 45 | `client/src/PrintWork.Desktop/Views/Admin/AdminPrintersView.xaml` | Tạo mới | Mục con `Máy in`: tìm nhanh, lọc `Bật/Tắt`, `+ Thêm mới` (Quản lý), `DataGrid` + `PART_NewRecordRow` không mặc định `MaxWidthMm = 3200 mm`, cột `Sửa`/`Bật/Tắt` và chế độ chỉ đọc Điều phối viên |
| 46 | `client/src/PrintWork.Desktop/Views/Admin/AdminPrintersView.xaml.cs` | Tạo mới | Nối `TableFilterController`, `QuickAddRowPresenter`, phím `Ctrl+N`/`Enter`/`Esc`, mở `CatalogItemEditDialog` ủy quyền qua `AdminCatalogViewModel`, gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |
| 47 | `client/src/PrintWork.Desktop/Views/Admin/SimpleCatalogView.xaml` | Tạo mới | View tham số hóa dùng chung cho `Vật liệu` và `Gia công`: tìm nhanh, lọc `Bật/Tắt`, `+ Thêm mới`, `DataGrid` + `PART_NewRecordRow` và cột `Sửa`/`Bật/Tắt` |
| 48 | `client/src/PrintWork.Desktop/Views/Admin/SimpleCatalogView.xaml.cs` | Tạo mới | Tham số `CatalogKind` (`Material` / `PostProcess`), nối `TableFilterController`, `QuickAddRowPresenter`, `CatalogItemEditDialog` và gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |
| 49 | `client/src/PrintWork.Desktop/Views/Admin/AdminCompatMatrixView.xaml` | Tạo mới | Ma trận 2 khung Máy in - Vật liệu (có tìm nhanh), nút `"Hiện mục đã tắt"`, chỉ báo `"Có N thay đổi chưa lưu — [Lưu] [Hoàn tác]"` và chế độ chỉ đọc Điều phối viên |
| 50 | `client/src/PrintWork.Desktop/Views/Admin/AdminCompatMatrixView.xaml.cs` | Tạo mới | Đồng bộ chọn Máy in/Vật liệu với `AdminCatalogViewModel`, bảo vệ đổi `SelectedCompatPrinter` khi `HasUnsavedCompatChanges == true`, làm mới `CatalogStore` sau khi lưu, gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |
| 51 | `client/src/PrintWork.Desktop/Views/Admin/AdminCrossStatsView.xaml` | Tạo mới | Mục con `Thống kê chéo`: chọn `YYYY-MM`, chuyển Nhiều nhất/Thấp nhất (`Số lệnh`/`m²`), `"Phân tích Gia công"`, `Lọc nâng cao`, xuất `.xlsx`, bảng tổ hợp, khối mục đang bật có `0 lệnh`, tiến trình/Hủy, `"Tải tiếp"`/`"Thử lại"` |
| 52 | `client/src/PrintWork.Desktop/Views/Admin/AdminCrossStatsView.xaml.cs` | Tạo mới | Gắn `CrossStatsViewModel`, `TableFilterController`, `AdvancedFilterDialog`, `ClientXlsxExporter`, hủy tác vụ nền khi chuyển mục/tab, gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |
| 53 | `client/src/PrintWork.Desktop/Views/Admin/AdminSystemSessionsView.xaml` | Tạo mới | Mục con `Hệ thống & Phiên` (chỉ Quản lý): cài đặt số ngày giữ tệp (`file_retention_days`), bảng phiên có `TableFilterController` và nút thu hồi phiên |
| 54 | `client/src/PrintWork.Desktop/Views/Admin/AdminSystemSessionsView.xaml.cs` | Tạo mới | Nối lưu cấu hình số ngày giữ tệp, làm mới/thu hồi phiên trong `AdminCatalogViewModel` và gắn/gỡ đối xứng tại `Loaded`/`Unloaded` |

#### Nhóm D — Kiểm thử, Kiểm chứng UI offscreen & Tài liệu (10 tệp)

| # | Tệp | Thao tác | Thay đổi và lý do |
| --- | --- | --- | --- |
| 55 | `client/tests/PrintWork.Core.Tests/TableFilterEngineTests.cs` | Tạo mới | Test tiếng Việt có dấu + `\u0111`/`\u0110` (dùng escape `\uXXXX` trong `.cs`), thập phân `.`/`,`, ngày UTC+7 (gồm nửa đêm + `Func<DateTimeOffset>` clock + mốc `00:00:00.000`/`23:59:59.999` không `HH:mm`), `NOT > AND > OR`, ngoặc kép hở, khoảng ngược `10..5` báo lỗi, `31/02/2026`, `null` và DNF 4 vế |
| 56 | `client/tests/PrintWork.Core.Tests/ClientXlsxExporterTests.cs` | Tạo mới | Kiểm tra gói `.xlsx` qua `new ZipArchive(stream, ZipArchiveMode.Read)` + `XDocument.Load(Stream)`, đúng 2 sheet (`DuLieuLoc` hàng 1 + `ThongTinBoLoc`), `styles.xml` có 2 fill chuẩn, `t="n"`, 0 dòng, `HasMoreOrders`, `SanitizeExcelText` cho `"  =SUM(A1)"`, `=`, `+`, `-`, `@`, `\t`, `\r`, `\n` và control char XML (dùng escape `\uXXXX` cho dữ liệu tiếng Việt) |
| 57 | `client/tests/PrintWork.Core.Tests/CrossStatsViewModelTests.cs` | Tạo mới | Test 2 chặng, `SemaphoreSlim(4)` + `IsTransientNetworkOrGatewayError`, không cộng trùng `AreaMm2`, hàng `"(Chưa tải được gia công)"` (`Rank = "-"`) cho `FailedOrderIds`, cache/vô hiệu hóa theo `Revision`/`DoneAtMs`, đẩy LRU, trang 3 `limit=100`, xử lý đồng hạng xác định (`SortOrder, Id` + bộ khóa), hủy giữa Chặng 2/`401`/`426`, khóa khẳng định `0 lệnh` khi mẫu `> 500` + `"Tải tiếp"` |
| 58 | `client/tests/PrintWork.Core.Tests/InlineNewRecordAndPersistenceTests.cs` | Tạo mới | Test máy trạng thái `New Record` (mặc định đóng, `Enter`/`Esc`, `IsSubmitting`, giữ nháp khi lỗi/SSE, bỏ mặc định `MaxWidthMm = 3200 mm`, tách Performer gồm chuỗi tự do + `RecentPerformers`, `SortOrder`), `UiPreferences` v2 (`ColumnLayoutSchemaVersion` `0 -> 2`, giữ nguyên `ColumnWidths`) và cache/clone `ClientConfig` |
| 59 | `client/tests/PrintWork.Core.Tests/ThemePolicyTests.cs` | Sửa (Đợt 2 + 3) | Đợt 2 thêm kiểm tra `WCAG 2.2 AA >= 4.5:1` cho các cặp chữ/nền trong 3 nhóm (7 token) Light/Dark mới; Đợt 3 xóa `Views/ManualOrderDialog.xaml`, thêm `Views/CatalogItemEditDialog.xaml` + `Controls/AdvancedFilterDialog.xaml` (phân giải từ `PrintWork.Desktop/`) và kiểm tra tĩnh `PrintWork.Desktop.csproj` không còn `DataGridExtensions` |
| 60 | `client/tests/PrintWork.Core.Tests/OrderViewModelTests.cs` | Sửa | Giữ test `ActiveAdvancedFilterCount` và 6 thuộc tính server; thêm test `Limit = 200`, `ClientQuickSearchText` không gửi `?q=` lên server, SSE `<= 200` theo `Id` vs `> 200` `HasPendingRemoteUpdates`, `SetPassiveEntry`, cập nhật `CatalogStore`, khóa KPI, Điều phối viên `0` yêu cầu `/api/admin/*` (kể cả đổi tab/compat) và test `WorkshopShellViewModel` (lọc cột đơn, bất biến `KpiUrgentAlertOrders`, `HiddenUrgentAlertCount`, `[Xem ngay]`) |
| 61 | `client/src/PrintWork.Desktop/SmokeScreenshotRunner.cs` | Sửa | Cập nhật `SmokeHttpHandler` lọc `?status=done`, thêm `"done_at"` lệnh `102`, mock `/api/orders/102` kèm `post_process_ids`, thêm `actorCoord` (trả `403` cho `/api/admin/*`), chủ động `await CrossStats.LoadStage1Async("2026-11")`; chụp Sáng/Tối tại `1280x1024` (Office) và `1366x768` (Workshop) xuất 8 ảnh mới: `office-orders-filtered-newrecord-light/dark.png`, `office-admin-crossstats-light/dark.png`, `office-admin-coord-readonly-light/dark.png`, `workshop-1366-light/dark.png` |
| 62 | `scripts/tooling/ui-smoke.ps1` | Sửa | Kiểm chứng đủ danh sách ảnh PNG hiện có và 8 ảnh mới (`>= 4096` byte/tệp) đồng thời tăng timeout từ `20s` lên `45s` |
| 63 | `docs/domain.md` | Sửa | Cập nhật dòng 137 ([docs/domain.md](../domain.md#L137)) ghi nhận phạm vi Thống kê chéo 1 tháng phía client tại Tab Danh mục & Thống kê |
| 64 | `client/tests/PrintWork.Core.Tests/PrintWork.Core.Tests.csproj` | Sửa | Thêm `<Reference Include="System.IO.Compression" />` ở Đợt 1 để `#56` dùng `ZipArchive` trên `.NET Framework 4.8` |

### Kế hoạch kiểm chứng

* **Biên dịch, kiểm thử & cổng tự động Repo (`AGENTS.md` §6):**
  * Vòng lặp từng đợt (Đợt 1 và Đợt 2): `dotnet build client/PrintWork.sln --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true && dotnet test client/PrintWork.sln --configuration Release --no-build`.
  * Cổng hợp nhất sau Đợt 3: `pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client` (bao gồm bước build và test ở trên kèm kiểm tra 0 emoji, 0 dấu tiếng Việt trong `.cs`/`.xaml`/`.csproj`, `LocalizationContractTests`, `ThemePolicyTests` xác nhận `WCAG 2.2 AA >= 4.5:1` và gỡ `DataGridExtensions`).
  * Trước khi commit/push: chạy cổng đầy đủ `pwsh -File scripts/tooling/verify.ps1` bắt buộc thoát `exit 0`.
* **Kiểm chứng UI offscreen (`ui-smoke.ps1`):**
  * Tự động: `pwsh -File scripts/tooling/ui-smoke.ps1` thoát `exit 0` và xác nhận toàn bộ tệp PNG (kể cả 8 ảnh mới ở `1280x1024` / `1366x768`) có dung lượng `>= 4096` byte.
  * Trực quan: người kiểm tra rà soát ảnh PNG xác nhận tiêu đề cột hiển thị 1 dòng không còn dải ô lọc 2 tầng cũ và không cắt chữ, có cột `Ngày nhận`, `Phiên bản` + `DS918+` hiện gọn trong khung `1366x768` của `WorkshopOrdersGrid`, `PART_NewRecordRow` thẳng hàng cột, 6 mục con Tab 3 nằm 1 hàng không xuống dòng, và chế độ chỉ đọc Điều phối viên hiển thị huy hiệu `"Chỉ xem - Điều phối viên"` đồng thời ẩn mục 6, `+ Thêm mới`, `Sửa` và `PART_NewRecordRow`.
* **Kiểm chứng E2E & Tài nguyên thực địa:**
  * **Nâng cấp `ui_prefs.json` & bố cục:** Khởi chạy với `ui_prefs.json` chứa `office.0..11`/`workshop.0..12` trên `1280x1024` và `1366x768`, xác nhận cửa sổ kẹp vừa `WorkArea`, giữ nguyên `ColumnWidths`, áp dụng `ColumnLayouts` v2 và bấm `"Khôi phục cột mặc định"` đưa thứ tự + độ rộng về mặc định đồng thời xóa các mục tùy chỉnh trong `ColumnLayouts`.
  * **Xuất `.xlsx` trên Excel / LibreOffice Calc:** Xuất `OfficeOrdersGrid` đang lọc (`Ngày nhận = 24-11-2026`, `m² < 5`, có ít nhất 1 dòng thử chứa chuỗi bắt đầu bằng `"  =SUM(A1)"`) và `AdminCrossStatsView`; xác nhận `DuLieuLoc` có tiêu đề hàng 1, tính đúng hàm `SUM`, khử ký tự công thức đầu ô và `ThongTinBoLoc` khớp phạm vi tải + tổng `m²`.
  * **Nhật ký quyền Điều phối viên & RAM Windows 7 SP1 x64:** Dùng tài khoản Điều phối viên duyệt đủ 5 mục Tab 3, xác nhận `0` yêu cầu `403` trong log server và `%LOCALAPPDATA%\PrintWork\logs`; chạy Thống kê chéo và đảo Theme/Tab `10` lần trên `Windows 7 SP1 x64`, xác nhận `Working Set` của `PrintWork.Desktop` duy trì `< 150 MiB`.
  * **An toàn nhập liệu `PART_NewRecordRow`:** Gõ dở trong dòng `New Record` khi có SSE `orders_changed` xác nhận không mất nội dung đang nhập; nhập `Máy in` thiếu `MaxWidthMm` rồi nhấn `Enter` xác nhận giữ nguyên các giá trị đã nhập, hiện lỗi xác thực tại `MaxWidthMm`, chuyển focus vào ô này và phát sinh `0` yêu cầu lên server.

--------------------------------------------------------------------------------

## Chú giải thuật ngữ

* **BCL (Base Class Library):** Thư viện chuẩn tích hợp trong `.NET Framework 4.8`, không cần thêm gói NuGet ngoài.
* **DNF (Disjunctive Normal Form):** Cách ghép điều kiện kiểu Access — các điều kiện trong cùng hàng ghép `VÀ` (`AND`), nhiều hàng ghép `HOẶC` (`OR`).
* **LRU (Least Recently Used):** Cơ chế loại bỏ mục ít dùng gần đây nhất khi bộ đệm đạt ngưỡng tối đa (ví dụ: `25.000` bản ghi tại `PostProcessIndexStore`, `30` mục tại `RecentPerformers`).
* **OOXML:** Định dạng Office Open XML chuẩn của tệp `.xlsx`.
* **`PART_NewRecordRow`:** Hàng nhập bản ghi mới gắn cố định trong khuôn mẫu `DataGrid` ngay dưới tiêu đề cột, tách khỏi `ItemsSource`.
* **`SemaphoreSlim`:** Cơ chế khóa giới hạn số yêu cầu bất đồng bộ đồng thời (tối đa `4` yêu cầu ở Chặng 2).
* **SSE (Server-Sent Events):** Kênh server đẩy sự kiện thay đổi lệnh về máy trạm theo thời gian thực.
* **`WorkArea`:** Vùng làm việc khả dụng của màn hình trừ thanh tác vụ Windows.

*Soạn thảo theo quy trình EGM*
