---
title: Bàn giao cấu hình MCP và skill cho Claude
date: 2026-10-28
status: active
---

# Bàn giao cấu hình MCP và skill cho Claude

File này để dán vào Claude khi quota được mở lại. Mục đích: Claude vào đúng trạng thái chung, không tự sửa cấu hình dùng chung, không phá project khác.

## Bối cảnh

Ngày 2026-10-28, agent DSH chuẩn hóa agent stack dùng chung cho ba client: Claude, Codex và DSH. Claude đang hết quota nên chưa chạy phần của mình. Codex đã xong. DSH chờ mount bridge.

## Trạng thái chung đã xong

| Thành phần | Trạng thái | Bằng chứng |
| --- | --- | --- |
| Kho skill chuẩn | `C:\Users\halal\.agents\skills`, 59 skill có `SKILL.md` | đếm thư mục |
| Codex thấy skill | 75 thư mục, gồm 59 junction mới | `C:\Users\halal\.codex\skills` |
| `i-have-adhd` | bỏ `disable-model-invocation`, đã gọi được ở DSH | catalog phiên DSH có skill này |
| Graphify MCP ở Codex | enabled | `codex mcp list` |
| Serena MCP ở Codex | enabled, khởi động được | `serena` 1.7.0, project root `E:\PrintWork` |
| chrome-devtools MCP ở Codex | enabled | `codex mcp list` |
| Wrapper chung | `C:\Users\halal\.codex\tooling\bin\mcp.ps1` đã thêm runtime path, UTF-8, kiểm tra phiên bản Serena | backup tại `mcp.ps1.bak-20261028` |
| Codex config | append 2 mục MCP | backup tại `config.toml.bak-20261028` |

## Claude cần làm

### Bước 1, kiểm tra skill

Chạy:

```powershell
Get-ChildItem "$env:USERPROFILE\.claude\skills" -Directory | Measure-Object
```

Kỳ vọng: 24 thư mục, trong đó `agent-skills`, `caveman`, `i-have-adhd`, `impeccable`, `ponytail` là junction về `C:\Users\halal\.claude\agent-tools\src`.

Nếu thiếu, tạo junction thay vì copy:

```powershell
New-Item -ItemType Junction -Path "$env:USERPROFILE\.claude\skills\i-have-adhd" -Target "$env:USERPROFILE\.agents\skills\i-have-adhd"
```

Làm tương tự cho `caveman`, `ponytail`, `impeccable`, `graphify`, `agent-skills`.

### Bước 2, kiểm tra MCP

Chạy:

```powershell
claude mcp list
```

Kỳ vọng thấy `graphify` ở trạng thái Connected. Nếu thiếu `serena` hoặc `chrome-devtools`, thêm bằng lệnh sau, dùng đúng wrapper chung:

```powershell
claude mcp add --scope user serena -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" serena
claude mcp add --scope user chrome-devtools -- pwsh -NoProfile -ExecutionPolicy Bypass -File "C:\Users\halal\.codex\tooling\bin\mcp.ps1" chrome-devtools
```

Không dùng lệnh khởi động riêng, không trỏ thẳng vào `serena.exe`.

### Bước 3, Notion

Claude đã có connector `claude.ai Notion` ở tầng tài khoản. Không cấu hình lại. Notion của PrintWork sẽ chuyển sang workspace riêng; khi có, dùng connector đó và chỉ đọc.

## Việc Claude không được làm

1. Không sửa `C:\Users\halal\.codex\tooling\bin\mcp.ps1`. File này dùng chung cho mọi project.
2. Không sửa `C:\Users\halal\.codex\config.toml`.
3. Không xóa hoặc ghi đè junction trong `~/.claude/skills`.
4. Không xóa skill trong `~/.agents/skills`. Đó là kho chuẩn của cả ba client.
5. Không tạo lại integration Notion, không đổi token.
6. Không chạy `dsh plugin` hoặc sửa profile DSH.

## Kiểm chứng sau khi Claude xong

| Kiểm tra | Lệnh | Đạt khi |
| --- | --- | --- |
| Skill | đếm thư mục `~/.claude/skills` | ít nhất 24, có 5 junction đúng đích |
| MCP | `claude mcp list` | graphify Connected, serena và chrome-devtools có mặt |
| Không phá project khác | mở Trường Thịnh Website, chạy verify của project đó | kết quả như trước 2026-10-28 |

## Rollback

- Xóa junction sai bằng `Remove-Item` trên junction, không dùng `-Recurse` vào đích.
- Gỡ MCP vừa thêm bằng `claude mcp remove <name>`.
- Khôi phục wrapper và config từ file `.bak-20261028` nếu cần.

## Chú giải thuật ngữ

- **junction**: liên kết thư mục trên Windows, trỏ tới thư mục gốc mà không copy nội dung.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **skill**: gói hướng dẫn Markdown mà agent nạp khi cần.
- **wrapper**: script trung gian chuẩn bị môi trường rồi gọi công cụ thật.
