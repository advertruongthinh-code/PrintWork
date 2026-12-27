<!-- PRERELEASE_ONLY_START -->
> [!WARNING]
> Phiên bản `v{{VERSION}}` là bản thử nghiệm (`rc`). Không đưa bản này lên kênh cập nhật chính thức cho máy xưởng.

<!-- PRERELEASE_ONLY_END -->
## Nghiệm thu trước khi tạo tag Release

1. Dùng bộ server và client Portable cùng phiên bản trên môi trường QA cô lập. Dùng dữ liệu và tài khoản thử được duyệt. Chỉ tạo tag Release sau khi chủ dự án hoàn tất QA thủ công.
2. Trên Win 7 thử nghiệm, giải nén `printwork-win7-prereq-{{VERSION}}.zip` và chạy `win7-prereq-setup.ps1` với quyền quản trị. Giải nén `PrintWork-Portable-{{VERSION}}-x64.zip` và chạy trực tiếp `PrintWork.Desktop.exe` trên Win 7/10/11. Kiểm tải gói cập nhật đã ký, đăng nhập, SSE và WebSocket trên các tuyến LAN khi máy trạm mất WAN. Máy trạm xưởng dùng LAN qua DS918+.
3. Xác minh `/api/health`, `/api/version` và `deployment_id` ở ba tuyến. Dùng tài khoản quản lý ghi một thao tác thử qua mỗi tuyến rồi đối chiếu nguồn tương ứng. Kiểm tra nhân viên in đăng nhập, gọi API và mở SSE/WS được từ xưởng, nhận 403 `network_zone_forbidden` ở văn phòng và Internet. Kiểm thử gửi lại hàng đợi khi DS918+ hoạt động trở lại.

## Triển khai bằng Deployer

1. Trên máy quản trị ở LAN văn phòng, đối chiếu SHA-256 của `PrintWork-Deployer-{{VERSION}}-x64.zip`, giải nén và mở `PrintWork.Deployer.exe`. Kết nối DS923+ và xác minh dấu vân tay SSH.
2. Chọn bản phát hành `{{VERSION}}`, kiểm tra ánh xạ vai trò và chọn tài khoản đăng nhập thử. Trong tab **Nâng cao**, xác nhận thư mục, địa chỉ lắng nghe, ba URL và token tunnel nếu đã cấu hình.
3. Thực hiện trong cửa sổ bảo trì. Theo dõi xác minh gói, bản sao trước nâng cấp, đăng nhập thử và tải thử gói máy trạm. Kiểm DS918+ tại xưởng khi Deployer báo chưa kiểm tra được. Giữ bản sao cấu hình `deploy-state/` ngoài Hyper Backup.
4. Kiểm tra từng tuyến theo mục **Chuyển từng tuyến vào sử dụng**. Dùng các bước chuẩn bị thủ công bên dưới khi Deployer lỗi.

## Chuẩn bị DS923+ và DS918+ thủ công

1. Chuẩn bị gói Portable `PrintWork-Portable-{{VERSION}}-x64.zip` và manifest bên ngoài thư mục cập nhật đang phục vụ. Đối chiếu SHA-256 và chữ ký RSA-SHA256 với khóa công khai của client.
2. Sao lưu SQLite nhất quán và diễn tập khôi phục. Ghi lại image, cấu hình ba tuyến và manifest hiện hành. Giữ `DEPLOYMENT_ID` UUID v4 ổn định. Nạp `printwork-server-{{VERSION}}.tar.gz` và `printwork-thumbs-{{VERSION}}.tar.gz` trên DSM rồi đặt `APP_VERSION={{VERSION}}`.
3. Xác nhận với quản trị NAS địa chỉ listener Tailscale của DS923+ và IP peer Tailscale thực của DS918+. Điền `TAILSCALE_LISTEN_ADDR` và `WORKSHOP_PROXY_TAILSCALE_IP` tương ứng. DSM Reverse Proxy của DS918+ chỉ nhận HTTPS từ LAN xưởng đã duyệt. DSM của DS923+ chỉ nhận HTTPS từ LAN văn phòng đã duyệt. Trên cả hai NAS, đặt mức TLS của reverse proxy PrintWork là "Intermediate compatibility" (`Control Panel > Security > Advanced > Custom Settings`): client dùng TLS 1.2, để mức "Modern compatibility" thì máy trạm báo "Không phản hồi trên tuyến đã chọn." (cửa sổ WPF cũ: "Chưa xác minh được tuyến máy chủ. Kiểm tra mạng rồi dò lại."). Giới hạn listener xưởng cho peer DS918+ và kiểm kết nối từ Tailscale của máy dev bị từ chối.
4. Phân phối danh mục tuyến tin cậy qua `%ProgramData%\PrintWork\trusted-endpoints.json`. Hồ sơ gồm origin HTTPS của DS918+, `deployment_id`, thông tin TLS và pin hiện có. Tệp thay toàn bộ danh mục nhúng nên phải có đủ cả địa chỉ văn phòng và từ xa, với `catalog_version` lớn hơn bản nhúng ([điều kiện và cách kiểm](../docs/designs/printwork-v1x-deployer-and-ad-role-mapping.md#thay-danh-muc-dia-chi)). Kiểm ứng dụng đã nhận đúng hồ sơ trên máy xưởng.
5. Từ thư mục `deploy`, kiểm cấu hình ghép mà không in giá trị môi trường. Overlay yêu cầu hai biến Tailscale và ghim listener văn phòng ở `127.0.0.1:8080`, listener tunnel ở `127.0.0.1:8081`.

   ```sh
   docker compose -f docker-compose.yml -f docker-compose.production.yml --profile tunnel config --quiet
   ```

## Chuyển từng tuyến vào sử dụng

1. Đóng nghiệp vụ trên cả ba tuyến và các đường vào cũ trong cửa sổ bảo trì. Báo chủ dự án trước khi lưu thay đổi Cloudflare. Giữ hostname, chứng chỉ, pin và tuyến cập nhật hiện hành.
2. Khởi động cấu hình đã kiểm từ thư mục `deploy`. Giữ đích DSM văn phòng ở `127.0.0.1:8080`, đích DS918+ ở listener Tailscale của DS923+ và chuyển origin của Cloudflare Tunnel sang `http://127.0.0.1:8081`.

   ```sh
   docker compose -f docker-compose.yml -f docker-compose.production.yml --profile tunnel up -d
   ```

3. Kiểm health từ loopback DS923+ trên cả hai cổng, từ proxy DS918+ vào listener xưởng và kiểm các đường vào cũ vẫn đóng. Mở văn phòng, xưởng rồi tunnel. Sau mỗi lần mở, xác nhận deployment, nguồn thao tác và phân quyền như bước QA trước khi mở tuyến tiếp theo. Đóng lại tuyến vừa mở nếu sai vùng, sai quyền hoặc sai peer.
4. Sau khi kiểm chứng cập nhật và quay lui, đưa gói Portable `.zip` vào `/volume1/Setup/PrintWork/updates/` rồi thay manifest. Chỉ nâng `min_supported_version` sau khi xác nhận máy trạm tải được gói cập nhật có chữ ký hợp lệ.

## Quay lui

- Nếu chỉ lỗi tunnel, đóng riêng tuyến này và giữ các tuyến Wave 7 đã kiểm.
- Nếu phải quay về image trước Wave 7, đóng cả ba tuyến nghiệp vụ và giữ manifest ở mốc trước khi chuyển tuyến. Khi Wave 7 đã ghi nghiệp vụ, dừng ghi, sao lưu nhất quán và giữ SQLite v6. Migration `0006` chỉ thêm cột, image Wave 7 mở được SQLite v6. Image trước Wave 7 chỉ chạy trong môi trường bảo trì với dữ liệu riêng.
- Chỉ dùng bản sao SQLite v4 nếu đã xác nhận chưa có ghi nghiệp vụ sau migration. Trước khi mở lại từ bất kỳ bản sao nào, vô hiệu hóa toàn bộ phiên được phục hồi và kiểm token từng bị thu hồi vẫn bị từ chối. Duy trì bảo trì cho đến khi xác minh được dữ liệu và chính sách.
