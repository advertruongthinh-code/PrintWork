# Tooling

`scripts/tooling` chứa gate kiểm chứng của repository PrintWork ([verify.ps1](./verify.ps1)). Script chạy bằng PowerShell 7 và không chứa mã nguồn sản phẩm.

## Kiểm tra hiện có trong `verify.ps1`

1. Giữ kết thúc dòng `LF` cho mọi file `server/migrations/*.sql` (khi có thư mục migration).
2. Chặn file ngoài SSoT (`docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/`) và file nhạy cảm (`.env`, `*.keytab`, `*.pem`, `*.key`) trong repository.
3. Chặn ký tự emoji trong toàn bộ file text thuộc phạm vi theo dõi của Git (bao gồm file mới chưa `git add`).
4. Chặn ký tự tiếng Việt có dấu trong file mã nguồn (`.rs`, `.cs` trừ `*.Designer.cs`, `.xaml`, `.ps1`, `.sql`, ...), yêu cầu tách chuỗi hiển thị giao diện sang `.resx` và viết code/comment/log bằng tiếng Anh.
5. Kiểm tra chuẩn SemVer (`X.Y.Z` hoặc `X.Y.Z-rc.N`) cho file `VERSION` ở gốc repo (khi có).
6. Kiểm tra các target `-File` trong `.agents/hooks.json` và tự kiểm thử (self-test) hai hook `.agents/hooks/pre-tool-guard.ps1` (gồm khóa `verify-stamp.json` khi `git commit`/`push`) và `.agents/hooks/stop-quality-gate.ps1` (khóa `verify-stamp.json`, `ui-smoke-stamp.json`, skill UI, đọc ảnh PNG và review độc lập).
7. Chạy cổng kiểm chứng Rust khi có `Cargo.toml`: `cargo fmt --all -- --check`, `cargo clippy --workspace --all-targets -- -D warnings`, `cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used`, và `cargo test --workspace`.
8. Chạy cổng kiểm chứng C# `.NET` khi có `.sln` hoặc `.csproj`: `dotnet build --configuration Release` với `TreatWarningsAsErrors=true`, `EnforceCodeStyleInBuild=true`, và `dotnet test --no-build`.
9. Khi chạy `-Scope Client` (hoặc `All`) trên Windows cục bộ (ngoài GitHub Actions), tự động gọi `ui-smoke.ps1 -SkipBuild` + `PrintWork.InteractiveAudit.exe` (trừ khi truyền `-SkipUiSmoke`) để xuất ảnh chụp thật Light/Dark, kiểm tương tác/binding/cắt chữ tiêu đề cột và ghi dấu SHA-256 vào `.dev/runs/latest/ui-smoke-stamp.json`.
10. Ghi `.dev/runs/latest/verify-stamp.json` khi toàn bộ bước trên đạt xanh.

## Cách chạy

```powershell
pwsh -File scripts/tooling/verify.ps1
pwsh -File scripts/tooling/ui-smoke.ps1
```

Gate đạt khi trả về `exit 0`.
