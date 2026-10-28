# Vận hành tooling

Tooling dùng chung ở user-global, repo chỉ giữ cấu hình mỏng.

## Thành phần

| Thành phần | Vị trí | Version |
| --- | --- | --- |
| Wrapper MCP | `C:\Users\halal\.codex\tooling\bin\mcp.ps1` | dùng chung |
| Graphify Cloud | `mcp__graphify-cloud__*` qua `mcp-remote` | hosted |
| Graphify Local | `mcp__graphify__*`, wrapper tham số `graphify` | 0.9.97 |
| Serena | wrapper tham số `serena` | 2.1.0 |
| chrome-devtools | wrapper tham số `chrome-devtools` | 1.12.0 |
| Kho skill | `C:\Users\halal\.agents\skills` | 66 skill |
| Agent Skills | `addyosmani/agent-skills` trong kho skill | 25/25, 4 persona |
| EGM | `C:\Users\halal\.agents\vendor\elephant-goldfish-model`, plugin ở Claude và Codex | 0.1.0, 7 skill |
| Python tooling | `C:\Users\halal\.codex\tooling\python` | dùng chung |
| Node tooling | `C:\Users\halal\.codex\tooling\node` | dùng chung |

## Lệnh trong repo

~~~powershell
pwsh -File scripts/tooling/bootstrap.ps1        # kiểm tra global stack, cài Git hooks, sync Serena
pwsh -File scripts/tooling/verify.ps1           # gate bắt buộc, phải exit 0
pwsh -File scripts/tooling/doctor.ps1 -Mcp      # health check kèm handshake MCP
& .\scripts\tooling\invoke-graphify.ps1 query "câu hỏi"   # local graph; tự update
pwsh -File scripts/tooling/sync-serena-languages.ps1 -Apply
~~~

## Hai nguồn Graphify

- Cloud là nguồn đầu tiên cho graph-modeled; index theo push, không thấy uncommitted. Owner có thể chỉ định local hoặc cloud.
- Local là fallback khi cloud lỗi, lệch, thiếu tool, hoặc owner chỉ định local; chạy `graphify update` trước query, không dựa vào `fingerprint.txt`.
- DSH có `mcp__graphify__*` (local) và `mcp__graphify-cloud__*` (cloud). Codex và Claude dùng `graphify` local, `graphify-cloud` cloud.
- DSH cloud chạy qua `scripts/tooling/graphify_protocol_proxy.py`, pin handshake 2025-06-18; tool call đã chạy. Log ở `.tooling/logs/graphify-protocol-proxy.log`.
- Wrapper `scripts/tooling/graphify-cloud-mcp.ps1` giữ làm fallback chẩn đoán, không phải đường chính.
- Codex đã có `graphify`, `graphify-cloud`, `serena`, `chrome-devtools`; cloud dùng OAuth.
- Chi tiết fallback và routing ở [agent-playbook](agent-playbook.md).

## EGM

Cài ở ba nơi. Bắt buộc cài nguyên plugin, không copy riêng `skills/`, vì skill đọc `agents/` và `resources/document_standards/` lúc chạy.

| Client | Cách | Trạng thái hỗ trợ |
| --- | --- | --- |
| Claude | `claude plugin marketplace add google/elephant-goldfish-model` rồi `claude plugin install egm@egm` | upstream xác nhận qua test end-to-end |
| Codex | `codex plugin marketplace add ...` rồi `codex plugin add egm@egm` | upstream xác nhận, nhưng không có persona đặt tên; skill phải spawn subagent tổng quát và bảo nó đọc file persona |
| DSH | junction 7 thư mục `egm-*` từ `~\.agents\vendor\elephant-goldfish-model` vào `~\.agents\skills` | ngoài danh sách hỗ trợ, chưa kiểm chứng end-to-end |

Đường dẫn artifact: dòng `EGM artifact directory: .dev/egm` trong `AGENTS.md`. Brief, draft và báo cáo review ghi vào đó, đã ignore.

Delegation: Goldfish cần context sạch. Ở Claude là Agent tool; ở Codex là spawn/wait native; ở DSH là tool subagent. Không có subagent thì dừng, không rà trong cùng context.

Lệnh dùng: `egm-brainstorm`, `egm-draft`, `egm-review`, `egm-resolve`, `egm-bootstrap`, `egm-drift-report`, `egm-review-loop`.

Đầu ra đã duyệt nằm ở `docs/designs/`, ghi vào SITEMAP.

Ba điểm phải kiểm chứng trước khi tin EGM ở DSH: tạo được subagent, đọc được file persona, và ghi đúng artifact directory.

## Quy tắc

- Không cài thêm runtime hay MCP theo project. Sửa file global phải hỏi owner.
- `.serena/`, `.tooling/`, `graphify-out/`, `node_modules/` là generated, không commit.
- Git hooks do Graphify quản, chỉ giữ local graph; hook không cập nhật cloud.
- Local fallback phải chạy `graphify update` trước query; cloud không có local guard.
- Semantic extraction của Graphify chỉ chạy khi owner yêu cầu rõ.

## Rollback

Bản backup trước nuke ở `E:\PrintWork-backup\printwork-pre-nuke-20261028.tar.gz`. File global đã sửa có bản `.bak-20261028` cạnh file gốc.

## Chú giải thuật ngữ

- **cloud**: Graphify Cloud MCP, graph index trên snapshot GitHub.
- **fallback**: chuyển sang local khi cloud lỗi, lệch hoặc thiếu.
- **gate**: bước kiểm chứng bắt buộc.
- **generated state**: dữ liệu sinh ra từ tool, tạo lại được.
- **local**: Graphify OSS chạy trên working tree.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **structural graph**: đồ thị quan hệ cấu trúc của code và tài liệu.
