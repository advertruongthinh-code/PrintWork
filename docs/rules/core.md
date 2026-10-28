# Core rule

Luật nền cho mọi phiên. Quyền hạn chi tiết ở [AGENTS.md](../../AGENTS.md). Rule chuyên đề: [workflow](workflow.md), [quality](quality.md).

## Domain đã chốt

PrintWork là hệ thống lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Chi tiết nghiệp vụ ở [docs/domain.md](../domain.md).

Quy tắc: đọc phần domain liên quan trước khi bàn hoặc viết design. Không tự mở rộng scope ngoài `docs/domain.md`; đề xuất mở rộng phải được owner duyệt.

## Ranh giới

1. Chỉ sửa trong `E:\PrintWork`. Việc ngoài repo cần owner duyệt từng lần.
2. Không thêm runtime, skill, MCP hay persona theo project.
3. Không gọi agent hệ khác thay owner.
4. Không gửi dữ liệu project ra ngoài máy.
5. Không viết application code trước khi có design được owner duyệt.

## STATE

- [STATE](../STATE.md) là snapshot: giai đoạn, việc đang làm, ràng buộc, blocker, next action.
- Cập nhật khi trạng thái, kiểm chứng hoặc blocker thật sự đổi.
- STATE không thay design hay evidence. Khi mâu thuẫn, tài liệu đã duyệt thắng.

## Phản hồi

- Trạng thái hoặc next action lên đầu.
- Việc nhiều bước đánh số, tối đa 5 bước, mỗi bước kèm điều kiện đạt.
- Kết thúc bằng một next action dưới 2 phút.
- Không trình bày suy đoán như fact.

## Chú giải thuật ngữ

- **design**: tài liệu thiết kế được owner duyệt trước khi code.
- **domain**: miền sản phẩm và quy tắc nghiệp vụ.
- **snapshot**: ảnh trạng thái ngắn tại một thời điểm.
- **scope**: phạm vi sản phẩm được phép làm.
