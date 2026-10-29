# Tooling

## Overview

`scripts/tooling` là bộ script vận hành repository PrintWork: cài hook và đồng bộ ngôn ngữ Serena (`bootstrap.ps1`), kiểm tra môi trường (`doctor.ps1`), chạy gate (`verify.ps1`), theo dõi Graphify (cập nhật cấu trúc, độ mới, watcher, hook, MCP Cloud) và đồng bộ danh sách language server của Serena. Script chạy bằng PowerShell 7 và Python toàn cục; không có application code sản phẩm trong thư mục này.

## Interface

Các script PowerShell:

| File | Điểm vào | Vai trò |
| --- | --- | --- |
| `common.ps1` | `Get-ProjectRoot`, `Get-GlobalToolingRoot`, `Get-GlobalCodexRoot`, `Get-GlobalNodeRoot`, `Get-GlobalUvRoot`, `Get-GlobalPython`, `Get-SerenaExe`, `Get-GraphifyExe`, `Use-GlobalToolPath`, `Set-GitSafeDirectory`, `Initialize-ToolingState` | Thư viện dùng chung cho đường dẫn runtime, biến môi trường và thư mục trạng thái |
| `bootstrap.ps1` | `-SkipGitHooks`, `-SkipSerenaSync` | Cài Graphify Git hook, đồng bộ ngôn ngữ Serena, chạy `doctor.ps1 -Mcp` |
| `verify.ps1` | `-SkipMcp` | Gate của repo: chạy 5 script kiểm tra rồi `doctor.ps1` |
| `doctor.ps1` | `-Quick`, `-Mcp` | Kiểm tra runtime toàn cục, cấu hình Codex, manifest phiên bản, chính sách ngôn ngữ Serena, hook và handshake MCP |
| `check-updates.ps1` | `-Online` | Ghi báo cáo phiên bản vào `.tooling/state/update-check.json`; chỉ thông báo, không nâng cấp |
| `invoke-graphify.ps1` | `-Command query\|path\|explain`, `-Arguments` | Cập nhật graph cấu trúc, báo file chờ semantic, rồi gọi Graphify CLI |
| `watch-graphify.ps1` | Không tham số | Chạy `graphify watch` trên project root |
| `graphify-git-hooks.ps1` | `-Action install\|status\|uninstall` | Gọi `graphify hook <action>` trong project root |
| `graphify-freshness.ps1` | `Get-GraphifyStatePath`, `Get-GraphifyStructuralFingerprint`, `Get-StoredGraphifyFingerprint`, `Set-StoredGraphifyFingerprint`, `Test-GraphifyStructuralUpdateRequired`, `Invoke-GraphifyStructuralUpdate`, `Get-GraphifySemanticStatus` | Tính fingerprint, quyết định cập nhật, ghi log và đọc trạng thái semantic |
| `graphify-cloud-mcp.ps1` | `-Log` | Khởi chạy `mcp-remote` tới Graphify Cloud qua Node, fallback `npx mcp-remote@0.15.2` |
| `sync-serena-languages.ps1` | `-Check`, `-Apply`, `-Watch`, `-SkipHealthCheck` | Chuyển tham số sang `serena_sync.py` |

Các script Python:

| File | Điểm vào | Vai trò |
| --- | --- | --- |
| `serena_sync.py` | `main`, `synchronize`, `scan_languages`, `run_health_check`, `watch`, `gitignore_spec`, `load_json` | Quét ngôn ngữ theo chính sách, ghi `.serena/project.yml`, chạy health check và watcher |
| `graphify-semantic-status.py` | `main` | Gọi `graphify.detect.detect_incremental` với `kind="semantic"` và in JSON các file chờ xử lý |
| `graphify_mcp_smoke.py` | `main`, `run` | Khởi tạo MCP Graphify qua `mcp.ps1 graphify`, yêu cầu tool `graph_stats` |
| `serena_mcp_smoke.py` | `main`, `run` | Khởi tạo MCP Serena qua `mcp.ps1 serena` và in tên server, số tool |
| `graphify_protocol_proxy.py` | `Proxy`, `main` | Proxy stdio MCP ghim giao thức `2025-06-18`, chuyển tiếp tool call tới `mcp-remote` |

Dữ liệu và thư mục phụ:

- `serena-language-map.json` - chính sách ánh xạ phần mở rộng sang language server, thứ tự ưu tiên, thư mục loại trừ và phần mở rộng bỏ qua.
- `tests/` - 5 script kiểm tra do `verify.ps1` gọi tên; không có contract riêng trong thư mục này.

## Invariants

- `common.ps1` đặt `Set-StrictMode -Version Latest` và `$ErrorActionPreference = "Stop"` ngay khi được dot-source; mọi script hưởng cùng chế độ lỗi.
- Gốc tooling toàn cục là `$env:CODEX_GLOBAL_TOOLING_ROOT` nếu có, ngược lại `%USERPROFILE%\.codex\tooling`; `Get-GlobalNodeRoot`, `Get-GlobalUvRoot`, `Get-GlobalPython`, `Get-SerenaExe`, `Get-GraphifyExe` ném lỗi khi thiếu thư mục hoặc file thực thi.
- `verify.ps1` chạy đúng 5 bộ theo thứ tự `project-layout`, `graphify-policy`, `serena-lifecycle`, `graphify-protocol-proxy`, `verify-runner`; bộ nào không đạt thì dừng bằng `throw`, và chỉ exit 0 khi `doctor.ps1` cũng đạt.
- `doctor.ps1` tăng `$script:failures` cho mỗi mục `FAIL` và exit 1 nếu còn lỗi; `-Mcp` bổ sung kiểm tra nội dung `mcp.ps1`, handshake Serena/Graphify và trạng thái 4 hook `post-commit`, `post-checkout`, `post-merge`, `post-rewrite`.
- Fingerprint cấu trúc là SHA-256 của các dòng `relative|length|mtime_ticks` đã sắp xếp, bỏ qua các thư mục cấp một `.git`, `.tooling`, `.serena`, `graphify-out`, `node_modules`, `dist`, `build`, `coverage`, `playwright-report`, `test-results`.
- `Invoke-GraphifyStructuralUpdate` bỏ qua khi fingerprint chưa đổi; nếu file thay đổi trong lúc update thì trả `fresh = false` và yêu cầu chạy lại truy vấn; log ghi vào `.tooling/logs/graphify-structural-update.log`.
- Cập nhật Graphify ở đây chỉ là cấu trúc; semantic extraction là tùy chọn và được báo qua `Get-GraphifySemanticStatus`.
- `serena_sync.py` chọn khóa `language_servers` hay `languages` theo dataclass `ProjectConfig`, giữ nguyên định dạng YAML bằng `ruamel.yaml`, sao lưu trước khi ghi và thay file qua `os.replace`.
- Khi áp dụng thay đổi ngôn ngữ, `serena_sync.py` ghi `restart-required.json` và chạy health check với timeout 240 giây; watcher chỉ phản ứng với sự kiện `created`, `deleted`, `moved` và có debounce.
- `graphify_protocol_proxy.py` chỉ chấp nhận giao thức `2024-11-05`, `2025-03-26`, `2025-06-18`; `server/discover` và method lạ trả lỗi `-32601`; tool call được chuyển nguyên tới upstream.
- Hai smoke test thất bại nếu launcher không khởi tạo được MCP; `graphify_mcp_smoke.py` còn yêu cầu tool `graph_stats` xuất hiện trong `tools/list`.
- `check-updates.ps1` giữ chính sách `notify-only`: chỉ ghi báo cáo, không cài hay nâng cấp package.

## Side Effects

- Tạo và ghi trong `.tooling/logs`, `.tooling/state/graphify`, `.tooling/state/serena`: `fingerprint.txt`, `update-check.json`, `languages.json`, `restart-required.json`, log Graphify và log health check Serena.
- Ghi đè `.serena/project.yml` sau khi sao lưu vào `.tooling/state/serena/project-yml-backups`.
- Chạy tiến trình con: `graphify update`, `graphify watch`, `graphify hook`, `serena project health-check`, Python toàn cục và `node`.
- Đặt biến môi trường tiến trình `SERENA_HOME`, `SERENA_EXE`, `PYTHONUTF8`, `PATH` và các biến `GIT_CONFIG_*` cho `safe.directory`.
- `check-updates.ps1 -Online` gọi `git ls-remote <url> HEAD` cho từng repository trong `tooling-versions.json`.
- `graphify-cloud-mcp.ps1` và proxy mở kết nối Graphify Cloud qua `mcp-remote`, ghi log vào `E:\PrintWork\.tooling\logs\`.
- `Push-Location`/`Pop-Location` đổi thư mục hiện tại trong phạm vi script; `doctor.ps1` và `invoke-graphify.ps1` chạy lệnh trong project root.

## Verification

- Run: `pwsh -File scripts/tooling/verify.ps1`
- Chạy nhanh không kiểm tra MCP: `pwsh -File scripts/tooling/verify.ps1 -SkipMcp`
- Gate đạt khi exit 0; `doctor.ps1` trả 1 khi còn mục `FAIL`.

## Chú giải thuật ngữ

- **fingerprint**: băm SHA-256 của danh sách file kèm kích thước và mtime, dùng để biết graph cấu trúc đã lỗi thời hay chưa.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **graph cấu trúc**: dữ liệu Graphify từ phân tích tĩnh, không gồm semantic extraction.
- **MCP**: giao thức kết nối công cụ.
- **semantic extraction**: bước Graphify xử lý tài liệu, paper, ảnh, video; tùy chọn, không chạy trong gate.
- **smoke test**: kiểm tra khởi tạo tối thiểu của một MCP server.
