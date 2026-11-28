# Product

<!-- impeccable:product-schema 1 -->

## Platform

adaptive

## Users

- **Quản lý sản xuất (vai trò `manager` trong bảng ánh xạ SID; nhóm AD thường là `Administration Dept.`):** Dùng Shell Văn phòng hằng ngày để giám sát lệnh sản xuất, điều chỉnh lệnh khi phát sinh, quản trị danh mục máy in/vật liệu/gia công/lý do, chốt ảnh chụp báo cáo tháng và xuất số liệu Excel/CSV đối soát tính lương.
- **Điều phối viên (vai trò `coordinator`; nhóm AD thường là `Office Dept.`):** Dùng Shell Văn phòng liên tục trong ngày để tiếp nhận tệp thiết kế từ `XuatFile` qua khay Dropzone dùng chung, tạo/sửa/phát hành lệnh tới máy xưởng và xử lý đổi máy in hoặc thay tệp khi có chỉnh sửa.
- **Nhân viên in (vai trò `operator`; nhóm AD thường là `Production Dept.`):** Dùng Shell Xưởng ngay cạnh máy in khổ lớn để theo dõi lệnh chờ in được giao, kiểm tra trạng thái đồng bộ tệp về NAS xưởng (`DS918+`), mở đúng tệp in trên SMB và đánh dấu hoàn thành ngay khi in xong.

## Product Purpose

PrintWork quản lý toàn bộ vòng đời lệnh sản xuất in (tiếp nhận tệp từ Dropzone dùng chung, điều phối máy in/vật liệu/gia công, đồng bộ hai NAS và cập nhật tiến độ xưởng theo thời gian thực), đồng thời cung cấp thống kê sản lượng diện tích (`m2`) và báo cáo chốt tháng làm một trong các tính năng phục vụ đối soát cuối tháng (ứng dụng xuất số liệu, không tự tính lương).

Hai rủi ro vận hành đắt giá nhất phải chặn triệt để hằng ngày:
1. **In nhầm phiên bản tệp, sai khổ máy-vật liệu hoặc bỏ sót lệnh gấp ở xưởng** gây hỏng vật liệu bạt/decal tốn chi phí và trễ giao khách.
2. **Sai lệch số liệu diện tích `m2` cuối tháng** hoặc thay đổi phát sinh sau mốc chốt không được phát hiện, gây tranh cãi khi đối soát lương.

Thành công được đo bằng tốc độ quét và xử lý lệnh hằng ngày không cần đọc nhiều chữ, nhận biết trạng thái/cảnh báo ngay lập tức qua mã màu và icon nhất quán, không bấm nhầm thao tác đổi trạng thái nghiệp vụ, và độ khớp tuyệt đối của số liệu báo cáo chốt tháng.

## Positioning

Khác với bảng tính rời rạc hoặc phần mềm ERP/RIP tổng quát nặng nề, PrintWork gắn chặt vào kiến trúc hai NAS nội bộ (`DS923+` văn phòng `FICLONE` sang `SanXuat` và đồng bộ một chiều sang `DS918+` tại xưởng) kèm khay Dropzone dùng chung không bao giờ xóa tệp gốc `XuatFile`, giao lệnh thời gian thực tới máy xưởng và lưu ảnh chụp báo cáo tháng bất biến có cảnh báo sai lệch sau chốt.

## Operating Context

- **Môi trường Văn phòng:** Kết hợp cả màn hình `1920x1080` (Win 10/11 High-DPI) lẫn **màn hình vuông cũ (`4:3` / `5:4` như `1280x1024`) và màn 20 inch (`1600x900`)**. Điều phối viên dùng chuột + bàn phím liên tục trong giờ cao điểm dồn đơn nên diện tích hiển thị ngang cho bảng lệnh là tài nguyên khan hiếm nhất.
- **Môi trường Xưởng in:** Máy tính chạy **Windows 7 SP1 hoặc Windows 10 x64**, có máy cũ độ phân giải `1366x768`, ánh sáng nhà xưởng mạnh/chói; nhân viên in thao tác nhanh chủ yếu bằng chuột khi đang đứng cạnh máy in.
- **Nhịp độ sử dụng:** Ứng dụng chạy thường trực dưới khay hệ thống suốt ca làm việc 8 tiếng/ngày, đối tượng người dùng nội bộ lặp lại thao tác quen thuộc mỗi ngày nên ưu tiên mô hình không gian làm việc mật độ gọn kiểu IDE (thanh công cụ mảnh chỉ-icon + ngăn phụ gập mở) và mã màu nhất quán định hướng mắt.
- **Luồng thực tế cốt lõi:** Thiết kế xuất tệp vào SMB `XuatFile` -> Văn phòng kéo thả/chọn nhiều tệp vào Dropzone -> Tạo nháp & điền kích thước/máy in/vật liệu -> Phát hành (`FICLONE` sang `SanXuat`) -> Xưởng nhận thông báo tức thời, đợi tệp đồng bộ xong về `DS918+`, mở tệp in và chốt Hoàn thành -> Cuối tháng Văn phòng chốt bản báo cáo và xuất Excel/CSV.

## Capabilities and Constraints

- **Nền tảng thực tế:** Ứng dụng desktop native **Windows C# WPF (`.NET Framework 4.8`)** phát hành dạng **Portable (`PrintWork-Portable-<ver>-x64.zip`, giải nén chạy thẳng không cần cài)** cho Windows 11, Windows 10 và Windows 7 SP1 x64. Ghi nhận giá trị schema `adaptive` ở mục `## Platform` để Impeccable chạy đúng quy trình đánh giá native (không dùng bộ quét HTML/CSS web).
- **Hiệu năng & thực tế mạng:** RAM chạy thực tế phải `< 150 MiB`; cấm hiệu ứng `BlurWindow`/Acrylic/đổ bóng nặng trên dòng bảng; hỗ trợ chế độ kết xuất phần mềm cho GPU Win 7 cũ; **0 máy trạm văn phòng hoặc xưởng cài Tailscale** (chỉ hai NAS `DS923+`/`DS918+` và máy dev có Tailscale).
- **Hợp đồng & hạ tầng:** Server Rust (`axum` + SQLite WAL) chạy Docker trên `DS923+`, xác thực AD/Kerberos (`ADVER-TT.LOCAL`), cập nhật client qua `GET /api/version` (`SHA-256` + `RSA-SHA256`, chặn cứng HTTP 426 khi dưới `min_supported_version`). Các thay đổi API, máy trạm và NAS của v1.x theo [thiết kế v1.x đã duyệt](docs/designs/printwork-v1x-ux-overhaul.md).
- **Phạm vi ngoài mục tiêu:** Không đọc metadata bên trong tệp in (pixel, DPI, dung lượng), không tách kích thước từ tên tệp, không tính lương, không quản lý RIP/hư hao/lịch máy (scheduler), không cài thư viện docking nặng (`AvalonDock`). Ngoại lệ Đợt 3: dịch vụ cô lập `printwork-thumbs` chỉ dựng ảnh xem trước JPEG sRGB cạnh dài `<= 320 px` cho Dropzone và khung chi tiết lệnh, không trích xuất thông số kích thước vào đơn.

## Brand Commitments

- Tên sản phẩm cố định: **PrintWork**.
- Không có bộ nhận diện thương hiệu (brand book) hay logo công ty cứng bắt buộc; toàn bộ ngôn ngữ hiển thị là **tiếng Việt nội bộ xưởng/văn phòng**, dùng bộ icon sạch, không dùng emoji.
- Nguyên tắc tương tác đã chốt: chuyển tối đa nút hệ thống/công cụ sang chỉ-icon kèm tooltip; luôn giữ icon kèm 1-2 chữ ngắn ở nút thao tác đổi trạng thái nghiệp vụ có rủi ro (`Phát hành`, `Hoàn thành`, `Chốt tháng`, `+ Lệnh mới`).

## Evidence on Hand

- Tài liệu nghiệp vụ đã duyệt: `docs/domain.md`
- Tài liệu thiết kế kỹ thuật hiện tại: `docs/designs/printwork-v1-rebuild.md`, `docs/designs/client-ux-upgrade.md`, `docs/designs/printwork-v1x-ux-overhaul.md` và `docs/designs/printwork-v1x-wave6-connectivity-ui.md`
- Bộ kiểm chứng tự động máy: `scripts/tooling/verify.ps1` (Rust + C# + `ThemePolicyTests` WCAG AA `>= 4.5:1`) và `scripts/tooling/ui-smoke.ps1` (xuất 33 ảnh chụp thật Light/Dark tại `.dev/runs/latest/screenshots/`).
- Không có testimonial, số liệu khảo sát thị trường hay dữ liệu khách hàng thật trong repo; các vòng kiểm thử dùng dữ liệu giả lập cục bộ.

## Product Principles

1. **Dữ liệu lệnh làm trung tâm trên mọi cỡ màn hình:** Giải phóng tối đa bề ngang cho bảng lệnh sản xuất ngay cả trên màn hình vuông cũ (`1280x1024`) và máy xưởng `1366x768`.
2. **Ít chữ, nhiều icon và mã màu dẫn mắt:** Nhân sự mở app hằng ngày phải nhận biết ngay trạng thái (Nháp, Chờ in, Chờ đồng bộ/Tồn lâu, Cảnh báo/Chưa xem/Sai lệch, Hoàn thành) trong dưới 1 giây mà không phải đọc câu dài.
3. **Khó bấm nhầm ở thao tác có rủi ro:** Tách biệt rõ nút xem/mở tệp với nút đổi trạng thái sản xuất, luôn giữ nhãn ngắn rõ nghĩa ở hành động chốt nghiệp vụ.
4. **Mộc mạc, nhẹ, bền bỉ 8 tiếng/ngày:** Giữ giao diện phẳng, sạch, tương phản cao dưới ánh sáng xưởng chói, tiết kiệm RAM (`< 150 MiB`) và mượt trên Windows 7.
5. **Tiết lộ lũy tiến (Progressive disclosure):** Màn hình đăng nhập hiện lựa chọn tuyến và thao tác dò máy chủ. Cấu hình nâng cao hiển thị thông tin tuyến và ghim chứng chỉ ở chế độ chỉ đọc. Quản trị viên phân phối danh mục tuyến tin cậy.

## Accessibility & Inclusion

- Đạt chuẩn tương phản **WCAG 2.2 AA (`>= 4.5:1`)** trên toàn bộ cặp chữ/nền ở cả giao diện Sáng và Tối, được khóa cưỡng chế tự động bằng `ThemePolicyTests`.
- Mọi nút chỉ-icon bắt buộc có `ToolTip` tiếng Việt rõ nghĩa và `AutomationProperties.Name` đầy đủ; không truyền đạt trạng thái chỉ bằng màu sắc đơn độc (luôn đi kèm icon hoặc nhãn trạng thái).
- Đảm bảo khả năng đọc rõ số đo kích thước và diện tích `m2` (số thẳng hàng `Tabular`) cho nhân sự mọi lứa tuổi dưới điều kiện ánh sáng mạnh tại xưởng.
