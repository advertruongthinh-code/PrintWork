# Workflow rule

## Queue và plan

- Queue nằm ở project PrintWork trên Notion, chi tiết trong [notion.md](../operations/notion.md). Agent nhận việc từ đó; khi Notion không truy cập được thì dừng queue, chỉ làm việc owner giao trực tiếp.

### Hai mức plan

| Mức | Điều kiện | Yêu cầu | Duyệt |
| --- | --- | --- | --- |
| 0 | Thay đổi nhỏ, dễ revert trong 5 phút, không đổi hợp đồng, không chạm vùng nhạy cảm | Mô tả ngắn trong task hoặc commit; làm thẳng và chạy gate | Không |
| 1 | Đổi hợp đồng (schema, REST/WS, đường dẫn file, config, queue), chạm vùng nhạy cảm, hoặc có bất định lớn / cần nhiều phiên | Plan rõ mục tiêu, trong/ngoài phạm vi, các bước kèm điều kiện đạt, rủi ro, cách kiểm, rollback | Owner duyệt trước |

Vùng nhạy cảm mặc định Mức 1: `auth` (AD/Kerberos), `schema/migration`, giao lệnh/WebSocket, publish hoặc sửa lệnh đã phát hành, backup/restore, cấu hình triển khai. Chỉ owner được hạ mức.

Design là trục riêng: chạm schema, hợp đồng, migration hoặc thêm tính năng mới phải có design được owner duyệt trước, rồi mới lập plan thực thi.

Replan khi: scope lớn hơn 20-30%, hợp đồng đổi, assumption sai, estimate vượt 1.5 lần, hoặc có dependency mới.

- Agent không tự đổi trạng thái plan sang approved.

## Quy trình Design

Vòng lặp chuẩn trước khi viết application code:

1. Làm rõ yêu cầu và đối chiếu [domain](../domain.md).
2. Viết bản draft (nháp tạm có thể đặt trong `.dev/`, đã gitignore).
3. Rà độc lập bằng subagent context sạch; không gộp rà trong cùng context tạo draft nếu cần phản biện độc lập.
4. Trình owner duyệt. Agent không tự chuyển design sang `approved`.
5. Lưu bản đã duyệt vào `docs/designs/<feature>.md` và cập nhật [SITEMAP](../designs/SITEMAP.md).
6. Chỉ sau bước 5 mới viết application code.

Quy tắc:

- Design đã duyệt nằm ở `docs/designs/`.
- Kiểm tra drift định kỳ hoặc khi sửa hợp đồng để đảm bảo code và design trong `docs/designs/` khớp nhau; nếu lệch phải báo và cập nhật trước hoặc cùng thay đổi.

## Chú giải thuật ngữ

- **design**: tài liệu thiết kế được owner duyệt trước khi code.
- **drift**: sai lệch giữa code đang chạy và tài liệu thiết kế đã duyệt.
- **mức plan**: cấp 0 hoặc 1 theo hậu quả, rủi ro và bất định.
- **plan**: danh sách bước và điều kiện đạt cho một việc trước khi thực thi.
- **rollback**: cách đưa trạng thái về trước thay đổi.
- **vùng nhạy cảm**: khu vực thay đổi mặc định cần lập plan và owner duyệt trước.
