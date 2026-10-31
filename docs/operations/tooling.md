# Vận hành tooling

Tooling dùng chung ở user-global; repo chỉ giữ cấu hình mỏng, policy và test.

## Thành phần

| Thành phần | Vị trí | Version |
| --- | --- | --- |
| Wrapper MCP | `C:\Users\halal\.codex\tooling\bin\mcp.ps1` | dùng chung; backup `mcp.ps1.bak-20261031` |
| Graphify local | MCP `graphify`, wrapper tham số `graphify` | 0.9.97 |
| Serena | MCP `serena`, `.serena/project.yml` theo từng repo | 2.1.0 |
| chrome-devtools | MCP `chrome-devtools` | 1.12.0 |
| Kho skill | `C:\Users\halal\.agents\skills` | 59 base, 7 EGM |
| Agent Skills | `addyosmani/agent-skills` trong kho skill | 0.6.13; commit `aeac41d` |
| Impeccable | skill và engine dùng chung | 4.8.0; engine 0.1.18 |
| EGM | `C:\Users\halal\.agents\vendor\elephant-goldfish-model`; plugin Claude và Codex | 0.1.0; 7 skill |
| Python tooling | `C:\Users\halal\.codex\tooling\python` | dùng chung |
| Node tooling | `C:\Users\halal\.codex\tooling\node` | dùng chung |

## Lệnh trong repo

```powershell
pwsh -File scripts/tooling/bootstrap.ps1
pwsh -File scripts/tooling/verify.ps1
pwsh -File scripts/tooling/doctor.ps1 -Mcp
pwsh -File scripts/tooling/invoke-graphify.ps1 query "<câu hỏi>"
pwsh -File scripts/tooling/sync-serena-languages.ps1 -Apply
```

`bootstrap.ps1` kiểm tra global stack, cài Git hook và đồng bộ Serena. `verify.ps1` là gate bắt buộc. `doctor.ps1 -Mcp` kiểm tra handshake thật.

## Graphify local

- Local Graphify là nguồn duy nhất cho khảo sát cấu trúc codebase.
- Wrapper `mcp.ps1` có khối watcher Graphify. Khi MCP `graphify` khởi động, wrapper bật `graphify watch` ẩn cho mỗi repo có `graphify-out/` hoặc `.graphifyignore`.
- Watcher ghi PID ở `graphify-out/.watch.pid`, chạy đến khi tắt máy. MCP tự nạp lại `graph.json`; graph thường trễ khoảng 30 giây sau khi lưu.
- Trước query, dùng `invoke-graphify.ps1 query` hoặc `graphify update`; không dựa vào `fingerprint.txt`.
- Semantic extraction là opt-in. Wrapper báo số file đang chờ semantic nhưng không tự chạy extraction.
- Git hooks do Graphify quản và chỉ giữ local graph.

Graphify Cloud đã bị gỡ khỏi `~/.claude.json` và `~/.codex/config.toml`. Backup của Codex là `~/.codex/config.toml.bak-20261031`. Không cài lại. File `scripts/tooling/graphify-cloud-mcp.ps1` và proxy protocol chỉ còn là mã chẩn đoán lịch sử; không đăng ký, không gọi.

## Serena

- `serena-language-map.json` là nguồn policy cho extension, thứ tự ưu tiên, thư mục loại trừ và extension bỏ qua.
- Policy phải bao phủ Rust (`.rs`) và C++ của Qt (`.c`, `.cc`, `.cpp`, `.cxx`, `.h`, `.hh`, `.hpp`, `.hxx`).
- `sync-serena-languages.ps1 -Apply` quét repo, sao lưu `.serena/project.yml`, ghi danh sách language server và chạy health check.
- Codex dùng context mặc định `codex`. Claude phải đăng ký Serena với `-Context claude-code`.
- Context `claude-code` không có `get_current_config`; kiểm bằng `find_symbol` và `get_diagnostics_for_file`.
- `.serena/project.yml` đang được Git theo dõi trong repo này. Khi sync thay file, kiểm diff và giữ thay đổi đúng phạm vi.

## Chrome DevTools

- Codex dùng wrapper `mcp.ps1`; wrapper chưa truyền `--headless`.
- Claude đăng ký thẳng Node với `--headless`, `--isolated`, `--no-usage-statistics`, `--no-performance-crux` và `--redact-network-headers`.
- Log Claude ở `C:\Users\halal\.codex\tooling\logs\chrome-devtools-mcp.log`.

## EGM

Cài ở ba nơi. Bắt buộc cài nguyên plugin, không copy riêng `skills/`, vì skill đọc `agents/` và `resources/document_standards/` lúc chạy.

| Client | Cách | Trạng thái hỗ trợ |
| --- | --- | --- |
| Claude | `claude plugin marketplace add google/elephant-goldfish-model` rồi `claude plugin install egm@egm` | plugin `egm@egm` 0.1.0 |
| Codex | `codex plugin marketplace add ...` rồi `codex plugin add egm@egm` | plugin 0.1.0; không có persona đặt tên |
| DSH | junction 7 thư mục `egm-*` từ `~\.agents\vendor\elephant-goldfish-model` vào `~\.agents\skills` | ngoài danh sách hỗ trợ, chưa kiểm chứng end-to-end |

Đường dẫn artifact là dòng `EGM artifact directory: .dev/egm` trong [AGENTS](../../AGENTS.md). Brief, draft và báo cáo review ghi vào `.dev/egm`; thư mục đã ignore.

Delegation: Goldfish cần context sạch. Ở Claude là Agent tool; ở Codex là spawn/wait native; ở DSH là tool subagent. Không có subagent thì dừng, không rà trong cùng context.

Đầu ra đã duyệt nằm ở `docs/designs/`, ghi vào SITEMAP.

## Skill và công cụ đã bỏ

- 59 skill base dùng junction từ `~/.agents/skills` vào `~/.claude/skills`; không copy nội dung.
- Claude đã dùng đủ 59/59 skill base và plugin EGM.
- Caveman chỉ còn skill. Không cài CLI `@caveman-ai/cli`, MCP `caveman`, `caveman-browse` hoặc `cavemem`.
- `caveman-learn` không dùng được phần `caveman mem`.
- Không gỡ khối watcher Graphify trong `mcp.ps1` nếu owner chưa yêu cầu.

## Quy tắc

- Không cài thêm runtime hoặc MCP theo project.
- Sửa file global phải hỏi owner.
- `.serena/`, `.tooling/`, `graphify-out/` và `node_modules/` là generated state.
- Không đưa dữ liệu project ra ngoài máy.

## Rollback

Bản backup trước nuke ở `E:\PrintWork-backup\printwork-pre-nuke-20261028.tar.gz`. Các file global đã sửa có bản `.bak-20261028`; wrapper và cấu hình Codex có thêm backup `.bak-20261031`.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc.
- **generated state**: dữ liệu sinh ra từ tool, tạo lại được.
- **junction**: liên kết thư mục trên Windows, trỏ tới thư mục gốc mà không copy nội dung.
- **local**: Graphify OSS chạy trên working tree.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **watch**: tiến trình nền cập nhật graph khi file thay đổi.
