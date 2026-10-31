---
title: Bàn giao toolchain cho Claude
date: 2026-10-31
status: active
---

# Bàn giao toolchain cho Claude

Phạm vi: đưa Claude Code vào chung toolchain của PrintWork (MCP, skill, quy ước gọi tool) và ghi phần còn thiếu tại ngày 2026-10-31. File này không bàn giao công việc project; trạng thái project ở [STATE](../STATE.md), cách chọn nguồn ở [agent-playbook](agent-playbook.md), vị trí tool ở [tooling](tooling.md).

Luật repo ở [AGENTS.md](../../AGENTS.md). File này không thay luật đó; khi lệch, AGENTS.md thắng.

## 1. Hiện trạng máy ngày 2026-10-31

Claude Code 2.1.304, binary `C:\Users\halal\.local\bin\claude.exe`, config ở `C:\Users\halal\.claude`, MCP user-scope trong `C:\Users\halal\.claude.json`. Global `~/.claude/CLAUDE.md` import `~/.codex/AGENTS.md` (sở thích cá nhân); rule PrintWork vẫn đọc từ repo.

| Hạng mục | Hiện tại | Đích |
| --- | --- | --- |
| `graphify` local | Connected qua wrapper, scope user | giữ |
| `serena` | chưa thêm | Connected, context `claude-code` |
| `chrome-devtools` | chưa thêm | Connected |
| `graphify-cloud` | chưa thêm | Connected, hoặc Needs auth rồi OAuth |
| Skill base dùng được | 32/59 | 59/59 |
| EGM | plugin `egm@egm` 0.1.0 đã bật | giữ, không junction `egm-*` |
| Skill ngoài kho chuẩn | 16 thư mục Cloudflare | owner quyết |
| Repo | `main`, HEAD `31c483e` | |
| Cloud index | commit `9072390`, 75 node, build 29/10 | cũ hơn HEAD 47 commit |

Chi tiết phần thiếu:

- 27 skill base chưa dùng được: 26 thiếu junction; `i-have-adhd` có junction nhưng trỏ vào checkout không có `SKILL.md` ở gốc. Thiếu cả nhóm meta và build/review: `using-agent-skills`, `find-skills`, `planning-and-task-breakdown`, `test-driven-development`, `code-review-and-quality`, `git-workflow-and-versioning`, `documentation-and-adrs`, `security-and-hardening`.
- 16 thư mục ngoài kho chuẩn trong `~/.claude/skills`: `agents-sdk`, `basin`, `cloudflare`, `cloudflare-email-service`, `cloudflare-one`, `cloudflare-one-migrations`, `durable-objects`, `k2`, `nextjs-on-cloudflare`, `sandbox-*`, `turnstile-spin`, `web-perf`, `workers-best-practices`, `wrangler`. Cùng tên bộ skill Cloudflare nhưng hash `workers-best-practices` khác plugin cache 1.0.1, tức là bản copy trôi, không phải junction.
- `agent-skills` và `synced` trong `~/.claude/skills` là checkout và bundle, không phải skill.

## 2. Bổ sung skill base

Tạo junction còn thiếu, bỏ qua EGM vì plugin quản:

```powershell
$src = "$env:USERPROFILE\.agents\skills"
$dst = "$env:USERPROFILE\.claude\skills"
Get-ChildItem -LiteralPath $src -Directory |
  Where-Object { $_.Name -notlike 'egm-*' -and (Test-Path (Join-Path $_.FullName 'SKILL.md')) } |
  ForEach-Object {
    $target = Join-Path $dst $_.Name
    if (-not (Test-Path $target)) {
      New-Item -ItemType Junction -Path $target -Target $_.FullName | Out-Null
    }
  }
```

Sửa junction `i-have-adhd` đang trỏ sai. Kiểm target trước, chỉ gỡ liên kết, không đụng nội dung:

```powershell
$link = "$env:USERPROFILE\.claude\skills\i-have-adhd"
$target = "$env:USERPROFILE\.agents\skills\i-have-adhd"
if (-not (Test-Path (Join-Path $target 'SKILL.md'))) { throw "missing $target" }
if ((Get-Item -LiteralPath $link).Attributes -band [IO.FileAttributes]::ReparsePoint) {
  Remove-Item -LiteralPath $link
}
New-Item -ItemType Junction -Path $link -Target $target | Out-Null
```

Kiểm, đạt khi bằng 59:

```powershell
$src = "$env:USERPROFILE\.agents\skills"
$dst = "$env:USERPROFILE\.claude\skills"
$base = Get-ChildItem -LiteralPath $src -Directory |
  Where-Object { $_.Name -notlike 'egm-*' -and (Test-Path (Join-Path $_.FullName 'SKILL.md')) }
($base | Where-Object { Test-Path (Join-Path $dst "$($_.Name)\SKILL.md") }).Count
```

Không copy nội dung skill vào `~/.claude/skills`; copy sẽ trôi so với kho chuẩn.

## 3. Bổ sung MCP

Serena phải truyền `-Context claude-code`. Wrapper mặc định context `codex`; thiếu tham số này Serena chạy sai context:

```powershell
claude mcp add --scope user serena -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" serena -Context claude-code
```

Chrome DevTools không cần context:

```powershell
claude mcp add --scope user chrome-devtools -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" chrome-devtools
```

Không trỏ thẳng vào `serena.exe`; wrapper lo PATH, UTF-8, preflight và runtime Node.

Cloud, ưu tiên HTTP native:

```powershell
claude mcp add --transport http --scope user graphify-cloud https://api.graphify.com/mcp
```

Restart Claude, mở `/mcp`, chọn `graphify-cloud`, authenticate OAuth trong browser. Không cần API key.

Nếu client không hoàn tất OAuth, gỡ rồi thêm cầu stdio:

```powershell
claude mcp remove graphify-cloud
claude mcp add --scope user graphify-cloud -- "C:\Program Files\nodejs\node.exe" "C:\Program Files\nodejs\node_modules\npm\bin\npx-cli.js" -y mcp-remote@0.15.2 https://api.graphify.com/mcp
```

Tên cố định: `graphify` là local, `graphify-cloud` là cloud. Hai server cùng có `graph_stats`, nên gọi kèm tên server: `graphify/graph_stats` hoặc `graphify-cloud/graph_stats`; không để model tự chọn.

## 4. Xác nhận

| Kiểm tra | Lệnh hoặc cách | Đạt khi |
| --- | --- | --- |
| Bốn MCP | `claude mcp list` | `graphify` Connected; `serena` và `chrome-devtools` Connected; `graphify-cloud` Connected hoặc Needs authentication |
| Skill base | script đếm ở mục 2 | 59 |
| Serena đúng context | trong phiên gọi `serena/get_current_config` | chạy được, project là `E:\PrintWork` |
| Cloud | trong phiên gọi `graphify-cloud/list_workspaces` | trả workspace PrintWork |
| Local | trong phiên gọi `graphify/graph_stats` | trả số node của working tree |

`claude mcp list` chỉ chứng minh handshake, không chứng minh tool call. Phải gọi thử mới tính là chạy.

## 5. Quy ước khi vào repo

- Cloud trước grep cho câu hỏi đã có trong graph; local là fallback, và là nguồn bắt buộc khi code chưa commit. Hiện cloud cũ hơn HEAD 47 commit (`9072390` so với `31c483e`), nên code hiện tại dùng local: chạy `graphify update E:\PrintWork` trước khi query.
- Trước khi tin cloud, so `graph_stats.freshness.commit` với `git rev-parse HEAD`.
- Serena chốt declaration, reference, diagnostics và edit trên working tree.
- Grep hoặc đọc file chỉ cho literal, comment, file không index, hoặc file đã được chỉ ra.
- Gate bắt buộc: `pwsh -File scripts/tooling/verify.ps1`, phải exit 0.
- Cloud gửi code ra ngoài máy; chỉ dùng cho repo owner đã cho phép. Dữ liệu nhạy cảm ở local.

## 6. Việc Claude không được làm

1. Không sửa `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, `C:\Users\halal\.codex\config.toml`, `cordis.patch.yml` của DSH.
2. Không xóa hoặc ghi đè thư mục trong `~/.agents/skills`.
3. Không copy skill từ repo khác vào `~/.claude/skills`.
4. Không chạy `dsh plugin` hoặc tạo workspace DSH mới.
5. Không đặt tên cloud là `graphify`; cloud là `graphify-cloud`.
6. Không xóa 16 thư mục Cloudflare, `agent-skills` hay `synced` khi chưa có owner đồng ý.

## 7. Rollback

| Việc | Cách |
| --- | --- |
| Gỡ cloud | `claude mcp remove graphify-cloud` |
| Gỡ serena | `claude mcp remove serena` |
| Gỡ chrome | `claude mcp remove chrome-devtools` |
| Junction sai | `Remove-Item -LiteralPath <junction>`, không kèm `-Recurse` |
| Junction `i-have-adhd` sai | gỡ liên kết rồi tạo lại như mục 2 |

## Chú giải thuật ngữ

- **base**: 59 skill dùng chung trong kho chuẩn, không tính 7 skill `egm-*`.
- **cloud**: Graphify Cloud MCP, graph index trên snapshot GitHub.
- **context**: chế độ Serena chọn theo client; Claude là `claude-code`.
- **EGM**: bộ skill thiết kế Elephant Goldfish Model, cài qua plugin.
- **fallback**: chuyển sang local khi cloud lỗi, lệch hoặc thiếu.
- **junction**: liên kết thư mục trên Windows, trỏ tới thư mục gốc mà không copy nội dung.
- **local**: Graphify OSS chạy trên working tree.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **skill**: gói hướng dẫn Markdown mà agent nạp khi cần.
- **wrapper**: script trung gian chuẩn bị môi trường rồi gọi công cụ thật.
