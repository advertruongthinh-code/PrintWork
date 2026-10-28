---
title: Kiểm chứng migration Global Agent Stack + Project Portable
date: 2026-08-09
category: verification
related_specs: []
related_decisions: []
---

# Kiểm chứng migration Global Agent Stack + Project Portable

## Mục đích

Kiểm chứng việc chuyển PrintWork từ project-local agent tooling sang user-global agent stack và project-portable policy/tooling, đồng thời bảo vệ thay đổi chưa commit của owner.

## Phạm vi đã áp dụng

- Reuse Python, Serena, Graphify, Chrome DevTools MCP, skill và Sol Advisor plugin/adapters ở user-global scope.
- Repository chỉ giữ **AGENTS.md**, version manifest, Codex inheritance note, Serena project config, Graphify ignore/hook/watcher, VS Code tasks, wrapper, test, bootstrap, doctor, update check và runbook.
- Không giữ local skills, local MCP paths, local runtime, local Codex lifecycle hooks, local persona hoặc local Sol Advisor adapter.
- Không giữ Playwright/Wrangler vì repository chưa có browser test hoặc Cloudflare workload chứng minh nhu cầu.
- Graphify chỉ chạy structural update. Semantic extraction không chạy.

## Backup và retirement

Backup hoàn tất trước khi retire tại:

**C:\Users\halal\.codex\tooling\backups\printwork-stack-20260809T100920Z\backup-status.json**

Manifest ghi nhận 12 nhóm, gồm **.agents**, **.codex**, **scripts/tooling**, package/pnpm metadata, **tooling.lock.json**, **.serena**, Git config/hooks và 6,091,319,782 byte legacy **.tooling** state. Patch owner có SHA-256:

**F73FE2A1A4CF5FCF7D38E93942C85F4EAB00379E03393E05063A1CE1476CE154**

Legacy active payload được move có thể phục hồi tới:

**E:\PrintWork-retired\printwork-stack-20260809T100920Z**

Không xoá payload này trong migration.

## Lỗi đã gặp và cách sửa

| Vị trí | Nguyên nhân | Cách sửa | Kết quả |
| --- | --- | --- | --- |
| Serena health-check | Wrapper chưa nạp **SERENA_HOME**, Node runtime và uv runtime user-global vào PATH. | Thêm helper path portable trong **scripts/tooling/common.ps1** và dùng nó trước sync/doctor. | Serena health-check PASS. |
| User-global runtime | uv/uvx chưa tồn tại ở global stack. | Tải archive uv 0.12.3 từ URL pin trong legacy lock, verify SHA-256 archive **b23350c79e8ad0192b8124af13a0f17e8d4e4549524785e1aef389ae5a06990e**, rồi đặt đúng một bản ở user-global. | uv và uvx 0.12.3 hoạt động; không tạo runtime project-local. |
| Global Serena MCP | Wrapper MCP global chỉ có **SERENA_HOME**, thiếu Node/uv runtime path nên LSP có thể không khởi động. | Backup wrapper trước khi sửa, thêm discovery Node/uv global và chạy Serena sync với health-check. | Mô phỏng environment MCP và Serena health-check PASS. |
| Graphify semantic status | Windows console encoding không in được Unicode JSON ổn định. | Cấu hình UTF-8 output trong helper Python. | Status báo pending, không trigger semantic extraction. |
| Verification runner | StrictMode đọc **$LASTEXITCODE** chưa được PowerShell child script thiết lập; sau đó splat switch **-Mcp** không hợp lệ. | Dùng PowerShell success status **$?**, gọi doctor switch trực tiếp và thêm regression test. | Full verification PASS. |

Backup wrapper MCP trước sửa:

**C:\Users\halal\.codex\tooling\backups\printwork-stack-20260809T100920Z\global-repair\mcp.ps1.before-global-runtime-path-repair**

Archive uv đã verify được giữ tại:

**C:\Users\halal\.codex\tooling\backups\uv-0.12.3-archive-20260809T173700Z**

## Evidence kiểm chứng

| Kiểm tra | Kết quả |
| --- | --- |
| Structural Graphify query | PASS; structural graph fresh. Semantic file chỉ được báo pending, không extract. |
| Serena sync | PASS; languages: Python, PowerShell, JSON, TOML, Markdown; health-check exit 0. |
| Bootstrap | PASS; chỉ dùng global dependency, Graphify hooks đã cài. |
| Full verification | PASS: project layout, Graphify policy, Serena lifecycle và verify runner. |
| Doctor -Mcp | PASS: global Python/Serena/Graphify/uv, inheritance, không có Codex lifecycle hooks, không có local skills, global MCP context/runtime path và Graphify Git hooks. |
| Git-hook status | PASS: post-commit, post-checkout và merge driver đều installed. |
| Patch bảo toàn | PASS; SHA-256 hiện tại trùng SHA-256 trước migration. |
| Markdown policy | PASS; tất cả Markdown hiện có đều có phần Chú giải thuật ngữ. |

## Bổ sung documentation consistency

- STATE chỉ giữ snapshot ngắn; trạng thái công việc chi tiết sống trong repository.
- STATE ghi rõ các thay đổi migration/docs còn ở working tree, chưa phải accepted Git history.
- Sol Advisor runbook phản ánh saved user-scope settings: routine Luna/Max, high-complexity Terra/Max, read-only advisor Sol/Ultra và app-task lane Luna/Max tách riêng; active saved profile vẫn neo vào TruongThinh, không phải PrintWork profile.
- Report được flatten trực tiếp dưới **docs/reports/**; test project layout chỉ chặn nested report folder.
- Các module **docs/operations/agent-rules/** là policy hiện hành riêng cho PrintWork và được đưa vào evidence này.

## Rollback

1. Dừng watcher/MCP local đang chạy; không xoá state chưa kiểm tra.
2. Đọc **backup-status.json** để chọn đúng payload cần khôi phục.
3. Khôi phục từng thành phần từ backup hoặc **E:\PrintWork-retired\printwork-stack-20260809T100920Z**, không copy toàn bộ legacy stack mù quáng.
4. Nếu rollback global MCP wrapper, dùng bản trong **global-repair**; nếu rollback uv global, dùng archive đã verify.
5. Chạy **scripts/tooling/bootstrap.ps1**, **scripts/tooling/verify.ps1** và **scripts/tooling/doctor.ps1 -Mcp** sau rollback.

## Giới hạn còn lại

- Không tạo Sol Advisor profile riêng cho PrintWork; việc đó cần preview và exact confirmation token riêng.
- Không chạy Graphify semantic index.
- Discovery vẫn chờ owner xác nhận intent; biên bản local ở docs/discovery/intent.md.

## Chú giải thuật ngữ

- **inheritance**: cấu hình project nhận từ phạm vi user-global.
- **legacy**: thành phần của mô hình cũ được giữ để rollback.
- **LSP**: Language Server Protocol, dịch vụ hiểu mã cho editor/tác nhân.
- **regression test**: test ngăn lỗi đã sửa quay trở lại.
