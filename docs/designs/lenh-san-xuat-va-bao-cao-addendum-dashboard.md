# Addendum: Dashboard tổng quan cho client

* **Author:** DSH agent, owner quyết định.
* **Status:** Draft, chờ owner duyệt. Không code trước khi owner duyệt.
* **Date:** 2026-10-29.
* **Addendum của:** [lenh-san-xuat-va-bao-cao.md](lenh-san-xuat-va-bao-cao.md).
* **Nguồn:** `.dev/egm/concepts_brief_client_dashboard.md`, sáu lăng kính Goldfish ngày 29/10.

## Mục đích

Design đã duyệt xếp dashboard ngoài scope (Non-Goals) và buộc client dùng Qt Widgets (NFR). Addendum này sửa hai mục đó ở mức tối thiểu để làm một dashboard tổng quan, đồng thời giữ nguyên mọi quyết định về trạng thái, quyền nhìn, công thức m² và báo cáo tháng.

Addendum không thay đổi schema, máy trạng thái hay hợp đồng command. Phần máy chủ chỉ thêm một route đọc.

## 1. Sửa Non-Goals

Thay dòng "Không có dashboard hay biểu đồ." trong mục Non-Goals của design gốc bằng các dòng sau:

*   Không có biểu đồ. Dashboard chỉ gồm tile số liệu và lưới card lệnh, không vẽ chart.
*   Không hiện m² theo từng nhân viên cho vai trò không phải quản lý cho tới khi owner chốt chính sách.
*   Không gọi dashboard là trực tiếp trước khi client có `WsClient`; bản đầu chỉ tải tay và có nút "Tải lại".
*   Không bỏ bảng ở bản đầu; bảng giữ làm chế độ xem thứ hai.
*   Không thêm route chi tiết lệnh hay route danh mục trong lát dashboard.

## 2. Bổ sung Goals

Thêm một mục vào Goals của design gốc:

*   **Tổng quan theo vai trò.** Sau đăng nhập, người dùng thấy ngay số việc đang chờ và tổng diện tích tháng của đúng phạm vi mình được xem, kèm lối vào từng lệnh. Dashboard là mục tiêu bắt buộc của client, không phải tuỳ chọn.

## 3. Sửa NFR

Thay bullet "Máy xưởng yếu" trong mục Non-Functional Requirements bằng:

*   **Máy xưởng yếu.** 6 GB RAM, còn chạy RIP. Không nhúng Chromium; Qt Widgets; nạp theo trang; dưới 150 MB RAM khi mở danh sách hoặc dashboard.
*   **Dashboard dùng Widgets.** Tile và card viết bằng Qt Widgets với QSS và delegate; không thêm runtime, không thêm cây QML, không đổi bộ cài. QML chỉ được xét nếu spike trên máy Win7 thật đạt: renderer mặc định chạy, RAM dưới 150 MB, first paint không quá 2 giây với 200 card; khi đó phải sửa NFR này bằng addendum mới trước khi code.
*   **Kiểm thử được bằng agent.** Client có seam để test không cần mạng thật; mọi control tương tác có `objectName`; test chạy headless; một script trả exit code và artifact. Chi tiết ở mục 6.

Thêm hai tiêu chí kiểm chứng cho lát dashboard:

*   **First paint.** 200 lệnh trong phạm vi nhìn thấy, dashboard hiện xong trong 2 giây trên máy xưởng thật. Đo ở bước 3; chưa đo.
*   **Độ trễ route.** `GET /api/dashboard` có p95 không quá 300 ms trên NAS với 10 000 lệnh. Đo ở bước 2; chưa đo. Nếu vượt, thêm migration `0002` có index kèm số đo trước và sau.

Hai con số trên là tiêu chí đề xuất để owner duyệt, không phải số đã đo.

## 4. Hợp đồng `GET /api/dashboard`

### 4.1 Route

*   `GET /api/dashboard`, xác thực bằng token như các route hiện có.
*   Role lấy từ session, không nhận tham số role hay username từ client.
*   Đăng ký trong `server/src/http.rs` theo mẫu handler hiện có. Design gốc liệt kê `server/src/routes/*.rs`, nhưng code hiện đã gộp route vào `http.rs`; addendum theo code đang chạy, không dựng lại module route.

### 4.2 Quy tắc tính

*   Dùng chung một predicate `visible_orders(role, username)` cho danh sách, `can_see`, `changes_since` và dashboard. Không viết bản sao thứ tư của quy tắc nhìn.
*   Toàn bộ số liệu đọc trong một transaction ngắn, chạy trong `spawn_blocking`, để các tile nhất quán với nhau.
*   Tháng tính theo `numbering::vn_month_range` (+07:00).
*   Tổng diện tích cộng trên `area_mm2` số nguyên, làm tròn một lần khi đổi ra m² để hiển thị.
*   Response có `as_of`; client hiện nhãn "cập nhật lúc HH:MM".

### 4.3 Định nghĩa chỉ số

| Chỉ số | Định nghĩa | Ghi chú |
| --- | --- | --- |
| `draft` | `status = not_started` và `published_at IS NULL` | Nháp chưa phát hành |
| `published_not_started` | `status = not_started` và `published_at IS NOT NULL` | Đã phát hành, chờ xưởng làm |
| `done_month` | `status = done` và `done_at` trong tháng Việt Nam | Dùng đúng cửa sổ tháng của báo cáo |
| `cancelled` | `status = cancelled` | Tổng hiện tại; không có `cancelled_at` nên không tính theo tháng |
| `area_month_mm2` | `SUM(area_mm2)` của `done_month` | Số nguyên, là cơ sở cộng |
| `area_month_m2` | `area_month_mm2 / 1 000 000` | Làm tròn một lần; nhãn "tạm tính, chưa chốt" |
| `quantity_month` | `SUM(quantity)` của `done_month` | Số nguyên |
| `report` | Báo cáo đã chốt gần nhất: `period`, `version`, `total_m2`, `anchor_at` | Có thể null |

Không tính được từ dữ liệu hiện có: số hủy trong tháng, thời gian in, hư hao, thông lượng máy.

### 4.4 Response mẫu

```json
{
  "as_of": "2026-10-29T10:15:00+07:00",
  "scope": "all",
  "month": "2026-10",
  "counts": {
    "draft": 3,
    "published_not_started": 5,
    "done_month": 12,
    "cancelled": 1
  },
  "area_month_mm2": 1420000,
  "area_month_m2": 1.42,
  "quantity_month": 40,
  "report": {
    "period": "2026-09",
    "version": 2,
    "total_m2": 3.21,
    "anchor_at": "2026-10-01T00:00:00+07:00"
  }
}
```

`scope` là `all` với quản lý, `mine_assigned` với điều phối viên, `mine_performed` với nhân viên in. Client ánh xạ sang nhãn "Toàn xưởng", "Lệnh của tôi".

### 4.5 Bộ tile theo vai trò

| Vai trò | Phạm vi | Tile |
| --- | --- | --- |
| Quản lý sản xuất | Toàn xưởng | Nháp, chờ xưởng, hoàn thành tháng, m² tháng (tạm tính), báo cáo chốt gần nhất |
| Điều phối viên | Lệnh mình tạo | Nháp của tôi, chờ xưởng, hoàn thành tháng, m² tháng (tạm tính) |
| Nhân viên in | Lệnh mình thực hiện | Việc chờ, việc hoàn thành tháng, m² tháng của tôi (tạm tính) |

Tile m² theo từng nhân viên chỉ hiện với quản lý và chính người đó. Chính sách hiện m² cho vai trò khác là câu hỏi owner chốt ở mục 10.

## 5. Giao diện dashboard

*   Một dashboard, một bố cục; tile và action theo vai trò; nhãn ghi rõ phạm vi ("Toàn xưởng", "Lệnh của tôi") để cùng một nhãn không mang ba nghĩa.
*   Card dựng từ `GET /api/orders` với đầy đủ trường của `Order`; lát này không thêm route chi tiết.
*   Action inline chỉ hiện khi hợp vai trò và trạng thái và không cần lý do: Phát hành (nháp, shell văn phòng), Hoàn thành (nhân viên in, một chạm). Hoàn thành bởi văn phòng và Hủy cần lý do thì mở dialog chi tiết.
*   Envelope command dựng từ trạng thái thật của card, không hardcode `expected_status`, `expected_published`.
*   Năm trạng thái bằng tiếng Việt: "Đang tải...", "Chưa có lệnh nào được giao", "Không tải được, đang hiện dữ liệu lúc HH:MM", "Mất kết nối, đang thử lại", "Đã kết nối lại, đang cập nhật". Không hiện 0 khi chưa biết.
*   Lỗi 422/409 hiện câu tiếng Việt kèm mã lệnh và trạng thái hiện tại, sau đó tải lại card. Không hiện nguyên văn lỗi tiếng Anh của server.
*   Khóa action trên card đang cập nhật để tránh bấm hai lần.

## 6. Kiểm thử để agent tự test và tự sửa

Mục tiêu: agent chạy một lệnh, đọc lỗi, sửa code, chạy lại, tới khi exit 0. Dashboard là màn hình chính nên phải có test ở cả bốn mức dưới đây, không chỉ test parser.

### 6.1 seam trong client

*   Tách `DashboardController` khỏi phần vẽ; controller nhận `IOrderApi` (interface) để test tiêm dữ liệu giả. `ApiClient` giữ nguyên cho chạy thật.
*   `FakeOrderApi` chỉ tồn tại trong test.
*   Mọi control tương tác có `objectName` cố định: `tile_<metric>`, `card_<order_code>`, `button_publish`, `button_complete`, `button_reload`, `input_search`, `label_status`.
*   Hàm thuần cho định dạng số, ánh xạ trạng thái sang action, dựng envelope command; test không cần widget.
*   Đồng hồ tiêm được (`now()`) để test ranh giới tháng.

### 6.2 Bốn mức test

| Mức | Kiểm gì | Cách chạy |
| --- | --- | --- |
| 1 | Hàm thuần: định dạng m², nhãn trạng thái, envelope từ card | QtTest |
| 2 | Widget: tile đúng số, card theo dữ liệu giả, bấm action phát command đúng, trạng thái rỗng và lỗi | QtTest + `FakeOrderApi` |
| 3 | Selftest headless: app thật, `QT_QPA_PLATFORM=offscreen`, server test có seed, assert tile và card | exe `--selftest` mở rộng |
| 4 | E2E server thật: dựng server + SQLite seed, chạy selftest, dọn | script PowerShell |

Mức 2 trả lời trực tiếp câu "test có test được dashboard không": dựng `MainWindow` với `FakeOrderApi`, `QTest::mouseClick` theo `objectName`, đọc text tile và số card; `QWidget::grab()` ghi PNG khi lỗi.

### 6.3 Vòng lặp agent

`scripts/tooling/client-agent-check.ps1`:

1.  Configure và build client.
2.  Chạy `ctest --output-on-failure`.
3.  Dựng server test với database seed trong `target/test-data`, chạy `printwork-client --selftest --screenshot-dir target/test-artifacts`.
4.  In tóm tắt máy đọc được: PASS/FAIL, assertion hỏng, đường dẫn ảnh. Exit 0 chỉ khi mọi bước đạt.

Goal của mỗi việc là bộ assertion trong script; agent lặp tới khi exit 0. Ảnh là artifact để đọc, không phải điều kiện so khớp pixel ở bản đầu.

### 6.4 Chống flaky

*   Mức 1-2 không gọi mạng thật.
*   Thư mục tạm dùng `target/test-data`, không dùng temp hệ thống.
*   Dữ liệu giả sắp xếp cố định; không assert thời gian chạy.
*   Mỗi test tự dọn database của nó.

### 6.5 Khi nào cần UIA

Chỉ thêm pywinauto/FlaUI khi cần agent điều khiển app ngoài tiến trình hoặc kiểm tra thứ QtTest không thấy (khay, balloon, single-instance). Chưa nằm trong lát này; cần spike trên Win7 trước.

## 7. Bảng và card

Bảng hiện có giữ vai trò chế độ xem thứ hai trong bản đầu:

1.  Dải tile KPI đặt trên bảng hiện có; bảng vẫn là bề mặt chính.
2.  Lưới card thêm sau một cờ trong QSettings, mặc định tắt.
3.  Trước khi đổi mặc định sang card phải có: tìm theo mã, lọc trạng thái, phân trang, dòng đếm "Đang hiện X trong Y lệnh", và số khối lượng lệnh thực tế.
4.  Việc đổi mặc định là quyết định riêng của owner sau khi đo trên máy xưởng.

Rollback: tắt cờ để quay lại bảng; route server là loại additive nên không cần migrate dữ liệu client.

## 8. Verification

*   **Khớp danh sách:** với cả ba vai trò, `counts` và tổng của dashboard bằng tổng tính trên đúng tập `GET /api/orders` của vai trò đó.
*   **Khớp báo cáo:** `area_month_mm2` của tháng đã chốt bằng `SUM(report_lines.area_mm2)` của báo cáo cùng kỳ; `area_month_m2` chỉ lệch ở bước làm tròn hiển thị.
*   **Ranh giới tháng:** lệnh `done` lúc 23:59:59 và 00:00:00 giờ Việt Nam rơi đúng tháng.
*   **Nhãn tạm tính:** mọi tile m² sống đều có nhãn "tạm tính, chưa chốt" và số đọc được 1-2 chữ số thập phân.
*   **Quyền:** điều phối viên không thấy số của lệnh người khác; nhân viên in không thấy m² của người khác; quản lý thấy toàn bộ.
*   **Hành động:** envelope dựng từ card; card cũ trả 422 thì hiện thông báo tiếng Việt kèm trạng thái hiện tại và tải lại.
*   **Trạng thái tải:** mất mạng hiện "đang hiện dữ liệu lúc HH:MM", không hiện lưới trống như "không có lệnh".
*   **Hiệu năng:** đo first paint và p95 như mục 3; ghi số đo vào STATE.
*   **Dashboard tĩnh:** với `FakeOrderApi`, từng tile hiện đúng số và nhãn phạm vi; báo cáo null hiện "chưa có".
*   **Dashboard action:** bấm Phát hành trên card nháp phát đúng envelope; bấm Hoàn thành ở shell xưởng; văn phòng mở dialog lý do.
*   **Dashboard lỗi:** fake API trả 422, hiện câu tiếng Việt kèm mã lệnh và trạng thái hiện tại.
*   **Vòng lặp:** `client-agent-check.ps1` exit 0 trên máy dev; selftest trên Win7 là smoke riêng.

## 9. Thứ tự triển khai

1.  **Owner duyệt addendum này.** Design gốc và SITEMAP cập nhật trạng thái. Điều kiện xong: owner duyệt văn bản.
2.  **Route server.** Tách `visible_orders`, thêm `dashboard::summary`, test khớp danh sách và báo cáo, đo p95. Chưa cần index; nếu vượt ngưỡng thì `0002` kèm số đo.
3.  **Dải KPI trên bảng hiện có.** Widgets + QSS, tải tay, năm trạng thái, nhãn "cập nhật lúc", lỗi tiếng Việt; kèm harness QtTest mức 1-2 và script `client-agent-check.ps1`. Đo first paint trên máy Win7 thật.
4.  **Lưới card sau cờ.** Thêm tìm mã, lọc, phân trang; action theo card; test mức 2 cho dashboard; đo với 200 card.
5.  **Đổi mặc định và dọn bảng.** Chỉ sau khi owner chốt khối lượng lệnh và xác nhận.

`WsClient` không nằm trong addendum này. Live dùng thiết kế WebSocket đã có; khi `WsClient` xong thì dashboard đổi từ tải tay sang tải lại theo sự kiện, và nhãn "trực tiếp" chỉ xuất hiện từ lúc đó.

## 10. Câu hỏi owner chốt khi duyệt

1.  Bộ tile theo vai trò ở mục 4.5 có đúng nhu cầu không?
2.  m² theo từng nhân viên chỉ quản lý và chính người đó thấy, đúng không?
3.  Khối lượng lệnh tối đa mỗi vai trò là bao nhiêu, để chốt phân trang?
4.  Dashboard tải tay trước, `WsClient` ở lát sau, đúng không?
5.  Có máy Win7 thật để đo first paint ở bước 3 không?

## Chú giải thuật ngữ

*   **addendum**: văn bản sửa đổi hoặc bổ sung design đã duyệt; phải được owner duyệt trước khi code.
*   **as_of**: thời điểm server tính xong số liệu, client dùng để hiện nhãn "cập nhật lúc".
*   **dashboard**: màn hình tổng quan gồm tile chỉ số và lưới card lệnh.
*   **FakeOrderApi**: bản giả của `IOrderApi` dùng trong test, không gọi mạng.
*   **first paint**: thời điểm nội dung đầu tiên của màn hình hiện ra.
*   **headless**: chạy không cần màn hình; ở đây là `QT_QPA_PLATFORM=offscreen`.
*   **objectName**: tên định danh control Qt; test dùng để tìm và bấm.
*   **p95**: phân vị 95 của thời gian phản hồi; 95% request nhanh hơn hoặc bằng con số này.
*   **QtTest**: framework test có sẵn trong Qt, chạy được headless.
*   **seam**: điểm tiêm thay thế trong code; ở đây là interface `IOrderApi`.
*   **tile**: ô hiển thị một chỉ số trên dashboard.
*   **visible_orders**: quy tắc nhìn lệnh theo vai trò, dùng chung cho danh sách, chi tiết, báo cáo và fan-out.
