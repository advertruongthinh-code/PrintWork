# Lệnh sản xuất và báo cáo diện tích in

* **Author:** DSH agent, owner quyết định nghiệp vụ.
* **Status:** Superseded ngày 22/11/2026 — thay thế bởi [printwork-v1-rebuild.md](printwork-v1-rebuild.md) (bản v0 lưu trữ tại tag `v0-legacy-2026-11-21`).
* **Date:** 2026-10-29.

---

## Overview

PrintWork ghi mỗi lệnh in thành một bản ghi dùng chung giữa văn phòng và xưởng: một file, chiều dài, chiều rộng, số lượng, máy in, vật liệu, post-process và một con số diện tích tính từ đó. Lệnh đi qua ba trạng thái, sửa sau phát hành lưu version cũ, và cuối tháng văn phòng lập báo cáo hoặc xuất số liệu theo hai chế độ xem.

## The Problem

Hôm nay chưa có phần mềm quản lý lệnh in. Điều phối viên nhắn Zalo hoặc gọi điện xuống xưởng; xưởng vào Synology Drive lấy file trên NAS.

*   Không có bản ghi lệnh. Muốn biết tháng trước in những gì phải dựng lại từ tin nhắn.
*   Không ai tổng hợp diện tích in theo nhân viên để tính lương.
*   Không ai biết lệnh nào xong. Trạng thái nằm trong đầu nhân viên in.
*   File nằm trong `SanXuat`, có worker dọn hai tuần một lần, nên đường dẫn cũ sẽ chết.

Zalo gửi được nội dung xuống xưởng. Cái thiếu là bản ghi có cấu trúc và con số tổng hợp đáng tin.

## Goals

*   **Bản ghi lệnh có địa chỉ.** Mỗi lệnh có mã, khách hàng, người thực hiện, ngày nhận, một file, diện tích, số lượng, và lịch sử trạng thái. Mở lại sau nhiều tháng vẫn đọc được.
*   **Phát hành có điều kiện.** Không phát hành khi thiếu đường dẫn, chiều dài, chiều rộng hoặc số lượng.
*   **Lệnh tới máy xưởng.** Máy đang mở app nhận lệnh dưới 5 giây; máy offline nhận bù khi nối lại.
*   **Ba mốc giao nhìn thấy được:** đã gửi, đã nhận, đã xem.
*   **Trạng thái chạy ngược về.** Nhân viên in đổi trạng thái; văn phòng thấy trạng thái và lịch sử.
*   **báo cáo tháng đáng tin.** Quản lý hoặc điều phối viên chốt báo cáo; con số đã chốt không đổi; sửa muộn được ghi nhận là lệch.
*   **Chạy được ở điều kiện thật.** Từ máy Windows 7 ở xưởng, qua internet, đăng nhập bằng tài khoản domain.

## Non-Goals

*   Không đọc metadata hay dung lượng file in.
*   Không kiểm tra đường dẫn có tồn tại; không mở, không tải file.
*   Không có component; một lệnh một file.
*   Không tách kích thước từ tên file; người dùng nhập chiều dài và chiều rộng.
*   Không tính hư hao, không mô hình tốc độ máy in.
*   Không mở lại lệnh Đã hủy.
*   Không có dashboard hay biểu đồ.
*   Không tính lương; chỉ xuất số liệu.

## Open Questions

*   Không còn; các quyết định đã chốt trong phiên brainstorm ngày 29/10.

## Critical User Journeys (CUJs)

### CUJ 1: Điều phối viên tạo và phát hành lệnh

*   **Given**: đăng nhập bằng tài khoản `Office Dept.`, server chạy.
*   **When**: nhập chiều dài và chiều rộng trước, rồi chọn máy in, vật liệu, số lượng và post-process, đường dẫn file; phát hành.
*   **Then**: diện tích tính từ dài, rộng, số lượng; lệnh có mã, trạng thái Chưa hoàn thành, được đẩy tới máy của người thực hiện; thiếu trường bắt buộc hoặc máy in không vừa khổ thì chặn tại field.

### CUJ 2: Nhân viên in nhận và đổi trạng thái

*   **Given**: máy xưởng đang mở app, đã đăng nhập.
*   **When**: lệnh mới tới; nhân viên mở chi tiết rồi bấm Hoàn thành.
*   **Then**: văn phòng thấy trạng thái mới trong 5 giây; lịch sử ghi người đổi, thời điểm, lý do.

### CUJ 3: Chốt báo cáo tháng

*   **Given**: tháng đã có lệnh Done, lịch báo cáo do văn phòng đặt trong client settings.
*   **When**: đến lịch, server tự chạy; nếu lịch lỗi hoặc máy tắt, người văn phòng bấm chạy tay.
*   **Then**: server lưu ảnh chụp các lệnh Done của tháng, không đổi trạng thái lệnh; báo cáo có thể được sửa bằng bản mới, bản cũ giữ nguyên.

### CUJ 4: Sửa lệnh đã phát hành

*   **Given**: lệnh đã phát hành, ở trạng thái Chưa hoàn thành hoặc Hoàn thành.
*   **When**: người văn phòng sửa trường nội dung, kèm lý do, trừ quản lý.
*   **Then**: hệ thống lưu một version cũ trước khi ghi đè; báo cáo đã chốt không đổi.

### CUJ 5: Xóa lệnh

*   **Given**: lệnh đang ở trạng thái Đã hủy, người dùng shell văn phòng.
*   **When**: người dùng bấm xóa và nhập lý do.
*   **Then**: lệnh và event bị xóa hẳn; ảnh chụp báo cáo vẫn còn nguyên.

### CUJ 6: Ba mốc giao

*   **Given**: máy xưởng đang chạy, đã đăng nhập.
*   **When**: server đẩy lệnh; client nhận gói, mở chi tiết.
*   **Then**: văn phòng thấy lần lượt đã gửi, đã nhận, đã xem; máy offline thì gửi bù khi nối lại.

### CUJ 7: Đóng sổ theo khoảng tháng

*   **Given**: quản lý sản xuất ở shell văn phòng.
*   **When**: chọn tháng A đến B, bấm đóng sổ.
*   **Then**: tạo gói ZIP có checksum, kiểm xong mới xóa dòng khỏi database chính; mở gói xem read-only.

### CUJ 8: Quản lý danh mục

*   **Given**: quản lý sản xuất mở shell văn phòng.
*   **When**: thêm máy in với khổ rộng tối đa, gán vật liệu cho máy, thêm post-process hoặc lý do.
*   **Then**: danh mục mới hiện ngay trong form tạo lệnh; máy in và vật liệu lọc đúng; lý do cũ trong event giữ nguyên nhãn.

### CUJ 9: Xuất số liệu thủ công

*   **Given**: người dùng văn phòng muốn xem số liệu một khoảng bất kỳ.
*   **When**: chọn ngày A đến ngày B và tạo xuất số liệu thủ công.
*   **Then**: bản ghi loại `manual`, có ngày giờ tạo và người tạo; chỉ xuất số liệu, không đổi trạng thái lệnh.

---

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
SQLite        KDC 88        AD LDAP 389 (GSSAPI)
/data         (NAS)         (NAS)
```

### Client

*   Một bộ cài duy nhất `PrintWork Client` bằng Qt 5.15 Widgets; cùng REST và WebSocket, cùng màn hình đăng nhập.
*   Sau đăng nhập, server trả role; client chọn shell theo role, không cho chọn tay. `manager` và `coordinator` vào shell văn phòng, `operator` vào shell xưởng.
*   **Shell văn phòng:** tạo và phát hành lệnh, đổi trạng thái, xóa lệnh, xem lịch sử, xem báo cáo và các phiên bản, export, đóng sổ và mở gói, Settings để đặt lịch xuất số liệu và quản lý danh mục.
*   **Shell xưởng:** danh sách lệnh, chi tiết, mở đường dẫn, đổi trạng thái.
*   **Chạy ẩn:** đóng cửa sổ thì thu xuống khay, giữ WebSocket; menu khay có mở cửa sổ, trạng thái, kiểm tra cập nhật, thoát.
*   **Thông báo:** bật tắt theo máy; bật thì balloon khi lệnh mới hoặc đổi trạng thái.
*   **Cập nhật:** kiểm tra khi khởi động và theo nút; gọi `GET /api/version`; thấp hơn `min_version` thì chặn đăng nhập; trước khi chạy gói mới phải đối chiếu SHA-256 với giá trị server công bố.
*   **Một phiên bản chạy:** single-instance, mở lần hai thì đưa cửa sổ cũ lên.
*   Quyền do server quyết theo OU; giao diện chỉ ẩn nút.

### Prerequisites (đã đo ngày 29/10/2026)

*   Container Manager 24.0.2, Docker 24.0.2, `hello-world` chạy được; RAM khả dụng 1 933 MiB; đã chứng minh container chạy được với `--memory=256m`; cấu hình chạy thật dùng `--memory=512m` và sẽ đo lại khi có server.
*   Bind GSSAPI bằng keytab đọc đúng DN của `In01`, SASL SSF 256; keytab đã xóa, `printwork-svc` đã tắt.
*   WebSocket qua reverse proxy: echo 457 ms, idle timeout 60 giây, ping 25 giây giữ kết nối qua 100 giây; số đo trong `.dev/egm/lo-1-step-4-output.txt`.
*   `Setup/PrintWork` có `data`, `backup`, `config`; `Setup` chưa bật Team Folder.
*   Chưa đo: AS-REQ bằng mật khẩu người dùng từ Rust; TLS từ máy Windows 7.

### Xác thực và phân quyền

1.  Client gửi `POST /api/login` với username và password qua TLS.
2.  Server gửi AS-REQ tới KDC bằng mật khẩu người dùng để xác thực, giữ TGT trong bộ nhớ. Đường đã đo là `krb5_get_init_creds_password` của libkrb5; `libgssapi` chỉ dùng cho bind LDAP, không tự gửi AS-REQ bằng mật khẩu. Server đếm số lần sai theo tài khoản và chặn sau ngưỡng cấu hình, không tự retry, để không làm khóa tài khoản AD.
3.  Server bind AD qua giao thức LDAP v3 bằng GSSAPI. Giai đoạn đầu dùng TGT của chính người dùng vì `printwork-svc` đã tắt; khi tạo lại keytab thì đổi sang bind dịch vụ với `printwork-svc`. Client LDAP phải tắt canonicalization của SASL (`SASL_NOCANON on` với OpenLDAP), nếu không nó xin ticket cho `ldap/<IP>` thay vì `ldap/nas.adver-tt.local` và bind thất bại. Tìm user theo `sAMAccountName`, không dùng `uid` hay `cn`.
4.  Server lấy OU đầu tiên trong DN, ánh xạ role; OU lạ bị từ chối.
5.  Server cấp token ngẫu nhiên, lưu hash trong `sessions` kèm role, `role_checked_at`, hạn.
6.  Mỗi command tra lại OU ở mỗi command, không cache; directory là nguồn sự thật, LDAP lỗi thì trả 503.
7.  `POST /api/login` nhận `username` và `password`, trả `token`, `username`, `display_name`, `role`, `expires_in_seconds`. Sai mật khẩu, user lạ hoặc OU lạ đều trả 401 `invalid_credentials`; tài khoản bị chặn trả 423 `account_locked`; directory lỗi trả 503 `directory_unavailable`.

Ánh xạ OU: `Administration Dept.` là `manager`, `Office Dept.` là `coordinator`, `Production Dept.` là `operator`.

Điều phối viên chỉ thấy lệnh mình tạo (`assignee_username`); quản lý sản xuất thấy mọi lệnh; nhân viên in chỉ thấy lệnh được giao (`performer_username`). Một hàm `visible_orders(role, username)` dùng chung cho danh sách, chi tiết, báo cáo, export và fan-out; archive chỉ quản lý sản xuất đóng và xem, nên không lọc theo người.

Keytab lưu `/config/printwork.keytab`, quyền 600, mount read-only, xoay 6 tháng. Container chạy `kinit -k -t /config/printwork.keytab printwork-svc@ADVER-TT.LOCAL` khi khởi động; client LDAP nhận hostname và tự dựng tên `ldap@<host>`, không truyền cả chuỗi `ldap@...` vào tham số. Tài khoản máy `NAS$` có thêm SPN `ldap/10.0.0.10` và `ldap/100.100.99.123` để client canonicalize về IP vẫn xin được ticket.

### Mô hình dữ liệu

SQLite, WAL, mọi thời điểm lưu số nguyên milli-giây UTC.

*   `orders(id, customer, assignee_username, assignee_display_name, performer_username, performer_display_name, received_at, published_at, done_at, status, length_mm, width_mm, quantity, area_mm2, area_m2, printer_id, material_id, file_rel_path, path_created_at, dim_unit, area_unit, order_year, order_seq, order_code, created_at)`; `id` là khóa chính `INTEGER PRIMARY KEY AUTOINCREMENT`; `order_code` là cột `TEXT` thường do server ghi lúc tạo, dạng `PW-YYYY-NNNNNN`, không phải generated column, để đổi format sau này chỉ cần update và sửa hàm dựng; `UNIQUE(order_year, order_seq)` và unique index trên `order_code`.
*   Người tạo và người phụ trách là một trường `assignee_username`; server lấy từ phiên đăng nhập, không nhận từ payload client. Đổi người phụ trách sau phát hành chuyển luôn quyền xem sang người mới; hệ thống không giữ cột `created_by` riêng. Các cột nội dung khác được NULL cho tới khi phát hành.
*   `printers(id, code, name, max_width_mm, sort_order, active)`
*   `materials(id, code, name, sort_order, active)`
*   `printer_materials(printer_id, material_id)`
*   `post_process(id, code, name, sort_order, active)`
*   `order_post_process(order_id, post_process_id)`
*   `status_events(id, order_id, from_status, to_status, expected_status, reason_code, reason_label, reason_source, actor, occurred_at, command_id)` với `UNIQUE(order_id, command_id)`
*   `order_events(id, order_id, before_json, after_json, reason_code, reason_label, actor, occurred_at, command_id UNIQUE)`
*   `delivery_events(id, order_id, device_id, delivery_seq, state, occurred_at, last_sent_at, command_id)`; `state` là `queued`, `sent`, `delivered`, `seen` hoặc `superseded`
*   `devices(id, username, name, last_seen_at, last_acked_seq)`
*   `sessions(token_hash, username, role, role_checked_at, expires_at)`
*   `reason_catalog(id, kind, code, label, sort_order, active)` với `kind` là `status`, `delete` hoặc `revision`
*   `order_versions(order_id, version, snapshot_json, reason_code, reason_label, actor, created_at)`
*   `reports(id, type, period, version, range_from, range_to, created_at, created_by, anchor_at, row_count, total_m2)`; `type` là `auto`, `auto_revision` hoặc `manual`; `UNIQUE(period, version)` cho hai loại tự động, xuất số liệu thủ công không có `period`.
*   `report_lines(report_id, order_id, order_code, order_year, performer_username, performer_display_name, area_mm2, area_m2, quantity, done_at)`; `order_code` và `order_year` là ảnh chụp lúc chốt để in lại được mã sau khi lệnh bị xóa; `area_mm2` là số nguyên dùng để cộng tổng, `area_m2` chỉ để hiển thị; `order_id` là giá trị tham chiếu, không đặt khóa ngoại.
*   `archive_packages(id, path, period_from, period_to, row_count, checksum, status, created_by, created_at)` với `UNIQUE(period_from, period_to)`; `status` là `pending`, `done` hoặc `cancelled`.
*   `commands(id, command_id UNIQUE, type, order_id, payload_json, actor, applied_at, result)`
*   `settings(key, value, updated_at, updated_by)`
*   `schema_migrations(version, checksum, applied_at)`; runner kiểm checksum của migration đã áp, lệch thì từ chối khởi động.
*   `order_number_counters(order_year INTEGER PRIMARY KEY, last_seq INTEGER NOT NULL)`; cấp số bằng `INSERT ... ON CONFLICT(order_year) DO UPDATE SET last_seq = last_seq + 1 RETURNING last_seq` trong `BEGIN IMMEDIATE`, cùng transaction với insert lệnh và dòng `commands`.
*   `change_log(seq INTEGER PRIMARY KEY AUTOINCREMENT, kind, order_id, order_code, assignee_username, performer_username, occurred_at)`; append-only, ghi trong cùng transaction với mọi thay đổi, kể cả xóa và đóng gói; dùng cho resume và cho lệnh đã bị xóa. `kind` là `draft_created`, `published`, `status_changed`, `edited`, `deleted`, `archived`.

`delivery_events` duy nhất theo `(order_id, device_id, delivery_seq)`, không unique trên `command_id` vì một lần phát hành ghi nhiều dòng `sent` cho nhiều máy.


`area_m2` là số thập phân 6 chữ số, lớn hơn 0 và không quá 100 000; đủ để hiển thị mm². `quantity` là số nguyên dương. Công thức tính trên số nguyên mm² rồi mới đổi ra m² và làm tròn một lần.

### Trạng thái

| Từ | Sang | Ai được làm | Reason |
| --- | --- | --- | --- |
| `not_started` nháp | `cancelled` | nhân viên văn phòng | Không bắt buộc |
| `not_started` đã phát hành | `done` | nhân viên in | Không bắt buộc |
| `not_started` đã phát hành | `done` | coordinator hoặc manager | Bắt buộc, trừ manager |
| `done` | `not_started` | nhân viên văn phòng | Bắt buộc, trừ manager |
| `not_started` đã phát hành | `cancelled` | nhân viên văn phòng | Bắt buộc, trừ manager |
| `done` | `cancelled` | nhân viên văn phòng | Bắt buộc, trừ manager |

*   `cancelled` là trạng thái cuối; không có đường ra, không sửa được, chỉ xóa được.
*   Nhãn hiển thị cố định: `not_started` là Chưa hoàn thành, `done` là Hoàn thành, `cancelled` là Đã hủy. Nháp là `not_started` chưa có `published_at`, không phải trạng thái riêng.
*   Lệnh nháp do nhân viên văn phòng tạo thì hệ thống điền chính người đó vào người phụ trách và không sửa được. Người thực hiện ở xưởng do văn phòng chọn ngay trong nháp; sau phát hành vẫn sửa được như mọi trường khác, kèm lý do.
*   Version bắt đầu từ lúc phát hành; sửa ở nháp không tạo version.
*   `done_at` ghi khi vào `done` và xóa khi rời `done`; lần vào `done` sau ghi mốc mới. Báo cáo và đóng sổ dùng `done_at` hiện tại; lệnh đã nằm trong báo cáo chốt mà vào lại `done` thì báo cáo mới ghi nhận là lệch.
*   Manager không nhập reason; hệ thống ghi `Quản lý sản xuất - <display_name>`.

### Sửa lệnh và version

*   Nháp: sửa mọi trường trừ người phụ trách; không bắt lý do, không tạo version.
*   Đã phát hành, gồm `not_started` và `done`: sửa được mọi trường, bắt buộc lý do, trừ manager; trước khi ghi đè phải lưu một dòng `order_versions` chứa ảnh chụp cũ.
*   `cancelled`: không sửa.
*   Bảng `order_versions(order_id, version, snapshot_json, reason_code, reason_label, actor, created_at)`; version tăng dần từ 1 khi phát hành.

### Xóa lệnh

*   Chỉ lệnh `cancelled` mới xóa được; mọi trạng thái khác không có nút xóa.
*   Nhân viên văn phòng xóa được; nhân viên in không có quyền.
*   Xóa là xóa hẳn, cascade event và dữ liệu liên quan; ảnh chụp báo cáo vẫn còn.
*   Xóa bắt buộc `reason_code` từ danh mục `delete`; lý do ghi vào `audit.log` cùng actor, mã lệnh và thời điểm.

### Lý do

*   Ba danh mục: `status` cho đổi trạng thái, `delete` cho xóa, `revision` cho sửa sau báo cáo.
*   Có seed mặc định nhà máy; manager thêm, sửa, ẩn, đổi thứ tự, khôi phục mặc định.
*   Một widget dùng chung: combo, mục "Khác" ở cuối, chọn thì hiện ô nhập tay; lý do tự nhập lưu `reason_code` là `other`, `reason_source` là `USER`, nhãn là chữ người dùng gõ.
*   Event lưu cả `code` và nhãn tại thời điểm dùng, để sửa danh mục sau không làm đổi lịch sử.

### Command

*   Mọi thay đổi nghiệp vụ đi qua `POST /api/commands` với `command_id`, `type`, `expected_status`, `expected_published`, `payload`.
*   Phát hành, đổi trạng thái, xóa, chốt báo cáo đều idempotent theo `command_id`; retry trả kết quả cũ.
*   Ngoại lệ hạ tầng ghi ngoài command: login và tra OU ghi `sessions`, ack và đăng ký thiết bị ghi thẳng `delivery_events` và `devices`, export ghi `audit.log`, migration ghi schema. Báo cáo tự chạy dùng `finalize_report` với actor `system`; bản bấm tay dùng actor là người bấm.
*   Một luồng ghi duy nhất; SQLite mở với `busy_timeout` 5 giây, `journal_mode=WAL`, `foreign_keys=ON`.
*   Sai `expected_status` hoặc `expected_published` trả 422 kèm trạng thái hiện tại; 409 chỉ dành cho xung đột ghi đồng thời.

### Giao lệnh

*   Khi phát hành, server cấp `delivery_seq` và tạo một dòng `queued` cho mọi thiết bị đang hoạt động của người thực hiện; gói vào socket thì chuyển `queued` sang `sent`, nhận ack thì ghi `delivered`, mở chi tiết thì ghi `seen`.
*   Máy offline vẫn có dòng `queued`, nên `resume` biết phải đẩy đơn nào; `sent` chỉ ghi khi gói thật sự vào socket.
*   Đổi người thực hiện sau phát hành: tạo dòng `queued` cho máy người mới và đánh dấu bản cũ là `superseded`, để máy cũ không hiện lệnh nữa.
*   Đẩy lại không tạo dòng mới: `sent` ghi lần đầu, lần sau chỉ cập nhật `last_sent_at`.
*   `delivery_seq` cấp theo thiết bị, tăng một chiều; `last_acked_seq` là `delivery_seq` lớn nhất client đã ack cho thiết bị đó. Client gửi `resume` kèm `last_acked_seq`; server đẩy bù các bản ghi còn `queued`, hoặc `sent` quá 30 giây chưa `delivered`.
*   Message WebSocket: `hello` do server gửi, gồm `device_id`, `change_epoch`; `resume` do client gửi, gồm `device_id`, `last_acked_seq`, `last_change_seq`; `order` gồm `order_id`, `order_code`, `payload`, `delivery_seq`, `seq`; `change` gồm `seq`, `kind`, `order_id`, `order_code` cho kênh văn phòng; `deleted` gồm `order_id`, `order_code`, `seq`; `status` gồm `order_id`, `status`, `actor`, `occurred_at`, `seq`; `ack` gồm `device_id`, `command_id`, `order_id`, `delivery_seq`, `state`; `ping` và `pong` không có payload. Khi lệnh bị xóa hoặc đóng gói, server phát `deleted` để client bỏ khỏi danh sách.

### Kênh WebSocket

*   `wss://<host>/ws` với token trong header; server gửi `hello`, client gửi `resume`.
*   Ping 25 giây; thiếu `pong` hai chu kỳ liên tiếp thì đóng socket và nối lại với backoff 1, 2, 4 đến 30 giây.
*   Không polling, không long-poll. Kênh văn phòng là `office:<username>` cho điều phối viên và `office:all` cho quản lý; membership tính lại mỗi lần fan-out theo `visible_orders`, không tin kênh đã join. Vai trò tra lại có TTL 60 giây; đổi OU thì đóng socket.
*   Resume đọc `change_log` từ `last_change_seq`; client nhận cả dòng xóa. Giao diện luôn có nút "Tải lại" và nhãn "cập nhật lúc", kể cả khi socket báo Connected; đồng bộ lại khi cửa sổ được focus.

### Kích thước, diện tích và danh mục

*   Người dùng nhập chiều dài và chiều rộng trước; các trường số lượng, máy in, vật liệu chỉ mở sau khi hai trường này hợp lệ.
*   Database lưu `length_mm` và `width_mm` là số nguyên mm; diện tích lưu `area_m2` kiểu số thập phân 6 chữ số, tính từ tổng mm² rồi làm tròn một lần. Tổng diện tích của xuất số liệu cộng trên số nguyên mm² trước khi làm tròn.
*   Mỗi lệnh lưu hai đơn vị hiển thị: `dim_unit` cho dài rộng (mm, cm, m) và `area_unit` cho diện tích (mm², cm², m²); client đổi đơn vị hiển thị theo lệnh, server vẫn lưu mm và m².
*   Máy in có `max_width_mm`; chiều dài không giới hạn vì dùng cuộn.
*   Điều kiện vừa khổ: `min(dài, rộng) <= max_width_mm` của máy in, vì file xoay được.
*   Máy in và vật liệu lọc lẫn nhau: chọn máy in thì danh sách vật liệu chỉ còn vật liệu máy đó in được; chọn vật liệu trước thì danh sách máy in chỉ còn máy phù hợp khổ và in được vật liệu đó.
*   Đổi kích thước tự do; nếu máy in đang chọn không còn vừa khổ thì báo lỗi tại field và bắt chọn lại.
*   Post-process là danh mục riêng, một lệnh chọn được nhiều mục.
*   Phát hành cần khách hàng, người phụ trách, người thực hiện, ngày nhận, dài, rộng, số lượng, máy in, vật liệu và đường dẫn; post-process không bắt buộc.

### Đường dẫn file

*   Lưu đường dẫn tương đối từ gốc `SanXuat`; client ghép gốc cấu hình theo máy.
*   Server từ chối đường dẫn tuyệt đối, chứa `..`, đúng ba đoạn, hoặc đuôi ngoài allowlist.
*   Không kiểm tra tồn tại; giao diện hiện tuổi đường dẫn.

### Cấu hình và triển khai

*   TOML: `listen`, `db_path`, `backup_dir`, `archive_dir`, `audit_path`, `realm`, `kdc`, `base_dn`, `ou_role_map`, `allowed_extensions`, `session_ttl_minutes`, `ws_ping_seconds`, `login_lockout_attempts`, `min_version`, `timezone`, `log_level`.
*   `timezone` cố định `Asia/Ho_Chi_Minh` (+07:00, không DST); năm của mã tính bằng offset này, thời điểm vẫn lưu UTC milli-giây.
*   Container chạy `--memory=512m`, health check mỗi phút, restart `unless-stopped`, chỉ bind `127.0.0.1:8080`.
*   Image `container/Dockerfile` hai tầng: tầng build cài `libkrb5-dev`, `clang`, đặt `LIBGSSAPI_IMPL=mit` và `LIBCLANG_PATH=/usr/lib/llvm-19/lib`; tầng chạy là `debian:trixie-slim` có `krb5-user`, `libsasl2-modules-gssapi-mit`, `curl`, `tzdata`.
*   Entrypoint nhận `PRINTWORK_REALM`, `PRINTWORK_KDC`, `PRINTWORK_PRINCIPAL`, `PRINTWORK_KEYTAB`, `PRINTWORK_CONFIG`; tự ghi `/etc/krb5.conf` từ các biến này, chạy `kinit -k` trước khi start server, renew mỗi 6 giờ. Không mount `krb5.conf` của NAS vào container. Vì server bind `127.0.0.1`, container phải chạy `--network host` để reverse proxy trên NAS gọi tới.
*   Reverse proxy `printwork.nas-adver-tt-hq.synology.me` → `127.0.0.1:8080`, bật WebSocket, chứng chỉ wildcard hết hạn 14/01/2027.
*   Log container 10 MB nhân 3 bản; `audit.log` 90 ngày; probe ngoài từ máy văn phòng mỗi 5 phút.

### Sao lưu

*   Không có job backup trong app và không có màn hình đặt lịch.
*   DSM Task Scheduler chạy script hằng ngày: `sqlite3` mở database và dùng `.backup` ghi ra `/volume1/Setup/PrintWork/backup/printwork-YYYYMMDD.db`, giữ 14 bản.
*   Script cũng copy `printwork.toml` và `audit.log` vào cùng thư mục backup, để bản ngoài có đủ ba thành phần.
*   Hyper Backup sao lưu thư mục `/backup`, gồm cả `archive/`, lên Google Drive sau khi script xong.
*   Bản ngoài gồm database dump, `printwork.toml`, `audit.log`; không gồm file in, image hay keytab.
*   Phục hồi phải tạo lại keytab và đăng nhập thử. Script dùng `sqlite3` của DSM; quyền đọc database và WAL được kiểm trong Lô 1.
*   Sau khi phục hồi, bộ đếm số phải được đặt về số cao nhất đã cấp ngoài đời; `audit.log` là nguồn đối chiếu. Không có bước này, hệ thống cấp lại số đã in.

### Vận hành

*   Một instance: khóa file khi khởi động và heartbeat trong database; instance thứ hai từ chối chạy. Không có cơ chế này, hai server sẽ chia não vì sổ socket nằm trong RAM.
*   Lệch đồng hồ quá 5 phút so với `max(occurred_at)` ghi WARN khi khởi động.
*   `0001_init.sql` đóng băng từ lần triển khai thật đầu tiên; sau đó chỉ thêm migration mới, mỗi file có checksum.
*   Nháp bỏ đi để lại khoảng trống số. Cam kết chỉ là không dùng lại số, không phải không có khoảng trống; audit ghi lúc tạo và lúc bỏ nháp nếu cần đối soát.
*   Format mã đóng băng trong dữ liệu và trong gói archive đã tạo; đổi format lần nữa chỉ áp cho lệnh mới và gói mới.

### Báo cáo tháng

*   Báo cáo và xuất số liệu có hai chế độ xem: **lịch sử** đọc `order_versions` của từng lệnh kèm lý do và người sửa; **hiện tại** chỉ hiện dữ liệu mới nhất từ `report_lines`. Chế độ lịch sử xuất một dòng mỗi thay đổi: mã lệnh, version, thời điểm, người sửa, lý do, trường, giá trị cũ, giá trị mới.
*   Xuất số liệu thủ công: chọn ngày A đến B, chụp lệnh `done` trong khoảng, không đổi trạng thái; cũng có hai chế độ xem.
*   Export đọc bản mới nhất hoặc bản được chọn; tên file tự động `printwork-report-YYYY-MM-vN.csv`, thủ công `printwork-report-YYYYMMDD-YYYYMMDD.csv`.
*   Cột: nhân viên, số lệnh, tổng diện tích, tổng số lượng.
*   CSV dùng dấu chấm phẩy phân cách, số thập phân dấu phẩy, quote theo RFC 4180, có BOM; XLSX lưu số thật.

### Đóng sổ

*   Chỉ quản lý sản xuất chọn khoảng tháng A đến B và bấm đóng sổ.
*   Lệnh `done` vào gói theo tháng `done_at`; lệnh `cancelled` theo tháng tạo.
*   Đóng sổ tự do theo khoảng tháng, nhưng không được chạm tháng hiện tại: khoảng phải kết thúc trước ngày đầu tháng hiện tại. Ví dụ đang ở tháng 10 thì đóng được đến 30/09 và lùi về trước.
*   Chỉ xét lệnh đã phát hành; nháp chưa phát hành không chặn đóng sổ.
*   Mỗi khoảng tháng chỉ đóng gói một lần, phải trọn vẹn và không chồng lấn với khoảng đã đóng: nếu trong khoảng còn lệnh không ở trạng thái Đã hoàn thành hoặc Đã hủy hoặc giao với gói cũ thì từ chối cả khoảng.
*   Gói là ZIP chứa `archive.sqlite`, `manifest.json` và checksum SHA-256 của `archive.sqlite`; checksum lưu trong manifest và cột `checksum`. Tên `printwork-YYYY-MM_YYYY-MM.zip`, lưu trong `Setup/PrintWork/backup/archive/` để Hyper Backup phủ tới.
*   Mỗi lần đóng sổ ghi `archive_packages` và `audit.log`.
*   Shell văn phòng xem gói qua route `GET /api/archive/{id}/orders`: server đọc `archive.sqlite` trong gói và trả JSON; client không mở file cục bộ, không cần QtSql.
*   `archive.sqlite` chứa đúng các bảng của lệnh trong khoảng: `orders`, `status_events`, `order_events`, `order_versions`, `delivery_events`, `order_post_process`, và ảnh chụp ba bảng danh mục `printers`, `materials`, `post_process` để mở lại vẫn đọc được tên.
*   `manifest.json` ghi phiên bản app và schema, khoảng tháng, số dòng từng bảng và SHA-256 của `archive.sqlite`.
*   Gói ghi trạng thái `pending` trước khi xóa dòng, chuyển `done` sau khi xóa xong; khởi động thấy `pending` thì kiểm file rồi tiếp tục hoặc hủy.
*   Sau khi kiểm, xóa khỏi database chính theo đúng thứ tự: `delivery_events`, `status_events`, `order_events`, `order_versions`, rồi `orders`.
*   Route đăng ký thiết bị: `POST /api/devices` trả `device_id`. Route tạo bản báo cáo mới: `POST /api/reports/{id}/revisions` gọi `revise_report`. Route xem gói: `GET /api/archive/{id}/orders` và `GET /api/archive/{id}/orders/{order_id}` để lấy chi tiết và sự kiện read-only.
*   Xuất số liệu và chế độ lịch sử trên khoảng đã đóng đọc từ `archive.sqlite` của gói tương ứng.
*   Gói không chứa file in, keytab hay ảnh.

---

## Alternatives Considered

### Alternative A: Giữ Zalo, thay bảng tính bằng một trang tính

*   **Pros**: không code, chạy ngay.
*   **Cons**: không có trạng thái, không có mốc giao, không tổng hợp được theo nhân viên.
*   **Reason for Rejection**: owner cần bản ghi và báo cáo tự động.

### Alternative B: Nhiều component trong một lệnh

*   **Pros**: gộp nhiều file vào một lệnh.
*   **Cons**: bảng phụ, công thức m², hai implementation, test vector.
*   **Reason for Rejection**: owner chốt mỗi lệnh một file và diện tích tính từ chiều dài, chiều rộng, số lượng.

### Alternative C: Tính hư hao theo thời gian và tốc độ máy in

*   **Pros**: phản ánh hao hụt khi hủy muộn.
*   **Cons**: là phỏng đoán, cần warm-up, tốc độ máy, hệ số chưa kiểm chứng.
*   **Reason for Rejection**: owner bỏ, chỉ thống kê lệnh Done.

### Alternative D: Cho Đã hủy quay lại Chưa hoàn thành

*   **Pros**: sửa được hủy nhầm.
*   **Cons**: làm số liệu tháng đổi sau khi đã trả.
*   **Reason for Rejection**: owner chọn trạng thái cuối; lệnh vẫn xóa được ở shell văn phòng.

### Alternative E: báo cáo đọc trạng thái sống

*   **Pros**: đơn giản.
*   **Cons**: số lương đổi sau khi đã trả.
*   **Reason for Rejection**: cần mốc chốt.

### Alternative F: Hai bộ cài client

*   **Pros**: máy xưởng không mang code văn phòng.
*   **Cons**: hai đường cập nhật, dễ lệch phiên bản.
*   **Reason for Rejection**: owner muốn một bộ cài.

---

## Non-Functional Requirements

*   **Máy xưởng yếu.** 6 GB RAM, còn chạy RIP. Không nhúng Chromium; Qt Widgets; nạp theo trang; dưới 150 MB RAM khi mở danh sách.
*   **An toàn dữ liệu lương.** báo cáo đã chốt không đổi; sửa muộn ghi nhận lệch; xóa có cảnh báo và audit.
*   **Bảo mật.** Token lưu hash; không lưu mật khẩu; giới hạn đăng nhập sai.
*   **Rollout.** Thay image và restart; migration khi khởi động; backup trước khi nâng.

### Risks and Success Metrics

*   **Khóa tài khoản AD.** Đăng nhập sai liên tục có thể khóa tài khoản. Giảm thiểu: đếm và chặn theo ngưỡng, không tự retry.
*   **Toàn vẹn bản cập nhật.** Client tải gói từ hostname; không có chữ ký thì có thể chạy mã lạ. Giảm thiểu: phát hành kèm SHA-256, dev đặt `min_version`.
*   **Kerberos phía client.** Chưa đo AS-REQ từ Rust. Đạt: đăng nhập bằng `In01` trên server thật.
*   **TLS từ Windows 7.** Đạt: WSS từ đúng máy xưởng.
*   **Đường dẫn chết sau 14 ngày.** Đạt: giao diện hiện đường dẫn cũ, không lỗi.
*   **SQLite một writer.** Đạt: 50 command đồng thời không mất dữ liệu.
*   **Backup.** Đạt: phục hồi bản ngoài và đăng nhập lại được.
*   **Chứng chỉ hết hạn.** Đạt: gia hạn xong không đổi cấu hình client.

---

### Additional Resources

*   `docs/domain.md`
*   `.dev/egm/concepts_brief.md`
*   `docs/STATE.md`

### Future Improvements

*   **Dashboard và biểu đồ.**
*   **Lịch sử xóa** cho quản lý đối soát.

---

## Detailed Implementation Plan

### Target Files to Create/Modify

#### 1. `server/Cargo.toml` (Đã có, sửa)

*   **Proposed Changes**: axum (feature `ws`), tokio, rusqlite bundled, ldap3 gssapi, libgssapi, serde, serde_json, sha2, rand, zip, tracing, tracing-subscriber, toml, csv, rust_xlsxwriter; đang có `thiserror` và dev-dep `tempfile`.

#### 2. `server/src/main.rs` (Đã có, sửa)

*   **Proposed Changes**: Đọc TOML, mở DB với WAL và foreign_keys, chạy migration, dựng router.

#### 3. `server/src/db.rs` (Đã có, sửa)

*   **Proposed Changes**: Pool một writer, `busy_timeout`, migration runner có checksum, seed reason catalog và settings mặc định.

#### 3b. `server/src/numbering.rs` (Create)

*   **Proposed Changes**: Cấp số theo năm trong `BEGIN IMMEDIATE`, dựng `order_year`/`order_seq`, kiểm trần 999 999 999, chuẩn hóa input tìm kiếm và tính cận trên prefix; hàm tính năm theo +07:00.

#### 3c. `server/src/krb5.rs`, `server/src/ad.rs`, `server/build.rs`, `server/src/krb5_shim.c` (Create)

*   **Proposed Changes**: Kiểm mật khẩu bằng libkrb5 qua shim C, chỉ build trên Linux; bind AD qua LDAP v3 + GSSAPI bằng keytab, tìm user theo `sAMAccountName`, trả DN và display name; đổi các lỗi credential thành `InvalidCredentials`, lỗi hạ tầng thành `DirectoryUnavailable`.

#### 4. `server/src/auth.rs` (Create)

*   **Proposed Changes**: AS-REQ bằng mật khẩu, bind GSSAPI bằng keytab, đọc DN, map OU sang role.

#### 5. `server/src/session.rs` (Create)

*   **Proposed Changes**: Cấp token, lưu hash, tra lại OU mỗi 60 giây, fail-closed khi LDAP lỗi.

#### 6. `server/src/commands.rs` (Create)

*   **Proposed Changes**: Envelope command, idempotency theo `command_id`, một writer, trả 409 khi lệch trạng thái.

#### 7. `server/src/orders.rs` (Create)

*   **Proposed Changes**: Tạo, sửa, phát hành, đổi trạng thái, ghi `order_versions`, lọc theo `performer_username`.

#### 8. `server/src/status.rs` (Create)

*   **Proposed Changes**: Máy trạng thái ba giá trị, ma trận sáu chuyển, điều kiện lý do theo role.

#### 9. `server/src/delivery.rs` (Create)

*   **Proposed Changes**: `delivery_seq`, ba mốc, đẩy bù, chống trùng.

#### 10. `server/src/ws.rs` (Create)

*   **Proposed Changes**: WebSocket, hello, resume từ `change_log`, ping/pong, kênh office và workshop.

#### 11. `server/src/reports.rs` (Create)

*   **Proposed Changes**: Ảnh chụp tháng, bản sửa, hai chế độ xem lịch sử và hiện tại.


#### 12. `server/src/export.rs` (Create)

*   **Proposed Changes**: CSV UTF-8 BOM và XLSX từ cùng cấu trúc xuất số liệu.

#### 13. `server/src/reasons.rs` (Create)

*   **Proposed Changes**: Đọc và ghi `reason_catalog`, seed mặc định, ẩn thay vì xóa.

#### 14. `server/src/config.rs` (Đã có, sửa)

*   **Proposed Changes**: Đọc TOML lúc khởi động và cung cấp getter; không ghi cấu hình lúc chạy; lịch báo cáo lưu bảng `settings`, sửa qua `update_settings` bởi người văn phòng.

#### 15. `scripts/backup/printwork-dump.sh` (Create)

*   **Proposed Changes**: Mở database bằng `sqlite3` và chạy `.backup` ra file theo ngày, copy `printwork.toml` và `audit.log` vào cùng thư mục, giữ 14 bản; chạy bằng DSM Task Scheduler.

#### 16. `server/src/routes/*.rs` (Create)

*   **Proposed Changes**: `login`, `orders`, `commands`, `exports`, `export`, `archive`, `catalogs`, `settings`, `version`, `ws`, `healthz`.

#### 17. `server/migrations/0001_init.sql` (Đã có, sửa; đóng băng sau lần deploy thật đầu tiên)

*   **Proposed Changes**: Toàn bộ bảng, index, seed.

#### 18. `m2-core/` và `contracts/` (Remove)

*   **Proposed Changes**: Không còn dùng; xóa khỏi plan và repo sau khi owner duyệt.

#### 19. `apps/client/CMakeLists.txt` (Create)

*   **Proposed Changes**: Một binary, Qt Widgets, Network, WebSockets.

#### 20. `apps/client/src/main.cpp` (Create)

*   **Proposed Changes**: Single-instance, đọc QSettings, kiểm phiên bản, mở đăng nhập.

#### 21. `apps/client/src/LoginWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Đăng nhập, nhận role, chuyển MainWindow.

#### 22. `apps/client/src/MainWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Router role sang OfficeShell hoặc WorkshopShell.

#### 23. `apps/client/src/OfficeShell.h`, `.cpp` (Create)

*   **Proposed Changes**: Tạo lệnh, danh sách, báo cáo, Settings.

#### 24. `apps/client/src/WorkshopShell.h`, `.cpp` (Create)

*   **Proposed Changes**: Danh sách, chi tiết, đổi trạng thái.

#### 25. `apps/client/src/OrderForm.h`, `.cpp` (Create)

*   **Proposed Changes**: Khách hàng, người phụ trách, ngày, chiều dài, chiều rộng, số lượng, máy in, vật liệu, post-process, đường dẫn; mở dần trường sau khi có dài và rộng; lọc máy in và vật liệu theo khổ và theo nhau.

#### 26. `apps/client/src/ExportWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Chọn tháng, chốt, xem lệch, export.

#### 27. `apps/client/src/SettingsWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Đặt lịch báo cáo tháng, chạy tay, xem các phiên bản, quản lý danh mục lý do, máy in, vật liệu, post-process; lịch cho office; danh mục chỉ manager.

#### 28. `apps/client/src/ReasonInput.h`, `.cpp` (Create)

*   **Proposed Changes**: Combo và ô nhập tay "Khác".

#### 29. `apps/client/src/TrayController.h`, `.cpp` (Create)

*   **Proposed Changes**: Khay, menu, balloon, đóng xuống khay.

#### 30. `apps/client/src/ApiClient.h`, `.cpp` (Create)

*   **Proposed Changes**: REST, token, 409/422.

#### 31. `apps/client/src/WsClient.h`, `.cpp` (Create)

*   **Proposed Changes**: QWebSocket, ping 25 giây, resume, ack.

#### 32. `apps/client/tests/*.cpp` (Create)

*   **Proposed Changes**: Test trạng thái, xuất số liệu, lý do, router role.

#### 33. `container/Dockerfile` (Create)

*   **Proposed Changes**: Hai tầng, cài `libsasl2-modules-gssapi-mit`.

#### 34. `container/printwork.toml.example` (Create)

*   **Proposed Changes**: Mẫu cấu hình đầy đủ.

#### 35. `docs/operations/printwork-server.md` (Create)

*   **Proposed Changes**: Runbook cài, backup, phục hồi, xoay keytab.

#### 36. `server/src/archive.rs` (Create)

*   **Proposed Changes**: Chọn lệnh theo tháng báo cáo hoặc tháng tạo, tạo ZIP với `archive.sqlite` và manifest, tính checksum, xóa dòng đã đóng gói sau khi kiểm.

#### 37. `apps/client/src/ArchiveWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Chọn khoảng tháng, bấm đóng sổ, mở gói read-only để xem lệnh và sự kiện; chỉ shell văn phòng.

#### 38. `server/tests/archive.rs` (Create)

*   **Proposed Changes**: Test round trip: tạo gói, mở lại, so số dòng và tổng diện tích với trước khi đóng; xóa dòng chỉ sau khi gói hợp lệ.

#### 39. `server/src/catalog.rs` (Create)

*   **Proposed Changes**: Đọc và ghi máy in, vật liệu, quan hệ máy in–vật liệu, post-process; lọc theo khổ và theo nhau.

#### 40. `server/src/scheduler.rs` (Create)

*   **Proposed Changes**: Chạy báo cáo tháng theo lịch trong `settings` và `timezone`; chạy bù sau downtime; sinh báo cáo bù với `anchor_at` là ngày cuối tháng.

### Verification Plan

*   **Publish gate**: thiếu khách hàng, người phụ trách, người thực hiện, ngày nhận, dài, rộng, số lượng, máy in, vật liệu hoặc đường dẫn thì chặn tại field.
*   **Đóng sổ trùng**: khoảng đã có bị từ chối; khoảng còn lệnh không ở trạng thái Đã hoàn thành hoặc Đã hủy bị từ chối cả khoảng.
*   **Build**: `cargo build --workspace`, `cmake --build build`, build lại trong Dockerfile.
*   **Kích thước**: `min(dài, rộng)` vượt khổ máy in thì báo lỗi; lọc vật liệu theo máy in và ngược lại; diện tích khớp công thức.
*   **Scheduler**: chạy đúng giờ Việt Nam, chạy bù sau downtime, báo cáo bù có `anchor_at` bằng ngày cuối tháng.
*   **Command**: retry cùng `command_id` không sinh hai event; `expected_status` lệch trả 422 kèm trạng thái hiện tại.
*   **Path**: đường dẫn tuyệt đối, chứa `..`, sai số đoạn (khác ba đoạn) hoặc đuôi ngoài allowlist bị từ chối.
*   **Mã lệnh**: ranh giới năm 23:59:59 và 00:00:00 giờ Việt Nam; số đầu năm là 000001; xóa lệnh số cao nhất rồi tạo lệnh mới không cấp lại; retry cùng `command_id` không đốt thêm số; `PW-202` khớp nhiều năm; chặn 999 999 999 trả 422.
*   **Resume**: client offline trong lúc lệnh bị xóa, mở lại nhận dòng xóa từ `change_log`; tập nhận qua WebSocket bằng đúng tập `GET /api/orders` cho cả ba role.
*   **Phục hồi**: sau restore, bộ đếm được đặt lại theo số cao nhất đã cấp, kiểm bằng `audit.log`.
*   **Catalog**: máy in, vật liệu, post-process, lý do thêm sửa ẩn được; seed mặc định; event giữ nhãn cũ.
*   **Chuyển trạng thái**: sáu ca đúng ma trận; nháp hủy không cần lý do; nhân viên in đánh Hoàn thành không cần lý do; văn phòng trả lại và hủy cần lý do, trừ quản lý; Đã hủy không có đường ra.
*   **Version**: sửa ở nháp không tạo version; sửa sau phát hành tạo một dòng `order_versions` với ảnh chụp cũ, lý do và người sửa.
*   **Xóa**: chỉ lệnh Đã hủy xóa được; lệnh ở trạng thái khác trả lỗi; audit có lý do.
*   **Hai chế độ xem**: báo cáo và xuất thủ công hiện đủ version kèm lý do ở chế độ lịch sử, chỉ dữ liệu mới nhất ở chế độ hiện tại.
*   **Tầm nhìn xưởng**: nhân viên in chỉ nhận danh sách có `performer_username` của mình; gọi API lệnh người khác trả 403.
*   **Auth**: đăng nhập `In01`, OU lạ bị từ chối, LDAP lỗi trả 503, sai nhiều lần bị chặn.
*   **Delivery**: hai máy, mất mạng, đẩy bù, ba mốc; resume từ `change_log` trả lệnh mới trong 10 giây sau khi nối lại.
*   **Latency**: đo lệnh tới máy đang mở trong 5 giây, ghi kết quả vào Lô 1.
*   **Backup**: dump, copy `printwork.toml` và `audit.log`, phục hồi, đăng nhập lại.
*   **Client**: khay, thông báo tắt, cập nhật, single-instance.

---

## Disposition sau review 29/10

| Finding | Trạng thái | Nơi xử lý |
| --- | --- | --- |
| Schema, design, plan lệch nhau | Đã sửa | Mô hình dữ liệu, Detailed Implementation Plan, plan lô 1 bước 1b |
| Quyền xem "lệnh tôi tạo" | Đã chốt | `assignee` là người tạo và người phụ trách, không có `created_by`; đổi người phụ trách chuyển quyền xem |
| Ai đóng sổ | Đã chốt | Chỉ quản lý sản xuất đóng và xem archive |
| 409 và 422 | Đã sửa | Command và Verification Plan |
| `hello` và `resume` | Đã sửa | Kênh WebSocket |
| `change_log` kind, epoch, retention | Đã sửa một phần | Mô hình dữ liệu và Kênh WebSocket; retention chốt khi làm bước 4 |
| Archive thiếu danh mục, thiếu trạng thái | Đã sửa | Đóng sổ và `archive_packages` |
| `done_at` | Đã sửa | Trạng thái |
| Nháp khóa đóng sổ | Đã sửa | Đóng sổ chỉ xét lệnh đã phát hành |
| Checksum migration | Đã sửa thiết kế | `schema_migrations`; code ở bước 1b |
| Phụ thuộc và route | Đã sửa một phần | Detailed Implementation Plan; route bảng đầy đủ khi làm bước 3 |
| Khối lượng, tiêu chí sản phẩm, cutover | Chưa sửa | Cần owner cung cấp số liệu |
| Một NAS, RTO, hạn chứng chỉ | Chưa sửa | Cần owner quyết mức chấp nhận |
| Format đóng băng | Đã chốt | `order_code` là cột TEXT thường, đổi format chỉ update dữ liệu và hàm dựng |

## Chú giải thuật ngữ

*   **bản ghi lệnh**: một dòng trong `orders`, gồm file, diện tích, số lượng và trạng thái.
*   **xóa hẳn**: xóa lệnh và event khỏi database; ảnh chụp báo cáo vẫn còn.
*   **mốc giao**: một trong ba dấu đã gửi, đã nhận, đã xem.
*   **xuất số liệu thủ công**: bản `manual` theo khoảng ngày, chỉ đọc, không đổi trạng thái lệnh.
*   **reason catalog**: danh mục lý do do quản lý sửa, có seed mặc định.
*   **Lô 1**: giai đoạn dựng hạ tầng trên NAS trước khi viết code.






























