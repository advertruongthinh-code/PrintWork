# Core rule

Luật nền cho mọi phiên. Quyền hạn chi tiết ở [AGENTS.md](../../AGENTS.md). Rule chuyên đề: [workflow](workflow.md), [quality](quality.md).

## Domain chưa chốt

| Nguồn | Nội dung |
| --- | --- |
| README, AGENTS.md | đồ gỗ nội thất dạng tấm |
| card discovery tại `E:\PrintWork-backup\notion-export-20261028\05-discovery-card.md` | hệ thống lệnh sản xuất cho in ấn, m² lý thuyết, archive, dashboard |

Không tự chọn một bên. Không viết spec, PRD, code hay ADR sản phẩm cho tới khi owner xác nhận.

## Ranh giới

1. Chỉ sửa trong `E:\PrintWork`. Việc ngoài repo cần owner duyệt từng lần.
2. Không thêm runtime, skill, MCP hay persona theo project.
3. Không nối Notion khi chưa có workspace do owner tạo.
4. Không gọi agent hệ khác thay owner.
5. Không gửi dữ liệu project ra ngoài máy.

## STATE

- [STATE](../STATE.md) là snapshot: giai đoạn, việc đang làm, ràng buộc, blocker, next action.
- Cập nhật khi trạng thái, kiểm chứng hoặc blocker thật sự đổi.
- STATE không thay spec hay evidence. Khi mâu thuẫn, evidence trong repo thắng.

## Phản hồi

- Trạng thái hoặc next action lên đầu.
- Việc nhiều bước đánh số, tối đa 5 bước, mỗi bước kèm điều kiện đạt.
- Kết thúc bằng một next action dưới 2 phút.
- Không trình bày suy đoán như fact.

## Chú giải thuật ngữ

- **domain**: miền sản phẩm cụ thể của PrintWork.
- **snapshot**: ảnh trạng thái ngắn tại một thời điểm.
- **stale**: đã cũ, không còn khớp evidence.
