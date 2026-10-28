---
title: Bàn giao cấu hình MCP và skill dùng chung cho Claude
date: 2026-10-28
status: active
---

# Bàn giao cấu hình MCP và skill dùng chung cho Claude

Dán nguyên file này vào Claude sau khi quota được mở lại. Mục đích: Claude vào đúng trạng thái dùng chung với Codex và DSH, không sửa cấu hình gốc, không phá project khác.

## Bối cảnh

PrintWork đang trong giai đoạn discovery và chuẩn hóa tooling, chưa có application code. Ngày 2026-10-28, agent DSH đã dựng agent stack dùng chung cho ba client: Claude, Codex, DSH. Codex và DSH đã kiểm chứng chạy được. Claude chưa chạy vì hết quota.

Trước khi bắt đầu, biết ba mốc sau:

- Repo đã đóng băng: commit `b2248c5`, tag `pre-nuke-2026-10-28`, đã push lên origin.
- Backup toàn bộ repo trước nuke: `E:\PrintWork-backup\printwork-pre-nuke-20261028.tar.gz`, 187,9 MB, có `.git`.
- Dữ liệu tham chiếu 1,89 GB đã chuyển khỏi repo sang `E:\PrintWork-data\ref`.

## Trạng thái chung đã kiểm chứng

| Thành phần | Giá trị | Bằng chứng |
| --- | --- | --- |
| Kho skill chuẩn | `C:\Users\halal\.agents\skills`, 58 thư mục có `SKILL.md` | đếm thư mục |
| Wrapper MCP dùng chung | `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, tham số `serena`, `graphify`, `chrome-devtools` | file tồn tại, `verify` của repo dùng nó |
| Graphify | 0.9.97, MCP 10 tool | `graph_stats` trả 251 node, 320 edge, 24 community, commit khớp HEAD |
| Serena | 2.1.0, 23 tool | `find_symbol`, `replace_symbol_body`, `search_for_pattern` |
| chrome-devtools-mcp | 1.12.0, 32 tool | `list_pages`, `take_snapshot`, `performance_start_trace` |
| Impeccable | 4.8.0 | gói skill trong cùng kho chuẩn |
| Codex | thấy 3 MCP, 74 skill | `codex mcp list`, đếm thư mục |
| DSH | thấy 3 MCP, 58 skill | tool `mcp__graphify__*`, `mcp__serena__*`, `mcp__chrome-devtools__*` |

Ghép nối skill: `~/.agents/skills` là nguồn duy nhất. Codex nhận qua junction trong `~/.codex/skills`. Claude nhận qua junction trong `~/.claude/skills`.

## Claude cần làm

### Bước 1, kiểm tra skill

```powershell
Get-ChildItem "$env:USERPROFILE\.claude\skills" -Directory |
  Where-Object { Test-Path (Join-Path $_.FullName 'SKILL.md') } |
  Measure-Object
```

Kỳ vọng: khoảng 48, gồm `agent-skills`, `caveman`, `i-have-adhd`, `impeccable`, `ponytail`, `graphify`. Mục nào là junction thì đúng; mục nào là bản copy thì thay bằng junction.

Tạo junction còn thiếu, ví dụ:

```powershell
$src = "$env:USERPROFILE\.agents\skills"
$dst = "$env:USERPROFILE\.claude\skills"
foreach ($n in 'agent-skills','caveman','i-have-adhd','impeccable','ponytail','graphify') {
  $target = Join-Path $dst $n
  if (-not (Test-Path $target)) {
    New-Item -ItemType Junction -Path $target -Target (Join-Path $src $n) | Out-Null
  }
}
```

Không copy nội dung skill vào `~/.claude/skills`. Copy sẽ trôi so với kho chuẩn.

### Bước 2, kiểm tra MCP

```powershell
claude mcp list
```

Kỳ vọng: `graphify` ở trạng thái Connected. Nếu thiếu `serena` hoặc `chrome-devtools`, thêm bằng wrapper chung, scope user:

```powershell
claude mcp add --scope user serena -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" serena
claude mcp add --scope user chrome-devtools -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" chrome-devtools
```

Không trỏ thẳng vào `serena.exe`. Không tự viết lệnh khởi động mới, vì wrapper đã lo PATH, UTF-8, preflight và tìm runtime Node.

### Bước 3, xác nhận và báo lại

| Kiểm tra | Lệnh | Đạt khi |
| --- | --- | --- |
| Ba MCP | `claude mcp list` | graphify Connected; serena và chrome-devtools có mặt |
| Skill | đếm thư mục có `SKILL.md` trong `~/.claude/skills` | từ 48 trở lên, không có bản copy trùng |
| Không phá project khác | mở project Trường Thịnh Website, chạy verify của project đó | kết quả như trước 2026-10-28 |
| Repo PrintWork | `git -C E:\PrintWork status -sb` | sạch, nhánh `main` khớp origin |

## Việc Claude không được làm

1. Không sửa `C:\Users\halal\.codex\tooling\bin\mcp.ps1`. File này dùng chung cho mọi project.
2. Không sửa `C:\Users\halal\.codex\config.toml`.
3. Không sửa `C:\Users\halal\.dsh\profiles\desktop\cordis.patch.yml` hoặc bản của profile web.
4. Không xóa hay ghi đè thư mục trong `~/.agents/skills`; đó là kho chuẩn.
5. Không cài lại skill bằng cách copy từ repo khác.
6. Không kết nối lại Notion cho PrintWork; nội dung đã xuất về `E:\PrintWork-backup\notion-export-20261028`.
7. Không chạy `dsh plugin` hoặc tạo workspace Notion mới.

## Rollback

| Việc | Cách |
| --- | --- |
| Gỡ MCP vừa thêm | `claude mcp remove serena` hoặc `claude mcp remove chrome-devtools` |
| Junction sai | `Remove-Item <junction>` không kèm `-Recurse`, để không xóa đích |
| Wrapper hỏng | khôi phục `mcp.ps1.bak-20261028` cùng thư mục |
| Codex config hỏng | khôi phục `config.toml.bak-20261028` |
| DSH patch hỏng | khôi phục `cordis.patch.yml.bak-20261028` trong profile tương ứng |

## Ghi chú về Notion

Toàn bộ object PrintWork trên Notion đã archive ngày 2026-10-28: project row, Plans, Tasks, workspace page và card discovery. Bản xuất nằm trong `E:\PrintWork-backup\notion-export-20261028`, gồm 5 tệp và index. Không dùng Notion làm nguồn chuẩn nữa cho tới khi owner tạo workspace riêng.

## Chú giải thuật ngữ

- **junction**: liên kết thư mục trên Windows, trỏ tới thư mục gốc mà không copy nội dung.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **skill**: gói hướng dẫn Markdown mà agent nạp khi cần.
- **wrapper**: script trung gian chuẩn bị môi trường rồi gọi công cụ thật.
