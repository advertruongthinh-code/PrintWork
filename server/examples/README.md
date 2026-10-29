# `login_probe` (`server/examples`)

## Overview

Một ví dụ Cargo duy nhất, `login_probe.rs`, đóng vai trò kiểm tra đăng nhập đầu-cuối trong container Linux. Nó dựng đúng chuỗi thật của server — `Krb5Verifier`, `AdDirectory`, `AuthService`, `LoginLimiter`, `db::open`, `db::migrate` — rồi đăng nhập một tài khoản và in kết quả ra stdout. Không có credential nào nằm trong repository; mọi tham số nhạy cảm đọc từ biến môi trường.

## Interface

- `fn main` (`login_probe.rs`): trên Linux trả `Result<(), Box<dyn std::error::Error>>`; ngoài Linux in `login_probe only runs on linux` ra stderr và thoát 0.
- Biến môi trường bắt buộc: `PW_USER`, `PW_PASS`, `PW_REALM`, `PW_LDAP_URL`, `PW_BASE_DN`, `PW_SASL_HOST`. Biến tuỳ chọn: `PW_DB_PATH`, mặc định `/tmp/probe.db`.
- Dựng `AuthService::new(Krb5Verifier::new(PW_REALM), AdDirectory::new(PW_LDAP_URL, PW_BASE_DN, PW_SASL_HOST), LoginLimiter::new(5, 15 * 60 * 1000))`.
- Bảng OU hard-code trong example: `Administration Dept.` → `Role::Manager`, `Office Dept.` → `Role::Coordinator`, `Production Dept.` → `Role::Operator`.
- Gọi `AuthService::login` với `ttl_ms = 8 * 60 * 60 * 1000` và `db::now_ms()`.
- In đúng một dòng khi thành công: `LOGIN_OK user=<username> display=<display_name> role=<Role> token_len=<độ dài token>`.

## Invariants

- Chỉ chạy trên Linux: toàn bộ thân `main` nằm sau `#[cfg(target_os = "linux")]`; bản không-Linux chỉ in thông báo và không mở DB, không gọi mạng.
- Không đọc file cấu hình: realm, LDAP URL, base DN, SASL host và OU map đều lấy từ biến môi trường hoặc hard-code, nên example không phản ánh `ou_role_map` trong `printwork.toml`. Đổi OU trong cấu hình thật không đổi hành vi của probe.
- Ngưỡng khoá và TTL là hằng của probe, không lấy từ `Config`: 5 lần sai trong 15 phút, phiên 8 giờ.
- Thiếu một biến môi trường bắt buộc thì `std::env::var` trả lỗi và `main` dừng trước khi mở DB, vì các lời gọi `?` nằm trên dòng `db::open`.
- Probe dùng chung đường mã với server (`AuthService`, `AdDirectory`, `Krb5Verifier`), nên kết quả `LOGIN_OK` chứng minh được chuỗi xác thực, không chỉ một hàm đơn lẻ. Nó không chứng minh phần HTTP, WebSocket hay phân quyền route.

## Side Effects

- Tạo hoặc mở file SQLite tại `PW_DB_PATH` (mặc định `/tmp/probe.db`), tạo thư mục cha nếu cần, và chạy toàn bộ migration trên đó.
- Gửi AS-REQ tới KDC qua shim C `krb5_shim.c` và bind GSSAPI + search LDAP tới `PW_LDAP_URL`.
- Ghi một dòng vào bảng `sessions` của database probe khi đăng nhập thành công.
- In dòng `LOGIN_OK ...` ra stdout; lỗi trả ra `main` và được runtime in ra stderr với mã thoát khác 0.

## Verification

- Run: `cargo test --workspace` từ thư mục gốc repository `E:\PrintWork`.
- Chạy thủ công (chỉ Linux, cần KDC và LDAP thật): `cargo run --example login_probe` với sáu biến môi trường bắt buộc đã đặt.

## Chú giải thuật ngữ

- **AS-REQ**: yêu cầu cấp ticket ban đầu gửi tới KDC, cách Kerberos kiểm mật khẩu.
- **GSSAPI**: cơ chế xác thực dùng để bind LDAP bằng ticket Kerberos.
- **probe**: chương trình kiểm tra thủ công, không thuộc đường chạy production.
- **TTL**: thời gian sống của phiên đăng nhập.
