# Lệnh sản xuất và báo cáo diện tích in

* **Author:** DSH agent, owner quyết định nghiệp vụ.
* **Status:** Draft, chưa duyệt.
* **Date:** 2026-10-29.

---

## Overview

PrintWork ghi mỗi lệnh in thành một bản ghi dùng chung giữa văn phòng và xưởng. Mỗi lệnh có đúng một file xuất in; diện tích tính từ chiều dài, chiều rộng và số lượng; máy in, vật liệu và post-process chọn từ danh mục. Cuối tháng, quản lý hoặc điều phối viên chốt báo cáo; các lệnh đã Done chuyển sang Đã báo cáo, và báo cáo đã chốt không đổi nữa.

## The Problem

Hôm nay chưa có phần mềm quản lý lệnh in. Điều phối viên nhắn Zalo hoặc gọi điện xuống xưởng; xưởng vào Synology Drive lấy file trên NAS.

*   Không có bản ghi lệnh. Muốn biết tháng trước in những gì phải dựng lại từ tin nhắn.
*   Không ai tổng hợp diện tích in theo nhân viên để tính lương.
*   Không ai biết lệnh nào xong. Trạng thái nằm trong đầu nhân viên in.
*   File nằm trong `SanXuat`, có worker dọn hai tuần một lần, nên đường dẫn cũ sẽ chết.

Zalo gửi được nội dung xuống xưởng. Cái thiếu là bản ghi có cấu trúc và con số tổng hợp đáng tin.

## Goals

*   **Bản ghi lệnh có địa chỉ.** Mỗi lệnh có mã, khách hàng, nhân viên phụ trách, ngày nhận, một file, diện tích, số lượng, và lịch sử trạng thái. Mở lại sau nhiều tháng vẫn đọc được.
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
*   **Then**: diện tích tính từ dài, rộng, số lượng; lệnh có mã, trạng thái Chưa hoàn thành, được đẩy tới máy của nhân viên phụ trách; thiếu trường bắt buộc hoặc máy in không vừa khổ thì chặn tại field.

### CUJ 2: Nhân viên in nhận và đổi trạng thái

*   **Given**: máy xưởng đang mở app, đã đăng nhập.
*   **When**: lệnh mới tới; nhân viên mở chi tiết rồi bấm Hoàn thành hoặc Hủy kèm lý do.
*   **Then**: văn phòng thấy trạng thái mới trong 5 giây; lịch sử ghi người đổi, thời điểm, lý do.

### CUJ 3: Chốt báo cáo tháng

*   **Given**: tháng đã có lệnh Done, lịch báo cáo do văn phòng đặt trong client settings.
*   **When**: đến lịch, server tự chạy; nếu lịch lỗi hoặc máy tắt, người văn phòng bấm chạy tay.
*   **Then**: server tạo phiên bản 1 đúng lịch, các lệnh Done của tháng chuyển sang Đã báo cáo, ảnh chụp lưu trong `report_lines`; xuất số liệu nhóm theo nhân viên; export CSV và XLSX khớp phiên bản mới nhất.

### CUJ 4: Sửa lệnh sau khi đã báo cáo

*   **Given**: lệnh đã báo cáo trong vòng 15 ngày.
*   **When**: người có quyền sửa các trường nội dung — khách hàng, người phụ trách, ngày nhận, dài, rộng, số lượng, máy in, vật liệu, post-process, đường dẫn — kèm lý do.
*   **Then**: báo cáo đã chốt không đổi; báo cáo đánh dấu lệnh lệch, ghi lý do và người sửa; quá 15 ngày thì không sửa được.

### CUJ 5: Xóa lệnh

*   **Given**: người dùng ở shell văn phòng; nếu lệnh đã `reported` thì báo cáo tháng đó chưa quá 15 ngày kể từ `anchor_at`.
*   **When**: người dùng bấm xóa; nếu lệnh đã nằm trong báo cáo thì có cảnh báo xác nhận.
*   **Then**: lệnh và event bị xóa hẳn; ảnh chụp báo cáo đã chốt vẫn còn nguyên.

### CUJ 6: Ba mốc giao

*   **Given**: máy xưởng đang chạy, đã đăng nhập.
*   **When**: server đẩy lệnh; client nhận gói, mở chi tiết.
*   **Then**: văn phòng thấy lần lượt đã gửi, đã nhận, đã xem; máy offline thì gửi bù khi nối lại.

### CUJ 7: Đóng sổ theo khoảng tháng

*   **Given**: quản lý hoặc điều phối viên ở shell văn phòng.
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
SQLite        KDC 88        LDAP 389 (GSSAPI)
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
2.  Server gửi AS-REQ tới KDC bằng mật khẩu người dùng để xác thực, giữ TGT trong bộ nhớ. Server đếm số lần sai theo tài khoản và chặn sau ngưỡng cấu hình, không tự retry, để không làm khóa tài khoản AD.
3.  Server bind LDAP bằng GSSAPI với `printwork-svc` và keytab, tìm user theo `sAMAccountName`, lấy DN.
4.  Server lấy OU đầu tiên trong DN, ánh xạ role; OU lạ bị từ chối.
5.  Server cấp token ngẫu nhiên, lưu hash trong `sessions` kèm role, `role_checked_at`, hạn.
6.  Mỗi command tra lại OU nếu cache quá 60 giây; directory là nguồn sự thật, LDAP lỗi thì trả 503.

Ánh xạ OU: `Administration Dept.` là `manager`, `Office Dept.` là `coordinator`, `Production Dept.` là `operator`.

Keytab lưu `/config/printwork.keytab`, quyền 600, mount read-only, xoay 6 tháng.

### Mô hình dữ liệu

SQLite, WAL, mọi thời điểm lưu số nguyên milli-giây UTC.

*   `orders(id, code UNIQUE, customer, assignee_username, assignee_display_name, received_at, published_at, done_at, status, length_mm, width_mm, quantity, area_m2, printer_id, material_id, file_rel_path, path_created_at, dim_unit, area_unit, reported_at, report_period, updated_seq, created_at)`; `code` sinh theo mẫu `PW-YYYYMMDD-NNN`, không sửa được; `updated_seq` tăng toàn cục mỗi khi lệnh đổi, dùng cho long-poll.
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
*   `reports(id, type, period, version, range_from, range_to, created_at, created_by, anchor_at, row_count, total_m2)`; `type` là `auto`, `auto_revision` hoặc `manual`; `UNIQUE(period, version)` cho hai loại tự động, xuất số liệu thủ công không có `period`.
*   `report_lines(report_id, order_id, code, assignee_username, assignee_display_name, area_mm2, area_m2, quantity, done_at)`; `area_mm2` là số nguyên dùng để cộng tổng, `area_m2` chỉ để hiển thị; `order_id` chỉ là giá trị tham chiếu, không đặt khóa ngoại.
*   `report_deviations(report_id, order_id, change_type, field, old_value, new_value, reason_label, actor, occurred_at)`; `change_type` là `updated` hoặc `deleted`; không đặt khóa ngoại.
*   `archive_packages(id, path, period_from, period_to, row_count, checksum, created_by, created_at)` với `UNIQUE(period_from, period_to)`.
*   `commands(id, command_id UNIQUE, type, order_id, payload_json, actor, applied_at, result)`
*   `settings(key, value, updated_at, updated_by)`
*   `schema_migrations(version, applied_at)`

`delivery_events` duy nhất theo `(order_id, device_id, delivery_seq)`, không unique trên `command_id` vì một lần phát hành ghi nhiều dòng `sent` cho nhiều máy.

Khóa ngoại sang `orders(id)` có `ON DELETE CASCADE`, trừ `report_lines`, `report_deviations` và `commands`: ba bảng này giữ ảnh chụp và idempotency nên không đặt khóa ngoại cascade; `commands.order_id` chỉ là giá trị tham chiếu.

`area_m2` là số thập phân 6 chữ số, lớn hơn 0 và không quá 100 000; đủ để hiển thị mm². `quantity` là số nguyên dương. Công thức tính trên số nguyên mm² rồi mới đổi ra m² và làm tròn một lần.

### Trạng thái

| Từ | Sang | Ai được làm | Reason |
| --- | --- | --- | --- |
| `not_started` | `done` | cả ba role | Không bắt buộc |
| `done` | `not_started` | cả ba role | Bắt buộc, trừ manager |
| `not_started` | `cancelled` | cả ba role | Bắt buộc, trừ manager |
| `done` | `cancelled` | cả ba role | Bắt buộc, trừ manager |
| `done` | `reported` | coordinator, manager bấm tay | Hệ thống ghi |
| `done` | `reported` | `system` khi báo cáo tự chạy | Hệ thống ghi |

*   `cancelled` và `reported` là trạng thái cuối; không có dòng chuyển tiếp ra khỏi hai trạng thái này.
*   Nhãn hiển thị cố định: `not_started` là Chưa hoàn thành, `done` là Hoàn thành, `cancelled` là Đã hủy, `reported` là Đã báo cáo.
*   `reported` trong 15 ngày đầu sửa được các trường nội dung, trừ `done_at`, `reported_at`, `report_period`, `code`; quá 15 ngày khóa sửa và khóa xóa.
*   `done_at` ghi lần đầu khi vào `done`; quay lại `not_started` thì giữ nguyên, lần vào `done` sau ghi đè bằng thời điểm mới nhất. xuất số liệu lấy tháng theo `done_at` mới nhất tính đến lúc chốt.
*   Khi chốt, server ghi `reported_at` và `report_period` cho từng lệnh; `reported_at` chỉ là dấu lệnh đã vào một bản báo cáo, cửa sổ 15 ngày tính theo `anchor_at` của báo cáo.
*   Manager không nhập reason; hệ thống ghi `Quản lý sản xuất - <display_name>`.

### Xóa lệnh

*   Không có lưu trữ; xóa là xóa hẳn, cascade event và dữ liệu liên quan.
*   Người dùng shell văn phòng, gồm manager và coordinator, đều xóa được; operator không có quyền.
*   Lệnh đã nằm trong báo cáo: hiện cảnh báo xác nhận trước khi xóa.
*   Lệnh `reported` quá 15 ngày thì không xóa được.
*   Xóa bắt buộc `reason_code` từ danh mục `delete`; lý do ghi vào `audit.log` cùng actor, mã lệnh, trạng thái và thời điểm.

### Lý do

*   Ba danh mục: `status` cho đổi trạng thái, `delete` cho xóa, `revision` cho sửa sau báo cáo.
*   Có seed mặc định nhà máy; manager thêm, sửa, ẩn, đổi thứ tự, khôi phục mặc định.
*   Một widget dùng chung: combo, mục "Khác" ở cuối, chọn thì hiện ô nhập tay.
*   Event lưu cả `code` và nhãn tại thời điểm dùng, để sửa danh mục sau không làm đổi lịch sử.

### Command

*   Mọi thay đổi nghiệp vụ đi qua `POST /api/commands` với `command_id`, `type`, `expected_status`, `payload`.
*   Type: `create_order`, `update_order`, `publish_order`, `change_status`, `delete_order`, `finalize_report`, `revise_report`, `create_manual_export`, `pack_archive`, `create_printer`, `update_printer`, `create_material`, `update_material`, `create_post_process`, `update_post_process`, `create_reason`, `update_reason`, `update_settings`.
*   Phát hành, đổi trạng thái, xóa, chốt báo cáo đều idempotent theo `command_id`; retry trả kết quả cũ.
*   Ngoại lệ hạ tầng ghi ngoài command: login và tra OU ghi `sessions`, ack và đăng ký thiết bị ghi thẳng `delivery_events` và `devices`, export ghi `audit.log`, migration ghi schema. Báo cáo tự chạy dùng `finalize_report` với actor `system`; bản bấm tay dùng actor là người bấm.
*   Một luồng ghi duy nhất; SQLite mở với `busy_timeout` 5 giây, `journal_mode=WAL`, `foreign_keys=ON`.
*   Sai `expected_status` trả 409 kèm trạng thái hiện tại.

### Giao lệnh

*   Khi phát hành, server cấp `delivery_seq` và tạo một dòng `queued` cho mọi thiết bị đang hoạt động của nhân viên phụ trách; gói vào socket thì chuyển `queued` sang `sent`, nhận ack thì ghi `delivered`, mở chi tiết thì ghi `seen`.
*   Máy offline vẫn có dòng `queued`, nên `resume` biết phải đẩy đơn nào; `sent` chỉ ghi khi gói thật sự vào socket.
*   Đổi người phụ trách sau phát hành: tạo dòng `queued` cho máy người mới và đánh dấu bản cũ là `superseded`, để máy cũ không hiện lệnh nữa.
*   Đẩy lại không tạo dòng mới: `sent` ghi lần đầu, lần sau chỉ cập nhật `last_sent_at`.
*   Client gửi `resume` kèm `last_acked_seq`; server đẩy bù.

### Kênh WebSocket

*   `wss://<host>/ws` với token trong header; server gửi `hello`, client gửi `resume`.
*   Ping 25 giây; quá một chu kỳ không phản hồi thì nối lại với backoff.
*   Fallback long-poll `GET /api/orders?updated_after=<seq>` mỗi 5 giây nếu proxy không nâng cấp được.

### Kích thước, diện tích và danh mục

*   Người dùng nhập chiều dài và chiều rộng trước; các trường số lượng, máy in, vật liệu chỉ mở sau khi hai trường này hợp lệ.
*   Database lưu `length_mm` và `width_mm` là số nguyên mm; diện tích lưu `area_m2` kiểu số thập phân 6 chữ số, tính từ tổng mm² rồi làm tròn một lần. Tổng diện tích của xuất số liệu cộng trên số nguyên mm² trước khi làm tròn.
*   Mỗi lệnh lưu hai đơn vị hiển thị: `dim_unit` cho dài rộng (mm, cm, m) và `area_unit` cho diện tích (mm², cm², m²); client đổi đơn vị hiển thị theo lệnh, server vẫn lưu mm và m².
*   Máy in có `max_width_mm`; chiều dài không giới hạn vì dùng cuộn.
*   Điều kiện vừa khổ: `min(dài, rộng) <= max_width_mm` của máy in, vì file xoay được.
*   Máy in và vật liệu lọc lẫn nhau: chọn máy in thì danh sách vật liệu chỉ còn vật liệu máy đó in được; chọn vật liệu trước thì danh sách máy in chỉ còn máy phù hợp khổ và in được vật liệu đó.
*   Đổi kích thước tự do; nếu máy in đang chọn không còn vừa khổ thì báo lỗi tại field và bắt chọn lại.
*   Post-process là danh mục riêng, một lệnh chọn được nhiều mục.
*   Phát hành cần khách hàng, người phụ trách, ngày nhận, dài, rộng, số lượng, máy in, vật liệu và đường dẫn; post-process không bắt buộc.

### Đường dẫn file

*   Lưu đường dẫn tương đối từ gốc `SanXuat`; client ghép gốc cấu hình theo máy.
*   Server từ chối đường dẫn tuyệt đối, chứa `..`, đúng ba đoạn, hoặc đuôi ngoài allowlist.
*   Không kiểm tra tồn tại; giao diện hiện tuổi đường dẫn.

### Cấu hình và triển khai

*   TOML: `listen`, `db_path`, `backup_dir`, `archive_dir`, `audit_path`, `realm`, `kdc`, `base_dn`, `ou_role_map`, `allowed_extensions`, `session_ttl_minutes`, `ws_ping_seconds`, `login_lockout_attempts`, `min_version`, `timezone`, `log_level`.
*   Container chạy `--memory=512m`, health check mỗi phút, restart `unless-stopped`, chỉ bind `127.0.0.1:8080`.
*   Reverse proxy `printwork.nas-adver-tt-hq.synology.me` → `127.0.0.1:8080`, bật WebSocket, chứng chỉ wildcard hết hạn 14/01/2027.
*   Log container 10 MB nhân 3 bản; `audit.log` 90 ngày; probe ngoài từ máy văn phòng mỗi 5 phút.

### Sao lưu

*   Không có job backup trong app và không có màn hình đặt lịch.
*   DSM Task Scheduler chạy script hằng ngày: `sqlite3` mở database và dùng `.backup` ghi ra `/volume1/Setup/PrintWork/backup/printwork-YYYYMMDD.db`, giữ 14 bản.
*   Script cũng copy `printwork.toml` và `audit.log` vào cùng thư mục backup, để bản ngoài có đủ ba thành phần.
*   Hyper Backup sao lưu thư mục `/backup`, gồm cả `archive/`, lên Google Drive sau khi script xong.
*   Bản ngoài gồm database dump, `printwork.toml`, `audit.log`; không gồm file in, image hay keytab.
*   Phục hồi phải tạo lại keytab và đăng nhập thử. Script dùng `sqlite3` của DSM; quyền đọc database và WAL được kiểm trong Lô 1.

### Báo cáo tháng

*   Người dùng văn phòng đặt lịch báo cáo tháng trong client settings, lưu ở bảng `settings`; server tự chạy theo lịch bằng `finalize_report` với actor `system`, tạo phiên bản 1 và ghi `anchor_at`.
*   Ngày lập bản đầu, ghi ở `anchor_at`, là mốc duy nhất cho cửa sổ 15 ngày của cả tháng; `reported_at` của từng lệnh chỉ là dấu lần đầu lệnh vào một bản báo cáo, không dùng để tính cửa sổ.
*   Trong 15 ngày, nếu lệnh trong báo cáo sai lệch, người văn phòng gửi command `revise_report`, idempotent theo `command_id`: server chụp lại toàn bộ tháng với số phiên bản tăng, giữ nguyên bản cũ, không hủy bản nào. Mỗi bản có ngày giờ lập và người lập.
*   Quá 15 ngày thì không tạo bản mới, không sửa lệnh, không xóa lệnh.
*   Mọi báo cáo và xuất số liệu hiển thị ngày giờ tạo, người tạo và loại: `auto`, `auto_revision` kèm số phiên bản, hoặc `manual`.
*   Xuất số liệu thủ công: người văn phòng chọn khoảng ngày A đến B, chụp các lệnh `done` có `done_at` trong khoảng; chỉ xuất số liệu, không chuyển trạng thái, không có mốc 15 ngày.
*   Export đọc bản mới nhất của kỳ tự động, hoặc bản thủ công được chọn; xem được các bản cũ. Tên file tự động `printwork-report-YYYY-MM-vN.csv`, thủ công `printwork-report-YYYYMMDD-YYYYMMDD.csv`.
*   Cột: nhân viên, số lệnh, tổng diện tích, tổng số lượng.
*   CSV dùng dấu chấm phẩy phân cách, số thập phân dấu phẩy, quote theo RFC 4180, có BOM; XLSX lưu số thật.
*   Sửa lệnh `reported` trong cửa sổ: `update_order` chỉ sửa lệnh và đánh dấu lệch chờ; báo cáo không đổi cho đến khi người văn phòng gửi `revise_report` để tạo bản mới gồm các thay đổi đó.
*   Sửa lệnh trong 15 ngày ghi `report_deviations` của bản mới; bản cũ giữ nguyên.

### Đóng sổ

*   Quản lý và điều phối viên chọn khoảng tháng A đến B và bấm đóng sổ.
*   Lệnh vào gói theo tháng báo cáo nếu đã báo cáo; lệnh `cancelled` chưa từng báo cáo thì theo tháng tạo. Lệnh `done` chỉ đóng gói khi đã `reported`, để không mất diện tích khỏi xuất số liệu lương.
*   Chỉ đóng gói tháng đã kết thúc và báo cáo của tháng đã hết cửa sổ 15 ngày; tháng chưa kết thúc hoặc còn cửa sổ thì bị từ chối.
*   Không đóng gói lệnh `reported` còn trong 15 ngày, vì lệnh đó vẫn sửa hoặc xóa được.
*   Mỗi khoảng tháng chỉ đóng gói một lần, phải trọn vẹn và không chồng lấn với khoảng đã đóng: nếu trong khoảng còn lệnh chưa đủ điều kiện hoặc giao với gói cũ thì từ chối cả khoảng.
*   Gói là ZIP chứa `archive.sqlite`, `manifest.json` và checksum SHA-256 của `archive.sqlite`; checksum lưu trong manifest và cột `checksum`. Tên `printwork-YYYY-MM_YYYY-MM.zip`, lưu trong `Setup/PrintWork/backup/archive/` để Hyper Backup phủ tới.
*   Trước khi đóng sổ, server kiểm toàn bộ khoảng: mọi tháng phải đã kết thúc, đã có báo cáo và báo cáo đã hết cửa sổ 15 ngày. Chỉ khi mọi điều kiện đạt, server tạo báo cáo bù cho tháng thiếu (actor `system`, `anchor_at` là ngày cuối tháng) và đóng gói trong cùng một transaction; lỗi thì rollback cả hai.
*   Mỗi lần đóng sổ ghi `archive_packages` và `audit.log`.
*   Shell văn phòng xem gói qua route `GET /api/archive/{id}/orders`: server đọc `archive.sqlite` trong gói và trả JSON; client không mở file cục bộ, không cần QtSql.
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

*   **Rủi ro xóa và đóng sổ.** Xóa hoặc đóng gói làm mất dữ liệu khỏi database chính. Giảm thiểu: cảnh báo khi lệnh Đã báo cáo, chặn sau 15 ngày, đóng gói chỉ xóa sau khi checksum khớp, gói nằm trong vùng Hyper Backup.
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
*   **Sửa nội dung sau phát hành** nếu cần.

---

## Detailed Implementation Plan

### Target Files to Create/Modify

#### 1. `server/Cargo.toml` (Create)

*   **Proposed Changes**: axum, tokio, rusqlite bundled, ldap3 gssapi, libgssapi, serde, tracing, toml, csv, rust_xlsxwriter.

#### 2. `server/src/main.rs` (Create)

*   **Proposed Changes**: Đọc TOML, mở DB với WAL và foreign_keys, chạy migration, dựng router.

#### 3. `server/src/db.rs` (Create)

*   **Proposed Changes**: Pool một writer, `busy_timeout`, migration runner, seed reason catalog và settings mặc định.

#### 4. `server/src/auth.rs` (Create)

*   **Proposed Changes**: AS-REQ bằng mật khẩu, bind GSSAPI bằng keytab, đọc DN, map OU sang role.

#### 5. `server/src/session.rs` (Create)

*   **Proposed Changes**: Cấp token, lưu hash, tra lại OU mỗi 60 giây, fail-closed khi LDAP lỗi.

#### 6. `server/src/commands.rs` (Create)

*   **Proposed Changes**: Envelope command, idempotency theo `command_id`, một writer, trả 409 khi lệch trạng thái.

#### 7. `server/src/orders.rs` (Create)

*   **Proposed Changes**: Tạo, sửa, phát hành, đổi trạng thái, xóa lệnh; chặn xóa lệnh Đã báo cáo quá 15 ngày.

#### 8. `server/src/status.rs` (Create)

*   **Proposed Changes**: Máy trạng thái bốn giá trị, bảng chuyển, khóa 15 ngày sau báo cáo.

#### 9. `server/src/delivery.rs` (Create)

*   **Proposed Changes**: `delivery_seq`, ba mốc, đẩy bù, chống trùng.

#### 10. `server/src/ws.rs` (Create)

*   **Proposed Changes**: WebSocket, hello, resume, ping, long-poll fallback.

#### 11. `server/src/exports.rs` (Create)

*   **Proposed Changes**: Chốt tháng, ảnh chụp JSON, chuyển lệnh sang `reported`, tổng hợp theo nhân viên.

#### 12. `server/src/export.rs` (Create)

*   **Proposed Changes**: CSV UTF-8 BOM và XLSX từ cùng cấu trúc xuất số liệu.

#### 13. `server/src/reasons.rs` (Create)

*   **Proposed Changes**: Đọc và ghi `reason_catalog`, seed mặc định, ẩn thay vì xóa.

#### 14. `server/src/config.rs` (Create)

*   **Proposed Changes**: Đọc TOML lúc khởi động và cung cấp getter; không ghi cấu hình lúc chạy; lịch báo cáo lưu bảng `settings`, sửa qua `update_settings` bởi người văn phòng.

#### 15. `scripts/backup/printwork-dump.sh` (Create)

*   **Proposed Changes**: Mở database bằng `sqlite3` và chạy `.backup` ra file theo ngày, copy `printwork.toml` và `audit.log` vào cùng thư mục, giữ 14 bản; chạy bằng DSM Task Scheduler.

#### 16. `server/src/routes/*.rs` (Create)

*   **Proposed Changes**: `login`, `orders`, `commands`, `exports`, `export`, `archive`, `catalogs`, `settings`, `version`, `ws`, `healthz`.

#### 17. `server/migrations/0001_init.sql` (Create)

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

*   **Proposed Changes**: Đặt lịch báo cáo tháng, chạy tay, xem các phiên bản, quản lý danh mục lý do, máy in, vật liệu, post-process; lịch và danh mục cho office, riêng danh mục chỉ manager.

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

*   **Publish gate**: thiếu khách hàng, người phụ trách, ngày nhận, dài, rộng, số lượng, máy in, vật liệu hoặc đường dẫn thì chặn tại field.
*   **Đóng sổ trùng**: khoảng đã có bị từ chối; khoảng còn lệnh chưa đủ điều kiện bị từ chối cả khoảng.
*   **Build**: `cargo build --workspace`, `cmake --build build`, build lại trong Dockerfile.
*   **Unit**: máy trạng thái bốn giá trị; chặn xóa lệnh Đã báo cáo quá 15 ngày; khóa sửa sau 15 ngày; seed reason.
*   **Kích thước**: `min(dài, rộng)` vượt khổ máy in thì báo lỗi; lọc vật liệu theo máy in và ngược lại; diện tích khớp công thức.
*   **Scheduler**: chạy đúng giờ Việt Nam, chạy bù sau downtime, báo cáo bù có `anchor_at` bằng ngày cuối tháng; đóng gói bị từ chối đến khi cửa sổ đóng.
*   **Manual export**: khoảng ngày A đến B chụp đúng lệnh `done`, ghi loại `manual`, không đổi trạng thái lệnh, không tạo mốc 15 ngày.
*   **Export**: chốt tháng theo `done_at` giờ Việt Nam; export đọc `report_lines` của bản mới nhất; sửa sau chốt ghi `report_deviations`.
*   **Delete**: xóa lệnh báo cảnh báo khi đã vào báo cáo; quá 15 ngày bị chặn; chỉ office xóa được; audit ghi đủ.
*   **Đóng sổ**: gói đúng khoảng tháng, checksum khớp, dòng bị xóa khỏi database chính; lệnh `reported` còn trong 15 ngày không bị đóng gói; mở gói xem được read-only; lỗi giữa đường thì không mất dòng.
*   **Command**: retry cùng `command_id` không sinh hai event; `expected_status` lệch trả 409.
*   **Path**: đường dẫn tuyệt đối, chứa `..`, đúng ba đoạn hoặc đuôi ngoài allowlist bị từ chối.
*   **Catalog**: máy in, vật liệu, post-process, lý do thêm sửa ẩn được; seed mặc định; event giữ nhãn cũ.
*   **Auth**: đăng nhập `In01`, OU lạ bị từ chối, LDAP lỗi trả 503, sai nhiều lần bị chặn.
*   **Delivery**: hai máy, mất mạng, đẩy bù, ba mốc; long-poll trả lệnh mới trong 10 giây.
*   **Latency**: đo lệnh tới máy đang mở trong 5 giây, ghi kết quả vào Lô 1.
*   **Backup**: dump, copy `printwork.toml` và `audit.log`, phục hồi, đăng nhập lại.
*   **Client**: khay, thông báo tắt, cập nhật, single-instance.

---

## Chú giải thuật ngữ

*   **bản ghi lệnh**: một dòng trong `orders`, gồm file, diện tích, số lượng và trạng thái.
*   **chốt báo cáo**: hành động tạo ảnh chụp tháng và chuyển lệnh Done sang Đã báo cáo.
*   **Đã báo cáo**: trạng thái của lệnh đã nằm trong một báo cáo tháng đã chốt.
*   **xóa hẳn**: xóa lệnh và event khỏi database; ảnh chụp báo cáo vẫn còn.
*   **mốc giao**: một trong ba dấu đã gửi, đã nhận, đã xem.
*   **báo cáo tháng**: bản `auto` hoặc bản sửa `auto_revision` của một tháng; chuyển lệnh sang `reported` và có mốc 15 ngày.
*   **xuất số liệu thủ công**: bản `manual` theo khoảng ngày, chỉ đọc, không đổi trạng thái lệnh.
*   **reason catalog**: danh mục lý do do quản lý sửa, có seed mặc định.
*   **Lô 1**: giai đoạn dựng hạ tầng trên NAS trước khi viết code.













