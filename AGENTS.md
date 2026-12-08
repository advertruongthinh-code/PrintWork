# Quy tắc làm việc cho AI Agent — PrintWork

Áp dụng cho Claude Code, Codex, Gemini/Antigravity. Đọc thêm khi cần: [README.md](README.md) (chạy dự án, cài đặt máy dev), [docs/domain.md](docs/domain.md) (nghiệp vụ), [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md) (thiết kế đã duyệt).

**Ưu tiên khi mâu thuẫn:** lệnh trực tiếp của owner > file này > `domain.md` và living specs > suy luận của agent (phải nói là suy luận).

Ký hiệu nơi cưỡng chế: **[G]** `.agents/hooks/pre-tool-guard.ps1`, **[S]** `.agents/hooks/stop-quality-gate.ps1`, **[H]** `scripts/tooling/handoff-hook.ps1`, **[V]** `scripts/tooling/verify.ps1`, **[P]** `.githooks/pre-push`. Không có ký hiệu là rule agent tự giữ. Thêm hoặc đổi hook thì sửa rule ở đây và thêm đầu lời chặn vào [docs/hooks.md](docs/hooks.md) trong cùng commit **[V]**; tra nguyên văn lời chặn ở đó.

## 1. Sản phẩm

- Quản lý lệnh sản xuất in: điều phối tệp, đồng bộ xưởng thời gian thực, báo cáo tháng. Vai trò theo SID trong `role-mapping.json`: Quản lý sản xuất, Điều phối viên, Nhân viên in.
- **Server:** Rust `axum` + SQLite WAL, Docker trên NAS DS923+ (DSM 7.3), AD/Kerberos `ADVER-TT.LOCAL`, LDAP GSSAPI cổng 389, không simple bind. Xưởng dùng NAS DS918+ ở LAN khác, nhận `SanXuat` một chiều từ DS923+.
- **Client (Desktop v2):** Lõi **C# `.NET Framework 4.8`** (`PrintWork.Core`, mở tệp SMB 1 chạm, `LocalSmbProbe`, dò 3 tuyến ưu tiên LAN `300ms`) kèm tầng giao diện chuyển từ WPF sang **Embedded Web UI** (HTML/CSS/JS phục vụ trên `127.0.0.1`: **WebView2** trên Windows 10/11, cửa sổ app trình duyệt `--app=` tương thích Chrome 109 trên Windows 7 x64, QA tương tác qua `--qa` + Chrome DevTools); Portable hoàn toàn trên Windows 11, 10, 7 x64, TLS 1.2, cấu hình và log ở `%LOCALAPPDATA%\PrintWork`; máy trạm không cài Tailscale; tự cập nhật gói `.zip` có SHA-256 và chữ ký RSA, bắt buộc cập nhật bằng HTTP 426. Tầng WPF cũ trên `main` được thay thế dần theo từng lát cắt đã duyệt mockup và thiết kế EGM.
- **Deployer v2:** **`.NET 8 + WebView2`**, dùng chung hệ giao diện HTML/CSS và bộ icon **Lucide** với Client v2.
- Cấm `unwrap()`/`expect()` trong mã production Rust, client bật `Nullable` và coi cảnh báo là lỗi **[V]**; dùng newtype cho đơn vị đo và quyền.

## 2. Cấm và phải hỏi

**Cấm tuyệt đối:**

- Đọc, in hoặc gửi ra ngoài `.env` (trừ `.env.example`) và `*.keytab` **[G]**; commit `.env`, `*.keytab`, `*.pem`, `*.key` **[V]**.
- Đọc, in, commit hoặc gửi ra ngoài credential, token, khóa API, database hoặc dữ liệu khách hàng thật.
- Force-push, `git reset --hard`, `git push --no-verify`, đổi `core.hooksPath` **[G]**.
- Push khi `verify.ps1` chưa đạt **[G] [P]**.
- Viết mã ứng dụng trước khi owner duyệt design.
- Emoji, kể cả ký hiệu dấu tích và ngôi sao **[S] [V]**.
- Gọi CLI của agent khác (`codex exec`, `claude -p`, `gemini`) **[G]**. Riêng Claude: nêu đúng lệnh trong chat, hỏi owner, chỉ chạy khi tin gần nhất là của owner và có dòng riêng `duyệt gọi CLI`.
- Dùng model `astra` trên Codex hoặc Gemini 4 Carbon, cho cả phiên điều phối lẫn subagent **[G]** (subagent).

**Phải hỏi owner:** xóa thư mục lớn hoặc dữ liệu chưa backup; sửa ngoài repo; cài package, đổi phiên bản tool hoặc model; đổi phạm vi hay quy tắc; dịch vụ tốn tiền.

**Tự làm:** đọc, sửa, build, test trong repo. Mỗi phiên một worktree riêng (Claude: `EnterWorktree`; Codex, Gemini: `git worktree add .claude/worktrees/<tên> -b <nhánh>` rồi `git worktree lock --reason "<agent> session <tên> (pid <pid>)"`, kể cả worktree `--detach`; pid là của tiến trình agent CLI, không phải shell chạy lệnh). Push nhánh, mở PR; trước khi merge gộp `origin/main` mới nhất và chạy lại verify theo mức, cần CI đạt (Vừa, Nặng thêm review độc lập theo §6); agent tự merge, không bật auto-merge. Worktree chỉ đọc, QA hoặc chụp ảnh dùng `--detach`, không tạo nhánh. Trong worktree, `handoff.ps1 Save` chỉ thấy checkpoint của worktree đó, guard Graphify tự miễn vì thiếu `graphify-out/` (vẫn tra Graphify). Audit WPF tốn CPU: báo các phiên khác trước khi chạy verify đầy đủ.

**Tự dọn worktree (Claude, Codex, Gemini):** không có gì dọn tự động; agent tạo worktree phải tự dọn mọi worktree mình tạo, kể cả detached và nằm ngoài repo (không cần hỏi owner), ngay khi PR của nó merge hoặc đóng, hoặc khi việc chỉ đọc, QA, chụp ảnh xong. Thứ tự: đưa bằng chứng lên issue hoặc chép vào `.dev/` của checkout chính; worktree còn thay đổi thì `git add -A` rồi `git diff --cached --binary` ra tệp `.patch` ở đó, chỉ sau đó mới dùng `--force`; `git worktree unlock`, `git worktree remove <đường dẫn>` (Claude dùng `ExitWorktree` nếu tự tạo); `git worktree prune`. Nhánh: PR đã merge thì `git branch -D <nhánh>` và `git push origin --delete <nhánh>`; PR đóng không merge thì giữ nhánh remote làm bản lưu, trừ khi đã có PR khác merge thay. Không gỡ worktree của phiên khác (khóa `locked` có pid còn sống). Đầu phiên, gặp worktree hoặc nhánh của mình đã xong mà còn sót thì dọn luôn.

## 3. Trước khi sửa

- **Cửa tiếp nhận** ([agent-intake-tiers.md](docs/designs/agent-intake-tiers.md)): (1) hỏi owner ít nhất 1 câu kiểu `interview-me`, bỏ qua khi lệnh có `làm luôn` hoặc `không phỏng vấn`; (2) khảo sát vùng ảnh hưởng (Graphify cho mã, tìm mọi chỗ xuất hiện cho chữ); (3) báo một dòng `Mức: <Nhẹ|Vừa|Nặng> | Hiểu là: ... | Vùng ảnh hưởng: ...`. Bước 1 và 3 máy không kiểm.
- Mức theo hậu quả; máy chấm sàn theo tệp thật của cả nhánh, agent chỉ được nâng (nâng khi đổi điều người dùng ở xưởng thấy hoặc làm) **[G]**:
  - **Nhẹ** (`*.md` ngoài `docs/designs/`, `docs/domain.md`, thư mục cấu hình agent; mẫu issue): `verify.ps1 -Scope Repo`, PR, CI; không cần issue, review, checkpoint.
  - **Vừa** (hook, tooling, test, mã ngoài vùng nhạy cảm, `docs/designs/*`, `docs/domain.md`): issue, verify theo khu vực bị chạm, review độc lập theo §6, PR, CI.
  - **Nặng** (vùng nhạy cảm: auth, schema/migration, giao lệnh/SSE/route, update/installer, Deployer, deploy/backup/release; `VERSION`, tệp Cargo, tệp nối hook, `.githooks/`; đổi hợp đồng API/WS hoặc hành vi ở xưởng): lập plan có rủi ro và hoàn tác, chờ duyệt, `handoff.ps1 Save` trạng thái `working` với `paths` liệt kê tệp đích, `task_source`, `design_spec` đã duyệt trong SITEMAP, `approval`, rồi mới sửa **[G] [H]**; verify đầy đủ.
- Sửa `.rs`/`.cs`: tra **Graphify** (kiến trúc, ảnh hưởng) và **Serena** (symbol) trước **[G] [S]**. Chưa tra thì không grep rộng, không đọc nguyên tệp mã lớn, không đọc từ 3 tệp mã; `replace_in_files` phải chỉ tệp cụ thể hoặc `dry_run` **[G]**. Công cụ `Grep` khi chưa tra phải đặt `path` vào thư mục không chứa mã (bỏ trống hoặc gốc repo bị coi là tìm trong mã) **[G]**.
- Graphify bị chặn vì đồ thị cũ hoặc đang khóa: đợi rồi gọi lại; guard tự làm mới **[G]**. Chỉ chạy semantic extraction khi owner yêu cầu. Không dùng Graphify Cloud.
- Hook tự miễn khảo sát trên CI/Cloud không có `graphify-out/` hoặc `.serena/project.yml`, hoặc khi MCP/LSP lỗi khởi tạo; CLI `graphify query` được công nhận **[G] [S]**.

## 4. Thiết kế và thi công

- Tính năng mới, đổi nghiệp vụ, vùng nhạy cảm: EGM (`egm-brainstorm`, `egm-draft`, `egm-review`). Phần lớn skill EGM không tự chạy: dừng trước khi code và nhắc owner gọi. Hỏi theo kiểu `interview-me`, ưu tiên hơn câu hỏi mở của `egm-brainstorm`; tóm tắt phản biện Goldfish thành rủi ro nghiệp vụ để owner duyệt. Chỉ bản đã duyệt vào `docs/designs/` kèm dòng trong SITEMAP. Không dùng `spec-driven-development`.
- Thi công: bộ `agent-skills` và `ponytail` mức `ultra`; sửa mã, test, tooling hoặc CI thì đọc `ponytail/SKILL.md` **[S]**.
- Chọn skill theo [docs/skill-routing.md](docs/skill-routing.md). Nạp skill nào (công cụ `Skill` hoặc đọc `SKILL.md`) viết ngay `Skill: <tên>`; câu trả lời cuối của phiên chính và của subagent liệt kê đủ **[S]**.
- **Gom việc nhỏ:** việc Nhẹ hoặc Vừa owner không bảo làm ngay thì ghi một ô vào issue "Đợt việc nhỏ <số>" (`level:0`); đủ 5 thì nhắc owner mở đợt, `egm-lite` một lần mỗi đợt. Việc owner ra lệnh trực tiếp thì làm ngay sau câu hỏi tiếp nhận. Không gom việc Nặng, vùng nhạy cảm, lỗi chặn vận hành, lỗi bảo mật.
- Trong đợt gom, mức tính theo từng việc (mỗi việc một commit trừ khi phải sửa chung).
- Nghiệm thu: review code, bảo mật, test, và `egm-drift-report` đối chiếu living specs.
- Phần Web UI (Client v2 & Deployer v2): dùng `frontend-ui-engineering`, `accessibility-engineering`, `browser-testing-with-devtools`, `accessibility-auditor` và `web-performance-auditor` cho giao diện HTML/CSS/JS và kiểm thử Chrome DevTools.

## 5. Sinh subagent

- Ghi đúng model và effort theo bậc trong [model-routing.json](scripts/tooling/model-routing.json); lời chặn ghi sẵn giá trị đúng **[G]**. Chỉ nâng bậc bằng dòng `PrintWork-Route: T2|T3 <lý do>` (bắt buộc khi chạm vùng nhạy cảm, việc Nặng, hoặc một lỗi còn sau 2 lần sửa). Chi tiết: [agent-model-routing.md](docs/designs/agent-model-routing.md).
- Claude: lên Fable phải được owner duyệt từng lần (tin gần nhất là của owner và có dòng riêng `duyệt Fable`; mỗi dòng duyệt dùng một lần); không dùng `fork` để review hoặc bảo mật **[G]**.
- Codex: mọi lần sinh có `fork_turns="none"`; thi công bằng `agent_type="worker"`; review phải khai `agent_type` **[G]**.
- Brief cho review, verify, audit, bảo mật phải yêu cầu `/ponytail-review` **[G]**.
- `/swarm`: Author và Verifier tách ngữ cảnh; Verifier chạy gate và `ui-smoke.ps1`; Coordinator vẫn chịu `verify.ps1` và review cuối. Worker kế thừa khảo sát và checkpoint của Coordinator.
- `/swarm` lưu bằng chứng ở `.dev/runs/<timestamp>/`: log tóm tắt, ảnh PNG thật, sơ đồ Mermaid để owner duyệt dưới 2 phút. Tự đổi model điều phối thì báo trong chat.

## 6. Xong việc

- Chạy `pwsh -File scripts/tooling/verify.ps1`, đạt `exit 0`. Commit và push cần dấu verify khớp nội dung, phạm vi theo mức của cả nhánh: Nhẹ cần Repo; Vừa thêm Server khi chạm `server/`, `crates/` và thêm Client cùng UI smoke trên Windows khi chạm `client/`; Nặng hoặc không xác định được cần đầy đủ **[G] [S]**. Không sửa test để né lỗi.
- Việc Vừa và Nặng: agent tự gọi review độc lập sau lần sửa cuối (`code-reviewer`, `test-engineer`, `security-auditor`; hết quota thì skill review); vùng auth, update, deploy-backup gọi thêm `security-auditor`. Đây là rule agent tự giữ, hook không chặn. Sửa rule, hook, tệp nối hook không cần review. Reviewer kết bằng `PrintWork-Review: pass` hoặc `findings`.
- Sửa UI Desktop hoặc Deployer: đọc `SKILL.md` của `impeccable` bằng công cụ đọc tệp, có dấu UI smoke mới, mở xem ảnh PNG mới sau lần sửa cuối và đối chiếu 1:1 với mockup **[S]** (với lát Web UI, kiểm thêm luồng tương tác qua `--qa` + Chrome DevTools).
- Tooling (`.agents/`, `.codex/`, `.claude/`, `scripts/tooling/`) và mã sản phẩm (`client/`, `server/`, `crates/`) commit riêng; chạy `git add` rồi `git commit` thành hai lệnh **[G]**.
- `verify.ps1` còn kiểm **[V]**: ba tệp cấu hình hook cùng gọi đủ script; `installer/*.ps1` chạy được trên PowerShell 2.0; SQL migration và `pre-push` dùng LF; không đưa lên repo `docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/`.
- Đổi hợp đồng thì cập nhật `domain.md`, `docs/designs/*` cùng lúc. Thay đổi UI hoặc luồng nghiệp vụ kèm bằng chứng chạy thật (test, ảnh).
- Trước thao tác phá hủy: commit, tag, push.

## 7. Issue, backlog, bàn giao

- GitHub là nơi theo dõi: Plan, Slice (Sub-issue), bug, QA, ADR trên Project `#1` `PrintWork Roadmap`; agent tạo, gắn nhãn, đặt `Stage` và `Agent`. Nháp ở `.dev/` (gitignore), không đẩy lên GitHub.
- Issue theo mẫu `.github/ISSUE_TEMPLATE/`: mục `Tiến độ` (Đã rõ yêu cầu, Đã làm xong, Đã kiểm và review, Đã lên main, Owner nghiệm thu) và `Việc kỹ thuật`; Slice `level:1` thêm `Tệp sẽ sửa`, `Rủi ro`, `Cách hoàn tác`, `Cách kiểm`. `gh issue create` dùng `--body-file` viết ở lệnh trước, đường dẫn viết thẳng **[G] [V]**.
- Tick bằng `scripts/tooling/issue-check.ps1` khi có bằng chứng. Ô `Owner nghiệm thu` chỉ dành cho sản phẩm giao xưởng (Plan, bản phát hành): owner nghiệm thu một lần trên bản cuối, tick kèm comment trích lời và ngày. Issue tooling, hook, ADR, QA nội bộ và Slice con của Plan: agent tự đóng khi đã lên main, có review độc lập và CI đạt, comment `Owner nghiệm thu: gộp vào <Plan hoặc không áp dụng>`.
- Issue và PR có nhãn tiếng Anh. Commit ghi `Refs #<n>` hoặc `Closes #<n>`. Chỉ gắn `status:needs-owner` khi việc chỉ owner làm được (máy thật hoặc NAS agent không vào được, mật khẩu, tiền, đăng nhập, mục "Phải hỏi owner") hoặc nghiệm thu Plan; mọi việc khác agent tự làm, tự kiểm.
- Finding chưa sửa ngay: mở issue `type:bug` hoặc `type:qa`, QA đặt `Stage = QA & Review`, bằng chứng giữ ở `.dev/runs/`; báo cáo còn lỗi phải kèm số issue **[S]**.
- Đầu phiên hook in bản tổng quan (`handoff.ps1 Overview`: checkpoint mới nhất, phiên khác, việc đang làm, chờ owner, tiếp theo) **[H]**; không viết `STATE.md` tay.
- Nhận việc: `handoff.ps1 Digest`, `gh issue list --label status:doing`, `git diff --stat`, rồi `handoff.ps1 Resume`. Dừng khi việc Nặng đang dở phải `Save` **[H]**. `handoff.ps1 Save` chặn hai task `working` trùng tệp hay vùng nhạy cảm.
- Ghi nhận phiên là thụ động; không thêm `PreInvocation` hay timer ngắt ngang. Xoay ca qua Git, handoff và issue.

## 8. Trả lời owner

- Owner không chuyên kỹ thuật: dùng lời vận hành xưởng và văn phòng; theo `i-have-adhd` (trạng thái trước, tối đa 5 bước, một hành động kế tiếp); `caveman` khi owner gọi.
- Định dạng `i-have-adhd` không áp vào mã, commit, tài liệu kỹ thuật và brief cho subagent.
- Mọi câu trả lời cuối tối đa 3200 ký tự, không khối log quá 45 dòng (trừ khi owner xin xem log), không mở đầu rào đón **[S]**.
- Owner chỉ duyệt sản phẩm cuối. Tự động tối đa: có phương án `(Recommended)` an toàn, dễ hoàn tác thì làm luôn và báo, không hỏi từng bước (câu hỏi tiếp nhận ở §3 không tính), không giao owner việc lắt nhắt agent làm được. Gom việc cần owner thành một danh sách ngắn khi nghiệm thu.
- Khi buộc phải hỏi: từng câu một, nêu giả thuyết và phần trăm tin cậy, có phương án và một đề xuất `(Recommended)` kèm lý do.
- Nhắc owner đổi model hoặc effort khi agent không tự đổi được: `Low` điều phối và chạy gate; `Medium` khảo sát và viết brief; `High` thiết kế, chốt hợp đồng, gỡ lỗi nhiều tầng.

## 9. Ngôn ngữ, phiên bản, CI

- Mã, comment, tên test, log, commit (Conventional Commits) bằng tiếng Anh; chuỗi UI tiếng Việt ở `.resx` **[V]**. Tệp `.md` bằng tiếng Việt.
- SemVer, một nguồn ở `VERSION` **[V]**; `MAJOR` phải nâng `min_supported_version`; `-rc.N` không lên kênh xưởng; image production không dùng `:latest`.
- CI và release: đọc [ci.yml](.github/workflows/ci.yml), [release.yml](.github/workflows/release.yml). Client Windows chỉ được kiểm đầy đủ tại máy (`verify.ps1`). Khóa ký release chỉ nạp ở bước ký.
- Mỗi lỗi lặp lại phải thành check máy. Đổi rule cần owner duyệt và issue `type:adr`.
