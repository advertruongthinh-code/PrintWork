# PrintWork Client Sources

## Overview

Mã nguồn C++17 / Qt 5 của ứng dụng desktop PrintWork, chia hai lớp. Phần logic thuần
(parse JSON, ánh xạ role, nhãn trạng thái) nằm trong `api.h` / `api.cpp` và được build
thành static library `printwork_core` để test link trực tiếp. Phần giao diện (đăng nhập,
danh sách lệnh, tạo lệnh, đổi trạng thái) là các lớp `QWidget` / `QDialog` và được build
thành executable `printwork-client`.

Luồng chính: `LoginWindow::submit` gọi `POST /api/login`, `parseLoginResponse` quyết định
`ok`, rồi `loggedIn` mở `MainWindow`. `shellForRole` biến role thành shell "office" hoặc
"workshop"; mọi lệnh gọi HTTP sau đó đi qua `ApiClient` với header `Authorization: Bearer
<token>`.

## Interface

### Logic thuần (`api.h`, build vào `printwork_core`)

- `LoginResult` (`src/api.h:7`): `ok`, `token`, `username`, `displayName`, `role`, `error`.
- `OrderRow` (`src/api.h:16`): `id`, `code`, `customer`, `performer`, `status`.
- `LoginResult parseLoginResponse(const QByteArray &body, int httpStatus)` (`src/api.cpp:8`).
- `QVector<OrderRow> parseOrders(const QByteArray &body)` (`src/api.cpp:43`).
- `QString shellForRole(const QString &role)` (`src/api.cpp:32`).
- `QString statusLabel(const QString &status)` (`src/api.cpp:63`).

### HTTP client

- `class ApiClient : public QObject` (`src/ApiClient.h:15`)
  - `ApiClient(QString baseUrl, QString token, QObject *parent = nullptr)`.
  - `using ListCallback = std::function<void(bool, QVector<OrderRow>, QString)>` và
    `using DoneCallback = std::function<void(bool, QString)>`.
  - `void listOrders(ListCallback callback)` — `GET /api/orders?limit=100`.
  - `void createDraft(const QJsonObject &body, DoneCallback callback)` — `POST /api/orders`.
  - `void command(const QJsonObject &envelope, DoneCallback callback)` — `POST /api/commands`.
  - private `QNetworkReply *get(const QString &path)` và
    `QNetworkReply *post(const QString &path, const QJsonObject &body)` gắn header chung.

### Giao diện (`QWidget` / `QDialog`)

- `class LoginWindow : public QWidget` (`src/LoginWindow.h:11`): `setCredentials(user,
  password)`, `serverUrl()`; signal `loggedIn(token, role, displayName)` và
  `loginFailed(error)`; private slot `submit()`, `finished(QNetworkReply *)`.
- `class MainWindow : public QWidget` (`src/MainWindow.h:10`): ctor `(baseUrl, token, role,
  displayName, parent)`; private slot `refresh()`, `createOrder()`, `publishSelected()`,
  `completeSelected()`; private `selectedId()`, `sendStatus(toStatus)`.
- `class CreateOrderDialog : public QDialog` (`src/CreateOrderDialog.h:8`): ctor `(parent)`,
  `QJsonObject body() const`.
- `int main(int argc, char *argv[])` (`src/main.cpp:21`), hỗ trợ cờ `--selftest`.

### Endpoint được gọi

| Method | Path | Nơi gọi | HTTP được coi là thành công |
| --- | --- | --- | --- |
| POST | `/api/login` | `LoginWindow::submit` | 200 |
| GET | `/api/orders?limit=100` | `ApiClient::listOrders` | 200 |
| POST | `/api/orders` | `ApiClient::createDraft` | 201 |
| POST | `/api/commands` | `ApiClient::command` | 200 |

Thư mục này không có thư mục con. `apps/client/tests/` chỉ chứa `test_api.cpp` (test-only)
nên nằm ngoài phạm vi contract; target `test_api` được nhắc ở mục Verification.

## Invariants

- `parseLoginResponse` chỉ đặt `ok = true` khi cả `token` và `role` không rỗng; thiếu một
  trong hai thì `error = "Thiếu token hoặc quyền"` (`src/api.cpp:25`).
- `httpStatus != 200` trả về ngay với `error = "Đăng nhập không thành công"`, không parse
  JSON (`src/api.cpp:11`); body không phải JSON object thì
  `error = "Phản hồi không hợp lệ"` (`src/api.cpp:16`).
- `parseOrders` trả vector rỗng khi body không phải JSON array (`src/api.cpp:47`); `id` ép
  từ JSON number sang `qint64` (`src/api.cpp:53`); trường hiển thị `performer` lấy từ khoá
  `performer_display_name` (`src/api.cpp:56`).
- `shellForRole` ánh xạ `manager` và `coordinator` sang `office`, `operator` sang
  `workshop`, mọi role khác trả chuỗi rỗng (`src/api.cpp:34`). Test
  `roles_route_to_the_right_shell` là hợp đồng cho ánh xạ này.
- `statusLabel` chỉ dịch `done` và `cancelled`; mọi status khác rơi vào "Chưa hoàn thành"
  (`src/api.cpp:65`).
- Mọi request của `ApiClient` gắn `Authorization: Bearer <token>`; request POST thêm
  `Content-Type: application/json` (`src/ApiClient.cpp:37`, `src/ApiClient.cpp:45`).
- Thành công được xác định theo status code, không theo nội dung body: `createDraft` chỉ
  nhận 201, `command` và `listOrders` nhận 200 (`src/ApiClient.cpp:56`,
  `src/ApiClient.cpp:71`, `src/ApiClient.cpp:82`).
- Thông điệp lỗi trả cho UI lấy trường `error` trong JSON body nếu có, ngược lại là
  `HTTP <status>` (`src/ApiClient.cpp:12`).
- Mỗi `QNetworkReply` được `deleteLater()` ngay trong lambda `finished` sau khi đọc body
  (`src/ApiClient.cpp:55`, `src/ApiClient.cpp:70`, `src/ApiClient.cpp:81`,
  `src/LoginWindow.cpp:79`).
- `MainWindow` tính `office` một lần trong constructor bằng
  `shellForRole(role) == QLatin1String("office")`; shell office mới tạo nút "Tạo lệnh" và "Phát hành",
  shell workshop chỉ tạo nút "Hoàn thành" (`src/MainWindow.cpp:23`,
  `src/MainWindow.cpp:45`).
- `MainWindow::sendStatus` gửi `type = "change_status"` với `expected_status =
  "not_started"` và `expected_published = true` (`src/MainWindow.cpp:102`,
  `src/MainWindow.cpp:116`); `publishSelected` gửi `type = "publish_order"` với
  `expected_published = false` (`src/MainWindow.cpp:135`, `src/MainWindow.cpp:148`,
  `src/MainWindow.cpp:150`).
- `command_id` là UUID không có ngoặc nhọn, sinh mới cho mỗi lệnh
  (`QUuid::createUuid().toString(QUuid::WithoutBraces)`, `src/MainWindow.cpp:115`).
- Đổi trạng thái bắt buộc phải chọn dòng: `selectedId()` trả 0 khi không có dòng hiện tại
  và UI dừng với thông báo thay vì gửi request (`src/MainWindow.cpp:92`,
  `src/MainWindow.cpp:105`).
- `loggedIn` chỉ phát sau khi `parseLoginResponse` cho `ok` (`src/LoginWindow.cpp:92`).
  Nhánh lỗi bật lại nút, hiển thị `result.error` và phát `loginFailed` kèm status,
  `errorString()` và tối đa 200 byte đầu của body (`src/LoginWindow.cpp:83`,
  `src/LoginWindow.cpp:85`).
- Trước khi tạo `QApplication`, `QT_QPA_PLATFORM` rỗng hoặc chỉ có whitespace bị unset để
  Qt không đi tìm plugin tên rỗng (`src/main.cpp:25`).
- Chế độ `--selftest`: thoát 0 sau khi đăng nhập thành công (timer 1500 ms), thoát 3 khi
  đăng nhập lỗi, thoát 2 khi quá 20 giây (`src/main.cpp:31`, `src/main.cpp:44`,
  `src/main.cpp:51`, `src/main.cpp:59`).

## Side Effects

- Mạng: bốn endpoint ở bảng trên, qua `QNetworkAccessManager` do `ApiClient` và
  `LoginWindow` sở hữu (parented, không gọi blocking, callback chạy trên main thread).
- Đọc biến môi trường `PRINTWORK_USER` và `PRINTWORK_PASS` trong chế độ `--selftest`
  (`src/main.cpp:56`); unset `QT_QPA_PLATFORM` khi giá trị rỗng (`src/main.cpp:26`).
- Ghi đĩa: append `selftest.log` ở thư mục làm việc hiện tại khi chạy `--selftest`
  (`src/main.cpp:13`).
- Thoát tiến trình với mã 0 (bình thường hoặc selftest thành công), 2 (selftest timeout),
  3 (selftest đăng nhập lỗi).
- Token chỉ nằm trong bộ nhớ (`LoginResult`, `ApiClient::token_`); mã hiện tại không ghi
  token xuống đĩa (`src/ApiClient.h:34`).
- `MainWindow` gọi `refresh()` trong constructor và sau mỗi thao tác thành công, nên mỗi
  mutation kéo theo một lần `GET /api/orders` (`src/MainWindow.cpp:68`,
  `src/MainWindow.cpp:125`, `src/MainWindow.cpp:157`, `src/MainWindow.cpp:172`).

## Verification

- Run: `cmake --build build/client --config Release`
- Run: `ctest --test-dir build/client -C Release`
- Test target `test_api` (`apps/client/tests/test_api.cpp`) phủ `parseLoginResponse`,
  `shellForRole`, `statusLabel`, `parseOrders` và literal UTF-8 tiếng Việt.
- `ctest` cần thư mục `bin` của Qt 5 trên `PATH`; thiếu thì test thoát với `0xc0000135`
  (không nạp được DLL Qt).

## Chú giải thuật ngữ

- **contract**: phần giao diện, bất biến và tác dụng phụ mà thư mục này cam kết với phần
  còn lại của hệ thống.
- **office shell**: giao diện cho `manager` và `coordinator`, có tạo và phát hành lệnh.
- **selftest**: chế độ chạy `printwork-client --selftest` để kiểm tra đăng nhập tự động.
- **workshop shell**: giao diện cho `operator`, chỉ xem lệnh và đánh dấu hoàn thành.
