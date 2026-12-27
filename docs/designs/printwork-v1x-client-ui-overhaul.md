---
source:
  - client/src/PrintWork.Desktop/**
  - client/src/PrintWork.Core/Services/DeliveryCalendarProjector.cs
  - client/src/PrintWork.Core/Services/WorkshopKanbanProjector.cs
---
# Đại tu UI/UX PrintWork Client và Hệ thống thiết kế Claude Code 1:1 (Giai đoạn 1)

* **Author:** advertruongthinh-code
* **Status:** Approved
* **Date:** 2026-12-02

Phạm vi S7–S8 và Lịch Tuần được cập nhật ngày 2026-12-05 trong [phụ lục đã duyệt](printwork-v1x-catalog-and-order-statistics.md). Kế hoạch chuyển đổi tầng giao diện sang Embedded Web UI (Client v2, dải phiên bản phát triển `0.x.x` từ `VERSION`, giữ WPF cho tới mốc gỡ `3b`) được đặc tả tại [printwork-client-v2-webui.md](printwork-client-v2-webui.md) (duyệt ngày 2026-12-25, ADR #128).

--------------------------------------------------------------------------------

## Tổng quan (Overview)

Tài liệu này đặc tả Giai đoạn 1 của đợt nâng cấp giao diện, trải nghiệm người dùng và chuẩn hóa các thành phần dùng chung cho `PrintWork.Desktop`, `PrintWork.Core` cùng các điểm mở rộng cần thiết trên `printwork-server` (SQLite/API), dựa trên hệ thống thiết kế Claude Code Web (Light/Dark 1:1) kết hợp sắc Cam & Xanh Navy PrintWork, bố cục Kanban kiểu Notion và bảng dữ liệu chuẩn Excel/Access.

Giai đoạn 1 bao gồm:
1. **Vá bảo mật & mở rộng Backend (`S1`, triển khai độc lập trước các slice UI):** Vá `validate_reason` chặn giả mạo quyền Quản lý, Migration `0007` (`expected_delivery_at` 12h AM/PM, snapshot `post_process_names` + backfill), xóa/khôi phục danh mục quan hệ (`Máy in`, `Vật liệu in`, `Gia công`).
2. **Hệ thống thiết kế & điều khiển dùng chung (`S2`–`S3`):** Bảng token Light/Dark 1:1, tái tạo style `GridSplitter` trực tiếp trong XAML, thanh xác nhận tại chỗ `InlineConfirmBar`, `ExplorerSelectionBehavior` trên nền `SelectionMode="Extended"` sẵn có của WPF, `ColumnFilterPopup` và xuất Excel theo ngữ cảnh.
3. **5 màn hình vận hành (`S4`–`S7`):** Hợp nhất 7 màn hình cũ (gồm Bảng Xưởng dư thừa và các màn hình tách lẻ) thành 5 màn hình vận hành gọn gàng: `Lệnh sản xuất` (kèm `Dropzone` Float và `OrderInspectorView` 3 cụm), `Lịch giao` (dùng chung Văn phòng & Xưởng, mật độ 10–100 đơn/ngày), `Xưởng Kanban` (4 cột liền khít + thẻ 3 cụm), `Báo cáo & Chốt tháng`, và `Danh mục & Hệ thống` (3 bảng danh mục kiểu Access + thống kê/phiên), kèm hợp nhất phạm vi QA Wave 7 (`#25`).

Giai đoạn 2 sẽ xử lý riêng `PrintWork.Deployer`, chuỗi phiên bản `0.x.x` và `#26`.

## Vấn đề hiện tại (The Problem)

Qua rà soát 23 ảnh chụp màn hình hiện tại của `PrintWork.Desktop`, đối chiếu với Claude Code Web và mã nguồn thực tế:

1. **Nhiều đường viền và khung lồng nhau trên 7 màn hình cũ:** Các panel, thẻ và ô bảng sử dụng nhiều viền đậm và khoảng đệm lồng nhau, làm thu hẹp vùng dữ liệu trên màn hình `1280x1024` và `1366x768`.
2. **Dòng thêm mới (`QuickAddRow`) chèn trực tiếp trên bảng lệnh Văn phòng:** Không đủ chiều ngang để nhập đầy đủ thông số lệnh, trong khi 3 bảng danh mục lại cần giữ dòng `New Record` kiểu Access để nhập nhanh.
3. **Chọn nhiều dòng và xuất Excel chưa đồng nhất:** Cột checkbox chiếm `36px` chiều ngang; thiếu thao tác chọn kiểu Windows Explorer và xuất Excel chưa phân biệt giữa dòng đang chọn và toàn bộ kết quả đang lọc.
4. **Thiếu ngày giờ giao dự kiến và góc nhìn Lịch:** Lệnh sản xuất chưa có trường `expected_delivery_at` (12h AM/PM), đồng thời bộ lịch cũ bị lệch thứ trong tuần (ví dụ ngày `01/12/2026`), khiến Văn phòng và Xưởng khó theo dõi 10–100 đơn giao trong ngày.
5. **Màn hình Xưởng thiếu tổ chức theo luồng công việc:** Duy trì góc nhìn Bảng dư thừa trong khi dạng Thẻ chưa chia cột Kanban (`Chờ đồng bộ DS918+`, `Sẵn sàng in`, `Hoàn thành`, `Đã hủy`), chưa có thu gọn cột, kéo-thả, ghim thẻ và nhóm theo máy/vật liệu/khách.
6. **Danh mục thiếu quy tắc dữ liệu quan hệ:** Chưa có cơ chế xóa cứng vs ẩn (`Ngừng sử dụng`) và chưa đóng băng tên gia công trên `monthly_report_items` của báo cáo tháng đã chốt; một số nhãn trong `Strings.resx` còn mang tính kỹ thuật.
7. **Trùng lặp xử lý lọc/bảng và lỗ hổng `validate_reason`:** Một số logic lọc/xuất dữ liệu lặp giữa các ViewModel; `validate_reason` cho phép vai trò khác Quản lý gửi `ReasonCode::ManagerOverride`; issue `#25` cần hợp nhất vào đợt kiểm thử Giai đoạn 1.

## Mục tiêu (Goals)

* **Hệ thống thiết kế Claude Code 1:1 pha Brand Cam & Navy (Sáng & Tối):** Áp dụng bề mặt trung tính Claude Code, điểm nhấn Cam (`#C24E0E`/`#F0803C`) + Xanh Navy (`#1B365D`/`#2D5A9E`), **Logo chữ thuần túy (`PrintWork` wordmark, không logo mark: 2 màu Navy + Cam trên nền sáng, chữ trắng `#FFFFFF` trên nền tối)**, nút UI chrome chỉ-icon (`28x28px`), nút nghiệp vụ 3 chế độ (`Icon only`, `Icon + Text -> Icon only`, `Text only -> Icon only` dùng `MinWidth` thích ứng High-DPI), chia panel sát cạnh hairline `1px`, restyle `GridSplitter` sẵn có (`Storyboard` trễ `100ms` `#257DE0`), chế độ **Float sát mép (`Ctrl+B` / `Ctrl+D`)** từ `top: 89px` và đóng bằng `Esc`/click ngoài, mọi cặp màu đạt WCAG 2.2 AA (`>= 4.5:1`).
* **Bảng chuẩn Excel, Chọn kiểu Explorer & Xuất Excel theo ngữ cảnh:** Bỏ cột checkbox và bỏ dòng Tổng (`Total Row`); giữ đổi thứ tự, kéo rộng, ghim cột (`FrozenColumnCount`), ẩn/hiện cột, căn lề chuẩn; hiển thị trạng thái bằng **Badge mềm không viền** (`StatusBadge`); giữ nền bảng trung tính + highlight dòng chọn rõ nét (không tô màu nền dòng theo trạng thái); chọn nhiều dòng qua `ExplorerSelectionBehavior` trên nền `SelectionMode="Extended"` (`Click`, `Ctrl+Click`, `Shift+Click`, `Ctrl+A`, `Esc` bỏ chọn, click vùng trống bỏ chọn, chuột phải giữ chọn); xuất Excel theo dòng đang chọn hoặc toàn bộ tập đang lọc.
* **Bảng lệnh Văn phòng, Giao dự kiến 12h AM/PM & Vá `validate_reason`:** Gỡ `QuickAddRow`; Panel phải (`OrderInspectorView`) 3 chế độ (`Create`, `DetailEdit`, `BatchEdit`) gồm toàn bộ thao tác hàng loạt nằm ở chân Panel phải (không còn thanh Batch Bar dưới bảng); `ColumnFilterPopup` neo động; ô tìm kiếm `TextTrimming="CharacterEllipsis"`; bổ sung `expected_delivery_at` 12h AM/PM (`vn_date(expected_delivery_at) >= received_date`); vá `validate_reason` chặn giả mạo `ManagerOverride` cho cả API đơn lẻ và Wave 5 batch.
* **Góc nhìn Lịch giao (`DeliveryCalendarView`) dùng chung Văn phòng & Xưởng:** Chỉ hiện đơn có ngày giờ giao dự kiến kèm Badge trạng thái; sửa lỗi tính thứ trong tuần; đánh dấu `Hôm nay` viền Cam và tô nhiệt 5 mức (`độ cận kề × m² chưa hoàn thành`); mặc định **Tháng mật độ + Lịch ngày AM/PM** chịu tải 10–100 đơn/ngày, kèm nút chuyển **Tuần 7 cột** (mỗi cột ngày ảo hóa độc lập); bấm đơn mở `OrderInspectorView` bên phải theo đúng phân quyền vai trò trong [docs/domain.md](../domain.md).
* **Xưởng in Notion Kanban 4 cột + Lịch giao:** Bỏ góc nhìn Bảng và bộ lọc trạng thái; 4 cột liền khít (`Chờ đồng bộ DS918+` có cảnh báo đồng bộ nhưng không khóa cứng hoàn thành nếu file đã dọn dẹp theo chu kỳ, `Sẵn sàng in`, `Hoàn thành`, `Đã hủy`), `MinWidth="240"`, `expandedCount >= 1`; thẻ 3 cụm (Header ngày giao + diện tích + Pin; Thi công in đậm; Khách hàng + biểu tượng `HasNote` khi có ghi chú); ghim/reorder cục bộ trong `ui_prefs.json`; nhóm (`Không nhóm`, `Máy in`, `Vật liệu in`, `Khách hàng`) thu gọn/mở rộng được; sắp xếp kèm nút đảo chiều Tăng/Giảm; khóa toàn bộ trường nội dung đơn chỉ đọc ở Xưởng (chỉ cho phép thao tác `Hoàn thành` từ thẻ hoặc chân Panel phải khi chọn nhiều thẻ `Sẵn sàng in`).
* **3 Bảng danh mục kiểu Access và toàn vẹn dữ liệu quan hệ:** Giữ dòng `New Record` trực tiếp trên 3 bảng (`Máy in`, `Vật liệu in`, `Gia công`), hỗ trợ chọn nhiều dòng kiểu Explorer; đổi tên tự cập nhật các lệnh chưa chốt qua FK JOIN mà không gây cảnh báo lệch giả trên báo cáo tháng đã chốt; đóng băng `post_process_names` trong `monthly_report_items` kèm backfill Migration `0007`; xóa thông minh (`hard_deleted` vs `archived` `active = 0`, khôi phục qua `active = 1`); cập nhật nhãn `Strings.resx`.
* **Mockup UI đã duyệt & Cổng kiểm chứng:** Mockup HTML/CSS Light & Dark đã được chủ dự án duyệt; quy hoạch Plan `#28` + 8 Slice (`#29`–`#36`) trên GitHub Project `#1` (bao gồm phạm vi `#25`); vượt qua `verify.ps1`, `ui-smoke.ps1` và `PrintWork.InteractiveAudit.exe`.

## Ngoài phạm vi (Non-Goals)

* Đại tu giao diện `PrintWork.Deployer`, chuyển log terminal sang giao diện đồ họa của Deployer, tách chuỗi phiên bản `0.x.x` và kiểm thử `#26` (thuộc Giai đoạn 2).
* Thay thế thanh điều hướng ngang `45px` trên cùng bằng sidebar dọc.
* Thay đổi giao thức xác thực AD/Kerberos hoặc cơ chế đồng bộ Dual-NAS giữa `DS923+` (NAS văn phòng, SQLite + file gốc `SanXuat`) và `DS918+` (NAS xưởng, SMB `192.168.1.10`, đồng bộ một chiều qua Tailscale).
* Thêm trạng thái DB thứ 4 (`in_progress`) vào quy trình lệnh sản xuất (giữ đúng 3 trạng thái DB: `pending`, `done`, `cancelled`).
* Viết lại ứng dụng sang nền tảng web hoặc ngoài `.NET Framework 4.8` WPF + Rust `axum`.
* Quản lý danh sách `Lý do` như một bảng DB CRUD động (`ReasonCode` giữ là enum cố định trong mã nguồn).

## Câu hỏi mở (Open Questions)

Không còn câu hỏi mở ở Giai đoạn 1; toàn bộ quyết định kiến trúc và hợp đồng kỹ thuật đã được chốt sau vòng phản biện Goldfish.

--------------------------------------------------------------------------------

## Hành trình người dùng cốt lõi (Critical User Journeys - CUJs)

### CUJ 1: Tạo mới và chỉnh sửa lệnh sản xuất (kèm ngày/giờ giao dự kiến 12h AM/PM) qua Panel phải

* **Given**: Điều phối viên đang mở màn hình Văn phòng — Lệnh sản xuất ở chế độ Sáng hoặc Tối; bảng không còn dòng nhập nhanh.
* **When**: Người dùng bấm "+ Tạo nháp" trên thanh công cụ hoặc chọn một lệnh có sẵn trên bảng, nhập/sửa thông số và chọn ngày, giờ giao dự kiến theo đồng hồ 12 giờ (`hh:mm AM/PM`).
* **Then**: Panel phải `OrderInspectorView` (cố định từ `top: 89px` dưới thanh công cụ `44px` hoặc mở `Float` qua `Ctrl+B`/nút toggle) cho phép tạo mới hoặc sửa chi tiết; sau khi lưu, lệnh xuất hiện trên bảng và đồng bộ sang `DeliveryCalendarView`.

### CUJ 2: Chọn nhiều dòng kiểu Windows Explorer, sửa hàng loạt ở Panel phải và xuất Excel

* **Given**: Mọi bảng trong `PrintWork.Desktop` không còn cột checkbox.
* **When**: Người dùng chọn dòng bằng `Click`, `Ctrl+Click`, `Shift+Click`, `Ctrl+A`, phím điều hướng; sau đó sửa hàng loạt trong `OrderInspectorView` hoặc bấm Xuất Excel.
* **Then**: Chuột phải giữ nguyên vùng chọn; bấm `Esc` hoặc bấm vào vùng trống dưới bảng để bỏ chọn; sửa hàng loạt áp dụng qua footer của `OrderInspectorView`; Xuất Excel xuất đúng các dòng đang chọn (hoặc toàn bộ dòng đang lọc/sắp xếp nếu chưa chọn dòng nào, không bao gồm dòng `New Record`). **Từ Client v2 (thẻ `#223`, 2026-12-27):** Xuất Excel mở hộp chọn mẫu và cột; từ hai dòng đang chọn thì mặc định xuất các dòng đó, còn lại là toàn bộ dòng đang lọc, đổi được trong hộp (xem [webui](printwork-client-v2-webui.md)).

### CUJ 3: Lọc bảng lệnh bằng menu tiêu đề cột và nhận diện bằng Badge trạng thái

* **Given**: Bảng lệnh sản xuất có nhiều lệnh thuộc các trạng thái và vật liệu khác nhau.
* **When**: Người dùng bấm nút lọc ở tiêu đề cột và di chuyển/chọn dòng trên bảng.
* **Then**: `ColumnFilterPopup` kiểu Claude Code / Excel mở ngay dưới tiêu đề cột; trên bảng, mỗi dòng giữ nền trung tính với `StatusBadge` mềm không viền và highlight chọn dòng đạt tương phản `>= 4.5:1`.

### CUJ 4: Vận hành bảng Kanban 4 cột ở Xưởng in

* **Given**: Nhân viên in mở màn hình Xưởng (chỉ gồm `Kanban 4 cột` và `Lịch giao`).
* **When**: Nhân viên xem các thẻ 3 cụm (Header ngày giao + diện tích + Pin; Thi công in đậm; Khách hàng + biểu tượng `HasNote` khi có ghi chú), thu gọn cột `Đã hủy`, ghim và kéo-đổi thứ tự ưu tiên thẻ ghim trong cột `Sẵn sàng in`, nhóm theo `Máy in` / `Vật liệu in` / `Khách hàng`, đổi sắp xếp kèm nút đảo chiều Tăng/Giảm, hoặc kéo thẻ sang `Hoàn thành` / chọn nhiều thẻ để hoàn thành ở chân Panel phải.
* **Then**: Cột thu gọn thành dải dọc giữ nguyên tiêu đề và số đếm thẻ; ghim và nhóm thu gọn lưu vào `ui_prefs.json` cục bộ chạy được khi offline; nếu `DS918+` tạm mất kết nối hoặc tệp đã bị dọn dẹp theo chu kỳ, trạng thái đồng bộ chỉ cảnh báo nhẹ chứ không khóa cứng thao tác hoàn thành; kéo-thả sai quyền bị chặn kèm lý do rõ ràng.

### CUJ 5: Theo dõi đơn giao dự kiến trên góc nhìn Lịch (`DeliveryCalendarView`) ở cả Văn phòng và Xưởng

* **Given**: Có từ 10 đến 100 đơn có ngày giờ giao dự kiến trong cùng một ngày.
* **When**: Người dùng chuyển sang Lịch giao ở Văn phòng hoặc Xưởng ở chế độ mặc định `Tháng mật độ + Lịch ngày AM/PM` (hoặc `Tuần 7 cột`), chọn một ngày (lọc thêm theo Trạng thái / Máy in nếu cần) và bấm vào một đơn.
* **Then**: Lịch chỉ hiển thị các đơn có `expected_delivery_at != null` mà không vỡ hay cắt chữ ở mật độ 10–100 đơn/ngày; vùng Lịch không tạo mới hay kéo đổi ngày, nhưng bấm vào đơn mở `OrderInspectorView` bên phải theo đúng quyền vai trò trong [docs/domain.md](../domain.md).

### CUJ 6: Quản trị 3 bảng danh mục kiểu Access và bảo toàn dữ liệu quan hệ

* **Given**: Quản lý mở mục Danh mục (`Máy in`, `Vật liệu in`, `Gia công`) có sẵn dòng `New Record` ở bảng và không có nút "Thêm mới".
* **When**: Quản lý nhập trực tiếp một mục mới vào dòng `New Record`, dùng phím tắt Explorer chọn nhiều dòng (không dính `New Record`), đổi tên một vật liệu đã từng dùng, hoặc xóa một mục chưa dùng và một mục đã dùng (rồi khôi phục mục đã ẩn).
* **Then**: Mục mới được thêm trực tiếp từ bảng; đổi tên tự cập nhật ở các lệnh chưa chốt trong khi `monthly_report_items` giữ nguyên tên lịch sử và không báo lệch giả; mục chưa dùng bị xóa cứng (`hard_deleted`), còn mục đã dùng chuyển sang `active = 0` (`"Ngừng sử dụng"`) và có thể khôi phục (`active = 1`).

--------------------------------------------------------------------------------

## Kiến trúc kỹ thuật (Technical Plan)

### 2.1 Sơ đồ kiến trúc phân tầng và luồng dữ liệu

```mermaid
flowchart LR
    subgraph Server["printwork-server (Rust axum + SQLite WAL)"]
        M7["Migration 0007 (expected_delivery_at, post_process_names + backfill)"]
        API["REST + WebSocket/SSE (orders, catalogs, reports)"]
        M7 --> API
    end

    subgraph Core["PrintWork.Core (.NET 4.8 - Contracts, Services, ViewModels)"]
        DTO["ApiModels + Validation (UTC+7 received_date <= expected_delivery_at)"]
        PROJ["Projectors (DeliveryCalendar, WorkshopKanban)"]
        VM["ViewModels (OrderInspector, Office, Workshop, Reports, AdminCatalog)"]
        DTO --> PROJ --> VM
    end

    subgraph Desktop["PrintWork.Desktop (WPF - Claude Code 1:1 UI)"]
        THEME["Themes (Light/Dark 1:1, BaseStyles, GridSplitter Style)"]
        BEH["Shared Behaviors (ExplorerSelectionBehavior, ColumnFilterPopup, InlineConfirmBar)"]
        VIEW["Views (Orders, Calendar, Workshop Kanban, Reports, 3 Access Catalogs)"]
        THEME --> VIEW
        BEH --> VIEW
    end

    API <-->|HTTPS / WSS / Local Prefs| DTO
    VM <-->|Data Binding & Commands| VIEW
```

### 2.2 Hệ thống thiết kế 1:1 Claude Code Web pha Brand Cam & Navy trong WPF

* **Bảng token `x:Key` (`Light.xaml`, `Dark.xaml`, `BaseStyles.xaml` — mọi Brush `PresentationOptions:Freeze="True"`, WCAG `>= 4.5:1`):**

| Nhóm | `x:Key` | Light | Dark | Ghi chú sử dụng |
| :--- | :--- | :--- | :--- | :--- |
| Bề mặt | `PaperBgBrush` | `#F9F9F9` | `#0B0B0B` | Top Bar, nền ngoài |
| Bề mặt | `ReceiptSurfaceBrush` | `#FFFFFF` | `#191919` | Bảng dữ liệu, Panel phải, vùng làm việc chính |
| Bề mặt | `StubSurfaceBrush` | `#FAFAFA` | `#1F1F1F` | Sidebar/Calendar trái, tiêu đề cột Kanban |
| Bề mặt | `KanbanCardSurfaceBrush` | `#F3F3F2` | `#232322` | Thân thẻ Kanban |
| Bề mặt | `KanbanCardHeaderBrush` | `#E9E9E7` | `#2C2C2A` | Header thẻ Kanban (quá hạn: `#FADBD8` / `#4A1D1B`) |
| Bề mặt | `PopoverSurfaceBrush` | `#FFFFFF` | `#303030` | Popover, Dropdown, ContextMenu |
| Bề mặt | `SelectionRowBrush` | `#EBF3FC` | `#1D2F45` | Highlight dòng chọn & badge Gia công (`#1B365D` / `#93C5FD`) |
| Chữ | `InkPrimaryBrush` | `#141413` | `#F2F2F0` | Tiêu đề, chữ chính |
| Chữ | `InkSecondaryBrush` | `#4D4D4A` | `#B8B8B3` | Nhãn phụ, mô tả |
| Chữ | `InkMutedBrush` | `#666662` | `#9A9A94` | Tên khách trên thẻ Kanban, chú giải |
| Nhấn | `BrandNavyBrush` / `BrandOrangeBrush` | `#1B365D` / `#C24E0E` | `#2D5A9E` / `#F0803C` | CTA chính (Navy); chữ `Work` & viền `Hôm nay` (Cam) |
| Trạng thái | `StatusReadyBgBrush` / `StatusReadyInkBrush` | `#E7F1FC` / `#1456A3` | `#1D3552` / `#8CC2FF` | Badge `Sẵn sàng in` |
| Trạng thái | `StatusSyncBgBrush` / `StatusSyncInkBrush` | `#FAEDE4` / `#9E3E08` | `#3D2415` / `#F5A673` | Badge `Chờ đồng bộ DS918+` |
| Trạng thái | `StatusDoneBgBrush` / `StatusDoneInkBrush` | `#E6F4ED` / `#115738` | `#163829` / `#6EE7B7` | Badge `Hoàn thành` |
| Trạng thái | `StatusCancelBgBrush` / `StatusCancelInkBrush` | `#FCEAE8` / `#9E1F16` | `#441B19` / `#FCA5A5` | Badge `Đã hủy` |
| Trạng thái | `StatusDraftBgBrush` / `StatusDraftInkBrush` | `#EFEFED` / `#4D4D4A` | `#2A2A28` / `#B8B8B3` | Badge `Nháp` |
| Nhiệt Lịch | `HeatLevel1Brush` .. `HeatLevel5Brush` | `#EEF4FB`, `#FDF3DC`, `#FBE6D6`, `#FADBD8`, `#F5B7B1` | `#1B2A3D`, `#362B14`, `#422514`, `#4A1D1B`, `#5C1F1D` | 5 cấp độ cận kề × `m²` chưa hoàn thành (chữ `InkPrimaryBrush`) |

* **Logo chữ thuần túy (`PrintWork` wordmark):** `FontWeight="Bold"`, không logo mark; trên nền sáng chia 2 màu Navy (`#1B365D`) + Cam (`#C24E0E`); trên nền tối dùng chữ trắng `#FFFFFF`.
* **Badge, Nút 3 chế độ & Bảng trung tính:**
  * `StatusBadge`: Pill không viền (`Height="20"`, `CornerRadius="10"`, chấm `6px`, `IsHitTestVisible="False"`).
  * Nút nghiệp vụ cao `30px` (`28px` trên thẻ Kanban), `CornerRadius="6"`: nhóm `Icon + Text` (`+ Tạo nháp`, `Xuất Excel`, `Phát hành`, `Hoàn thành`, `Hủy lệnh`, `Lưu`, `Mở tệp`, `Chốt tháng`) và `Text only` (`Hôm nay`, `Giao thợ in`, `Sửa loạt`, `Trạng thái`) dùng `MinWidth` + `DataTrigger` chuyển sang `Icon only` khi thanh công cụ hẹp (không khóa cứng pixel `Width` gây cắt chữ ở High-DPI `125%`/`150%`; không đặt nút `Bỏ chọn`).
  * `DataGridRow` và Lịch giữ nền trung tính `ReceiptSurfaceBrush`, hover nhẹ và chọn dòng bằng `SelectionRowBrush` (bỏ vạch dọc `3px` bên trái).
* **Popover, Ô tìm kiếm, `GridSplitter`, Float `top: 89px` & `InlineConfirmBar`:**
  * `ColumnFilterPopup`, `ContextMenu`, `ComboBox`: `CornerRadius="14"`, `Padding="6"`, `MinWidth="128"`, mục cao `30px` (`CornerRadius="8"`), đóng bằng `Esc`/click ngoài. Popover Chọn cột dùng danh sách trung tính kèm ghim đóng băng, mũi tên lên/xuống và `Đặt lại mặc định`.
  * Ô tìm kiếm cao `30px`, bo `6px`, focus `#257DE0`, nút `X` xóa lọc, `TextTrimming="CharacterEllipsis"`.
  * **`GridSplitter` trong `BaseStyles.xaml`:** Dùng lại `GridSplitter` sẵn có (`SplitterLine`), thêm `Trigger` + `Storyboard` (`BeginTime="0:0:0.1"`) tô `#257DE0` dày `2px` khi rê chuột hoặc kéo — không tạo control C# riêng (`ClaudeResizeHandle.cs`).
  * **Chế độ `Float` thống nhất (`top: 89px` trên cả Văn phòng và Xưởng):** Cả `OrderInspectorView` (mép phải) và `DropzoneExplorerView` (mép trái) khi chuyển sang `Float` (`inspector_dock_mode` / `dropzone_dock_mode` trong `ui_prefs.json`) đều nổi ngay dưới thanh công cụ `44px` (`top: 89px` xuống đáy, `Panel.ZIndex="50"`), **chỉ kích hoạt khi bấm nút toggle trên thanh công cụ `44px` hoặc phím tắt (`Ctrl+B` / `Ctrl+D`)** và **đóng bằng `Esc`, bấm lại nút toggle hoặc click ra vùng làm việc** (nếu không `IsDirty` / không mở `InlineConfirmBar`). Không dùng dải rê chuột `10px` ở cạnh phải hay bộ đếm `240ms` để tránh đụng `ScrollBar` và lỗi Win32 `Popup` của `ComboBox`.
  * **Thanh xác nhận tại chỗ (`InlineConfirmBar`):** Dùng cho thao tác không thể hoàn tác (`Hoàn thành` ở Xưởng, `Hủy lệnh`, `Mở lại`, `Xóa danh mục`), hỗ trợ `Enter` xác nhận / `Esc` hủy và ô nhập lý do `>= 5` ký tự khi cần; **bỏ cơ chế `suppressed_confirmations` ("Không nhắc lại")** để bảo toàn chốt chặn an toàn và đơn giản hóa `ui_prefs.json`.

### 2.3 Chọn nhiều dòng kiểu Explorer, `ColumnFilterPopup` & Xuất Excel theo ngữ cảnh

* **`ExplorerSelectionBehavior` (gắn cho mọi `DataGrid`):**
  * Dùng trực tiếp `SelectionMode="Extended"` sẵn có của WPF `DataGrid` (bỏ cột checkbox, không tạo `MarqueeSelectionAdorner.cs` hay `IPlaceholderRow.cs` vì `QuickAddRowPresenter` là `Panel` nằm ngoài `DataGrid.ItemsSource`).
  * Bổ sung hành vi còn thiếu: phím `Esc` bỏ chọn tất cả, bấm vào vùng trống dưới các dòng trong `DataGrid` để bỏ chọn tất cả, và chuột phải lên dòng đang chọn giữ nguyên tập chọn để mở `ContextMenu`.
* **`ColumnFilterPopup` + `TableFilterController`:** Giữ nguyên trên mọi cột của `Orders`, `Reports` và 3 bảng `Catalogs` (sắp xếp, lọc biểu thức, đếm giá trị, `Chọn tất cả`, `Xóa lọc`).
* **Xuất Excel theo ngữ cảnh:** `OfficeShellViewModel` và `AdminCrossStatsView` truyền trực tiếp tập dòng đang chọn (khi `SelectedItems.Count > 0`) hoặc toàn bộ tập đang lọc/sắp xếp (khi `SelectedItems.Count == 0`) vào lớp tĩnh `ClientXlsxExporter`, bổ sung cột `Giao dự kiến (12h)` (`dd/MM/yyyy hh:mm tt`, chuỗi rỗng khi `null`).

### 2.4 Mở rộng Backend, Migration SQLite `0007` và Toàn vẹn Danh mục

* **Migration `server/migrations/0007_expected_delivery_and_catalog_lifecycle.sql` & `server/src/db/mod.rs`:**
  * Cập nhật `LATEST_SCHEMA_VERSION = 7` và nhúng file SQL bằng `include_str!` trong `server/src/db/mod.rs`.
  * DDL:
    ```sql
    ALTER TABLE orders ADD COLUMN expected_delivery_at INTEGER NULL;
    CREATE INDEX idx_orders_expected_delivery
      ON orders (expected_delivery_at)
      WHERE expected_delivery_at IS NOT NULL;
    ALTER TABLE monthly_report_items ADD COLUMN post_process_names TEXT NOT NULL DEFAULT '';
    ```
  * **Backfill `0007`:** Cập nhật `post_process_names` cho các dòng `monthly_report_items` cũ bằng chuỗi ghép `", "` (sắp xếp theo tên) từ `order_post_processes` JOIN `post_processes` theo `order_id`.
* **Hợp đồng `expected_delivery_at` (Unix epoch seconds `i64`):**
  * API JSON dùng trường `expected_delivery_at: Option<i64>` (trong `PATCH` dùng `Option<Option<i64>>`: bỏ qua field = giữ nguyên, `null` = xóa hạn giao).
  * Client và Server quy đổi thống nhất theo múi giờ **`Asia/Ho_Chi_Minh` (`UTC+7`)**, hiển thị 12h `AM/PM`.
  * Bất biến: `vn_date(expected_delivery_at) >= received_date`. Nếu tạo/sửa `expected_delivery_at` nhỏ hơn `received_date`, hoặc sửa `received_date` lớn hơn `expected_delivery_at` hiện có (khi không đồng thời xóa/cập nhật `expected_delivery_at`), trả về `400 validation_failed`. Cảnh báo quá hạn chỉ áp dụng cho trạng thái DB `pending`.
* **Vá `validate_reason` (`server/src/domain.rs:476-506` & đồng bộ Wave 5 `/api/orders/batch/*`):**
  * Dùng chung `validate_reason` cho cả endpoint đơn lẻ và toàn bộ endpoint batch:
    1. Chặn mọi vai trò khác `Manager` gửi `ReasonCode::ManagerOverride` (trả `403 forbidden`).
    2. `ReasonCode::Custom` yêu cầu chuỗi sau khi `trim()` có ít nhất `5` ký tự chữ/số (`chars().filter(|c| c.is_alphanumeric()).count() >= 5`), tránh chuỗi dấu câu kiểu `"....."`.
    3. Khóa nhóm `ReasonCode` hợp lệ theo loại thao tác (`cancel`: lý do hủy + `Custom` + `ManagerOverride`; `reopen`/`edit_published`: lý do sửa/mở lại + `Custom` + `ManagerOverride`; `delete_draft` không yêu cầu `ManagerOverride`).
* **Quy tắc danh mục quan hệ (`printers`, `materials`, `post-processes`):**
  * Đổi tên cập nhật qua FK JOIN trên các lệnh chưa chốt; trong `server/src/db/reports.rs`, khi chốt báo cáo tháng đóng băng `post_process_names` (ghép `", "` đã sắp xếp) vào `monthly_report_items`. Kiểm tra lệch sau chốt (`drift check`) đối chiếu theo **ID bất biến** (`printer_id`, `material_id`, tập `post_process_id`, kích thước, số lượng) chứ không so tên hiển thị — tránh báo lệch giả khi đổi tên danh mục.
  * `DELETE /api/catalogs/{kind}/{id}` (`kind` thuộc `printers | materials | post-processes`, chỉ `Manager`, chạy trong `BEGIN IMMEDIATE`): kiểm tham chiếu tại `orders`, `printer_materials`, `order_post_processes` -> nếu chưa dùng thì xóa cứng và trả `200 OK {"action": "hard_deleted", "id": id}`; nếu đã dùng thì cập nhật `active = 0` và trả `200 OK {"action": "archived", "id": id}`; phát SSE `catalog.updated`.
  * Khôi phục mục đã ẩn qua `PATCH /api/catalogs/{kind}/{id}` với body `{"active": true}` (chỉ `Manager`), phát SSE `catalog.updated`.

### 2.5 Kiến trúc 5 màn hình vận hành & Ánh xạ trạng thái

* **Quy đổi 3 trạng thái DB -> 5 trạng thái UI (giải thích cho người mới):** Server giữ đúng 3 enum DB (`pending`, `done`, `cancelled`). Client suy diễn 5 trạng thái hiển thị từ trạng thái DB + cờ phát hành (`published_at`) + trạng thái đồng bộ file trên `DS918+`:
  * `Nháp (draft)`: DB `pending` và `published_at == null`.
  * `Chờ đồng bộ DS918+ (sync)`: DB `pending`, đã phát hành, đang ở màn Xưởng khi tệp chưa thấy trên SMB `DS918+` (hoặc DS923+ báo đang đồng bộ).
  * `Sẵn sàng in (ready)`: DB `pending`, đã phát hành và tệp sẵn sàng trên NAS tương ứng.
  * `Hoàn thành (done)`: DB `done`.
  * `Đã hủy (cancelled)`: DB `cancelled` (chỉ đọc, không mở lại).
* **Quy tắc chống trùng nút & Thanh công cụ toàn chiều ngang:** Thanh công cụ `44px` (`SubbarHost`) trải suốt `100%` chiều ngang dưới Top Bar `45px`; nút toggle Panel phải (`Ctrl+B`) cố định ở góc phải thanh công cụ `44px` (không lặp trong tiêu đề Panel phải). Trên Kanban `Sẵn sàng in`, thẻ giữ nút `Mở tệp` + `Hoàn thành` còn Panel phải ẩn 2 nút này cho đơn lẻ.
* **1. Văn phòng — `Lệnh sản xuất` (`OrdersWorkspaceView` + `DropzoneExplorerView` + `OrderInspectorView`):**
  * Gỡ `QuickAddRow`, bỏ cột checkbox và bỏ dòng Tổng; giữ `ColumnFilterPopup`, cột `V1/V2` và các thao tác cột Excel.
  * **Khay `Dropzone` (`XuatFile`):** Nút `Dropzone` (`136x30px`, hiện số tệp, nhận kéo thả trực tiếp từ Windows Explorer), hỗ trợ `Docked` hoặc `Float` sát mép trái từ `top: 89px` (`Ctrl+D` / bấm nút), gắn `ExplorerSelectionBehavior` + phím `Delete` hoặc nút Thùng rác để gỡ tệp khỏi khay staging.
  * **Thao tác hàng loạt nằm trong `OrderInspectorView`:** Khi chọn `>= 2` dòng, Panel phải tự chuyển sang chế độ `BatchEdit` (tóm tắt số lượng, tổng diện tích + lưới nút `Phát hành`, `Giao thợ in`, `Sửa loạt`, `Trạng thái / Xóa` + `InlineConfirmBar` ngay tại chân Panel phải) — **không đặt thanh Batch Bar dưới đáy bảng**.
  * **`OrderInspectorView` (tái sử dụng `DetailThumbnailPreview` `152px`):** Đồng bộ đơn vị `mm|cm|m` và `cm²|m²` từ 2 cụm pill trên Top Bar; bên dưới khối `Tệp in` và tiêu đề `Khách hàng + Diện tích`, các trường được gom thành **3 nhóm khớp thẻ Kanban**: (1) **Hạn giao** (`Giao dự kiến` 12h AM/PM tô đỏ khi quá hạn, `Ngày nhận`) -> (2) **Thi công in** (`Máy in <-> Vật liệu` lọc 2 chiều, `Rộng × Dài × SL` kiểm `min(w,h) <= max_width_mm`, chip `Gia công`) -> (3) **Tra cứu & Điều phối** (`Thợ in`, `Phụ trách` chỉ đọc, `Vùng mạng nguồn` chỉ Quản lý, `Ghi chú`), cuối cùng là `Lịch sử` thu gọn và chân panel. Ô `Khách hàng` nhận tối đa 200 ký tự, ô `Ghi chú` tối đa 2.000 ký tự như [giới hạn của server](../domain.md#sửa-lệnh-và-version).
* **2. Dùng chung — `Lịch giao` (`DeliveryCalendarView`):**
  * Thanh công cụ đặt `Hôm nay` bên trái và 2 nút `<` `>` ôm sát `Tháng MM/YYYY`; lưới tháng chỉ hiện số ngày + màu nền 5 cấp nhiệt (`Hôm nay` viền Cam, không thanh chú giải), kèm popover chọn Tháng/Năm.
  * **Công thức 5 mức nhiệt (`DeliveryCalendarProjector`):** Với mỗi ngày `d`, tính `pending_area_m2` của các đơn `pending` giao trong ngày `d` và trọng số cận kề `w(d)` (`quá hạn = 2.0`, `hôm nay = 1.5`, `ngày mai = 1.2`, `tương lai = 1.0`). Điểm `score = w(d) * pending_area_m2`: `0` -> mức 0 (không tô); `(0..10]` -> mức 1; `(10..30]` -> mức 2; `(30..60]` -> mức 3; `(60..120]` -> mức 4; `> 120` hoặc có đơn quá hạn chưa xong -> mức 5.
  * Nửa dưới cột trái là `Thống kê ngày` (tổng đơn, `m²` chưa in, tiến độ, bộ lọc Trạng thái & Máy in); tiêu đề Lịch ngày hiện **2 badge lọc độc lập** (bấm `×` tắt riêng); Lịch ngày ép `nowrap`; chế độ `Tuần 7 cột` bắt buộc dùng `ListBox` có `VirtualizingStackPanel.VirtualizationMode="Recycling"` độc lập cho từng cột ngày (không lồng trong `ScrollViewer` ngoài). Bấm đơn mở `OrderInspectorView` bên phải theo đúng phân quyền vai trò.
* **3. Xưởng in — `Kanban 4 cột` (`WorkshopKanbanView`):**
  * Bỏ hoàn toàn góc nhìn Bảng và bộ lọc trạng thái; 4 cột liền khít (`0px` gap, `MinWidth="240"`, `expandedCount >= 1`), `Lọc nhanh...`, menu `Nhóm` (`Không nhóm`, `Máy in`, `Vật liệu in`, `Khách hàng`) có thu gọn/mở rộng lưu `ui_prefs.json`, menu `Xếp theo` (`Cập nhật mới`, `Giao dự kiến`, `Diện tích`) kèm **nút đảo chiều (`Tăng dần` / `Giảm dần`)**.
  * **Thẻ Kanban 3 cụm tách bạch:**
    1. **Header thẻ (`KanbanCardHeaderBrush`, quá hạn đổi tint đỏ nhạt + chữ đỏ):** **Ngày giờ giao dự kiến** (`FontWeight="SemiBold"`) bên trái; **Diện tích** (`FontWeight="Bold"`, đồng bộ `m²`/`cm²` Top Bar) + nút **Ghim (`Pin`)** bên phải.
    2. **Cụm Thi công in:** **Máy in** (`SemiBold`), **Vật liệu in** (`SemiBold`), **Kích thước × SL** (`SemiBold`), **Gia công** (badge tông Navy dịu `Medium`), kèm biểu tượng nhỏ `HasNote` chỉ hiện khi trường Ghi chú khác rỗng.
    3. **Cụm Tra cứu:** Chỉ **Tên khách hàng** (`Regular`, chữ `InkMutedBrush`) tách bằng khoảng trống — **không hiện nội dung Ghi chú và không hiện mã lệnh**.
  * **Quy tắc đồng bộ `DS918+` & Kéo-thả:**
    * Cột `Chờ đồng bộ DS918+` hiển thị badge cảnh báo nếu `LocalSmbProbe` chưa thấy tệp trên `\\192.168.1.10\SanXuat` (do đang đồng bộ hoặc tệp đã bị dọn dẹp theo chu kỳ), nhưng **vẫn cho phép thợ in kéo sang `Hoàn thành` kèm xác nhận `InlineConfirmBar` ("Tệp chưa thấy trên DS918+ — vẫn xác nhận hoàn thành?")** thay vì khóa chết đơn.
    * Ghim và kéo đổi thứ tự ưu tiên các thẻ đã ghim trong cùng cột lưu theo thứ tự mảng `kanban_pinned_order_ids` trong `ui_prefs.json`.
    * Khi chọn `>= 2` thẻ ở cột `Sẵn sàng in` (hoặc kéo nhiều thẻ sang `Hoàn thành`), `InlineConfirmBar` xác nhận tại chân `OrderInspectorView` (mọi trường nội dung đơn trong `OrderInspectorView` vẫn **chỉ đọc**, không có ô sửa, không thay tệp, không hủy/mở lại).
* **4. Văn phòng — `Báo cáo & Chốt tháng` (`ReportsWorkspaceView`):**
  * Giữ nguyên nghiệp vụ chốt tháng `Rev N`, cảnh báo lệch sau chốt (đối chiếu theo ID bất biến), 4 thẻ KPI, biểu đồ `OxyPlot`, bảng `monthly_reports` và `monthly_report_items` (đủ `ColumnFilterPopup`, bỏ dòng Tổng), xuất `XLSX`/`CSV UTF-8 BOM`; áp dụng style Claude Code 1:1 và `InlineConfirmBar` khi chốt tháng.
* **5. Quản trị — `Danh mục & Hệ thống` (`AdminWorkspaceView`):**
  * Giữ 3 bảng danh mục kiểu Access (`Máy in`, `Vật liệu in`, `Gia công`) với dòng `New Record`, `ExplorerSelectionBehavior`, `ColumnFilterPopup`, xóa/khôi phục thông minh và `InlineConfirmBar` neo tại chân bảng; đồng bộ style Claude Code cho `AdminCrossStatsView` và `AdminSystemSessionsView`.

### 2.6 Bảng bảo toàn hợp đồng 1:1 (`Contract & Feature Preservation Matrix`)

| Phân hệ / Hợp đồng hiện có | Nguồn kiểm chứng | Trạng thái trong Giai đoạn 1 |
| :--- | :--- | :--- |
| 3 vai trò theo AD SID (`manager`, `coordinator`, `operator`) & ẩn `network_zone` | `docs/domain.md`, `routes/mod.rs` | Giữ nguyên hợp đồng server; tách rõ quyền trên UI |
| Dropzone `XuatFile` + kéo thả/chọn nhiều tệp + `FICLONE` + `Tạo nháp` | `docs/domain.md`, `OrdersWorkspaceView.xaml` | Giữ nguyên nghiệp vụ qua khay `Dropzone` (Docked/Float) |
| 9 API thao tác hàng loạt Wave 5 (`/api/orders/batch/*`) | `server/src/routes/mod.rs:260-295` | Giữ nguyên qua chế độ `BatchEdit` trong `OrderInspectorView` |
| Kích thước `width_mm × height_mm × dim_unit × quantity -> area_mm2` & kiểm `max_width_mm` | `docs/domain.md`, `0001_initial_schema.sql` | Giữ nguyên trong `OrderInspectorView` |
| Ma trận tương thích máy-vật liệu 2 chiều & đa chọn `post_processes` | `docs/domain.md`, `OrdersWorkspaceView.xaml` | Giữ nguyên nghiệp vụ |
| `Nháp (v0)` -> `Phát hành` -> `Sẵn sàng/Hoàn thành/Đã hủy`, `replace-file`, `change-printer` | `server/src/routes/mod.rs:296-317` | Giữ nguyên (`Đã hủy` giữ chỉ đọc không mở lại) |
| Quan sát `DS923+`/`DS918+` & `LocalSmbProbe`, Wave 7 3 vùng mạng, hàng đợi offline xưởng, `UpdateGateWindow` `RSA-SHA256` | `WorkshopShellWindow.xaml`, `routes/mod.rs` | Giữ nguyên (`LocalSmbProbe` đóng vai trò cảnh báo trên Kanban) |
| `ReportsWorkspaceView` (`Chốt tháng Rev`, cảnh báo lệch, `OxyPlot`, xuất Excel) | `ReportsWorkspaceView.xaml`, `routes/mod.rs:318-327` | Giữ nguyên nghiệp vụ, đồng bộ style Claude Code + lọc Excel |
| `AdminCrossStatsView`, `AdminSystemSessionsView` (chỉ Quản lý), `SettingsDialog`, `HelpWindow` | `AdminWorkspaceView.xaml`, `routes/mod.rs:340-357` | Giữ nguyên nghiệp vụ, đồng bộ style Claude Code |
| Đóng sổ & Lưu trữ ZIP (`archive.sqlite` + xóa DB chính + trình xem chỉ đọc) | `docs/domain.md:81-87` (chưa có API) | Tách sang đợt thiết kế riêng ngay sau Giai đoạn 1 (để tránh rủi ro xóa dữ liệu khi đang đại tu UI) |

### 2.7 Quy hoạch Mega-Backlog (GitHub Plan `#28`) & Ma trận phân công `/swarm`

* **Cấu trúc GitHub Project `#1` (Plan cha `#28` + 8 Slice dọc `#29`–`#36`):**
  * **S1 (`#29`, triển khai trước độc lập):** Server Migration `0007` (`expected_delivery_at`, `post_process_names` + backfill) + `server/src/db/mod.rs` + `reports.rs` + xóa/khôi phục danh mục + vá `validate_reason` + cập nhật [docs/domain.md](../domain.md).
  * **S2 (`#30`):** Hệ thống thiết kế Claude Code 1:1 (`Light.xaml`, `Dark.xaml`, `BaseStyles.xaml` với `GridSplitter` trigger, `InlineConfirmBar`, `LocalConfigStore` `ui_prefs.json`, `ThemePolicyTests`).
  * **S3 (`#31`):** `ExplorerSelectionBehavior` + `ColumnFilterPopup` + `TableFilterController` + xuất Excel theo ngữ cảnh (`OfficeShellViewModel`, `AdminCrossStatsView`, `ClientXlsxExporter`).
  * **S4 (`#32`):** Văn phòng (`OrdersWorkspaceView`, `DropzoneExplorerView`, `OrderInspectorView` 3 cụm & `BatchEdit`, `TwelveHourDateTimePicker`, `ReportsWorkspaceView`).
  * **S5 (`#33`):** Lịch giao dùng chung (`DeliveryCalendarProjector`, `DeliveryCalendarViewModel`, `DeliveryCalendarView` Tháng/Ngày/Tuần 7 cột).
  * **S6 (`#34`):** Xưởng in (`WorkshopKanbanProjector`, `WorkshopShellViewModel`, `WorkshopShellWindow` Kanban 4 cột + thẻ 3 cụm + ghim/reorder + cảnh báo `DS918+` + chỉ đọc).
  * **S7 (`#35`):** 3 bảng danh mục kiểu Access (`AdminWorkspaceView` ở `Views/Tabs/`, `AdminPrintersView`, `SimpleCatalogView`, `AdminCrossStatsView`, `AdminSystemSessionsView`) + `Strings.resx`.
  * **S8 (`#36`):** Kiểm thử tổng hợp (`OrderViewModelTests`, `DeliveryCalendarProjectorTests`, `WorkshopKanbanProjectorTests`), UI Smoke Light/Dark, `PrintWork.InteractiveAudit` + hợp nhất phạm vi `#25`. *(Issue `#26` QA Deployer P5 giữ nguyên sang Giai đoạn 2).*
* **Ma trận phân công `/swarm`:** Coordinator thực thi/merge `S1` trước (độc lập rủi ro bảo mật/DB), tiếp theo `S2`–`S3`; Authors (`workspace:"share"`) chạy song song `S4`–`S7` theo vùng file tách biệt; Verifier chạy `verify.ps1`, `ui-smoke.ps1`, `PrintWork.InteractiveAudit.exe` và đối soát PNG Light/Dark; Monitor (`swarm_monitor`) giám sát tiến độ.

--------------------------------------------------------------------------------

## Phương án đã cân nhắc (Alternatives Considered)

1. **Thay Top Bar ngang `45px` bằng Sidebar dọc:** Bị loại vì chiếm `180–220px` chiều ngang trên màn hình `1280x1024` / `1366x768`, làm hẹp bảng lệnh, Kanban 4 cột và Panel chi tiết.
2. **Giữ góc nhìn Bảng và bộ lọc trạng thái trên Xưởng (`WorkshopShellWindow`):** Bị loại vì làm thợ in mất góc nhìn theo cột công việc; Xưởng chỉ giữ `Kanban 4 cột` và `Lịch giao`.
3. **Thêm trạng thái DB thứ 4 (`in_progress`) hoặc chỉ làm Kanban 3 cột:** Bị loại vì phá hợp đồng 3 enum DB và hàng đợi offline; giữ 3 trạng thái DB và suy diễn cột `Chờ đồng bộ DS918+` từ trạng thái đồng bộ tệp.
4. **Giữ cột Checkbox chọn nhiều dòng hoặc tự viết `MarqueeSelectionAdorner`:** Bị loại vì cột checkbox tốn `36px`, còn tự viết rubber-band `Adorner` trên `VirtualizingStackPanel` Recycling dễ lỗi khi cuộn; dùng `ExplorerSelectionBehavior` trên nền `SelectionMode="Extended"` sẵn có của WPF.
5. **Tô màu nền dòng bảng theo trạng thái và gắn vạch chọn dọc `3px` bên trái:** Bị loại vì đã có `StatusBadge` mềm, tô cả dòng làm giảm độ rõ của highlight chọn dòng.
6. **Giữ `QuickAddRow` trên bảng lệnh Văn phòng hoặc bỏ `New Record` trên bảng Danh mục:** Bị loại vì Lệnh sản xuất có quá nhiều trường (chuyển sang `OrderInspectorView` bên phải, không gắn Dòng Tổng), trong khi 3 bảng Danh mục chỉ có vài cột nên giữ `New Record` kiểu Access trực tiếp trên bảng.
7. **Lưu ghim thẻ Kanban lên Server/SQLite thay vì `ui_prefs.json` cục bộ:** Bị loại trong Giai đoạn 1 vì phát sinh bảng DB/API đồng bộ và xung đột khi máy xưởng offline; lưu cục bộ trong `ui_prefs.json` để phản hồi tức thì kể cả khi mất mạng.
8. **Lịch giao chỉ có 1 chế độ (chỉ Tháng hoặc chỉ Tuần), hoặc hiện chữ chi tiết + thanh chú giải trên ô tháng:** Bị loại vì Tuần 7 cột chật ở mật độ 100 đơn/ngày và ô tháng bị tràn chữ; dùng lưới tháng tối giản + `Thống kê ngày` + `Lịch ngày` mặc định, kèm nút chuyển `Tuần 7 cột`.
9. **Dùng hộp thoại modal (`MessageBox`/`Window`) cho mọi xác nhận:** Bị loại vì ngắt mạch thao tác bàn phím; dùng `InlineConfirmBar` tại chỗ hỗ trợ `Enter`/`Esc` (giữ xác nhận đầy đủ, không ẩn cảnh báo).
10. **Gộp luôn `Đóng sổ ZIP` vào Giai đoạn 1:** Bị loại vì chạm trực tiếp thao tác xóa bản ghi lịch sử khỏi SQLite chính và đòi hỏi bộ API `/api/archives/*` mới; tách sang đợt thiết kế riêng sau Giai đoạn 1.

--------------------------------------------------------------------------------

## Rủi ro & Giảm thiểu (Risks & Mitigations)

* **Tệp in bị dọn dẹp theo chu kỳ hoặc SMB `DS918+` tạm gián đoạn:** Nếu khóa cứng kéo-thả cột `Chờ đồng bộ DS918+`, thợ in không thể hoàn thành lệnh. *Giảm thiểu:* `LocalSmbProbe` chỉ đóng vai trò cảnh báo nhẹ; kéo sang `Hoàn thành` vẫn thực hiện được sau xác nhận `InlineConfirmBar`.
* **Đổi tên danh mục gây cảnh báo lệch giả trên báo cáo tháng đã chốt:** So sánh tên hiển thị giữa `orders` (FK JOIN) và `monthly_report_items` sẽ báo sai lệch mỗi khi sửa tên máy/vật liệu. *Giảm thiểu:* Đối chiếu sai lệch sau chốt bằng ID bất biến và backfill `post_process_names` ở Migration `0007`.
* **Hỏng hoặc thiếu tệp `ui_prefs.json` trên máy trạm Portable:** *Giảm thiểu:* `LocalConfigStore` đọc/ghi an toàn kiểu atomic temp-replace và tự rơi về mặc định (`docked`, `mm`, `m²`, không ghim) nếu JSON lỗi, không làm sập ứng dụng.
* **Suy giảm hiệu năng Lịch `Tuần 7 cột` ở mật độ 100 đơn/ngày:** *Giảm thiểu:* Cấm đặt lưới Tuần trong `ScrollViewer` ngoài; mỗi cột ngày dùng `ListBox` ảo hóa độc lập với `VirtualizingStackPanel.VirtualizationMode="Recycling"`.
* **Cắt chữ ở High-DPI `125%`/`150%` trên Windows 10/11 hoặc Windows 7 ClearType:** *Giảm thiểu:* Nút thích ứng dùng `MinWidth` thay vì khóa `Width` cứng và bắt buộc chạy `PrintWork.InteractiveAudit.exe` ở cả `125%`/`150%` DPI.

--------------------------------------------------------------------------------

## Yêu cầu phi chức năng (Non-Functional Requirements)

* **Bảo mật & Phân quyền:** Mọi quyền sửa/hủy/xóa/chốt báo cáo tiếp tục cưỡng chế ở server theo `RoleCode` từ `role-mapping.json` (`SID`). `validate_reason` chặn giả mạo `ManagerOverride` trên cả API đơn lẻ lẫn batch. Màn hình Xưởng khóa chỉ đọc các trường nội dung đơn; `last_network_zone` chỉ hiển thị cho `Quản lý sản xuất`. Không ghi log hoặc lộ bí mật/credential.
* **Hiệu năng & Tương thích Client (Win 11/10/7 x64):** Mọi `DataGrid`, `Lịch ngày` và từng cột `Tuần 7 cột` bật `VirtualizingStackPanel.VirtualizationMode="Recycling"` cho mật độ 10–100 đơn/ngày; toàn bộ Brush đóng băng `PresentationOptions:Freeze="True"`; hỗ trợ High-DPI `125%`/`150%` trên Win 10/11 và chạy gói Portable `.zip` trên Win 7 SP1 không cần cài đặt; mọi cặp màu chữ/nền đạt WCAG 2.2 AA (`>= 4.5:1`).
* **Triển khai & Khả năng hoàn tác (Rollback):** Migration `0007` chỉ bổ sung cột `NULL`/`DEFAULT` và partial index tương thích ngược với dữ liệu cũ; gói client phát hành dạng Portable `.zip` ký `RSA-SHA256`; dữ liệu `monthly_report_items` cũ giữ nguyên khi cập nhật/ẩn danh mục.

--------------------------------------------------------------------------------

## Hướng cải tiến tương lai (Future Improvements)

* **Giai đoạn 2 — Đại tu `PrintWork.Deployer` & Phiên bản `0.x.x`:** Thay thế vùng xuất log terminal thô bằng giao diện đồ họa trực quan, tách chuỗi phiên bản độc lập `0.x.x` cho chế độ dev/QA và xử lý `#26` (`QA Deployer P5`).
* **Đợt thiết kế riêng — Đóng sổ & Đóng gói dữ liệu tháng (`ZIP`):** Bổ sung API `/api/archives/*` trên `printwork-server`, đóng gói `archive.sqlite` + `manifest.json` + kiểm khớp `SHA-256` & row count tại `Setup/PrintWork/backup/archive/` trước khi xóa khỏi DB chính, kèm trình xem chỉ đọc.
* **Kiểm soát chống gian lận nâng cao (từ rà soát `server/src/`):**
  1. Chặn bỏ qua quy trình tạo/phát hành trước khi hoàn thành (`Draft -> Publish -> Complete`).
  2. Chặn `reopen -> patch -> complete` đẩy `done_at` sang tháng khác trước khi chốt báo cáo tháng.
  3. Siết quyền `finalize_monthly_report` chỉ cho `Quản lý sản xuất`.
  4. Kiểm tra `performer_username` tồn tại trong AD/danh mục và ghi nhận `network_zone` khi chuyển thẳng `already_done` (tạo đơn đã hoàn thành sẵn).

--------------------------------------------------------------------------------

## Kế hoạch triển khai chi tiết (Detailed Implementation Plan)

### Danh sách tệp tạo mới, chỉnh sửa và gỡ bỏ (theo Slice S1–S8)

#### Slice S1 — Backend Migration `0007`, `expected_delivery_at`, Vá `validate_reason` & Danh mục quan hệ
1. **`server/migrations/0007_expected_delivery_and_catalog_lifecycle.sql`** (Tạo mới) & **`server/src/db/mod.rs`** (Chỉnh sửa)
   * **Phạm vi:** SQLite migration & đăng ký schema version `7`.
   * **Thay đổi:** Tăng `LATEST_SCHEMA_VERSION` lên `7` và nhúng file `0007` bằng `include_str!`; thêm `orders.expected_delivery_at INTEGER NULL`, `CREATE INDEX idx_orders_expected_delivery ON orders (expected_delivery_at) WHERE expected_delivery_at IS NOT NULL`, thêm `monthly_report_items.post_process_names TEXT NOT NULL DEFAULT ''` và chạy SQL backfill từ `order_post_processes` JOIN `post_processes` (ghép `", "` đã sắp xếp).
2. **`server/src/domain.rs`** (Chỉnh sửa)
   * **Phạm vi:** Domain validation & state rules (`lines 476-506`).
   * **Thay đổi:** Vá `validate_reason` chặn vai trò khác `Manager` gửi `ReasonCode::ManagerOverride` (`403`), yêu cầu `ReasonCode::Custom` có `>= 5` ký tự chữ/số sau `trim()`, khóa nhóm `ReasonCode` theo từng loại thao tác; bổ sung hàm kiểm bất biến `vn_date(expected_delivery_at) >= received_date` theo `UTC+7`.
3. **`server/src/db/orders.rs`, `server/src/db/reports.rs` & `server/src/routes/orders.rs`** (Chỉnh sửa)
   * **Phạm vi:** SQLite queries, snapshot báo cáo tháng & Axum handlers.
   * **Thay đổi:** Đọc/ghi `expected_delivery_at: Option<i64>` (`Option<Option<i64>>` trong `PATCH` cho phép xóa về `null`), kiểm tra `received_date <= vn_date(expected_delivery_at)` khi sửa `received_date` hoặc `expected_delivery_at`, giữ cảnh báo quá hạn chỉ cho `pending`; dùng chung `validate_reason` cho cả route đơn lẻ và Wave 5 batch; trong `server/src/db/reports.rs`, đóng băng `post_process_names` khi chốt báo cáo tháng và kiểm tra lệch sau chốt theo ID bất biến.
4. **`server/src/db/catalogs.rs`, `server/src/routes/catalogs.rs` & `server/src/routes/mod.rs`** (Chỉnh sửa)
   * **Phạm vi:** Catalog lifecycle API (`printers`, `materials`, `post-processes`).
   * **Thay đổi:** Bổ sung `DELETE /api/catalogs/{kind}/{id}` (chỉ `Manager`, `BEGIN IMMEDIATE`): kiểm tham chiếu tại `orders`, `printer_materials`, `order_post_processes` -> trả `200 OK {"action":"hard_deleted","id":...}` hoặc cập nhật `active = 0` trả `200 OK {"action":"archived","id":...}`; hỗ trợ khôi phục qua `PATCH /api/catalogs/{kind}/{id}` (`{"active":true}`); phát SSE `catalog.updated`.
5. **`server/tests/integration_api.rs`** (Chỉnh sửa)
   * **Phạm vi:** Integration tests Rust.
   * **Thay đổi:** Test `expected_delivery_at` (`>= received_date`, `422` khi nhỏ hơn hoặc khi sửa `received_date` vượt hạn, `PATCH null` xóa hạn), `validate_reason` trên route đơn và batch (chặn giả `ManagerOverride`, chặn `"....."`), snapshot `post_process_names` + backfill + không báo lệch giả khi đổi tên danh mục, và `DELETE`/`PATCH active:true` danh mục.
6. **`docs/domain.md`** (Chỉnh sửa)
   * **Phạm vi:** Living specification.
   * **Thay đổi:** Tài liệu hóa `expected_delivery_at` (12h AM/PM, UTC+7), xóa/khôi phục danh mục thông minh và snapshot `post_process_names`.

#### Slice S2 — Hệ thống thiết kế Claude Code 1:1 & Nền tảng tương tác WPF
7. **`client/src/PrintWork.Desktop/Themes/Light.xaml` & `Dark.xaml`** (Chỉnh sửa)
   * **Phạm vi:** WPF ResourceDictionary tokens.
   * **Thay đổi:** Định nghĩa đầy đủ bảng `x:Key` ở Mục 2.2 (bề mặt Claude Code 1:1, chữ WCAG `>= 4.5:1`, 5 `StatusBadge`, 5 `HeatLevel1Brush..5`, Cam/Navy PrintWork, Scrollbar brushes) và đóng băng bằng `PresentationOptions:Freeze="True"`.
8. **`client/src/PrintWork.Desktop/Themes/BaseStyles.xaml`** (Chỉnh sửa)
   * **Phạm vi:** WPF ControlTemplates & Styles dùng chung.
   * **Thay đổi:** Định nghĩa `StatusBadgeStyle`, nút thích ứng 3 chế độ dùng `MinWidth` + `DataTrigger` thu gọn về `Icon only`, nút chrome `28x28px`, `ClaudePopoverStyle` (`CornerRadius="14"`), `ClaudeSearchTextBoxStyle` (`TextTrimming="CharacterEllipsis"`), restyle `GridSplitter` có sẵn (`Trigger`/`Storyboard` trễ `100ms` `#257DE0` dày `2px`), `ScrollBar`/`ScrollViewer`, `DataGridRow` trung tính.
9. **`client/src/PrintWork.Desktop/Controls/InlineConfirmBar.xaml` & `.xaml.cs`** (Tạo mới)
   * **Phạm vi:** UserControl xác nhận tại chỗ.
   * **Thay đổi:** Thanh xác nhận inline (`Enter` xác nhận, `Esc` hủy) và ô nhập lý do `>= 5` ký tự chữ/số khi bắt buộc (không có checkbox "Không nhắc lại").
10. **`client/src/PrintWork.Core/Services/LocalConfigStore.cs`** (Chỉnh sửa)
    * **Phạm vi:** `ui_prefs.json` persistence (atomic write + fallback mặc định khi JSON lỗi).
    * **Thay đổi:** Lưu `inspector_dock_mode` (`"docked" | "float"`), `dropzone_dock_mode` (`"docked" | "float"`), `display_dim_unit` (`"mm" | "cm" | "m"`), `display_area_unit` (`"m2" | "cm2"`), `kanban_pinned_order_ids` (mảng có thứ tự), `kanban_collapsed_columns`, `kanban_collapsed_groups`, `kanban_group_by`, `kanban_sort_by`, `kanban_sort_direction` (`"asc" | "desc"`).
11. **`client/tests/PrintWork.Core.Tests/ThemePolicyTests.cs`** (Chỉnh sửa)
    * **Phạm vi:** Unit tests XAML & tương phản.
    * **Thay đổi:** Kiểm WCAG `>= 4.5:1` mọi cặp chữ/nền Light & Dark (bao gồm `HeatLevel1..5`, `StatusBadge`, `KanbanCardHeaderBrush`) và kiểm tra mọi Brush đều `IsFrozen`.

#### Slice S3 — Chọn kiểu Explorer, `ColumnFilterPopup` & Xuất Excel theo ngữ cảnh
12. **`client/src/PrintWork.Desktop/Controls/ExplorerSelectionBehavior.cs`** (Tạo mới)
    * **Phạm vi:** Attached behavior dùng chung cho mọi `DataGrid` trên nền `SelectionMode="Extended"`.
    * **Thay đổi:** Bổ sung `Esc` bỏ chọn, bấm vùng trống dưới dòng bảng bỏ chọn, và chuột phải giữ nguyên tập đang chọn để mở `ContextMenu`.
13. **`client/src/PrintWork.Desktop/Controls/ColumnFilterPopup.xaml`, `.xaml.cs` & `Controls/TableFilterController.cs`** (Chỉnh sửa)
    * **Phạm vi:** Bộ lọc cột Excel/Access dùng chung.
    * **Thay đổi:** Neo `ColumnFilterPopup` động theo `PlacementTarget`, áp dụng style `CornerRadius="14"`.
14. **`client/src/PrintWork.Desktop/Controls/QuickAddRowPresenter.cs`** (Chỉnh sửa)
    * **Phạm vi:** Giữ `New Record` chỉ cho 3 bảng Danh mục (nằm ngoài `DataGrid.ItemsSource`).
15. **`client/src/PrintWork.Core/ViewModels/OfficeShellViewModel.cs`, `Views/Admin/AdminCrossStatsView.xaml.cs` & `Services/ClientXlsxExporter.cs`** (Chỉnh sửa)
    * **Phạm vi:** Xuất Excel theo ngữ cảnh chọn/lọc.
    * **Thay đổi:** Truyền tập dòng đang chọn (hoặc đang lọc nếu chưa chọn dòng nào) vào `ClientXlsxExporter`, bổ sung cột `Giao dự kiến (12h)` (`dd/MM/yyyy hh:mm tt`, `""` khi `null`).
16. **`client/tests/PrintWork.Core.Tests/Wave7ColumnAndExportTests.cs` & `ClientXlsxExporterTests.cs`** (Chỉnh sửa)
    * **Phạm vi:** Unit tests chọn phạm vi xuất Excel và cột `Giao dự kiến (12h)`.

#### Slice S4 — Văn phòng: `Lệnh sản xuất`, `OrderInspectorView`, `Dropzone` & `Báo cáo tháng`
17. **`client/src/PrintWork.Core/Contracts/ApiModels.cs` & `Services/ApiClient.cs`** (Chỉnh sửa)
    * **Phạm vi:** Client API models & HTTP methods.
    * **Thay đổi:** Thêm `ExpectedDeliveryAt`, `DeleteCatalogItemAsync`, `RestoreCatalogItemAsync`, cập nhật `Create/Patch/Batch` DTOs.
18. **`client/src/PrintWork.Core/ViewModels/OrderDetailViewModel.cs` & `OfficeShellViewModel.cs`** (Chỉnh sửa)
    * **Phạm vi:** ViewModels Văn phòng & Inspector dùng chung.
    * **Thay đổi:** Hỗ trợ 3 chế độ (`Create`, `DetailEdit`, `BatchEdit`), chốt chặn `IsDirty` khi đổi dòng, kiểm `min(w, h) <= printer.MaxWidthMm`, kiểm `vn_date(expected_delivery_at) >= received_date` (UTC+7), lọc 2 chiều máy-vật liệu, giữ nguyên toàn bộ `Dropzone` & 9 lệnh Wave 5 Batch.
19. **`client/src/PrintWork.Desktop/Controls/OrderInspectorView.xaml`, `.xaml.cs`, `Controls/DetailThumbnailPreview.xaml.cs` & `Controls/TwelveHourDateTimePicker.xaml(.cs)`** (Tạo mới / Tái sử dụng)
    * **Phạm vi:** Panel chi tiết dùng chung (hỗ trợ `Docked` và `Float` `top: 89px`, đóng bằng `Esc`/click ngoài/nút toggle `Ctrl+B`).
    * **Thay đổi:** Tái sử dụng `DetailThumbnailPreview` (`152px`), gom 3 nhóm trường (`Hạn giao` -> `Thi công in` -> `Tra cứu & Điều phối`), `TwelveHourDateTimePicker` 12h `AM/PM` (`DependencyProperty SelectedEpochSeconds`), chế độ `BatchEdit` + `InlineConfirmBar` ngay trong chân Panel phải, khóa chỉ đọc các trường nội dung khi `operator` hoặc `cancelled`.
20. **`client/src/PrintWork.Desktop/Views/Tabs/OrdersWorkspaceView.xaml` & `.xaml.cs`** (Chỉnh sửa)
    * **Phạm vi:** Tab Lệnh sản xuất.
    * **Thay đổi:** Gỡ `QuickAddRow`, bỏ dòng Tổng và cột checkbox; thanh công cụ `44px` toàn chiều ngang (`SubbarHost`); gắn `ExplorerSelectionBehavior`, `ColumnFilterPopup`, Popover Chọn cột, `GridSplitter` nối `OrderInspectorView`, khay `DropzoneExplorerView` (`Docked` + `Float` `top: 89px` qua `Ctrl+D`/nút `Dropzone` `136x30px` nhận kéo thả tệp trực tiếp). Không còn Batch Bar dưới bảng.
21. **`client/src/PrintWork.Desktop/Views/Tabs/ReportsWorkspaceView.xaml` & `.xaml.cs`** (Chỉnh sửa)
    * **Phạm vi:** Tab Báo cáo & Chốt tháng.
    * **Thay đổi:** Giữ toàn bộ nghiệp vụ chốt `Rev`, cảnh báo lệch, `OxyPlot`, xuất Excel; áp dụng style Claude Code 1:1, toolbar `44px`, `ColumnFilterPopup` (bỏ dòng Tổng) và `InlineConfirmBar` khi chốt tháng.
22. **`client/src/PrintWork.Desktop/Views/OfficeShellWindow.xaml`, `.xaml.cs` & `Controls/DropzoneExplorerView.xaml(.cs)`** (Chỉnh sửa)
    * **Phạm vi:** Shell Văn phòng & Khay Dropzone.
    * **Thay đổi:** Top Bar `45px` (Logo chữ `PrintWork`, tab điều hướng, `Ctrl+K`, 2 cụm pill đơn vị `mm|cm|m` & `cm²|m²`, chuyển vai trò, Sáng/Tối — không đặt toggle Panel phải trên Top Bar); gắn `ExplorerSelectionBehavior` + phím `Delete` gỡ mục khỏi khay Dropzone.

#### Slice S5 — Lịch giao dùng chung (`DeliveryCalendarView`)
23. **`client/src/PrintWork.Core/Services/DeliveryCalendarProjector.cs` & `ViewModels/DeliveryCalendarViewModel.cs`** (Tạo mới)
    * **Phạm vi:** Projector & ViewModel Lịch giao.
    * **Thay đổi:** Lọc `expected_delivery_at != null` theo `UTC+7`; tính ma trận tháng chuẩn thứ trong tuần và công thức 5 mức nhiệt (Mục 2.5.2); tính `SelectedDaySummary` và 2 bộ lọc độc lập (Trạng thái & Máy in); project `Lịch ngày` 12h `AM/PM` và `Tuần 7 cột`.
24. **`client/src/PrintWork.Desktop/Views/DeliveryCalendarView.xaml` & `.xaml.cs`** (Tạo mới)
    * **Phạm vi:** Control Lịch giao dùng chung Văn phòng & Xưởng.
    * **Thay đổi:** Thanh công cụ `Hôm nay` + `< Tháng MM/YYYY >`, lưới tháng tối giản, `Thống kê ngày`, `Lịch ngày` ép `nowrap`, `Tuần 7 cột` ảo hóa từng cột ngày độc lập, nối `OrderInspectorView` bên phải theo đúng phân quyền vai trò.

#### Slice S6 — Xưởng in Kanban 4 cột (`WorkshopKanbanView`)
25. **`client/src/PrintWork.Core/Services/WorkshopKanbanProjector.cs` & `ViewModels/WorkshopShellViewModel.cs`** (Tạo mới / Chỉnh sửa)
    * **Phạm vi:** Projector & ViewModel Xưởng.
    * **Thay đổi:** Chiếu 4 cột (`Chờ đồng bộ DS918+`, `Sẵn sàng in`, `Hoàn thành`, `Đã hủy`), `expandedCount >= 1`, ghim/reorder theo thứ tự `kanban_pinned_order_ids`, nhóm thu gọn/mở rộng (`Không nhóm`/`Máy in`/`Vật liệu in`/`Khách hàng`), sắp xếp (`Cập nhật mới`/`Giao dự kiến`/`Diện tích`) + đảo chiều `asc`/`desc`, chọn nhiều thẻ cùng cột.
26. **`client/src/PrintWork.Desktop/Views/WorkshopShellWindow.xaml`, `.xaml.cs` & `Controls/WorkshopNotionCardGrid.xaml(.cs)`** (Chỉnh sửa / Thay thế)
    * **Phạm vi:** Shell Xưởng (`MinWidth="1024" MinHeight="640"`).
    * **Thay đổi:** Bỏ góc nhìn Bảng và lọc trạng thái; Kanban 4 cột liền khít (`MinWidth="240"`), cập nhật hoặc thay thế `WorkshopNotionCardGrid` thành thẻ 3 cụm chữ in đậm + biểu tượng `HasNote` (không hiện nội dung Ghi chú và mã lệnh), cảnh báo nhẹ nếu `LocalSmbProbe` chưa thấy tệp trên `DS918+` (không khóa cứng kéo sang `Hoàn thành`), nút `Mở tệp` & `Hoàn thành` trên `Sẵn sàng in`, gắn `DeliveryCalendarView` và `OrderInspectorView` (`Docked` + `Float` `top: 89px`, chỉ đọc các trường nội dung đơn; chỉ hiện nút `Hoàn thành` hàng loạt + `InlineConfirmBar` ở chân Panel khi chọn `>= 2` thẻ `Sẵn sàng in`).

#### Slice S7 — 3 Bảng danh mục kiểu Access & `Strings.resx`
27. **`client/src/PrintWork.Desktop/Views/Tabs/AdminWorkspaceView.xaml(.cs)`, `Views/Admin/AdminPrintersView.xaml(.cs)`, `SimpleCatalogView.xaml(.cs)`, `AdminCrossStatsView.xaml(.cs)` & `AdminSystemSessionsView.xaml(.cs)`** (Chỉnh sửa)
    * **Phạm vi:** 3 bảng danh mục (`Máy in`, `Vật liệu in`, `Gia công`, không có tab `Lý do`) và 2 màn quản trị.
    * **Thay đổi:** Giữ dòng `New Record`, gắn `ExplorerSelectionBehavior` + `ColumnFilterPopup`, nối xóa/khôi phục thông minh với `InlineConfirmBar` neo chân bảng; đồng bộ style Claude Code cho `AdminCrossStatsView` và `AdminSystemSessionsView`.
28. **`client/src/PrintWork.Desktop/Resources/Strings.resx` & `Core/Contracts/LocalizationKeys.cs`** (Chỉnh sửa)
    * **Phạm vi:** Thuật ngữ tiếng Việt chuẩn vận hành (`"Vật liệu in"`, `"Gia công"`, chuỗi Lịch giao, Kanban, `InlineConfirmBar`).

#### Slice S8 — Kiểm thử tổng hợp, UI Smoke & QA Client Wave 7 (`#25`)
29. **`client/tests/PrintWork.Core.Tests/OrderViewModelTests.cs`, `DeliveryCalendarProjectorTests.cs` & `WorkshopKanbanProjectorTests.cs`** (Chỉnh sửa / Tạo mới)
    * **Phạm vi:** Unit tests ViewModel & Projectors mới:
      * `OrderViewModelTests`: bất biến `vn_date(expected_delivery_at) >= received_date` (UTC+7), lọc 2 chiều máy-vật liệu, `BatchEdit` khi chọn `>= 2` đơn, khóa chỉ đọc Xưởng.
      * `DeliveryCalendarProjectorTests`: ma trận tháng đúng thứ (`01/12/2026` là Thứ Ba), bỏ đơn `null`, 5 mức nhiệt theo `w(d) × m²`, 2 bộ lọc độc lập, mật độ 100 đơn/ngày.
      * `WorkshopKanbanProjectorTests`: phân 4 cột, ghim/reorder bảo toàn thứ tự, nhóm thu gọn/mở rộng, sắp xếp `asc`/`desc`, hoàn thành khi `DS918+` chưa thấy tệp.
30. **`client/src/PrintWork.Desktop/SmokeScreenshotRunner.cs` & `client/tests/PrintWork.InteractiveAudit/Program.cs`** (Chỉnh sửa)
    * **Phạm vi:** Automated UI Smoke & Audit.
    * **Thay đổi:** Chụp đủ ảnh PNG Light/Dark cho cả 5 màn hình (`Orders`, `Calendar`, `Workshop Kanban`, `Reports`, `Catalogs`) ở `1280x1024`, `1366x768` và High-DPI `125%`/`150%`; kiểm tra không cắt chữ, không chồng lấn nút toolbar, không rò rỉ chiều ngang, đạt WCAG `>= 4.5:1`; hợp nhất nghiệm thu QA Client Wave 7 (`#25`).

### Kế hoạch kiểm chứng (Verification Plan)

* **Biên dịch & Linter (`verify.ps1`):** Chạy `pwsh -File scripts/tooling/verify.ps1` đạt `exit 0` (`cargo fmt --check`, `cargo clippy --workspace --all-targets -- -D warnings`, `TreatWarningsAsErrors` + Roslyn analyzers trên C#).
* **Unit & Integration Tests:**
  * Rust: `cargo test --workspace` (đạt tất cả test Migration `0007` + backfill, `validate_reason`, xóa/khôi phục danh mục, snapshot `post_process_names` + drift theo ID).
  * .NET: `dotnet test` (`ThemePolicyTests`, `Wave7ColumnAndExportTests`, `ClientXlsxExporterTests`, `OrderViewModelTests`, `DeliveryCalendarProjectorTests`, `WorkshopKanbanProjectorTests`).
* **Runtime UI Smoke & Audit (`Windows`):** Chạy `scripts/tooling/ui-smoke.ps1` và `PrintWork.InteractiveAudit.exe`; kiểm tra trực tiếp ảnh PNG Light & Dark bằng `read_file` trên 5 màn hình ở `1280x1024`, `1366x768` và High-DPI `125%`/`150%`.
* **Nghiệm thu 3 tuyến kết nối (`#25`):** Xác nhận đăng nhập & thao tác trên `office_lan`, `workshop_lan` (kiểm tra Xưởng chỉ đọc nội dung đơn + Kanban/Calendar hoạt động) và `external_internet`.
