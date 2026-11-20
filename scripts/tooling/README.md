# Tooling

`scripts/tooling` chứa gate kiểm chứng của repository PrintWork ([verify.ps1](./verify.ps1)). Script chạy bằng PowerShell 7 và không chứa mã nguồn sản phẩm.

## Kiểm tra hiện có trong `verify.ps1`

1. Giữ kết thúc dòng `LF` cho mọi file `server/migrations/*.sql` (khi có thư mục migration).
2. Chặn file ngoài SSoT (`docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/`) và file nhạy cảm (`.env`, `*.keytab`, `*.pem`, `*.key`) lọt vào Git.
3. Chặn ký tự emoji trong toàn bộ file text đang được Git theo dõi.
4. Kiểm tra chuẩn SemVer (`X.Y.Z` hoặc `X.Y.Z-rc.N`) cho file `VERSION` ở gốc repo (khi có).
5. Tự động chạy bộ test dự án khi có mã nguồn (sẽ mở rộng theo tech stack mới sau khi chốt).

## Cách chạy

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Gate đạt khi trả về `exit 0`.
