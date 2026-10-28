# Core rule

## Phạm vi

- PrintWork tạo plugin và ứng dụng cho workflow thiết kế và sản xuất đồ gỗ nội thất dạng tấm, từ SketchUp, Blender, 3ds Max và AI; qua CAD/CAM; đến CNC, BOM và báo giá.
- Solo dev: ưu tiên diff nhỏ, reversible, dependency có sẵn, native platform và handoff có evidence.
- Chưa viết application code, PRD hoặc kế hoạch v1 đầy đủ trước khi discovery xác nhận intent.
- Không mang rule sản phẩm của repository khác vào PrintWork. Không thêm runtime, skill, MCP hoặc persona theo project; Agent Skills và reusable tooling dùng user-global scope.
- Không deploy, publish dữ liệu owner hoặc thực hiện external side effect nếu user chưa yêu cầu rõ.

## STATE không stale

- **docs/STATE.md** là snapshot ngắn: phase, active work, hard boundary, canonical link, verified blocker và next repository action. Nó không phải changelog hoặc toàn bộ discovery brief. Discovery và công việc lưu local.
- Trước plan hoặc implementation, đọc toàn bộ STATE. Chỉ cập nhật field và `Updated` khi behavior, verification, blocker hoặc handoff thật sự đổi.
- Bỏ item đã resolved; link spec, decision và report thay vì copy evidence.
- Nếu STATE mâu thuẫn hoặc nghi stale, repository evidence, test và accepted Git document thắng. Verify rồi sửa STATE; chưa đủ evidence thì ghi unknown.

## Viết và phản hồi

- Source code, identifier, comment, docstring, test name, developer-facing log, code example và pseudocode viết bằng English.
- Mọi Markdown project viết bằng tiếng Việt, giữ English technical term khi cần và kết thúc bằng phần **Chú giải thuật ngữ**. UI PrintWork viết bằng tiếng Việt.
- Không dùng emoji trong response, source, test, log, tài liệu, commit, issue hoặc card; dùng chữ thuần thay thế.
- Response đặt state hoặc next action đầu tiên. Work nhiều bước phải đánh số, mỗi bước bounded, tối đa 5; cuối nêu một next action làm được dưới 2 phút.
- Mơ hồ thật thì hỏi một câu ngắn. Không trình bày inference như fact.

## Chú giải thuật ngữ

- **canonical**: nguồn chuẩn dùng để quyết định nội dung đã được chấp nhận.
- **evidence**: bằng chứng có thể verify từ repository, test hoặc tool.
- **snapshot**: ảnh trạng thái ngắn tại một thời điểm.
- **stale**: đã cũ, không còn khớp evidence hiện tại.
