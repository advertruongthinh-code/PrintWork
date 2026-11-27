<!-- PRERELEASE_ONLY_START -->
> [!WARNING]
> Phiên bản `v{{VERSION}}` là bản thử nghiệm (`rc`). Không đưa bản này lên kênh cập nhật chính thức cho máy xưởng.

<!-- PRERELEASE_ONLY_END -->
## Danh mục triển khai lên DS923+

1. Chuẩn bị gói Portable `PrintWork-Portable-{{VERSION}}-x64.zip` và manifest bên ngoài thư mục cập nhật đang phục vụ. Đối chiếu `SHA-256` và chữ ký `RSA-SHA256` với khóa công khai của client.
2. Cấp `DEPLOYMENT_ID` UUID v4 ổn định và ghi vào cấu hình trước khi nạp `printwork-server-{{VERSION}}.tar.gz` và `printwork-thumbs-{{VERSION}}.tar.gz` trên DSM. Giữ chứng chỉ, tuyến cập nhật và phiên bản tối thiểu hiện hành trong thời gian chuyển tiếp. Đặt `APP_VERSION={{VERSION}}` để nạp đúng image.
3. Kiểm `/api/health` và `/api/version` bằng client v1.0 trên LAN Văn phòng và LAN Xưởng. Phân phối danh mục tuyến bằng quyền quản trị, kiểm `deployment_id` khớp `/api/health` và xác nhận client mới đăng nhập đúng cụm.
4. Giải nén `printwork-win7-prereq-{{VERSION}}.zip` và chạy `win7-prereq-setup.ps1` với quyền quản trị trên máy Win 7 thử nghiệm; giải nén `PrintWork-Portable-{{VERSION}}-x64.zip` để chạy thẳng `PrintWork.Desktop.exe` (không cần cài). Kiểm đăng nhập, SSE, WebSocket và tải gói cập nhật đã ký trên hai tuyến LAN khi máy trạm mất WAN.
5. Sau khi kiểm chứng đường cập nhật và hoàn tác, đưa gói Portable `.zip` vào `/volume1/Setup/PrintWork/updates/` rồi thay manifest. Chỉ nâng `min_supported_version` sau khi xác nhận máy trạm tải được bản cập nhật.
