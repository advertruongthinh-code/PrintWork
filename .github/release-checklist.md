<!-- PRERELEASE_ONLY_START -->
> [!WARNING]
> Phiên bản `v{{VERSION}}` là bản thử nghiệm (`rc`). Không đưa bản này lên kênh cập nhật chính thức cho máy xưởng.

<!-- PRERELEASE_ONLY_END -->
## Danh mục triển khai lên DS923+

1. Sao chép `PrintWork-Setup-{{VERSION}}-x64.exe` và `release-manifest.json` vào `/volume1/Setup/PrintWork/updates/` trên `DS923+` (đã đối chiếu `SHA-256` và chữ ký `RSA-SHA256` khớp khóa công khai trong client).
2. Nạp tệp `printwork-server-{{VERSION}}.tar.gz` vào DSM Container Manager và khóa biến `APP_VERSION={{VERSION}}` trong `.env` (tuyệt đối không dùng thẻ trôi `:latest`/`:test` ở môi trường vận hành).
3. Kiểm tra `/api/health` và `/api/version` trả về trạng thái bình thường trước khi thông báo cho Văn phòng và Xưởng cập nhật.
