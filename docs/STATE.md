# Trạng thái hiện tại

- Cập nhật: 2026-11-20.
- Giai đoạn: chuyển quy trình phát triển sang Google Antigravity (model Gemini). Đã gỡ bỏ rule và tooling đa-client cũ (Codex, Claude handoff, DSH, Graphify, Serena) khỏi phạm vi repo; phần đề xuất rule và tool mới cho Antigravity tạm hoãn để làm sau. Hạ tầng triển khai thử trên NAS DS923+ đã được rollback hoàn toàn để chuẩn bị triển khai sạch; mã nguồn server và client trong Git giữ nguyên.
- Domain: hệ thống lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Chi tiết ở [domain](domain.md).
- Design: [SITEMAP](designs/SITEMAP.md) có [lệnh sản xuất và báo cáo diện tích in](designs/lenh-san-xuat-va-bao-cao.md) ở trạng thái `approved` (kèm quy ước mã lệnh `PW-YYYY-NNNNNN`, `change_log`, chỉ WebSocket) và [addendum dashboard](designs/lenh-san-xuat-va-bao-cao-addendum-dashboard.md) ở trạng thái `draft` chờ owner duyệt.
- Ràng buộc: không viết application code trước khi có design được owner duyệt.
- Tiến độ mã nguồn (lô code 1):
  - Server Rust (`server/`): đã hoàn thành khung server, SQLite WAL + migration `0001_init.sql` (ghim LF qua `.gitattributes`), cấp số `PW-YYYY-NNNNNN`, adapter AD/Kerberos cho Linux (`krb5.rs`, `ad.rs`), route login, tạo/sửa/phát hành/chuyển trạng thái/xóa lệnh, `POST /api/commands` idempotent, giao lệnh & WebSocket `/ws` (đã vá `delivery::device_owned_by`), chốt báo cáo tháng, export CSV và scheduler nền.
  - Client Qt 5.15.2 (`apps/client/`): build được trên Windows bằng MSVC (`/utf-8`) + Qt 5.15.2 (`C:\Qt\5.15.2\msvc2019_64`); có màn đăng nhập HTTPS (cần OpenSSL 1.1.1w cạnh file exe), router theo role, danh sách lệnh, tạo nháp/phát hành (văn phòng) và hoàn thành (xưởng). Chưa đóng gói bộ cài phát hành và chưa làm lát dashboard (chờ duyệt addendum).
  - Container (`container/`): giữ `Dockerfile` hai tầng, `entrypoint.sh` và `printwork.toml.example` trong Git cho lần triển khai mới sau này.
- Phát hiện hạ tầng NAS DS923+ đã đo (từ 29/10, giữ lại làm tham chiếu):
  - NAS chạy DSM 7.3.2, x86_64, RAM tổng 3 890 MiB; Synology Directory Server vận hành AD domain `adver-tt.local` (realm `ADVER-TT.LOCAL`, DC `NAS.adver-tt.local`, base DN `DC=adver-tt,DC=local`, user dưới `OU=BENTRE`). Chứng chỉ Let's Encrypt cho `*.nas-adver-tt-hq.synology.me` hợp lệ tới 14/01/2027. Máy xưởng chạy Windows 7 (cần Qt 5.15, không dùng được Qt 6 hay Tailscale).
- Rollback NAS DS923+ (ngày 2026-11-20):
  - Đã dừng và xóa 5 container (`printwork` và 4 container test exited), prune toàn bộ image và build cache Docker (thu hồi 9,183 GB).
  - Đã xóa rule Reverse Proxy `printwork.nas-adver-tt-hq.synology.me:443 -> localhost:8080` qua DSM WebAPI và xác nhận Nginx không còn tham chiếu `printwork`.
  - Đã xóa `/volume1/Setup/PrintWork` (gồm SQLite `data/`, `config/printwork.keytab`, `config/printwork.toml`, `backup/`).
  - Đã xóa tài khoản AD `printwork-svc` và gỡ hai SPN `ldap/10.0.0.10`, `ldap/100.100.99.123` khỏi `NAS$`.
  - Đã gỡ package `ContainerManager` và xóa shared folder rỗng `docker` (`/volume1/docker`).
  - Đã thu hồi khóa SSH công khai `sysadmin@nas-adver-tt-hq` khỏi `~/.ssh/authorized_keys` của `sysadmin`.
  - Không đụng vào `/etc/krb5.conf`, `/volume1/SanXuat`, phần còn lại của `/volume1/Setup`, các SPN chuẩn của `NAS$`, hay các tài khoản AD khác.
- Tooling & gate hiện tại:
  - Đã gỡ cấu hình `.codex/`, `.serena/`, `.graphifyignore`, `.vscode/tasks.json`, `tooling-versions.json`, các doc/script cũ của Graphify, Serena, `bootstrap.ps1`, `doctor.ps1`, `claude-handoff.md`, `agent-playbook.md`, `tooling.md`, cùng Git hooks và watcher nền Graphify trong phạm vi repo.
  - Gate repo hiện tại: `pwsh -File scripts/tooling/verify.ps1` (kiểm tra LF của `server/migrations/*.sql`, cấu trúc phẳng `docs/reports/`, và chạy `cargo test --workspace`).
  - Môi trường build Windows ghi nhận từ 29/10: Rust `stable-x86_64-pc-windows-msvc` dùng `[profile.dev] debug = 0` tránh lỗi MSVC `D8050` khi biên dịch `sqlite3.c`; test dùng `target/test-data`.
- Quyết định còn mở: note tại Workshop, Archive Viewer, cơ chế cập nhật phiên bản client, script sao lưu Google Drive, duyệt addendum dashboard, tag phiên bản khi triển khai lại lên NAS.
- Next action: owner đổi hoặc vô hiệu hóa mật khẩu tạm của tài khoản `sysadmin` trên NAS DS923+ (và xóa cặp khóa tạm `.dev/egm/nas_sysadmin_ed25519*` nếu không cần giữ), sau đó chọn việc tiếp theo: (1) bổ sung rule và tool mới tối ưu cho Google Antigravity, (2) duyệt [addendum dashboard](designs/lenh-san-xuat-va-bao-cao-addendum-dashboard.md), hoặc (3) đóng gói client lô 1 kèm Qt 5.15.2 và OpenSSL 1.1.1w DLL.

## Chú giải thuật ngữ

- **addendum**: tài liệu bổ sung hoặc điều chỉnh một phần của design đã duyệt.
- **design**: tài liệu thiết kế được owner duyệt trước khi code.
- **domain**: miền sản phẩm và quy tắc nghiệp vụ.
- **gate**: bước kiểm chứng bắt buộc.
- **rollback**: đưa trạng thái hệ thống về sạch như trước khi triển khai thử.
- **SPN**: Service Principal Name trong Kerberos/AD.
