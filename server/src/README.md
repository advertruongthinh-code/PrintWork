# Thư viện `printwork-server` (`server/src`)

## Overview

Crate `printwork-server` gồm một thư viện (`lib.rs`) và một binary cùng tên (`main.rs`). Đây là toàn bộ tầng nghiệp vụ của dịch vụ PrintWork: axum 0.8 phục vụ HTTP và WebSocket, SQLite qua `rusqlite` (feature `bundled`) làm kho dữ liệu duy nhất, và một `Mutex<Connection>` dùng chung cho mọi handler (`src/http.rs`, `AppState`).

Các nhóm module:

- Danh tính: `config`, `auth`, `login`, `session`, `role`; adapter thật cho AD và Kerberos nằm ở `ad` và `krb5`, chỉ biên dịch trên Linux.
- Nghiệp vụ lệnh sản xuất: `orders`, `numbering`, `commands`.
- Phân phối và đẩy sự kiện: `delivery`, `ws`.
- Báo cáo tháng: `reports`, `scheduler`.
- Hạ tầng: `db`, `http`, `main`.

Thứ tự khởi động trong `src/main.rs`: đọc `Config` từ argv[1] (mặc định `printwork.toml`), `db::open`, `db::migrate`, chọn `LoginService` (`AdLogin` trên Linux, `UnavailableLogin` ở nơi khác), tạo `AppState`, bind `config.listen`, spawn `scheduler`, rồi `axum::serve`.

## Interface

Điểm vào:

- Binary `printwork-server`: `fn main` (`src/main.rs`) nhận đường dẫn cấu hình qua `std::env::args().nth(1)`; mọi lỗi khởi động trả về `Box<dyn std::error::Error>`.
- Thư viện: `pub mod` trong `src/lib.rs` cho `auth`, `commands`, `config`, `db`, `delivery`, `http`, `login`, `numbering`, `orders`, `reports`, `role`, `scheduler`, `session`, `ws`; thêm `ad` và `krb5` dưới `#[cfg(target_os = "linux")]`.

| Module | Symbol công khai |
| --- | --- |
| `config` | `Config` (`load`, `from_toml_str`), `ConfigError`, `Role` (`as_str`, `parse`) |
| `db` | `open`, `migrate`, `checksum_of`, `now_ms`, `DbError` |
| `auth` | `CurrentUser`, `current_user`, `AuthService` (`new`, `is_blocked`, `login`), `Login`, `DirectoryUser`, `CredentialVerifier`, `DirectoryLookup`, `LoginLimiter` (`new`, `is_blocked`, `record_failure`, `reset`), `AuthError` |
| `login` | `LoginService`, `UnavailableLogin`, `AdLogin` (Linux) |
| `session` | `Session`, `SessionError`, `TOKEN_BYTES`, `hash_token`, `create`, `lookup`, `purge_expired`, `set_role` |
| `role` | `role_for_dn` |
| `orders` | `Order`, `OrderError`, `Reason`, `DraftInput`, `ListQuery`, `create_draft`, `get`, `list`, `area_of`, `validate_path`, `can_see`, `publish`, `change_status`, `update_fields`, `delete` |
| `numbering` | `year_at`, `format_code`, `allocate`, `normalize_query`, `prefix_upper`, `vn_date`, `previous_period`, `vn_month_range`, `Clock`, `SystemClock`, `NumberingError`, `VN_OFFSET_MS`, `MAX_SEQ` |
| `commands` | `Envelope`, `Context`, `run` |
| `delivery` | `Pending`, `register_device`, `queue_on_publish`, `pending_for_device`, `mark_sent`, `acknowledge`, `changes_since` |
| `reports` | `Report`, `ReportError`, `finalize`, `export_csv` |
| `scheduler` | `spawn` |
| `ws` | `handler`, `Event`, `WsQuery`, `Hub` |
| `http` | `AppState`, `router`, `status_for`, cùng các DTO `LoginRequest`, `LoginResponse`, `ErrorResponse`, `CreateOrderRequest`, `ListParams`, `DeviceRequest`, `DeviceResponse`, `FinalizeRequest`, `FinalizeResponse` |
| `ad` (Linux) | `AdDirectory` (`new`), `escape_filter` |
| `krb5` (Linux) | `Krb5Verifier` (`new`) |

Bề mặt HTTP do `router` trong `src/http.rs` khai báo:

| Method | Path | Handler | Xác thực |
| --- | --- | --- | --- |
| GET | `/healthz` | `healthz` | không |
| POST | `/api/login` | `login` | không |
| GET | `/api/orders` | `list_orders` | bearer |
| POST | `/api/orders` | `create_order` | bearer |
| POST | `/api/devices` | `register_device` | bearer |
| POST | `/api/commands` | `run_command` | bearer |
| POST | `/api/reports/finalize` | `finalize_report` | bearer |
| GET | `/api/reports/{id}/export.csv` | `export_report` | bearer |
| GET | `/ws` | `ws::handler` | bearer trước khi upgrade |

Contract lân cận:

- Lược đồ SQL mà crate đọc ghi: [`../migrations/README.md`](../migrations/README.md).
- Chương trình kiểm tra đăng nhập thủ công: [`../examples/README.md`](../examples/README.md).

## Invariants

- `Config` dùng `#[serde(deny_unknown_fields)]` và `validate()` từ chối `listen` rỗng, `kdc` rỗng, `session_ttl_minutes`/`ws_ping_seconds`/`login_lockout_attempts` bằng 0, `ou_role_map` rỗng, `ldap_url`/`sasl_host` rỗng (`src/config.rs`). File cấu hình chỉ được đọc một lần; server không ghi lại cấu hình.
- Năm trường cấu hình `backup_dir`, `archive_dir`, `min_version`, `timezone`, `log_level` chỉ được khai báo, không có lời gọi nào trong `server/src` đọc chúng; `ws_ping_seconds` chỉ được `validate()` kiểm tra khác 0, chưa có vòng ping nào dùng tới.
- Kết nối SQLite mở với `journal_mode=WAL`, `foreign_keys=ON`, `busy_timeout` 5 giây (`db::open`). Mỗi migration chạy trong transaction riêng; checksum SHA-256 đã ghi mà khác nội dung file thì `db::migrate` trả `DbError::ChecksumMismatch` và server không khởi động (`src/db.rs`).
- Mọi timestamp là mili giây Unix UTC (`db::now_ms`); ngày nghiệp vụ tính theo giờ Việt Nam qua `VN_OFFSET_MS` (`numbering::year_at`, `numbering::vn_date`, `numbering::vn_month_range`). Việt Nam không có DST nên offset cố định là đủ.
- Token phiên là 32 byte ngẫu nhiên in hex; `sessions` chỉ lưu SHA-256 của token (`session::hash_token`). `session::lookup` chỉ trả phiên còn hạn (`expires_at > now_ms`); role lạ trong DB trả `SessionError::UnknownRole`.
- `auth::current_user` đòi header `Authorization: Bearer <token>` và trả `AuthError::InvalidCredentials` cho mọi thiếu hụt; handler phải gọi nó trước khi đụng dữ liệu nghiệp vụ.
- `LoginLimiter` đếm lỗi theo username đã hạ chữ thường; ngưỡng lấy từ `login_lockout_attempts`, còn cửa sổ 15 phút được hard-code trong `AdLogin::new` (`src/auth.rs`, `src/login.rs`); quá cửa sổ thì bộ đếm về 0. Lỗi thư mục (`AuthError::DirectoryUnavailable`) không bị tính là sai mật khẩu, chỉ mật khẩu bị KDC từ chối mới bị đếm (`AuthService::login`).
- `role::role_for_dn` lấy OU đầu tiên trong DN (chấp nhận `OU=` và `ou=`); OU không có trong `ou_role_map` trả `None`, dẫn tới `AuthError::UnmappedOu`, không mặc định role.
- `orders::create_draft` từ chối `Role::Operator`; ghi `assignee_username` và `assignee_display_name` cùng bằng `CurrentUser.username` vì `CurrentUser` không mang display name; cấp số qua `numbering::allocate` trong cùng transaction `BEGIN IMMEDIATE` với lệnh INSERT, và ghi `change_log` kind `draft_created`.
- `orders::publish` chỉ nhận lệnh chưa publish và `status == "not_started"`; đòi đủ `customer`, `performer_username`, `received_at`, `length_mm`, `width_mm`, `quantity`, `printer_id`, `material_id`, `file_rel_path`; printer phải `active = 1` và `min(length_mm, width_mm) <= max_width_mm`; cặp printer/material phải có trong `printer_materials`; sau đó đặt `published_at`, ghi `change_log` kind `published` và gọi `delivery::queue_on_publish` trong cùng transaction.
- `orders::change_status` chỉ chấp nhận năm nhánh: `not_started` chưa publish sang `cancelled` (văn phòng), `not_started` đã publish sang `done` (operator không bắt buộc lý do, văn phòng bắt buộc), `done` sang `not_started` (văn phòng, bắt buộc lý do), `not_started` đã publish sang `cancelled` (văn phòng, bắt buộc lý do), `done` sang `cancelled` (văn phòng, bắt buộc lý do); mọi cặp khác trả `OrderError::Rule("transition not allowed")`. Doc comment của hàm ghi "six" nhưng match chỉ có năm nhánh. `done_at` chỉ được đặt khi sang `done`; `status_events.expected_status` ghi lại trạng thái nguồn.
- Lý do do manager gửi luôn được thay bằng cặp cố định `("manager", "Quản lý sản xuất - <username>")` (`reason_fields`); với role khác, lý do chỉ hợp lệ khi có cả `code` và `label` không rỗng, và chỉ bắt buộc khi luồng yêu cầu.
- `orders::update_fields` không cho sửa lệnh `cancelled`; khi lệnh đã publish thì bắt buộc lý do và ghi một bản `order_versions` với `version = MAX(version) + 1` trước khi UPDATE; diện tích được tính lại từ `area_of`.
- `orders::delete` chỉ xoá lệnh `cancelled`, từ chối operator, và `reason_code` phải tồn tại trong `reason_catalog` với `kind = 'delete'` và `active = 1`; tombstone `change_log` kind `deleted` được ghi trước khi xoá.
- `orders::validate_path` đòi đúng ba đoạn tương đối, không bắt đầu bằng `/`, không chứa `\` hay `..`, và phần mở rộng phải nằm trong `allowed_extensions` (so sánh không phân biệt hoa thường, bỏ dấu chấm đầu).
- `orders::list` chặn `limit` vào khoảng 1..200, `offset >= 0`; manager thấy tất cả, coordinator chỉ thấy `assignee_username` của mình, operator chỉ thấy `performer_username` của mình; thứ tự `order_year DESC, order_seq DESC`.
- `orders::area_of` chỉ trả diện tích khi có đủ ba đầu vào: `area_mm2 = length * width * quantity` (nhân bão hoà), `area_m2` là mm² chia 1e6 rồi làm tròn 6 chữ số.
- `numbering` cấp số theo năm lịch Việt Nam, định dạng `PW-{year:04}-{seq:06}` (bề rộng 6 là tối thiểu nên số lớn hơn 999 999 vẫn in đủ), trần `MAX_SEQ = 999_999_999`, hết số trả `NumberingError::Exhausted`. `allocate` phải chạy trong `BEGIN IMMEDIATE` của caller; số đã cấp không bao giờ tái sử dụng.
- `commands::run` là điểm idempotent: tra `commands.result` theo `command_id` trước, có thì trả lại kết quả đã lưu; kiểm `expected_status` và `expected_published` trước khi dispatch; chỉ bốn loại lệnh `publish_order`, `change_status`, `update_order`, `delete_order`, loại khác trả `Invalid("unknown command type")`. Mọi lệnh đều cần `payload.order_id`.
- `delivery::pending_for_device` trả các dòng `queued` và `sent` theo `delivery_seq` tăng dần, kèm order hiện tại; dòng `sent` được giữ lại để client nối lại sau sự cố không mất lệnh. `mark_sent` chỉ đổi dòng đang `queued`. `acknowledge` chỉ nhận `delivered` hoặc `seen`; `devices.last_acked_seq` chỉ tăng (`MAX(last_acked_seq, ?)`).
- `delivery::changes_since` lọc `change_log` theo đúng luật nhìn của `orders::list`, sắp theo `seq`, giới hạn 200 dòng; lệnh đã xoá hiện ra với `order: null` vì `orders::get` trả `None`.
- `reports::finalize` từ chối operator, đòi period dạng `YYYY-MM` hợp lệ; chạy lại cùng period tạo `version` kế tiếp (`type` là `auto` cho version 1 và `auto_revision` cho các version sau), không ghi đè; `report_lines` là bản chụp mã lệnh, năm, người in, diện tích và số lượng tại thời điểm chốt.
- `reports::export_csv` trả `ReportError::NotFound` khi report không tồn tại; CSV có BOM UTF-8, phân cách `;`, xuống dòng CRLF, số thập phân dùng dấu phẩy với 6 chữ số, và escape bằng nháy kép khi giá trị chứa `;`, `"` hoặc xuống dòng.
- `scheduler::spawn` chạy vòng lặp mỗi 3 600 giây; chỉ hành động khi ngày trong tháng đã đạt `report_day`; bỏ qua nếu đã có bất kỳ report nào cho period trước; lỗi truy vấn được coi như "đã tồn tại" (`unwrap_or(true)`).
- `ws::handler` xác thực bearer trước khi upgrade và trả 401 nếu sai; phiên WS luôn gửi `hello` (`change_epoch: 1`) trước, sau đó là pending của device và changes sau `last_change_seq`; `device_id` chỉ được dùng khi `delivery::device_owned_by` xác nhận thiết bị thuộc user đang đăng nhập, và `send_event` chỉ đẩy order mà `orders::can_see` chấp nhận; order đã xoá được báo bằng `{"type":"deleted"}`.
- Adapter `ad` và `krb5` chỉ tồn tại trên Linux; ngoài Linux `UnavailableLogin` trả `AuthError::DirectoryUnavailable("no login adapter on this platform")`.
- Các handler HTTP chạy truy vấn SQLite trong `tokio::task::spawn_blocking` và lấy `Mutex<Connection>` bên trong; lỗi khoá bị poison được ánh xạ thành lỗi trả về, không panic. Ngoại lệ: `ws::handler` khoá trực tiếp để xác thực trước upgrade, và `ws::session` khoá trực tiếp trong runtime async, cả hai dùng `expect("lock database")` nên khoá bị poison sẽ panic thay vì trả lỗi.
- `session::purge_expired` và `session::set_role` có trong interface nhưng chưa có lời gọi nào trong crate; phiên hết hạn hiện chỉ bị lọc khi `lookup`, không được dọn định kỳ.

## Side Effects

- Tạo và mở file SQLite (kèm tạo thư mục cha), bật WAL, ghi bảng `schema_migrations` và chạy DDL của migration khi khởi động.
- Ghi bảng nghiệp vụ: `orders`, `change_log`, `status_events`, `order_versions`, `order_number_counters`, `sessions`, `devices`, `delivery_events`, `reports`, `report_lines`, `commands`.
- Ghi file audit dạng append khi xoá lệnh: dòng `"<ms> delete order=<id> code=<code> actor=<user> reason=<label> command=<id>"` vào `AppState.audit_path` (`orders::delete`).
- Mở cổng TCP theo `config.listen` và phục vụ HTTP/WebSocket (`main`, `ws::handler`).
- Gọi mạng ra ngoài trên Linux: AS-REQ tới KDC qua shim C (`krb5`), bind GSSAPI và search LDAP (`ad`).
- Task nền tokio chạy mỗi giờ để chốt báo cáo tháng (`scheduler::spawn`).
- Trạng thái trong bộ nhớ: `Mutex<Connection>`, `LoginLimiter` (HashMap đếm lỗi), kênh broadcast sức chứa 256 cho `Hub`.
- Ghi stdout một dòng khi server sẵn sàng: `printwork-server listening on <listen>` (`main`).

## Verification

- Run: `cargo test --workspace` từ thư mục gốc repository `E:\PrintWork` (workspace khai báo `members = ["server"]` trong `Cargo.toml` gốc).
- Trên Windows, `ad`/`krb5` không được biên dịch; muốn kiểm chứng đường đăng nhập thật cần môi trường Linux có thư viện phát triển Kerberos.

## Chú giải thuật ngữ

- **adapter**: lớp cài đặt cụ thể cho một trait, ở đây là `AdDirectory` và `Krb5Verifier`.
- **BEGIN IMMEDIATE**: transaction SQLite lấy khoá ghi ngay từ đầu, dùng để cấp số lệnh không tranh chấp.
- **command_id**: mã do client sinh cho mỗi lệnh nghiệp vụ, dùng để chống áp dụng hai lần.
- **OU**: đơn vị tổ chức trong DN của Active Directory; OU đầu tiên quyết định role.
- **snapshot**: bản chụp dữ liệu tại một thời điểm, ở đây là `order_versions` và `report_lines`.
- **WAL**: write-ahead logging, chế độ journal của SQLite cho phép đọc trong khi ghi.
