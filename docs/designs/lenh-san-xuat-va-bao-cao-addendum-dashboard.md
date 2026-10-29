# Addendum: Dashboard tổng quan cho client

* **Author:** DSH agent, owner quyết định.
* **Status:** Draft, chờ owner duyệt. Không code trước khi owner duyệt.
* **Date:** 2026-10-29.
* **Addendum của:** [lenh-san-xuat-va-bao-cao.md](lenh-san-xuat-va-bao-cao.md).
* **Nguồn:** `.dev/egm/concepts_brief_client_dashboard.md`, sáu lăng kính Goldfish ngày 29/10, và câu trả lời owner ngày 29/10.

## Mục đích

Design đã duyệt xếp dashboard ngoài scope (Non-Goals) và buộc client dùng Qt Widgets (NFR). Addendum này sửa hai mục đó ở mức tối thiểu để làm một dashboard tổng quan có bố cục dock, tự cập nhật, và thay bảng làm bề mặt chính. Mọi quyết định về trạng thái, quyền nhìn, công thức m² và báo cáo tháng giữ nguyên.

Addendum không thay đổi schema, máy trạng thái hay hợp đồng command. Phần máy chủ thêm một route đọc và một bộ lọc ngày cho route danh sách.

## 1. Sửa Non-Goals

Thay dòng "Không có dashboard hay biểu đồ." trong mục Non-Goals của design gốc bằng các dòng sau:

*   Không có biểu đồ. Dashboard chỉ gồm tile số liệu, lưới card lệnh và panel phụ; không vẽ chart.
*   Không dùng dockview, React, Chromium hay web view. Bố cục dock làm bằng `QDockWidget` của Qt Widgets.
*   Không hiện m² của nhân viên in khác cho nhân viên in. Quản lý và điều phối thấy toàn xưởng; nhân viên in chỉ thấy số của mình.
*   Không dùng polling hoặc long-poll. Cập nhật trực tiếp chỉ qua WebSocket đã có trong design gốc.
*   Không giữ bảng làm bề mặt chính. Dashboard là mặc định sau khi duyệt; bảng chỉ còn là chế độ xem dự phòng mở từ menu.
*   Không thêm route chi tiết lệnh hay route danh mục trong lát dashboard.

## 2. Bổ sung Goals

Thêm vào Goals của design gốc:

*   **Tổng quan theo vai trò.** Sau đăng nhập, người dùng thấy ngay số việc đang chờ và tổng diện tích tháng của đúng phạm vi mình được xem, kèm lối vào từng lệnh. Dashboard là mục tiêu bắt buộc của client, không phải tuỳ chọn.
*   **Bố cục dock.** Dashboard là một workspace: panel kéo, thả, đổi kích thước, xếp tab và tách thành cửa sổ riêng. Bố cục lưu theo người dùng và có nút đặt lại mặc định.
*   **Cập nhật trực tiếp.** Lệnh mới và thay đổi trạng thái từ máy khác hiện trên dashboard mà không cần bấm "Tải lại". Nút "Tải lại" vẫn có làm dự phòng.
*   **Xem theo ngày tạo.** Mặc định là lệnh tạo hôm nay theo `created_at`; chế độ tháng xem mọi lệnh trong tháng, nhóm theo ngày tạo.

## 3. Sửa NFR

Thay bullet "Máy xưởng yếu" trong mục Non-Functional Requirements bằng:

*   **Máy xưởng yếu.** 6 GB RAM, còn chạy RIP. Không nhúng Chromium; Qt Widgets; nạp theo trang; dưới 150 MB RAM khi mở danh sách hoặc dashboard.
*   **Dashboard dùng Widgets.** Tile, card và panel viết bằng Qt Widgets với QSS; không thêm runtime web, không dùng QML cho lát này. QML chỉ được xét nếu spike trên máy Win7 thật đạt: renderer mặc định chạy, RAM dưới 150 MB; khi đó phải sửa NFR này bằng addendum mới trước khi code.
*   **Dock không thêm thư viện.** Dùng `QMainWindow` + `QDockWidget` có sẵn trong Qt Widgets. Không thêm Qt Advanced Docking System hay thư viện dock bên thứ ba ở bản đầu; nếu sau này cần đúng hành vi kéo tách nhóm như dockview thì phải có addendum riêng.
*   **WebSocket có sẵn trong bộ Qt.** `Qt5WebSockets` đã có trong `C:/Qt/5.15.2/msvc2019_64` (`Qt5WebSockets.dll` và CMake config). Thêm component `WebSockets` vào `find_package`, link `Qt5::WebSockets`, và đóng gói kèm `Qt5WebSockets.dll`. Không cài thêm package.
*   **Kiểm thử được bằng agent.** Client có seam để test không cần mạng thật; mọi control tương tác có `objectName`; test chạy headless; một script trả exit code và artifact. Chi tiết ở mục 6.

Hiệu năng trong lát này:

*   **Không đo trên máy nào.** Owner chốt không đo first paint và không đo p95. Bỏ ngưỡng 2 giây và 300 ms. Thay bằng ràng buộc thiết kế: mỗi lần tải một ngày, trang tối đa 200 lệnh, card dựng lười, route đọc trong một transaction ngắn. STATE ghi rõ "chưa đo".
*   Khi owner có nhu cầu đo, làm addendum riêng với máy đo và ngưỡng cụ thể.

## 4. Hợp đồng `GET /api/dashboard`

### 4.1 Route

*   `GET /api/dashboard`, xác thực bằng token như các route hiện có.
*   Role lấy từ session, không nhận tham số role hay username từ client.
*   Đăng ký trong `server/src/http.rs` theo mẫu handler hiện có. Design gốc liệt kê `server/src/routes/*.rs`, nhưng code hiện đã gộp route vào `http.rs`; addendum theo code đang chạy, không dựng lại module route.

### 4.2 Quy tắc tính

*   Dùng chung một predicate `visible_orders(role, username)` cho danh sách, `can_see`, `changes_since` và phần đếm của dashboard. Không viết bản sao thứ tư của quy tắc nhìn.
*   `counts` và `area_month_mm2` tính trên `visible_orders`. Với quản lý, `area_month_mm2` bằng toàn xưởng; với điều phối, `area_month_mm2` là của lệnh mình tạo.
*   Với quản lý và điều phối, thêm `workshop_area_month_mm2` và `by_performer` tính trên toàn bộ lệnh `done` trong tháng, không qua `visible_orders`. Đây là ngoại lệ duy nhất, vì owner chốt hai vai trò văn phòng thấy hết m² toàn xưởng.
*   Với nhân viên in, `workshop_area_month_mm2` là `null`, `by_performer` là mảng rỗng.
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
| `area_month_mm2` | `SUM(area_mm2)` của `done_month` trên `visible_orders` | Số nguyên, là cơ sở cộng |
| `area_month_m2` | `area_month_mm2 / 1 000 000` | Làm tròn một lần; nhãn "tạm tính, chưa chốt" |
| `workshop_area_month_mm2` | `SUM(area_mm2)` của `done_month` trên toàn xưởng | Chỉ quản lý và điều phối; `null` với nhân viên in |
| `workshop_area_month_m2` | `workshop_area_month_mm2 / 1 000 000` | Làm tròn một lần; nhãn "tạm tính, chưa chốt" |
| `quantity_month` | `SUM(quantity)` của `done_month` | Số nguyên |
| `by_performer` | Mảng `{username, display_name, done_month, area_month_mm2, area_month_m2}` của `done_month` toàn xưởng | Chỉ quản lý và điều phối; sắp theo `area_month_mm2` giảm dần |
| `report` | Báo cáo đã chốt gần nhất: `period`, `version`, `total_m2`, `anchor_at` | Có thể null; nhân viên in nhận null |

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
  "area_month_mm2": 58420000,
  "area_month_m2": 58.42,
  "workshop_area_month_mm2": 58420000,
  "workshop_area_month_m2": 58.42,
  "quantity_month": 40,
  "by_performer": [
    {
      "username": "tran.van.hung",
      "display_name": "Trần Văn Hùng",
      "done_month": 5,
      "area_month_mm2": 22180000,
      "area_month_m2": 22.18
    }
  ],
  "report": {
    "period": "2026-09",
    "version": 2,
    "total_m2": 54.8,
    "anchor_at": "2026-10-01T00:00:00+07:00"
  }
}
```

`scope` là `all` với quản lý, `mine_assigned` với điều phối viên, `mine_performed` với nhân viên in. Client ánh xạ sang nhãn "Toàn xưởng", "Lệnh của tôi".

### 4.5 Bộ tile theo vai trò

Quản lý và điều phối dùng chung một bố cục và cùng bộ năm tile; chỉ nhãn và phạm vi đếm khác nhau.

| Vai trò | Phạm vi đếm | Tile |
| --- | --- | --- |
| Quản lý sản xuất | Toàn xưởng | Nháp, chờ xưởng, hoàn thành tháng, m² tháng toàn xưởng (tạm tính), báo cáo chốt gần nhất |
| Điều phối viên | Lệnh mình tạo | Nháp của tôi, chờ xưởng của tôi, hoàn thành tháng của tôi, m² tháng toàn xưởng (tạm tính), báo cáo chốt gần nhất |
| Nhân viên in | Lệnh mình thực hiện | Việc chờ, việc hoàn thành tháng, m² tháng của tôi (tạm tính) |

Panel "m² theo nhân viên" chỉ có ở bố cục quản lý và điều phối. Nhân viên in không thấy panel này và không thấy m² của người khác.

### 4.6 Lọc ngày cho `GET /api/orders`

Route danh sách hiện có `q`, `limit`, `offset` và trả mảng `Order`. Thêm hai tham số tuỳ chọn:

*   `date=YYYY-MM-DD`: lọc lệnh có `created_at` trong ngày Việt Nam đó.
*   `month=YYYY-MM`: lọc lệnh có `created_at` trong tháng Việt Nam đó.
*   Hai tham số loại trừ nhau; gửi cả hai trả 400 `invalid_date_filter`. Sai định dạng trả 400 `invalid_date` hoặc `invalid_month`.
*   Không truyền tham số nào thì giữ nguyên hành vi hiện tại.
*   `limit` vẫn kẹp 1..200, `offset` vẫn không âm. Ngày thường một trang; tháng dùng `limit=200` và `offset` tăng dần. Client hiện "Tải thêm" khi trang trả đủ 200 dòng; không thêm tổng số vào response.
*   Lọc theo `created_at`, không theo `received_at` hay `done_at`. Index `idx_orders_created_at` đã có trong migration `0001`, nên không cần migration mới.
*   `Order` JSON đã có `created_at`, `area_mm2`, `area_m2`; client mở rộng `OrderRow` để đọc thêm các trường này.

## 5. Giao diện dashboard

### 5.1 Bố cục dock kiểu dockview

*   Dùng `QMainWindow` với `setDockNestingEnabled(true)`, `setTabPosition(Qt::AllDockWidgetAreas, QTabWidget::North)` và các `QDockWidget`.
*   Panel mặc định cho quản lý và điều phối:
    *   `dock_kpi`: dải tile, neo trên, toàn chiều rộng.
    *   `dock_orders`: lưới card, vùng trung tâm.
    *   `dock_by_performer`: bảng m² theo nhân viên, neo phải.
    *   `dock_report`: báo cáo chốt gần nhất, xếp tab chung vùng phải với `dock_by_performer`.
*   Panel mặc định cho nhân viên in: `dock_kpi` (ba tile) và `dock_orders`; không có `dock_by_performer`, không có `dock_report`.
*   Panel kéo, thả, đổi kích thước, xếp tab, tách cửa sổ, ẩn/hiện qua menu "Xem". Giữ title bar mặc định của `QDockWidget` để kéo/thả và float hoạt động; QSS đổi màu, font, chiều cao và thêm tay nắm thị giác.
*   Lưu bố cục bằng `saveState()` vào QSettings, khoá theo username + role + phiên bản bố cục. Nút "Đặt lại bố cục" khôi phục mặc định. Khi đổi phiên bản bố cục, bỏ state cũ thay vì cố đọc.
*   Không dựng lại `QMainWindow` khi có sự kiện live; chỉ cập nhật nội dung panel để bố cục và vị trí cuộn không nhảy.

### 5.2 Nội dung

*   Một dashboard, hai bố cục mặc định: văn phòng (quản lý, điều phối) và xưởng (nhân viên in); tile và action theo vai trò; nhãn ghi rõ phạm vi ("Toàn xưởng", "Lệnh của tôi") để cùng một nhãn không mang ba nghĩa.
*   `dock_orders` mặc định là ngày tạo hôm nay theo giờ Việt Nam; có nút chuyển Ngày/Tháng, chọn ngày, và nút "Tải lại".
*   Chế độ Ngày: tiêu đề "Lệnh tạo hôm nay" hoặc "Lệnh tạo ngày DD/MM"; danh sách lệnh có `created_at` trong ngày. Chế độ Tháng: tiêu đề "Lệnh tạo tháng MM/YYYY", nhóm theo ngày tạo, mỗi nhóm có tiêu đề ngày và số lệnh.
*   Card dựng từ `GET /api/orders` với đầy đủ trường của `Order`; lát này không thêm route chi tiết.
*   Card hiện: mã lệnh, khách hàng, người thực hiện, kích thước, số lượng, m², giờ tạo, trạng thái, action.
*   Action inline chỉ hiện khi hợp vai trò và trạng thái và không cần lý do: Phát hành (nháp, shell văn phòng), Hoàn thành (nhân viên in, một chạm). Hoàn thành bởi văn phòng và Hủy cần lý do thì mở dialog chi tiết.
*   Envelope command dựng từ trạng thái thật của card, không hardcode `expected_status`, `expected_published`.
*   Năm trạng thái bằng tiếng Việt: "Đang tải...", "Chưa có lệnh nào", "Không tải được, đang hiện dữ liệu lúc HH:MM", "Mất kết nối, đang thử lại", "Đã kết nối lại, đang cập nhật". Không hiện 0 khi chưa biết.
*   Lỗi 422/409 hiện câu tiếng Việt kèm mã lệnh và trạng thái hiện tại, sau đó tải lại card. Không hiện nguyên văn lỗi tiếng Anh của server.
*   Khóa action trên card đang cập nhật để tránh bấm hai lần.

### 5.3 Cập nhật trực tiếp

*   Client thêm `WsClient` dùng `QWebSocket`, nối sau đăng nhập tới `wss://<host>/ws` với token trong header, theo đúng kênh WebSocket của design gốc: `hello`, `resume` với `last_change_seq`, ping 25 giây, backoff 1, 2, 4 đến 30 giây.
*   Khi nhận sự kiện `draft_created`, `published`, `status_changed`, `edited`, `deleted`, client tải lại dashboard và trang danh sách hiện tại; không tải lại toàn bộ cửa sổ.
*   Chỉ báo "Trực tiếp" khi socket đang Connected và đã resume xong. Mất kết nối hiện "Mất kết nối, đang thử lại" và vẫn cho bấm "Tải lại".
*   Khi cửa sổ được focus lại sau khi mất kết nối, đồng bộ lại một lần.
*   Không dùng polling, long-poll hay timer định kỳ để thay WebSocket.

## 6. Kiểm thử để agent tự test và tự sửa

Mục tiêu: agent chạy một lệnh, đọc lỗi, sửa code, chạy lại, tới khi exit 0. Dashboard là màn hình chính nên phải có test ở cả bốn mức dưới đây, không chỉ test parser.

### 6.1 seam trong client

*   Tách `DashboardController` khỏi phần vẽ; controller nhận `IOrderApi` (interface) để test tiêm dữ liệu giả. `ApiClient` giữ nguyên cho chạy thật.
*   Tách nguồn sự kiện live sau interface `ILiveEvents`; `WsClient` là bản thật, `FakeLiveEvents` là bản test. Controller không biết `QWebSocket`.
*   `FakeOrderApi` và `FakeLiveEvents` chỉ tồn tại trong test.
*   Mọi control tương tác có `objectName` cố định: `tile_<metric>`, `card_<order_code>`, `button_publish`, `button_complete`, `button_reload`, `button_reset_layout`, `button_view_day`, `button_view_month`, `date_picker`, `input_search`, `label_status`, `label_live_status`, `dock_kpi`, `dock_orders`, `dock_by_performer`, `dock_report`.
*   Hàm thuần cho định dạng số, ánh xạ trạng thái sang action, dựng envelope command, tính khoảng ngày Việt Nam; test không cần widget.
*   Đồng hồ tiêm được (`now()`) để test ranh giới tháng và ngày.

### 6.2 Bốn mức test

| Mức | Kiểm gì | Cách chạy |
| --- | --- | --- |
| 1 | Hàm thuần: định dạng m², nhãn trạng thái, envelope từ card, khoảng ngày `created_at` | QtTest |
| 2 | Widget: tile đúng số, card theo dữ liệu giả, bấm action phát command đúng, trạng thái rỗng và lỗi, dock ẩn/hiện, lưu và khôi phục bố cục, nút đặt lại | QtTest + `FakeOrderApi` + `FakeLiveEvents` |
| 3 | Selftest headless: app thật, `QT_QPA_PLATFORM=offscreen`, server test có seed, assert tile, card, bộ lọc ngày và panel theo vai trò | exe `--selftest` mở rộng |
| 4 | E2E server thật: dựng server + SQLite seed, chạy selftest, phát một sự kiện live, assert dashboard cập nhật, dọn | script PowerShell |

Mức 2 trả lời trực tiếp câu "test có test được dashboard không": dựng `MainWindow` với `FakeOrderApi`, `QTest::mouseClick` theo `objectName`, đọc text tile và số card; `QWidget::grab()` ghi PNG khi lỗi. Dock test dùng `QTemporaryDir` cho QSettings, kiểm `saveState`/`restoreState` và `button_reset_layout`.

### 6.3 Vòng lặp agent

`scripts/tooling/client-agent-check.ps1`:

1.  Configure và build client.
2.  Chạy `ctest --output-on-failure`.
3.  Dựng server test với database seed trong `target/test-data`, chạy `printwork-client --selftest --screenshot-dir target/test-artifacts`.
4.  In tóm tắt máy đọc được: PASS/FAIL, assertion hỏng, đường dẫn ảnh. Exit 0 chỉ khi mọi bước đạt.

Goal của mỗi việc là bộ assertion trong script; agent lặp tới khi exit 0. Ảnh là artifact để đọc, không phải điều kiện so khớp pixel ở bản đầu.

### 6.4 Chống flaky

*   Mức 1-2 không gọi mạng thật.
*   Live test dùng `FakeLiveEvents` hoặc server test cục bộ; chờ bằng `QSignalSpy::wait`, không `sleep`.
*   Thư mục tạm dùng `target/test-data`, không dùng temp hệ thống.
*   Dữ liệu giả sắp xếp cố định; không assert thời gian chạy.
*   Mỗi test tự dọn database và QSettings của nó.

### 6.5 Khi nào cần UIA

Chỉ thêm pywinauto/FlaUI khi cần agent điều khiển app ngoài tiến trình hoặc kiểm tra thứ QtTest không thấy (khay, balloon, single-instance, kéo dock ra ngoài cửa sổ). Chưa nằm trong lát này; cần spike trên Win7 trước.

## 7. Bảng và card

Dashboard thay bảng làm bề mặt chính. Bảng vẫn mở được từ menu "Xem" làm dự phòng trong bản đầu:

1.  Dải tile và lưới card là mặc định sau đăng nhập.
2.  Bảng giữ nguyên dưới cờ "Chế độ bảng" trong menu; không đặt trên đường đi chính.
3.  Trước khi bỏ hẳn bảng phải có: tìm theo mã, lọc trạng thái, phân trang, dòng đếm "Đang hiện X lệnh", và số khối lượng lệnh thực tế.
4.  Việc bỏ hẳn bảng là quyết định riêng của owner sau khi dùng dashboard.

Rollback: mở "Chế độ bảng" để quay lại bảng; route server là loại additive nên không cần migrate dữ liệu client.

## 8. Verification

*   **Khớp danh sách:** với cả ba vai trò, `counts` và `area_month_mm2` của dashboard bằng tổng tính trên đúng tập `GET /api/orders` của vai trò đó.
*   **Khớp báo cáo:** `area_month_mm2` của tháng đã chốt bằng `SUM(report_lines.area_mm2)` của báo cáo cùng kỳ; `area_month_m2` chỉ lệch ở bước làm tròn hiển thị.
*   **Ranh giới tháng:** lệnh `done` lúc 23:59:59 và 00:00:00 giờ Việt Nam rơi đúng tháng.
*   **Nhãn tạm tính:** mọi tile m² sống đều có nhãn "tạm tính, chưa chốt" và số đọc được 1-2 chữ số thập phân.
*   **Quyền m²:** quản lý và điều phối thấy `workshop_area_month_mm2` và `by_performer` toàn xưởng; nhân viên in chỉ thấy `area_month_mm2` của mình, `workshop_area_month_mm2` là null và không có panel "m² theo nhân viên".
*   **Quyền lệnh:** điều phối viên chỉ thấy lệnh mình tạo trong danh sách; nhân viên in chỉ thấy lệnh mình thực hiện; quản lý thấy toàn bộ.
*   **Lọc ngày:** `date=YYYY-MM-DD` trả đúng lệnh có `created_at` trong ngày Việt Nam; `month=YYYY-MM` trả đúng tháng; gửi cả hai trả 400; không tham số giữ hành vi cũ.
*   **Xem tháng:** nhóm theo ngày tạo, thứ tự ngày giảm dần; trang đủ 200 dòng hiện "Tải thêm".
*   **Cập nhật trực tiếp:** với hai client, tạo hoặc hoàn thành lệnh ở client A, dashboard client B cập nhật mà không bấm "Tải lại"; nhãn "Trực tiếp" chỉ hiện khi socket Connected.
*   **Mất kết nối:** ngắt server, dashboard hiện "Mất kết nối, đang thử lại", giữ dữ liệu cũ; nối lại thì đồng bộ và hiện "Đã kết nối lại, đang cập nhật".
*   **Bố cục dock:** ẩn/hiện panel qua menu, kéo đổi kích thước, lưu rồi mở lại còn đúng, "Đặt lại bố cục" về mặc định; bố cục quản lý và điều phối giống nhau, bố cục nhân viên in không có panel phụ.
*   **Hành động:** envelope dựng từ card; card cũ trả 422 thì hiện thông báo tiếng Việt kèm trạng thái hiện tại và tải lại.
*   **Trạng thái tải:** mất mạng hiện "đang hiện dữ liệu lúc HH:MM", không hiện lưới trống như "không có lệnh".
*   **Hiệu năng:** không đo trong lát này; STATE ghi "chưa đo".
*   **Dashboard tĩnh:** với `FakeOrderApi`, từng tile hiện đúng số và nhãn phạm vi; báo cáo null hiện "chưa có".
*   **Dashboard action:** bấm Phát hành trên card nháp phát đúng envelope; bấm Hoàn thành ở shell xưởng; văn phòng mở dialog lý do.
*   **Dashboard lỗi:** fake API trả 422, hiện câu tiếng Việt kèm mã lệnh và trạng thái hiện tại.
*   **Vòng lặp:** `client-agent-check.ps1` exit 0 trên máy dev; selftest trên Win7 là smoke riêng.

## 9. Thứ tự triển khai

1.  **Owner duyệt addendum này.** Design gốc và SITEMAP cập nhật trạng thái. Điều kiện xong: owner duyệt văn bản.
2.  **Route server.** Tách `visible_orders`, thêm `dashboard::summary`, thêm lọc `date`/`month` cho `/api/orders`, test khớp danh sách, báo cáo và ranh giới ngày. Không đo p95.
3.  **Client live + KPI dock.** Thêm `WsClient`, `ILiveEvents`, dải tile trong `dock_kpi`, nhãn trực tiếp, năm trạng thái, nút "Tải lại", lỗi tiếng Việt; kèm harness QtTest mức 1-2 và script `client-agent-check.ps1`.
4.  **Lưới card + dock.** `dock_orders` với chế độ Ngày/Tháng, `dock_by_performer`, `dock_report`, lưu/khôi phục bố cục, action theo card; test mức 2-3.
5.  **Mặc định dashboard, bảng thành dự phòng.** Chỉ sau khi owner dùng thử và chốt.

`WsClient` nằm trong lát này, không hoãn. Design gốc đã có kênh WebSocket, `hello`, `resume`, `change_log`; addendum chỉ nối client vào kênh đó.

## 10. Quyết định owner đã chốt ngày 2026-10-29

1.  Dashboard cho mọi vai trò; quản lý và điều phối dùng chung một kiểu bố cục.
2.  Quản lý và điều phối thấy toàn bộ m² toàn xưởng; nhân viên in chỉ thấy số của mình.
3.  "Ngày" là ngày tạo lệnh hôm nay theo `created_at`; tháng xem mọi lệnh trong tháng, chủ yếu xem theo ngày.
4.  Dashboard tự cập nhật như phần mềm nhắn tin; nút "Tải lại" vẫn có.
5.  Không đo hiệu năng trên máy nào trong lát này.
6.  Giao diện theo kiểu dockview: panel kéo, thả, xếp tab, tách cửa sổ; làm bằng `QDockWidget`, không dùng React hay Chromium.
7.  Dashboard thay bảng làm bề mặt chính; bảng còn là chế độ dự phòng.

Chỉ còn chờ owner duyệt văn bản này trước khi code.

## Chú giải thuật ngữ

*   **addendum**: văn bản sửa đổi hoặc bổ sung design đã duyệt; phải được owner duyệt trước khi code.
*   **as_of**: thời điểm server tính xong số liệu, client dùng để hiện nhãn "cập nhật lúc".
*   **created_at**: thời điểm tạo lệnh, dùng cho bộ lọc "ngày" và "tháng".
*   **dashboard**: màn hình tổng quan gồm tile chỉ số, lưới card lệnh và các panel phụ.
*   **dock**: panel có thể kéo, thả, đổi kích thước, xếp tab hoặc tách cửa sổ.
*   **dockview**: thư viện bố cục web; ở đây dùng để chỉ kiểu bố cục, không dùng thư viện.
*   **FakeLiveEvents**: nguồn sự kiện giả dùng trong test, không mở WebSocket.
*   **FakeOrderApi**: bản giả của `IOrderApi` dùng trong test, không gọi mạng.
*   **headless**: chạy không cần màn hình; ở đây là `QT_QPA_PLATFORM=offscreen`.
*   **objectName**: tên định danh control Qt; test dùng để tìm và bấm.
*   **QDockWidget**: widget dock có sẵn trong Qt Widgets, dùng cho bố cục panel.
*   **QtTest**: framework test có sẵn trong Qt, chạy được headless.
*   **Qt WebSockets**: module Qt cung cấp `QWebSocket`, đã có trong bộ Qt 5.15.2.
*   **seam**: điểm tiêm thay thế trong code; ở đây là interface `IOrderApi` và `ILiveEvents`.
*   **tile**: ô hiển thị một chỉ số trên dashboard.
*   **tải tự động**: nhận thay đổi qua WebSocket và cập nhật màn hình mà không cần bấm nút.
*   **visible_orders**: quy tắc nhìn lệnh theo vai trò, dùng chung cho danh sách, chi tiết, báo cáo và fan-out.
