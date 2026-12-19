# Thiết kế cơ chế CI Garden & Contract Sync cho PrintWork

- **Trạng thái:** approved
- **Ngày duyệt:** 2026-12-14
- **Tác giả:** Antigravity (duyệt bởi `advertruongthinh-code`, theo dõi tại `#116`)
- **Phạm vi:** `scripts/tooling/`, `.github/workflows/`, `docs/` (không chạm mã ứng dụng `server/` hoặc `client/` ngoài việc kiểm tra đồng bộ)

## 1. Bối cảnh và 4 nỗi đau cần giải quyết

PrintWork vận hành theo mô hình AI agent thi công 100% mã nguồn và đã bật tự động merge ([pr-auto-merge.yml](../../.github/workflows/pr-auto-merge.yml)). Khi mã nguồn phát triển liên tục như một "khu vườn", các dự án 100% agent thường gặp 4 vấn đề lặp đi lặp lại:

1. **Tài liệu sống lệch mã nguồn:** Code thay đổi hành vi hoặc hợp đồng nhưng [domain.md](../domain.md), `docs/designs/*`, [AGENTS.md](../../AGENTS.md) không được cập nhật cùng lúc, khiến các phiên agent sau đọc tài liệu cũ và code sai hướng.
2. **Tiến hóa tính năng lớn làm gãy cả bộ ba Doc - Test - CI:** Một tính năng ban đầu đơn giản (như tìm kiếm từ khóa) sau nâng cấp thành kiến trúc mới (như tìm kiếm embedding và hình ảnh), hoặc Client Desktop v1 WPF tiến hóa sang Desktop v2 Embedded Web UI; bộ test cũ trở nên thiếu/sai, CI hỏng và tài liệu thiết kế bị bỏ lại phía sau.
3. **Baseline cứng nhắc lỗi thời làm đỏ PR bất ngờ sau khi duyệt local:** Trước thiết kế này, [test-mockup-parity.ps1](../../scripts/tooling/test-mockup-parity.ps1) hardcode `OfficeShellWindow.xaml Height="45"`, `OrdersWorkspaceView.xaml Height="44"` và bộ mã màu Light/Dark. Khi owner duyệt thay đổi UI có chủ đích ở local mà không có quy trình đồng bộ baseline + spec từ trước lúc push, CI sẽ báo đỏ oan trên PR.
4. **Rác tài liệu, rule và test tích tụ không ai dọn:** Tài liệu cũ không còn đường dẫn tham chiếu, đặc tả `superseded` vẫn bị dẫn làm nguồn chính, test bị skip/ignore tăng dần, hoặc module tăng mã nguồn nhưng không tăng test.

## 2. Nguyên tắc thiết kế và ràng buộc

- **100% deterministic, 0 USD chi phí phát sinh:** Toàn bộ kiểm tra chạy bằng PowerShell (`pwsh`) và Git trong pipeline sẵn có ([verify.ps1](../../scripts/tooling/verify.ps1), [ci.yml](../../.github/workflows/ci.yml) trên PC Windows / hosted runner, [nightly.yml](../../.github/workflows/nightly.yml) trên NAS DS918+; job nhẹ `issue-check`, `pr-auto-merge` và `notify-nightly-failure` cũng chạy trên NAS DS918+). Không chạy AI agent tự mở PR hàng đêm.
- **Đồng nhất Local = PR CI:** Mọi kiểm tra chặn đỏ trên PR phải chạy giống hệt nhau trong `scripts/tooling/verify.ps1 -Scope Repo` ở máy local trước khi push.
- **Một tệp cấu hình bản đồ tách biệt:** Toàn bộ khai báo vùng tính năng và UI baseline nằm tại [garden-manifest.json](../../scripts/tooling/garden-manifest.json) để dễ bảo trì khi PrintWork tiến hóa và dễ mang khuôn mẫu sang các dự án khác (như `E:\TruongThinh-Website`).
- **Chống agent lách `pr-auto-merge.yml`:** Chỉ cho phép miễn trừ tự động với sửa nhỏ nội bộ dưới ngưỡng; mọi thay đổi lớn hoặc chạm UI/API/schema/dependency nếu xin miễn trừ phải tự động gắn nhãn `hold` chờ owner duyệt tay bằng nhãn `garden-approved`.
- **Nhẹ cho fast CI và DS918+:** Kiểm tra PR chạy dưới 5 giây; kiểm tra Nightly chạy dưới 15 giây, không tăng tải biên dịch trên Celeron J3455.

## 3. Kiến trúc tổng thể (3 lớp đồng bộ)

```mermaid
flowchart LR
    M["scripts/tooling/garden-manifest.json<br/>(Zones + UI Baselines + Doc Rules + Thresholds)"]
    L1["Lớp 1: Local verify.ps1 -Scope Repo<br/>test-garden-sync.ps1 + test-mockup-parity.ps1"]
    L2["Lớp 2: PR Fast CI (ci.yml)<br/>Chặn đỏ hoặc tự gắn nhãn hold"]
    AM["pr-auto-merge.yml<br/>Chỉ merge khi CI Gate xanh và không có hold"]
    L3["Lớp 3: Nightly DS918+ (nightly.yml)<br/>audit-garden.ps1 -> 1 GitHub Issue tổng hợp"]

    M --> L1
    M --> L2
    M --> L3
    L1 -->|"Cùng 1 script & rule"| L2
    L2 --> AM
```

## 4. Đặc tả tệp cấu hình `scripts/tooling/garden-manifest.json`

Chọn định dạng JSON thuần vì `pwsh`, Node.js, Python và `jq` đều đọc gốc không cần phụ thuộc ngoài.

### 4.1. Ánh xạ 9 `zones` của PrintWork

| Zone ID | `code_globs` (tệp mã nguồn) | `living_docs` (tài liệu sống) | `required_tests` (test gắn kèm) | `high_impact_globs` (cấm tự miễn trừ) | `ci_jobs` |
| --- | --- | --- | --- | --- | --- |
| `server-orders-catalogs` | `server/src/domain.rs`, `server/src/routes/orders.rs`, `server/src/routes/catalogs.rs`, `server/src/db/orders.rs`, `server/src/db/catalogs.rs`, `server/src/events.rs`, `server/src/reports.rs`, `server/src/db/reports.rs` | `docs/domain.md`, `docs/designs/printwork-v1-rebuild.md`, `docs/designs/printwork-v1x-catalog-and-order-statistics.md` | `server/tests/integration_api.rs`, `server/src/**` (inline `#[cfg(test)]`) | `server/src/routes/**`, `server/src/domain.rs`, `server/Cargo.toml` | `server-linux`, `server-windows` |
| `server-auth-roles` | `server/src/auth.rs`, `server/src/role_mapping.rs`, `server/src/krb5_shim.c`, `server/src/db/sessions.rs`, `server/src/routes/mod.rs`, `server/src/routes/system.rs`, `server/src/config.rs`, `server/src/lib.rs`, `server/src/main.rs`, `server/src/error.rs` | `docs/domain.md`, `docs/designs/printwork-v1x-deployer-and-ad-role-mapping.md`, `docs/designs/printwork-v1x-wave7-network-zone-and-columns.md` | `server/tests/integration_api.rs`, `server/tests/fixtures/role_mapping_vectors.json`, `server/src/role_mapping.rs` (inline `#[cfg(test)]`) | `server/src/auth.rs`, `server/src/role_mapping.rs`, `server/src/krb5_shim.c`, `server/src/routes/mod.rs`, `server/Cargo.toml` | `server-linux`, `server-windows` |
| `server-files-thumbs` | `server/src/files.rs`, `server/src/nas_probe.rs`, `server/src/thumbs.rs`, `server/src/db/dropzone.rs`, `server/src/db/audit.rs`, `crates/printwork-thumbs/**` | `docs/domain.md`, `docs/designs/printwork-v1-rebuild.md`, `docs/designs/printwork-v1x-ux-overhaul.md` | `server/tests/integration_api.rs`, `crates/printwork-thumbs/src/**` (inline `#[cfg(test)]`) | `server/src/files.rs`, `crates/printwork-thumbs/Cargo.toml` | `server-linux`, `server-windows` |
| `server-db-migrations` | `server/migrations/**`, `server/src/db/mod.rs` | `docs/domain.md`, `docs/designs/printwork-v1-rebuild.md`, `docs/designs/printwork-v1x-catalog-and-order-statistics.md` | `server/tests/integration_api.rs`, `server/src/db/**` (inline `#[cfg(test)]`) | `server/migrations/**`, `server/src/db/mod.rs` | `server-linux`, `server-windows` |
| `client-core-contracts` | `client/src/PrintWork.Core/**` | `docs/domain.md`, `docs/designs/client-ux-upgrade.md`, `docs/designs/printwork-v1x-wave6-connectivity-ui.md`, `docs/designs/printwork-v1x-wave7-network-zone-and-columns.md` | `client/tests/PrintWork.Core.Tests/**` | `client/src/PrintWork.Core/Contracts/**`, `client/src/PrintWork.Core/*.csproj` | `client-windows` |
| `client-desktop-ui` | `client/src/PrintWork.Desktop/**` | `docs/designs/printwork-v1x-client-ui-overhaul.md`, `docs/designs/printwork-v1x-ux-overhaul.md`, `docs/designs/printwork-v1x-wave6-connectivity-ui.md` | `client/tests/PrintWork.Core.Tests/**`, `client/tests/PrintWork.InteractiveAudit/**`, `scripts/tooling/test-mockup-parity.ps1`, `scripts/tooling/garden-manifest.json` | `client/src/PrintWork.Desktop/Themes/**`, `client/src/PrintWork.Desktop/Views/**`, `client/src/PrintWork.Desktop/Controls/**`, `client/src/PrintWork.Desktop/*.csproj` | `client-windows`, `repo-and-security` |
| `client-deployer` | `client/src/PrintWork.Deployer/**`, `client/src/PrintWork.Deployer.Core/**`, `client/src/PrintWork.Deployer.Remote/**` | `docs/designs/printwork-v1x-deployer-and-ad-role-mapping.md`, `docs/domain.md` | `client/tests/PrintWork.Deployer.Core.Tests/**`, `client/tests/PrintWork.Deployer.Remote.Tests/**`, `client/tests/PrintWork.Deployer.InteractiveAudit/**` | `client/src/PrintWork.Deployer.Core/Contracts/**`, `client/src/PrintWork.Deployer/Views/**`, `client/src/PrintWork.Deployer*/**/*.csproj` | `client-windows` |
| `deploy-infra` | `deploy/**`, `installer/**` | `docs/domain.md`, `docs/designs/printwork-v1-rebuild.md`, `docs/designs/printwork-v1x-deployer-and-ad-role-mapping.md`, `README.md` | `scripts/tooling/test-compose-config.ps1`, `scripts/tooling/test-deploy-manifest.ps1` | `deploy/**`, `installer/**` | `docker-smoke`, `repo-and-security` |
| `ci-tooling` | `.github/workflows/**`, `.agents/hooks/**`, `.githooks/**`, `scripts/tooling/**` | `AGENTS.md`, `docs/hooks.md`, `docs/designs/ci-garden-and-contract-sync.md` | `scripts/tooling/test-*.ps1`, `scripts/tooling/verify.ps1` | `.github/workflows/**`, `.agents/hooks/**`, `.githooks/**`, `scripts/tooling/verify.ps1`, `scripts/tooling/garden-manifest.json`, `scripts/tooling/test-garden-sync.ps1`, `scripts/tooling/test-mockup-parity.ps1`, `scripts/tooling/audit-garden.ps1` | `repo-and-security` |

Ghi chú Rust inline test: trên tệp `server/src/*.rs` hoặc `crates/*/src/*.rs`, `test-garden-sync.ps1` chỉ tính `hasTestUpdate = true` khi diff thực sự có dòng thay đổi bên trong khối `#[cfg(test)]` hoặc hàm có `#[test]` (hoặc chạm tệp trong `server/tests/**`), không tính việc sửa mã production cùng tệp là đã cập nhật test.

### 4.2. Khối `ui_baselines`

Toàn bộ kiểm tra mockup parity (`frozen_brushes`, `contains`, `not_contains` của `Light.xaml`, `Dark.xaml`, `BaseStyles.xaml`, `OfficeShellWindow.xaml`, `OrdersWorkspaceView.xaml`, `DropzoneExplorerView.xaml`, `PrintWork.Deployer/App.xaml`) được khai báo trong `garden-manifest.json` kèm `id` và `spec_ref`.

- Khi owner duyệt thay đổi UI chủ đích ở local, `verify.ps1 -Scope Repo` báo ngay `id` baseline bị lệch và `spec_ref` cần cập nhật.
- Đổi hoặc xóa mục trong `ui_baselines` mà không sửa `spec_ref` tương ứng sẽ bị chặn đỏ ngay ở local lẫn PR CI.

## 5. Chi tiết Lớp 1 & Lớp 2 (`test-garden-sync.ps1` + `ci.yml`)

5 kiểm tra deterministic trong `scripts/tooling/test-garden-sync.ps1`:

1. **Manifest schema & unmapped code check:** Mọi tệp trong `living_docs`, `spec_ref`, `ui_baselines[].file` phải tồn tại; mọi tệp mã mới/sửa dưới `unmapped_code_roots` (`server/src/`, `server/migrations/`, `crates/`, `client/src/`, `deploy/`) phải thuộc ít nhất 1 zone.
2. **Toàn vẹn tài liệu sống (`doc_integrity`):** Không có liên kết Markdown nội bộ gãy trong `AGENTS.md`, `README.md`, `docs/*.md`, `docs/designs/*.md` (trừ tài liệu trạng thái `superseded` trong `SITEMAP.md`); mọi tệp trong `docs/designs/*.md` (trừ `SITEMAP.md`) phải có trong bảng `SITEMAP.md` và không có dòng trỏ tới tệp không tồn tại.
3. **Khớp nối `ui_baselines` <-> `spec_ref`:** Đổi/xóa baseline bắt buộc phải cập nhật `spec_ref` tương ứng trong cùng PR.
4. **Cổng đồng bộ Zone Contract + chống lách auto-merge:**
   - Với mỗi zone bị chạm mã nguồn, PR phải cập nhật cả `living_docs` lẫn `required_tests` của zone đó (nếu thiếu ít nhất một trong hai, chuyển sang kiểm tra miễn trừ).
   - **Miễn trừ tự động (PASS, cho auto-merge):** thỏa đủ 4 điều kiện: không chạm `high_impact_globs`, không thêm/xóa tệp mã trong zone, tổng dòng mã đổi trong zone `<= 30`, và có dòng khai báo hợp lệ `Garden-Exempt: <refactor-only|internal-bugfix|formatting-only> | <reason >= 10 chars>` trong PR body, commit message hoặc biến môi trường `PRINTWORK_GARDEN_EXEMPT`.
   - **Vượt ngưỡng nhưng xin miễn trừ (`Garden-Exempt-Request: <reason>`):** nếu chưa có nhãn `garden-approved` (do owner gắn), PR CI trên PR nội bộ sẽ tự động gắn nhãn **`hold`** (chặn `pr-auto-merge.yml`), đăng/cập nhật comment marker `<!-- printwork-garden-gate -->` và chặn `CI Gate` cho tới khi owner gắn `garden-approved` hoặc agent bổ sung đủ doc/test.
5. **Chống làm yếu bộ test:** Tổng số test bị bỏ qua (`#[ignore]`, `[Fact(Skip`, `[Theory(Skip`) tăng thêm so với base mà không cập nhật `living_docs` hoặc chưa có nhãn `garden-approved` -> chặn đỏ.

## 6. Chi tiết Lớp 3 — Nightly Garden Audit (`audit-garden.ps1` + `nightly.yml`)

Chạy trên `main` (`fetch-depth: 0`) trong job nhẹ của `nightly.yml` (và hỗ trợ `workflow_dispatch`):

1. **Độ trễ doc theo lịch sử Git (`git merge-base --is-ancestor`):** Nếu shallow clone thì báo `can't tell (shallow clone)`; ngược lại liệt kê zone có `>= 5` commit chạm `code_globs` sau lần cập nhật gần nhất của `living_docs` hoặc trễ quá `45` ngày có churn.
2. **Tỷ lệ test/code theo zone:** Cảnh báo zone có 0 test hoặc mã nguồn chưa nằm trong zone nào.
3. **Tài liệu và script mồ côi / `superseded` bị dẫn sai:** Quét `docs/` và `scripts/tooling/*.ps1`.
4. **Sổ nợ test skip và PR miễn trừ:** Liệt kê toàn bộ test đang skip/ignore, `shortcut:`, và các PR dùng `Garden-Exempt` / `garden-approved` trong 14 ngày gần nhất.
5. **Trạng thái `ui_baselines`:** Chạy `test-mockup-parity.ps1` xác nhận baseline sạch.

Đầu ra duy nhất: tìm issue đang mở theo marker `<!-- printwork-garden-report -->` (tiêu đề `[CI Garden] Periodic docs & test health report`, nhãn `type:chore`, `stage:drift-check`); cập nhật đè thân issue nếu còn phát hiện (kèm checklist chuẩn của `issue-check.yml`), hoặc tự động đóng issue nếu vườn sạch 100%.

Ghi chú vận hành runner & quan sát PR: trên DS918+, job `nightly-server-linux` chỉ chạy `verify.ps1 -Scope Server` (vì `-Scope Repo` đã chạy nhanh trên PC Windows mỗi PR/push, tránh tốn ~30 phút khởi chạy `pwsh` trên Celeron J3455), `nas-runner` không cài `docker-compose-v2` (đã có sẵn plugin trong base image), thêm `usermod -aG root runner` để user `runner` truy cập được `/var/run/docker.sock` (`GID=0` trên Synology DSM) khi `RUN_AS_ROOT=false`, và không đặt `cpus:` (kernel 4.4 DSM không hỗ trợ CPU CFS quota); container dùng `restart: always` vì DSM dừng container khi tắt máy như một lần stop thủ công, nên `unless-stopped` không bật lại runner sau reboot (#147). Các job nhẹ `check-issue-structure`, `sync-auto-merge` và `notify-nightly-failure` ưu tiên runner DS918+ (rồi PC Windows, rồi `ubuntu-latest`) để không kẹt khi PC tắt; `repo-and-security`, `ci-gate` và các job build/test vẫn ở PC Windows, ranh giới này do `test-nas-runner-config.ps1` kiểm tra. `pr-auto-merge.yml` dùng `pull_request` (`unlabeled`, `ready_for_review`) + `workflow_run` thay cho `pull_request_target`, và agent ưu tiên theo dõi PR bằng `gh event listen` thay vì watcher polling.

## 7. Rủi ro và phương án hoàn tác

- **False positive khi áp dụng ban đầu:** Hiệu chỉnh `code_globs` và `max_auto_exempt_lines` (30 dòng) bằng diễn tập trên các commit gần đây của `main` trước khi merge.
- **Hoàn tác:** Toàn bộ cơ chế nằm tách bạch trong `garden-manifest.json`, `test-garden-sync.ps1`, `audit-garden.ps1` và các lời gọi gọn trong `verify.ps1`, `ci.yml`, `nightly.yml`; có thể revert trong 1 PR mà không ảnh hưởng mã sản phẩm.
