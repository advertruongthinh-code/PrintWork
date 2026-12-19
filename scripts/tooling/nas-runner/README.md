# Runner Nightly cho Synology DS918+

Container GitHub Actions runner chạy lịch **nightly** (`02:00` giờ Việt Nam, workflow `.github/workflows/nightly.yml`) trên NAS xưởng DS918+. Ngoài nightly, runner nhận các job nhẹ chỉ gọi `gh` hoặc kiểm cấu trúc: `check-issue-structure` (`issue-check.yml`), `sync-auto-merge` (`pr-auto-merge.yml`) và `notify-nightly-failure` (`nightly.yml`), để các job này không kẹt khi PC Windows tắt. Không dùng cho fast CI nặng mỗi PR (`repo-and-security`, `ci-gate` và các job build/test) để tránh nghẽn RAM/CPU (Celeron J3455) của dịch vụ SMB `SanXuat`; `scripts/tooling/test-nas-runner-config.ps1` kiểm tra ranh giới này.

Runner chỉ chạy một job một lúc, nên job nhẹ có thể phải chờ khi nightly đang chạy (khoảng 7 đến 19 phút quanh `02:00` giờ Việt Nam). Tên runner `ds918-nightly` và nhãn `nightly` giữ nguyên theo lịch sử để không phải đăng ký lại runner.

## Cài đặt trên DS918+

1. Chép thư mục này lên NAS (ví dụ `/volume1/Setup/pw-nas-runner`).
2. Tạo `.env` từ mẫu và khóa quyền đọc:
   ```sh
   cp .env.example .env
   chmod 600 .env
   ```
   Điền `ACCESS_TOKEN` (PAT có quyền tối thiểu `Administration: Read and write` hoặc classic `repo` chỉ cho PrintWork; không bao giờ commit `.env`).
3. Kiểm tra GID của `/var/run/docker.sock` (`stat -c '%g' /var/run/docker.sock`) và điền vào `DOCKER_GID` trong `.env`.
4. Khởi chạy:
   ```sh
   docker compose up -d --build
   ```
5. Bật repository variable `USE_SELF_HOSTED_NAS=true` trên GitHub để điều phối `nightly.yml` về nhãn `self-hosted, linux, nas-ds918`. Runner đăng ký thêm nhãn chung `printwork-light` (PC Windows cũng có nhãn này) để nhận các job nhẹ khi `RUNNER_MODE=local`; xem mục "Chọn runner" trong `docs/hooks.md`.

## Ghi chú an toàn

- **Chỉ bật `USE_SELF_HOSTED_NAS=true` khi repo ở chế độ Private** hoặc không nhận PR từ fork công khai không tin cậy.
- Container đặt `restart: always`, không dùng `unless-stopped`: khi DSM tắt hoặc khởi động lại, nó dừng container như một lần stop thủ công nên `unless-stopped` không bật lại runner (sự cố 2026-12-19, #147). Với container đang chạy, đổi tại chỗ bằng `sudo docker update --restart=always printwork-nas-runner`. Bật thêm "Enable auto-restart" cho container trong DSM Container Manager.
- Container chạy `RUN_AS_ROOT=false` (hạ quyền sang `runner` qua `gosu`), gắn `group_add` cho `docker.sock`, dùng Docker named volumes (tránh lỗi quyền host) và giới hạn `mem_limit: 2500m`, `CARGO_BUILD_JOBS=2` (không đặt `cpus:` vì kernel 4.4 của DSM chưa bật CPU CFS quota) để giữ dư địa cho tác vụ xưởng.
- Lưu ý: khi chạy `docker build` trong `deploy/Dockerfile`, mặc định `cargo build` chạy theo số luồng CPU trong stage build nếu chưa truyền `ARG CARGO_BUILD_JOBS`; nếu NAS chỉ gắn 4 GB RAM chưa nâng cấp, nên giữ swap DSM hoặc mở task nâng cấp `ARG CARGO_BUILD_JOBS=2` cho `deploy/Dockerfile` sau.
