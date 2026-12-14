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
- Tự ý gọi CLI agent khác (`codex exec`, `claude -p`, `gemini`) **[G]**: mặc định bị chặn trên cả 3 nền tảng; chỉ được gọi sau khi owner gõ dòng riêng `duyệt gọi CLI` trong hội thoại hiện tại (có hiệu lực suốt hội thoại cho tới khi owner gõ `dừng gọi CLI` / `tắt gọi CLI` / `hủy gọi CLI` / `không duyệt gọi CLI`, hoặc kết thúc hội thoại).
- Dùng model `astra` (Codex) hoặc Gemini 4 Carbon cho cả điều phối lẫn subagent **[G]**.

**Phải hỏi owner:** xóa thư mục lớn hoặc dữ liệu chưa backup; sửa ngoài repo; cài package, đổi phiên bản tool/model; đổi phạm vi hoặc quy tắc; dịch vụ tốn tiền.

## 3. Hai mức làm việc và công cụ

- **Việc thường** (docs, tooling, test, mã ngoài vùng nhạy cảm): tự làm trên worktree riêng, chạy `verify.ps1` đúng phạm vi (Repo; thêm Server khi chạm `server/`/`crates/`; thêm Client + UI smoke trên Windows khi chạm `client/`), mở PR, đợi CI đạt rồi tự merge và dọn worktree.
- **Vùng nhạy cảm / Nặng** (auth, schema/migration, giao lệnh/SSE/route, update/installer, Deployer, deploy/backup/release, `VERSION`, Cargo, tệp nối hook, `.githooks/`, đổi hợp đồng API/WS hoặc hành vi ở xưởng): lập plan có rủi ro và hoàn tác chờ duyệt; lưu `handoff.ps1 Save` trạng thái `working` liệt kê `paths`, `task_source`, `design_spec` trong SITEMAP và `approval` trước khi sửa **[G] [H]**; chạy `verify.ps1` đầy đủ + 1 lượt review độc lập/bảo mật.
- **Khảo sát & Skill:** Graphify và Serena là công cụ sẵn có để tra kiến trúc/symbol khi hữu ích (không chặn đọc/tìm tệp). Ba bộ `pstack`, `egm`, `agent-skills` chạy độc lập ở mức workflow, còn các skill đơn lẻ giữa các bộ có thể kết hợp linh hoạt theo bài toán ([docs/skill-routing.md](docs/skill-routing.md)). Chỉ hỏi làm rõ khi yêu cầu thật sự mơ hồ.

## 4. Xong việc và giao tiếp với owner

- Chạy `pwsh -File scripts/tooling/verify.ps1` đạt `exit 0` với phạm vi khớp nhánh **[G] [S] [P]**; không sửa test để né lỗi.
- Sửa UI Desktop hoặc Deployer: có dấu UI smoke mới, mở xem ảnh PNG mới sau lần sửa cuối và đối chiếu 1:1 với mockup **[S]** (Web UI kiểm thêm `--qa` + Chrome DevTools).
- Tách commit giữa tooling (`.agents/`, `.codex/`, `.claude/`, `scripts/tooling/`) và mã sản phẩm (`client/`, `server/`, `crates/`); chạy `git add` rồi `git commit` thành hai lệnh **[G]**.
- Đổi hợp đồng thì cập nhật `docs/domain.md`, `docs/designs/*` cùng lúc. Trước thao tác phá hủy: commit, tag, push. Đổi rule cần owner duyệt và issue `type:adr`.
- **Trả lời owner:** ngôn ngữ vận hành xưởng/văn phòng, đi thẳng vào trạng thái và hành động kế tiếp, không đổ khối log >45 dòng (trừ khi owner xin) **[S]**, không emoji **[S]**, báo lỗi QA tồn đọng phải kèm `#<issue>` **[S]**. Chủ động làm luôn khi có phương án `(Recommended)` an toàn; khi buộc phải hỏi thì hỏi từng câu một kèm giả thuyết và đề xuất.

## 5. Matrix Model Routing và Skill Routing (Cưỡng chế mềm)

Hook không chặn lệch bậc model hay chọn skill. Agent tự chọn model theo bảng gợi ý dưới đây; **không tự routing sang `fable`, `carbon` (Gemini 4 Carbon), `astra`** (ba model này vẫn bị chặn cứng ở hook **[G]**; riêng `fable` chỉ chạy khi owner gõ dòng `duyệt Fable`). Về skill: các bộ dạng workflow (`pstack`, `egm`, `agent-skills`) dùng độc lập theo quy trình của từng bộ; **các skill đơn lẻ trong các bộ có thể kết hợp linh hoạt với nhau** theo từng bài toán.

**Điểm chuẩn tham chiếu (cập nhật 2026-12-14 từ `artificialanalysis.ai` v5.0.2 & `livebench.ai` 2.0):**

- **Gemini 4 Neon** (high/xhigh): AA ~61 | LiveBench **87.4** (#1 tổng thể, Coding **89.7**, Reasoning 89.6, Long Agentic 82.6) — tối ưu cho agent dài hơi, kiến trúc, review đa tầng.
- **Claude Opus 5.5** (high/xhigh): AA ~58–59 | LiveBench ~83.4 (Coding 87.1, Reasoning **92.2** #1) — tối ưu cho suy luận sâu, bảo mật, thiết kế hệ thống.
- **GPT-6.2 Sol** (low/medium/high/xhigh): AA ~55–57 ($2/$10 per 1M) — model chủ lực cho Codex theo mức effort.
- **Claude Sonnet 5.5** (medium/high): AA ~55 ($2/$10 per 1M) — thi công hàng ngày nhanh, tiết kiệm.
- **Gemini 4 Hydrogen** (low/high): AA ~51–54 | LiveBench ~77.0 ($1.50/$7.50 per 1M) và **Claude Haiku** (low) — khảo sát nhanh, theo dõi CI, trình duyệt QA, việc cơ học.
- *(Leo thang đặc biệt: **Claude Fable 5.2** AA ~65 / LiveBench ~84.9 chỉ dùng khi owner gõ `duyệt Fable`.)*

| Nhóm công việc PrintWork | Phạm vi / Tech stack | Claude | Codex (`gpt-6.2-sol`) | Antigravity (`swarm` / `subagent`) | Skill gợi ý (workflow độc lập; skill đơn lẻ có thể kết hợp) |
| --- | --- | --- | --- | --- | --- |
| Khảo sát mã, tìm tệp, theo dõi CI/PR, việc cơ học | Repo, GitHub Actions, Graphify/Serena | `haiku` (`low`) | `low` | `gemini-4-hydrogen-low` / `flash` | `graphify`, `pstack:ketchup`, `caveman` |
| Thiết kế tính năng, đổi nghiệp vụ xưởng/văn phòng, hợp đồng API/WS/SSE | `docs/domain.md`, `docs/designs/`, OpenAPI/SSE/WS | `opus` (`high`–`xhigh`) | `high` | `gemini-4-neon-high` / `pro` | `egm` (`egm-brainstorm`, `egm-draft`, `egm-review`) HOẶC `pstack:architect`, `pstack:interrogate`, `pstack:reframe` HOẶC `agent-skills:api-and-interface-design` |
| Backend Rust, SQLite WAL, `FICLONE`, đồng bộ DS923+/DS918+, sidecar ảnh | `server/`, `crates/printwork-thumbs/` | `sonnet` (`medium`), lỗi khó dùng `opus` (`high`) | `medium`–`high` | `gemini-4-hydrogen-high` hoặc `gemini-4-neon-high` | `agent-skills:test-driven-development`, `debugging-and-error-recovery` HOẶC `pstack:tdd`, `pstack:blast-radius` |
| Auth AD/Kerberos (`ADVER-TT.LOCAL`, LDAP GSSAPI 389), phân quyền SID, bảo mật, migration DB | `server/src/auth*`, `role-mapping.json`, `migrations/` | `opus` (`xhigh`) | `xhigh` | `gemini-4-neon-xhigh` / `claude-opus-5-5-high` | `agent-skills:security-and-hardening`, `doubt-driven-development` HOẶC `pstack:blast-radius`, `pstack:principle-fix-root-causes` |
| Client Desktop C# `.NET Framework 4.8` (SMB 1 chạm, 3 tuyến LAN/Tunnel, TOFU TLS, Win7/10/11 Portable) | `client/src/PrintWork.Core/`, `PrintWork.Desktop/`, `installer/*.ps1` (PS 2.0) | `sonnet` (`medium`), gỡ lỗi mạng/Win7 dùng `opus` (`high`) | `medium`–`high` | `gemini-4-hydrogen-high` hoặc `gemini-4-neon-high` | `agent-skills:incremental-implementation`, `debugging-and-error-recovery` HOẶC `pstack:tdd`, `pstack:figure-it-out` |
| Embedded Web UI Client v2 & Deployer v2 (WebView2, Chrome 109 Win7 `--app=`, HTML/CSS/Lucide, WCAG 2.2 AA, `--qa` DevTools) | `client/` Web UI, `PrintWork.Deployer/`, đối chiếu mockup | `sonnet` (`medium`) hoặc `opus` (`high`) | `medium`–`high` | `gemini-4-neon-high` / `gemini-4-hydrogen-high` | `impeccable`, `frontend-ui-engineering`, `accessibility-engineering`, `browser-testing-with-devtools` HOẶC `pstack:unslop` |
| Deployer `.NET 8`, Docker DS923+/DS918+, Cloudflare Tunnel, Auto-update `.zip` SHA-256+RSA (HTTP 426), Backup/Archive | `deploy/`, `scripts/release/`, `PrintWork.Deployer.Core/`, `VERSION` | `opus` (`high`–`xhigh`) | `high`–`xhigh` | `gemini-4-neon-high`–`xhigh` | `agent-skills:shipping-and-launch`, `security-and-hardening`, `ci-cd-and-automation` HOẶC `pstack:principle-make-operations-idempotent` |
| Review độc lập, QA, Audit hiệu năng/bảo mật, Đóng gói Release | Diff PR, ảnh PNG UI smoke, test suite | `opus` (`high` review/QA, `xhigh` bảo mật) | `high`–`xhigh` | `gemini-4-neon-high`–`xhigh` | `agent-skills:code-review-and-quality`, `ponytail-review`, `egm-drift-report` HOẶC `pstack:show-me-your-work` |
