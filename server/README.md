# `printwork-server` Blueprint

## System Overview

`printwork-server` là dịch vụ Rust duy nhất của PrintWork: axum 0.8 phục vụ HTTP và WebSocket, SQLite qua `rusqlite` làm kho dữ liệu, và một tiến trình nền chốt báo cáo tháng. Crate nằm trong workspace ở `Cargo.toml` gốc với `members = ["server"]`; binary cùng tên là điểm vào production.

Luồng khởi động (`src/main.rs`): đọc cấu hình TOML từ argv[1] (mặc định `printwork.toml`) → `db::open` (WAL, `foreign_keys=ON`, busy timeout 5 giây) → `db::migrate` → chọn `LoginService` (`AdLogin` trên Linux, `UnavailableLogin` ở nơi khác) → dựng `AppState` → bind `config.listen` → spawn `scheduler::spawn(state, config.report_day)` → `axum::serve`.

Phân rã theo lát cắt:

```text
HTTP/WS client
   |
   v
http::router  --->  auth::current_user (bearer -> sessions)
   |                      |
   +--> orders / commands / reports::finalize / delivery::register_device
   |                      |
   +--> ws::handler  --->  Hub (broadcast) + delivery (pending, ack)
                          |
                          v
                 Mutex<Connection> (SQLite, WAL)
```

Miền chịu trách nhiệm:

- Danh tính và phiên: `config`, `auth`, `login`, `session`, `role`, `ad`, `krb5`.
- Vòng đời lệnh sản xuất: `orders`, `numbering`, `commands`.
- Phân phối và đồng bộ: `delivery`, `ws`.
- Báo cáo: `reports`, `scheduler`.
- Hạ tầng: `db`, `http`, `main`.

## Local Interface & Invariants

- `Cargo.toml`: package `printwork-server` 0.1.0, edition 2024, `publish = false`. Phụ thuộc chính: `axum` (feature `json`, `ws`), `rusqlite` (feature `bundled`), `tokio` (`rt-multi-thread`, `macros`, `net`, `signal`), `serde`, `serde_json`, `sha2`, `getrandom`, `thiserror`, `toml`, `futures-util`. Dev-dependency: `tempfile`. Trên Linux thêm `ldap3` (feature `sync`, `gssapi`) và build-dependency `cc`.
- `build.rs`: trên Linux biên dịch `src/krb5_shim.c` bằng `cc` thành static lib `krb5shim`, khai báo `cargo:rustc-link-lib=krb5` và `cargo:rerun-if-changed=src/krb5_shim.c`; ngoài Linux `main` rỗng. Không có build script nào khác.
- `Cargo.toml` gốc của repository khai báo `[profile.dev] debug = 0` vì MSVC 14.4x lỗi D8050 khi phát debug record cho `sqlite3.c` amalgamation; đây là lý do build dev trên Windows không có debug info.
- Artifact production là binary `printwork-server`; thư viện cùng tên phục vụ test tích hợp và example.
- `server/tests` chỉ chứa test tích hợp, không có contract riêng và không được tính là đơn vị kiến trúc.

## Subdirectories & System Boundaries

- `src`: [`./src/README.md`](./src/README.md) — toàn bộ module thư viện và binary: danh tính, lệnh sản xuất, phân phối, báo cáo, hạ tầng HTTP/DB; hợp đồng interface, invariants, side effects chi tiết nằm ở đây.
- `migrations`: [`./migrations/README.md`](./migrations/README.md) — DDL SQLite và dữ liệu mồi `reason_catalog`, được nhúng vào binary qua `include_str!`.
- `examples`: [`./examples/README.md`](./examples/README.md) — `login_probe`, kiểm tra đăng nhập đầu-cuối chỉ trên Linux, tham số qua biến môi trường.

## Global Invariants

- Xác thực trước dữ liệu: mọi route bảo vệ gọi `auth::current_user` trước khi đọc ghi nghiệp vụ; thiếu hoặc sai bearer trả 401 với body chung `invalid_credentials`, không lộ lý do cụ thể, riêng `/ws` trả text `unauthorized` trước khi upgrade. `Locked` trả 423, `DirectoryUnavailable` trả 503 (`http::status_for`).
- Ghi có kiểm soát phiên bản: mọi thay đổi trạng thái và nội dung lệnh đi qua `commands::run`, tra `commands.command_id` trước khi áp dụng; lệnh trùng trả lại kết quả đã lưu. `expected_status` và `expected_published` là điều kiện tiên quyết do client khai. Tạo nháp (`POST /api/orders`) và chốt báo cáo (`POST /api/reports/finalize`) là route riêng, ghi trực tiếp và không idempotent theo `command_id`.
- Số lệnh `PW-YYYY-NNNNNN` cấp trong `BEGIN IMMEDIATE` cùng transaction với INSERT order, một dãy mỗi năm, không tái sử dụng, trần 999 999 999 (`numbering::allocate`).
- Đồng bộ offline dựa trên `change_log` append-only không có FK tới `orders`: xoá lệnh vẫn để lại tombstone để client biết mà bỏ. `delivery::changes_since` và `ws` phát lại từ `seq`.
- Một `Mutex<Connection>` duy nhất trong `AppState` tuần tự hoá mọi truy cập SQLite; handler HTTP chạy truy vấn trong `spawn_blocking`, còn phiên WebSocket khoá `Mutex` trong từng đoạn ngắn và không giữ khoá qua await.
- Thời gian lưu là mili giây Unix UTC (`db::now_ms`); mốc nghiệp vụ (năm cấp số, kỳ báo cáo tháng) tính theo giờ Việt Nam với offset cố định `+07:00` (`numbering`).
- Lược đồ là bất biến có checksum: sửa migration đã áp dụng làm server không khởi động (`DbError::ChecksumMismatch`); thay đổi phải là migration mới.
- Báo cáo tháng là bất biến sau khi chốt: chạy lại cùng period tạo version kế tiếp (`auto` / `auto_revision`), không sửa version cũ; `report_lines` chụp lại dữ liệu để in lại được sau khi lệnh bị xoá.
- Phân quyền theo role: manager thấy và sửa mọi lệnh; coordinator chỉ lệnh mình tạo (`assignee_username`); operator chỉ lệnh được giao (`performer_username`), không tạo draft, không publish, không xoá. Văn phòng (manager/coordinator) bắt buộc lý do cho các chuyển trạng thái sau publish; manager luôn được ghi lý do hệ thống thay cho lý do client gửi.
- Trạng thái lệnh chỉ có `not_started`, `done`, `cancelled`; publish là `published_at`, không phải một trạng thái. Năm nhánh chuyển trạng thái được liệt kê trong `orders::change_status`.
- Cấu hình đọc một lần, `deny_unknown_fields`, và không được ghi lại lúc chạy. Các trường `backup_dir`, `archive_dir`, `min_version`, `timezone`, `log_level` đã có trong `Config` nhưng chưa được logic nào dùng; `ws_ping_seconds` mới chỉ được validate.
- Adapter AD/Kerberos chỉ có trên Linux; trên hệ khác server vẫn build và phục vụ, nhưng `/api/login` trả 503 vì `UnavailableLogin`. Ghép nối quyền truy cập LDAP dùng GSSAPI nên cần Kerberos hệ thống.

## Global Side Effects

- File SQLite tại `config.db_path` (tạo thư mục cha nếu thiếu), chế độ WAL, cùng các bảng nghiệp vụ và `schema_migrations`.
- File audit append tại `config.audit_path` mỗi lần xoá lệnh (`orders::delete`).
- Cổng TCP `config.listen` phục vụ HTTP và WebSocket; một dòng `printwork-server listening on <listen>` ra stdout.
- Lưu lượng ra ngoài trên Linux: AS-REQ tới KDC qua libkrb5, bind GSSAPI và search LDAP tới AD (`ad`, `krb5`, `krb5_shim.c`).
- Task nền tokio chạy mỗi 3 600 giây, có thể ghi `reports` và `report_lines` khi tới ngày chốt (`scheduler::spawn`).
- Trạng thái trong bộ nhớ: `Mutex<Connection>`, `LoginLimiter` đếm lỗi đăng nhập, kênh broadcast 256 phần tử cho `ws::Hub`.

## System Verification

- Run: `cargo test --workspace` từ thư mục gốc repository `E:\PrintWork`; workspace gốc khai báo `members = ["server"]`.
- Test tích hợp nằm ở `server/tests`; dev-dependency `tempfile` được khai báo cho test. Test đơn vị nằm trong các module `src`.
- Trên Windows, `ad` và `krb5` bị loại khỏi build; kiểm chứng đường đăng nhập thật cần Linux có thư viện phát triển Kerberos, có thể dùng `examples/login_probe`.

## Chú giải thuật ngữ

- **blueprint**: tài liệu contract mức cao cho một hệ thống con, ở đây là crate server.
- **command**: một lệnh nghiệp vụ có `command_id`, được áp dụng đúng một lần.
- **hub**: kênh broadcast tokio phát sự kiện order tới các phiên WebSocket.
- **role**: vai trò người dùng suy ra từ OU đầu tiên trong DN: manager, coordinator, operator.
- **spawn_blocking**: đưa việc chặn (SQLite) sang thread pool để không chặn runtime async.
- **version**: số phiên bản của báo cáo hoặc của bản chụp order; không ghi đè bản cũ.
