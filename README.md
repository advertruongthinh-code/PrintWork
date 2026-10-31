# PrintWork Blueprint

## System Overview

PrintWork là hệ thống tạo lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Điều phối viên tạo và phát hành lệnh; nhân viên in xem lệnh, mở đường dẫn file và cập nhật trạng thái; quản lý sản xuất giám sát và chốt báo cáo tháng.

Hệ thống gồm bốn miền code tách biệt: server Rust/axum chạy trong container trên NAS, client Qt 5.15 cho Windows, artifact triển khai container, và tooling vận hành. Server giữ toàn bộ trạng thái trong SQLite, xác thực bằng AD/Kerberos, đẩy sự kiện qua WebSocket; client chỉ giữ token trong bộ nhớ.

Trạng thái: design đã duyệt, lô code 1 đã có server và client chạy được. Xem [domain](docs/domain.md) và [STATE](docs/STATE.md).

## Subdirectories & System Boundaries

- **apps**: [./apps/README.md](./apps/README.md) — client Qt 5.15; một binary, đăng nhập HTTPS, router theo role, danh sách lệnh, tạo/phát hành ở văn phòng, hoàn thành ở xưởng.
- **container**: [./container/README.md](./container/README.md) — Dockerfile hai stage và entrypoint lấy vé Kerberos bằng keytab trước khi chạy server.
- **scripts**: [./scripts/README.md](./scripts/README.md) — tooling vận hành (gate, doctor, Graphify, Serena) và provider-switch độc lập.
- **server**: [./server/README.md](./server/README.md) — crate Rust `printwork-server`: HTTP/WS, SQLite, lệnh sản xuất, giao lệnh, báo cáo tháng.

`docs/` chỉ chứa tài liệu, không có contract code; vào từ [STATE](docs/STATE.md), [domain](docs/domain.md) và [SITEMAP design](docs/designs/SITEMAP.md).

## Global Invariants

- Gate của repo là `pwsh -File scripts/tooling/verify.ps1`; chỉ báo xong khi exit 0.
- Không viết application code trước khi design EGM được owner duyệt; design nằm trong `docs/designs/`.
- Mọi thay đổi trạng thái và nội dung lệnh đi qua `POST /api/commands` với `command_id`; retry cùng `command_id` trả kết quả cũ. Tạo nháp (`POST /api/orders`) và chốt báo cáo (`POST /api/reports/finalize`) là route riêng, không idempotent theo `command_id`.
- Mã lệnh `PW-YYYY-NNNNNN` cấp lúc tạo nháp, một dãy mỗi năm, không tái sử dụng; khóa chính vẫn là số nguyên.
- Timestamp lưu mili giây UTC; năm cấp số và kỳ báo cáo tính theo giờ Việt Nam +07:00.
- SQLite mở WAL, `foreign_keys=ON`, `busy_timeout` 5 giây, một writer tuần tự; migration có checksum và không được sửa sau khi áp dụng.
- Phân quyền theo OU đầu tiên trong DN: manager thấy mọi lệnh, coordinator theo `assignee_username`, operator theo `performer_username`.
- Adapter AD và Kerberos chỉ build trên Linux; ngoài Linux đăng nhập trả 503.
- Client Qt 5.15 cần OpenSSL 1.1.1 và các DLL Qt cạnh file chạy; cờ MSVC `/utf-8` là bắt buộc để giữ chữ Việt.

## Global Side Effects

- Server tạo và ghi SQLite cùng WAL tại `db_path`, ghi `audit_path` mỗi lần xóa lệnh, mở TCP theo `listen`, và chạy task nền mỗi giờ để chốt báo cáo tháng.
- Đăng nhập gửi AS-REQ tới KDC và bind LDAP bằng GSSAPI, tức lưu lượng mạng tới NAS.
- Container ghi `/etc/krb5.conf` mỗi lần start và giữ credential cache trong bộ nhớ container.
- Client gọi `POST /api/login`, `GET /api/orders`, `POST /api/orders`, `POST /api/commands`; token chỉ nằm trong bộ nhớ.
- Tooling ghi `.tooling/state`, `.serena/project.yml` và log; provider-switch ghi cấu hình ứng dụng ngoài repo.

## System Verification

- Server: `cargo test --workspace` từ gốc repo.
- Client: `cmake --build build/client --config Release` rồi `ctest --test-dir build/client -C Release` với Qt bin trên PATH.
- Gate đầy đủ: `pwsh -File scripts/tooling/verify.ps1`.

## Bắt đầu

Máy cần Git và agent stack ở user-global: wrapper MCP `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, kho skill `C:\Users\halal\.agents\skills`. Repo không cài skill, MCP hay runtime.

```powershell
git clone https://github.com/advertruongthinh-code/PrintWork.git PrintWork
cd PrintWork
pwsh -File scripts/tooling/bootstrap.ps1
pwsh -File scripts/tooling/verify.ps1
```

`verify.ps1` phải exit 0 trước khi báo hoàn thành bất kỳ việc gì.

## Dành cho agent

Đọc [AGENTS.md](AGENTS.md) trước khi làm. Ba rule: [core](docs/rules/core.md), [workflow](docs/rules/workflow.md), [quality](docs/rules/quality.md).

## Tài liệu

| Tài liệu | Nội dung |
| --- | --- |
| [docs/STATE.md](docs/STATE.md) | Snapshot trạng thái, blocker, next action |
| [docs/domain.md](docs/domain.md) | Domain, quy tắc nghiệp vụ, hạ tầng, quyết định còn mở |
| [docs/rules/](docs/rules/core.md) | Luật vận hành cho agent |
| [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md) | Chỉ mục design đã duyệt |
| [docs/operations/tooling.md](docs/operations/tooling.md) | Tooling, EGM, lệnh vận hành |
| [docs/operations/notion.md](docs/operations/notion.md) | Project PrintWork trên Notion, quy tắc queue |
| [docs/operations/claude-handoff.md](docs/operations/claude-handoff.md) | Bàn giao toolchain MCP và skill cho Claude |

## Chú giải thuật ngữ

- **agent stack**: bộ tool và skill dùng chung cho Claude, Codex và DSH.
- **contract**: file README mô tả interface, invariant và side effect của một thư mục.
- **domain**: miền sản phẩm và quy tắc nghiệp vụ của PrintWork.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **m² lý thuyết**: diện tích từ kích thước chuẩn hóa nhân số lượng.
