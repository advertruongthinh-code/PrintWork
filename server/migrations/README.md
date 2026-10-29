# Lược đồ SQL (`server/migrations`)

## Overview

Thư mục chứa migration SQL duy nhất `0001_init.sql`: toàn bộ DDL của PrintWork cộng dữ liệu mồi cho `reason_catalog`. File không được đọc lúc chạy từ đĩa; `src/db.rs` nhúng nó vào binary bằng `include_str!("../migrations/0001_init.sql")` và áp dụng qua `db::migrate`. Vì vậy bản trong repository và bản trong binary là một.

Migration được ghi nhận trong `schema_migrations (version, checksum, applied_at)` với `version = "0001_init"` và checksum SHA-256 của nội dung file. Đổi nội dung file sau khi đã áp dụng làm server dừng khởi động (`DbError::ChecksumMismatch`), nên mọi thay đổi lược đồ phải là migration mới.

## Interface

Một file, một đơn vị migration:

| File | Version ghi trong `schema_migrations` | Nội dung |
| --- | --- | --- |
| `0001_init.sql` | `0001_init` | 20 bảng, 13 chỉ mục, 12 dòng `reason_catalog` |

Bảng và ràng buộc chính:

| Bảng | Cột và ràng buộc đáng chú ý |
| --- | --- |
| `printers` | `code` UNIQUE, `max_width_mm > 0`, `active IN (0,1)`, `sort_order` mặc định 0 |
| `materials` | `code` UNIQUE, `active IN (0,1)` |
| `printer_materials` | khoá chính `(printer_id, material_id)`, hai FK `ON DELETE CASCADE` |
| `post_process` | `code` UNIQUE, `active IN (0,1)` |
| `orders` | `assignee_username`/`assignee_display_name` NOT NULL; `status` mặc định `not_started`; `dim_unit IN ('mm','cm','m')`; `area_unit IN ('mm2','cm2','m2')`; `order_seq BETWEEN 1 AND 999999999`; `UNIQUE (order_year, order_seq)`; FK tới `printers`, `materials` |
| `order_post_process` | khoá chính `(order_id, post_process_id)`, hai FK CASCADE |
| `status_events` | `from_status`/`to_status`/`expected_status` thuộc ba trạng thái; `reason_source IN ('CATALOG','USER','MANAGER')` mặc định `CATALOG`; `UNIQUE (order_id, command_id)`; FK order CASCADE |
| `order_events` | `before_json`/`after_json`, `command_id` UNIQUE; FK order CASCADE |
| `order_versions` | khoá chính `(order_id, version)` với `version > 0`, `snapshot_json` NOT NULL; FK order CASCADE |
| `devices` | `last_acked_seq` mặc định 0; chỉ mục `(username)` |
| `delivery_events` | `state IN ('queued','sent','delivered','seen','superseded')`; `UNIQUE (order_id, device_id, delivery_seq)`; FK order và device CASCADE |
| `sessions` | `token_hash` là khoá chính; `role IN ('manager','coordinator','operator')`; chỉ mục `(expires_at)` |
| `reason_catalog` | `kind IN ('status','delete','revision')`, `UNIQUE (kind, code)`, `active IN (0,1)` |
| `reports` | `type IN ('auto','auto_revision','manual')`, `version > 0`, `UNIQUE (period, version)` |
| `report_lines` | `report_id` FK CASCADE; `order_id` là số không có FK; `area_mm2 >= 0`; lưu `order_code`, `order_year` |
| `archive_packages` | `status IN ('pending','done','cancelled')`, `UNIQUE (period_from, period_to)` |
| `commands` | `command_id` UNIQUE, `payload_json` NOT NULL, `result` nullable; `order_id` không có FK |
| `settings` | `key` là khoá chính, kèm `updated_at`, `updated_by` |
| `order_number_counters` | `order_year` là khoá chính, `last_seq BETWEEN 1 AND 999999999` |
| `change_log` | `seq` tự tăng; `kind IN ('draft_created','published','status_changed','edited','deleted','archived')`; `order_id` không có FK; chỉ mục `(order_id)` |

Chỉ mục: `idx_orders_code` (UNIQUE trên `order_code`), `idx_orders_assignee (assignee_username, status)`, `idx_orders_performer (performer_username, status)`, `idx_orders_status_done (status, done_at)`, `idx_orders_created_at`, `idx_status_events_order`, `idx_order_events_order`, `idx_devices_username`, `idx_delivery_events_device (device_id, state)`, `idx_sessions_expires_at`, `idx_report_lines_report`, `idx_report_lines_order`, `idx_change_log_order`.

Dữ liệu mồi trong `0001_init.sql`: 5 lý do `kind='status'` (`wrong_file`, `customer_change`, `machine_issue`, `reprint`, `other`), 3 lý do `delete` (`duplicate`, `created_by_mistake`, `other`), 4 lý do `revision` (`wrong_size`, `wrong_quantity`, `wrong_material`, `other`), nhãn tiếng Việt, `sort_order` 10/20/30/40/90.

## Invariants

- Mọi cột thời gian là số nguyên mili giây Unix UTC; ngày nghiệp vụ theo giờ Việt Nam do tầng Rust quy đổi (`numbering::year_at`, `numbering::vn_month_range`).
- Draft được phép thiếu: cột nội dung bắt buộc duy nhất là assignee (`assignee_username`, `assignee_display_name` NOT NULL, lấy từ phiên); `order_year`, `order_seq`, `order_code`, `created_at` cũng NOT NULL nhưng do server điền, `status`/`dim_unit`/`area_unit` có default. Các cột publish cần (`customer`, `performer_*`, `received_at`, `length_mm`, `width_mm`, `quantity`, `printer_id`, `material_id`, `file_rel_path`) đều nullable và được kiểm ở `orders::publish`. Ghi chú đầu file nói rõ điều này.
- `orders.order_code` là cột TEXT thường, không phải generated column, để đổi định dạng hiển thị về sau chỉ là UPDATE; tính duy nhất do `idx_orders_code` bảo đảm.
- Trạng thái lệnh chỉ có ba giá trị `not_started`, `done`, `cancelled`; không có trạng thái publish riêng, publish biểu diễn bằng `published_at`.
- `order_number_counters` có một dòng mỗi năm và `last_seq` bị chặn ở 999 999 999, khớp `numbering::MAX_SEQ`; số cấp trong transaction `BEGIN IMMEDIATE` và không tái sử dụng, nên lệnh bị xoá để lại khoảng trống vĩnh viễn.
- `change_log` cố ý không có FK tới `orders`: dòng tombstone phải sống sau khi lệnh bị xoá để client offline biết lệnh đã mất.
- `report_lines` cũng không có FK tới `orders` và chụp lại `order_code`, `order_year`, người in, diện tích, số lượng, `done_at`; nhờ vậy báo cáo đã chốt vẫn in lại được sau khi lệnh bị xoá.
- Xoá một lệnh cascade sang `order_post_process`, `status_events`, `order_events`, `order_versions`, `delivery_events` (theo `ON DELETE CASCADE`); `report_lines` không có FK tới `orders` nên bản chụp báo cáo vẫn còn, và dữ liệu trong `change_log`, `commands.order_id` cũng không bị đụng tới.
- `status_events.command_id` và `order_events.command_id` ràng buộc tính duy nhất theo lệnh; `status_events` ghi `expected_status` bằng chính trạng thái nguồn `from_status`, không phải giá trị `expected_status` client khai, nên cột này hiện chưa truy vết được điều client tin là đúng.
- Các bảng `post_process`, `order_post_process`, `order_events`, `archive_packages`, `settings` có trong lược đồ nhưng chưa được `server/src` đọc ghi; `orders.path_created_at` cũng chưa được ghi. Đây là phần lược đồ đi trước code, không phải hợp đồng đang chạy.
- Nhãn lý do được chụp vào sự kiện lúc ghi; sửa nhãn trong `reason_catalog` về sau không làm đổi lịch sử (ghi chú cuối file).
- Vì checksum được kiểm trước khi áp dụng, sửa `0001_init.sql` trên một database đã migrate là lỗi cứng; thay đổi lược đồ phải thêm file migration mới và đăng ký trong `MIGRATIONS` của `src/db.rs`.

## Side Effects

- `db::migrate` tạo bảng `schema_migrations` nếu chưa có, chạy toàn bộ DDL và seed trong transaction, rồi ghi một dòng `(version, checksum, applied_at)`.
- DDL tạo 20 bảng và 13 chỉ mục trong file SQLite đang mở; seed thêm 12 dòng `reason_catalog`.
- File SQL được nhúng vào binary lúc biên dịch, không đọc đĩa lúc chạy và không tạo file phụ.

## Verification

- Run: `cargo test --workspace` từ thư mục gốc repository `E:\PrintWork`.
- Bộ test tích hợp của crate nằm ở `server/tests` (không có contract riêng); dev-dependency `tempfile` được khai báo cho test.

## Chú giải thuật ngữ

- **cascade**: xoá dòng cha thì SQLite tự xoá dòng con theo `ON DELETE CASCADE`.
- **checksum**: SHA-256 của nội dung migration, lưu cạnh version để phát hiện file bị sửa.
- **DDL**: câu lệnh định nghĩa lược đồ như `CREATE TABLE`, `CREATE INDEX`.
- **migration**: một bước thay đổi lược đồ, ở đây là một file SQL duy nhất.
- **seed**: dữ liệu mồi được chèn ngay trong migration.
- **tombstone**: dòng đánh dấu đối tượng đã bị xoá, còn lại trong `change_log`.
