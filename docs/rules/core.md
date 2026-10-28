# Core rule

## Mục đích

File này là luật nền cho mọi tác vụ trong PrintWork. Rule chuyên đề nằm ở [workflow](workflow.md) và [quality](quality.md).

## Domain chưa chốt

Repo đang có hai mô tả xung đột:

| Nguồn | Nội dung |
| --- | --- |
| AGENTS.md | đồ gỗ nội thất dạng tấm |
| docs/archive/notion-export/05-discovery-card.md | hệ thống lệnh sản xuất cho in ấn, m² lý thuyết, archive, dashboard |

Không tự chọn một bên. Không viết spec, PRD, code hay ADR sản phẩm cho tới khi owner xác nhận domain.

## Ranh giới cứng

1. Chỉ sửa trong `E:\PrintWork`. Việc ngoài repo cần owner duyệt rõ từng lần.
2. Không thêm runtime, skill, MCP, persona theo project.
3. Không nối Notion; nội dung cũ đã xuất sang `docs/archive/notion-export/`.
4. Không deploy, publish hay tạo side effect ra ngoài máy.
5. Không đụng tới project khác trên cùng máy, kể cả khi sửa nhầm file global.

## STATE không stale

- [docs/STATE.md](../STATE.md) là snapshot ngắn: giai đoạn, việc đang làm, ràng buộc, blocker, next action.
- Cập nhật STATE chỉ khi trạng thái, kiểm chứng, blocker hoặc handoff thật sự đổi.
- STATE không thay spec, ADR hay report. Khi mâu thuẫn, evidence trong repo thắng.

## Viết và phản hồi

- Trả lời đặt trạng thái hoặc next action lên đầu. Việc nhiều bước thì đánh số, tối đa 5 bước.
- Mỗi phản hồi kết thúc bằng một next action làm được dưới 2 phút.
- Không trình bày suy đoán như fact. Thiếu evidence thì ghi là unknown.

## Chú giải thuật ngữ

- **blocker**: điều kiện chặn hoàn thành, phải nêu cụ thể.
- **domain**: miền sản phẩm cụ thể của PrintWork.
- **snapshot**: ảnh trạng thái ngắn tại một thời điểm.
- **stale**: đã cũ, không còn khớp evidence hiện tại.
