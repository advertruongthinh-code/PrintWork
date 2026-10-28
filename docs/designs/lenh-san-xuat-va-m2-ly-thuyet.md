# Lệnh sản xuất và m² lý thuyết

*   **Author:** DSH (agent)
*   **Status:** Draft
*   **Date:** 2026-10-28

--------------------------------------------------------------------------------

## Overview

PrintWork ghi lệnh in thành một bản ghi dùng chung giữa văn phòng và xưởng, kèm m² lý thuyết tính từ kích thước và số lượng. Bản ghi này thay cho chuỗi Zalo cộng trí nhớ của người nhận, vốn không để lại bản ghi có cấu trúc nào.

Phạm vi slice 1 là một đường chạy thật giữa hai máy: văn phòng tạo lệnh có nhiều component với kích thước và số lượng thật, thấy m² ngay khi nhập, phát hành khi mọi component đã có kích thước, số lượng và đường dẫn file. Lệnh tới máy xưởng qua internet, nhân viên in mở chi tiết lệnh, đổi trạng thái lệnh, và văn phòng thấy trạng thái mới cùng lịch sử còn nguyên sau khi khởi động lại server.

## The Problem

Hôm nay chưa có phần mềm nào quản lý lệnh in. Điều phối viên nhắn Zalo hoặc gọi điện xuống xưởng; xưởng vào Synology Drive hoặc trang web của Synology để lấy file trên NAS. Kết quả là:

*   Không có bản ghi lệnh. Muốn biết tháng trước in những gì phải dựng lại từ tin nhắn và trí nhớ.
*   Không ai cộng m². Con số diện tích in chỉ tồn tại nếu có người ngồi tính tay, và không gắn được với lệnh nào.
*   Không ai biết lệnh nào xong. Trạng thái nằm trong đầu nhân viên in.
*   File nằm rải trong `SanXuat` theo nhóm và ngày, có worker dọn định kỳ hai tuần một lần, nên đường dẫn cũ sẽ chết.

Zalo đã gửi được nội dung lệnh xuống xưởng. Cái thiếu không phải kênh truyền mà là bản ghi.

Giải pháp đề xuất là một bản ghi lệnh dùng chung, có component, kích thước, số lượng và m² lý thuyết, thay cho tin nhắn.

## Goals

*   **Bản ghi lệnh có địa chỉ.** Mỗi lệnh có mã, khách hàng, nhân viên phụ trách, ngày nhận, và 1..N component. Mở lại sau nhiều tháng vẫn đọc được.
*   **m² đúng, không mơ hồ, đổi được đơn vị.** Một công thức duy nhất, tính trên số nguyên, không dùng số thực, làm tròn đúng một lần khi hiển thị. mm là đơn vị chuẩn lưu trong database. Dimension nhập hoặc tách bằng mm, cm hoặc m, và cả hai chiều trong một component phải cùng một đơn vị. Diện tích hiển thị bằng mm², cm² hoặc m², độc lập với đơn vị nhập. Server là nguồn sự thật của con số; client chỉ tính preview.
*   **Phát hành có điều kiện.** Lệnh không phát hành được khi còn component thiếu kích thước, số lượng hoặc đường dẫn; m² được tính lại trước khi phát hành, và lỗi hiện đúng tại field. PrintWork không kiểm tra đường dẫn có tồn tại hay không.
*   **Lệnh tới được máy xưởng.** Máy xưởng đang mở app nhận lệnh dưới 5 giây; máy offline thì lệnh nằm trong hàng đợi và được gửi bù khi nối lại, không mất.
*   **Ba mốc giao nhìn thấy được.** Văn phòng phân biệt được đã gửi, đã nhận, và đã xem, trong đó "đã xem" là khi nhân viên in mở chi tiết lệnh.
*   **Trạng thái chạy ngược về.** Nhân viên in đổi trạng thái lệnh, văn phòng thấy trạng thái mới và lịch sử thay đổi, kể cả sau khi server khởi động lại.
*   **Báo cáo tháng cho lương.** Cuối tháng, điều phối viên hoặc quản lý xuất bảng diện tích in theo từng nhân viên trong tháng, dạng CSV UTF-8 và XLSX để LibreOffice mở được, làm căn cứ tính lương.
*   **Chạy được ở điều kiện thật.** Từ máy Windows 7 ở xưởng, qua internet, đăng nhập bằng tài khoản domain.

## Non-Goals

*   Không đọc metadata từ file. Kích thước tách từ tên file xuất in, hoặc do người dùng nhập.
*   Không mở, không tải, không kiểm tra file in. Chỉ giữ đường dẫn tương đối.
*   Không kiểm tra đường dẫn có tồn tại hay không, ở bất kỳ bước nào.
*   Không có trạng thái riêng cho từng component.
*   Không sửa nội dung lệnh sau phát hành ở slice 1; việc này thuộc task P1.
*   Không làm dashboard và biểu đồ. Báo cáo tháng dạng bảng và export nằm trong slice 1, không mở rộng thành dashboard.
*   Không làm archive, ArchiveCatalog, Archive Viewer.
*   Không làm chat, bình luận, thông báo ra ngoài app.
*   Không làm hàng đợi offline dài hạn; chỉ cần command idempotent và hàng đợi gửi bù của server.
*   Không giải bài đóng port ở mạng văn phòng trong slice 1; chỉ giữ địa chỉ server ở dạng cấu hình được.

## Open Questions

*   **Tài khoản Google Drive đích:** chưa xác định tài khoản và quyền của Hyper Backup. Đây là việc của Lô 1, không phải quyết định thiết kế.
*   **Danh sách OU đầy đủ:** mới xác nhận OU của `In01`; cần đọc đủ ba OU và một tài khoản mỗi OU trước khi map role.

## Critical User Journeys (CUJs)

### CUJ 1: Điều phối viên tạo và phát hành lệnh

*   **Given**: user thuộc `OU=Office Dept.` đăng nhập được, server chạy, chứng chỉ của hostname hợp lệ.
*   **When**: tạo lệnh, thêm hai file, nhập dimension và quantity khác nhau, bấm phát hành.
*   **Then**: m² hiện đúng công thức đã chốt; lệnh có `published_at` và revision 1; máy xưởng nhận lệnh dưới 5 giây.

### CUJ 2: Nhân viên in nhận và đổi trạng thái

*   **Given**: máy Windows 7 mở app, user thuộc `OU=Production Dept.` đăng nhập được.
*   **When**: mở chi tiết lệnh, in, bấm Done.
*   **Then**: văn phòng thấy trạng thái Done và event tương ứng; ba mốc giao của revision hiện tại có đủ; sau khi khởi động lại server, lịch sử vẫn còn.

### CUJ 3: Máy xưởng offline đúng lúc phát hành

*   **Given**: app xưởng đang đóng hoặc mất mạng.
*   **When**: điều phối viên phát hành lệnh; sau đó máy xưởng mở lại.
*   **Then**: lệnh không mất, được đẩy bù khi kết nối lại, và chỉ có một bản ghi ack cho mỗi mốc.

### CUJ 4: Đăng nhập từ phòng ban không có quyền

*   **Given**: user thuộc `OU=Design Dept.`, không có trong ánh xạ OU sang role.
*   **When**: đăng nhập.
*   **Then**: bị từ chối, không cấp token, lý do ghi log nhưng không tiết lộ thông tin tài khoản.

### CUJ 5: Mở lệnh cũ sau khi file đã bị dọn

*   **Given**: lệnh đã phát hành từ lâu, file trong `SanXuat` đã bị worker dọn.
*   **When**: mở lệnh.
*   **Then**: app vẫn hiện lệnh, component, dimension và m²; đường dẫn cũ vẫn hiển thị, không báo lỗi và không kiểm tra file.

## Technical Plan (Architecture)

```text
[PrintWork Client]  Qt 5.15 Widgets, một bộ cài
        |  HTTPS (REST)  + WSS
        v
DSM reverse proxy (443, chứng chỉ wildcard)
        |
        v
Container: printwork-server (Rust, axum)
    |            |             |
SQLite        KDC 88        LDAP 389 (GSSAPI)
/data         (NAS)         (NAS)
```

### Client

*   Một bộ cài duy nhất `PrintWork Client` bằng Qt 5.15 Widgets, cùng REST và WebSocket, cùng màn hình đăng nhập, cùng cách hiển thị m².
*   Sau đăng nhập, server trả role; client chọn shell theo role, không cho người dùng chọn tay. `manager` và `coordinator` vào shell văn phòng, `operator` vào shell xưởng.
*   **Shell văn phòng:** tạo và sửa lệnh, nhập hoặc tách kích thước, xem m² khi nhập, phát hành, xem lịch sử trạng thái và ba mốc giao, báo cáo tháng và export CSV, XLSX, màn hình Settings cho quản lý.
*   **Shell xưởng:** nhận danh sách lệnh, mở chi tiết, mở đường dẫn file, đổi trạng thái, gửi ack đã nhận và đã xem. Không hiện tạo lệnh, báo cáo hay Settings.
*   Quyền do server quyết theo OU; giao diện chỉ ẩn nút, gọi thẳng API vẫn bị từ chối.
*   **Chạy ẩn:** đóng cửa sổ thì app thu xuống khay hệ thống, không thoát; menu khay có mở cửa sổ, trạng thái kết nối, kiểm tra cập nhật, thoát hẳn. Chạy ẩn vẫn giữ WebSocket để nhận lệnh trong 5 giây.
*   **Thông báo:** bật tắt được trong Preferences của từng máy; khi bật, lệnh mới và lệnh đổi trạng thái hiện balloon qua `QSystemTrayIcon`; khi tắt, chỉ cập nhật danh sách, không hiện balloon.
*   **Kiểm tra cập nhật:** tự kiểm tra khi khởi động và theo nút trong menu khay; gọi `GET /api/version`, so với phiên bản đang chạy. Bản mới hơn thì hiện hộp thoại kèm link tải; thấp hơn `min_version` thì chặn đăng nhập.
*   **Preferences từng máy:** chạy ẩn khi đóng cửa sổ, bật thông báo, tự kiểm tra cập nhật, đơn vị diện tích mặc định; lưu bằng `QSettings`, không đồng bộ lên server.

### Prerequisites (spike bước 0)

*   Container Manager 24.0.2 đã cài và Docker server 24.0.2 chạy được. Ngưỡng RAM để chạy: khả dụng tối thiểu 800 MiB sau khi bật container; đo được 1 933 MiB, nên ngưỡng này đã đạt. Container chạy được với `--memory=256m`.
*   `Setup/PrintWork` có `data`, `backup`, `config`; `Setup` chưa bật Team Folder. Quyền trên `PrintWork` phải siết trước khi chạy thật.
*   Image mục tiêu dưới 150 MB.
*   Đo handshake TLS từ đúng máy Windows 7; nếu thiếu CA thì bundle ISRG Root X1 vào client. Đây là phép đo còn thiếu.
*   Bind GSSAPI đã chứng minh: keytab quyền 600, `kinit` bằng keytab, đọc đúng DN của `In01` với SASL SSF 256 và LDAP result 0.
*   Đăng nhập thật còn phải đo: bật lại `printwork-svc`, AS-REQ bằng mật khẩu người dùng từ Rust, rồi bind GSSAPI đọc DN. Đây là phép đo còn thiếu của Lô 1.
*   Keytab production phải tạo lại sau khi thử, lưu quyền 600, mount read-only, và có lịch xoay khóa 6 tháng: dừng container, export keytab mới, thay file, khởi động lại.
*   WebSocket đã chứng minh qua reverse proxy: echo 457 ms, idle timeout 60 giây, ping 25 giây giữ kết nối qua 100 giây.
*   Môi trường: volume còn 899 GB; chứng chỉ wildcard phủ `printwork.nas-adver-tt-hq.synology.me`, hạn 14/01/2027; chrony lệch NTP dưới 1 ms; Telnet còn lắng nghe cổng 23.

### Xác thực và phân quyền

1.  Client gửi `POST /api/login` với username và password qua TLS.
2.  Server gửi AS-REQ tới KDC bằng mật khẩu người dùng để xác thực, giữ TGT trong bộ nhớ. Không lưu mật khẩu.
3.  Server bind LDAP bằng GSSAPI với service account `printwork-svc` và keytab của nó, tìm user theo `sAMAccountName`, lấy `distinguishedName`.
4.  Server lấy OU đầu tiên trong DN và ánh xạ sang role theo cấu hình. Không khớp OU nào thì từ chối, không có role mặc định.
5.  Server cấp session token ngẫu nhiên, lưu hash trong bảng `sessions` kèm role và hạn. Client dùng token cho REST và WebSocket.
6.  Mỗi command tra lại OU của user khi `role_checked_at` cũ hơn 60 giây, rồi cập nhật `sessions.role`. Directory là nguồn sự thật: role mới không khớp OU nào thì từ chối, LDAP lỗi khi tra lại thì từ chối command với 503 và không dùng role cũ. Route đọc và WebSocket dùng role đã kiểm trong 60 giây gần nhất.

Ràng buộc bổ sung:

*   Keytab của `printwork-svc` lưu tại `/config/printwork.keytab`, quyền `600`, mount read-only vào container; xoay khóa định kỳ.
*   Đã chứng minh ngày 29/10/2026: bind GSSAPI bằng keytab của `printwork-svc` đọc được DN `CN=Nguyễn Quang Thoại,OU=Production Dept.,OU=BENTRE,DC=adver-tt,DC=local`, SASL SSF 256, LDAP result 0.
*   `ldapsearch` trên chính NAS thiếu module SASL GSSAPI nên không dùng được; server dùng thư viện trong container, và image phải có `libsasl2-modules-gssapi-mit` cùng `krb5` nếu cần chẩn đoán.
*   NTLM qua SMB xác thực được mật khẩu nhưng không đọc được DN, nên chỉ là dự phòng cho bước xác thực, không thay thế bước đọc OU.
*   Server chạy trên NAS nên dùng chung đồng hồ với KDC; đồng hồ máy Windows 7 không tham gia vào xác thực vì client chỉ gửi mật khẩu qua TLS.

Ánh xạ OU mặc định: `Administration Dept.` là `manager`, `Office Dept.` là `coordinator`, `Production Dept.` là `operator`; OU khác bị từ chối.

### Mô hình dữ liệu

SQLite, một file, WAL. Mọi thời điểm ghi bằng số nguyên milli-giây UTC.

*   `orders(id, code, customer, assignee_username, assignee_display_name, received_at, published_at, revision, status, completed_at, cancelled_at, updated_seq, created_at)`
*   `components(id, order_id, machine, material, width_mm, length_mm, dimension_unit, dimension_source, dimension_reason, quantity, post_print, file_rel_path, path_created_at, delivery_at)`
*   `commands(id, command_id UNIQUE, order_id, order_code, type, payload_json, actor, applied_at, result)`; `order_id` thành null sau khi lệnh bị xóa, `order_code` giữ bản sao mã lệnh.
*   `status_events(id, order_id, revision, from_status, to_status, expected_status, reason, reason_source, actor, actor_display_name, occurred_at, source, command_id UNIQUE)`
*   `order_events(id, order_id, revision, before_json, after_json, reason, actor, occurred_at, command_id UNIQUE)`
*   `delivery_events(id, order_id, revision, device_id, delivery_seq, milestone, occurred_at, last_sent_at, command_id)`
*   `devices(id, username, name, last_seen_at, last_acked_seq)`
*   `sessions(token_hash, username, role, role_checked_at, expires_at)`
*   `settings(key, value, updated_at, updated_by)`
*   `schema_migrations(version, applied_at)`

`delivery_events` duy nhất theo `(order_id, revision, device_id, milestone)` và không đặt unique trên `command_id`: một lần phát hành ghi nhiều dòng `sent`, cùng command nhưng khác thiết bị. Ack mang `command_id` riêng nên retry ack vẫn bị chặn bởi khóa bốn cột.

Khóa ngoại từ `components`, `status_events`, `order_events`, `delivery_events` sang `orders(id)` có `ON DELETE CASCADE`. `commands` không cascade: `commands.order_id` tham chiếu `orders(id)` với `ON DELETE SET NULL`, nên xóa lệnh vẫn giữ dấu vết command. SQLite mặc định tắt kiểm khóa ngoại, nên mỗi kết nối phải mở với `PRAGMA foreign_keys = ON`; thiếu bước này thì CASCADE và SET NULL không chạy. mm là đơn vị chuẩn trong database: `width_mm` và `length_mm` là số nguyên mm, nên 560 mm lưu là `560` và 56,5 cm cũng lưu là `565`. Giá trị lẻ hơn 1 mm bị từ chối tại field. Không có cột m²; m² suy ra khi đọc.

### Trạng thái lệnh

*   Cột `status` chỉ nhận ba giá trị: `not_started`, `done`, `cancelled`.
*   Draft và Published không phải trạng thái. Chúng là mốc `published_at` null hay khác null.

| Từ | Sang | Ai được làm | Reason |
| --- | --- | --- | --- |
| `not_started` | `done` | operator, coordinator, manager | Không bắt buộc |
| `done` | `not_started` | operator, coordinator, manager | Bắt buộc, trừ manager |
| `not_started` | `cancelled` | operator, coordinator, manager | Bắt buộc, trừ manager |
| `done` | `cancelled` | operator, coordinator, manager | Bắt buộc, trừ manager |
| `cancelled` | `not_started` | operator, coordinator, manager | Bắt buộc, trừ manager |
| `cancelled` | `done` | không ai | Bị cấm, phải qua `not_started` |

*   Chỉ chuyển sang `done` khi `published_at` khác null; lệnh chưa phát hành bị từ chối với 409, nên không tồn tại `done` cộng Draft.
*   Manager không nhập reason; hệ thống ghi `Quản lý sản xuất sửa - <display_name>`.
*   `completed_at` ghi khi vào `done`, `cancelled_at` ghi khi vào `cancelled`; cả hai xóa khi quay lại `not_started`.
*   Mỗi lần chuyển ghi một `status_events`; `expected_status` được kiểm trước khi ghi và lưu lại trong event.

### Command, chống trùng và xóa

*   Mọi thay đổi nghiệp vụ đi qua `POST /api/commands` với `command_id`, `type`, `expected_revision`, `expected_status`, `payload`.
*   Các route ghi đều là command với `type` cụ thể: `create_order`, `update_component`, `publish_order`, `change_status`, `delete_order`. Route thân thiện như `POST /api/orders` hay `POST /api/orders/{id}/publish` chỉ đặt tên cho cùng command, không có đường ghi riêng.
*   Ngoại lệ hạ tầng được phép ghi ngoài `/api/commands`: đăng nhập và tra lại OU ghi `sessions`, xóa lệnh ghi `audit.log`, và migration ghi schema khi khởi động. Các route còn lại chỉ đọc.
*   `commands` quyết định idempotency: mỗi `command_id` một dòng. Các bảng event cũng có `command_id` với unique index riêng để một command không sinh hai event cùng loại, nhưng tra cứu trùng dựa vào `commands`.
*   Một luồng ghi duy nhất trong tiến trình nhận command qua kênh nội bộ. Mỗi kết nối SQLite mở với `busy_timeout` 5 giây, `journal_mode=WAL` và `foreign_keys=ON`.
*   Command không khớp `expected_revision` hoặc `expected_status` bị từ chối với mã 409 kèm trạng thái và revision hiện tại.
*   Chỉ xóa được khi `status = cancelled`, hoặc khi `status = not_started` và `published_at` null. Lệnh `done` và lệnh đã phát hành nhưng chưa hủy không xóa được trong slice 1; archive là việc của giai đoạn sau.
*   Xóa lệnh xóa cascade component và toàn bộ event của lệnh đó. Dòng `commands` được giữ lại làm dấu vết.
*   Mỗi lần xóa ghi thêm một dòng vào `/data/audit.log` gồm actor, `order_id`, trạng thái lúc xóa, số component và tổng m², giữ 90 ngày.

### Giao lệnh

*   Trong slice 1, `revision` chỉ đi từ 0 lên 1 khi phát hành. Việc tăng revision do sửa nội dung là thiết kế dành cho P1, chưa triển khai.
*   Slice 1 không bao giờ tăng `revision` quá 1. Bảng giao dùng `revision` chỉ để chống trùng, không phải để chuẩn bị cho tính năng chưa làm.
*   Server cấp `delivery_seq` tăng dần cho từng thiết bị và ghi `sent` khi gói đã vào socket; `delivered` ghi khi nhận ack tự động; `seen` ghi khi nhận ack mở chi tiết.
*   Mỗi mốc là một dòng `delivery_events`, duy nhất theo `(order_id, revision, device_id, milestone)`; trạng thái hiện tại là mốc mới nhất theo `delivery_seq`.
*   Đẩy lại không tạo dòng thứ hai: `sent` ghi lần đầu, các lần đẩy lại cập nhật `last_sent_at`, nên `delivery_seq` không bao giờ lùi.
*   `sent` chỉ là dấu thử. Khi client nối lại, server đẩy lại mọi lệnh có revision hiện tại chưa có `delivered`, nên ghi `sent` rồi mất socket không làm mất lệnh.
*   Client gửi `resume` kèm `last_acked_seq`; server đẩy bù từ số đó.
*   Ack mang `command_id`, `order_id`, `revision`, `milestone`. Ack trùng bị chặn bởi unique index; ack có revision cũ hơn bị bỏ qua và ghi log.

### Kênh WebSocket

*   Client nối `wss://<host>/ws` với token trong header `Authorization`.
*   Server gửi `hello` kèm `last_delivery_seq`; client gửi `resume` kèm `last_acked_seq`.
*   Message: `order`, `status`, `ack`, `ping`, `pong`, `error`.
*   `status` là message server đẩy tới mọi client office đang mở khi trạng thái lệnh đổi; office cũng tải lịch sử qua `GET /api/orders/{id}/events`.
*   Ping mỗi 25 giây; client coi như mất kết nối khi quá một chu kỳ ping không có phản hồi và nối lại với backoff. Đo ngày 29/10: proxy cắt kết nối rỗng sau đúng 60 giây, còn ping 25 giây giữ kết nối sống qua 100 giây.
*   Nối lại dùng cùng token còn hạn; token hết hạn thì về màn hình đăng nhập.
*   Nếu proxy không nâng cấp được WebSocket, client chuyển sang long-poll `GET /api/orders?updated_after=<seq>` mỗi 5 giây, dùng `orders.updated_seq`. Mỗi lần poll trả về lệnh kèm event trạng thái, và server ghi `sent` cho thiết bị gọi. Không có socket thì `delivered` và `seen` vẫn ghi qua ack như thường. Đo ngày 29/10 xác nhận WebSocket chạy, nên long-poll chỉ là đường dự phòng.

### Đơn vị và m² lý thuyết

*   mm là đơn vị chuẩn trong database: `width_mm` và `length_mm` là số nguyên mm, `quantity` là số nguyên. Mỗi component lưu `dimension_unit` để mở lại hiện đúng đơn vị đã nhập.
*   Hai chiều trong một component bắt buộc cùng đơn vị; server từ chối nếu lệch.
*   Quy đổi khi nhập: mm giữ nguyên, cm nhân 10, m nhân 1 000. Kết quả không phải số nguyên mm bị từ chối tại field, không tự làm tròn.
*   Dimension lấy từ hai nguồn: tách từ tên file xuất in theo mẫu trong ngoặc, ví dụ `(560x222mm)` hoặc `(56x22,2cm)`, hoặc do người dùng nhập. Người dùng sửa được giá trị tách ra trước khi phát hành.
*   `dimension_source` là `extracted` hoặc `manual`. Khi phải nhập tay, giao diện hiện cảnh báo và bắt buộc nhập `dimension_reason` với điều phối viên; quản lý sản xuất được bỏ qua và hệ thống ghi `Quản lý sản xuất sửa - <display_name>`. Lý do lưu ở cột `dimension_reason` của `components`, không ghi sang bảng khác. Cảnh báo không chặn phát hành.
*   Gọi `S = Σ(width_mm × length_mm × quantity)`, tính bằng `i128`, đơn vị mm². m² = `S / 1 000 000`, cm² = `S / 100`, mm² = `S`.
*   Người dùng chọn đơn vị diện tích mm², cm² hoặc m², độc lập với đơn vị nhập. Số chữ số thập phân chọn từ 0 đến 6, mặc định 4. Làm tròn nửa lên đúng một lần trên tổng `S`, tại bước hiển thị hoặc export.
*   Server là nguồn sự thật của con số. Client tính preview cùng công thức để hiện ngay khi nhập; khi hai bên lệch, client hiện giá trị của server và ghi cảnh báo; lệch lặp lại là lỗi phải sửa, không phải trạng thái bình thường.
*   Hai implementation là lựa chọn có chủ đích: `m2-core` cho server, `apps/client/src/m2.cpp` cho client, cùng đọc `contracts/m2_vectors.json`. CI chạy cả hai trên cùng bộ vector và lệch là build fail. Preview đo trên máy xưởng, mục tiêu dưới 50 ms cho 20 component.
*   Ví dụ 560 × 222 mm, quantity 3: `S = 372 960` mm², m² `0,3730`, cm² `3 729,6000`, mm² `372 960,0000`.
*   Test vector vàng là một file JSON dùng chung cho Rust và C++, mỗi dòng gồm đơn vị nhập, giá trị nhập, đơn vị diện tích, số chữ số và kết quả mong đợi, có cả ca nhiều component và ca làm tròn đúng biên nửa.

### Đường dẫn file

*   Client lưu gốc cấu hình riêng theo máy. Server không biết gốc, chỉ nhận đường dẫn tương đối.
*   Client bảo đảm file được chọn nằm dưới gốc cấu hình. Server không biết gốc nên chỉ kiểm hình dạng tương đối và chặn `..`; đây là cách diễn giải rule "nằm dưới gốc" của domain.
*   Server kiểm lúc lưu: đúng ba đoạn `<nhóm>\<ngày>\<file>`, không chứa `..`, ngày khớp `^\d{1,2}\.\d{1,2}\.\d{4}$`, đuôi file thuộc allowlist.
*   Allowlist đọc từ file cấu hình lúc khởi động, mặc định `tif, tiff, png, jpg, jpeg`; muốn nhận PDF hoặc SVG phải thêm vào cấu hình và restart container.
*   PrintWork không kiểm tra đường dẫn có tồn tại hay không, không mở file, không tải file. Component lưu `path_created_at` để giao diện hiện tuổi đường dẫn và cảnh báo khi lệnh cũ hơn 14 ngày.

### Cấu hình và triển khai

*   File TOML trong container: `listen`, `db_path`, `backup_dir`, `realm`, `kdc`, `base_dn`, `ou_role_map`, `allowed_extensions`, `session_ttl_minutes`, `ws_ping_seconds`, `log_level`.
*   Image hai tầng: build bằng `rust:slim`; runtime `debian:bookworm-slim` cộng `libkrb5`, `libsasl2`, `libsasl2-modules-gssapi-mit`, `ca-certificates`. Gói `krb5-user` chỉ cần khi chẩn đoán tay.
*   Container Manager trên DS923+, dùng `Setup/PrintWork` với ba thư mục con `data`, `backup`, `config`, mount thành `/data`, `/backup`, `/config` trong container; `Setup` phải bị loại khỏi ShareSync và quyền trên `PrintWork` phải siết. Container chạy với `--memory=512m` và health check mỗi phút; đã chứng minh chạy được với 256m, còn mức 512m sẽ đo lại khi có server.
*   Reverse proxy DSM: `printwork.nas-adver-tt-hq.synology.me` → `http://127.0.0.1:8080`, bật WebSocket, dùng chứng chỉ wildcard hiện có.
*   Container restart policy `unless-stopped`; health check gọi `/healthz`.
*   Container chỉ bind `127.0.0.1:8080`, không bind ra ngoài.
*   Nhắc gia hạn chứng chỉ trước 30 ngày; chứng chỉ hiện hết hạn 14/01/2027 và wildcard đã phủ `printwork.nas-adver-tt-hq.synology.me`. Nếu handshake từ Windows 7 thất bại, bundle ISRG Root X1 vào client.
*   Hyper Backup trên NAS sao lưu thư mục `/backup` lên Google Drive, chạy hằng ngày sau khi dump xong; RPO 24 giờ chỉ giữ khi dump thành công, nếu thiếu bản dump của ngày thì Hyper Backup bỏ qua và cảnh báo. Bản ngoài chỉ gồm database dump, `printwork.toml` và `audit.log`, không gồm file in, không gồm image và không gồm keytab.
*   Lịch backup database do quản lý đặt trong mục Settings của PrintWork; mặc định dump 02:00, Hyper Backup 02:30, giữ 14 bản.
*   NAS là điểm chết duy nhất: reboot, nâng DSM, restart container hoặc chứng chỉ hết hạn đều làm PrintWork ngừng. Trong các cửa sổ đó, quy trình Zalo cộng Drive vẫn dùng được; thông báo trước và không hứa uptime.
*   Log container giới hạn 10 MB nhân 3 bản; `audit.log` giữ 90 ngày. Health check mỗi phút, báo qua DSM notification khi ba lần liên tiếp thất bại; thêm một probe từ máy văn phòng gọi `/healthz` mỗi 5 phút, vì health check trên chính NAS không phát hiện NAS chết.
*   Phát hành client: gói ZIP gồm exe và thư viện Qt, kèm shortcut trong Startup. Client kiểm phiên bản qua `GET /api/version`; nếu bản đang chạy thấp hơn `min_version` thì chặn đăng nhập và hiện link tải bản mới.

### Sao lưu và quan sát

*   Sao lưu gồm database `printwork.db` (qua backup API của `rusqlite`), file cấu hình `printwork.toml` và `audit.log`. Không sao lưu file in vì file in nằm ngoài PrintWork.
*   Job chạy mỗi ngày một lần trong tiến trình server, ghi `/backup/printwork-YYYYMMDD.db`, giữ 14 bản.
*   Quy trình phục hồi phải được chạy thử và ghi kết quả trước khi coi database là nơi lưu thật: dừng container, thay file, tạo lại keytab cho `printwork-svc` vì bản ngoài không chứa keytab, khởi động, kiểm `schema_migrations`, đếm `status_events` và đăng nhập thử bằng `In01`.
*   Log có cấu trúc qua `tracing`, mỗi request có `request_id`, mỗi command có `command_id`.
*   `/healthz` trả trạng thái DB và số kết nối WebSocket. Đếm publish bị chặn, login lỗi, ack trùng, ack revision cũ, lỗi ghi SQLite.

### Báo cáo tháng và export

*   Nguồn số liệu: `status_events`, không dùng `status` hiện tại. Một lệnh được tính vào tháng M nếu có sự kiện `to_status = done` với `occurred_at` trong M; mỗi lệnh một dòng, kể cả khi sau đó bị đảo trạng thái hoặc hủy.
*   Diện tích: tổng `S` của toàn bộ component thuộc lệnh tại thời điểm export, quy đổi m² và làm tròn 4 chữ số thập phân một lần trên tổng.
*   Nhóm theo `assignee_username`; tên hiển thị lấy từ `assignee_display_name` đã lưu trên lệnh, nên báo cáo không phụ thuộc directory còn sống hay không.
*   Quyền: coordinator và manager xem và export; operator không có quyền.
*   Định dạng: CSV UTF-8 có BOM và XLSX, cả hai mở được bằng LibreOffice. Tên file `printwork-report-YYYY-MM.csv` và `printwork-report-YYYY-MM.xlsx`.
*   Cột: nhân viên, số lệnh, số component, tổng m².
*   Mỗi lần export ghi `audit.log` gồm tháng, actor, số dòng và tổng m²; mở lại báo cáo tính từ event nên số liệu lịch sử không đổi khi trạng thái hiện tại đổi.
*   Đây là export số liệu, không phải tính lương. Domain ghi báo cáo tháng nằm trong phạm vi; phần tính lương vẫn ngoài.

## Alternatives Considered

### Alternative A: Giữ Zalo, giữ Synology Drive, thay bảng tính bằng một trang tính m²

*   **Pros**: không phải build gì, không phải vận hành gì, file đã có đường tới xưởng, offline tự nhiên.
*   **Cons**: tin nhắn không phải bản ghi; không biết lệnh nào xong; m² trong trang tính không gắn được với lệnh; không có publish gate và không có lịch sử.
*   **Reason for Rejection**: nó thua bốn điểm mà slice 1 nhắm tới: không có bản ghi, không có trạng thái lệnh, m² trong trang tính không gắn được với lệnh, và không có lịch sử. Đây vẫn là đường lùi nếu design không chứng minh được bốn điểm đó.

### Alternative B: Kênh chat rỗng chạy trước, gắn lệnh sau

*   **Pros**: nhỏ, chứng minh kết nối hai máy nhanh.
*   **Cons**: không giao được giá trị của task P0; buộc định nghĩa khái niệm chat ngoài domain.
*   **Reason for Rejection**: kênh truyền không phải thứ đang thiếu. Zalo đã gửi được.

### Alternative C: Văn phòng làm web app, chỉ xưởng dùng Qt

*   **Pros**: giao diện văn phòng nhanh hơn để làm và sửa.
*   **Cons**: domain đã chốt hai app desktop Qt 5.15; đổi thì phải đổi domain.
*   **Reason for Rejection**: rủi ro nằm ở phía client xưởng, không phải văn phòng.

### Alternative D: Workshop làm trang web thay vì app Qt

*   **Pros**: không phải cài gì trên máy xưởng, không lo TLS và Qt trên Windows 7.
*   **Cons**: Windows 7 có trình duyệt cũ; kiểm soát bộ nhớ kém hơn app native.
*   **Reason for Rejection**: máy xưởng chỉ có 6 GB RAM và còn phải chạy RIP.

### Alternative E: SSE thay WebSocket

*   **Pros**: một chiều là đủ cho phần đẩy; ít khái niệm hơn.
*   **Cons**: Qt 5.15 không có client SSE đóng gói sẵn; proxy dễ đệm; không có resume nếu thiếu Last-Event-ID.
*   **Reason for Rejection**: Qt có `QWebSocket` sẵn, còn SSE phải tự phân tích và tự lo nối lại.

### Alternative F: Chỉ heartbeat, bỏ ba mốc giao

*   **Pros**: không cần bảng giao, không cần protocol ack.
*   **Cons**: văn phòng không phân biệt được đã gửi với đã xem.
*   **Reason for Rejection**: owner chọn hướng phần mềm nhắn tin, cần biết lệnh đã tới máy và đã được mở.

### Alternative G: PostgreSQL thay SQLite

*   **Pros**: ràng buộc mạnh, nhiều writer, công cụ quen thuộc.
*   **Cons**: NAS chưa cài, thêm service trong container, tốn RAM trong 1,9 GB còn trống.
*   **Reason for Rejection**: vài người dùng, một writer, dữ liệu nhỏ; backup chỉ là một file.

### Alternative H: Server C++ với Drogon

*   **Pros**: một implementation m² dùng chung với client Qt; MIT krb5 và GSSAPI trưởng thành.
*   **Cons**: thời gian viết lâu nhất; image build nặng; khó bảo trì nếu không quen C++ hiện đại.
*   **Reason for Rejection**: owner chọn Rust để có an toàn bộ nhớ và binary gọn, chấp nhận hai implementation m² khóa bằng test vector.

### Alternative I: Server Python với FastAPI

*   **Pros**: viết nhanh nhất; `gssapi` và `python-ldap` trưởng thành.
*   **Cons**: hai implementation m²; dấu chân RAM lớn hơn trên NAS còn 1,9 GB; phụ thuộc native build.
*   **Reason for Rejection**: RAM là ràng buộc thật, và lợi thế tốc độ viết không bù được việc nuôi hai implementation.

### Alternative J: Server Go

*   **Pros**: binary tĩnh, dấu chân nhỏ, deploy đơn giản.
*   **Cons**: hai implementation m²; đường bind GSSAPI vào LDAP ít người dùng hơn.
*   **Reason for Rejection**: rủi ro nằm đúng chỗ khó nhất là Kerberos cộng GSSAPI.

### Alternative K: Mỗi revision một dòng trạng thái giao

*   **Pros**: ít bảng nhất, truy vấn trạng thái hiện tại nhanh.
*   **Cons**: không thấy được lần thử gửi nào hỏng; "đã gửi" chỉ là một cột.
*   **Reason for Rejection**: owner chọn event log để giữ lịch sử từng mốc.

### Alternative L: Hàng đợi có máy trạng thái

*   **Pros**: mô hình rõ nhất cho retry và lỗi gửi.
*   **Cons**: nhiều bảng nhất; phải giữ máy trạng thái nhất quán.
*   **Reason for Rejection**: event log đã đủ để suy ra trạng thái và gửi bù.

### Alternative M: Role lấy từ nhóm Active Directory

*   **Pros**: chuẩn quen thuộc; directory đã có nhóm như `Machine Operators`.
*   **Cons**: nhóm hiện có là theo phòng ban, không theo vai trò PrintWork.
*   **Reason for Rejection**: OU đã mã hóa đúng phòng ban mà owner dùng để phân quyền.

### Alternative N: Bỏ test vector vàng, tin vào một implementation

*   **Pros**: bớt việc test.
*   **Cons**: hai implementation m² sẽ lệch nhau âm thầm.
*   **Reason for Rejection**: lệch số m² không phát hiện được bằng mắt.

--------------------------------------------------------------------------------

## Non-Functional Requirements

*   **Máy xưởng yếu.** Máy ở xưởng có 6 GB RAM và còn phải gánh phần mềm RIP. PrintWork Client phải nhẹ: không nhúng Chromium hay bất kỳ nhân trình duyệt nào, dùng Qt Widgets, không WebEngine, không CEF, không Electron; nạp lệnh theo trang để giữ RAM thấp. Ngân sách để đo: dưới 150 MB RAM khi mở danh sách lệnh, kể cả khi bộ cài có cả shell văn phòng.
*   **Server gánh phần nặng.** Tính m², kiểm đường dẫn, lọc và sắp xếp dữ liệu nằm ở server. Client hiển thị, gửi command, và tính preview m² theo cùng công thức; server vẫn là nguồn sự thật.
*   **Bảo mật.** Token lưu dạng hash; không lưu mật khẩu; endpoint đăng nhập công khai phải có giới hạn số lần thử và log.
*   **Rollout và rollback.** Phát hành bằng cách thay image và restart container; rollback bằng image trước đó. Migration chạy khi khởi động, và phải có bản backup trước mỗi lần nâng version.

### Risks and Success Metrics

*   **Container và RAM.** Ngưỡng và trạng thái ở [Prerequisites](#prerequisites-spike-bước-0). Đạt: container chạy 7 ngày liên tục, 0 lần restart ngoài ý muốn, health check trả 200 mỗi phút.
*   **Kerberos.** Trạng thái ở [Prerequisites](#prerequisites-spike-bước-0). Đạt: đăng nhập bằng `In01` trên server thật, AS-REQ bằng mật khẩu chạy trong Rust.
*   **TLS từ Windows 7.** Giảm thiểu: đo trước, bundle CA nếu cần. Đạt: kết nối WSS từ đúng máy xưởng, không cần cài CA thủ công.
*   **Payload chết sau 14 ngày.** Giảm thiểu: hiện tuổi đường dẫn và cảnh báo. Đạt: giao diện hiện đường dẫn cũ, không báo lỗi khi file mất.
*   **SQLite một writer.** Giảm thiểu: một luồng ghi, `busy_timeout`, trả 409 tường minh. Đạt: 50 command đồng thời không mất dữ liệu, p99 dưới 300 ms.
*   **Chứng chỉ hết hạn giữa đường.** Giảm thiểu: nhắc trước 30 ngày. Đạt: gia hạn xong không phải đổi cấu hình client.

--------------------------------------------------------------------------------

### Additional Resources

*   `docs/domain.md` — domain đã chốt, gồm ba trạng thái cấp lệnh, OU, đơn vị và cơ chế xóa.
*   `.dev/egm/concepts_brief.md` — brief P0 và sáu báo cáo Goldfish.
*   `docs/STATE.md` — trạng thái phiên và các phép đo đã làm.
*   Tài liệu Synology Directory Server về xác thực Kerberos và NTLM.
*   Tài liệu Qt 5.15 về `QWebSocket` và nền tảng Windows 7.

### Future Improvements

*   **Dashboard và export:** dùng cùng một quy tắc làm tròn đã chốt.
*   **Archive và Archive Viewer:** đánh dấu `archived_batch_id` thay vì xóa.
*   **Đóng port ở mạng văn phòng:** cần đường thay thế tương thích Windows 7.

--------------------------------------------------------------------------------

## Detailed Implementation Plan

### Target Files to Create/Modify

#### 1. `Cargo.toml` (Create)

*   **Type / Scope**: Rust workspace manifest.
*   **Proposed Changes**: Khai báo hai thành viên `server` và `m2-core`. Không đặt `package.json` ở gốc nên không vi phạm test layout hiện có.

#### 2. `rust-toolchain.toml` (Create)

*   **Type / Scope**: Build configuration.
*   **Proposed Changes**: Ghim phiên bản Rust để máy dev và image build ra cùng kết quả.

#### 3. `apps/CMakeLists.txt` (Create)

*   **Type / Scope**: Build configuration cho hai app Qt.
*   **Proposed Changes**: Gọi hai thư mục con `office` và `workshop`, đặt chuẩn C++17 và Qt 5.15.

#### 4. `.gitignore` (Modify)

*   **Type / Scope**: Repository configuration.
*   **Proposed Changes**: Thêm `target/`, `build/`, `.cache/` của Rust và CMake.

#### 5. `m2-core/Cargo.toml` (Create)

*   **Type / Scope**: Rust library.
*   **Proposed Changes**: Khai báo crate tính m² từ số nguyên mm, không phụ thuộc axum.

#### 6. `m2-core/src/lib.rs` (Create)

*   **Type / Scope**: Rust library.
*   **Proposed Changes**: Hàm quy đổi đơn vị về mm, hàm tính `S` trên số nguyên mm, hàm làm tròn nửa lên theo số chữ số.

#### 7. `contracts/m2_vectors.json` (Create)

*   **Type / Scope**: Test fixture dùng chung.
*   **Proposed Changes**: Mỗi dòng gồm đơn vị nhập, giá trị nhập, đơn vị diện tích, số chữ số, danh sách component và kết quả mong đợi; có ca nhiều component và ca làm tròn đúng biên nửa.

#### 8. `m2-core/tests/vectors.rs` (Create)

*   **Type / Scope**: Rust test.
*   **Proposed Changes**: Đọc file JSON và so khớp toàn bộ vector.

#### 9. `apps/client/src/m2.h`, `apps/client/src/m2.cpp` (Create)

*   **Type / Scope**: C++ Qt module.
*   **Proposed Changes**: Cài đặt C++ của cùng công thức, đọc cùng file vector.

#### 10. `apps/client/tests/test_m2.cpp` (Create)

*   **Type / Scope**: QtTest.
*   **Proposed Changes**: So khớp toàn bộ vector; lệch một dòng là chặn merge.

#### 11. `server/Cargo.toml` (Create)

*   **Type / Scope**: Rust service manifest.
*   **Proposed Changes**: Khai báo axum, tokio, rusqlite bundled, ldap3 gssapi, libgssapi, serde, tracing, toml.

#### 12. `server/src/main.rs` (Create)

*   **Type / Scope**: Rust entrypoint.
*   **Proposed Changes**: Nạp cấu hình, mở DB, chạy migration, dựng router, khởi động writer task và WebSocket.

#### 13. `server/src/config.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Đọc TOML và kiểm tra khóa bắt buộc khi khởi động.

#### 14. `server/src/error.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Kiểu lỗi chung và ánh xạ sang mã HTTP, gồm 409 cho xung đột trạng thái.

#### 15. `server/src/db/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Mở SQLite WAL, đặt `busy_timeout`, chạy migration, kiểm schema khi khởi động.

#### 16. `server/src/db/writer.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Một luồng ghi duy nhất nhận command qua kênh, trả kết quả; mọi ghi đi qua đây.

#### 17. `server/src/db/migrations/0001_init.sql` (Create)

*   **Type / Scope**: SQL migration.
*   **Proposed Changes**: Tạo toàn bộ bảng, gồm `commands`, `cancelled_at`, `width_mm`, `path_created_at`, `delivery_seq`; unique index trên `command_id` và trên `(order_id, revision, device_id, milestone)`; khóa ngoại cascade; index cho truy vấn revision.

#### 18. `server/src/auth/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Luồng đăng nhập: nhận username, password, gọi Kerberos, đọc OU, cấp token.

#### 19. `server/src/auth/kerberos.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: AS-REQ bằng mật khẩu qua `libgssapi`, nhận TGT, không lưu mật khẩu.

#### 20. `server/src/auth/ldap.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Bind GSSAPI bằng TGT, tìm `distinguishedName` theo `sAMAccountName`.

#### 21. `server/src/auth/roles.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Ánh xạ OU đầu tiên sang role, từ chối khi không khớp, không có role mặc định.

#### 22. `server/src/routes/login.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: `POST /api/login`, trả token và role, ghi log thất bại không lộ chi tiết.

#### 23. `server/src/routes/orders.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: Tạo, đọc, phát hành, xóa lệnh; phát hành tăng revision và tạo bản giao.

#### 24. `server/src/routes/components.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: Thêm, sửa component trước khi phát hành; tách kích thước từ tên file nếu có, cho người dùng ghi đè; kiểm đơn vị và số nguyên mm.

#### 25. `server/src/routes/commands.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: Nhận command, kiểm `command_id` và `expected_revision`, đẩy vào writer.

#### 26. `server/src/delivery/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Ghi `delivery_events`, suy ra trạng thái hiện tại, bỏ qua ack revision cũ.

#### 27. `server/src/delivery/queue.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Tính danh sách lệnh cần đẩy bù bằng cách so revision hiện tại với revision đã gửi.

#### 28. `server/src/ws/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Nâng cấp WebSocket, xác thực token, gửi `hello`, xử lý `resume`, `ack`, ping pong.

#### 29. `server/src/paths.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Kiểm đường dẫn tương đối: ba đoạn, không `..`, ngày `D.M.YYYY`, đuôi trong allowlist; tách dimension từ tên file theo mẫu trong ngoặc, ví dụ `(560x 222cm)`.

#### 30. `server/src/observability.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: `tracing`, `request_id`, đếm publish bị chặn, login lỗi, ack trùng.

#### 31. `server/src/health.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: `GET /healthz` trả trạng thái DB và số kết nối WebSocket.

#### 32. `server/src/backup.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Sao lưu bằng backup API của `rusqlite` sang `backup_dir`, giữ 14 bản, đặt tên theo ngày.

#### 33. `server/tests/auth_ou.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Bảng OU sang role, từ chối khi không khớp, tách khỏi KDC thật bằng stub.

#### 34. `server/tests/commands_idempotency.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Retry cùng `command_id` không sinh event thứ hai; sai `expected_revision` trả 409.

#### 35. `server/tests/delivery_events.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Thứ tự mốc, ack trùng, ack revision cũ bị bỏ qua, gửi bù sau offline.

#### 36. `server/tests/path_validation.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Chặn `..`, sai số đoạn, ngày sai định dạng, đuôi ngoài allowlist.

#### 37. `apps/client/CMakeLists.txt` (Create)

*   **Type / Scope**: Qt build.
*   **Proposed Changes**: Một binary duy nhất; Qt 5.15 Widgets, Network, WebSockets; build tối ưu cho Windows 7; liên kết `contracts/m2_vectors.json` vào test.

#### 38. `apps/client/src/main.cpp` (Create)

*   **Type / Scope**: Qt application.
*   **Proposed Changes**: Khởi động app, đọc settings cục bộ, kiểm `GET /api/version`, mở màn hình đăng nhập.

#### 39. `apps/client/src/LoginWindow.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Đăng nhập, nhận role và token, chuyển cho MainWindow.

#### 40. `apps/client/src/MainWindow.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Router theo role: manager và coordinator mở OfficeShell, operator mở WorkshopShell; hiện tên người dùng và phiên bản.

#### 41. `apps/client/src/OfficeShell.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Bố cục văn phòng: danh sách lệnh, OrderEditor, ComponentTable, ReportWindow, SettingsWindow; ẩn thành phần theo quyền.

#### 42. `apps/client/src/WorkshopShell.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Bố cục xưởng: danh sách lệnh chưa Done, OrderDetail, nút mở đường dẫn, nút đổi trạng thái, nạp theo trang.

#### 43. `apps/client/src/OrderEditor.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Nhập khách hàng, người phụ trách, ngày nhận; quản lý danh sách component.

#### 44. `apps/client/src/ComponentTable.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Bảng component, tự tách kích thước từ tên file và cho sửa, chọn đơn vị nhập, hiện m², highlight lỗi tại field; khi nhập tay thì hiện cảnh báo và ô lý do bắt buộc với điều phối viên, ẩn với quản lý sản xuất.

#### 45. `apps/client/src/OrderDetail.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Chi tiết lệnh, danh sách component, nút mở đường dẫn lưu trữ, nút đổi trạng thái, lịch sử.

#### 46. `apps/client/src/ReportWindow.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Chọn tháng, xem tổng theo nhân viên, export CSV và XLSX; chỉ hiện với coordinator và manager.

#### 47. `apps/client/src/SettingsWindow.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Giờ dump và số bản giữ; chỉ manager sửa, ghi qua command `update_settings`.

#### 48. `apps/client/src/ApiClient.h`, `.cpp` (Create)

*   **Type / Scope**: Qt network.
*   **Proposed Changes**: REST dùng chung, gắn token, gửi command kèm `command_id` và trạng thái mong đợi, ánh xạ 409 và 422 thành thông báo.

#### 49. `apps/client/src/WsClient.h`, `.cpp` (Create)

*   **Type / Scope**: Qt WebSocket.
*   **Proposed Changes**: `QWebSocket`, ping pong 25 giây, backoff, xử lý `resume`, ack tự động và ack khi mở chi tiết.

#### 50. `apps/client/src/Settings.h`, `.cpp` (Create)

*   **Type / Scope**: Qt settings.
*   **Proposed Changes**: Đọc và ghi `QSettings` cục bộ: base URL, gốc đường dẫn file, đơn vị diện tích mặc định, số chữ số, chạy ẩn, bật thông báo, tự kiểm tra cập nhật.

#### 51. `container/Dockerfile` (Create)

*   **Type / Scope**: Container build.
*   **Proposed Changes**: Hai tầng: build bằng `rust:slim`, chạy bằng `debian:bookworm-slim` cộng `libkrb5`, `libsasl2`, `ca-certificates`.

#### 52. `container/printwork.toml.example` (Create)

*   **Type / Scope**: Configuration example.
*   **Proposed Changes**: Mẫu cấu hình đầy đủ, kèm chú thích cho từng khóa.

#### 53. `docs/operations/printwork-server.md` (Create)

*   **Type / Scope**: Runbook.
*   **Proposed Changes**: Cài Container Manager, rule reverse proxy, chứng chỉ, backup, phục hồi, xoay token.

#### 54. `scripts/tooling/verify.ps1` (Modify)

*   **Type / Scope**: Gate script.
*   **Proposed Changes**: Thêm `cargo fmt --check`, `cargo clippy`, `cargo test`, build CMake và QtTest. Đây là đổi hợp đồng gate, phải ghi rõ trong commit.

#### 55. `docs/designs/SITEMAP.md` (Modify)

*   **Type / Scope**: Documentation index.
*   **Proposed Changes**: Cập nhật trạng thái design sau khi owner duyệt.

#### 56. `docs/STATE.md` (Modify)

*   **Type / Scope**: Documentation.
*   **Proposed Changes**: Ghi bước chuyển sang code và các phép đo còn thiếu.

#### 57. `server/src/reports.rs` (Create)

*   **Type / Scope**: Module.
*   **Proposed Changes**: Tổng hợp từ `status_events` lần vào `done` trong tháng, nhóm theo `assignee_username`; tính tổng m² bằng cùng hàm với màn hình lệnh; trả cấu trúc cho API và export.

#### 58. `server/src/export.rs` (Create)

*   **Type / Scope**: Module.
*   **Proposed Changes**: Ghi CSV UTF-8 có BOM và XLSX từ cùng một cấu trúc báo cáo; tên file theo tháng; không chứa cột lương.

#### 59. `server/src/routes/reports.rs` (Create)

*   **Type / Scope**: Route.
*   **Proposed Changes**: `GET /api/reports/monthly?month=YYYY-MM` trả JSON; `GET /api/reports/monthly.csv?month=YYYY-MM` và `.xlsx?month=YYYY-MM` trả file. Chỉ coordinator và manager.

#### 60. `server/src/settings.rs` (Create)

*   **Type / Scope**: Module.
*   **Proposed Changes**: Đọc và ghi bảng `settings`; khóa `backup_schedule` dạng cron đơn giản, `backup_retention_days`; chỉ manager sửa.

#### 61. `server/src/routes/settings.rs` (Create)

*   **Type / Scope**: Route.
*   **Proposed Changes**: `GET /api/settings` cho mọi role đã đăng nhập. Ghi cài đặt đi qua command `update_settings` tại `/api/commands` và ghi `audit.log`, chỉ manager; trả 422 khi giá trị không hợp lệ.

#### 62. `apps/client/tests/test_shell_routing.cpp` (Create)

*   **Type / Scope**: QtTest.
*   **Proposed Changes**: Kiểm router theo role: manager và coordinator mở shell văn phòng, operator mở shell xưởng; role lạ bị từ chối.

#### 63. `server/src/routes/version.rs` (Create)

*   **Type / Scope**: Route.
*   **Proposed Changes**: `GET /api/version` trả `version` và `min_version`; client chặn đăng nhập khi bản đang chạy thấp hơn `min_version`.

#### 64. `apps/client/src/TrayController.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: `QSystemTrayIcon`, menu mở cửa sổ, trạng thái kết nối, kiểm tra cập nhật, thoát; thu xuống khay khi đóng cửa sổ nếu người dùng bật; balloon cho lệnh mới và đổi trạng thái khi thông báo được bật.

#### 65. `apps/client/src/PreferencesDialog.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Bật tắt chạy ẩn, thông báo, tự kiểm tra cập nhật, đơn vị diện tích mặc định; mọi role dùng được; lưu bằng `QSettings`.

### Verification Plan

*   **Compilation/Build**: `cargo build --workspace` và `cmake --build build`; build lại trong Dockerfile.
*   **Unit Tests**: `cargo test --workspace` và `ctest` cho hai app Qt.
*   **m² hai implementation**: cùng bộ `contracts/m2_vectors.json`; `cargo test -p m2-core` và QtTest của office phải cho cùng kết quả, lệch một dòng là fail. Đo preview trên máy xưởng, mục tiêu dưới 50 ms cho 20 component.
*   **Điều hướng theo role**: đăng nhập bằng tài khoản ba OU; manager và coordinator phải vào shell văn phòng, operator vào shell xưởng, role lạ bị từ chối; operator gọi API tạo lệnh phải nhận 403.
*   **Khay hệ thống**: đóng cửa sổ thì app vẫn chạy và WebSocket còn mở, lệnh mới vẫn tới; menu khay mở lại cửa sổ và thoát hẳn.
*   **Thông báo**: bật thì có balloon khi lệnh mới hoặc đổi trạng thái; tắt thì không có balloon nhưng danh sách vẫn cập nhật.
*   **Cập nhật phiên bản**: server trả bản mới hơn thì hiện hộp thoại kèm link; bản thấp hơn `min_version` thì chặn đăng nhập.
*   **Static Analysis & Linting**: `cargo clippy -- -D warnings`; Qt build với `-Wall -Wextra`.
*   **Test Coverage Requirement**: mọi nhánh xử lý lỗi của command, ack và đường dẫn phải có test; không đặt con số phần trăm khi chưa có hạ tầng đo.
*   **E2E/Integration**: test dựng SQLite tạm, chạy trọn luồng tạo lệnh, phát hành, đẩy, ack, đổi trạng thái, đọc lại; cộng phép đo tay trên hai máy thật.
*   **Dimension parsing**: test tách kích thước từ tên file với các mẫu thật trong `SanXuat`; ca không tách được phải rơi về nhập tay; thiếu lý do với điều phối viên thì chặn lưu component, với quản lý sản xuất thì cho qua và tự ghi tên.
*   **Publish gate**: test chặn phát hành khi thiếu kích thước, thiếu số lượng hoặc thiếu đường dẫn; m² phải được tính lại sau mỗi lần sửa.
*   **Restart proof**: chạy luồng, dừng container, khởi động lại, đọc lịch sử và revision, phải khớp.
*   **Backup and restore**: chạy backup, xóa DB tạm, phục hồi, đếm bản ghi trước và sau phải bằng nhau.
*   **Báo cáo tháng**: seed lệnh `done` ở hai tháng và hai nhân viên; CSV và XLSX phải khớp tổng m² tính tay, và tháng rỗng vẫn trả file có header.

## Chú giải thuật ngữ

*   **bản giao**: một lần snapshot lệnh đã phát hành được đẩy tới máy của nhân viên in.
*   **command ID**: mã của một lệnh gửi lên server, dùng để retry không sinh bản ghi trùng.
*   **component**: một file output trong lệnh, gắn machine, material và dimension.
*   **Lô 1**: giai đoạn dựng hạ tầng trên NAS trước khi viết code.
*   **m² lý thuyết**: diện tích từ dimension chuẩn hóa nhân số lượng, không phải m² tiêu thụ thực tế.
*   **P0**: task design hiện tại.
*   **P1**: task sửa nội dung sau phát hành.
*   **publish gate**: điều kiện chặn phát hành khi còn component chưa gắn đường dẫn.
*   **revision**: số nguyên tăng mỗi lần phát hành hoặc sửa nội dung sau phát hành.

--------------------------------------------------------------------------------

<!-- Provenance: Indicates initial structural drafting via EGM. -->

*Drafted with EGM*
