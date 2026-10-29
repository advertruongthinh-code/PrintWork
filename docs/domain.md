# Domain PrintWork

PrintWork là hệ thống ghi lệnh sản xuất in và tổng hợp diện tích in theo nhân viên để tính lương. Domain chốt ngày 2026-10-28, cập nhật ngày 2026-10-29 sau phiên brainstorm: mỗi lệnh một file, diện tích nhập tay, bốn trạng thái, xóa trực tiếp, xuất số liệu tháng có mốc chốt.

## Người dùng và quyền

| Vai trò | Việc chính |
| --- | --- |
| Điều phối viên | Tạo, phát hành, sửa lệnh; đổi trạng thái; chốt xuất số liệu; xóa lệnh |
| Quản lý sản xuất | Sửa và đổi trạng thái, được bỏ qua nhập lý do; chốt xuất số liệu; xóa lệnh |
| Nhân viên in | Xem lệnh ở xưởng, mở đường dẫn file, đổi trạng thái |

Xác thực bằng tài khoản domain trên NAS qua Kerberos. Role lấy từ OU: `Administration Dept.` là quản lý sản xuất, `Office Dept.` là điều phối viên, `Production Dept.` là nhân viên in. OU khác bị từ chối, không có role mặc định.

Role được kiểm lại ở mỗi command, không chỉ lúc đăng nhập, vì quyền có thể đổi sau khi cấp token. Directory là nguồn sự thật; LDAP lỗi thì từ chối command.

Điều phối viên và nhân viên in phải chọn lý do khi đổi trạng thái rời Done hoặc sang Đã hủy. Quản lý sản xuất không phải nhập; hệ thống ghi `Quản lý sản xuất - <display_name>`. `display_name` lấy tại thời điểm tạo event và không cập nhật lại.

## Lệnh sản xuất

- Mỗi lệnh có khách hàng, đúng một nhân viên phụ trách, ngày nhận, đúng một file xuất in, chiều dài, chiều rộng, số lượng, máy in, vật liệu và các post-process.
- Người dùng nhập chiều dài và chiều rộng trước; số lượng, máy in, vật liệu chỉ mở sau khi hai trường này hợp lệ.
- Database lưu chiều dài và chiều rộng bằng mm; diện tích lưu bằng m², tính bằng `dài × rộng × số lượng / 1 000 000`, làm tròn 4 chữ số.
- Mỗi lệnh lưu hai đơn vị hiển thị riêng: một cho dài rộng (mm, cm, m) và một cho diện tích (mm², cm², m²).
- Máy in có chiều rộng tối đa; chiều dài không giới hạn vì dùng cuộn. Điều kiện vừa khổ là `min(dài, rộng) <= chiều rộng tối đa`, vì file xoay được.
- Máy in và vật liệu lọc lẫn nhau: chọn máy in thì chỉ hiện vật liệu máy đó in được; chọn vật liệu trước thì chỉ hiện máy in phù hợp khổ và in được vật liệu đó. Đổi kích thước làm máy in không còn vừa khổ thì báo lỗi tại field.
- Post-process là danh mục riêng, một lệnh chọn được nhiều mục.
- Không có component; mỗi lệnh một file. Không tách kích thước từ tên file, không đọc metadata.
- PrintWork không mở, không tải, không kiểm tra file. Đường dẫn lưu tương đối so với gốc `SanXuat` do từng máy cấu hình.
- Server kiểm hình dạng đường dẫn: tương đối, không chứa `..`, đúng ba đoạn, đuôi file thuộc allowlist.
- Phát hành bị chặn khi thiếu đường dẫn, diện tích hoặc số lượng; lỗi hiện tại field.
- Phát hành ghi `published_at`; không có revision, mỗi lệnh chỉ phát hành một lần.

## Trạng thái

- Bốn trạng thái: Chưa hoàn thành, Done, Đã hủy, Đã xuất số liệu.
- Chưa hoàn thành sang Done không cần lý do.
- Done về Chưa hoàn thành, sang Đã hủy cần lý do, trừ quản lý sản xuất.
- Đã hủy là trạng thái cuối; không chuyển đi đâu được, chỉ xóa.
- Done chuyển sang Đã xuất số liệu khi quản lý hoặc điều phối viên chốt xuất số liệu tháng.
- Đã xuất số liệu là trạng thái cuối. Trong 15 ngày đầu kể từ lúc chốt, sửa được mọi trường kèm lý do; quá 15 ngày thì khóa hoàn toàn.
- Sửa sau khi chốt không làm đổi xuất số liệu đã xuất; xuất số liệu đánh dấu lệnh lệch kèm lý do, người sửa và thời điểm.

## Xóa lệnh

- Không có lưu trữ. Xóa là xóa hẳn lệnh và event; ảnh chụp xuất số liệu đã chốt vẫn còn.
- Người dùng shell văn phòng, gồm quản lý và điều phối viên, đều xóa được; nhân viên in không có quyền.
- Lệnh đã nằm trong xuất số liệu thì hiện cảnh báo xác nhận trước khi xóa.
- Lệnh Đã xuất số liệu quá 15 ngày thì không xóa được.
- Mỗi lần xóa ghi `audit.log` gồm người xóa, mã lệnh, trạng thái và thời điểm.

## Đóng sổ

- Quản lý và điều phối viên chọn khoảng tháng A đến B và đóng gói dữ liệu ra khỏi database chính.
- Lệnh vào gói theo tháng xuất số liệu nếu đã xuất số liệu; lệnh chưa từng xuất số liệu thì theo tháng tạo.
- Gói là ZIP chứa `archive.sqlite`, `manifest.json` và checksum SHA-256 của `archive.sqlite`, lưu trong `Setup/PrintWork/backup/archive/`.
- Chỉ xóa dòng khỏi database chính sau khi gói được tạo và kiểm row count, checksum; lỗi giữa đường thì không xóa.
- Shell văn phòng mở gói để xem read-only: danh sách lệnh, chi tiết, sự kiện. Không sửa, không xóa.
- Gói không chứa file in, keytab hay ảnh.

## xuất số liệu tháng

- Người dùng văn phòng đặt lịch xuất số liệu tháng trong client settings; server tự chạy theo lịch và tạo phiên bản 1.
- Ngày lập bản đầu là mốc 15 ngày, không gia hạn khi có bản mới.
- Trong 15 ngày, nếu lệnh trong xuất số liệu sai lệch thì tạo phiên bản mới, giữ nguyên bản cũ, không hủy bản nào. Mỗi bản có ngày giờ lập và người lập.
- Quá 15 ngày thì không tạo bản mới, không sửa và không xóa lệnh.
- Mọi xuất số liệu ghi ngày giờ tạo, người tạo và loại: `auto`, `auto_revision` kèm số phiên bản, hoặc `manual`.
- xuất số liệu thủ công chọn khoảng ngày A đến B, chỉ xuất số liệu, không đổi trạng thái lệnh và không có mốc 15 ngày.
- xuất số liệu nhóm theo nhân viên phụ trách; cột gồm nhân viên, số lệnh, tổng diện tích, tổng số lượng.
- Định dạng CSV UTF-8 có BOM và XLSX, mở được bằng LibreOffice.
- Sửa lệnh trong 15 ngày ghi nhận lệch ở bản mới; bản cũ giữ nguyên.
- PrintWork xuất số liệu, không tính lương. Lương do quản lý tính dựa trên nhiều nguồn.

## Lý do

- Hai danh mục: lý do đổi trạng thái và lý do xóa.
- PrintWork có seed mặc định nhà máy; quản lý sản xuất thêm, sửa, ẩn, đổi thứ tự và khôi phục mặc định.
- Một widget dùng chung: combo, mục "Khác" ở cuối, chọn thì hiện ô nhập tay.
- Event lưu cả mã và nhãn tại thời điểm dùng, để sửa danh mục sau không làm đổi lịch sử.

## Giao lệnh tới máy xưởng

- Mỗi nhân viên in gắn một hoặc nhiều máy đã đăng ký, mỗi máy có định danh riêng.
- Bản giao đi tới mọi máy đang hoạt động của nhân viên phụ trách.
- Ba mốc: đã gửi, đã nhận, đã xem. Đã nhận là client xác nhận tự động; đã xem là khi nhân viên mở chi tiết.
- Đã nhận không phải bằng chứng người đã thấy; giao diện phải ghi rõ đây là trạng thái máy.
- Kênh đẩy là WebSocket, có fallback long-poll. Ping 25 giây để phân biệt máy offline với kết nối bị cắt.
- Máy offline thì bản giao nằm trong hàng đợi phía server và gửi bù khi nối lại; mỗi ack idempotent theo command ID.

## Sửa lệnh

- Trước phát hành: điều phối viên sửa tự do, không bắt lý do.
- Sau phát hành, trước xuất số liệu: sửa nội dung kèm lý do; quản lý sản xuất được hệ thống ghi lý do.
- Sau xuất số liệu: trong 15 ngày chỉ sửa diện tích, số lượng, người phụ trách, kèm lý do; quá 15 ngày khóa.
- File in bị dọn định kỳ nên đường dẫn có thể chết. Đó là bình thường, không phải lý do xóa lệnh.

## Hạ tầng

| Thành phần | Vai trò |
| --- | --- |
| PrintWork Server trên DS923+ | Container, SQLite, xác thực qua Synology Directory Server |
| DS918+ tại xưởng | Tương lai: đồng bộ `SanXuat`; không chạy PrintWork, không giữ database |
| Client | HTTPS và WebSocket qua DDNS; mở file theo gốc cấu hình trên máy |

- Database SQLite nằm trong `Setup/PrintWork/data`, loại khỏi ShareSync; WAL và SHM không để công cụ đồng bộ chạm vào.
- Script DSM chạy `sqlite3 .backup` ra `Setup/PrintWork/backup` hằng ngày, giữ 14 bản; Hyper Backup chép thư mục này lên Google Drive. Không có job backup trong app.
- Bản ngoài không chứa keytab; phục hồi phải tạo lại keytab và đăng nhập thử.

## Ứng dụng desktop

Một bộ cài duy nhất, C++ với Qt 5.15 Widgets, không nhúng Chromium. Qt 5.15 là bản cuối còn hỗ trợ Windows 7.

- Sau đăng nhập, client chọn shell theo role: quản lý và điều phối viên vào shell văn phòng, nhân viên in vào shell xưởng.
- Shell văn phòng: tạo và phát hành lệnh, xem lịch sử, chốt xuất số liệu, export, Settings.
- Shell xưởng: danh sách lệnh, chi tiết, mở đường dẫn, đổi trạng thái.
- Chạy ẩn dưới khay, giữ WebSocket; bật tắt thông báo theo máy; kiểm tra cập nhật qua `GET /api/version`.
- Một phiên bản chạy tại một thời điểm; mở lần hai thì đưa cửa sổ cũ lên.

## Ngoài scope

- Đọc metadata từ file: pixel, resolution, dung lượng.
- Hư hao, waste attribution, tốc độ máy in, warm-up.
- Nhiều file trong một lệnh, bảng component.
- Công thức m², đơn vị mm, cm, tách kích thước từ tên file.
- RIP, PRN/TPF, log ingestion từ PrintExp hoặc PMS.
- AI, RAG, gợi ý merge, raster placement.
- Tính lương, chấm công, anti-fraud.
- Timeline, queue, chen đơn, scheduler.
- Dashboard và biểu đồ.

## Quyết định còn mở

Không còn. Các câu về trường sửa trong 15 ngày, xóa hẳn, `min_version`, script backup và múi giờ đã chốt ngày 29/10.

## Chú giải thuật ngữ

- **bản ghi lệnh**: một dòng trong `orders`, gồm file, diện tích, số lượng và trạng thái.
- **bản giao**: một lần đẩy lệnh đã phát hành tới máy của nhân viên in.
- **phiên bản xuất số liệu**: mỗi lần lập hoặc cập nhật xuất số liệu tháng tạo một bản mới, bản cũ giữ nguyên.
- **đóng sổ**: gói dữ liệu một khoảng tháng ra khỏi database chính, mở lại để xem read-only.
- **Đã xuất số liệu**: trạng thái của lệnh đã nằm trong xuất số liệu tháng đã chốt.
- **xóa hẳn**: xóa lệnh và event khỏi database; ảnh chụp xuất số liệu đã chốt vẫn còn.
- **mốc giao**: một trong ba dấu đã gửi, đã nhận, đã xem.
- **reason catalog**: danh mục lý do do quản lý sửa, có seed mặc định.

