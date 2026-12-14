# Quy tắc dùng skill cho agent

Áp dụng cho Claude Code, Codex và Antigravity.

## Nguyên tắc chọn skill (cập nhật 2026-12-14)

- Không còn rule bắt buộc kết hợp giữa các bộ skill.
- Ba workflow độc lập:
  - `pstack`: bộ skill từ `cursor/plugins/pstack` (dùng độc lập theo tài liệu của `pstack`).
  - `egm`: bộ skill `egm-*` (dùng độc lập cho brainstorm, draft, review, drift-report).
  - `agent-skills`: bộ skill quy trình kỹ thuật (TDD, review, UI, security, migration...).
- AI agent tự chọn skill phù hợp dựa trên mô tả (`description`) trong `SKILL.md` của từng bộ skill, hoặc chạy đúng skill khi owner gọi trực tiếp.

## Công bố skill (cưỡng chế bởi `stop-quality-gate.ps1`)

Brief giao việc cho subagent nhắc luôn rule này:

- Nạp skill nào (gọi công cụ `Skill` hoặc đọc `SKILL.md`) thì viết ngay một dòng `Skill: <tên>`.
- Câu trả lời cuối lượt có dòng `Skill: <tên>, <tên>` liệt kê đủ các skill đã nạp trong lượt.
- Lượt không nạp skill thì không cần dòng này.
- Subagent cũng theo rule này: câu trả lời cuối của subagent có dòng `Skill:` khi nó đã nạp skill.
- Hook kiểm câu trả lời cuối của phiên chính (`Stop`) và subagent Claude, Codex (`SubagentStop`); không kiểm dòng viết lúc nạp. Subagent trên Antigravity chưa được hook kiểm.
