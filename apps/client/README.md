# PrintWork Client

## Overview

Dự án CMake `PrintWorkClient` (C++17, Qt 5) của ứng dụng desktop PrintWork. Thư mục này
chỉ có build manifest, script chạy và các thư mục con: toàn bộ mã nguồn nằm trong `src/`,
test nằm trong `tests/` (test-only, ngoài phạm vi contract).

`CMakeLists.txt` chia ba target: static library `printwork_core` (logic thuần, test link
được), executable `printwork-client` (giao diện Qt Widgets, cờ `WIN32`), và executable
`test_api` được đăng ký với CTest.

## Interface

### Build target (`CMakeLists.txt`)

| Target | Loại | Nguồn | Link |
| --- | --- | --- | --- |
| `printwork_core` | STATIC library | `src/api.cpp` | `Qt5::Core`; include dir `src` là PUBLIC |
| `printwork-client` | executable `WIN32` | `src/main.cpp`, `src/LoginWindow.cpp`, `src/ApiClient.cpp`, `src/CreateOrderDialog.cpp`, `src/MainWindow.cpp` | `printwork_core`, `Qt5::Widgets`, `Qt5::Network` |
| `test_api` | executable + test `test_api` | `tests/test_api.cpp` | `printwork_core`, `Qt5::Test` |

### Thư mục con

- src: [./src/README.md](./src/README.md) - contract của toàn bộ mã nguồn C++: `api.h`,
  `ApiClient`, `LoginWindow`, `MainWindow`, `CreateOrderDialog`, `main.cpp`.

### Script

- `run-client.cmd`: xoá `QT_QPA_PLATFORM` trong shell hiện tại rồi `start` bản
  `printwork-client.exe` cạnh script (`%~dp0`), để biến môi trường còn sót từ lần chạy
  offscreen không chặn khởi động.

## Invariants

- `printwork_core` chỉ chứa `src/api.cpp` và export `src` làm include directory PUBLIC,
  nên target khác dùng `api.h` mà không cần khai báo include path riêng
  (`CMakeLists.txt:14`, `CMakeLists.txt:17`).
- `CMAKE_AUTOMOC ON` bắt buộc: mọi lớp có `Q_OBJECT` phải nằm trong danh sách nguồn của
  target để automoc sinh mã moc (`CMakeLists.txt:6`).
- Chuẩn ngôn ngữ là C++17 và không được hạ xuống
  (`CMAKE_CXX_STANDARD 17`, `CMAKE_CXX_STANDARD_REQUIRED ON`, `CMakeLists.txt:4`, `CMakeLists.txt:5`).
- Trên MSVC phải giữ cờ `/utf-8`; thiếu cờ này literal tiếng Việt bị giải mã theo code
  page hệ thống (`CMakeLists.txt:9`), và test `vietnamese_literals_are_utf8` canh đúng
  điều đó.
- Configure cần đủ ba component Qt 5 `Widgets`, `Network`, `Test`
  (`find_package(Qt5 REQUIRED ...)`, `CMakeLists.txt:12`).
- `test_api` chỉ được CTest thấy khi có `enable_testing()` và `add_test(NAME test_api
  COMMAND test_api)` (`CMakeLists.txt:29`, `CMakeLists.txt:32`).
- `printwork-client` là target `WIN32` nên không mở console khi chạy bình thường
  (`CMakeLists.txt:20`).

## Side Effects

- Build sinh artifact trong build directory ngoài source tree; không có file sinh ra bên
  trong `apps/client`. Build dir đang dùng là `build/client` ở gốc repo, cache ghi
  `CMAKE_HOME_DIRECTORY=E:/PrintWork/apps/client` và generator `Visual Studio 17 2022`.
- `run-client.cmd` sửa biến môi trường của shell gọi nó (`set "QT_QPA_PLATFORM="`) và
  khởi chạy tiến trình con `printwork-client.exe`.
- Ứng dụng khi chạy gọi mạng, đọc biến môi trường và ghi `selftest.log` ở chế độ
  `--selftest`; chi tiết nằm trong [./src/README.md](./src/README.md).

## Verification

- Run: `cmake --build build/client --config Release`
- Run: `ctest --test-dir build/client -C Release`
- Test duy nhất hiện tại: `test_api` (`tests/test_api.cpp`).
- `ctest` cần thư mục `bin` của Qt 5 trên `PATH` (cache ghi
  `C:/Qt/5.15.2/msvc2019_64`); thiếu thì `test_api` thoát với `0xc0000135` vì không nạp
  được DLL Qt.

## Chú giải thuật ngữ

- **automoc**: bước CMake tự sinh mã moc cho các lớp có `Q_OBJECT`.
- **build directory**: thư mục ngoài source tree chứa artifact, ở đây là `build/client`.
- **contract**: phần giao diện, bất biến và tác dụng phụ mà thư mục này cam kết.
- **target**: đơn vị build của CMake (library, executable, test).
