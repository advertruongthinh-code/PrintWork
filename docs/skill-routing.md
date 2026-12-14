# Quy tắc dùng skill cho agent

Áp dụng cho Claude Code, Codex và Antigravity.

## Nguyên tắc chọn skill (cập nhật 2026-12-14)

- Không còn rule bắt buộc kết hợp chéo giữa các bộ skill và không còn hook ép nạp/khai báo skill ở cuối lượt.
- Ba workflow độc lập:
  - `pstack`: bộ skill từ `cursor/plugins/pstack` (dùng độc lập theo tài liệu của `pstack`).
  - `egm`: bộ skill `egm-*` (dùng độc lập cho brainstorm, draft, review, drift-report).
  - `agent-skills`: bộ skill quy trình kỹ thuật (TDD, review, UI, security, migration...).
- AI agent tự chọn skill phù hợp dựa trên mô tả (`description`) trong `SKILL.md` của từng bộ skill, hoặc chạy đúng skill khi owner gọi trực tiếp.
