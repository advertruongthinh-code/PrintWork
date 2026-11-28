# Domain PrintWork

PrintWork là hệ thống quản lý lệnh sản xuất cho hoạt động in (tiếp nhận tệp từ Dropzone, điều phối máy in/vật liệu/gia công, đồng bộ tệp hai NAS, cập nhật tiến độ xưởng thời gian thực, chốt báo cáo tháng và thống kê sản lượng). Domain chốt ngày 2026-10-28, cập nhật ngày 2026-10-29 sau phiên brainstorm: mỗi lệnh một file, kích thước nhập tay, ba trạng thái, xóa trực tiếp, báo cáo tháng có mốc chốt.

## Người dùng và quyền

| Vai trò | Việc chính |
| --- | --- |
| Điều phối viên | Tạo, phát hành, sửa lệnh; đổi trạng thái; chốt báo cáo; xóa lệnh |
| Quản lý sản xuất | Sửa và đổi trạng thái, được bỏ qua nhập lý do; chốt báo cáo; xóa lệnh |
| Nhân viên in | Xem lệnh ở xưởng, mở đường dẫn file, đổi trạng thái |

Xác thực bằng tài khoản domain trên NAS qua Kerberos. Role lấy từ OU: `Administration Dept.` là quản lý sản xuất, `Office Dept.` là điều phối viên, `Production Dept.` là nhân viên in. OU khác bị từ chối, không có role mặc định.

Role được kiểm lại ở mỗi command, không chỉ lúc đăng nhập, vì quyền có thể đổi sau khi cấp token. Directory là nguồn sự thật; LDAP lỗi thì từ chối command.

Điều phối viên và nhân viên in phải chọn lý do khi đổi trạng thái rời Done hoặc sang Đã hủy. Quản lý sản xuất không phải nhập; hệ thống ghi `Quản lý sản xuất - <display_name>`. `display_name` lấy tại thời điểm tạo event và không cập nhật lại.

## Lệnh sản xuất

- Mỗi lệnh có khách hàng, đúng một nhân viên phụ trách, ngày nhận, đúng một file xuất in, chiều dài, chiều rộng, số lượng, máy in, vật liệu và các post-process.
- Người dùng nhập chiều dài và chiều rộng trước; số lượng, máy in, vật liệu chỉ mở sau khi hai trường này hợp lệ.
- Database lưu chiều dài và chiều rộng bằng mm; diện tích lưu bằng m², tính bằng `dài × rộng × số lượng / 1 000 000`, làm tròn 6 chữ số.
- Mỗi lệnh lưu hai đơn vị hiển thị riêng: một cho dài rộng (mm, cm, m) và một cho diện tích (mm², cm², m²).
- Máy in có chiều rộng tối đa; chiều dài không giới hạn vì dùng cuộn. Điều kiện vừa khổ là `min(dài, rộng) <= chiều rộng tối đa`, vì file xoay được.
- Máy in và vật liệu lọc lẫn nhau: chọn máy in thì chỉ hiện vật liệu máy đó in được; chọn vật liệu trước thì chỉ hiện máy in phù hợp khổ và in được vật liệu đó. Đổi kích thước làm máy in không còn vừa khổ thì báo lỗi tại field.
- Post-process là danh mục riêng, một lệnh chọn được nhiều mục.
- Không có component; mỗi lệnh một file. Không tách kích thước từ tên file, không đọc metadata.
- PrintWork không đọc nội dung hay metadata bên trong file (pixel, độ phân giải, dung lượng) để điền thông số đơn, nhưng theo dõi sự tồn tại của file trên thư mục `SanXuat` do từng máy cấu hình và tiếp nhận file từ Dropzone (riêng ảnh xem trước JPEG `<= 320 px` do sidecar cô lập tạo theo mục [Ảnh xem trước (Đợt 3)](#ảnh-xem-trước-đợt-3) bên dưới). Đường dẫn lưu tương đối so với gốc `SanXuat` (Văn phòng: `\\10.0.0.10\SanXuat`; Xưởng: `\\192.168.1.10\SanXuat`).
- Server kiểm hình dạng đường dẫn: tương đối, không chứa `..`, đúng ba đoạn, đuôi file thuộc allowlist.
- Phát hành bị chặn khi thiếu đường dẫn, chiều dài, chiều rộng hoặc số lượng; lỗi hiện tại field.
- Phát hành ghi `published_at`; không có revision, mỗi lệnh chỉ phát hành một lần.

## Trạng thái

- Ba trạng thái: Chưa hoàn thành, Hoàn thành, Đã hủy. Nháp là Chưa hoàn thành nhưng chưa có `published_at`, không phải trạng thái riêng.
- Lệnh nháp do nhân viên văn phòng tạo thì hệ thống điền chính người đó vào người phụ trách và không sửa được.
- Nháp sang Đã hủy: nhân viên văn phòng, không cần lý do.
- Chưa hoàn thành đã phát hành sang Hoàn thành: nhân viên in không cần lý do; role khác cần lý do, trừ quản lý.
- Hoàn thành về Chưa hoàn thành: nhân viên văn phòng, bắt buộc lý do, trừ quản lý.
- Chưa hoàn thành hoặc Hoàn thành sang Đã hủy: nhân viên văn phòng, bắt buộc lý do, trừ quản lý.
- Đã hủy là dead end: không chuyển đi đâu, không sửa, chỉ xóa.

## Sửa lệnh và version

- Nháp: sửa mọi trường trừ người phụ trách; không bắt lý do, không tạo version.
- Từ lúc phát hành: sửa mọi trường, bắt buộc lý do, trừ quản lý; hệ thống lưu `order_versions` trước khi ghi đè.
- Đã hủy: không sửa.

## Xóa lệnh

- Lệnh nháp chưa phát hành (`v0`, `file_version = 0`, `published_at IS NULL`): Quản lý sản xuất hoặc Điều phối viên có thể xóa trực tiếp (`DELETE /api/orders/{id}?expected_revision=N`) mà không cần lý do. Hệ thống xóa cứng khỏi `orders` (giải phóng tệp Dropzone đang gắn nếu có), giữ nguyên `order_sequences`, ghi nhật ký `deletion_audit_log` (ảnh chụp JSON chi tiết lệnh, `reason = NULL`) và phát sự kiện `order_deleted` chỉ tới Văn phòng.
- Lệnh đã phát hành (`v1+`) hoặc Đã hủy sau phát hành: chỉ nhân viên văn phòng xóa được; nhân viên in không có quyền; xóa bắt buộc lý do và giữ lại ảnh chụp báo cáo tháng đã chốt.

## Đóng sổ

- Quản lý và điều phối viên chọn khoảng tháng A đến B và đóng gói dữ liệu ra khỏi database chính.
- Gói là ZIP chứa `archive.sqlite`, `manifest.json` và checksum SHA-256 của `archive.sqlite`, lưu trong `Setup/PrintWork/backup/archive/`.
- Chỉ xóa dòng khỏi database chính sau khi gói được tạo và kiểm row count, checksum; lỗi giữa đường thì không xóa.
- Shell văn phòng mở gói để xem read-only: danh sách lệnh, chi tiết, sự kiện. Không sửa, không xóa.
- Gói không chứa file in, keytab hay ảnh.

## Báo cáo tháng

- Báo cáo tháng là ảnh chụp các lệnh Hoàn thành theo `done_at`; không đổi trạng thái lệnh.
- Người dùng văn phòng đặt lịch trong client settings; server tự chạy và tạo bản 1; có thể tạo bản sửa, bản cũ giữ nguyên.
- Mọi báo cáo và xuất số liệu ghi ngày giờ tạo, người tạo và loại: `auto`, `auto_revision`, hoặc `manual`.
- Có hai chế độ xem: lịch sử gồm mọi version của lệnh kèm lý do và người sửa; hiện tại chỉ dữ liệu mới nhất.
- Xuất số liệu thủ công chọn khoảng ngày A đến B, không đổi trạng thái, cũng có hai chế độ xem.
- Định dạng CSV UTF-8 có BOM và XLSX, mở được bằng LibreOffice.
- PrintWork xuất số liệu, không tính lương. Lương do quản lý tính dựa trên nhiều nguồn.

## Lý do

- Ba danh mục: lý do đổi trạng thái, lý do sửa lệnh, lý do xóa.
- PrintWork có seed mặc định nhà máy; quản lý sản xuất thêm, sửa, ẩn, đổi thứ tự và khôi phục mặc định.
- Một widget dùng chung: combo, mục "Khác" ở cuối, chọn thì hiện ô nhập tay.
- Event lưu cả mã và nhãn tại thời điểm dùng, để sửa danh mục sau không làm đổi lịch sử.

## Giao lệnh tới máy xưởng

- Mỗi máy client tự gửi định danh máy (`X-PrintWork-Device-Id`, lấy mặc định từ tên máy Windows) khi đăng nhập và đồng bộ; không yêu cầu nhân viên nhập khóa thiết bị hay mã thiết bị thủ công. Server bảo vệ tài khoản AD bằng giới hạn tần suất hai tầng trên RAM (`5` lần sai/tài khoản trong `15` phút và `20` lần sai/IP trong `15` phút).
- Bản giao đi tới mọi máy đang hoạt động của nhân viên phụ trách.
- Ba mốc: đã gửi, đã nhận, đã xem. Đã nhận là client xác nhận tự động; đã xem là khi nhân viên mở chi tiết.
- Đã nhận không phải bằng chứng người đã thấy; giao diện phải ghi rõ đây là trạng thái máy.
- Kênh đẩy là WebSocket, có fallback long-poll. Ping 25 giây để phân biệt máy offline với kết nối bị cắt.
- Máy offline thì bản giao nằm trong hàng đợi phía server và gửi bù khi nối lại; mỗi ack idempotent theo command ID.
- **Theo dõi đồng bộ file tại xưởng (Observer):** Client máy xưởng cấu hình đường dẫn thư mục máy in trên NAS xưởng (ví dụ `\\192.168.1.10\SanXuat\Taimes`) và dùng Observer (`FileSystemWatcher` kết hợp kiểm tra dự phòng định kỳ/khi có lệnh, bỏ qua file tạm `rsync`) để biết file in từ DS923+ đã đồng bộ về DS918+ hay chưa, hiển thị trạng thái `Chờ đồng bộ về DS918+` hoặc `File đã sẵn sàng`.

## Tiếp nhận file thiết kế (Dropzone)

- Nhân viên thiết kế không có vai trò đăng nhập trong PrintWork và không có quyền ghi trực tiếp vào `SanXuat`, nhằm tách hoàn toàn khỏi khâu điều phối lệnh sản xuất.
- Thiết kế đặt file xuất in vào chia sẻ SMB `XuatFile` trên `DS923+` và tự quản lý, tự dọn dẹp thư mục này. PrintWork **không bao giờ xóa file gốc trong `XuatFile`**.
- Quản lý và Điều phối viên duyệt trên SMB rồi **kéo thả nhiều file cùng lúc** vào ngăn Dropzone hoặc **nhấn để mở hộp thoại chọn nhiều file** từ `XuatFile` (hỗ trợ UNC lẫn ổ đĩa ánh xạ; chặn `#recycle`, `@eaDir` và file tạm).
- Khay chờ Dropzone lưu danh sách dùng chung trên máy chủ và theo dõi tình trạng từng file (`Sẵn sàng`, `Đang ghi`, `Đã gắn nháp`, `Tồn quá 7 ngày`, `Không tìm thấy nữa`). Khi phát hành hoặc thay file, server `FICLONE` bản in vào `SanXuat/<YYYY-MM-DD>/` và gỡ mục khỏi khay chờ.
- Giao diện Dropzone hỗ trợ hai chế độ xem `Chi tiết` (`Details`) và `Nội dung` (`Content`), chọn nhiều kiểu Explorer (`Ctrl+A`, giữ vùng chọn khi chuột phải), xác nhận khi thao tác `> 5` tệp, chặn tạo nháp quá `100` tệp mỗi lượt và tự chia đoạn `<= 100` tệp khi gỡ khỏi khay chờ.

## Ảnh xem trước (Đợt 3)

- Dropzone và chi tiết lệnh dùng JPEG sRGB có cạnh dài tối đa 320 px. Thiết kế hỗ trợ TIFF, PDF, JPEG, PNG và WebP. TIFF CMYK hoặc CMYK+Alpha dưới 4 GB có thể dùng đường đọc rút gọn nếu bố cục dải phù hợp.
- Xưởng chỉ xem ảnh của bản lệnh đã phát hành và được giao cho người đang đăng nhập. Ảnh gắn với thế hệ tệp nguồn. Khi ảnh chưa sẵn sàng, thao tác trên lệnh và việc mở đường dẫn tệp vẫn hoạt động. [Thiết kế dịch vụ ảnh xem trước](designs/printwork-v1x-ux-overhaul.md#phân-hệ-1-dịch-vụ-ảnh-xem-trước-cô-lập-printwork-thumbs-trên-ds923)

## Sửa lệnh

- Trước phát hành: điều phối viên sửa tự do, không bắt lý do.
- Sau phát hành, trước báo cáo: sửa nội dung kèm lý do; quản lý sản xuất được hệ thống ghi lý do.
- File in bị dọn định kỳ nên đường dẫn có thể chết. Đó là bình thường, không phải lý do xóa lệnh.

## Hạ tầng

| Thành phần | Vai trò |
| --- | --- |
| PrintWork Server trên DS923+ | Docker container (Rust `axum` + SQLite WAL), xác thực qua Synology Directory Server, quản lý Dropzone, polling trạng thái đồng bộ `DS918+` mỗi 15 giây |
| DS918+ tại xưởng | Đang vận hành: gia nhập domain DS923+ qua Tailscale, đồng bộ `SanXuat` từ DS923+ qua `rsync`, phục vụ máy xưởng qua SMB (`192.168.1.10`); không chạy PrintWork, không giữ database |
| Client | C# WPF (`.NET Framework 4.8`) qua HTTPS/WebSocket tới server DS923+; mở và theo dõi file qua SMB trên LAN cục bộ; **0 máy trạm văn phòng/xưởng cài Tailscale** (chỉ 2 NAS và máy dev có Tailscale) |

- Database SQLite nằm trong `Setup/PrintWork/data`, loại khỏi ShareSync; WAL và SHM không để công cụ đồng bộ chạm vào.
- Script DSM chạy `sqlite3 .backup` ra `Setup/PrintWork/backup` hằng ngày, giữ 14 bản; Hyper Backup chép thư mục này lên Google Drive. Không có job backup trong app.
- Bản ngoài không chứa keytab; phục hồi phải tạo lại keytab và đăng nhập thử.
- **Vùng mạng cố định (Wave 7):** Server phân tách 3 listener/vùng mạng (`office_lan`, `workshop_lan` qua cổng riêng có kiểm tra peer Tailscale của DS918+, và `external_internet` qua Cloudflare Tunnel `127.0.0.1:8081`). Vai trò `operator` chỉ được phép truy cập từ `workshop_lan` (trả `403 network_zone_forbidden` nếu đi qua vùng khác, client tự dò lại route xưởng và giữ nguyên hàng đợi offline/phiên DPAPI); chỉ Quản lý sản xuất xem được vùng mạng nguồn và `admin_audit_log`.

## Ứng dụng desktop

Một gói **Portable duy nhất (`PrintWork-Portable-<ver>-x64.zip`)** giải nén chạy thẳng trên **Windows 11, Windows 10 và Windows 7 (x64)** không cần cài đặt (tương thích ngược Windows 7 SP1 cho máy xưởng; hỗ trợ High-DPI cho màn hình văn phòng Win 10/11; lưu cấu hình và log tại `%LOCALAPPDATA%\PrintWork`).

- Sau đăng nhập, client chọn shell theo role: quản lý và điều phối viên vào shell văn phòng, nhân viên in vào shell xưởng.
- Shell văn phòng: tạo và phát hành lệnh, xem lịch sử, chốt báo cáo, export, Settings.
- Shell xưởng: danh sách lệnh, chi tiết, mở đường dẫn, đổi trạng thái.
- Chạy ẩn dưới khay, giữ WebSocket; bật tắt thông báo theo máy.
- **Kiểm tra cập nhật phiên bản mới:** client gọi `GET /api/version` khi khởi động, định kỳ và khi người dùng bấm kiểm tra trong Settings; server trả `latest_version`, `min_supported_version`, `download_url`, `sha256`, `signature`, `release_notes`. Dưới `min_supported_version` thì bắt buộc cập nhật (khóa thao tác ghi); còn lại chỉ nhắc mềm để không gián đoạn in ấn. Luôn kiểm khớp `SHA-256` và chữ ký `RSA-SHA256` trước khi giải nén gói Portable `.zip` mới, thay thế tệp trong thư mục đang chạy và khởi động lại; không ép khởi động lại máy xưởng đang chạy RIP.
- Một phiên bản chạy tại một thời điểm; mở lần hai thì đưa cửa sổ cũ lên.
- Người dùng có thể ẩn/hiện cột trên các bảng công việc (schema v3 trong `ui_prefs.json`, khóa bảo vệ các cột định danh và cột phục vụ thêm nhanh khi hàng thêm nhanh đang mở; chỉ Quản lý sản xuất thấy các cột nguồn vùng mạng).

## Ngoài scope

- Đọc metadata từ file: pixel, resolution, dung lượng.
- Hư hao, waste attribution, tốc độ máy in, warm-up.
- Nhiều file trong một lệnh, bảng component.
- Công thức m², đơn vị mm, cm, tách kích thước từ tên file.
- RIP, PRN/TPF, log ingestion từ PrintExp hoặc PMS.
- AI, RAG, gợi ý merge, raster placement.
- Tính lương, chấm công, anti-fraud.
- Timeline, queue, chen đơn, scheduler.
- Dashboard tổng hợp toàn hệ thống đa kỳ; tab Danh mục & Thống kê của Shell Văn phòng xếp hạng tổ hợp máy in, vật liệu và gia công từ các lệnh hoàn thành trong tháng đã tải theo [thiết kế client](designs/client-ux-upgrade.md). Tab Báo cáo tháng có thẻ KPI và 2 biểu đồ cột ngang tổng hợp phía client theo thợ in và máy in từ dữ liệu tháng đang mở (không thay đổi hợp đồng API).

## Quyết định còn mở


## Chú giải thuật ngữ

- **bản ghi lệnh**: một dòng trong `orders`, gồm file, diện tích, số lượng và trạng thái.
- **bản giao**: một lần đẩy lệnh đã phát hành tới máy của nhân viên in.
- **phiên bản báo cáo**: mỗi lần lập hoặc cập nhật báo cáo tháng tạo một bản mới, bản cũ giữ nguyên.
- **đóng sổ**: gói dữ liệu một khoảng tháng ra khỏi database chính, mở lại để xem read-only.
- **xóa hẳn**: xóa lệnh và event khỏi database; ảnh chụp báo cáo đã chốt vẫn còn.
- **mốc giao**: một trong ba dấu đã gửi, đã nhận, đã xem.
- **reason catalog**: danh mục lý do do quản lý sửa, có seed mặc định.









