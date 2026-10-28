# Trạng thái hiện tại

- Cập nhật: 2026-10-28.
- Giai đoạn: domain đã chốt, chuyển sang bước design.
- Domain: hệ thống lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Chi tiết ở [domain](domain.md).
- Application code: chưa bắt đầu. Chưa có design nào được duyệt.
- Ràng buộc: không viết code trước khi có design được owner duyệt.
- Design: [SITEMAP](designs/SITEMAP.md) hiện trống.
- Queue: project PrintWork trên Notion, [chi tiết](operations/notion.md). Task P0 đang mở là "Design đầu tiên: lệnh sản xuất và m² lý thuyết".
- EGM: đã cài cho Claude, Codex, DSH. Chưa chạy lần nào; ba điểm cần đo là tạo subagent, đọc file persona, ghi đúng `.dev/egm`.
- Agent stack: graphify 0.9.97, serena 2.1.0, chrome-devtools 1.12.0, wrapper `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, kho skill `C:\Users\halal\.agents\skills` 65 skill.
- Gate: `pwsh -File scripts/tooling/verify.ps1` exit 0.
- Quyết định còn mở: thay đổi sau phát hành, trạng thái hoặc note tại Workshop, phạm vi dashboard, Archive Viewer, cập nhật phiên bản, FQDN và TLS.
- Next action: chạy `egm-brainstorm` trong phiên mới cho task P0, rồi `egm-draft` và `egm-review` trước khi viết code.

## Chú giải thuật ngữ

- **design**: tài liệu thiết kế được owner duyệt trước khi code.
- **domain**: miền sản phẩm và quy tắc nghiệp vụ.
- **gate**: bước kiểm chứng bắt buộc.
- **queue**: hàng đợi công việc trên Notion.
