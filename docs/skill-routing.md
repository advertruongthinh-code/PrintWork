# Quy tắc dùng skill cho agent

Áp dụng cho Claude Code, Codex và Antigravity.

## Nguyên tắc chọn skill (cập nhật 2026-12-14)

- Không còn rule ép buộc cứng hay hook chặn chọn/khai báo skill.
- **Bộ skill dạng workflow dùng độc lập** (không ép chạy chéo nhiều quy trình cùng lúc):
  - `pstack`: bộ workflow từ `cursor/plugins/pstack` (`poteto-mode`, `architect`, `swarm`...).
  - `egm`: bộ workflow `egm-*` (`egm-brainstorm`, `egm-draft`, `egm-review`, `egm-drift-report`).
  - `agent-skills`: bộ workflow quy trình kỹ thuật (`planning-and-task-breakdown`, `incremental-implementation`, `shipping-and-launch`...).
- **Các skill đơn lẻ** trong các bộ (ví dụ `impeccable`, `frontend-ui-engineering`, `accessibility-engineering`, `browser-testing-with-devtools`, `security-and-hardening`, `test-driven-development`, `graphify`, `pstack:blast-radius`, `pstack:reframe`, `ponytail-review`, `caveman`...) **có thể kết hợp linh hoạt với nhau** tùy nhu cầu công việc hoặc lệnh trực tiếp của owner.
- Xem thêm bảng gợi ý theo nhóm công việc trong [AGENTS.md](../AGENTS.md).
