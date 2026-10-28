# Vận hành tooling

| Thao tác | Lệnh hoặc đường dẫn |
| --- | --- |
| Bootstrap portable tooling | **scripts/tooling/bootstrap.ps1** |
| Health check + global MCP | **scripts/tooling/doctor.ps1 -Mcp** |
| Full verification | **scripts/tooling/verify.ps1** |
| Check upstream notify-only | **scripts/tooling/check-updates.ps1 -Online** |
| Đồng bộ Serena language | **scripts/tooling/sync-serena-languages.ps1 -Apply** |
| Graphify query/path/explain | **scripts/tooling/invoke-graphify.ps1** |
| Cài hoặc xem Graphify Git hooks | **scripts/tooling/graphify-git-hooks.ps1 -Action install** hoặc **-Action status** |
| Chạy Graphify watcher | **scripts/tooling/watch-graphify.ps1** |
| VS Code background watch | task **Tooling: Watch** trong **.vscode/tasks.json** |

## Quy tắc vận hành

- Bootstrap kiểm tra global dependency, cài Git hooks và sync Serena; nó không cài fallback project-local.
- Gọi Graphify CLI qua wrapper để wrapper refresh structural graph một lần khi stale và chặn query nếu refresh thất bại.
- Không có script semantic extraction. Semantic work chỉ bắt đầu sau yêu cầu rõ của owner và phải dùng **gpt-5.6-luna** / effort **max**.
- Check-updates chỉ ghi kết quả notify-only vào **.tooling/state/**; không tự nâng cấp dependency.
- **.tooling/**, **.serena/** và Graphify output là state theo máy hoặc generated state, không commit.
- Hook Git, watcher, wrapper và launcher sở hữu normal mechanics. Không chạy lặp lại hook hoặc watcher sau mỗi edit; chỉ dùng fallback khi tool báo lỗi, bị blocked hoặc owner yêu cầu rõ.
- VS Code task **Tooling: Watch** là entrypoint background chuẩn cho Graphify watcher và Serena language sync.

## Rollback

Backup timestamp được tạo trước khi retire legacy stack. Khi rollback, đóng watcher/MCP local trước, đọc report migration, rồi chỉ khôi phục đúng thành phần cần thiết từ backup; không copy lại toàn bộ legacy stack một cách mù quáng.

## Chú giải thuật ngữ

- **generated state**: dữ liệu sinh ra từ công cụ và có thể tạo lại.
- **notify-only**: chỉ thông báo thay đổi, không tự thực hiện update.
- **stale**: dữ liệu không còn khớp fingerprint hiện tại.
