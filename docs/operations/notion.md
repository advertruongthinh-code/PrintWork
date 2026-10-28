# Notion project PrintWork

Notion giữ queue và trạng thái công việc. Repo Git giữ domain, design, rule và evidence. Không chép nội dung đã duyệt sang Notion; chỉ link.

## Định danh

| Thành phần | ID hoặc URL |
| --- | --- |
| Database Projects | `3b533284-9a0e-804a-9947-d39b58ab97a5` |
| Project PrintWork | `40733284-9a0e-8178-b71c-e62c49504ec4` |
| Database Tasks của project | `40733284-9a0e-8142-a87f-f9523097f451` |
| Trang project | https://app.notion.com/p/PrintWork-407332849a0e8178b71ce62c49504ec4 |

## Truy cập

Agent dùng Notion API với token nội bộ trong biến môi trường `NOTION_TOKEN`. Không ghi token vào repo, không ghi vào tài liệu, không gửi ra ngoài.

- Header: `Authorization: Bearer <token>`, `Notion-Version: 2022-06-28`.
- Endpoint dùng: query database, tạo page, cập nhật page, đọc block.
- Giới hạn: 3 request mỗi giây với gói thường. Batch và phân trang thay vì gọi từng dòng.

## Task

Property của database Tasks: Name, Status, Agent, Priority, Evidence, Next action, Design, Due.

Trạng thái: `todo`, `doing`, `blocked`, `done`.

Quy tắc:

1. Việc dưới 200 dòng viết tay: một dòng task, không cần plan.
2. Việc từ 200 dòng: task phải chứa plan gồm bước và điều kiện đạt, hoặc link tới design.
3. `done` chỉ khi có Evidence trỏ tới commit hoặc file trong repo.
4. `doing` phải có Agent và Next action.
5. Agent không tự đổi trạng thái design hay phạm vi; chỉ cập nhật task.

## Một chiều

| Nội dung | Ở đâu |
| --- | --- |
| Domain, design, rule, evidence | Git |
| Việc, trạng thái, next action | Notion |
| Liên kết | Notion trỏ Git, không chép ngược |

Khi Notion không truy cập được, agent dừng nhận việc từ queue và chỉ làm việc owner giao trực tiếp.

## Chú giải thuật ngữ

- **queue**: hàng đợi công việc trên Notion.
- **task**: một dòng trong database Tasks của project.
- **evidence**: bằng chứng tái lập được, thường là commit hoặc file.
- **một chiều**: nội dung chỉ đi từ Notion sang Git khi đã được duyệt, không chép ngược.
