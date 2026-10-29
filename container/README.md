# Container triển khai PrintWork

## Overview (Tổng quan)

Thư mục này chứa ba artifact triển khai cho `printwork-server`: Dockerfile hai stage, entrypoint POSIX sh chuẩn bị Kerberos rồi chạy server, và file TOML mẫu. Không có mã nguồn ứng dụng trong thư mục.

Image build binary Rust ở stage `build`, rồi chỉ copy binary và entrypoint sang image runtime Debian. Entrypoint ghi `/etc/krb5.conf` từ biến môi trường, lấy vé bằng keytab, chạy vòng gia hạn nền, rồi `exec` server với đường dẫn config. Image không chứa file config hay keytab.

| File | Vai trò |
| --- | --- |
| [Dockerfile](./Dockerfile) | Hai stage build/runtime, cổng, healthcheck, entrypoint |
| [entrypoint.sh](./entrypoint.sh) | Sinh `/etc/krb5.conf`, `kinit`, gia hạn vé, chạy server |
| [printwork.toml.example](./printwork.toml.example) | Mẫu TOML cho `printwork-server` |

## Interface (Giao diện)

### Dockerfile

| Stage | Base | Nội dung |
| --- | --- | --- |
| `build` | `rust:slim` | Cài `libkrb5-dev gcc libc6-dev pkg-config clang libclang-dev`, copy `server/`, chạy `cargo build --release --manifest-path server/Cargo.toml --bins` [Dockerfile:3-16] |
| runtime, không đặt tên | `debian:trixie-slim` | Cài `libkrb5-3 krb5-user libsasl2-modules-gssapi-mit ca-certificates curl tzdata`; copy binary và entrypoint [Dockerfile:18-27] |

- Binary vào `/usr/local/bin/printwork-server`, entrypoint vào `/usr/local/bin/entrypoint.sh` với mode 755 [Dockerfile:25-27].
- `EXPOSE 8080` chỉ là khai báo metadata [Dockerfile:29].
- `HEALTHCHECK --interval=60s --timeout=5s --start-period=30s` gọi `curl -fsS http://127.0.0.1:8080/healthz` [Dockerfile:30-31].
- `ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]`; image không có `CMD` [Dockerfile:33].
- Stage `build` đặt `LIBGSSAPI_IMPL=mit`, `LIBGSSAPI_PREFIX=/usr`, `LIBCLANG_PATH=/usr/lib/llvm-19/lib` [Dockerfile:10-12]; các biến này không sang stage runtime.

### entrypoint.sh

Năm biến môi trường, tất cả có mặc định nên không bắt buộc phải set [entrypoint.sh:4-8]:

| Biến | Mặc định | Dùng cho |
| --- | --- | --- |
| `PRINTWORK_REALM` | `ADVER-TT.LOCAL` | `default_realm`, khối `[realms]`, `[domain_realm]` |
| `PRINTWORK_KDC` | `nas.adver-tt.local` | `kdc` và `admin_server` |
| `PRINTWORK_PRINCIPAL` | `printwork-svc` | principal cho `kinit` |
| `PRINTWORK_KEYTAB` | `/config/printwork.keytab` | keytab cho `kinit -k -t` |
| `PRINTWORK_CONFIG` | `/config/printwork.toml` | tham số duy nhất truyền cho `printwork-server` |

- Principal dựng thành `$PRINTWORK_PRINCIPAL@$PRINTWORK_REALM`; realm hạ chữ thường cho `[domain_realm]` [entrypoint.sh:10-11].
- Chạy `kinit -k -t "$PRINTWORK_KEYTAB" "$PRINCIPAL"` trước khi start server [entrypoint.sh:33].
- Kết thúc bằng `exec printwork-server "$PRINTWORK_CONFIG"` [entrypoint.sh:42]. Vì entrypoint luôn truyền tham số, nhánh mặc định `printwork.toml` của server [server/src/main.rs:14-17] không được dùng trong image.

### printwork.toml.example

- Liệt kê đủ khóa `Config` của server: `listen`, `db_path`, `backup_dir`, `archive_dir`, `audit_path`, `realm`, `kdc`, `base_dn`, `ldap_url`, `sasl_host`, `ou_role_map`, `allowed_extensions`, `session_ttl_minutes`, `ws_ping_seconds`, `login_lockout_attempts`, `min_version`, `timezone`, `log_level`, `report_day` [printwork.toml.example:1-23].
- `report_day` có mặc định `1` trong code [server/src/config.rs:60-66]; các khóa còn lại bắt buộc, và server từ chối khóa lạ do `deny_unknown_fields` [server/src/config.rs:40].
- `[ou_role_map]` ánh xạ tên OU sang `manager`, `coordinator`, `operator` [printwork.toml.example:20-23].

## Invariants (Bất biến)

- Build context phải là gốc repo: Dockerfile dùng `COPY server ./server` và `COPY container/entrypoint.sh ...` [Dockerfile:15,26], nên build từ trong `container/` sẽ hỏng.
- Image runtime không có Rust toolchain, mã nguồn hay `printwork.toml`; chỉ có binary, entrypoint và thư viện runtime [Dockerfile:18-27]. Config và keytab phải được mount vào `/config` hoặc trỏ bằng biến môi trường.
- `/etc/krb5.conf` bị ghi đè toàn bộ mỗi lần container khởi động; không thể mount sẵn file site [entrypoint.sh:15-29]. Mọi thay đổi realm hay KDC phải đi qua biến môi trường.
- `set -eu` làm container dừng trước khi server chạy nếu `kinit` thất bại [entrypoint.sh:2,33].
- Vòng gia hạn chạy nền mỗi 21600 giây: thử `kinit -R`, rồi `kinit -k` mới. Nếu cả hai lỗi thì subshell thoát 1, server vẫn chạy và không còn gia hạn [entrypoint.sh:36-40].
- Container chạy bằng root: không có chỉ thị `USER`, và entrypoint cần ghi `/etc/krb5.conf` [Dockerfile:18-33].
- Healthcheck gọi cố định `127.0.0.1:8080`, còn server bind theo `listen` trong config [server/src/main.rs:38]. Nếu `listen` khác cổng 8080 hoặc không phủ loopback, healthcheck báo unhealthy dù server sống. Mẫu đang đặt `127.0.0.1:8080` [printwork.toml.example:1].
- `EXPOSE 8080` không mở cổng; cổng thật do `listen` quyết định. Với mẫu `127.0.0.1:8080`, cổng chỉ nghe trong container.
- Config đọc một lần lúc khởi động; server không ghi lại config [server/src/config.rs:37-38].
- `report_day` là khóa duy nhất có mặc định; thiếu khóa bắt buộc khác thì server không khởi động [server/src/config.rs:60-66].
- Image không khai báo `VOLUME`; các đường dẫn `/data/...` trong mẫu là quy ước, dữ liệu nằm trong writable layer nếu không mount [printwork.toml.example:2-5].
- Healthcheck cần `curl` trong runtime; gói này được cài ở stage runtime [Dockerfile:22,31].

## Side Effects (Tác động phụ)

- Build: `apt-get install` gói build ở stage `build`, tải crate và biên dịch release; mọi thứ nằm trong layer image, không ghi ra ngoài trừ cache Docker [Dockerfile:5-16]. Repo không có `.dockerignore`, nên context không bị lọc bớt theo quy tắc nào của dự án.
- Build runtime: `apt-get install` sáu gói runtime [Dockerfile:20-23].
- Khởi động: ghi `/etc/krb5.conf`, tạo credential cache trong container và gọi KDC ở `PRINTWORK_KDC` [entrypoint.sh:15-33].
- Chạy: mở socket theo `listen` và phục vụ `/healthz` cùng các route `/api/*`, `/ws` [server/src/http.rs:100-115].
- Chạy: ghi SQLite, backup, archive và audit log vào đường dẫn cấu hình; mẫu là `/data/printwork.db`, `/data/backup`, `/data/backup/archive`, `/data/audit.log` [printwork.toml.example:2-5].
- Đăng nhập: bind LDAP bằng GSSAPI tới `ldap_url` và `sasl_host` trong config [printwork.toml.example:9-10], tức lời gọi mạng ra NAS.
- Healthcheck: mỗi 60 giây chạy `curl` trong container tới `/healthz` [Dockerfile:30-31].

## Verification (Kiểm chứng)

Chạy từ gốc repo:

```powershell
docker build -f container/Dockerfile -t printwork-server .
```

- Build phải chạy từ gốc repo vì context chứa `server/` và `container/`.
- Sau khi chạy container với config và keytab hợp lệ, đọc trạng thái healthcheck bằng `docker inspect --format '{{.State.Health.Status}}' <container>`; endpoint trả `ok` [server/src/http.rs:113-115].

## Chú giải thuật ngữ

- **build context**: thư mục gửi cho Docker builder.
- **credential cache**: nơi lưu vé Kerberos trong container.
- **healthcheck**: lệnh Docker chạy định kỳ để đánh giá container sống.
- **KDC**: Key Distribution Center của Kerberos.
- **keytab**: file chứa khóa principal để lấy vé không cần mật khẩu.
- **stage**: một bước build trong Dockerfile nhiều tầng.
