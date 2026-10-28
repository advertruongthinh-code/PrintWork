# Knowledge và discovery local

## Quyền sở hữu

- Từ 2026-10-28, theo chỉ dẫn owner, toàn bộ discovery, draft, task, priority, status, blocker, next action và evidence lưu local trong repository.
- docs/discovery/intent.md là brief discovery hiện hành; docs/STATE.md là snapshot ngắn.
- Spec đã xác nhận ở docs/specs/, ADR ở docs/decisions/, report ở docs/reports/. Working tree chưa commit không tự động là accepted Git history.

## Flow

1. Đọc STATE, biên bản intent và evidence local liên quan.
2. Phân biệt xác nhận của owner, hypothesis và unknown; ghi nguồn/ngày cho xác nhận mới.
3. Khi owner chọn tiếp tục discovery, dùng interview-me, hỏi từng câu. Bàn giao không tự động cho phép thi hành interview hoặc implementation.
4. Chỉ tạo product spec sau khi owner xác nhận discovery summary và intent; giữ phần chưa quyết định là mở.
5. Cập nhật file local trước bàn giao; chỉ ghi hoàn thành khi có evidence phù hợp.

## Theo dõi công việc

- Dùng phần việc còn mở trong biên bản intent và next action trong STATE; chưa cần hệ thống Kanban riêng.
- Nếu cần work item riêng, dùng Markdown local và ghi mục tiêu, status, blocker, evidence, next action. Chỉ đánh dấu đang thực hiện khi owner chọn bắt đầu.
- Task từ 200 LOC source/test viết tay chưa có work item: nêu estimate và đề xuất work item local trước implementation. Không tính generated, vendor, lockfile, formatting-only hoặc Markdown.
- Không tuyên bố đã khôi phục nội dung discovery cũ khi chưa có bản local.

## Chú giải thuật ngữ

- **hypothesis**: giả thuyết cần kiểm chứng, chưa phải requirement đã duyệt.
- **work item**: mục công việc có trạng thái và bước tiếp theo.
- **LOC**: số dòng source hoặc test viết tay bị thêm, sửa hoặc xóa.
