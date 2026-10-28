---
title: Bàn giao cấu hình MCP và skill dùng chung cho Claude
date: 2026-10-28
status: active
---

# Bàn giao cấu hình MCP và skill dùng chung cho Claude

Dán nguyên file này vào Claude sau khi quota được mở lại. Mục đích: Claude vào đúng trạng thái dùng chung với Codex và DSH, không sửa cấu hình gốc, không phá project khác.

## Bối cảnh

PrintWork đang ở giai đoạn design, chưa có application code. Ngày 2026-10-28, agent stack được chuyển sang hai nguồn Graphify: Cloud là nguồn chính, Local OSS là fallback. Playbook mới ở `docs/operations/agent-playbook.md`; rule ngắn ở `AGENTS.md` và `docs/rules/workflow.md`.

Codex CLI 0.165.0 đã kiểm chứng local và cloud. DSH đã có cấu hình hai nguồn nhưng cần restart. Claude chưa chạy vì hết quota.

Repo đã push; trạng thái thật ở `docs/STATE.md`. Backup trước nuke vẫn ở `E:\PrintWork-backup\printwork-pre-nuke-20261028.tar.gz`.

## Trạng thái chung đã kiểm chứng

| Thành phần | Giá trị | Bằng chứng |
| --- | --- | --- |
| Kho skill chuẩn | `C:\Users\halal\.agents\skills`, 66 top-level (59 base + 7 EGM), 9 bundle `synced/` | đếm `SKILL.md` |
| Agent Skills | `addyosmani/agent-skills`, 25/25; 4 persona | hash khớp upstream |
| EGM | 7/7 skill, plugin Codex `egm@egm` 0.1.0 | `codex plugin list` |
| Wrapper MCP | `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, tham số `serena`, `graphify`, `chrome-devtools` | file tồn tại |
| Graphify Local | 0.9.97, 10 tool | `graph_stats` trả 337 node, 464 edge, commit `691d24f` |
| Graphify Cloud | 27 tool, OAuth | `graph_stats` trả 57 node, commit `912fa77` |
| Serena | 2.1.0, 23 tool | `get_current_config`, doctor handshake |
| chrome-devtools | 1.12.0, 32 tool | `list_pages` |
| Codex | 4 MCP dùng chung, 75 skill | `codex mcp list`, đếm thư mục |
| DSH | 2 Graphify MCP, 66 skill, cloud qua protocol proxy | `cordis.patch.yml`, đếm skill |

Tên gọi thống nhất: `graphify` là local, `graphify-cloud` là cloud. Không đặt cloud tên `graphify` nữa.

## Claude cần làm

### Bước 1, đồng bộ skill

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

Kỳ vọng: 59 junction base. EGM 7 skill do plugin quản, không junction; nếu plugin hiện trong `~/.claude/skills` thì tổng 66.

Pack `addyosmani/agent-skills` 25/25; `using-agent-skills` theo upstream; 4 persona ở `~/.agents/personas/addyosmani`.

Không copy nội dung skill vào `~/.claude/skills`. Copy sẽ trôi so với kho chuẩn.

Kiểm tra:

```powershell
Get-ChildItem "$env:USERPROFILE\.claude\skills" -Directory |
  Where-Object { Test-Path (Join-Path $_.FullName 'SKILL.md') } |
  Measure-Object
```

Đạt khi từ 59 trở lên, không có bản copy trùng. Các skill lõi phải có: `using-agent-skills`, `caveman`, `i-have-adhd`, `impeccable`, `ponytail`, `graphify`, `egm-*`.

### Bước 2, kiểm tra MCP local

```powershell
claude mcp list
```

Kỳ vọng: `graphify` Connected. Nếu thiếu `serena` hoặc `chrome-devtools`, thêm bằng wrapper chung, scope user:

```powershell
claude mcp add --scope user serena -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" serena
claude mcp add --scope user chrome-devtools -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" chrome-devtools
```

Không trỏ thẳng vào `serena.exe`; wrapper lo PATH, UTF-8, preflight và runtime Node.

### Bước 3, thêm Graphify Cloud

Ưu tiên HTTP native:

```powershell
claude mcp add --transport http --scope user graphify-cloud https://api.graphify.com/mcp
```

Sau đó mở Claude, chạy `/mcp`, chọn `graphify-cloud`, authenticate OAuth trong browser. Không cần API key.

Nếu client không hỗ trợ OAuth HTTP, dùng cầu stdio:

```powershell
claude mcp add --scope user graphify-cloud -- "C:\Program Files\nodejs\node.exe" "C:\Program Files\nodejs\node_modules\npm\bin\npx-cli.js" -y mcp-remote@0.15.2 https://api.graphify.com/mcp
```

Kiểm tra `claude mcp list`: phải có `graphify` local và `graphify-cloud` cloud, không trùng tên.

Khi hai server cùng có `graph_stats`, gọi rõ server: `graphify-cloud/graph_stats` hoặc `graphify/graph_stats`. Không để model tự chọn.

### Bước 4, xác nhận

| Kiểm tra | Lệnh | Đạt khi |
| --- | --- | --- |
| Bốn MCP | `claude mcp list` | graphify Connected; graphify-cloud Connected/Needs auth; serena và chrome có mặt |
| Skill | đếm `SKILL.md` trong `~/.claude/skills` | từ 59 base trở lên, không copy trùng |
| Playbook | đọc `docs/operations/agent-playbook.md` | hiểu cloud primary, local fallback, Serena |
| Không phá project khác | mở project Trường Thịnh Website, chạy verify | như trước 2026-10-28 |
| Repo PrintWork | `git -C E:\PrintWork status -sb` | sạch, `main` khớp origin |

## Trạng thái Codex và DSH

Codex đã kiểm chứng:

- `codex mcp list`: `graphify` local, `graphify-cloud` OAuth, `serena`, `chrome-devtools`.
- `codex exec` gọi `graphify/graph_stats`: 315 node, 414 edge, commit `ff94c08` (test cũ).
- `codex exec` gọi `graphify-cloud/graph_stats`: 56 node, commit `ff94c08` (test cũ).
- Skill: Codex thấy 75; gọi `caveman` và liệt kê `caveman`, `ponytail`, `graphify`, `impeccable`, `code-review-and-quality`.

DSH đang dùng profile `desktop` (không phải `web`). `graphify` local chạy; `graphify-cloud` chạy qua `scripts/tooling/graphify_protocol_proxy.py` (handshake 2025-06-18), tool call đã kiểm. Cloud index `912fa77`, 57 node; local cho code mới hơn.

## Playbook tóm tắt

1. Cloud `graph_stats.freshness.commit` so với HEAD.
2. Graphify trước grep cho symbol, call, dependency, test, blast radius.
3. Serena chốt declaration, reference, diagnostics, edit.
4. Grep/read chỉ cho literal, comment, file không index, hoặc file đã định vị.
5. Cloud lỗi/lệch → local `graphify update` → local MCP/CLI → Serena; ghi nguồn và lý do fallback. Owner chỉ định local thì bỏ cloud; owner chỉ định cloud thì không tự fallback, báo lỗi.

Cloud gửi code ra ngoài máy; chỉ dùng cho repo owner đã cho phép. Dữ liệu nhạy cảm ở local.

## Việc Claude không được làm

1. Không sửa `C:\Users\halal\.codex\tooling\bin\mcp.ps1`.
2. Không sửa `C:\Users\halal\.codex\config.toml`.
3. Không sửa `cordis.patch.yml` của DSH.
4. Không xóa hay ghi đè thư mục trong `~/.agents/skills`.
5. Không copy skill từ repo khác.
6. Không chạy `dsh plugin` hoặc tạo workspace mới.
7. Không dùng tên `graphify` cho cloud; cloud là `graphify-cloud`.

## Rollback

| Việc | Cách |
| --- | --- |
| Gỡ cloud MCP | `claude mcp remove graphify-cloud` |
| Gỡ MCP khác | `claude mcp remove serena` hoặc `claude mcp remove chrome-devtools` |
| Junction sai | `Remove-Item <junction>` không kèm `-Recurse` |
| Codex config hỏng | khôi phục `config.toml.bak-graphify-cloud-20261028` |
| DSH patch hỏng | khôi phục `cordis.patch.yml.bak-graphify-20261028-4` |
| Wrapper hỏng | khôi phục `mcp.ps1.bak-20261028` |

## Chú giải thuật ngữ

- **cloud**: Graphify Cloud MCP, graph index trên snapshot GitHub.
- **fallback**: chuyển sang local khi cloud lỗi, lệch hoặc thiếu.
- **junction**: liên kết thư mục trên Windows, trỏ tới thư mục gốc mà không copy nội dung.
- **local**: Graphify OSS chạy trên working tree.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **playbook**: bảng chọn nguồn, tool và skill cho agent.
- **skill**: gói hướng dẫn Markdown mà agent nạp khi cần.
- **source**: nguồn của một kết luận, kèm commit hoặc trạng thái dirty.
- **wrapper**: script trung gian chuẩn bị môi trường rồi gọi công cụ thật.
