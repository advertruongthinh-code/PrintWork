# Tooling

`scripts/tooling` chứa gate kiểm chứng của repository PrintWork ([verify.ps1](./verify.ps1)). Script chạy bằng PowerShell 7 và không chứa mã nguồn sản phẩm.

## Kiểm tra hiện có trong `verify.ps1`

1. Giữ kết thúc dòng `LF` cho mọi file `server/migrations/*.sql` (khi có thư mục migration).
2. Chặn file ngoài SSoT (`docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/`) và file nhạy cảm (`.env`, `*.keytab`, `*.pem`, `*.key`) trong repository.
3. Chặn ký tự emoji trong toàn bộ file text thuộc phạm vi theo dõi của Git (bao gồm file mới chưa `git add`).
4. Chặn ký tự tiếng Việt có dấu trong file mã nguồn (`.rs`, `.cs` trừ `*.Designer.cs`, `.xaml`, `.ps1`, `.sql`, ...), yêu cầu tách chuỗi hiển thị giao diện sang `.resx` và viết code/comment/log bằng tiếng Anh.
5. Kiểm tra chuẩn SemVer (`X.Y.Z` hoặc `X.Y.Z-rc.N`) cho file `VERSION` ở gốc repo (khi có).
6. Kiểm tra đồng bộ cấu hình hook của cả 3 hệ agent (`.agents/hooks.json`, `.codex/hooks.json`, `.claude/settings.json`) và test Node của guard `pre-tool-guard.mjs` và lệnh `uses.mjs` (`node --test tests/tooling/*.test.mjs`, ca ghim `test-guard-parity.ps1`), kèm `test-handoff.ps1`.
7. Chạy cổng kiểm chứng Rust khi có `Cargo.toml`: `cargo fmt --all -- --check`, `cargo clippy --workspace --all-targets --features printwork-server/test-hooks -- -D warnings`, `cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used`, và `cargo test --workspace --features printwork-server/test-hooks` (cờ `test-hooks` bật bộ `integration_api`, khai `required-features`; clippy production chạy không cờ). Trước `cargo test`, bước này chép `contracts/api/` tại merge-base với `origin/main` vào `.dev/api-contract-base`: thay đổi phá vỡ so với `main` mà không tăng MAJOR thì test đỏ, kể cả khi nhánh đã sửa tay tệp hợp đồng.
8. Chạy cổng kiểm chứng C# `.NET` khi có `.sln` hoặc `.csproj`: `dotnet build --configuration Release` với `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, và `dotnet test --no-build`.
9. Khi chạy `-Scope Client` (hoặc `All`) trên Windows cục bộ (ngoài GitHub Actions), tự động gọi `ui-smoke.ps1 -SkipBuild` + `PrintWork.InteractiveAudit.exe` (trừ khi truyền `-SkipUiSmoke`) để xuất ảnh chụp thật Light/Dark, kiểm tương tác/binding/cắt chữ tiêu đề cột và ghi dấu SHA-256 vào `.dev/runs/latest/ui-smoke-stamp.json`. Phần Web UI Văn phòng chụp bằng Chrome chạy ẩn trên dữ liệu mẫu; chạy riêng bằng `ui-smoke.ps1 -WebUi` (không build, không mở cửa sổ, chọn Chrome khác qua `PW_QA_CHROME`), thiếu hoặc hỏng dữ liệu mẫu thì báo lỗi và không ghi ảnh.
10. Ghi `.dev/runs/latest/verify-stamp.json` khi toàn bộ bước trên đạt xanh.

## Cách chạy

```powershell
pwsh -File scripts/tooling/verify.ps1
pwsh -File scripts/tooling/ui-smoke.ps1
```

Gate đạt khi trả về `exit 0`.

## Cập nhật skill và MCP dùng chung của 3 agent

Chạy khi owner bảo cập nhật, không có lịch tự chạy. Phiên bản nằm trong [toolchain.lock.json](./toolchain.lock.json) (commit của từng bộ skill) và [toolchain-packages.txt](./toolchain-packages.txt) (gói Python của Graphify và Serena).

1. `pwsh -File scripts/tooling/update-toolchain.ps1`: tải thông tin bản mới và báo thay đổi, chưa đổi gì trên máy.
2. Đọc phần thay đổi của các skill đang dùng qua link so sánh. Tìm chỉ dẫn trái `AGENTS.md`, lệnh tải hoặc chạy mã lạ, skill bị xóa. Bộ nào đáng ngờ thì báo owner và loại ra bằng `-Only`.
3. `pwsh -File scripts/tooling/update-toolchain.ps1 -Update` (thêm `-Only egm,packages` để nâng một phần): nâng đúng bản đã báo ở bước 1. Bộ nào thiếu skill đang dùng hoặc dò MCP hỏng thì giữ bản cũ, các bộ khác vẫn nâng.
4. Commit hai tệp khóa qua PR, rồi mở lại các phiên agent đang chạy.

Chrome DevTools MCP: bước 1 chỉ báo bản mới; sửa số bản trong `toolchain.lock.json` rồi chạy `sync-agent-skills.ps1`.

Quay về bản cũ, hoặc đồng bộ máy sau khi kéo `main`: khôi phục hai tệp khóa rồi chạy `update-toolchain.ps1 -Apply`.

## Một bộ tool cho Claude, Codex và Antigravity

[toolchain.lock.json](./toolchain.lock.json) là nguồn duy nhất: bộ skill nào (`skills`, bớt bằng `except` hoặc chọn bằng `only`), subagent nào (`agents`), bản Chrome DevTools MCP nào (`mcp`). [sync-agent-skills.ps1](./sync-agent-skills.ps1) sinh tệp của từng app ở checkout chính; Git bỏ qua các tệp này:

| | Claude desktop | Codex (ChatGPT desktop) | Antigravity (VS Code) |
| --- | --- | --- | --- |
| MCP | `.mcp.json` | `.codex/config.toml` | `.agents/mcp_config.json` |
| Skill | `.claude/skills/` | `.agents/skills/` | `.agents/skills/`, `.agents/skills.json` |
| Subagent | `.claude/agents/*.md` | `.codex/agents/*.toml` | `.agents/agents/*.md` |
| Hook (trong Git) | `.claude/settings.json` | `.codex/hooks.json` | `.agents/hooks.json` |

```powershell
pwsh -File scripts/tooling/sync-agent-skills.ps1 -Check
pwsh -File scripts/tooling/sync-agent-skills.ps1
```

`-Check` chỉ báo chỗ lệch (mã thoát 2); không có `-Check` thì sửa, có thể cài lại Chrome DevTools MCP nên chỉ chạy khi owner yêu cầu. `verify.ps1` chạy `-Check` và cảnh báo trước dòng `PASS verify`, không chặn, vì máy có thể đang theo tệp khóa của nhánh khác. Bộ skill lệch commit thì sửa bằng `update-toolchain.ps1 -Apply`.

Sửa tay các tệp trong bảng sẽ bị ghi đè; bản bị thay gần nhất nằm ở `.dev/codex-toolchain/replaced/`. Tệp lạ trong các thư mục trên chỉ bị báo, không bị xóa.

Khác biệt còn lại giữa ba app:

- Serena: mỗi app một `--context` và một `SERENA_HOME`, vì mỗi app có bộ tool sửa tệp riêng.
- 15 skill chỉ owner gọi: Claude ẩn bằng `skillOverrides`; Codex và Antigravity dùng bản chép có cờ `disable-model-invocation`.
- Hai plugin Codex `egm` và `agent-skills` của `printwork-local` bị tắt vì chép trùng skill đã có trong `.agents/skills/`.
- Chrome DevTools MCP dành cho skill `browser-testing-with-devtools` của profile `web_ui_client_deployer`; chạy Chrome ẩn với hồ sơ tạm, không đụng Chrome của owner.

Owner bấm một lần: Claude duyệt server mới trong `.mcp.json`; Codex trust project và trust từng hook; Antigravity trust thư mục, chưa trust thì MCP, hook, subagent bị chặn.

Worktree: Claude đọc cấu hình của checkout chính. Codex app chép tệp theo `.worktreeinclude` (theo tài liệu, chưa thử) nhưng bỏ qua liên kết nên thiếu skill; Antigravity không có cách chép. Hai app này nên mở ở checkout chính rồi tạo worktree bằng `git worktree add`.

## Tìm mã

Chọn lệnh nào: `AGENTS.md` §3. Cách làm giống TruongThinh-Website: tìm theo chữ để không sót, Serena lọc cho đúng, build và test chốt.

```powershell
node scripts/tooling/uses.mjs UnloadImageAsync
node scripts/tooling/uses.mjs IsRowOpenProperty client/src
```

`uses.mjs` nhận tên trần (không kèm `Class.` hay namespace) và in mọi dòng nhắc tới tên đó:

- `CODE`: đọc hết. `[def]` là dòng định nghĩa Rust hoặc C# (trừ enum variant và trường của struct Rust). Quá 150 dòng thì chỉ in số đếm từng tệp: thêm đường dẫn, hoặc lọc bằng Serena.
- `COMMENTS`: dòng chỉ có comment. Dòng nửa mã nửa comment, `#[...]`, `#if`, `#region` nằm ở `CODE`; dòng giữa một khối comment nhiều dòng cũng nằm ở `CODE`.
- `DOCS`: tệp `.md`. `[source]` là tài liệu có `source:` trỏ tới tệp định nghĩa tên đó, sửa mã thì xem lại tài liệu này. Đường dẫn chỉ lọc mã và comment, `DOCS` luôn tìm cả repo.
- Tên C# có đuôi `Property` hoặc `Extension` được tìm thêm dạng bỏ đuôi, chỉ trong `*.xaml` (`IsRowOpenProperty` là `IsRowOpen`, `LocExtension` là `{res:Loc ...}`). Hỏi `IsRowOpen` thì lệnh nhắc chạy thêm `IsRowOpenProperty`.
- Thấy tệp mới chưa commit, không đọc tệp bị Git ignore.
- Không thấy: tên ghép lúc chạy, chỗ dùng qua tên khác (`use a as b`, hàm `GetIsRowOpen`/`SetIsRowOpen` của attached property, đuôi `Event` trong XAML). Vì vậy vẫn phải build và test.

Số tệp dùng symbol tìm được, đo ngày 2026-12-22:

| Bộ mẫu | `callers` và Serena gộp lại | `uses.mjs` |
| --- | --- | --- |
| 10 ca khó (serde, handler truyền như giá trị, `cfg(linux)`, attached property, event, partial class) | 23/28 | 28/28 |
| 100 tên lấy mẫu đều (50 Rust, 50 C#) | 316/318 | 318/318 |

Danh sách đúng của 100 tên cũng lập bằng tìm theo chữ, nên hàng đó chỉ cho thấy lệnh không làm rơi tệp; hàng 10 ca khó do một agent độc lập lập. Trong 100 tên có 2 tên quá 150 dòng (`ErrorCode`, `LocalConfigStore`).

### Graphify và Serena

```powershell
pwsh -File scripts/tooling/graphify.ps1 query "thumbnail"
pwsh -File scripts/tooling/graphify.ps1 outline client/src/PrintWork.Core/Services/ApiClient.cs
pwsh -File scripts/tooling/graphify.ps1 importers client/src/PrintWork.Core/Services/ApiClient.cs
```

Lệnh chạy trên đồ thị của checkout chính, nên không thấy mã chưa vào `main`. `callers` in "rg agrees" cả khi thiếu tệp (6 câu trả lời trong 20 ca khó ở hai repo), nên không dùng để kết luận không ai dùng. Số đo từng công cụ ngày 2026-12-22, Graphify 0.9.132, Serena 2.1.0:

| Câu hỏi | `callers` có `rg` | `callers` không có `rg` | Serena |
| --- | --- | --- | --- |
| Hàm Rust | 47/51 | 40/51 | 47/51 (4 tệp còn lại chỉ trùng chữ) |
| Hàm C# | 61/72 | 56/72 | 71/72 |
| Kiểu Rust | 0/65 | | 63/65 |
| Kiểu C# | 4/117 | | 117/117 với name path đầy đủ |

- `callers` tự đối chiếu bằng `rg`. Máy không cài `rg` riêng, nên script mượn bản đi kèm Antigravity; thiếu thì `callers` in `note: rg cross-check skipped` và bỏ bước đó.
- `callers` chỉ in `ambiguous`, không in nơi gọi, khi constructor trùng tên lớp hoặc khi đồ thị có thêm một nút `(unknown)` cùng tên (gặp ở `build_router`, `cleanup_stale_data_tmp`). Truyền `ApiException.ApiException` hoặc `server/src/routes/mod.rs:build_router`.

## Bàn giao giữa các agent

Dùng cùng worktree và cùng mã task qua Gemini, Codex và Claude. Xem các task bằng `pwsh -File scripts/tooling/handoff.ps1 List`. Khi hook đầu phiên chạy, nó báo ID `hệ:phiên` để dùng làm `agent`. Nếu hệ chưa bật hook, đặt một ID phiên ổn định khi chạy lệnh trực tiếp.

```powershell
pwsh -File scripts/tooling/handoff.ps1 Check -Task task-42
@'
{
  "expected_revision": 0,
  "agent": "gemini:example-session",
  "recipient": "codex",
  "state": "ready",
  "reason": "handoff",
  "task_source": "gh:42:doing:advertruongthinh-code",
  "design_spec": "docs/designs/printwork-v1-rebuild.md",
  "goal": "Soat tai lieu",
  "scope": "Chi sua docs/designs/example.md",
  "paths": ["docs/designs/example.md"],
  "done": "Da chot bao cao vong 7",
  "next": "Chay vong 8",
  "verification": [{"command": "verify.ps1", "result": "not_run", "evidence": ""}],
  "blocker": "",
  "approval": "Owner approved design plan"
}
'@ | pwsh -File scripts/tooling/handoff.ps1 Save -Task task-42
@'
{"expected_revision":1,"agent":"codex:incoming-session"}
'@ | pwsh -File scripts/tooling/handoff.ps1 Resume -Task task-42
```

`expected_revision` lấy từ `Check`, dùng `0` khi bắt đầu. Khi chỉ cần làm mới hash hoặc bổ sung tệp cho checkpoint sẵn có của cùng agent, dùng `handoff.ps1 Refresh -Task <tên>` với `{"agent":"...","add_paths":[...],"done":"..."}` (tự kế thừa các trường còn lại và tự lấy `expected_revision`). Các trường mô tả (`goal`, `scope`, `done`, `next`) bắt buộc có nội dung thực chất (`>= 8` ký tự, không ghi đối phó kiểu `ok`/`done`). Với task Mức 1 (`>= 4` tệp sản phẩm hoặc chạm vùng nhạy cảm) ở trạng thái `working`, bắt buộc khai báo `task_source` (`gh:<số-issue>:doing:<assignee>` hoặc `owner_direct[:ghi-chu]`), `design_spec` thuộc danh mục `approved`/`implemented` trong `docs/designs/SITEMAP.md` (hoặc `docs/domain.md`) và `approval` của owner; `handoff.ps1` tự chặn hai task `working` trùng tệp hoặc trùng vùng nhạy cảm. Dùng `working` khi đang làm, `ready` khi đã bàn giao, `waiting` khi còn chờ quyết định hoặc xử lý vướng mắc. Nếu phiên cũ bị ngắt khi `working`, chỉ thêm `prior_agent_stopped: true` sau khi xác nhận phiên đó đã dừng. Nếu `Check` báo `stale`, đối chiếu các tệp và bước dở trước khi dùng `reconciled: true`. Khi đó kết quả kiểm chứng trước được đánh dấu cũ. Task `waiting` phải được agent đang giữ cập nhật bằng chứng xử lý vướng mắc trước khi bàn giao.

Quota chuẩn hóa theo phần trăm **đã dùng**. Codex Desktop lấy số qua `get_usage_limits` nếu phiên có công cụ này. Claude Code dùng trường quota trong status line khi hệ cung cấp. Với Antigravity IDE, thông báo quota quan sát được phải được lưu ngay; khi chưa có số dùng mốc công việc và mốc dự phòng. [Codex hooks](https://learn.chatgpt.com/docs/hooks), [Claude Code status line](https://code.claude.com/docs/en/statusline#rate-limit-usage), [Antigravity hooks](https://antigravity.google/docs/hooks).

```powershell
@'
{"agent":"codex:incoming-session","five_hour_used_percent":81,"weekly_used_percent":40}
'@ | pwsh -File scripts/tooling/handoff.ps1 Tick -Task task-42
```

Nếu có cảnh báo mà thiếu số, truyền `"warning": true`; dùng `null` cho số chưa biết. `Tick` và hook ghi `observation.json` khi gần cạn, có cảnh báo, bị ngắt hoặc đến mốc dự phòng. Bản ghi này giữ bằng chứng Git/tệp lúc đó. Dùng `Save` để ghi chính xác bước dở và cập nhật checkpoint. Nếu phiên dừng đột ngột, `Check` trả checkpoint hợp lệ gần nhất cùng quan sát tương ứng.

Hook Antigravity nằm trong `.agents/hooks.json`, Codex tại `.codex/hooks.json`, Claude Code tại `.claude/settings.json`. Kiểm popup tin cậy của từng hệ, sau đó mở phiên mới để xác nhận hook đầu phiên hiện ID. Nếu hook chưa chạy, dùng lệnh trực tiếp. Tự kiểm riêng bằng `pwsh -File scripts/tooling/test-handoff.ps1`.
