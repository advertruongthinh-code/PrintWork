# Quy tắc làm việc cho AI Agent — PrintWork

Áp dụng cho Claude Code, Codex, Antigravity. Đọc thêm khi cần: [README.md](README.md), [docs/domain.md](docs/domain.md) (nghiệp vụ), [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md) (thiết kế đã duyệt), [docs/agent-ops.md](docs/agent-ops.md) (thủ tục worktree, issue, swarm, handoff, CI), [docs/hooks.md](docs/hooks.md) (lời chặn hook).

**Ưu tiên khi mâu thuẫn:** lệnh trực tiếp của owner > file này > `domain.md` và living specs > suy luận của agent (phải nói rõ là suy luận).

Ký hiệu nơi cưỡng chế: **[G]** `.agents/hooks/pre-tool-guard.ps1`, **[S]** `.agents/hooks/stop-quality-gate.ps1`, **[H]** `scripts/tooling/handoff-hook.ps1`, **[V]** `scripts/tooling/verify.ps1`, **[P]** `.githooks/pre-push`. Thêm hoặc đổi hook phải cập nhật [docs/hooks.md](docs/hooks.md) trong cùng commit **[V]**.

## 1. Sản phẩm và hạ tầng

- Quản lý lệnh sản xuất in: điều phối tệp, đồng bộ xưởng thời gian thực, báo cáo tháng. Vai trò theo SID trong `role-mapping.json`: Quản lý sản xuất, Điều phối viên, Nhân viên in.
- **Server:** Rust `axum` + SQLite WAL, Docker trên NAS DS923+ (DSM 7.3), AD/Kerberos `ADVER-TT.LOCAL`, LDAP GSSAPI cổng 389 (không simple bind). Xưởng dùng NAS DS918+ ở LAN khác, nhận `SanXuat` một chiều từ DS923+.
- **Client (Desktop v2):** Lõi C# `.NET Framework 4.8` (`PrintWork.Core`, mở tệp SMB 1 chạm, `LocalSmbProbe`, dò 3 tuyến ưu tiên LAN `300ms`) + **Embedded Web UI** trên `127.0.0.1` (WebView2 trên Win10/11, `--app=` tương thích Chrome 109 trên Win7 x64, QA qua `--qa` + Chrome DevTools). Portable trên Win11/10/7 x64, TLS 1.2, cấu hình/log tại `%LOCALAPPDATA%\PrintWork`; máy trạm không cài Tailscale; tự cập nhật `.zip` có SHA-256 + RSA, bắt buộc cập nhật bằng HTTP 426.
- **Deployer v2:** `.NET 8 + WebView2`, dùng chung hệ HTML/CSS và icon Lucide với Client v2.
- **Kỷ luật mã nguồn:** Cấm `unwrap()`/`expect()` trong mã production Rust; Client bật `Nullable` và coi cảnh báo là lỗi **[V]**; dùng newtype cho đơn vị đo và quyền. Mã, comment, tên test, log, commit (Conventional Commits) bằng tiếng Anh; chuỗi UI tiếng Việt ở `.resx` **[V]**; tài liệu `.md` bằng tiếng Việt. SemVer một nguồn ở `VERSION` **[V]**.

## 2. Cấm tuyệt đối và phải hỏi owner

**Cấm tuyệt đối:**

- Đọc, in, commit hoặc gửi ra ngoài `.env` (trừ `.env.example`), `*.keytab`, `*.pem`, `*.key`, credential, token, khóa API, database hoặc dữ liệu khách hàng thật **[G] [V]**.
- Force-push, `git reset --hard`, `git push --no-verify`, đổi `core.hooksPath` **[G]**; push khi `verify.ps1` chưa đạt **[G] [P]**.
- Viết mã ứng dụng trước khi owner duyệt design.
- Emoji, kể cả ký hiệu dấu tích và ngôi sao **[S] [V]**.
- Gọi CLI agent khác (`codex exec`, `claude -p`, `gemini`) **[G]** (riêng Claude chỉ chạy khi tin gần nhất của owner có dòng riêng `duyệt gọi CLI`).
- Dùng model `astra` (Codex) hoặc Gemini 4 Carbon cho cả điều phối lẫn subagent **[G]**.

**Phải hỏi owner:** xóa thư mục lớn hoặc dữ liệu chưa backup; sửa ngoài repo; cài package, đổi phiên bản tool/model; đổi phạm vi hoặc quy tắc; dịch vụ tốn tiền.

## 3. Hai mức làm việc và công cụ

- **Việc thường** (docs, tooling, test, mã ngoài vùng nhạy cảm): tự làm trên worktree riêng, chạy `verify.ps1` đúng phạm vi (Repo; thêm Server khi chạm `server/`/`crates/`; thêm Client + UI smoke trên Windows khi chạm `client/`), mở PR, đợi CI đạt rồi tự merge và dọn worktree.
- **Vùng nhạy cảm / Nặng** (auth, schema/migration, giao lệnh/SSE/route, update/installer, Deployer, deploy/backup/release, `VERSION`, Cargo, tệp nối hook, `.githooks/`, đổi hợp đồng API/WS hoặc hành vi ở xưởng): lập plan có rủi ro và hoàn tác chờ duyệt; lưu `handoff.ps1 Save` trạng thái `working` liệt kê `paths`, `task_source`, `design_spec` trong SITEMAP và `approval` trước khi sửa **[G] [H]**; chạy `verify.ps1` đầy đủ + 1 lượt review độc lập/bảo mật.
- **Khảo sát & Skill:** Graphify và Serena là công cụ sẵn có để tra kiến trúc/symbol khi hữu ích (không chặn đọc/tìm tệp). Ba bộ `pstack`, `egm`, `agent-skills` là workflow độc lập ([docs/skill-routing.md](docs/skill-routing.md)); agent tự chọn theo mô tả hoặc lệnh owner. Chỉ hỏi làm rõ khi yêu cầu thật sự mơ hồ.

## 4. Xong việc và giao tiếp với owner

- Chạy `pwsh -File scripts/tooling/verify.ps1` đạt `exit 0` với phạm vi khớp nhánh **[G] [S] [P]**; không sửa test để né lỗi.
- Sửa UI Desktop hoặc Deployer: có dấu UI smoke mới, mở xem ảnh PNG mới sau lần sửa cuối và đối chiếu 1:1 với mockup **[S]** (Web UI kiểm thêm `--qa` + Chrome DevTools).
- Tách commit giữa tooling (`.agents/`, `.codex/`, `.claude/`, `scripts/tooling/`) và mã sản phẩm (`client/`, `server/`, `crates/`); chạy `git add` rồi `git commit` thành hai lệnh **[G]**.
- Đổi hợp đồng thì cập nhật `docs/domain.md`, `docs/designs/*` cùng lúc. Trước thao tác phá hủy: commit, tag, push. Đổi rule cần owner duyệt và issue `type:adr`.
- **Trả lời owner:** ngôn ngữ vận hành xưởng/văn phòng, đi thẳng vào trạng thái và hành động kế tiếp, không đổ khối log >45 dòng (trừ khi owner xin) **[S]**, không emoji **[S]**, báo lỗi QA tồn đọng phải kèm `#<issue>` **[S]**. Chủ động làm luôn khi có phương án `(Recommended)` an toàn; khi buộc phải hỏi thì hỏi từng câu một kèm giả thuyết và đề xuất.
