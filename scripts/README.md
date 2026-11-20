# Scripts

## Overview

`scripts` chứa các công cụ vận hành của PrintWork, chia thành hai nhánh độc lập. `tooling` là phần thuộc repository (hiện giữ gate kiểm chứng `verify.ps1`). `provider-switch` là bộ chuyển provider cho ứng dụng desktop, được owner xác định là phần riêng và bị loại khỏi Git của repository cha. Thư mục này không có source code trực tiếp; mỗi nhánh có contract riêng.

## Subdirectories & Boundaries

- `provider-switch`: [README](./provider-switch/README.md) — các script độc lập ngoài vòng đời Git của PrintWork.
- `tooling`: [README](./tooling/README.md) — gate kiểm chứng `verify.ps1`.

Ranh giới: `tooling` chịu vòng đời PrintWork và gate `pwsh -File scripts/tooling/verify.ps1`; `provider-switch` không chịu vòng đời đó và không được commit vào repository này.

## Chú giải thuật ngữ

- **contract**: file README mô tả interface, invariant và side effect của một thư mục.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **provider**: bên cung cấp model và API.
