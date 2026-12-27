---
source:
  - server/src/reports.rs
  - server/src/db/orders.rs
  - server/src/db/catalogs.rs
  - server/src/db/reports.rs
---
# Danh mục, thời điểm hoàn thành và thống kê lệnh sản xuất

Chủ dự án duyệt ngày 2026-12-05. Phụ lục này cập nhật phần S7–S8 của [đại tu giao diện](printwork-v1x-client-ui-overhaul.md) và quy tắc giữ thời điểm hoàn thành của [thiết kế v1](printwork-v1-rebuild.md). Phạm vi theo dõi tại Plan #28: #35, #43, #44, #42 và #36.

## Danh mục theo Máy in (#35)

- Một màn hình gồm bảng chính Máy in và bảng Gia công. Cột Vật liệu in hiển thị nhiều badge, dropdown gắn với ID của máy vừa bấm, cho chọn nhiều và CRUD danh mục vật liệu dùng chung. Có dòng thêm mới kiểu Access tại hai bảng và trong dropdown, bộ lọc đầu cột, chọn kiểu Explorer và xác nhận tại chỗ. Theo ADR #128 (triển khai từ Client v2 Lát 0), cả Điều phối viên và Quản lý sản xuất đều được tạo, sửa, xóa danh mục và gán vật liệu máy in (giữ kiểm tra phiên bản và hành động xóa thông minh); Nhân viên in không có quyền ghi. Chỉ Quản lý sản xuất quản lý Phiên hệ thống và `GET/PUT /api/admin/role-mapping`.
- Bỏ chọn chỉ gỡ liên kết với máy đó. Xóa khỏi danh mục là thao tác riêng có xác nhận. Xóa hẳn khi không còn tham chiếu, lưu trữ khi đang được dùng, khôi phục cùng ID. Nếu điều kiện thay đổi từ lưu trữ sang xóa hẳn sau khi đã xác nhận, yêu cầu xác nhận lại. Giữ liên kết cũ khi lưu trữ một mục, hiển thị trạng thái và chặn gắn mới. Khi đã tạo vật liệu nhưng lưu liên kết thất bại, báo riêng hai kết quả và cho thử gắn lại.
- Kiểm tra dữ liệu đã đọc trong cùng giao dịch với sửa, xóa, khôi phục và thay đổi liên kết. Từ chối dữ liệu cũ trước khi ghi, tải lại để đối chiếu và giữ nội dung người dùng đang sửa. Giữ mốc đã đọc ban đầu khi đang sửa dù phiên khác cập nhật. Phát sự kiện đồng bộ sau commit. Không kích hoạt bắt buộc kiểm tra ở một nhánh API nếu client cũ vẫn có thể ghi qua nhánh khác.
- Gỡ liên kết hoặc ngừng dùng một mục không cản sửa các trường khác của nháp hay lệnh đã phát hành khi cặp máy và vật liệu giữ nguyên. Kiểm cặp theo danh mục hiện hành khi tạo nháp, khi chọn cặp khác và khi phát hành; để trống vật liệu của nháp thì không kiểm cặp. Khổ in và các trường bắt buộc của lệnh đã phát hành vẫn kiểm khi cặp giữ nguyên. Giữ bản chốt tháng bất biến.

## Thời điểm hoàn thành (#43)

- Lệnh có một `done_at`. Mỗi lần thật sự chuyển sang Hoàn thành, dùng đồng hồ server và ghi đè giá trị. Hoàn thành offline được tính khi server chấp nhận chuyển trạng thái. Yêu cầu được gửi lại không cập nhật giá trị lần hai. Khi mở lại hoặc hủy, giữ mốc để tra cứu. Hành vi này áp dụng cả thao tác đơn lẻ và loạt.
- Khi lệnh đang Hoàn thành, cho sửa cả ngày và giờ, từ ngày nhận tới hiện tại theo giờ Việt Nam. Điều phối viên phải nhập lý do. Quản lý sản xuất dùng quy tắc tự ghi `manager_override`. Nếu tháng của thời điểm cũ hoặc mới đã chốt, chỉ Quản lý được sửa. Kiểm trạng thái, revision, quyền và tháng đã chốt cùng giao dịch với cập nhật, audit trước/sau và đánh dấu các bản chốt bị ảnh hưởng. Không đổi dữ liệu đã chốt.
- Dọn tệp dựa trên lần chuyển trạng thái thực, không dùng mốc chỉnh báo cáo hoặc biên nhận retry. Bảo vệ cả tệp được nhiều lệnh dùng chung. Dữ liệu cũ đã mất mốc giữ null nếu chưa có phương án khôi phục được kiểm chứng. Dữ liệu thiếu sự kiện cần cách giữ tệp bảo thủ. Kế hoạch quay lui phải ngăn tác vụ dọn tệp cũ chạy trên dữ liệu đã đổi nghĩa. Các truy vấn danh sách hiện có giữ ý nghĩa theo trạng thái.
- Tên hiển thị là **Thời điểm hoàn thành** và **Thời điểm giao dự kiến**, dùng chung quy ước trong UI, Excel và tài liệu. Dùng ngày và giờ theo 12 giờ AM/PM, định dạng đầy đủ `dd/MM/yyyy hh:mm tt` theo `Asia/Ho_Chi_Minh`. Giữ định danh `done_at`, `expected_delivery_at` và độ chính xác dữ liệu lưu trữ.

## Thống kê lệnh sản xuất (#44)

- Thay Thống kê chéo cho Điều phối viên và Quản lý ở Văn phòng. Mặc định quý hiện tại, chọn khoảng ngày và dùng bộ lọc trên tiêu đề cột. Tính từ đầu ngày đầu kỳ đến trước đầu ngày tiếp theo sau ngày cuối, theo giờ Việt Nam.
- Bảng có mọi trạng thái thuộc phạm vi xem. Lệnh đang Hoàn thành lọc theo `done_at`. Trạng thái khác lọc theo ngày nhận, dù có `done_at` cũ. Lệnh thiếu mốc tương ứng không vào khoảng lọc. Trang Báo cáo & Chốt tháng giữ nghiệp vụ riêng.
- Excel xuất theo ID được chọn giao với tập kết quả còn hợp lệ. Nếu chưa chọn dòng nào, xuất hết tập đã lọc kể cả ngoài trang đã tải. Nếu đã chọn nhưng không còn dòng hợp lệ, báo để người dùng chọn lại. Bảng và Excel dùng chung quyền truy cập, điều kiện lọc và quy tắc tìm kiếm trên toàn tập.
- `GET /api/order-statistics?from=YYYY-MM-DD&through=YYYY-MM-DD` chỉ dành cho vai trò Văn phòng, dùng phân trang `limit`/`cursor` cùng cấu trúc trả về của danh sách lệnh, gồm cả `delivery_seq`, `last_dispatched_at` và `delivery_summary` của [giao lệnh ba mốc](printwork-v1x-delivery-milestones.md). Client tải đủ các trang trước khi cho xuất Excel. Các API danh sách lệnh và báo cáo tháng hiện có giữ hợp đồng riêng.
- Mỗi dòng `live_items` của `GET /api/reports/monthly` có `file_version` và `expected_delivery_at` đọc từ lệnh hiện tại, cùng đơn vị giây Unix và quy ước `null` như danh sách lệnh. `items` của bản chốt không gửi hai trường này vì bản chốt không lưu chúng.
- `POST /api/reports/monthly/{id}/xlsx` nhận thêm `columns` (cột và thứ tự cột) và `sort` tùy chọn; không gửi thì tệp như trước. Tệp luôn đủ dòng của bản chốt ([đặc tả xuất](printwork-v1-rebuild.md#3-schema-manifest-cập-nhật-chữ-ký-rsa-sha256-device_keys_file-sse--xlsx), #223). Cả route này và `POST /api/exports/xlsx` cắt chữ vượt mức của một ô Excel (32.767 đơn vị UTF-16) thay vì báo lỗi (#232).

## Loại bản chốt, số lệnh lệch và tự chốt (#210)

- `monthly_reports.kind` là `manual` (người chốt) hoặc `auto` (máy chủ chốt). Các bản có trước Migration `0010` đều là `manual`.
- Chỗ nào bật `has_post_finalize_changes` thì ghi lệnh vào `monthly_report_changes` trong cùng giao dịch, mỗi lệnh một dòng cho mỗi bản chốt bị ảnh hưởng. Bảng không khóa ngoại tới `orders`, nên không chặn việc xóa lệnh và lệnh bị xóa vẫn tính. Hủy một lệnh đang chờ chỉ ghi vào các bản chốt có lệnh đó, dù lệnh còn giữ `done_at` cũ sau khi mở lại.
- `GET /api/reports/monthly` và phản hồi chốt tháng trả thêm `kind` và `changed_orders` (số nguyên). `changed_orders` vắng mặt ở bản chốt đã có thay đổi từ trước Migration `0010` (`changes_tracked = 0`); client khi đó chỉ báo có thay đổi. `has_post_finalize_changes` giữ nguyên.
- Công tắc tự chốt là khóa `monthly_auto_close` trong `app_settings`, thiếu khóa là tắt. Quản lý sản xuất đọc và đổi qua `GET/PUT /api/admin/settings`: `GET` luôn trả `monthly_auto_close` (đúng hoặc sai); `PUT` chỉ đổi trường được gửi, cả hai trường trong một giao dịch, thiếu cả hai thì trả `400 validation_failed`. Client cũ chỉ gửi `file_retention_days` nên công tắc giữ nguyên. Mỗi giá trị thật sự đổi ghi một dòng `admin_audit_log` và một dòng log có tên người đổi. Loại thao tác của công tắc là `enable_setting` khi bật, `disable_setting` khi tắt; thời hạn giữ tệp vẫn ghi `update_setting`.
- Máy chủ kiểm mỗi 30 giây, đọc công tắc trong cùng giao dịch `IMMEDIATE` với việc chốt. Từ 23:59 ngày 1 giờ Việt Nam, tháng liền trước được chốt khi có lệnh Hoàn thành và chưa có bản chốt nào với `created_at` từ lúc tháng kết thúc trở đi. Bản chốt tạo sớm hơn không tính và giữ nguyên, bản tự động mang `revision_no` kế tiếp. Tên người tạo là `system:auto`, tài khoản AD không thể có dấu hai chấm.
- Lỗi được thử lại ở lượt sau. Log ghi lỗi kèm tháng khi lỗi xuất hiện hoặc đổi nội dung, và ghi một dòng khi lượt kiểm sau đó không còn lỗi. Khi khởi động, log ghi việc tự chốt đang bật hay tắt.
- Tháng trước không có lệnh Hoàn thành thì chưa chốt. Nếu sau đó có lệnh được sửa thời điểm hoàn thành vào tháng đó khi nó vẫn là tháng liền trước, lượt kiểm kế tiếp sẽ chốt.
- Quyền sửa thời điểm hoàn thành không theo quy tắc trên: tháng có bất kỳ bản chốt nào, kể cả bản chốt sớm hay tự động, thì chỉ Quản lý sửa được.

## Lịch Tuần (#42) và nghiệm thu (#36)

- Lịch Tuần tái sử dụng bố cục cột và nội dung thẻ Kanban. Khung ngoài phẳng, nội dung xếp theo độ rộng thực tế. Nếu hẹp, cuộn ngang riêng vùng lịch, panel chi tiết đứng yên. Từng ngày tự cuộn dọc, dùng ảo hóa độc lập.
- Nghiệm thu một bản Portable đã ký chứa #35, #43, #44 và #42. Giữ ma trận #36 và #25, thêm Thống kê mới, dữ liệu lịch 100 lệnh/ngày, Lịch Tuần khi mở panel ở Văn phòng và Xưởng Sáng/Tối, kiểm 12:00 AM/PM và đủ máy/trạm tuyến mạng theo Wave 7. Ghi commit, hash gói, chữ ký và kết quả từng ca. Chủ dự án xác nhận trước release tag.

## Thứ tự triển khai

1. #35 và #43 có thể thi công song song ở các tệp độc lập. Phối hợp chỗ chạm chung vào xử lý lệnh, API client, giao diện và resource.
2. #44 tích hợp dựa trên hợp đồng #43. #42 kiểm chứng riêng trước khi vào cùng bản QA cuối.
3. Mỗi lát chạy kiểm thử theo phạm vi, review độc lập, rồi qua `verify.ps1`. Đợt nghiệm thu #36 chạy trên đúng gói Portable dùng cho Wave 7.

## Cập nhật và quay lui

- Triển khai đồng bộ server và client có hỗ trợ kiểm tra phiên bản danh mục. Server từ chối yêu cầu sửa/xóa thiếu phiên bản ngay cả với client cũ. Kiểm thử cập nhật trên gói QA trước khi kích hoạt cho máy đang vận hành.
- Sau khi server ghi theo quy tắc `done_at` mới, trước khi quay lui hãy đặt `file_retention_days=0` và xác nhận tác vụ dọn tệp đã tắt. Chỉ bật lại trên server tính hạn lưu từ lần chuyển trạng thái thực. Phạm vi đổi cấu hình vận hành cần phê duyệt riêng.
