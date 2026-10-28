# Vận hành tooling

Tooling dùng chung ở user-global, repo chỉ giữ cấu hình mỏng.

## Thành phần

| Thành phần | Vị trí | Version |
| --- | --- | --- |
| Wrapper MCP | `C:\Users\halal\.codex\tooling\bin\mcp.ps1` | dùng chung |
| Graphify | wrapper tham số `graphify` | 0.9.97 |
| Serena | wrapper tham số `serena` | 2.1.0 |
| chrome-devtools | wrapper tham số `chrome-devtools` | 1.12.0 |
| Kho skill | `C:\Users\halal\.agents\skills` | 65 skill |
| EGM | `C:\Users\halal\.agents\vendor\elephant-goldfish-model`, plugin ở Claude và Codex | 0.1.0 |
| Python tooling | `C:\Users\halal\.codex\tooling\python` | dùng chung |
| Node tooling | `C:\Users\halal\.codex\tooling\node` | dùng chung |

## Lệnh trong repo

~~~powershell
pwsh -File scripts/tooling/bootstrap.ps1        # kiểm tra global stack, cài Git hooks, sync Serena
pwsh -File scripts/tooling/verify.ps1           # gate bắt buộc, phải exit 0
pwsh -File scripts/tooling/doctor.ps1 -Mcp      # health check kèm handshake MCP
& .\scripts\tooling\invoke-graphify.ps1 query "câu hỏi"   # truy vấn structural graph
pwsh -File scripts/tooling/sync-serena-languages.ps1 -Apply
~~~

## EGM

Cài ở ba nơi:

| Client | Cách | Đường dẫn |
| --- | --- | --- |
| Claude | plugin marketplace + plugin | `claude plugin install egm@egm` |
| Codex | plugin marketplace + plugin | `codex plugin add egm@egm` |
| DSH | skill junction từ vendor clone | `~\.agents\skills\egm-*` |

Lệnh dùng: `egm-brainstorm`, `egm-draft`, `egm-review`, `egm-resolve`, `egm-bootstrap`, `egm-drift-report`, `egm-review-loop`.

Đầu ra nằm ở `docs/designs/`. EGM cần subagent context sạch; nếu client không tạo được subagent thì dừng, không rà giả.

## Quy tắc

- Không cài thêm runtime hay MCP theo project. Sửa file global phải hỏi owner.
- `.serena/`, `.tooling/`, `graphify-out/`, `node_modules/` là generated, không commit.
- Git hooks do Graphify quản, không phải Codex lifecycle hooks.
- Semantic extraction của Graphify chỉ chạy khi owner yêu cầu rõ.

## Rollback

Bản backup trước nuke ở `E:\PrintWork-backup\printwork-pre-nuke-20261028.tar.gz`. File global đã sửa có bản `.bak-20261028` cạnh file gốc.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc.
- **generated state**: dữ liệu sinh ra từ tool, tạo lại được.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **structural graph**: đồ thị quan hệ cấu trúc của code và tài liệu.
