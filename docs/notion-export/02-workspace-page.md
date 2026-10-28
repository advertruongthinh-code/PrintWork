# PrintWork — workspace

- Nguồn: Notion page 40733284-9a0e-81ab-8b4d-caf960c958a6
- Xuất ngày: 2026-10-28
- Số block gốc: 14

---

Trang gốc cho dự án PrintWork: plan, task, tài liệu và quyết định. Được tạo 2026-10-28.

[database: Plans]

[database: Tasks]

## Bối cảnh

Trang gốc của dự án PrintWork trên Notion. Plan và task sống ở đây; spec, rule và evidence sống trong Git. Không chép nội dung đã duyệt từ Git sang Notion.

## Ở đâu

- Plans: plan có bước, trạng thái và sổ việc.
- Tasks: từng bước có status, agent, evidence, next action.
- Git: repo github.com/advertruongthinh-code/PrintWork, gồm docs/specs, docs/decisions, docs/operations/agent-rules, docs/STATE.md.
- Bàn giao Claude: docs/operations/claude-handoff.md.
## Quy ước

- Agent không tự đổi plan từ draft hay proposed sang approved.
- Mọi task done phải có evidence trỏ tới Git.
- Task doing phải có agent và next action.

## Chú giải thuật ngữ

- **export**: bản chép nội dung từ Notion sang Markdown local.
- **block**: đơn vị nội dung trong Notion, tương ứng một đoạn, mục hay checkbox.

