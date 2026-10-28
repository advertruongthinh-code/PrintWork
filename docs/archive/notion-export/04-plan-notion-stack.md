# Plan: chuẩn hóa Notion và agent stack

- Nguồn: Notion page 40733284-9a0e-8116-a5e1-ca69e7485138
- Xuất ngày: 2026-10-28
- Số block gốc: 46

---

## Thuộc tính Notion

| Trường | Giá trị |
| --- | --- |
| Done criteria | Ba agent cùng thấy ba MCP. Skill một nguồn. Notion có plan và task track được. |
| Owner | Owner |
| Agent | DSH |
| Project | 40733284-9a0e-81bb-a0ad-fe6a12bddf86 |
| Status | draft |
| Name | Plan: chuẩn hóa Notion và agent stack |

Bối cảnh: plan này do agent DSH tạo ngày 2026-10-28 từ hội thoại với owner. Repo PrintWork, nhánh main. Spec chưa có, sẽ tạo trong docs/specs sau khi discovery kết thúc. Ràng buộc đang hiệu lực: tri thức lưu local, Notion chỉ giữ queue và tiến độ; không dùng EGM; hướng A cho agent stack.

## Mục tiêu

Human thấy tiến độ từng bước trên Notion. Agent chạy được MCP và skill ở Claude, Codex và DSH. Git giữ spec, rule và evidence. Mỗi bước có trạng thái, người phụ trách và bằng chứng đọc được bằng máy.

## Phạm vi

- Tạo Plans và Tasks đúng schema, có view cho human.
- Một script notion.ps1 làm giao diện chung cho ba agent.
- Đăng ký MCP graphify, serena, chrome-devtools ở ba client.
- Gom skill về một nguồn, junction sang hai chỗ còn lại.
- Gate trong verify.ps1 chặn việc doing thiếu agent hoặc done thiếu evidence.
## Ngoài phạm vi

- Chốt domain sản phẩm, in ấn hay đồ gỗ nội thất.
- Application code, product spec, PRD hoặc kế hoạch v1.
- Nâng Graphify lên 0.9.97 hoặc Serena lên 2.1.0.
## Estimate

Khoảng 400 đến 600 dòng PowerShell và Markdown viết tay. Hai lô, khoảng hai phiên làm việc. Không có application code. File sinh tự động không tính.

## Lô A: Notion track được

Mục tiêu lô: human thấy bảng tiến độ thật, agent ghi trạng thái qua script.

- [ ] B1 Thêm vào Tasks bốn property Plan, Agent, Evidence, Next action; tạo sáu row B1 đến B6 gắn quan hệ tới plan này; tạo view Now, Next, Blocked. Đạt: mỗi row có status, view đếm đúng số todo, doing, blocked, done.
- [ ] B2 Viết notion.ps1 với plan-get, tasks-list, claim, release, task-update. Đạt: claim ghi được comment và status; update ghi được evidence và next action; có cache cục bộ khi API lỗi.
- [ ] B3 Chạy thử một vòng trên chính plan này: claim B1, đóng B1 kèm evidence. Đạt: view chuyển trạng thái đúng, evidence mở được từ Notion.
Checkpoint A: Tasks có bốn property mới, sáu row gắn plan, view Board hiển thị đúng; vòng claim và đóng chạy được với một row thật.

## Lô B: MCP và skill ba client

Mục tiêu lô: ba client cùng thấy ba MCP và cùng bộ skill, có gate chứng minh.

- [ ] B4 Sửa wrapper Serena rồi đăng ký graphify, serena, chrome-devtools cho Claude, Codex và DSH. Đạt: cả ba cùng liệt kê ba server; gọi được một tool của graphify từ mỗi client.
- [ ] B5 Gom skill về một nguồn, junction sang hai chỗ còn lại, bỏ cờ disable-model-invocation của i-have-adhd. Đạt: ba client thấy cùng danh sách skill; i-have-adhd gọi được ở DSH.
- [ ] B6 Thêm gate vào verify.ps1. Đạt: verify fail khi doing thiếu agent hoặc done thiếu evidence; pass khi sáu row đều hợp lệ.
Checkpoint B: graphify chạy ở cả ba client; verify.ps1 pass; một chu kỳ trọn từ claim tới done có evidence trong Git.

## Rủi ro

- Token hết hạn hoặc bị thu hồi. Biện pháp: cache cục bộ giữ plan gần nhất, agent đọc cache khi API lỗi.
- Rate limit 3 request mỗi giây. Biện pháp: batch, phân trang 100, không gọi từng row.
- API không có khoá, agent ghi đè thay đổi của human. Biện pháp: claim bằng comment trước khi ghi, agent chỉ ghi năm ô được phép.
- Skill lệch giữa ba client. Biện pháp: một nguồn duy nhất cộng gate đếm số skill mỗi client.
- Serena wrapper đang hỏng, verify.ps1 FAIL tại serena-lifecycle.tests.ps1:23. Biện pháp: sửa wrapper trước B4, nếu không sửa được thì bỏ Serena khỏi phạm vi.
## Sổ việc

Mỗi mục là một câu owner chốt hoặc giao, kèm ngày. Append-only, không sửa mục đã ghi.

- [x] 2026-10-28 Owner chốt: bỏ Notion khỏi repo, tri thức lưu local. Đã xóa file và mọi liên kết.
- [x] 2026-10-28 Owner chốt: không dùng EGM.
- [x] 2026-10-28 Owner chốt: Notion giữ queue và tiến độ; Git giữ spec và rule.
- [x] 2026-10-28 Owner chốt: hướng A, một kho skill và ba client mỏng.
- [x] 2026-10-28 Owner chốt: dùng lại Notion cho human theo dõi; agent tạo plan trong Notion.
- [ ] 2026-10-28 Mở: domain sản phẩm là in ấn hay đồ gỗ nội thất, chưa chốt.
- [ ] 2026-10-28 Mở: chưa nuke project, chờ duyệt.
## Liên kết

- Repo: github.com/advertruongthinh-code/PrintWork.
- Git: docs/STATE.md, docs/discovery/intent.md, docs/operations/agent-rules/.
- Plan tham khảo về cách trình bày: trang Tải theo nấc của project Trường Thịnh Website.

## Chú giải thuật ngữ

- **export**: bản chép nội dung từ Notion sang Markdown local.
- **block**: đơn vị nội dung trong Notion, tương ứng một đoạn, mục hay checkbox.


