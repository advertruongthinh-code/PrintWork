# PrintWork

Hệ thống quản lý lệnh sản xuất toàn diện cho hoạt động in: tiếp nhận tệp từ Dropzone dùng chung (không xóa tệp gốc `XuatFile`), điều phối máy in/vật liệu/gia công, đồng bộ tệp giữa hai NAS (`DS923+` văn phòng và `DS918+` xưởng) kèm xem trước ảnh cô lập, cập nhật tiến độ thời gian thực qua SSE/WebSocket, tự chọn tuyến LAN nội bộ hoặc từ xa qua Cloudflare Tunnel, chốt báo cáo & thống kê sản lượng cuối tháng, hỗ trợ giao diện Sáng/Tối VS Code 2026 và trợ giúp ngoại tuyến (`F1`).

## Cài đặt máy cho agent

- Claude Code đọc trực tiếp `AGENTS.md` (không dùng `CLAUDE.md`); bật plugin `cc-plugin-agents-md` với `instructionFiles = claude-md-or-agents-md`.

## Tính năng chính

- **Điều phối & Dropzone dùng chung:** Kéo thả hoặc chọn nhiều tệp từ `XuatFile`, kiểm tra tương thích khổ máy-vật liệu, phát hành (`FICLONE` sang `SanXuat`) và theo dõi vòng đời lệnh theo 3 vai trò Active Directory (`Quản lý sản xuất`, `Điều phối viên`, `Nhân viên in`).
- **Xưởng in thời gian thực & chịu đứt mạng:** Nhận lệnh tức thời qua SSE/WebSocket, kiểm tra trạng thái đồng bộ tệp về NAS xưởng (`DS918+`), xem trước ảnh JPEG cô lập (`printwork-thumbs`), thao tác hàng loạt và mở tệp in trực tiếp trên SMB.
- **Kết nối đa tuyến & Portable:** Tự động ưu tiên tuyến LAN nội bộ (`:8443`) và chuyển dự phòng sang tuyến từ xa (`Cloudflare Tunnel`), **0 máy trạm cài Tailscale** (Tailscale chỉ nối nội bộ giữa 2 NAS và máy dev), hỗ trợ Split TLS + TOFU pinning độc lập; chạy **Portable hoàn toàn (không cần cài)** qua `PrintWork-Portable-<ver>-x64.zip` và tự cập nhật ký số `RSA-SHA256` trên Windows 11, Windows 10 và Windows 7 SP1.
- **Báo cáo & đóng sổ cuối tháng:** Chốt ảnh chụp báo cáo tháng bất biến, phát hiện thay đổi phát sinh sau mốc chốt, xuất `.xlsx` 2 sheet và đóng gói lưu trữ dữ liệu (`archive.sqlite` kèm SHA-256).

## Kiến trúc ngắn gọn

- **Server (`DS923+`, Docker):** Rust (`axum` + SQLite WAL), xác thực AD/Kerberos (`ADVER-TT.LOCAL`), sidecar dựng ảnh xem trước cô lập `printwork-thumbs` (`network_mode: none`), và connector `printwork-cloudflared`.
- **Client (`Windows 11 / 10 / 7 SP1 x64`):** Lõi C# `.NET Framework 4.8` (`PrintWork.Core`) + **Embedded Web UI** trên `127.0.0.1` (**WebView2** trên Windows 10/11; cửa sổ app trình duyệt `--app=` tương thích Chrome 109 trên Windows 7 SP1; thay thế dần tầng WPF cũ theo từng lát cắt), chạy nhẹ dưới khay hệ thống, giao diện Sáng/Tối VS Code 2026 đạt chuẩn tương phản WCAG 2.2 AA (`>= 4.5:1`).
- **Deployer v2:** `.NET 8 + WebView2`, dùng chung hệ giao diện HTML/CSS và bộ icon Lucide với Client v2.

## Tài liệu chuẩn (Living Specs)

| Tài liệu | Nội dung |
| --- | --- |
| [docs/domain.md](docs/domain.md) | Nghiệp vụ, quy trình lệnh, phân quyền và ràng buộc hạ tầng |
| [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md) | Chỉ mục các tài liệu thiết kế đã duyệt |
| [DESIGN.md](DESIGN.md) | Quy chuẩn hệ thống thiết kế PrintWork v2 theo mẫu Office đã duyệt |
| [docs/designs/mockups/README.md](docs/designs/mockups/README.md) | Bộ mockup HTML/CSS tham chiếu đã duyệt cho Client v2 và Deployer v2 |
| [docs/designs/printwork-v1-rebuild.md](docs/designs/printwork-v1-rebuild.md) | Kiến trúc tổng thể PrintWork v1.0 (`approved`) |
| [docs/designs/client-ux-upgrade.md](docs/designs/client-ux-upgrade.md) | Nâng cấp UX client: lọc kiểu Access, xuất `.xlsx`, quản trị (`approved`) |
| [docs/designs/printwork-v1x-ux-overhaul.md](docs/designs/printwork-v1x-ux-overhaul.md) | Phiên làm việc, kênh đẩy, Dropzone/Bảng/Thẻ Xưởng, thao tác hàng loạt (`approved`) |
| [docs/designs/printwork-v1x-wave6-connectivity-ui.md](docs/designs/printwork-v1x-wave6-connectivity-ui.md) | Cloudflare Tunnel, đa tuyến LAN/Từ xa, theme 2026 và trợ giúp `F1` (`approved`) |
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

## Triển khai bằng Deployer

Từ máy quản trị Windows x64 trong mạng văn phòng, tải `PrintWork-Deployer-<phiên-bản>-x64.zip` và tệp SHA-256 từ GitHub Release. Đối chiếu mã băm, giải nén và chạy `PrintWork.Deployer.exe`. Trên Windows 7 SP1, kiểm tra các điều kiện tiên quyết của gói Portable trước khi chạy.

1. Kết nối DS923+ qua SSH. Đối chiếu dấu vân tay với quản trị viên NAS ở lần đầu.
2. Tải danh sách bản phát hành từ GitHub hoặc chọn thư mục đã chứa gói và manifest đã ký.
3. Ánh xạ nhóm hoặc người dùng AD, kiểm tra xung đột và chọn tài khoản dùng để đăng nhập thử.
4. Xem lại NAS, phiên bản và thiết lập mạng rồi chọn **Triển khai**. Theo dõi tiến trình và thực hiện các bước xác minh trong checklist đi kèm bản Release.

Tab **Nâng cao** chứa đường dẫn, thiết lập mạng và thông tin dịch vụ. Tab **Dữ liệu** cho phép xem, sao lưu và kiểm chứng dữ liệu. Dùng dữ liệu thử trên môi trường QA trước khi thực hiện thao tác ảnh hưởng NAS đang phục vụ.

Bước **Ánh xạ và quyền** hiển thị cảnh báo riêng khi chưa đủ dữ liệu để kết luận quyền SMB. Áp và hoàn tác ACL thuộc nhóm chức năng mặc định tắt, chờ nghiệm thu Lát 5. Khi đủ điều kiện bật, Deployer chỉ áp tại gốc chia sẻ được chọn trên DS923+, ghi bản chụp vào `backup/acl/` và chỉ hoàn tác khi ACL hiện tại khớp trạng thái đã áp.

## Quy ước ngôn ngữ trên GitHub

- Toàn bộ mã nguồn (kể cả comment, tên hàm/biến, test, log) và commit message viết bằng tiếng Anh.
- Toàn bộ tài liệu Markdown (`.md`) và giao diện người dùng viết bằng tiếng Việt, không dùng emoji.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **living specs**: đặc tả đã duyệt và luôn được cập nhật đồng bộ với mã nguồn.
- **SSoT**: nguồn chân lý duy nhất cho từng loại thông tin trong dự án.
