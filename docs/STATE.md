# Trạng thái hiện tại

- Cập nhật: 2026-10-28.
- Giai đoạn: product discovery đang mở; phiên này bàn giao intent, không kết thúc discovery.
- Application code: chưa bắt đầu; chưa có product spec hoặc ADR sản phẩm được chấp nhận.
- Công việc hiện tại: [Biên bản intent và bàn giao](discovery/intent.md) là nguồn discovery local; nội dung Notion đã xuất về [docs/notion-export](notion-export/index.md).
- Ràng buộc: không tạo application code, product PRD hoặc kế hoạch v1 đầy đủ trước khi owner xác nhận intent.
- Điểm dừng: snapshot 2026-08-11 ghi Office flow và multi-file component đã chốt; chi tiết chưa có bản local. Revision sau phát hành chưa quyết định.
- Mâu thuẫn chưa chốt: AGENTS.md mô tả sản phẩm cho đồ gỗ nội thất dạng tấm; card discovery xuất từ Notion mô tả hệ thống lệnh sản xuất cho in ấn. Cần owner xác nhận trước khi viết spec.
- Lưu trữ: toàn bộ discovery, draft, task, trạng thái và evidence lưu local trong repository. Object PrintWork trên Notion đã archive ngày 2026-10-28 sau khi xuất.
- Spec chuẩn: **docs/specs/**; ADR chuẩn: **docs/decisions/**; report: **docs/reports/**.
- Git: nhiều thay đổi chưa commit có trước phiên này; file local không tự động là accepted Git history.
- Evidence bàn giao: [Report chuyển sang local](reports/discovery-local-handoff.md).
- Blocker: thiếu chi tiết brief cũ để tái dựng đầy đủ; không chặn bàn giao hoặc hỏi tiếp owner.
- Tooling chia sẻ: graphify, serena và chrome-devtools đã mount ở Codex và DSH; skill dùng chung một kho `~/.agents/skills`, Codex và Claude nhận qua junction.
- Next action: owner chốt domain sản phẩm; sau đó chạy pha 1 của plan nuke (đóng băng, backup).

## Chú giải thuật ngữ

- **snapshot**: bản tóm tắt trạng thái tại một thời điểm.
- **intent**: mục tiêu owner muốn đạt được, chưa phải thiết kế giải pháp.
- **accepted Git history**: nội dung đã được chấp nhận và lưu trong lịch sử Git.
