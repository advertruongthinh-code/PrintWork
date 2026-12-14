# Thủ tục vận hành cho AI Agent — PrintWork

Tài liệu tham chiếu chi tiết tách từ [AGENTS.md](../AGENTS.md). Chỉ đọc mục liên quan khi cần.

## 1. Worktree và PR

- Mỗi phiên làm việc dùng một worktree riêng:
  - Claude: `EnterWorktree`.
  - Codex / Antigravity: `git worktree add .claude/worktrees/<tên> -b <nhánh>` rồi `git worktree lock --reason "<agent> session <tên> (pid <pid>)"`.
  - Worktree chỉ đọc / QA / chụp ảnh dùng `--detach`, không tạo nhánh.
- Trước khi merge PR: gộp `origin/main` mới nhất, chạy lại `verify.ps1` theo phạm vi, đảm bảo CI đạt (vùng nhạy cảm có thêm 1 lượt review độc lập/bảo mật); repo tự bật auto-merge cho mọi PR không có nhãn `hold` (qua ruleset `main-ci-gate` khi Public và `workflow_run` sau `PrintWork CI` khi Private miễn phí).
- **Tự dọn worktree** ngay khi PR merge/đóng hoặc việc chỉ đọc xong (không gỡ worktree `locked` của phiên khác còn sống):
  1. Đưa bằng chứng lên issue hoặc chép vào `.dev/` của checkout chính; nếu còn thay đổi chưa commit thì `git add -A` và xuất `git diff --cached --binary` ra `.patch` trong `.dev/` trước khi `--force`.
  2. `git worktree unlock <đường dẫn>`, `git worktree remove <đường dẫn>`, `git worktree prune`.
  3. Nhánh đã merge thì `git branch -D <nhánh>` và `git push origin --delete <nhánh>`; PR đóng không merge thì giữ nhánh remote trừ khi có PR thay thế.
- Audit WPF tốn CPU: báo các phiên khác trước khi chạy verify đầy đủ.

## 2. Subagent, Swarm và Model Routing

- Chọn model, effort và skill theo bảng matrix **cưỡng chế mềm** trong [AGENTS.md](../AGENTS.md) (ADR #108; hook không còn chặn lệch bậc).
- Cưỡng chế cứng chỉ giữ 3 lớp bảo vệ chi phí/chính sách **[G]**: cấm `astra` trên Codex, cấm Gemini 4 Carbon trên mọi hệ, và lên Claude Fable cần tin gần nhất của owner có dòng riêng `duyệt Fable` (dùng một lần).
- `/swarm`: Author và Verifier tách ngữ cảnh; Verifier chạy gate và `ui-smoke.ps1`; Coordinator chịu `verify.ps1` và review cuối; bằng chứng lưu tại `.dev/runs/<timestamp>/`.
- Nhắc owner đổi effort khi agent không tự đổi được: `Low` (điều phối, chạy gate), `Medium` (khảo sát, viết brief), `High` (thiết kế, chốt hợp đồng, gỡ lỗi nhiều tầng).

## 3. GitHub Issue, Backlog và Bàn giao

- GitHub là nơi theo dõi trên Project `#1` `PrintWork Roadmap`; nháp giữ ở `.dev/` (gitignore).
- `gh issue create` dùng `--body-file` viết ở lệnh trước với đường dẫn thẳng **[G] [V]**, theo mẫu `.github/ISSUE_TEMPLATE/` (có mục `Tiến độ` và `Việc kỹ thuật`; Slice `level:1` thêm `Tệp sẽ sửa`, `Rủi ro`, `Cách hoàn tác`, `Cách kiểm`).
- Tick tiến độ bằng `scripts/tooling/issue-check.ps1` khi có bằng chứng. Ô `Owner nghiệm thu` chỉ dành cho sản phẩm giao xưởng (Plan, bản phát hành); issue tooling/hook/ADR/QA nội bộ và Slice con tự đóng khi đã lên `main` kèm comment `Owner nghiệm thu: gộp vào <Plan hoặc không áp dụng>`.
- Commit ghi `Refs #<n>` hoặc `Closes #<n>`. Chỉ gắn `status:needs-owner` cho việc chỉ owner làm được (máy thật/NAS, mật khẩu, chi phí, đăng nhập, nghiệm thu Plan).
- Finding chưa sửa ngay: mở issue `type:bug` hoặc `type:qa`, bằng chứng giữ ở `.dev/runs/`, báo cáo ghi kèm `#<số>` **[S]**.
- **Gom việc nhỏ:** việc thường owner không yêu cầu làm ngay thì ghi vào issue "Đợt việc nhỏ `<số>`" (`level:0`), đủ 5 nhắc owner mở đợt; không gom việc nhạy cảm, lỗi chặn vận hành hoặc bảo mật.
- **Bàn giao (`handoff.ps1`):** đầu phiên hook in tổng quan (`handoff.ps1 Overview`) **[H]**. Nhận việc chạy `handoff.ps1 Digest`, `gh issue list --label status:doing`, `git diff --stat`, rồi `handoff.ps1 Resume`. Dừng khi việc Nặng đang dở phải chạy `handoff.ps1 Save` **[H]**. Không tự viết `docs/STATE.md`.

## 4. Kiểm tra máy, Phiên bản và CI

- `verify.ps1` kiểm tự động **[V]**: đồng bộ 3 tệp cấu hình hook với `docs/hooks.md`; `installer/*.ps1` tương thích PowerShell 2.0; SQL migration và `pre-push` dùng LF; cấm đưa `docs/STATE.md`, `docs/decisions/`, `docs/reports/`, `docs/operations/` lên repo; cấm emoji; Rust không `unwrap()`/`expect()`; C# `Nullable` + warnings-as-errors; `test-mockup-parity.ps1` đọc `ui_baselines` từ [garden-manifest.json](../scripts/tooling/garden-manifest.json) và `test-garden-sync.ps1` kiểm đồng bộ Tính năng <-> Tài liệu sống <-> Test/Baseline.
- **CI Garden & miễn trừ có kiểm soát:** chi tiết tại [ci-garden-and-contract-sync.md](designs/ci-garden-and-contract-sync.md). Đổi `ui_baselines` phải sửa kèm `spec_ref`; chạm mã trong zone phải cập nhật `living_docs` và `required_tests`. Sửa nhỏ nội bộ (`<= 30` dòng, không thêm/xóa tệp, không chạm `high_impact_globs`) có thể ghi `Garden-Exempt: <refactor-only|internal-bugfix|formatting-only> | <lý do>` trong PR body/commit (hoặc `PRINTWORK_GARDEN_EXEMPT` khi chạy local). Thay đổi vượt ngưỡng ghi `Garden-Exempt-Request: <lý do>` sẽ tự gắn nhãn `hold` trên PR để chặn auto-merge cho tới khi owner duyệt bằng nhãn `garden-approved` (gỡ `hold` và chạy lại `PrintWork CI`). Nightly chạy `audit-garden.ps1` cập nhật duy nhất 1 issue `[CI Garden] Periodic docs & test health report`.
- Phiên bản tại `VERSION`: `MAJOR` phải nâng `min_supported_version`; `-rc.N` không lên kênh xưởng; image production không dùng `:latest`.
- Chi tiết CI/release: [.github/workflows/ci.yml](../.github/workflows/ci.yml) (fast CI, hỗ trợ self-hosted PC Windows qua `USE_SELF_HOSTED_WINDOWS`), [.github/workflows/pr-auto-merge.yml](../.github/workflows/pr-auto-merge.yml), [.github/workflows/nightly.yml](../.github/workflows/nightly.yml) (runner DS918+ qua `USE_SELF_HOSTED_NAS`), [.github/workflows/issue-check.yml](../.github/workflows/issue-check.yml), [.github/workflows/release.yml](../.github/workflows/release.yml). Script dựng runner: [setup-windows-runner.ps1](../scripts/tooling/setup-windows-runner.ps1) và [nas-runner](../scripts/tooling/nas-runner/README.md). Khóa ký release chỉ nạp ở bước ký. Khi cần chờ sự kiện PR từ CLI mà không polling liên tục, ưu tiên `gh event listen --resource <PR_URL> --event com.github.pull_request.check_suite.status.changed.v1,com.github.pull_request.state.changed.v1 --timeout 30m`.
