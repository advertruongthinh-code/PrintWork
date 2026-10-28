# Biên bản intent và bàn giao discovery PrintWork

- Cập nhật: 2026-10-28.
- Trạng thái: discovery đang mở; chưa xác nhận kết thúc intent, chưa chuyển sang implementation.
- Mục đích: giúp AI agent tiếp nhận đúng mục tiêu, bằng chứng và điểm cần hỏi tiếp.
- Lưu trữ: toàn bộ công việc lưu local trong repository.

## Intent hiện có

PrintWork hướng tới plugin và ứng dụng hỗ trợ workflow thiết kế và sản xuất đồ gỗ nội thất dạng tấm. Định hướng đi từ SketchUp, Blender, 3ds Max và AI, qua CAD/CAM, đến CNC, BOM và báo giá.

Đây là định hướng miền bài toán trong AGENTS.md và Core rule, chưa phải cam kết triển khai mọi nền tảng hoặc công đoạn. Chưa đủ bằng chứng local để chốt người dùng đầu tiên, vấn đề ưu tiên, đầu vào/đầu ra cụ thể, kiến trúc hay thin slice đầu tiên.

Owner yêu cầu viết lại biên bản intent để bàn giao giữa các AI agent và lưu toàn bộ tại local. Yêu cầu này không đồng nghĩa intent sản phẩm đã được xác nhận hoặc được phép bắt đầu code.

## Bằng chứng và độ chắc chắn

| Nội dung | Bằng chứng | Cách agent tiếp nhận |
| --- | --- | --- |
| Dự án đang khám phá | Yêu cầu owner ngày 2026-10-28 | Không tự đóng discovery |
| Chưa có application code hoặc product spec đã chấp nhận | README và STATE trước phiên này; docs/specs/ chỉ có template | Tooling không chứng minh kiến trúc sản phẩm |
| Office flow và multi-file component đã chốt | Snapshot STATE ngày 2026-08-11 | Giữ mốc lịch sử; chưa có chi tiết local để kiểm chứng |
| Revision sau phát hành chưa quyết định | Snapshot STATE ngày 2026-08-11 | Không đưa cơ chế Revision vào requirement đã duyệt |
| Toàn bộ công việc lưu local trong repository | Chỉ dẫn trực tiếp của owner ngày 2026-10-28 | Áp dụng cho draft, task, trạng thái, blocker, evidence và handoff |

Chưa có bản sao local nội dung brief discovery cũ hoặc danh sách công việc cũ. Biên bản này chỉ giữ những gì đã xác nhận ở local. Không suy ra nội dung Office flow, cấu trúc component hoặc câu trả lời interview từ tên gọi.

ref/ hiện có cơ sở dữ liệu Access, test.prn, test.tpf và log. Phiên này chưa phân tích nội dung; sự tồn tại của file không biến chúng thành requirement hoặc acceptance evidence.

## Ranh giới bắt buộc

1. Không viết application code, PRD sản phẩm hoặc kế hoạch v1 đầy đủ trước khi owner xác nhận intent. Không tạo product spec chỉ vì đã có biên bản này.
2. Không tự chọn stack, kiến trúc, tích hợp nền tảng, định dạng trao đổi hoặc cơ chế Revision. Đề xuất phải được ghi là giả thuyết.
3. Không mang rule sản phẩm của repository khác vào PrintWork. Skill, MCP, runtime và persona dùng user-global scope; không dùng Codex lifecycle hooks.
4. Không yêu cầu công cụ hoặc card ngoài repository để tiếp tục task; mọi work item viết local.
5. Giữ thay đổi chưa commit không liên quan. Markdown và UI dùng tiếng Việt; code và identifier dùng English; không dùng emoji.

## Việc còn mở

Ưu tiên tiếp tục từ thay đổi sau phát hành, theo điểm dừng STATE cũ. Câu hỏi mở đầu đề xuất: **Khi dữ liệu đã phát hành cho sản xuất cần thay đổi, anh/chị muốn quy trình xử lý diễn ra thế nào?** Đây là câu hỏi đề xuất, chưa phải quyết định.

| Khoảng trống cần kiểm chứng | Nội dung cần ghi nhận |
| --- | --- |
| Chi tiết Office flow và multi-file component | Khôi phục từ owner hoặc tài liệu local được cung cấp; ghi nguồn/ngày |
| Người dùng và vấn đề ưu tiên | Ai làm công việc đầu tiên, bước nào khó khăn, ví dụ thực tế |
| Thin slice đầu tiên | Một luồng nhỏ, đầu vào/đầu ra và cách quan sát giá trị |
| Điều kiện kết thúc discovery | Owner xác nhận summary, phạm vi, phần loại trừ và câu hỏi còn mở |

STATE cũ ghi tối đa 5 câu còn lại nhưng không chứa nguyên văn. Không tuyên bố đã khôi phục đủ 5 câu. Khi owner chọn tiếp tục interview, hỏi từng câu và ghi câu trả lời trước khi chuyển câu tiếp theo.

## Quy trình tiếp quản

1. Đọc AGENTS.md, toàn bộ docs/STATE.md, Core rule, rule knowledge và biên bản này. Chỉ nạp thêm evidence liên quan trực tiếp.
2. Phân biệt xác nhận của owner, snapshot lịch sử, giả thuyết và unknown. Không dùng unknown làm nền implementation.
3. Khi có câu trả lời mới, cập nhật biên bản này với nguồn/ngày. STATE chỉ tóm tắt điểm dừng và next action.
4. Khi owner xác nhận kết thúc discovery, ghi xác nhận tại đây rồi mới chuyển nội dung đã duyệt thành spec trong docs/specs/. Chỉ ghi ADR khi có quyết định kiến trúc thực sự.
5. Bàn giao đường dẫn file, thay đổi, kiểm chứng, blocker và một hành động tiếp theo. Không tự commit hoặc coi working tree là accepted Git history.

Biên bản này giữ discovery và việc còn mở; STATE giữ snapshot; docs/operations/tooling.md giữ vận hành tooling; docs/reports/ giữ kiểm chứng. Không tạo hai bản brief cạnh tranh.

## Chú giải thuật ngữ

- **intent**: mục tiêu owner thực sự muốn đạt được, cần xác nhận trước khi thiết kế giải pháp.
- **discovery**: quá trình làm rõ người dùng, vấn đề, phạm vi và giá trị cần kiểm chứng.
- **Office flow**: tên luồng snapshot cũ ghi đã chốt; chưa có chi tiết local.
- **multi-file component**: tên nội dung snapshot cũ ghi đã chốt; chưa suy ra cấu trúc cụ thể.
- **Revision**: thay đổi sau phát hành; cơ chế xử lý hiện chưa quyết định.
- **thin slice**: một luồng nhỏ xuyên suốt tạo giá trị kiểm chứng được.
- **BOM**: bảng kê vật tư hoặc chi tiết.
- **CAD/CAM**: thiết kế và chuẩn bị sản xuất có hỗ trợ máy tính.
- **CNC**: máy gia công điều khiển số.
