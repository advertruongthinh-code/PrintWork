# Workflow rule

## Queue và plan

- Queue nằm ở project PrintWork trên Notion, chi tiết trong [notion.md](../operations/notion.md). Agent nhận việc từ đó; khi Notion không truy cập được thì dừng queue, chỉ làm việc owner giao trực tiếp.
- Việc dưới 200 dòng viết tay: một dòng task là đủ, không cần plan.
- Việc từ 200 dòng: task phải chứa plan được owner duyệt trước khi làm, gồm mục tiêu, phạm vi và ngoài phạm vi, các bước có điều kiện đạt, checkpoint, rủi ro.
- Việc trên 1000 dòng, đổi schema, hoặc không revert được: plan đầy đủ, có estimate và chia lô.
- Agent không tự đổi trạng thái plan sang approved.

## Design theo EGM

Vòng lặp chuẩn:

1. `egm-brainstorm`: làm rõ concept, sinh `concepts_brief.md`.
2. `egm-draft`: viết design theo từng mục vào `design_draft.md`, duyệt từng mục.
3. `egm-review`: rà bằng subagent context sạch, sinh các báo cáo review.
4. Owner duyệt. Agent không tự chuyển design sang approved.
5. Lưu bản đã duyệt vào `docs/designs/<feature>.md` và thêm dòng vào [SITEMAP](../designs/SITEMAP.md).
6. Chỉ sau bước 5 mới code.

Quy tắc:

- Design đã duyệt nằm ở `docs/designs/`.
- Brief, draft và báo cáo review ghi vào `.dev/egm` theo dòng cấu hình trong `AGENTS.md`; thư mục này đã ignore, không commit.
- EGM cần subagent context sạch. Client không tạo được subagent thì dừng và báo owner, không rà trong cùng context.
- Không tạo template design riêng; EGM giữ template.
- `egm-drift-report` chạy khi code và design có nguy cơ lệch, hoặc khi owner yêu cầu.
- `egm-bootstrap` chỉ dùng khi cần tạo hoặc cập nhật tài liệu cho codebase đã có.
- Không tạo skill context riêng cho project; `AGENTS.md`, `STATE.md` và `SITEMAP.md` đã là context.

## Vòng đời theo using-agent-skills

Chỉ giữ các bước có artifact trong repo này.

| Phase | Skill | Artifact |
| --- | --- | --- |
| Define | interview-me, idea-refine | bản nháp trong `.dev/egm` |
| Define | egm-draft, egm-review | docs/designs/<feature>.md |
| Plan | planning-and-task-breakdown | plan trong task Notion của project |
| Build | incremental-implementation, test-driven-development | source và test |
| Verify | test-driven-development, browser-testing-with-devtools | output gate, report khi cần giữ |
| Review | code-review-and-quality, code-simplification, security-and-hardening | ghi chú trong commit hoặc PR |
| Ship | git-workflow-and-versioning, documentation-and-adrs | commit, docs/decisions/ |
| Ops | debugging-and-error-recovery | docs/reports/ khi lỗi đáng ghi |

## Bàn giao giữa các agent

- Không agent nào là agent chính. Ba client luân phiên theo phiên owner mở.
- Không gọi agent hệ khác: không `codex exec`, không spawn Claude, không tự mở subagent khác hệ. Chỉ owner yêu cầu thì mới làm.
- Phối hợp qua file trong repo và qua owner. Mỗi phiên để lại: STATE, commit, handoff ngắn.

## Agent stack dùng chung

| Thành phần | Cách dùng | Version |
| --- | --- | --- |
| Wrapper MCP | `C:\Users\halal\.codex\tooling\bin\mcp.ps1` với `graphify`, `serena`, `chrome-devtools` | dùng chung |
| Graphify | `mcp__graphify__*` ở DSH, `graphify` ở Codex và Claude | 0.9.97 |
| Serena | `mcp__serena__*` | 2.1.0 |
| chrome-devtools | `mcp__chrome-devtools__*` | 1.12.0 |
| Kho skill | `C:\Users\halal\.agents\skills` | 65 skill |

Không cài thêm MCP hay runtime cho project. Sửa file global phải hỏi owner.

## Dùng tool nào

1. Câu hỏi cấu trúc, quan hệ file, blast radius: Graphify trước.
2. Symbol, reference, refactor: Serena.
3. UI thật trong Chrome: chrome-devtools.
4. Vài file đã biết đường dẫn: đọc trực tiếp.

## Chú giải thuật ngữ

- **blast radius**: phạm vi thành phần có thể bị ảnh hưởng.
- **design**: tài liệu thiết kế được owner duyệt.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **plan**: danh sách bước và điều kiện đạt cho một việc lớn.
- **queue**: hàng đợi công việc; hiện chưa có.
