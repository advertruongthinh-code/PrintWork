# Bộ mockup và quy chuẩn giao diện PrintWork v2

[Office v2](printwork-client-v2-office-mockup.html) là chuẩn hình ảnh chủ dự án đã duyệt cho mọi cửa sổ PrintWork tự vẽ. Đăng nhập và Deployer dùng lại chuẩn này. Chủ dự án đã duyệt [ADR #128](https://github.com/advertruongthinh-code/PrintWork/issues/128) về kiến trúc và [thiết kế kỹ thuật chi tiết](../printwork-client-v2-webui.md).

## 1. Nguồn chuẩn hình ảnh đã duyệt

*   **Chuẩn gốc:** [printwork-client-v2-office-mockup.html](printwork-client-v2-office-mockup.html) (SHA-256: `2b86054d6c7dc77661791e3adeced176ad8c25bfdaf846f3cafd74de62b06736`). Mọi cửa sổ PrintWork tự vẽ phải tuân theo hệ thống token, khoảng đệm, bảng, thanh công cụ, thanh đáy, trình đơn nổi và hộp xác nhận trong bản Office này.
*   **Quy chuẩn hệ thống thiết kế:** [DESIGN.md](../../../DESIGN.md) và [dữ liệu Impeccable](../../../.impeccable/design.json) trích xuất trực tiếp các token Sáng/Tối, chữ, bán kính bo, bóng đổ và quy tắc thành phần từ bản Office chuẩn.
*   **CSS dùng chung:** [printwork-shared-ui.css](printwork-shared-ui.css) chứa bảng biến màu và kiểu dùng chung cho Đăng nhập và Deployer v2.

## 2. Bản đồ màn hình và trạng thái

| Tệp / Bề mặt | Phạm vi màn hình và trạng thái | Ghi chú đối chiếu |
| --- | --- | --- |
| [printwork-client-v2-office-mockup.html](printwork-client-v2-office-mockup.html) | **Văn phòng (`manager`, `coordinator`):** Lệnh sản xuất (20 cột, bộ lọc nâng cao kiểu GitHub, Khay nhập file in, Chi tiết lệnh), Lịch giao (Tháng nhiều ngày + Tuần 7 cột), Báo cáo & Đóng gói (`Chốt báo cáo tháng`, `Đóng sổ & Lưu trữ (ZIP)`), Danh mục (`Máy in & Gia công` gồm hai khung trên một màn hình, `Phiên hệ thống`, `Ánh xạ AD`). **Xưởng (`operator`):** Kanban 4 cột và Lịch giao. **Cập nhật 2026-12-26 theo quyết định của chủ dự án:** lệnh hoàn thành phải mở lại mới sửa, ô `Không hỏi lại trong phiên này` ở Xưởng, biểu đồ Báo cáo gập sẵn, nút Nhân bản ở chân Chi tiết và trong menu theo lô, chip lọc máy in ở Lịch giao, xóa thẳng lệnh đã phát hành, nháp trống, menu tài khoản có Hướng dẫn sử dụng và Đăng xuất, ba kiểu thẻ Xưởng in (`Đầy đủ`, `Gọn`, `Tiêu đề`) với nút chung và mũi tên trên từng thẻ, cỡ chữ vừa. **Cập nhật 2026-12-27:** hộp xuất Excel của Lệnh sản xuất và Báo cáo (mẫu làm sẵn, mẫu của tôi, chọn cột, xem trước), mục `Lệnh chưa xong` ở nút khoảng thời gian. | Tab `Thống kê lệnh sản xuất` cũ đã hợp nhất vào nút khoảng thời gian trên thanh công cụ `Lệnh sản xuất`. Chức năng `Đóng sổ & Lưu trữ (ZIP)` phụ thuộc API Server ở wave sau (kiểm tra năng lực Server trước khi kích hoạt thật). |
| [printwork-client-v2-delivery-mockup.html](printwork-client-v2-delivery-mockup.html) | **Lệnh tới xưởng (Văn phòng, ADR #211):** khối trong thẻ Thông tin của Chi tiết lệnh với các trạng thái chờ máy xưởng, đã gửi, đã nhận `1/2` và `2/2`, đã xem, gửi bù, đợt giao mới, đã hoàn thành, xem trước nâng cấp; cột `Lệnh tới xưởng` ẩn mặc định trong bảng Lệnh sản xuất. | Chủ dự án duyệt phương án A ngày 2026-12-25. Thanh chọn trạng thái ở đầu trang và hai mục "Phương án B" chỉ để xem mẫu, không dựng vào ứng dụng. Phần còn lại của trang chép từ bản Office. |
| [printwork-client-v2-login-mockup.html](printwork-client-v2-login-mockup.html) | **Đăng nhập & Cài đặt tuyến:** 1 shell cố định `440 × 454 px`, chuyển qua lại giữa Đăng nhập và Cài đặt máy chủ (`endpoints`), cụm 3 chế độ Sáng/Tối/Hệ thống, khe thông báo cố định chiều cao. | Kích thước trong HTML là `440 × 454 px` (thay số đo cũ `440 × 416 px` khi đối chiếu hình ảnh). Không chứa mật khẩu điền sẵn. Cài đặt có phần `Thư mục mạng` gập sẵn dưới danh sách máy chủ; chân Cài đặt có nút `Kiểm tra cập nhật` với năm trạng thái (chọn kết quả ở thanh giả lập rồi bấm nút). Hai trạng thái bị chặn `Máy chủ không đúng` và `Chứng chỉ không đúng` dùng chung một câu báo, chi tiết nằm trong mục gập sẵn `Chi tiết cho quản trị viên` (#242). |
| [printwork-deployer-v2-mockup.html](printwork-deployer-v2-mockup.html) | **Deployer v2:** Tổng quan DS923+, Phiên bản & Triển khai (6 pha), Phân quyền AD, Dữ liệu & Sao lưu, Nâng cao, hộp thoại Đổi NAS. | Đã đồng bộ nút chính Sáng/Tối, bẫy phím `Tab` và nút Hủy theo chuẩn Office; chỉ dùng dữ liệu giả minh họa. |
| Bề mặt kế thừa theo [DESIGN.md](../../../DESIGN.md) | Hộp thoại cập nhật bắt buộc HTTP `426`, màn hình trợ giúp ngoại tuyến `F1`, thông báo mất mạng / bị từ chối vùng mạng (`403 network_zone_forbidden`). | Chưa tách tệp HTML riêng trong đợt mockup này; khi triển khai phải dùng đúng token, hộp thoại modal và nút chuẩn của `DESIGN.md`. |

### Các trạng thái cần đối chiếu khi triển khai

| Nơi sử dụng | Cần kiểm tra ngoài trạng thái minh họa |
| --- | --- |
| Đăng nhập và chọn tuyến | Đang dò, mất kết nối, chứng chỉ TLS lần đầu hoặc đổi, sai máy chủ, hết phiên và bị từ chối vùng mạng. Phân biệt thao tác thử lại với xác nhận tin cậy. Danh sách tuyến minh họa không quyết định cấu hình máy trạm. |
| Văn phòng và xưởng | Trống, đang tải, lỗi, thay quyền khi đang xem, xung đột, mất đồng bộ và hàng đợi gửi lại. Kiểm tra cả thông tin tệp, ảnh xem trước, xuất báo cáo và trạng thái qua ngày. |
| Cập nhật và trợ giúp | Khi HTTP 426 chặn làm việc, kiểm tra tải, lỗi xác minh và thử lại. Kiểm tra F1 khi mất mạng, thông báo và lệnh mở lại từ khay hệ thống. |
| Deployer | Xác nhận khóa máy chủ SSH, lỗi quyền thư mục, triển khai thử, khôi phục bản sao, quay lui và xác nhận thao tác xóa. Hiển thị đúng NAS, tác động và đường hủy trước thao tác quan trọng. |

Các trạng thái này là danh sách để rà soát. Các tệp HTML chưa minh họa hết các trường hợp. Với phần chưa có mẫu, dùng cấu trúc gần nhất trong Office và ghi rõ phần cần duyệt khi bổ sung thiết kế.

## 3. Ranh giới với hộp thoại hệ điều hành Windows

Các thành phần sau do hệ điều hành Windows / `.NET Framework 4.8` (`PrintWork.Core`) cung cấp và giữ nguyên hành vi native, không vẽ lại bằng HTML:

*   Hộp thoại chọn tệp từ `XuatFile` (`OpenFileDialog` nhiều tệp) và hộp thoại lưu báo cáo `.xlsx` (`SaveFileDialog`).
*   Mở tệp in hoặc thư mục chứa tệp trên SMB qua `explorer.exe /select`.
*   Biểu tượng chạy nền ở khay hệ thống (`NotifyIcon`) và thông báo trạng thái kết nối.

Windows quản lý khung và thao tác hệ thống. Nội dung do PrintWork cung cấp vẫn dùng thuật ngữ chung. Trình đơn hoặc hộp thoại do PrintWork tự vẽ từ khay hệ thống tuân theo Office.

## 4. Quy ước dữ liệu minh họa trong HTML

Toàn bộ địa chỉ mạng (`10.0.0.10`, `pw.truongthinhads.vn`, `100.100.99.123`), tên tài khoản (`TruongThinh`, `minh.pm`, `ha.lt`, `an.nv`), SID giả (`S-1-5-21-1111111111-...`) và đường dẫn phát hành (`C:\PrintWork-Releases\...`) trong các tệp HTML chỉ là dữ liệu mẫu tĩnh để xem giao diện. Không dùng trực tiếp dữ liệu trong mockup làm cấu hình triển khai, và không lưu mật khẩu thật vào tệp mẫu.

## 5. Kiểm tra ngoại tuyến

1. Kiểm tra mã băm SHA-256 tệp thuần (`Get-FileHash -Algorithm SHA256` hoặc `sha256sum` trên bản chuẩn hóa LF theo `.gitattributes`) của `printwork-client-v2-office-mockup.html` khớp `2b86054d6c7dc77661791e3adeced176ad8c25bfdaf846f3cafd74de62b06736`.
2. Mở từng tệp `.html` trực tiếp trong trình duyệt (không cần kết nối NAS), kiểm tra cả hai chế độ Sáng và Tối ở kích thước `1280 × 1024` và `1366 × 768` (riêng Đăng nhập kiểm tra khung `440 × 454 px`).
3. Kiểm tra thao tác bàn phím (`Tab`, `Enter`, `Esc`), chuyển đổi vai trò trên bản Office và đóng/hủy hộp thoại trên bản Deployer.
4. Chạy `pwsh -NoProfile -File scripts/tooling/verify.ps1 -Scope Repo` đạt `exit 0`.

## 6. Cập nhật khi mẫu thay đổi

1. Bắt đầu từ bản Office đã duyệt. Ghi lại mã băm và lý do thay đổi. Đọc [PRODUCT.md](../../../PRODUCT.md) để xác định người dùng và công việc, rồi dùng [DESIGN.md](../../../DESIGN.md) để tra màu, chữ, kích thước và hành vi. Nếu hai bản lệch nhau, đối chiếu CSS và trạng thái thật trong Office.
2. Dùng `impeccable document` để đồng bộ quy chuẩn và [dữ liệu bảng tra](../../../.impeccable/design.json). Dùng `impeccable extract` khi cần tách kiểu hoặc thành phần dùng chung. Giữ quyết định thay đổi trong ADR và cập nhật chỉ mục [SITEMAP](../SITEMAP.md) khi thêm màn hình.
3. Trong phần YAML của DESIGN.md, khóa có hậu tố `-dark` lưu giá trị Tối của cùng biến CSS. Ví dụ `bg-canvas-dark` đối chiếu với `--bg-canvas` khi Office ở chế độ Tối. Kiểm tra cả độ trong suốt. Dải tám sắc độ trong Impeccable chỉ để xem tương quan màu. Khi dựng giao diện, dùng giá trị gốc, kể cả bóng đổ theo chế độ.
4. Các ví dụ thành phần độc lập dùng màu dự phòng theo `prefers-color-scheme`. Mở Office để kiểm tra tương tác đầy đủ. Các ngưỡng `min` và `max` trong bảng tra đo chiều rộng vùng chứa theo `@container`. Hai kích thước ở mục 5 dành cho kiểm thử cửa sổ.
5. Đối chiếu ảnh cùng kích thước, tỷ lệ hiển thị, vai trò, dữ liệu và chủ đề. Lưu kết quả theo issue. Khi sửa ứng dụng, chụp lại UI smoke từ bản chạy thực tế sau lần sửa cuối và so với mẫu. Ghi riêng kết quả Chrome 109, WebView2 và các hộp thoại Windows.
