# Quy tắc làm việc cho AI Agent — PrintWork

Áp dụng cho Claude Code, Codex, Antigravity. Đọc thêm khi cần: [README.md](README.md), [docs/domain.md](docs/domain.md) (nghiệp vụ), [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md) (thiết kế đã duyệt), [docs/hooks.md](docs/hooks.md) (lời chặn hook).

**Ưu tiên khi mâu thuẫn:** lệnh trực tiếp của owner > file này > `domain.md` và living specs > suy luận của agent (phải nói rõ là suy luận).

Ký hiệu nơi cưỡng chế: **[G]** `scripts/tooling/pre-tool-guard.mjs`, **[H]** `scripts/tooling/handoff-hook.ps1`, **[V]** `scripts/tooling/verify.ps1`, **[P]** `.githooks/pre-push`. Thêm hoặc đổi hook phải cập nhật [docs/hooks.md](docs/hooks.md) trong cùng commit **[V]**.

## 1. Sản phẩm và hạ tầng

- Quản lý lệnh sản xuất in: điều phối tệp, đồng bộ xưởng thời gian thực, báo cáo tháng. Vai trò theo SID trong `role-mapping.json`: Quản lý sản xuất, Điều phối viên, Nhân viên in.
- **Server:** Rust `axum` + SQLite WAL, Docker trên NAS DS923+ (DSM 7.3), AD/Kerberos `ADVER-TT.LOCAL`, LDAP GSSAPI cổng 389 (không simple bind). Xưởng dùng NAS DS918+ ở LAN khác, nhận `SanXuat` một chiều từ DS923+.
- **Client (Desktop v2):** Lõi C# `.NET 4.8` (`PrintWork.Core`: phiên, SMB 1 chạm, `LocalSmbProbe`, Excel, cập nhật, khay, dò 3 tuyến LAN `300ms`/văn phòng 2 tuyến) + **Embedded Web UI** `127.0.0.1` (WebView2 Win10/11, Chrome 109 `--app=` Win7 x64, `--qa`; giữ WPF tới 3b). Điều phối viên CRUD Danh mục; `role-mapping` chỉ Quản lý qua `office_lan`. Portable Win11/10/7 x64, TLS 1.2, `%LOCALAPPDATA%\PrintWork`, không Tailscale, cập nhật `.zip` SHA-256+RSA/HTTP 426.
- **Deployer v2:** `.NET 8 + WebView2`, dùng chung hệ HTML/CSS và icon Lucide với Client v2.
- **Kỷ luật mã nguồn:** Cấm `unwrap()`/`expect()` trong mã production Rust; Client bật `Nullable` và coi cảnh báo là lỗi **[V]**; dùng newtype cho đơn vị đo và quyền. Mã, comment, tên test, log, commit (Conventional Commits) bằng tiếng Anh; chuỗi UI tiếng Việt ở `.resx` **[V]**; tài liệu `.md` bằng tiếng Việt. SemVer một nguồn ở `VERSION` **[V]**.

## 2. Cấm tuyệt đối và phải hỏi owner

**Cấm tuyệt đối:**

- Đọc, in, commit hoặc gửi ra ngoài `.env` (trừ `.env.example`), `*.keytab`, `*.pem`, `*.key`, credential, token, khóa API, database hoặc dữ liệu khách hàng thật **[G] [V]**.
- Force-push, `git reset --hard`, `git push --no-verify`, đổi `core.hooksPath` **[G]**; push khi phạm vi `Repo` của `verify.ps1` chưa đạt **[P]**; bỏ dạng nháp của PR khi CI hoặc review độc lập bắt buộc chưa xong (rule tự giữ).
- Viết mã ứng dụng trước khi owner duyệt design.
- Emoji, kể cả ký hiệu dấu tích và ngôi sao **[V]**.
- Tự ý gọi CLI agent khác (`codex exec`, `claude -p`, `gemini`) **[G]**: mặc định bị chặn trên cả 3 nền tảng; chỉ được gọi sau khi owner gõ dòng riêng `duyệt gọi CLI` trong hội thoại hiện tại (có hiệu lực suốt hội thoại cho tới khi owner gõ `dừng gọi CLI` / `tắt gọi CLI` / `hủy gọi CLI` / `không duyệt gọi CLI`, hoặc kết thúc hội thoại).
- Tự ý vào `root`/`sudo` qua SSH (`root@`, `*-root`, `sudo`) hoặc cài/gỡ/nâng cấp gói hệ thống (`synopkg`, `apt`, `winget`, `choco`) **[G]**: mặc định bị chặn trên cả 3 nền tảng; chỉ được chạy sau khi owner gõ dòng riêng `duyệt SSH root` trong hội thoại hiện tại (có hiệu lực suốt hội thoại cho tới khi owner gõ `dừng SSH root` / `tắt SSH root` / `hủy SSH root` / `không duyệt SSH root`, hoặc kết thúc hội thoại). Lệnh SSH thường không có `sudo` (đọc trạng thái/chép tệp qua alias SSH key như `ds918-local`, `ds923-local`) được phép chạy khi phục vụ tác vụ đã duyệt.
- Dùng watcher polling GitHub CLI (`gh run watch`, `gh pr checks --watch` / `-w`) **[G]**: bắt buộc dùng cơ chế Observer của GitHub CLI (`gh event listen --resource <PR_URL> --event com.github.pull_request.check_suite.status.changed.v1,com.github.pull_request.state.changed.v1 --timeout 30m`) kèm đọc trạng thái 1 lần (`gh pr checks` / `gh run view`).
- Tự gắn nhãn `hold` cho PR/issue **[G]**: chỉ được gắn sau khi owner gõ dòng riêng `duyệt gắn hold` trong tin mới nhất; mỗi lần duyệt cho một lệnh (ADR #150). Không tự gỡ `hold`.
- Tự routing sang `fable`, `carbon` (Gemini 4 Carbon), hoặc `astra` cho cả điều phối lẫn subagent **[G]** (không có câu duyệt mở khóa, HK21).
- Sửa tệp mã khi chưa nạp `ponytail` mức `ultra` **[G]**: trước lần sửa mã đầu tiên của phiên (và sau mỗi lần nén ngữ cảnh), agent và từng subagent phải đọc `.agents/skills/ponytail/SKILL.md` rồi áp dụng mức `ultra`; owner tắt bằng dòng riêng `tắt ponytail`, bật lại bằng `bật ponytail`.

**Phải hỏi owner:** xóa thư mục lớn hoặc dữ liệu chưa backup; sửa ngoài repo; cài package, đổi phiên bản tool/model; đổi phạm vi hoặc quy tắc; dịch vụ tốn tiền.

## 3. Khảo sát mã

- Prompt giao subagent chép mục này ([số đo](scripts/tooling/README.md#tìm-mã)).
  - X dùng ở đâu: `node scripts/tooling/uses.mjs X [path]` (X là tên trần, không kèm lớp), đọc hết dòng CODE. Tên quá chung thì lọc bằng MCP `serena` `find_referencing_symbols`; C# phải truyền name path đầy đủ có `/` đầu và namespace, ví dụ `/PrintWork.Core.Services/ApiException`, kiểu generic gõ `Tên<T>`.
  - Đổi tên, đổi chữ ký, xóa: chạy `uses` trước khi sửa, chạy lại với tên cũ sau khi sửa, rồi build và test. Không kết luận "không ai dùng" từ `callers` hay Serena. Mã Rust dưới `cfg(target_os = "linux")` phải build trên Linux (CI).
  - Chưa biết tên: Graphify `pwsh -File scripts/tooling/graphify.ps1 <lệnh>` (hoặc MCP `graphify`), không thấy mã chưa vào `main`: `query` với một, hai từ khóa, không hỏi cả câu; `outline FILE` rồi đọc đúng dòng; `importers FILE`; `affected X`.
- Đọc và sửa Rust/C#: tool symbol của `serena` (`find_symbol`, `replace_symbol_body`); đọc thô chỉ cho chuỗi chính xác hoặc tệp nhỏ.
- Cập nhật skill và MCP dùng chung: chỉ khi owner yêu cầu, bằng `scripts/tooling/update-toolchain.ps1` theo [scripts/tooling/README.md](scripts/tooling/README.md). Không cài lại ở scope user. MCP, skill, subagent của ba app do `sync-agent-skills.ps1` sinh từ `toolchain.lock.json`, không sửa tay; verify báo lệch thì báo owner.
- Git hooks của Graphify trong `.githooks/` tự làm tươi đồ thị sau commit; sửa nhiều `.rs`/`.cs` chưa commit thì chạy `graphify update .`.

## 4. Điều phối công việc: Mức việc, Swarm, Model & Skill (Cưỡng chế mềm)

Nguồn: [intake](docs/designs/agent-intake-tiers.md). Điểm từng model, quota, lý do: [routing](docs/designs/agent-model-routing.md), chỉ đọc khi sửa routing.

- **Effort:** Opus 5.6 `high` mặc định, `xhigh` cho bảo mật, thiết kế, lỗi khó; `low` cho tìm kiếm và việc cơ học, cấm `max`. Sol `high` mặc định, `medium` cho tìm kiếm, trần `xhigh`, không dùng `low`. Neon `high`, `xhigh` cho bảo mật và thiết kế. Helium `xhigh` viết mã, `high` cho test, QA (gồm trình duyệt), tài liệu, `low` cho tìm kiếm.
- **Subagent Claude** (owner 2026-12-24): gộp 3-5 việc nhỏ cùng loại hoặc cùng vùng tệp vào một subagent, mỗi việc một lệnh kiểm. Sửa theo mẫu, chạy test có lệnh kiểm sẵn: Sonnet 5.6 `medium` (cấm cao hơn); người giao chạy lại lệnh kiểm, việc sai thì giao Opus `low`.
- **Swarm Gemini** (Orchestrator - Executor, gồm `/swarm`; owner 2026-12-22): Neon điều phối, Helium thi công. Neon lập plan, chia lát không chung tệp, viết brief (tệp, hàm, hành vi, lệnh kiểm), đọc diff và chạy lại lệnh kiểm từng lát rồi mới nhận. Helium làm đúng một lát, thiếu thông tin thì hỏi Neon. Neon tự làm, không giao Helium: việc mức Nặng (auth, role_mapping, migration, deploy, release, hợp đồng API), secret, guard, UI mới, và lát mà Helium đã sai hai lần.
- **Skill:** Các bộ dạng workflow (`pstack`, `egm`, `agent-skills`) dùng độc lập theo quy trình của từng bộ; skill lẻ giữa các bộ kết hợp linh hoạt. Chỉ hỏi làm rõ khi yêu cầu thật sự mơ hồ. Skill chỉ-owner-gọi (cờ `disable-model-invocation` của upstream và 15 skill trong `scripts/tooling/sync-agent-skills.ps1` **[V]**, gồm `interview-me`, `test-driven-development`, `code-review-and-quality`, `graphify`, `caveman`) không tự kích theo mô tả: agent chỉ đọc thẳng `SKILL.md` của chúng khi bảng `work_profiles` dưới đây giao đúng loại việc hoặc khi owner gọi tên.

```yaml
tiers:
  light:
    when: "*.md thường (ngoài docs/designs/, domain.md, thư mục cấu hình agent), .github/ISSUE_TEMPLATE/*"
    flow: "worktree -> verify -Scope Repo -> PR -> CI -> pr-auto-merge.yml merge (không cần issue, review, checkpoint, swarm)"
  medium:
    when: "mã sản phẩm ngoài vùng nhạy cảm, tooling, hook, test, docs/designs/*, docs/domain.md"
    flow: "issue -> bài kiểm đúng chỗ sửa (+ UI smoke khi chạm client) -> PR nháp -> CI chạy verify theo khu vực + review độc lập (tự giữ; bỏ qua khi sửa rule/hook) -> gh pr ready -> pr-auto-merge.yml merge"
    swarm: "chỉ mở /swarm nhỏ (author + verifier) khi có >=2 lát cắt độc lập"
  heavy:
    when: "auth, role_mapping.rs, ApiModels.cs, migrations/, deploy/, scripts/release/, VERSION, Cargo.*, tệp nối hook, .githooks/, đổi hợp đồng API/WS hoặc hành vi xưởng"
    flow: "plan có rủi ro & hoàn tác -> owner duyệt -> handoff.ps1 Save [G][H] -> bài kiểm đúng chỗ sửa -> PR nháp -> CI chạy verify đầy đủ + review độc lập + security-auditor -> gh pr ready"
    swarm: "khuyến nghị /swarm tách ngữ cảnh (author / verifier / security-auditor), lưu bằng chứng vào .dev/runs/<ts>/"
```

```yaml
# antigravity: "A > B" là A điều phối, B thi công
work_profiles:
  explore_ci:
    scope: "Repo, GitHub Actions, Graphify/Serena"
    tier: light | spawn: "inline hoặc 1 subagent đơn"
    model: { claude: "opus (low)", codex: "gpt-6.2-sol (medium)", antigravity: "gemini-helium-low" }
    skills: { standalone: [graphify, "pstack:how", "pstack:ketchup", caveman] }
  tooling_ci:
    scope: "scripts/tooling/, .githooks/, .github/workflows/, tệp nối hook"
    tier: "medium (nâng heavy nếu chạm tệp nối hook, .githooks/)" | spawn: "inline hoặc subagent"
    model: { claude: "opus (high)", codex: "gpt-6.2-sol (high)", antigravity: "gemini-4-neon-high" }
    skills: { standalone: [ci-cd-and-automation, security-and-hardening] }
  design_contract:
    scope: "docs/domain.md, docs/designs/, hợp đồng API/WS/SSE"
    tier: "medium (nâng heavy nếu đổi hợp đồng/hành vi xưởng)" | spawn: "inline hoặc subagent phản biện"
    model: { claude: "opus (xhigh)", codex: "gpt-6.2-sol (high)", antigravity: "gemini-4-neon-xhigh" }
    skills: { workflow: "egm | pstack:architect", standalone: [api-and-interface-design, "pstack:interrogate", "pstack:reframe"] }
  backend_rust:
    scope: "server/ (axum, SQLite WAL, FICLONE, sync DS923+/DS918+), crates/printwork-thumbs/"
    tier: medium | spawn: "subagent hoặc /swarm nhỏ (author + verifier)"
    model: { claude: "opus (high)", codex: "gpt-6.2-sol (high)", antigravity: "gemini-4-neon-high > gemini-helium-xhigh" }
    skills: { workflow: "agent-skills | pstack", standalone: [test-driven-development, debugging-and-error-recovery, "pstack:blast-radius"] }
  auth_security_migration:
    scope: "server/src/auth*, role-mapping.json, migrations/"
    tier: heavy | spawn: "/swarm (author + security-auditor + verifier)"
    model: { claude: "opus (xhigh)", codex: "gpt-6.2-sol (xhigh)", antigravity: "gemini-4-neon-xhigh" }
    skills: { workflow: "agent-skills | pstack", standalone: [security-and-hardening, doubt-driven-development, deprecation-and-migration, "pstack:blast-radius"] }
  client_core_win7:
    scope: "client/ PrintWork.Core (.NET 4.8), SMB 1 chạm, 3 tuyến LAN/Tunnel, TOFU TLS, installer/*.ps1 (PS 2.0)"
    tier: medium | spawn: "subagent hoặc /swarm nhỏ"
    model: { claude: "opus (high)", codex: "gpt-6.2-sol (high)", antigravity: "gemini-4-neon-high > gemini-helium-xhigh" }
    skills: { workflow: "agent-skills | pstack", standalone: [incremental-implementation, debugging-and-error-recovery, "pstack:figure-it-out"] }
  web_ui_client_deployer:
    scope: "Embedded Web UI Client v2 & Deployer v2 (WebView2, Chrome 109 Win7 --app=, HTML/CSS/Lucide, WCAG 2.2 AA, --qa)"
    tier: medium | spawn: "author + verifier (chụp UI smoke + đối chiếu PNG 1:1 mockup)"
    model: { claude: "opus (high)", codex: "gpt-6.2-sol (high)", antigravity: "gemini-4-neon-high > gemini-helium-xhigh" }
    skills: { primary: "impeccable (Operate: mockup HTML/CSS -> implement 1:1)", standalone: [frontend-ui-engineering, accessibility-engineering, browser-testing-with-devtools, "pstack:unslop (UX copy)"] }
  deployer_infra_release:
    scope: "Deployer .NET 8, Docker DS923+/DS918+, Cloudflare Tunnel, auto-update .zip SHA-256+RSA (HTTP 426), VERSION"
    tier: heavy | spawn: "/swarm (author + verifier + security-auditor)"
    model: { claude: "opus (high-xhigh)", codex: "gpt-6.2-sol (high-xhigh)", antigravity: "gemini-4-neon-high-xhigh" }
    skills: { workflow: "agent-skills | pstack", standalone: [shipping-and-launch, security-and-hardening, ci-cd-and-automation] }
  review_qa_audit:
    scope: "Diff PR, ảnh PNG UI smoke, test suite"
    tier: medium | spawn: "subagent độc lập tách ngữ cảnh với author"
    model: { claude: "opus (high QA / xhigh bảo mật)", codex: "gpt-6.2-sol (high-xhigh)", antigravity: "gemini-4-neon-high-xhigh" }
    skills: { standalone: [code-review-and-quality, ponytail-review, egm-drift-report, "pstack:show-me-your-work"] }
```

## 5. Vận hành, Xong việc và Giao tiếp với owner

- **Worktree & PR:** Mỗi phiên một worktree riêng (Claude: `EnterWorktree`; Codex/Antigravity: `git worktree add .claude/worktrees/<tên> -b <nhánh>` + `git worktree lock --reason "<agent> session <tên> (pid <pid>)"`; chỉ đọc/QA dùng `--detach`). PR có nhãn `hold` phải chờ gỡ nhãn, kể cả khi CI đã đạt. Không tự gỡ `hold`. Agent không merge PR, không bật auto-merge và không push thẳng lên `main` (HK3, rule tự giữ): chỉ owner và `pr-auto-merge.yml` merge. `pr-auto-merge.yml` tự merge theo sự kiện (không polling) khi nhánh đã chứa `main` và CI Gate xanh đúng SHA; PR lỗi thời mà CI đã xanh được workflow tự merge `main` vào nhánh (không rebase, không force-push; mỗi lượt một PR) rồi chạy lại CI bằng `workflow_dispatch`; PR lỗi thời có CI đỏ hoặc cập nhật thất bại chỉ nhận comment, agent hoặc owner tự merge `main` vào nhánh. PR merge/đóng thì tự dọn (`unlock` -> `remove` -> `prune`, xóa nhánh đã merge; xuất `.patch` ra `.dev/` nếu còn sửa chưa commit).
- **Issue & Bàn giao:** Theo dõi trên Project `#1` `PrintWork Roadmap`; nháp giữ ở `.dev/`. `gh issue create` dùng `--body-file` viết ở lệnh riêng theo `.github/ISSUE_TEMPLATE/` **[G] [V]**; tick bằng `scripts/tooling/issue-check.ps1`; commit và PR ghi `Refs #<n>`, không dùng `Closes`/`Fixes`/`Resolves`; thân PR (trừ mức Nhẹ) có `Card: #<n>` và một dòng `Done: <chữ của mục>` cho mỗi mục làm xong, `card-merge.ps1` tick các mục đó và đóng card khi hết mục sau merge (CI kiểm, chi tiết ở [docs/hooks.md](docs/hooks.md)). Mỗi card chỉ có một checklist `Tiến độ` gồm các đầu việc cụ thể của toàn card, không thêm mục việc kỹ thuật riêng hay ô nghiệm thu mặc định. **Vận hành card (rule tự giữ, chi tiết ở [docs/hooks.md](docs/hooks.md)):** tick từng mục ngay khi mục đó có bằng chứng, không dồn về cuối; mục làm khác kế hoạch thì sửa chữ mục và comment lý do rồi mới tick; không tick mục cần owner khi chưa có xác nhận của owner; nhận việc gắn `status:doing`, chờ owner gắn `status:needs-owner`; mỗi báo cáo cho owner kèm trạng thái card `#n: x/y mục`. Issue tooling/ADR/Slice con tự đóng kèm comment khi xong. Đầu phiên đọc `handoff.ps1 Overview` **[H]**, nhận việc chạy `Digest` + `Resume`, dừng khi việc Nặng đang dở phải `handoff.ps1 Save` **[H]**; không viết `docs/STATE.md`.
- **Phiên bản, Verify & CI:** `VERSION` tăng `MAJOR` phải nâng `min_supported_version`; `-rc.N` không lên xưởng; image production không dùng `:latest`. `verify.ps1` phạm vi khớp nhánh chạy trên GitHub CI, không chạy đủ trên máy của owner (owner 2026-12-27, ADR #234): máy chỉ biên dịch, chạy bài kiểm đúng chỗ sửa, UI smoke và phạm vi `Repo` lúc push; nhánh chạm server hoặc client thì commit cuối ghi dòng `Test chưa chạy: chạy đầy đủ trên GitHub CI` **[P]** và PR mở dạng nháp. `verify.ps1` phải đạt `exit 0` (kiểm đồng bộ hook, PS 2.0 cho `installer/*.ps1`, LF cho SQL/`pre-push`, cấm `docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/`); không sửa test để né lỗi. Job ngoài nightly (`ci.yml`, `pr-auto-merge.yml`, `issue-check.yml`) ưu tiên runner GitHub; khi hết phút Actions, `runner-fallback.yml` đặt biến repo `RUNNER_MODE=local` và chạy lại job trên runner local (job nặng ở PC Windows, job nhẹ ở nhãn chung `printwork-light` của PC và DS918+), nightly trả về `hosted` khi sang tháng. Nightly (`nightly.yml`) luôn chạy local qua `USE_SELF_HOSTED_NAS`/`USE_SELF_HOSTED_WINDOWS`.
- **UI & Commit:** Sửa UI Desktop hoặc Deployer phải có dấu UI smoke mới, mở xem ảnh PNG mới sau lần sửa cuối, đối chiếu 1:1 với mockup và đưa ảnh vào thân PR làm bằng chứng (Web UI kiểm thêm `--qa` + Chrome DevTools). Tách commit giữa tooling (`.agents/`, `.codex/`, `.claude/`, `scripts/tooling/`) và mã sản phẩm (`client/`, `server/`, `crates/`); chạy `git add` rồi `git commit` thành hai lệnh **[G]**.
- **Trước khi owner chốt** (phỏng vấn, EGM, plan, yêu cầu trực tiếp): nêu cam kết cũ trong spec sẽ đổi (chữ cũ, chữ mới) và test đang giữ nó. Chốt xong thì sửa spec, test, mã cùng PR; test mới phải đỏ trên mã cũ. Test không trái điều vừa duyệt mà đỏ thì tìm lỗi ở mã.
- **Hợp đồng & Quy tắc:** Đổi hợp đồng thì cập nhật `docs/domain.md`, `docs/designs/*` cùng lúc. Code thuộc frontmatter `source:` của spec đổi thì spec đổi theo, hoặc thân PR/commit có dòng `Spec: không đổi - <lý do>` (hết hiệu lực khi spec trễ từ 5 commit nguồn); không thêm test bị bỏ qua **[V]**. Trước thao tác phá hủy: commit, tag, push. Đổi rule cần owner duyệt và issue `type:adr`.
- **Trả lời owner:** ngôn ngữ vận hành xưởng/văn phòng, đi thẳng vào trạng thái và hành động kế tiếp, không đổ khối log >45 dòng (trừ khi owner xin), không emoji, báo lỗi QA tồn đọng phải kèm `#<issue>`. Chủ động làm luôn khi có phương án `(Recommended)` an toàn; khi buộc phải hỏi thì hỏi từng câu một kèm giả thuyết và đề xuất.
