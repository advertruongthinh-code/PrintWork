# apps

## Overview

Nhóm các ứng dụng chạy được của PrintWork. Hiện chỉ có một subtree là `client`, ứng dụng
desktop Qt 5. Thư mục này không chứa source file trực tiếp; mọi mã C++ nằm dưới
`apps/client/src`, và build manifest duy nhất là `apps/client/CMakeLists.txt`.

## Subdirectories & Boundaries

- client: [./client/README.md](./client/README.md) - CMake project `PrintWorkClient`: build
  target `printwork-client` (Qt Widgets), library `printwork_core` (logic thuần) và test
  `test_api`; toàn bộ mã nguồn nằm trong `client/src` với contract riêng.

## Invariants

- Chỉ có một subtree con là `client`; không có mã hay manifest nào ở cấp `apps`.
- Mọi file nguồn C++ của ứng dụng được khai báo tường minh trong
  `apps/client/CMakeLists.txt`, nên thêm file mới bắt buộc phải sửa manifest đó.
- Ứng dụng build ra artifact ngoài source tree (build dir `build/client` ở gốc repo),
  không có output nằm trong `apps`.

## Side Effects

- Không có: thư mục này không chứa mã thực thi, không đọc ghi file, không gọi mạng.

## Verification

- Run: `cmake --build build/client --config Release`
- Run: `ctest --test-dir build/client -C Release`

## Chú giải thuật ngữ

- **build manifest**: file khai báo target build, ở đây là `apps/client/CMakeLists.txt`.
- **contract**: phần giao diện, bất biến và tác dụng phụ mà thư mục này cam kết.
- **subtree**: nhánh thư mục con được tài liệu hóa trong cùng lượt bootstrap.
- **target**: đơn vị build của CMake (library, executable, test).
