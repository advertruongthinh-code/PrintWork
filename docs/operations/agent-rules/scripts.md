# Scripts map

Path đều relative repository root. Dùng entrypoint bên dưới; helper không gọi trực tiếp nếu không phải approved tooling repair.

## Ownership

- Rule chọn trigger, boundary và fallback; entrypoint, Git hook, watcher và launcher chạy mechanics.
- Graphify hook, watcher và wrapper tự refresh structural graph. Normal task chỉ query wrapper.
- Serena launcher và watcher tự sync language. `-Apply` là repair hoặc bootstrap action, không là bước sau mỗi edit.

## Entrypoint

| Nhu cầu | Entrypoint | Boundary |
| --- | --- | --- |
| Bootstrap | `pwsh -File scripts/tooling/bootstrap.ps1` | Kiểm tra global stack; không cài fallback project-local. |
| Full verification | `pwsh -File scripts/tooling/verify.ps1` | Test policy, lifecycle và doctor. |
| MCP health | `pwsh -File scripts/tooling/doctor.ps1 -Mcp` | Diagnose setup hoặc MCP issue. |
| Update report | `pwsh -File scripts/tooling/check-updates.ps1 -Online` | Notify-only; không install. |
| Graphify query | `& ".\scripts\tooling\invoke-graphify.ps1" query|path|explain ...` | Mandatory freshness boundary. |
| Graphify hook | `pwsh -File scripts/tooling/graphify-git-hooks.ps1 -Action status` | Diagnose hoặc approved repair. |
| Graphify watcher | `pwsh -File scripts/tooling/watch-graphify.ps1` | Optional monitoring, không là bước mỗi task. |
| Serena language | `pwsh -File scripts/tooling/sync-serena-languages.ps1 -Check|-Apply|-Watch` | Watcher sở hữu normal sync; `-Apply` dùng khi bootstrap hoặc repair. |

## Helper và test

- Helper: `common.ps1`, `graphify-freshness.ps1`, `graphify-semantic-status.py`, `serena_sync.py`, `serena_mcp_smoke.py` và `serena-language-map.json`.
- Test fixture nằm trong **scripts/tooling/tests/**; runner chuẩn là **scripts/tooling/verify.ps1**.

## Chú giải thuật ngữ

- **entrypoint**: command hoặc script agent được phép gọi trực tiếp.
- **helper**: script phục vụ entrypoint khác, không phải public command.
- **notify-only**: chỉ báo thông tin, không tự cài update.
