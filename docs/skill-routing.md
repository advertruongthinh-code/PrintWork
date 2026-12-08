# Routing skill cho agent

Chủ dự án duyệt ngày 2026-12-06. Áp dụng cho Claude Code, Codex và Antigravity.

## Công bố skill (cưỡng chế bởi `stop-quality-gate.ps1`)

Brief giao việc cho subagent nhắc luôn rule này.

- Nạp skill nào (gọi công cụ `Skill` hoặc đọc `SKILL.md`) thì viết ngay một dòng `Skill: <tên>`.
- Câu trả lời cuối lượt có dòng `Skill: <tên>, <tên>` liệt kê đủ các skill đã nạp trong lượt.
- Lượt không nạp skill thì không cần dòng này.
- Subagent cũng theo rule này: câu trả lời cuối của subagent có dòng `Skill:` khi nó đã nạp skill.
- Hook kiểm câu trả lời cuối của phiên chính (`Stop`) và subagent Claude, Codex (`SubagentStop`); không kiểm dòng viết lúc nạp. Subagent trên Antigravity chưa được hook kiểm.

## Phân tầng

| Tầng | Vai trò | Bộ làm chủ |
| --- | --- | --- |
| 1 | Trao đổi với owner | i-have-adhd |
| 2 | Thiết kế | EGM kết hợp agent-skills |
| 3 | Quy trình thi công | agent-skills (caveman khi owner gọi) |
| 4 | Phong cách code | ponytail ultra |
| 5 | Chuyên môn theo tệp | impeccable, frontend-ui-engineering, accessibility-engineering, browser-testing-with-devtools |
| 6 | Tra cứu | graphify, Serena |
| 7 | Kiểm | Agent Persona kèm ponytail-review |

- Ưu tiên khi mâu thuẫn: lệnh owner, `AGENTS.md`, rồi tầng 2 đến 5.
- Mỗi bước nạp tối đa 20 skill, không tính i-have-adhd và graphify.
- Logic mới phải có test; ponytail chỉ cắt phần thừa.
- interview-me và egm-brainstorm: hỏi từng câu, có phương án.
- incremental-implementation, lean-build, surgical-patch: mỗi việc chọn một.
- Review: ponytail-review bắt buộc, thêm tối đa một skill review.
- spec-driven-development và EGM trùng vai: giữ EGM.

## Tầng thiết kế

| Bước | EGM (làm chủ) | agent-skills hỗ trợ |
| --- | --- | --- |
| Làm rõ | egm-brainstorm | interview-me, idea-refine |
| Soạn | egm-draft | api-and-interface-design (khi đổi hợp đồng), documentation-and-adrs |
| Phản biện | egm-review, egm-resolve | doubt-driven-development, security-and-hardening (vùng nhạy cảm) |
| Chia việc | bản đã duyệt | planning-and-task-breakdown |

Mọi câu hỏi do EGM sinh ra, kể cả finding từ Goldfish, kèm các giải pháp cụ thể và một đề xuất (Recommended) có lý do ngắn; hỏi từng câu một.

## Cỡ việc

| Cỡ | EGM | agent-skills | Persona |
| --- | --- | --- | --- |
| S: vài dòng, không đổi hành vi | không | ponytail | code-reviewer |
| M: dưới 4 tệp | không; gom đợt thì một lần egm-lite | debugging-and-error-recovery hoặc code-simplification, test-driven-development | code-reviewer, test-engineer |
| L: Mức 1 | egm-brainstorm, egm-draft, egm-review, egm-resolve; cuối: egm-drift-report | planning-and-task-breakdown, incremental-implementation, test-driven-development | code-reviewer, test-engineer |
| Nhạy cảm | như L | thêm security-and-hardening, migration | thêm security-auditor |
| Release | egm-drift-report | shipping-and-launch | code-reviewer, test-engineer, security-auditor song song |

## Loại việc và skill

Chọn tối đa 20 skill mỗi bước từ dòng tương ứng.

| Số | Loại việc | Skill |
| --- | --- | --- |
| 1 | Yêu cầu mơ hồ | interview-me, idea-refine |
| 2 | Thiết kế mới, vùng nhạy cảm | egm-brainstorm, egm-draft, egm-review, egm-resolve, egm-review-loop, doubt-driven-development |
| 3 | API, hợp đồng | api-and-interface-design, source-driven-development |
| 4 | Lập plan, đặt chuẩn | planning-and-task-breakdown, constraint-driven-development, context-engineering |
| 5 | Việc nhỏ (S) | ponytail, surgical-patch |
| 6 | Tính năng theo plan | incremental-implementation, test-driven-development, lean-build |
| 7 | Sửa lỗi | debugging-and-error-recovery, investigate-first |
| 8 | Refactor | code-simplification, safe-refactor |
| 9 | Migration, bỏ tính năng | migration, deprecation-and-migration |
| 10 | Auth, quyền, bí mật | security-and-hardening |
| 11 | Giao diện Web UI (Client & Deployer) | impeccable, frontend-ui-engineering, accessibility-engineering, browser-testing-with-devtools |
| 12 | Hiệu năng, log | performance-optimization, observability-and-instrumentation |
| 13 | Review, QA | ponytail-review, code-review-and-quality, verify-and-stop |
| 14 | Audit repo | ponytail-audit, ponytail-debt |
| 15 | Đối chiếu spec | egm-drift-report |
| 16 | Commit, CI, release | git-workflow-and-versioning, ci-cd-and-automation, shipping-and-launch |
| 17 | Tài liệu, ADR | documentation-and-adrs |
| 18 | Khảo sát kiến trúc | graphify, caveman-explore, egm-bootstrap |
| 19 | Bàn giao, backlog | using-agent-skills (kèm `handoff.ps1` và `gh`) |

- Chỉ dùng khi owner gọi: các skill caveman còn lại, cavecrew, megacave, ultracave, ponytail-gain, ponytail-help.
- Không dùng: spec-driven-development.

## Điều phối chi tiết cho Web UI (Client & Deployer)

Khi làm việc về giao diện HTML/CSS/JS hoặc mockup, đọc `impeccable/SKILL.md` kèm các nhánh trong `reference/` và skill web phù hợp:

| Tình huống UI/UX | Nhánh `impeccable` (`reference/*.md`) | Skill đi kèm |
| --- | --- | --- |
| Dựng mockup mới, cấu trúc màn hình | `shape`, `layout`, `typeset`, `colorize` | `frontend-ui-engineering` |
| Motion kéo thả, chuyển trạng thái | `animate` | `ponytail`, `frontend-ui-engineering` |
| Kiểm trạng thái biên, Chrome 109 Win7, tương phản | `harden`, `audit`, `critique` | `accessibility-engineering`, `accessibility-auditor`, `web-performance-auditor` |
| Tinh chỉnh cuối, bỏ thừa trước chốt mockup | `polish`, `distill` | `ponytail` |
| Kiểm thử tương tác qua `--qa` | `audit` | `browser-testing-with-devtools` |
