# Backlog

Nguồn công việc local. Mỗi dòng một việc, không mô tả dài. Việc lớn hơn 200 dòng viết tay thì tách plan theo [workflow rule](../rules/workflow.md).

| ID | Việc | Loại | Ưu tiên | Trạng thái | Next action |
| --- | --- | --- | --- | --- | --- |
| PW-001 | Chốt domain sản phẩm: in ấn hay đồ gỗ nội thất | decision | P0 | doing | owner trả lời một câu |
| PW-002 | Xóa thư mục rỗng `E:\PrintWork\ref` đang bị tiến trình giữ | cleanup | P0 | blocked | restart DSH rồi xóa |
| PW-003 | Quyết định giữ hay bỏ `scripts/tooling/` và thay bằng gate mới | infra | P1 | todo | owner chọn giữ hoặc thay |
| PW-004 | Claude chạy file bàn giao sau khi quota mở lại | setup | P2 | blocked | dán `docs/operations/claude-handoff.md` khi hết limit |
| PW-005 | Tạo workspace Notion riêng cho PrintWork | infra | P3 | todo | owner tạo workspace và cấp token |
| PW-006 | Rà lại `docs/archive/notion-export` thành nguồn finding chính thức | docs | P1 | todo | đọc 5 tệp, chốt phần nào là requirement |

## Trạng thái

- `todo`: chưa bắt đầu.
- `doing`: đang làm, phải có next action.
- `blocked`: chờ owner hoặc chờ điều kiện ngoài.
- `done`: có evidence, đã đóng.

## Chú giải thuật ngữ

- **backlog**: danh sách việc đang mở.
- **blocked**: không tiến được vì điều kiện bên ngoài.
- **work item**: một dòng công việc có trạng thái và next action.
