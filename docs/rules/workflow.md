# Workflow rule

## Agent stack dùng chung

Ba client dùng cùng một bộ tool, cấu hình ở user-global scope, không nằm trong repo:

| Thành phần | Đường dẫn hoặc cách dùng | Version |
| --- | --- | --- |
| Wrapper MCP | `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, tham số `graphify`, `serena`, `chrome-devtools` | file dùng chung |
| Graphify | MCP tool `mcp__graphify__*` ở DSH, `graphify` ở Codex và Claude | 0.9.97 |
| Serena | MCP tool `mcp__serena__*` | 2.1.0 |
| chrome-devtools | MCP tool `mcp__chrome-devtools__*` | 1.12.0 |
| Kho skill chuẩn | `C:\Users\halal\.agents\skills` | 58 skill |
| Claude, Codex | nhận skill qua junction tới kho chuẩn | — |

Không cài thêm runtime hay MCP riêng cho project. Không sửa file global khi chưa có lệnh rõ của owner.

## Khi nào dùng tool nào

1. Câu hỏi về cấu trúc, quan hệ file, blast radius: gọi Graphify trước.
2. Cần đúng symbol, reference, refactor: dùng Serena.
3. Cần kiểm tra UI thật trong Chrome: dùng chrome-devtools.
4. Việc chỉ đọc vài file đã biết đường dẫn: đọc trực tiếp, không gọi MCP.

## Plan và work item

- Việc dưới 200 dòng viết tay: một dòng trong [docs/work/backlog.md](../work/backlog.md), không tạo plan.
- Việc 200 đến 1000 dòng: plan ngắn, gồm mục tiêu, các bước có điều kiện đạt, checkpoint.
- Việc trên 1000 dòng, hoặc đổi schema, hoặc không revert được: plan đầy đủ, gồm bối cảnh, estimate, chia lô, rủi ro, sổ quyết định.
- Plan có thể nằm ở Notion khi owner mở workspace riêng, nhưng bản đã duyệt phải có trong repo.
- Agent không tự đổi trạng thái plan từ draft sang approved. Chỉ owner.

## Notion

Toàn bộ object PrintWork trên Notion đã archive ngày 2026-10-28. Bản xuất nằm ở [docs/archive/notion-export](../archive/notion-export/index.md). Không nối lại Notion nếu owner chưa tạo workspace riêng và cấp token mới.

## Chú giải thuật ngữ

- **blast radius**: phạm vi thành phần có thể bị ảnh hưởng bởi thay đổi.
- **junction**: liên kết thư mục trên Windows, không copy nội dung.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **plan**: tài liệu mô tả các bước và điều kiện đạt cho một việc lớn.
- **work item**: một dòng công việc có trạng thái và next action.
