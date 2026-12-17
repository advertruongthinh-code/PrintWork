# Bộ mockup và quy chuẩn giao diện PrintWork v2

Tài liệu này lập chỉ mục các bản minh họa HTML/CSS tĩnh đã được chủ dự án duyệt cho PrintWork v2 và định rõ ranh giới sử dụng. Tài liệu này chỉ khóa tham chiếu hình thức giao diện (UI/UX); thiết kế kỹ thuật, hợp đồng API và phân quyền vẫn chờ duyệt riêng ở quy trình EGM và ADR `#128`.

## 1. Nguồn chuẩn hình ảnh đã duyệt

*   **Chuẩn gốc:** [printwork-client-v2-office-mockup.html](printwork-client-v2-office-mockup.html) (SHA-256: `192356ccff4db2223b27399d701df4d4c72aced4ed6ed59e022111e08ba48a28`). Mọi cửa sổ PrintWork tự vẽ phải tuân theo hệ thống token, khoảng đệm, bảng, thanh công cụ, thanh đáy, trình đơn nổi và hộp xác nhận trong bản Office này.
*   **Quy chuẩn hệ thống thiết kế:** [DESIGN.md](../../../DESIGN.md) và sidecar `.impeccable/design.json` trích xuất trực tiếp các token Sáng/Tối, chữ, bán kính bo, bóng đổ và quy tắc thành phần từ bản Office chuẩn.
*   **CSS dùng chung:** [printwork-shared-ui.css](printwork-shared-ui.css) chứa bảng biến màu và kiểu dùng chung cho Đăng nhập và Deployer v2.

## 2. Bản đồ màn hình và trạng thái

| Tệp / Bề mặt | Phạm vi màn hình và trạng thái | Ghi chú đối chiếu |
| --- | --- | --- |
| [printwork-client-v2-office-mockup.html](printwork-client-v2-office-mockup.html) | **Văn phòng (`manager`, `coordinator`):** Lệnh sản xuất (20 cột, bộ lọc nâng cao kiểu GitHub, Khay nhập file in, Chi tiết lệnh), Lịch giao (Tháng nhiều ngày + Tuần 7 cột), Báo cáo & Đóng gói (`Chốt báo cáo tháng`, `Đóng sổ & Lưu trữ (ZIP)`), Danh mục (`Máy in & Vật liệu`, `Gia công`, `Phiên hệ thống`, `Ánh xạ AD`). **Xưởng (`operator`):** Kanban 4 cột và Lịch giao. | Tab `Thống kê lệnh sản xuất` cũ đã hợp nhất vào nút khoảng thời gian trên thanh công cụ `Lệnh sản xuất`. Chức năng `Đóng sổ & Lưu trữ (ZIP)` phụ thuộc API Server ở wave sau (kiểm tra năng lực Server trước khi kích hoạt thật). |
| [printwork-client-v2-login-mockup.html](printwork-client-v2-login-mockup.html) | **Đăng nhập & Cài đặt tuyến:** 1 shell cố định `440 × 454 px`, chuyển qua lại giữa Đăng nhập và Cài đặt máy chủ (`endpoints`), cụm 3 chế độ Sáng/Tối/Hệ thống, khe thông báo cố định chiều cao. | Kích thước trong HTML là `440 × 454 px` (bản brief phỏng vấn cũ ghi `440 × 416 px`, được theo dõi tại `#128`). Không chứa mật khẩu điền sẵn. |
| [printwork-deployer-v2-mockup.html](printwork-deployer-v2-mockup.html) | **Deployer v2:** Tổng quan DS923+, Phiên bản & Triển khai (6 pha), Phân quyền AD, Dữ liệu & Sao lưu, Nâng cao, hộp thoại Đổi NAS. | Đã đồng bộ nút chính Sáng/Tối, bẫy phím `Tab` và nút Hủy theo chuẩn Office; chỉ dùng dữ liệu giả minh họa. |
| Bề mặt kế thừa theo [DESIGN.md](../../../DESIGN.md) | Hộp thoại cập nhật bắt buộc HTTP `426`, màn hình trợ giúp ngoại tuyến `F1`, thông báo mất mạng / bị từ chối vùng mạng (`403 network_zone_forbidden`). | Chưa tách tệp HTML riêng trong đợt mockup này; khi triển khai phải dùng đúng token, hộp thoại modal và nút chuẩn của `DESIGN.md`. |

## 3. Ranh giới với hộp thoại hệ điều hành Windows

Các thành phần sau do hệ điều hành Windows / `.NET Framework 4.8` (`PrintWork.Core`) cung cấp và giữ nguyên hành vi native, không vẽ lại bằng HTML:

*   Hộp thoại chọn tệp từ `XuatFile` (`OpenFileDialog` nhiều tệp) và hộp thoại lưu báo cáo `.xlsx` (`SaveFileDialog`).
*   Mở tệp in hoặc thư mục chứa tệp trên SMB qua `explorer.exe /select`.
*   Biểu tượng chạy nền ở khay hệ thống (`NotifyIcon`) và thông báo trạng thái kết nối.

## 4. Quy ước dữ liệu minh họa trong HTML

Toàn bộ địa chỉ mạng (`10.0.0.10`, `pw.truongthinhads.vn`, `100.100.99.123`), tên tài khoản (`TruongThinh`, `minh.pm`, `ha.lt`, `an.nv`), SID giả (`S-1-5-21-1111111111-...`) và đường dẫn phát hành (`C:\PrintWork-Releases\...`) trong các tệp HTML chỉ là dữ liệu mẫu tĩnh để xem giao diện. Không dùng trực tiếp dữ liệu trong mockup làm cấu hình triển khai, và không lưu mật khẩu thật vào tệp mẫu.

## 5. Kiểm tra ngoại tuyến

1. Kiểm tra mã băm SHA-256 tệp thuần (`Get-FileHash -Algorithm SHA256` hoặc `sha256sum` trên bản chuẩn hóa LF theo `.gitattributes`) của `printwork-client-v2-office-mockup.html` khớp `192356ccff4db2223b27399d701df4d4c72aced4ed6ed59e022111e08ba48a28`.
2. Mở từng tệp `.html` trực tiếp trong trình duyệt (không cần kết nối NAS), kiểm tra cả hai chế độ Sáng và Tối ở kích thước `1280 × 1024` và `1366 × 768` (riêng Đăng nhập kiểm tra khung `440 × 454 px`).
3. Kiểm tra thao tác bàn phím (`Tab`, `Enter`, `Esc`), chuyển đổi vai trò trên bản Office và đóng/hủy hộp thoại trên bản Deployer.
4. Chạy `pwsh -NoProfile -File scripts/tooling/verify.ps1 -Scope Repo` đạt `exit 0`.
