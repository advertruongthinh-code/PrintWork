# Tooling

`scripts/tooling` chứa gate kiểm chứng của repository PrintWork ([verify.ps1](./verify.ps1)). Script chạy bằng PowerShell 7 và không chứa mã nguồn sản phẩm.

## Kiểm tra hiện có trong `verify.ps1`

1. Giữ kết thúc dòng `LF` cho mọi file `server/migrations/*.sql` (khi có thư mục migration).
2. Chặn file ngoài SSoT (`docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/`) và file nhạy cảm (`.env`, `*.keytab`, `*.pem`, `*.key`) trong repository.
3. Chặn ký tự emoji trong toàn bộ file text thuộc phạm vi theo dõi của Git (bao gồm file mới chưa `git add`).
4. Chặn ký tự tiếng Việt có dấu trong file mã nguồn (`.rs`, `.cs` trừ `*.Designer.cs`, `.xaml`, `.ps1`, `.sql`, ...), yêu cầu tách chuỗi hiển thị giao diện sang `.resx` và viết code/comment/log bằng tiếng Anh.
5. Kiểm tra chuẩn SemVer (`X.Y.Z` hoặc `X.Y.Z-rc.N`) cho file `VERSION` ở gốc repo (khi có).
6. Kiểm tra đồng bộ cấu hình hook của cả 3 hệ agent (`.agents/hooks.json`, `.codex/hooks.json`, `.claude/settings.json`) và tự kiểm thử (self-test) hai hook `.agents/hooks/pre-tool-guard.ps1` (gồm khóa `verify-stamp.json` khi `git commit`/`push`, tự rebuild AST Graphify 0-token trước query, bắt buộc khảo sát Graphify + Serena trước khi sửa `.rs`/`.cs`, và khóa vùng nhạy cảm Mức 1) cùng `.agents/hooks/stop-quality-gate.ps1` (chặn emoji / khối raw log `> 45` dòng trong câu trả lời chat, khóa `verify-stamp.json`, `ui-smoke-stamp.json`, skill UI, đọc ảnh PNG, review độc lập và hậu kiểm Graphify + Serena), kèm `test-handoff.ps1`.
7. Chạy cổng kiểm chứng Rust khi có `Cargo.toml`: `cargo fmt --all -- --check`, `cargo clippy --workspace --all-targets -- -D warnings`, `cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used`, và `cargo test --workspace`.
8. Chạy cổng kiểm chứng C# `.NET` khi có `.sln` hoặc `.csproj`: `dotnet build --configuration Release` với `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, và `dotnet test --no-build`.
9. Khi chạy `-Scope Client` (hoặc `All`) trên Windows cục bộ (ngoài GitHub Actions), tự động gọi `ui-smoke.ps1 -SkipBuild` + `PrintWork.InteractiveAudit.exe` (trừ khi truyền `-SkipUiSmoke`) để xuất ảnh chụp thật Light/Dark, kiểm tương tác/binding/cắt chữ tiêu đề cột và ghi dấu SHA-256 vào `.dev/runs/latest/ui-smoke-stamp.json`.
10. Ghi `.dev/runs/latest/verify-stamp.json` khi toàn bộ bước trên đạt xanh.

## Cách chạy

```powershell
pwsh -File scripts/tooling/verify.ps1
pwsh -File scripts/tooling/ui-smoke.ps1
```

Gate đạt khi trả về `exit 0`.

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
