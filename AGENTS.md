# Quy tắc làm việc cho AI Agent — PrintWork

Tài liệu quy tắc hợp nhất cho Gemini/Antigravity, Codex và Claude Code trên `E:\PrintWork` (Claude Code đọc trực tiếp `AGENTS.md`, không dùng `CLAUDE.md`; máy làm việc cần bật plugin `cc-plugin-agents-md` với `instructionFiles = claude-md-or-agents-md`; skill `ui-ux-pro-max` cần junction cục bộ: `New-Item -ItemType Junction -Path .claude\skills\ui-ux-pro-max -Target .agents\skills\ui-ux-pro-max`, thư mục `.claude/skills/` được gitignore). Giới thiệu và hướng dẫn chạy ở [README.md](README.md), nghiệp vụ ở [docs/domain.md](docs/domain.md), danh mục thiết kế đã duyệt ở [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md).

## 1. Bối cảnh sản phẩm và môi trường vận hành

- **Sản phẩm:** PrintWork quản lý lệnh sản xuất cho hoạt động in (điều phối tệp/Dropzone, đồng bộ xưởng thời gian thực, chốt báo cáo tháng và nhiều tiện ích vận hành; 3 vai trò phân theo SID trong `role-mapping.json` (tài khoản và nhóm AD): Quản lý sản xuất, Điều phối viên, Nhân viên in).
- **Môi trường bắt buộc:**
  - **Client:** chạy trên **Windows 11, Windows 10 và Windows 7 (x64)** theo mô hình **Portable hoàn toàn (không cần cài, giải nén `PrintWork-Portable-<ver>-x64.zip` chạy thẳng `PrintWork.Desktop.exe`)**; hỗ trợ High-DPI trên Win 10/11; lưu cấu hình/log ở `%LOCALAPPDATA%\PrintWork`; **0 máy trạm văn phòng/xưởng cài Tailscale** (chỉ 2 NAS và máy dev có Tailscale); hỗ trợ **kiểm tra và tự cập nhật gói Portable `.zip`** qua `GET /api/version` (kiểm `SHA-256` + chữ ký `RSA-SHA256`, hỗ trợ nhắc mềm và chặn cứng `HTTP 426` bắt buộc cập nhật khi dưới `min_supported_version`, không ép khởi động lại máy đang in).
  - **Server:** triển khai bằng Docker trên **NAS Synology DS923+ (DSM 7.3)** tại văn phòng, xác thực qua Active Directory / Kerberos (`ADVER-TT.LOCAL`, LDAP GSSAPI cổng 389, không simple bind). Xưởng ở mạng LAN khác dùng **NAS DS918+** (đồng bộ một chiều `SanXuat` từ DS923+ qua Synology Shared Folder Sync trên Tailscale, DS923+ polling kiểm trạng thái đồng bộ mỗi 15s, phục vụ SMB tại `192.168.1.10`).
- **Tech stack (đã chốt):**
  - **Server:** **Rust (`axum` + SQLite WAL)**. Cưỡng chế bằng máy: `cargo fmt --check`, `cargo clippy --workspace --all-targets -- -D warnings`, cấm `unwrap()`/`expect()` trong production code, dùng newtype cho đơn vị đo/quyền (`Mm`, `AreaMm2`, `ActorScope`).
  - **Client:** **C# WPF (`.NET Framework 4.8`, SDK-style `.csproj`)** chạy nhẹ dưới khay hệ thống trên Win 11/10/7 x64, ép TLS 1.2 (Schannel). Cưỡng chế bằng máy: `TreatWarningsAsErrors`, bật `Nullable`, Roslyn analyzers và `dotnet test` (xUnit).

## 2. Bản đồ SSoT và quy trình GitHub Plan / Sub-issues

| Nơi lưu | Vai trò SSoT | Nội dung được phép lưu |
| --- | --- | --- |
| **GitHub Repo** (`E:\PrintWork`) | SSoT sản phẩm | Code ứng dụng, script build/verify, hướng dẫn cài đặt/giới thiệu/chạy (`README.md`), **living specs đã duyệt** (`docs/domain.md`, `docs/designs/*`), chuẩn thiết kế Impeccable (`PRODUCT.md`, `DESIGN.md`, `.impeccable/config.json`, `.impeccable/design.json`), `.agents/hooks.json`, `.codex/hooks.json`, `.claude/settings.json`, `.serena/project.yml`, `.graphifyignore`, và `AGENTS.md` |
| **GitHub Issues + Projects v2** (`advertruongthinh-code/PrintWork`) | SSoT vận hành & backlog | **Plan cha** (`type:plan`, theo dõi 3 chặng EGM -> `agent-skills` -> Nghiệm thu), **Slice con** (`type:slice` gắn Sub-issue để tính % tự động), bug (`type:bug`), QA (`type:qa`), ADR (`type:adr`), nhãn chặng/trạng thái (`status:needs-owner`, `stage:*`, `agent:*`) và bảng Kanban Projects v2 |
| **Local `.dev/`** (gitignore) | Nháp tạm cục bộ | File nháp EGM, ghi chú tạm, không bao giờ đẩy lên GitHub |

- Tuyệt đối không đẩy file nháp chưa duyệt, nhật ký trò chuyện hay file trạng thái phiên (`.dev/handoff/`) lên GitHub (cưỡng chế bởi `verify.ps1`).
- Chống giẫm chân nhau (cưỡng chế bởi `handoff.ps1` + `pre-tool-guard.ps1`): với task Mức 1 / vùng nhạy cảm, bắt buộc lưu checkpoint `working` kèm `task_source` (`gh:<số-issue>:doing:<assignee>` hoặc `owner_direct` khi owner giao trực tiếp / ngoại tuyến), `design_spec` đã duyệt trong `SITEMAP.md` và `approval`; script tự chặn hai task `working` trùng file hoặc cùng vùng nhạy cảm.
- **Vận hành bảng `PrintWork Roadmap` (Project `#1`):** Cả owner và 3 AI agent (Antigravity, Claude, Codex) đều có thể tạo Issue; tuy nhiên **AI agent chịu trách nhiệm chính** dùng `gh` CLI tự tạo/cập nhật Plan & Slice, gắn Sub-issue, đưa vào Project `#1` (kể cả Issue do owner tạo tay) và cập nhật `Stage`/`Agent` để owner chủ yếu chỉ cần mở xem tiến độ.
- **Liên kết tự động:** Commit/PR ghi `Refs #<issue>` hoặc `Closes #<issue>` để GitHub tự cập nhật tiến độ Slice con và thanh % trên Plan cha; mọi thay đổi cần owner duyệt gắn nhãn `status:needs-owner`.
- **Finding QA / Test / Audit / Review & tra cứu:** Mọi finding chưa sửa ngay trong phiên bắt buộc mở Issue `type:bug` hoặc `type:qa` trên GitHub (gắn Sub-issue vào Plan cha hoặc đưa vào Project `#1` ở `Stage = QA & Review`, cưỡng chế bởi `stop-quality-gate.ps1` chặn dừng nếu báo lỗi còn tồn mà thiếu mã `#<số-issue>`); ảnh PNG / raw log giữ tại `.dev/runs/`. Tra cứu nhanh lỗi đang mở: `gh issue list --label type:bug --state open`, `gh issue list --label type:qa --state open`, `gh issue list --label status:needs-owner --state open`, và bằng chứng gần nhất ở `.dev/runs/latest/`.

## 3. Kim tự tháp Niềm tin và tiến hóa Rule (Living Rules)

- **Ưu tiên cưỡng chế bằng máy:** Compiler/type/linter/test/hook > Kiểm chứng chạy thật (Runtime Verification) > Văn bản (`AGENTS.md`).
- **Mọi lỗi lặp lại phải thành check tự động:** Mỗi khi AI mắc một lỗi có thể tái diễn, không chỉ nhắc lại bằng chữ — phải thêm test, lint rule, check trong `verify.ps1`, hoặc hook để chặn lỗi đó vĩnh viễn.
- **Bằng chứng chạy thật cho chủ dự án non-tech:** Thay đổi giao diện hoặc luồng nghiệp vụ phải kèm verification artifact (kết quả test + ảnh chụp màn hình hoặc smoke test E2E) để owner kiểm chứng nhanh.
- **Rule là tài liệu sống:** Rule được phép cập nhật khi PrintWork phát triển hoặc đổi tech stack (cần owner duyệt, ghi lý do trên GitHub Issue `type:adr`). Khi một quy tắc văn xuôi đã được cưỡng chế bằng check tự động thì rút gọn phần văn xuôi để `AGENTS.md` luôn ngắn gọn.

### Bàn giao agent và tiếp quản phiên (Handoff v2)

- **Ghi nhận thụ động, không ngắt ngang:** Hook `SessionStart`/`Stop`/`Failure` âm thầm ghi con trỏ phiên chat vào `.dev/handoff/sessions.json` (gitignored, 0 token). Không dùng `PreInvocation` hay timer ngắt ngang giữa chừng khi đang làm việc hoặc xoay vòng account.
- **Tiếp quản khi đổi account hoặc đổi AI agent:** Agent mới chạy `pwsh -File scripts/tooling/handoff.ps1 Digest` để đọc bản tóm tắt chuẩn hóa từ lịch sử chat thật (đã tự lọc bí mật), kết hợp `gh issue list --label status:doing`, `git diff --stat` và khảo sát **Graphify + Serena MCP** trước khi tiếp tục; dùng `handoff.ps1 Resume` để nhận quyền task mượt mà (tự đánh dấu `verification = stale` nếu có thay đổi).
- **Chốt Mức 1 & đồng bộ 3 hệ agent:** Task Mức 1 / vùng nhạy cảm vẫn bắt buộc có `handoff.ps1 Save` (`task_source`, `design_spec`, `approval`) trước khi sửa file, và `handoff-hook.ps1` (`Stop`) chặn dừng nếu workspace Mức 1 bị sửa dở chưa khai báo. `.agents/hooks.json` (Antigravity), `.codex/hooks.json` (Codex) và `.claude/settings.json` (Claude Code) cùng gọi chung `handoff-hook.ps1`, `pre-tool-guard.ps1` và `stop-quality-gate.ps1`; `verify.ps1 -Scope Repo` tự kiểm đồng bộ và chạy `test-handoff.ps1`.
- **Luân phiên tiếp sức & tách commit (cưỡng chế bởi `pre-tool-guard.ps1`):** Cấm agent này gọi chéo CLI của agent khác (`codex exec`, `claude -p`) để tránh lồng hook `PreToolUse`/`Stop`, đè `session_id` trong `sessions.json` và đốt quota chéo; xoay ca qua Git + `handoff.ps1 Digest`/`Resume` + GitHub Issues. Cấm gộp tệp tooling/hooks (`.agents/`, `.codex/`, `.claude/`, `scripts/tooling/`) vào chung commit với mã sản phẩm (`client/`, `server/`, `crates/`). Trên Codex, cấm dùng model `astra` (kể cả kế thừa) và chặn tier/effort thấp cho Verifier/Reviewer.

## 4. Quyền hạn, ranh giới và vùng nhạy cảm

**Thứ tự ưu tiên khi mâu thuẫn:** Lệnh trực tiếp của owner trong phiên > File này > `docs/domain.md` và living specs đã duyệt > suy luận của agent (phải nói rõ là suy luận).

- **Tự làm:** Đọc/sửa/tạo file trong `E:\PrintWork` đúng phạm vi SSoT; chạy build/test/verify và `ui-smoke.ps1`; commit theo mô hình **Trunk-Based** và đẩy trực tiếp lên `main` sau khi `verify.ps1` cục bộ đạt `exit 0` (chỉ tách nhánh ngắn khi thử nghiệm rủi ro cao cần cô lập).
- **Phải hỏi owner trước:** Xóa thư mục lớn hoặc dữ liệu chưa backup/tag; sửa file ngoài `E:\PrintWork`; cài package hoặc đổi version tool/provider/model; đổi phạm vi nghiệp vụ hoặc quy tắc; gọi dịch vụ tốn tiền.
- **Cấm tuyệt đối:**
  1. Không đọc, in, commit hoặc gửi ra ngoài credential, token, khóa API, `.env`, `*.keytab`, database thật hoặc dữ liệu khách hàng thật.
  2. Không sửa lịch sử Git đã push (`--force`, `--force-with-lease`); không push lên `main` khi `verify.ps1` chưa chạy hoặc còn lỗi.
  3. Không viết application code trước khi có design được owner duyệt.
  4. Không dùng emoji trong mọi nội dung.
- **Hai mức plan (cưỡng chế bởi `pre-tool-guard.ps1` + `handoff.ps1`):**
  - **Mức 0 (việc nhỏ):** Dễ revert trong 5 phút, `< 4` tệp sản phẩm, không đổi hợp đồng, không chạm vùng nhạy cảm -> làm thẳng (vẫn bắt buộc khảo sát Graphify + Serena, chạy `verify.ps1` và review độc lập).
  - **Mức 1 (việc lớn `>= 4` tệp sản phẩm / đổi hợp đồng / vùng nhạy cảm):** Đổi schema, API/WS, cấu hình hoặc chạm **vùng nhạy cảm** (`auth` AD/Kerberos, `schema/migration`, giao lệnh/SSE/route, publish/sửa lệnh đã phát hành, cơ chế update/installer, backup/restore, cấu hình deploy NAS/release) -> lập plan rõ phạm vi, rủi ro, rollback, chờ owner duyệt và ghi checkpoint `working` (`task_source`, `design_spec` trong `SITEMAP.md`, `approval`) trước khi sửa file.

## 5. Điều phối EGM và `addyosmani/agent-skills` (cho chủ dự án non-tech)

- **Giao tiếp (cưỡng chế một phần bởi `stop-quality-gate.ps1`):** Giải thích theo ngôn ngữ vận hành xưởng/văn phòng; hỏi từng câu ngắn kèm 1 lựa chọn `(Recommended)` và lý do ngắn; tóm tắt rủi ro. Hook `Stop` chặn cứng câu trả lời có emoji, khối raw log `> 45` dòng (trừ khi owner yêu cầu xem raw log), hoặc báo cáo hoàn tất dài `> 3200` ký tự.
- **Chặng 1 — Thiết kế (tính năng mới, đổi nghiệp vụ, vùng nhạy cảm):** Dùng **EGM** (`/egm:egm-brainstorm` -> `/egm:egm-draft` -> `/egm:egm-review`). Trong mọi phiên làm rõ/brainstorm, **bắt buộc hỏi từng câu một theo kiểu `/interview-me`** (nêu giả thuyết + % độ tin cậy, đưa kèm các phương án cụ thể với 1 lựa chọn `(Recommended)` và lý do/suy đoán ngắn — không dồn nhiều câu hỏi mở cùng lúc; quy tắc này ưu tiên cao hơn phần hỏi mở không phương án của `egm-brainstorm`). Vì 7/8 skill EGM không tự kích hoạt, agent phải dừng trước khi code và nhắc owner gọi đúng lệnh EGM, rồi tóm tắt phản biện Goldfish thành rủi ro nghiệp vụ để owner duyệt. Chỉ lưu bản đã duyệt vào `docs/designs/` và cập nhật `SITEMAP.md` (`pre-tool-guard.ps1` chặn sửa vùng nhạy cảm nếu thiếu `design_spec` đã duyệt trong `SITEMAP.md`). Không dùng `spec-driven-development`.
- **Chặng 2 — Thi công, test & sửa lỗi (việc nhỏ đi thẳng vào đây):** Dùng bộ **Addy Osmani** tự kích hoạt kết hợp `ponytail` mức `ultra`. Không dùng `egm-lite` cho việc nhỏ.
- **Chốt chặn bắt buộc trong & sau mỗi đợt code (cưỡng chế bằng `verify.ps1` + hook trên cả 3 hệ agent):**
  1. `verify.ps1` ghi dấu SHA-256 nguồn vào `.dev/runs/latest/verify-stamp.json` (`pre-tool-guard.ps1` chặn `git commit`/`push` khi dấu thiếu hoặc cũ); khi chạy `-Scope Client` trên Windows cục bộ tự chạy `ui-smoke.ps1 -SkipBuild`, `PrintWork.InteractiveAudit.exe` và ghi `.dev/runs/latest/ui-smoke-stamp.json`.
  2. Mọi thay đổi trong `PrintWork.Desktop` (`.xaml`, `.cs`, `.resx`) bắt buộc nạp skill UI (`impeccable`/`ui-ux-pro-max`) và **đọc trực tiếp ảnh PNG mới** bằng `read_file` sau lần sửa UI cuối cùng trước khi báo hoàn thành.
  3. Mọi đợt sửa mã nguồn hoặc test (`>= 1` tệp) bắt buộc chạy đánh giá độc lập (`code-reviewer` / `test-engineer` / `security-auditor`, hoặc skill `code-review-and-quality` / `ponytail-review` nếu hết quota subagent).
  4. Mọi đợt sửa mã `.rs` / `.cs` cục bộ bắt buộc khảo sát trước bằng **Graphify** + **Serena** (`pre-tool-guard.ps1` chặn sửa trực tiếp và `stop-quality-gate.ps1` hậu kiểm).
- **Chặng 3 — Nghiệm thu & phát hành:** Dùng **Addy Osmani** (review code, bảo mật, test) và **EGM** (`/egm:egm-drift-report`) để đối chiếu code với living specs đã duyệt.
- **Pipeline tự động `/swarm` 4 tầng (ít can thiệp tay, lưu bằng chứng ở `.dev/runs/`):**
  - **Tầng 0 (Machine Gate 0-token):** mọi kiểm tra lặp lại (`verify.ps1`: WCAG `>= 4.5:1`, XAML contrast/layout contracts, PS 2.0 check, `cargo fmt/clippy/test`, `dotnet build/test`) tự chạy bằng script không tốn token LLM.
  - **Tầng 1 (`/swarm` Author + Verifier tách biệt ngữ cảnh):** Author sửa code theo phạm vi; Verifier độc lập chạy gate, bảo mật và **bắt buộc chạy `scripts/tooling/ui-smoke.ps1`** (xuất ảnh chụp thật Light/Dark). Nếu có lỗi, Verifier trả về Author tự sửa vòng kín.
  - **Tầng 2 (Evidence Pack cho owner non-tech tại `.dev/runs/<timestamp>/`):** lưu log tóm tắt, ảnh chụp PNG màn hình thật và sơ đồ Mermaid kiến trúc/luồng dữ liệu (gitignored ở `.dev/`) để owner duyệt nhanh trong dưới 2 phút.
- **Skill tạm bỏ qua (cập nhật lại nếu tech stack đổi sang web):** `spec-driven-development`, `frontend-ui-engineering`, `accessibility-engineering`, `browser-testing-with-devtools`, `web-performance-auditor`, `accessibility-auditor`.

### Khảo sát và sửa mã nguồn (Graphify & Serena — cưỡng chế bằng hook)

- **Worker/Implementer thi công Codex:** Gọi `spawn_agent` với `agent_type="worker"`, `model="gpt-6.2-sol"`, `reasoning_effort="medium"` và `fork_turns="none"`. Gửi đủ phạm vi, tệp và ngữ cảnh trong brief. Hook từ chối model/effort kế thừa và persona Author có cấu hình cố định. Các vai trò EGM, agent-skills, Verifier và Reviewer tiếp tục theo quy tắc riêng.

- **Tự chống stale 0-token cho Graphify (không cần bật `watchdog` tay):** Trước mọi lệnh gọi `graphify`, `pre-tool-guard.ps1` tự kiểm dấu băm mã nguồn AST (`Get-PrintWorkCodeAstFingerprint`) và `HEAD` qua `graphify-out/.printwork-ast-stamp.json`; nếu lệch thì tự chạy ngầm `graphify update . --force` (thuần AST cục bộ, 0 token LLM) và đồng bộ `built_at_commit` để MCP `graphify` tự nạp bản mới ngay lập tức. Chỉ chạy **Graphify semantic extraction** (tài liệu `.md`, tốn token) khi owner yêu cầu rõ.
- **Cưỡng chế khảo sát trước khi sửa `.rs` / `.cs`:** `pre-tool-guard.ps1` chặn sửa trực tiếp tệp `.rs`/`.cs` sản phẩm hoặc test nếu phiên chưa tra cứu qua **Graphify** (kiến trúc/blast radius) và **Serena** (symbol/tham chiếu hoặc sửa trực tiếp bằng tool symbol của Serena); chỉ dùng công cụ đọc/tìm thường cho literal, `.md`/`.resx`/`.sql`/`.xaml`/cấu hình hoặc tệp đã khoanh vùng.
- **Fallback tự động (Cloud / CI / lỗi MCP / `/swarm`):** Hook tự miễn kiểm tra tương ứng khi chạy trên CI/Cloud không có `graphify-out/` hoặc `.serena/project.yml`, hoặc khi transcript ghi nhận lỗi khởi tạo LSP/MCP (`not allowed in this context`); CLI `graphify query` được công nhận hợp lệ; và Swarm Worker tự kế thừa khảo sát Graphify/Serena + checkpoint Mức 1 đang `working` của Coordinator cha (trong khi Coordinator vẫn chịu trách nhiệm chạy `verify.ps1` + review cuối cùng).
- **Ranh giới SSoT:** Chỉ lưu `.serena/project.yml` và `.graphifyignore` trên GitHub; giữ nguyên `.gitignore` cho `graphify-out/` và `.serena/*` cục bộ; không dùng Graphify Cloud.

## 6. Đánh số phiên bản (SemVer), CI/CD và Gate

- **SemVer `vX.Y.Z`:** `MAJOR` cho thay đổi phá tương thích (bắt buộc nâng `min_supported_version`); `MINOR` cho tính năng mới tương thích ngược; `PATCH` cho sửa lỗi/vá bảo mật; `vX.Y.Z-rc.N` cho bản thử nghiệm (không đẩy lên kênh xưởng). Giữ 1 nguồn phiên bản duy nhất (`VERSION` ở gốc repo) đồng bộ Git tag, server image (`printwork-server:X.Y.Z`, cấm `:latest`/`:test` ở production), bộ cài client và `GET /api/version`.
- **CI/CD (Trunk-Based + CI Linux & Release theo Tag):**
  - **CI trên mọi push lên `main` và Pull Request ([ci.yml](.github/workflows/ci.yml)):** Chạy `verify.ps1 -Scope Repo`, quét bí mật `gitleaks`, kiểm cú pháp `actionlint`, kích hoạt theo vùng thay đổi các job Linux (`server-linux` chạy `verify.ps1 -Scope Server` và `docker-smoke` test `/api/health`), gộp vào check **`CI Gate`**. Client WPF Windows (`.NET Framework 4.8`) được kiểm chứng đầy đủ bằng `verify.ps1` + `ui-smoke.ps1` cục bộ trước khi push `main` và biên dịch/ký ở release tag để CI hằng ngày gọn nhẹ, không tốn thời gian/quota runner Windows.
  - **CD/Release khi gắn tag `vX.Y.Z` ([release.yml](.github/workflows/release.yml)):** Cấm bỏ qua ngầm; smoke test container `/api/health`; build Docker server và gói **Portable Windows x64 (`PrintWork-Portable-X.Y.Z-x64.zip`)**; **tách riêng bước ký `RSA-SHA256` cô lập** (`PRINTWORK_SIGNING_PRIVATE_KEY` chỉ nạp vào step ký, không lọt vào bước build/test/đóng gói) kèm tự đối chiếu chữ ký với khóa công khai ghim trong `TrustedUpdateKeys.cs`; xuất GitHub Release kèm checklist tiếng Việt triển khai lên `DS923+`.
  - **Chốt chặn cục bộ (đồng bộ trên `.agents/hooks.json`, `.codex/hooks.json`, `.claude/settings.json`):** Mọi máy làm việc bật `.githooks/pre-push` (`git config core.hooksPath .githooks`) chạy `verify.ps1 -Scope Repo` trước khi push, kết hợp `.agents/hooks/pre-tool-guard.ps1` (chặn thao tác Git/secret nguy hiểm, chặn `gemini-4-carbon-*`, bắt buộc `/ponytail-review` cho mọi subagent/swarm worker review/verifier/audit/security, tự rebuild AST Graphify 0-token trước query khi stale, chặn sửa `.rs`/`.cs` khi chưa qua Graphify+Serena, chặn sửa vùng nhạy cảm/Mức 1 khi thiếu checkpoint `working` hợp lệ, và chặn `git commit`/`push` khi thiếu `verify-stamp.json` khớp SHA-256) cùng `.agents/hooks/stop-quality-gate.ps1` (bắt buộc nạp `/ponytail ultra` cho mọi phiên sửa mã, chặn emoji/raw log dài trong câu trả lời chat, chặn báo xong khi thiếu `verify-stamp.json`, thiếu audit UI/PNG đối chiếu 1:1 mockup, thiếu review độc lập hoặc thiếu Graphify+Serena); `verify.ps1` chạy kèm **Mockup Parity Gate 3 tầng** (`test-mockup-parity.ps1` + `ui-smoke.ps1` + interactive WPF audit + đọc PNG) và tự kiểm chứng toàn bộ bằng fixture.
- **Gate cục bộ bắt buộc trước khi báo xong hoặc commit:**
  ```powershell
  pwsh -File scripts/tooling/verify.ps1
  ```
  Đạt khi `exit 0`. Không sửa test để né lỗi; khi đổi hợp đồng phải cập nhật đồng bộ living specs (`docs/domain.md`, `docs/designs/*`). Trước thao tác phá hủy phải commit, tag và push trước.

## 7. Ngôn ngữ và phong cách mặc định

- **Trên GitHub:** Toàn bộ code (kể cả comment, identifier, tên test, log, `.xaml`) và commit message (**Conventional Commits**) bằng **tiếng Anh**; chuỗi hiển thị giao diện tiếng Việt tách riêng vào file resource (`.resx`); toàn bộ file `.md` bằng **tiếng Việt**, không emoji (chỉ cần Chú giải thuật ngữ ở các file spec/domain dài).
- **Phong cách mặc định:** Luôn bật **`ponytail` mức `ultra`** khi làm code và **`i-have-adhd`** khi giao tiếp với owner (đưa trạng thái/next action lên đầu, tối đa 5 bước kèm điều kiện đạt, kết thúc bằng 1 hành động dưới 2 phút; không áp dụng vào code, commit, tài liệu kỹ thuật hoặc prompt subagent). Ở mọi CTA kết thúc câu trả lời, chỉ nhắc owner chuyển **Orchestrator Model & effort** phù hợp khi agent không tự đổi được (ngoài `/swarm`); nếu đang trong `/swarm` và tự đổi Orchestrator Model thì thông báo rõ trong chat (`Low`: điều phối swarm thuần, chạy gate, commit/push; `Medium`: khảo sát Graphify/Serena, viết brief, soi ảnh PNG; `High`: thiết kế EGM, chốt hợp đồng, gỡ bug đa tầng; **không dùng Gemini 4 Carbon** trong dự án). Giữ sẵn **`caveman*`** khi owner gọi.
