# Scripts

## Overview

`scripts` chứa các công cụ vận hành của PrintWork, chia thành hai nhánh độc lập. `tooling` là phần thuộc repository: gate kiểm chứng, kiểm tra môi trường, Graphify và Serena. `provider-switch` là bộ chuyển provider cho ứng dụng desktop, được owner xác định là phần riêng và bị loại khỏi Git của repository cha. Thư mục này không có source code trực tiếp; mỗi nhánh có contract riêng.

## Subdirectories & Boundaries

- provider-switch: [README](./provider-switch/README.md) - tám wrapper PowerShell cài/khôi phục DeepSeek hoặc KIE cho Claude Desktop và Codex, cùng `switch.py` ghi cấu hình cục bộ. Không tạo backup, không gọi inference.
- tooling: [README](./tooling/README.md) - bootstrap, gate `verify.ps1`, `doctor.ps1`, kiểm tra cập nhật, Graphify (freshness, hook, watcher, MCP Cloud, proxy giao thức) và đồng bộ ngôn ngữ Serena.

Ranh giới: `tooling` chịu vòng đời PrintWork và gate `pwsh -File scripts/tooling/verify.ps1`; `provider-switch` không chịu vòng đời đó, không được commit vào repository này và chỉ kiểm thử bằng cấu hình giả.

## Chú giải thuật ngữ

- **contract**: file README mô tả interface, invariant và side effect của một thư mục.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **Graphify**: công cụ lập chỉ mục code thành graph để tra cứu.
- **provider**: bên cung cấp model và API.
- **Serena**: MCP server cung cấp tool phân tích code theo ngôn ngữ.
