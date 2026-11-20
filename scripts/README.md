# Scripts

## Tổng quan

`scripts` chứa công cụ vận hành của PrintWork, chia thành hai nhánh độc lập: `tooling` thuộc vòng đời Git của repository (chứa gate `verify.ps1`), và `provider-switch` là thư mục độc lập bị loại khỏi Git.

## Thư mục con

- `tooling`: [README.md](./tooling/README.md) — gate kiểm chứng `verify.ps1`.
- `provider-switch`: thư mục độc lập ngoài Git, không thuộc vòng đời PrintWork.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
