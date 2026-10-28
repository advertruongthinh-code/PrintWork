# Tài liệu PrintWork

Thư mục này là nguồn chuẩn được version-control cho kiến thức engineering đã được chấp nhận. Xem [STATE.md](STATE.md) để biết phase, constraint và next action.

## Cấu trúc

| Đường dẫn | Mục đích |
| --- | --- |
| **STATE.md** | Trạng thái ngắn, bám branch, giúp khôi phục phiên làm việc tiếp theo |
| **discovery/intent.md** | Biên bản intent, câu hỏi mở và hướng dẫn bàn giao giữa các agent |
| **notion-export/** | Bản xuất nội dung PrintWork từ Notion, lưu ngày 2026-10-28 trước khi archive |
| **specs/** | Living specification đã được chấp nhận cho thin slice |
| **decisions/** | Một Architecture Decision Record cho mỗi quyết định và một index |
| **reports/** | Tóm tắt research, verification, security hoặc incident có giá trị bền vững |
| **operations/** | Hướng dẫn vận hành developer và tooling ổn định |

Toàn bộ interview, draft, trạng thái công việc, ưu tiên và blocker lưu local theo yêu cầu owner ngày 2026-10-28. Phân biệt bản nháp discovery với spec đã xác nhận.

Dùng VS Code Markdown Preview để đọc các file này. Hiện không cần documentation server.

## Chú giải thuật ngữ

- **Architecture Decision Record (ADR)**: tài liệu ghi một quyết định kiến trúc độc lập.
- **living specification**: spec được cập nhật cùng thay đổi đã chấp nhận.
- **source of truth**: nơi có thẩm quyền cuối cùng cho một loại thông tin.
