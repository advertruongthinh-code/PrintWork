# PrintWork

PrintWork là workspace tooling-first cho plugin và ứng dụng hỗ trợ thiết kế, triển khai kỹ thuật và sản xuất đồ gỗ nội thất dạng tấm. Hiện chưa có application code hoặc product spec đã chấp nhận.

## Chạy trên máy Windows mới

Máy cần Git, Codex và user-global agent stack đã được quản lý. Repository không tự cài skill, MCP hoặc runtime.

~~~powershell
git clone <github-repository-url> PrintWork
cd PrintWork
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\bootstrap.ps1
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\verify.ps1
~~~

Bootstrap chỉ kiểm tra global stack, cài Graphify Git hooks chính thức và đồng bộ Serena language theo extension thực tế. Nếu global dependency thiếu, nó dừng với lỗi rõ ràng thay vì cài bản project-local.

## Terminal runbook

~~~powershell
# Kiểm tra toàn bộ portable tooling và global MCP
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\doctor.ps1 -Mcp

# Đồng bộ Serena sau khi thay đổi loại file trong project
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\sync-serena-languages.ps1 -Apply

# Truy vấn structural graph; không tạo semantic index
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\invoke-graphify.ps1 query "tooling architecture"

# Kiểm tra upstream theo chế độ notify-only
powershell -ExecutionPolicy Bypass -File .\scripts\tooling\check-updates.ps1 -Online
~~~

Trong VS Code, dùng task **Tooling Watch** để chạy Graphify watcher và Serena language watcher. Watcher chỉ chạy structural update; semantic extraction luôn cần yêu cầu rõ của owner.

## Tài liệu local

- [Trạng thái repository](docs/STATE.md)
- [Runbook tooling](docs/operations/tooling.md)
- [Biên bản intent và bàn giao discovery](docs/discovery/intent.md)

Toàn bộ discovery, draft, công việc, ưu tiên, blocker và evidence lưu local. Bản nháp chưa xác nhận không phải spec đã chấp nhận.

## Bắt đầu discovery

Đọc [biên bản intent](docs/discovery/intent.md). Khi owner tiếp tục interview, dùng **interview-me**, hỏi từng câu và ghi câu trả lời local. Chỉ tạo product spec sau khi owner xác nhận intent và thin slice đầu tiên.

## Chú giải thuật ngữ

- **agent stack**: tập công cụ và quy ước tác nhân dùng chung.
- **evidence**: bằng chứng có thể kiểm chứng lại.
- **semantic extraction**: trích xuất ngữ nghĩa bằng model; không phải structural update.
- **watcher**: tiến trình theo dõi thay đổi để kích hoạt cập nhật.
