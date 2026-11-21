# Tooling

`scripts/tooling` chứa gate kiểm chứng của repository PrintWork ([verify.ps1](./verify.ps1)). Script chạy bằng PowerShell 7 và không chứa mã nguồn sản phẩm.

## Kiểm tra hiện có trong `verify.ps1`

1. Giữ kết thúc dòng `LF` cho mọi file `server/migrations/*.sql` (khi có thư mục migration).
2. Chặn file ngoài SSoT (`docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/`) và file nhạy cảm (`.env`, `*.keytab`, `*.pem`, `*.key`) trong repository.
3. Chặn ký tự emoji trong toàn bộ file text thuộc phạm vi theo dõi của Git (bao gồm file mới chưa `git add`).
4. Chặn ký tự tiếng Việt có dấu trong file mã nguồn (`.rs`, `.cs` trừ `*.Designer.cs`, `.xaml`, `.ps1`, `.sql`, ...), yêu cầu tách chuỗi hiển thị giao diện sang `.resx` và viết code/comment/log bằng tiếng Anh.
5. Kiểm tra chuẩn SemVer (`X.Y.Z` hoặc `X.Y.Z-rc.N`) cho file `VERSION` ở gốc repo (khi có).
6. Chạy cổng kiểm chứng Rust khi có `Cargo.toml`: `cargo fmt --all -- --check`, `cargo clippy --workspace --all-targets -- -D warnings`, `cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used`, và `cargo test --workspace`.
7. Chạy cổng kiểm chứng C# `.NET` khi có `.sln` hoặc `.csproj`: `dotnet build --configuration Release` với `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, và `dotnet test --no-build`.

## Cách chạy

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Gate đạt khi trả về `exit 0`.
