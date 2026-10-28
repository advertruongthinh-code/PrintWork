# Domain PrintWork

PrintWork là hệ thống ghi lệnh sản xuất in và tổng hợp diện tích in theo nhân viên để tính lương. Domain chốt ngày 2026-10-28, cập nhật ngày 2026-10-29 sau phiên brainstorm: mỗi lệnh một file, diện tích nhập tay, bốn trạng thái, lưu trữ thay xóa, báo cáo tháng có mốc chốt.

## Người dùng và quyền

| Vai trò | Việc chính |
| --- | --- |
| Điều phối viên | Tạo, phát hành, sửa lệnh; đổi trạng thái; chốt báo cáo; lưu trữ |
| Quản lý sản xuất | Sửa và đổi trạng thái, được bỏ qua nhập lý do; chốt báo cáo; xóa hẳn khỏi lưu trữ |
| Nhân viên in | Xem lệnh ở xưởng, mở đường dẫn file, đổi trạng thái, lưu trữ |

Xác thực bằng tài khoản domain trên NAS qua Kerberos. Role lấy từ OU: `Administration Dept.` là quản lý sản xuất, `Office Dept.` là điều phối viên, `Production Dept.` là nhân viên in. OU khác bị từ chối, không có role mặc định.

Role được kiểm lại ở mỗi command, không chỉ lúc đăng nhập, vì quyền có thể đổi sau khi cấp token. Directory là nguồn sự thật; LDAP lỗi thì từ chối command.

Điều phối viên và nhân viên in phải chọn lý do khi đổi trạng thái rời Done hoặc sang Đã hủy. Quản lý sản xuất không phải nhập; hệ thống ghi `Quản lý sản xuất - <display_name>`. `display_name` lấy tại thời điểm tạo event và không cập nhật lại.

## Lệnh sản xuất

- Mỗi lệnh có khách hàng, đúng một nhân viên phụ trách, ngày nhận, đúng một file xuất in, một diện tích và một số lượng.
- Diện tích do người dùng gõ, đơn vị m², lưu bốn chữ số thập phân. Không suy từ file, không tách từ tên file, không đọc metadata.
- Số lượng là số nguyên dương, giữ để tham khảo và in lại.
- Không có component; mỗi lệnh một file. Không có công thức m² và không có đơn vị mm, cm.
- PrintWork không mở, không tải, không kiểm tra file. Đường dẫn lưu tương đối so với gốc `SanXuat` do từng máy cấu hình.
- Server kiểm hình dạng đường dẫn: tương đối, không chứa `..`, đúng ba đoạn, đuôi file thuộc allowlist.
- Phát hành bị chặn khi thiếu đường dẫn, diện tích hoặc số lượng; lỗi hiện tại field.
- Phát hành ghi `published_at`; không có revision, mỗi lệnh chỉ phát hành một lần.

## Trạng thái

- Bốn trạng thái: Chưa hoàn thành, Done, Đã hủy, Đã báo cáo.
- Chưa hoàn thành sang Done không cần lý do.
- Done về Chưa hoàn thành, sang Đã hủy cần lý do, trừ quản lý sản xuất.
- Đã hủy là trạng thái cuối; không chuyển đi đâu được, chỉ lưu trữ.
- Done chuyển sang Đã báo cáo khi quản lý hoặc điều phối viên chốt báo cáo tháng.
- Đã báo cáo là trạng thái cuối. Trong 15 ngày đầu kể từ lúc chốt, được sửa diện tích, số lượng và người phụ trách kèm lý do; quá 15 ngày thì khóa hoàn toàn.
- Sửa sau khi chốt không làm đổi báo cáo đã xuất; báo cáo đánh dấu lệnh lệch kèm lý do, người sửa và thời điểm.

## Lưu trữ và xóa

- Người dùng lưu trữ lệnh thay vì xóa. Lưu trữ ẩn lệnh khỏi danh sách đang làm và khỏi thống kê; dữ liệu và lịch sử còn nguyên.
- Chặn lưu trữ lệnh Done của tháng đã qua; chỉ lưu trữ được lệnh Đã hủy hoặc lệnh của tháng hiện tại.
- Chỉ quản lý sản xuất xóa hẳn khỏi lưu trữ, phải nhập lý do; thao tác ghi `audit.log`.
- Lưu trữ không phải xóa; không có đường nào khác làm mất lệnh.

## Báo cáo tháng

- Quản lý hoặc điều phối viên chọn tháng và bấm chốt. Server tạo ảnh chụp, chuyển các lệnh Done của tháng sang Đã báo cáo và ghi `report_periods`.
- Báo cáo nhóm theo nhân viên phụ trách; cột gồm nhân viên, số lệnh, tổng diện tích, tổng số lượng.
- Định dạng CSV UTF-8 có BOM và XLSX, mở được bằng LibreOffice.
- Báo cáo đã chốt không đổi. Mọi sửa sau chốt chỉ ghi nhận lệch, không sửa lại số đã xuất.
- PrintWork xuất số liệu, không tính lương. Lương do quản lý tính dựa trên nhiều nguồn.

## Lý do

- Hai danh mục: lý do đổi trạng thái và lý do lưu trữ, xóa hẳn.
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
- Sau phát hành, trước báo cáo: sửa nội dung kèm lý do; quản lý sản xuất được hệ thống ghi lý do.
- Sau báo cáo: trong 15 ngày chỉ sửa diện tích, số lượng, người phụ trách, kèm lý do; quá 15 ngày khóa.
- File in bị dọn định kỳ nên đường dẫn có thể chết. Đó là bình thường, không phải lý do xóa lệnh.

## Hạ tầng

| Thành phần | Vai trò |
| --- | --- |
| PrintWork Server trên DS923+ | Container, SQLite, xác thực qua Synology Directory Server |
| DS918+ tại xưởng | Tương lai: đồng bộ `SanXuat`; không chạy PrintWork, không giữ database |
| Client | HTTPS và WebSocket qua DDNS; mở file theo gốc cấu hình trên máy |

- Database SQLite nằm trong `Setup/PrintWork/data`, loại khỏi ShareSync; WAL và SHM không để công cụ đồng bộ chạm vào.
- Backup ghi vào `Setup/PrintWork/backup`; Hyper Backup đẩy lên Google Drive sau khi có marker dump thành công.
- Bản ngoài không chứa keytab; phục hồi phải tạo lại keytab và đăng nhập thử.

## Ứng dụng desktop

Một bộ cài duy nhất, C++ với Qt 5.15 Widgets, không nhúng Chromium. Qt 5.15 là bản cuối còn hỗ trợ Windows 7.

- Sau đăng nhập, client chọn shell theo role: quản lý và điều phối viên vào shell văn phòng, nhân viên in vào shell xưởng.
- Shell văn phòng: tạo và phát hành lệnh, xem lịch sử, chốt báo cáo, export, Settings.
- Shell xưởng: danh sách lệnh, chi tiết, mở đường dẫn, đổi trạng thái, lưu trữ.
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

1. Trường được sửa trong 15 ngày và cách đánh dấu lệch trên báo cáo.
2. Màn hình xem lưu trữ và lý do khi xóa hẳn.
3. Ai đặt `min_version` và gói cập nhật có chữ ký hay hash.
4. Script DSM chạy sau marker hay bỏ phần đặt giờ trong app.
5. Múi giờ biên tháng: tính theo giờ Việt Nam, lưu UTC.

## Chú giải thuật ngữ

- **bản ghi lệnh**: một dòng trong `orders`, gồm file, diện tích, số lượng và trạng thái.
- **bản giao**: một lần đẩy lệnh đã phát hành tới máy của nhân viên in.
- **chốt báo cáo**: tạo ảnh chụp tháng và chuyển lệnh Done sang Đã báo cáo.
- **Đã báo cáo**: trạng thái của lệnh đã nằm trong báo cáo tháng đã chốt.
- **lưu trữ**: ẩn lệnh khỏi danh sách và thống kê mà không xóa dữ liệu.
- **mốc giao**: một trong ba dấu đã gửi, đã nhận, đã xem.
- **reason catalog**: danh mục lý do do quản lý sửa, có seed mặc định.
