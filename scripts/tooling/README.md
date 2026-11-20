# Tooling

## Overview

`scripts/tooling` chứa gate kiểm chứng của repository PrintWork (`verify.ps1`). Thư mục này chạy bằng PowerShell 7 và Rust toolchain cục bộ; không có application code sản phẩm trong thư mục này.

## Interface

| File | Điểm vào | Vai trò |
| --- | --- | --- |
| [verify.ps1](./verify.ps1) | Không tham số | Gate của repo: kiểm tra LF trên migration SQL, cấu trúc phẳng của `docs/reports/`, và chạy `cargo test --workspace` |

## Invariants

- `verify.ps1` đặt `Set-StrictMode -Version Latest` và `$ErrorActionPreference = "Stop"`.
- Mọi file `server/migrations/*.sql` phải giữ kết thúc dòng `LF` (`\n`); phát hiện `CRLF` thì fail ngay để tránh lỗi lệch checksum khi build container Linux.
- `docs/reports/` không được chứa thư mục con lồng nhau.
- `verify.ps1` chỉ exit `0` khi toàn bộ kiểm tra và `cargo test --workspace` đều đạt.

## Side Effects

- `cargo test --workspace` biên dịch workspace Rust và chạy các test trong `server/`, có thể tạo hoặc cập nhật dữ liệu build/test trong `target/`.

## Verification

- Run: `pwsh -File scripts/tooling/verify.ps1`
- Gate đạt khi exit `0`.

## Chú giải thuật ngữ

- **checksum**: giá trị băm SHA-256 của file migration dùng để phát hiện thay đổi ngoài ý muốn.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **LF**: ký tự xuống dòng Unix (`\n`), bắt buộc cho file SQL migration.
