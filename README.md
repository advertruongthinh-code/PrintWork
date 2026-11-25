# PrintWork

Hệ thống quản lý lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Điều phối viên tạo và phát hành lệnh; nhân viên in xem lệnh, mở đường dẫn file và cập nhật trạng thái; quản lý sản xuất giám sát và chốt báo cáo tháng.

## Trạng thái repository

- Phiên bản code đầu tiên (v0) đã được lưu trữ cố định tại Git tag `v0-legacy-2026-11-21` để chuẩn bị làm lại từ đầu trên nền các đặc tả (living specs) đã chốt.
- Repository GitHub này chỉ lưu: mã nguồn ứng dụng, hướng dẫn cài đặt/chạy, các living specs đã duyệt và bộ quy tắc/gate kiểm chứng. Backlog, quyết định nội bộ và trao đổi nhóm được quản lý trên Notion.

## Tài liệu chuẩn (Living Specs)

| Tài liệu | Nội dung |
| --- | --- |
| [docs/domain.md](docs/domain.md) | Nghiệp vụ, quy tắc m², phân quyền và ràng buộc hạ tầng |
| [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md) | Chỉ mục các tài liệu thiết kế đã duyệt |
| [docs/designs/printwork-v1-rebuild.md](docs/designs/printwork-v1-rebuild.md) | Thiết kế tổng thể PrintWork v1.0 (`approved`) |
| [docs/designs/lenh-san-xuat-va-bao-cao.md](docs/designs/lenh-san-xuat-va-bao-cao.md) | Đặc tả kiến trúc v0 lưu trữ (`superseded` bởi bản v1.0) |
| [VERSION](VERSION) | Nguồn phiên bản SemVer duy nhất cho server, bộ cài và manifest |
| [AGENTS.md](AGENTS.md) | Quy tắc vận hành và bản đồ SSoT cho AI agent |

## Bắt đầu và kiểm chứng

Yêu cầu tối thiểu: Git và PowerShell 7 (`pwsh`).

```powershell
git clone https://github.com/advertruongthinh-code/PrintWork.git PrintWork
cd PrintWork
git config core.hooksPath .githooks
pwsh -File scripts/tooling/verify.ps1
```

Sau mỗi đợt sửa client WPF, thực hiện các bước sau trên máy Windows:

1. Chạy `pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client`. Gate build Release, chạy xUnit, chụp giao diện Sáng/Tối và thao tác trên cửa sổ WPF bằng dữ liệu mô phỏng. Lỗi kiểm thử, cảnh báo binding trong các luồng tương tác hoặc thiếu ảnh bắt buộc làm gate trả mã lỗi.
2. Verifier độc lập dùng `impeccable` để đối chiếu ảnh với thiết kế đã duyệt. Mở ảnh ở thư mục được in sau dòng `Client QA evidence` và đọc `interactive/audit-report.txt`. Kiểm tra trực tiếp luồng vừa đổi nếu bộ kiểm thử chưa đi qua luồng đó.
3. Dùng `code-review-and-quality` để review diff, đối chiếu phát hiện với test và ghi kết quả review code, audit UI cùng đường dẫn ảnh vào thư mục của lượt chạy. Trả lỗi về author và chạy lại gate trên bản sửa trước khi kết thúc đợt.
4. Trước commit và push, chạy toàn bộ `pwsh -File scripts/tooling/verify.ps1`. Hook `.githooks/pre-push` chạy lại phần `Repo`. Có thể chạy riêng `pwsh -File scripts/tooling/ui-smoke.ps1` để chụp ảnh nhanh vào `.dev/runs/latest/screenshots/`.

## Quy ước ngôn ngữ trên GitHub

- Toàn bộ mã nguồn (kể cả comment, tên hàm/biến, test, log) và commit message viết bằng tiếng Anh.
- Toàn bộ tài liệu Markdown (`.md`) và giao diện người dùng viết bằng tiếng Việt, không dùng emoji.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **living specs**: đặc tả đã duyệt và luôn được cập nhật đồng bộ với mã nguồn.
- **m² lý thuyết**: diện tích tính từ kích thước chuẩn hóa nhân với số lượng.
- **SSoT**: nguồn chân lý duy nhất cho từng loại thông tin trong dự án.
