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

Lệnh `git config core.hooksPath .githooks` kích hoạt hook `.githooks/pre-push` chạy tự động `verify.ps1 -Scope Repo` trước khi push (theo luồng Trunk-Based đẩy trực tiếp lên `main` sau khi mọi kiểm chứng cục bộ đạt xanh). Có thể truyền tham số `-Scope` (`All`, `Repo`, `Server`, `Client`) để chạy riêng từng phần. Riêng kiểm chứng giao diện không cần bật server dùng lệnh `pwsh -File scripts/tooling/ui-smoke.ps1` để xuất ảnh chụp PNG vào `.dev/runs/latest/screenshots/`. Gate kiểm chứng đạt khi `verify.ps1` trả về `exit 0`.

## Quy ước ngôn ngữ trên GitHub

- Toàn bộ mã nguồn (kể cả comment, tên hàm/biến, test, log) và commit message viết bằng tiếng Anh.
- Toàn bộ tài liệu Markdown (`.md`) và giao diện người dùng viết bằng tiếng Việt, không dùng emoji.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **living specs**: đặc tả đã duyệt và luôn được cập nhật đồng bộ với mã nguồn.
- **m² lý thuyết**: diện tích tính từ kích thước chuẩn hóa nhân với số lượng.
- **SSoT**: nguồn chân lý duy nhất cho từng loại thông tin trong dự án.
