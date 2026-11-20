# Tooling

## Tổng quan

`scripts/tooling` chứa gate kiểm chứng của repository PrintWork ([verify.ps1](./verify.ps1)). Script chạy bằng PowerShell 7 và không chứa mã nguồn ứng dụng sản phẩm.

## Giao diện

| File | Điểm vào | Vai trò |
| --- | --- | --- |
| [verify.ps1](./verify.ps1) | Không tham số | Kiểm tra chuẩn `LF` trên `server/migrations/*.sql` (nếu có), chặn file ngoài SSoT hoặc secret lọt vào Git, và chạy `cargo test --workspace` khi có `Cargo.toml` |

## Kiểm chứng

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Gate đạt khi trả về `exit 0`.

## Chú giải thuật ngữ

- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **LF**: ký tự xuống dòng Unix (`\n`), bắt buộc cho file SQL migration.
- **SSoT**: nguồn chân lý duy nhất, giới hạn loại file được phép đẩy lên GitHub.
