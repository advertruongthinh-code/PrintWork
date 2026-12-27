---
source:
  - server/src/db/deliveries.rs
  - server/src/routes/deliveries.rs
  - server/migrations/0009_order_deliveries.sql
  - client/src/PrintWork.Core/Services/WorkshopDeliveryService.cs
  - client/src/PrintWork.Core/Services/SeenAckOutboxService.cs
  - client/src/PrintWork.Desktop/WebUI/js/views/delivery.js
---
# Giao lệnh ba mốc: đã gửi, đã nhận, đã xem (ADR #211)

* **Tác giả:** advertruongthinh-code
* **Trạng thái:** Đã duyệt toàn văn (chủ dự án duyệt [ADR #211](https://github.com/advertruongthinh-code/PrintWork/issues/211) ngày 2026-12-25)
* **Điều chỉnh sau rà soát, chủ dự án đồng ý ngày 2026-12-25:** mỗi đợt theo dõi tối đa `8` máy của một thợ; bỏ hai chỉ mục riêng của Migration `0009`; chấp nhận giới hạn của `POST /api/orders/{id}/seen` khi có đợt mới cùng phiên bản tệp
* **Nghiệp vụ:** [docs/domain.md](../domain.md), mục Giao lệnh tới máy xưởng
* **Mẫu giao diện đã duyệt:** [printwork-client-v2-delivery-mockup.html](mockups/printwork-client-v2-delivery-mockup.html)
* **Tiến độ:** phần Server (mục 2 đến 4) và phần máy trạm của Client v2 (mục 5, 6) đã có trong mã. Còn chạy ma trận mục 7 với Server thật.

## 1. Quyết định của chủ dự án (2026-12-25)

1. Khi cả hai kênh báo tức thì lỗi, máy xưởng nhận lệnh chậm tối đa khoảng `15` giây là chấp nhận được. Không xây long-poll.
2. "Máy đang hoạt động" là máy còn phiên đăng nhập (phiên thợ sống `12` giờ, gồm cả máy đã tắt trong ca). Chưa có máy nào đăng nhập thì hiện **"Chờ máy xưởng"**.
3. Thợ có hai máy mà mới một máy nhận thì hiện **"Đã nhận (máy) 1/2"**. **"Đã xem"** chỉ cần một máy mở chi tiết.
4. Thợ mở lệnh lúc mất mạng thì giờ **"Đã xem"** là giờ máy chủ nhận được, kèm chữ **"gửi bù"**.
5. Văn phòng xem trạng thái giao trong ngăn **Chi tiết lệnh** (danh sách máy nằm trong thẻ Thông tin) và một cột **ẩn mặc định** trên bảng lệnh. Tên khối và tên cột là **"Lệnh tới xưởng"**.

Phương án đã loại: long-poll giữ kết nối, vì xưởng chỉ có vài máy và khoảng 10 lệnh mỗi ngày. Cũng không lưu nhật ký từng lần ack, không thêm loại sự kiện mới và không nâng bộ đệm `broadcast` `256`.

## 2. Mô hình dữ liệu (Migration `0009_order_deliveries.sql`)

* `orders` thêm `delivery_seq` (số đợt giao, `0` khi là Nháp), `last_dispatched_at` và `last_dispatch_reason`.
* `order_deliveries` giữ một dòng cho mỗi `(order_id, delivery_seq, device_id)`: `delivery_id` (UUID duy nhất), `file_version`, `performer_username`, `sent_at`, `received_at`, `seen_at`, `seen_queued_offline`, `superseded_at`, `superseded_reason`, `last_network_zone`. Cơ sở dữ liệu từ chối `device_id` là `unknown` hoặc `PC-UNKNOWN`, không phân biệt hoa thường.
* Bảng chỉ có hai chỉ mục sinh từ ràng buộc `UNIQUE` (`delivery_id` và bộ ba trên). Hai chỉ mục riêng trong bản ADR đã duyệt (`idx_order_deliveries_order_wave`, `idx_order_deliveries_device_active`) đã bỏ khi rà soát ngày 2026-12-25: cái đầu trùng phần đầu của ràng buộc `UNIQUE`, cái sau không truy vấn nào dùng (kiểm bằng `EXPLAIN QUERY PLAN`).
* Trạng thái một máy suy từ mốc giờ, không lưu riêng: `superseded`, rồi `seen`, `received`, `sent`.
* Khi nâng cấp, mọi lệnh đã phát hành nhận `delivery_seq = 1`, `last_dispatched_at` lấy `file_published_at`, thiếu thì lấy `published_at`. Dấu `seen_at` cũ giữ nguyên, không gán cho máy nào.

**Nâng cấp và hoàn tác.** Máy chủ chạy tuần tự `7 -> 8 -> 9`. Gói Server của ADR này khai `max_schema_version = 9`; Deployer nhận các đường nâng `7 -> 8 -> 9`, `8 -> 9`, `9 -> 9`. Deployer nhận gói tới lược đồ 10, các đường lên 10 ghi ở [tài liệu Deployer](printwork-v1x-deployer-and-ad-role-mapping.md). Máy chủ chỉ biết `v8` tự từ chối cơ sở dữ liệu `v9`: ưu tiên sửa tiến, chỉ phục hồi bản sao lưu `v8` khi đã dừng ghi, đối chiếu phát sinh và chủ dự án duyệt. Chỉ nâng `min_supported_version` khi mọi máy xưởng đã lên bản hỗ trợ ADR này.

### Đợt giao

| Thao tác trên lệnh đã phát hành | `last_dispatch_reason` của đợt mới |
| --- | --- |
| Phát hành lần đầu | `NULL` |
| Thay tệp | `file_replaced` |
| Đổi máy in (đơn lẻ, hàng loạt) | `printer_changed` |
| Mở lại lệnh (đơn lẻ, hàng loạt) | `reopened` |
| Sửa thông số in (đơn lẻ, hàng loạt) | `spec_changed` |
| Đổi thợ in (đơn lẻ, hàng loạt) | `reassigned` |

* Mỗi đợt mới đóng các dòng đợt cũ (`superseded_at`, `superseded_reason`) và tạo dòng cho mọi máy đang hoạt động của thợ, trong cùng giao dịch với thao tác và sau khi kiểm phiên.
* **Mỗi đợt có tối đa `8` máy** (`MAX_WAVE_DEVICES`), vì tên máy là nhãn tự khai và một tài khoản có thể khai tên tùy ý. Lúc giao, Server lấy `8` máy có phiên đăng nhập mới nhất. Đợt đã đủ `8` máy thì không tạo bù thêm. Máy ngoài giới hạn vẫn đọc và làm lệnh bình thường, nhận `my_delivery = null` và ghi dấu xem qua `POST /api/orders/{id}/seen`.
* Hủy lệnh đóng dòng với lý do `cancelled`. Xóa mềm luôn đi sau hủy nên đổi lý do của các dòng đó thành `soft_deleted`, giữ nguyên `superseded_at`.
* Sửa khách hàng, ngày nhận, ngày giao dự kiến hoặc ghi chú giữ nguyên đợt giao và dấu xem. Hoàn thành không đóng đợt hiện hành.
* **Tạo bù:** khi máy xưởng gọi `GET /api/orders` hoặc `GET /api/orders/{id}`, Server tạo dòng còn thiếu cho máy đó trên các lệnh đang chờ in của thợ. Lỗi cơ sở dữ liệu lúc tạo bù chỉ ghi log và vẫn trả danh sách. Phiên bị thu hồi hoặc hết hạn vẫn trả `401`.

## 3. `POST /api/deliveries/ack`

Chỉ `operator` qua `workshop_lan`. Bắt buộc `X-PrintWork-Deployment-Id` và `X-PrintWork-Device-Id` hợp lệ. Tên máy là nhãn tự khai từ tên Windows, không phải chứng thư thiết bị: hai máy trùng tên sẽ dùng chung một bản giao.

```json
{ "items": [ { "delivery_id": "8f0c...", "order_id": 42, "delivery_seq": 1, "file_version": 1,
               "milestone": "seen", "queued_offline": true } ] }
```

* `items` có `1..50` phần tử, `milestone` là `received` hoặc `seen`, `queued_offline` không bắt buộc. Trùng cặp `(delivery_id, milestone)`, thiếu phần tử, quá `50` phần tử hoặc thiếu mã máy trả `400 validation_failed`.
* Phản hồi `200` có `results[]` theo đúng thứ tự gửi:

```json
{ "results": [
  { "delivery_id": "8f0c...", "milestone": "seen", "status": "applied", "ignored_stale": false,
    "revision": 3, "current_file_version": 1, "current_delivery_seq": 1 },
  { "delivery_id": "77aa...", "milestone": "received", "status": "rejected", "ignored_stale": false,
    "revision": null, "current_file_version": null, "current_delivery_seq": null,
    "status_code": 403, "error_code": "delivery_device_mismatch", "message": "..." } ] }
```

Thứ tự kiểm của từng phần tử, trong một giao dịch sau khi kiểm phiên:

1. Không thấy bản giao: `rejected` `404 delivery_not_found`. Bản giao của thợ khác: `403 forbidden_role`. Của máy khác: `403 delivery_device_mismatch`. Lệch `(order_id, delivery_seq, file_version)`: `400 validation_failed`. Mọi `rejected` trả `null` cho ba trường hiện hành.
2. Mốc đã có: `already_applied`. Giữ giờ cũ và `seen_queued_offline` cũ, không ghi, không phát sự kiện, kể cả khi đợt đã đóng.
3. Đợt đã đóng, lệnh đã hủy, đã xóa hoặc đã có đợt hay phiên bản tệp mới hơn: `ignored_stale`.
4. Còn lại là `applied`. `received` ghi giờ nhận. `seen` ghi giờ xem và bù giờ nhận nếu thiếu; chỉ khi lệnh đang chờ in và chưa có dấu xem thì ghi thêm `orders.seen_at`. Lệnh đã Hoàn thành cùng đợt vẫn ghi mốc của máy nhưng không chạm `orders.seen_at`. Không trường hợp nào tăng `orders.revision`.

Thợ không còn phụ trách lệnh, hoặc lệnh đã xóa, nhận `null` ở `revision`, `current_file_version`, `current_delivery_seq`. Sau khi ghi, Server phát một `orders_changed` mang `order_ids` chỉ tới Văn phòng.

`POST /api/orders/{id}/seen` giữ nguyên hợp đồng HTTP cho máy trạm cũ và ghi luôn mốc xem của máy đang gọi, kể cả khi lệnh đã có dấu xem từ máy khác. Lần đầu lệnh được xem thì phát sự kiện như trước; các lần chỉ ghi thêm mốc của máy thì chỉ báo Văn phòng.

**Giới hạn đã chấp nhận.** Yêu cầu này chỉ mang phiên bản tệp, không mang đợt giao. Nếu máy trạm cũ gửi `seen` ngay trước khi có đợt mới cùng phiên bản tệp (đổi máy in, mở lại, sửa thông số) và yêu cầu tới sau, đợt mới có thể bị ghi là đã xem. Máy trạm mới có `my_delivery` dùng `POST /api/deliveries/ack` nên không gặp; máy không có `my_delivery` (ngoài giới hạn `8` máy hoặc tên máy không hợp lệ) vẫn có thể gặp.

## 4. Dữ liệu trên các tuyến đọc lệnh

`GET /api/orders`, `GET /api/order-statistics` và `GET /api/orders/{id}` có thêm `delivery_seq`, `last_dispatched_at`, `delivery_summary`, `my_delivery`; riêng chi tiết có thêm `deliveries[]`. Ở chi tiết, `delivery_seq` và `last_dispatched_at` nằm trong `order`, ba trường còn lại nằm ở gốc. Các thao tác trả chi tiết lệnh dùng cùng cấu trúc.

**Văn phòng** nhận `delivery_summary` (`my_delivery = null`):

```json
{ "delivery_seq": 2, "sent_at": 1798190000000, "target_device_count": 2, "received_device_count": 1,
  "seen_device_count": 0, "first_received_at": 1798190004000, "first_seen_at": null,
  "seen_queued_offline": false, "aggregate_state": "received", "wave_reason": "file_replaced" }
```

* `sent_at` luôn là `orders.last_dispatched_at`, dùng cho cả "Gửi lúc" và "Chờ từ". `seen_queued_offline` lấy từ bản giao có `first_seen_at`.
* `delivery_summary = null` khi lệnh là Nháp, đã hủy (mọi trường hợp), hoặc đã Hoàn thành mà không có máy nào và chưa xem. Giao diện hiện dấu gạch.
* `aggregate_state`: `seen` khi có máy đã xem hoặc `orders.seen_at` đã có; `waiting_device` khi lệnh chờ in chưa có máy nào; `received` khi có máy đã nhận; còn lại là `sent`.
* `orders.seen_at` có mà `seen_device_count = 0`: lệnh xem trước nâng cấp, hoặc xem từ máy không có mã hợp lệ. Từng máy giữ trạng thái thật, giao diện kèm câu "Không rõ máy nào đã xem lệnh này."
* `wave_reason` đọc thẳng `last_dispatch_reason`. `null` mà `delivery_seq > 1` thì giao diện dùng câu chung.
* `deliveries[]` là đợt hiện hành, sắp theo `device_id`, rỗng khi lệnh đã hủy. Mỗi phần tử có `device_id`, `state`, `sent_at`, `received_at`, `seen_at`, `seen_queued_offline`, `performer_username`. Chỉ Quản lý sản xuất nhận thêm `last_network_zone`.

**Xưởng** nhận `my_delivery` của đúng máy đang gọi (`delivery_summary = null`, `deliveries = []`):

```json
{ "delivery_id": "8f0c...", "delivery_seq": 1, "file_version": 1, "state": "sent",
  "sent_at": 1798190000000, "received_at": null, "seen_at": null, "seen_queued_offline": false }
```

`my_delivery = null` khi máy không có mã hợp lệ, khi đợt giao đã đủ `8` máy khác, hoặc khi máy đăng nhập sau lúc lệnh đã Hoàn thành hay đã hủy.

## 5. Quy tắc cho máy xưởng (Client v2)

* **`received` không lưu đĩa.** Lệnh có `my_delivery.state == "sent"` thì `WorkshopDeliveryService` gửi ack `received`. Nối lại thì Server trả lại `sent` nếu chưa ghi nhận.
* **`seen` lưu bền** trong `SeenAckOutboxService` (tệp tách theo người, máy và cụm). Ghi mục trước khi gửi. Chỉ lần gửi ngay đầu tiên khi đang trực tuyến mang `queued_offline = false`; mọi lần gửi lại mang `true`. Xét `my_delivery.seen_at`, không xét `orders.seen_at`, để máy thứ hai vẫn gửi dấu riêng.
* **Xóa mục** chỉ theo `results[]` (`applied`, `already_applied`, `ignored_stale`, hoặc `rejected` kèm ghi log). Cả yêu cầu nhận `404`, `5xx` hoặc hết giờ thì giữ mục. Gặp `401`, `403 network_zone_forbidden`, `409 deployment_mismatch`, `426` thì dừng lượt gửi đó và giữ nguyên tệp; lượt sau (sau `15` giây hoặc khi nối lại) chỉ gửi khi `GET /api/auth/me` đã được chấp nhận. Phiên bị thu hồi hoặc máy phải cập nhật thì chờ tới khi đăng nhập lại.
* **Gửi lại:** ack lỗi hoặc bị tạm dừng thì sau `15` giây máy kiểm lại phiên rồi gửi lại, kể cả khi kênh đẩy còn nối; mỗi lúc chỉ một lượt chờ, đăng xuất thì hủy.
* **Phản hồi không có `my_delivery`** (Server cũ, máy không có mã hoặc máy ngoài giới hạn `8` máy): dùng `ApiClient.MarkSeenAsync` cho lệnh đó, không giữ cờ theo phiên.
* **Thứ tự khi nối lại:** kiểm phiên và vùng mạng; xả `seen`; nạp và lưu bảng lệnh rồi ack `received`; xả hàng đợi Hoàn thành; nạp bù cảnh báo. Lỗi ack không chặn Hoàn thành.

## 6. Giao diện và chuỗi

Bảng Lệnh sản xuất giữ cột `seenAt` ("Đã xem tại xưởng") và thêm cột `delivery`, ẩn mặc định (`20 -> 21` cột). Bộ lọc nâng cao chưa có trường cho cột này. Các khóa dưới đây đã có trong mã.

| Khóa `Strings.resx` | Chữ |
| --- | --- |
| `Err_delivery_not_found` | Không tìm thấy bản giao lệnh. |
| `Err_delivery_device_mismatch` | Bản giao lệnh không thuộc máy trạm hiện tại. |
| `Col_Delivery` | Lệnh tới xưởng |
| `Delivery_DevicesAriaLabel` | Trạng thái từng máy xưởng |
| `Delivery_StateWaitingDevice` | Chờ máy xưởng |
| `Delivery_StateSent` | Đã gửi |
| `Delivery_StateReceivedMachine` | Đã nhận (máy) |
| `Delivery_StateReceivedMachineCount` | Đã nhận (máy) {0}/{1} |
| `Delivery_StateSeen` | Đã xem |
| `Delivery_SeenQueuedOffline` | gửi bù |
| `Delivery_WaitingSinceLabel` | Chờ từ |
| `Delivery_SentAtLabel` | Gửi lúc |
| `Delivery_SentAtWave` | {0} · Đợt {1} |
| `Delivery_WaitingNote` | Thợ {0} chưa đăng nhập trên máy xưởng nào. Máy nào đăng nhập sau sẽ tự nhận lệnh. |
| `Delivery_ReceivedMachineNote` | Máy xưởng đã có lệnh, chưa chắc thợ đã đọc. |
| `Delivery_SeenOfflineNote` | Thợ mở lệnh lúc mất mạng, giờ xem tính lúc máy chủ nhận. |
| `Delivery_DeviceNotReceived` | Máy chưa báo nhận. |
| `Delivery_DeviceReceivedAt` | Máy nhận lúc {0} |
| `Delivery_DeviceSeenAt` | {0} xem lúc {1} |
| `Delivery_DeviceDoneNoNeed` | Lệnh đã hoàn thành, máy này không cần nhận nữa. |
| `Delivery_WaveReasonFileReplaced` | Gửi lại do thay tệp. Dấu của đợt trước không còn tính. |
| `Delivery_WaveReasonPrinterChanged` | Gửi lại do đổi máy in. Dấu của đợt trước không còn tính. |
| `Delivery_WaveReasonReopened` | Gửi lại do mở lại lệnh. Dấu của đợt trước không còn tính. |
| `Delivery_WaveReasonSpecChanged` | Gửi lại do sửa thông số in. Dấu của đợt trước không còn tính. |
| `Delivery_WaveReasonReassigned` | Gửi lại do đổi thợ in. Dấu của đợt trước không còn tính. |
| `Delivery_WaveReasonGeneric` | Đợt giao mới. Dấu của đợt trước không còn tính. |
| `Delivery_LegacySeenAt` | Đã xem lúc {0} |
| `Delivery_SeenDeviceUnknown` | Không rõ máy nào đã xem lệnh này. |

## 7. Ma trận kiểm thử: điều kiện của mốc M3a

Chạy trên cặp bản dựng Release thật với `--webui`, không dùng `--qa --mock` hay `test-hooks` (trừ phần `cargo test` của `T08`). Chạy lại trước M3b. Lưu biên nhận theo từng ca: kênh, máy, `delivery_id`, phiên bản và đợt, giờ gửi, nhận, xem, kết quả gửi lại, ca thu hồi, mong đợi, thực tế và SHA của hai bản dựng.

| Mã | Kịch bản | Kết quả mong đợi |
| --- | --- | --- |
| `T01` | Hai máy cùng tài khoản (`PC-01` SSE, `PC-02` WS): `PC-01` nhận, `PC-02` nhận, rồi `PC-01` mở chi tiết. | Hai `delivery_id`. Văn phòng thấy `Đã nhận (máy) 1/2`, rồi `2/2` khi `orders.seen_at` còn trống. Sau khi xem: `PC-01` là `seen`, `PC-02` là `received`, `revision` không đổi. |
| `T02` | `PC-02` mở chi tiết sau `PC-01`; `PC-03` bật muộn; phát hành khi không máy nào đăng nhập; máy `PC-UNKNOWN` đọc danh sách. | `PC-02` có dấu riêng, `orders.seen_at` giữ mốc của `PC-01`. `PC-03` có `delivery_id` riêng. Không máy nào thì `waiting_device`. `PC-UNKNOWN` đọc được, `my_delivery = null`, còn ack trả `400`. |
| `T03` | Nối lại hai lần (SSE, WS, dự phòng `15` giây, WS). | Cùng `delivery_id`, đúng một dòng mỗi máy mỗi đợt, gửi bù không tăng dấu người xem. |
| `T04` | Proxy ngoài (a) nuốt phản hồi sau khi Server đã ghi; (b) nuốt yêu cầu `seen` trước khi tới Server. | (a) Gửi lại trả `already_applied`, giữ mốc cũ, `seen_queued_offline = 0`, không phát lặp. (b) Gửi lại mang `queued_offline = true`, Văn phòng hiện `gửi bù`. |
| `T05` | Sai `(order_id, delivery_seq, file_version)`; máy khác ack; thợ khác ack. | Lần lượt `400 validation_failed`, `403 delivery_device_mismatch`, `403 forbidden_role`. Không ghi dữ liệu. Máy trạm xóa mục và ghi log. |
| `T06` | Thay tệp, đổi máy in, mở lại, đổi thợ khi còn ack cũ. | Đợt cũ `superseded`, ack cũ trả `ignored_stale`. Đổi thợ thì ba trường hiện hành là `null`. Dấu xem không sang bản mới. |
| `T07` | `PC-01` Hoàn thành khi `PC-02` đang tắt hoặc còn `seen` chờ gửi. | `PC-02` bật lại không ack vòng lặp. Có `seen` cùng đợt thì ghi mốc của máy, không chạm `orders.seen_at`. |
| `T08` | Thu hồi phiên giữa xác thực và ghi (`HookPoint::AfterAuthSession`, chạy bằng `cargo test --features printwork-server/test-hooks`); thu hồi, lệch vùng, `409`, `426` khi hàng đợi `seen` còn mục. | Giao dịch trả `401 session_revoked`. Hàng đợi tạm dừng, người khác đăng nhập không chạm tới, đúng người, máy, cụm và vùng thì gửi bù tiếp. |
| `T09` | Proxy trả `500` cho ack khi còn lệnh chờ Hoàn thành. | Ghi log, giữ mục `seen` và vẫn xả Hoàn thành. |
| `T10` | Phát hành và thao tác lệnh của thợ B khi thợ A đang mở kênh đẩy. | Thợ A không nhận tín hiệu hay dữ liệu của thợ B. |
| `T11` | Phát hành lô 50 lệnh tới hai máy cùng tài khoản. | Không tụt hậu kênh đẩy. Cả 50 lệnh lên `Đã nhận (máy) 2/2`, không lệnh nào có `seen_at`. |
| `T12` | Máy trạm mới với Server cũ: (a) không có `my_delivery`; (b) cả yêu cầu ack trả `404`. | (a) Dùng `MarkSeenAsync`, không gọi ack. (b) Giữ nguyên mục trong hàng đợi. |
| `T13` | Nâng cấp `8 -> 9` và `7 -> 8 -> 9` với lệnh chờ in đã xem, lệnh Hoàn thành đã xem và chưa xem, lệnh đã hủy; đo nhịp SSE và Ping WS. | Đã xem trước nâng cấp vẫn là `Đã xem`, máy tạo bù hiện `Đã nhận (máy)` kèm câu không rõ máy. Hoàn thành chưa xem và đã hủy hiện dấu gạch. Nhịp SSE và Ping WS đều `25` giây. |

Phía Server, `T01`, `T02`, `T05` đến `T08`, `T10`, `T11` và phần dữ liệu của `T13` có test `adr211_*` trong `server/tests/integration_api.rs` cùng test migration trong `server/src/db/mod.rs`. Các test này không thay cho ma trận trên bản dựng thật.
