# Workflow rule

## Notion là SSoT cho công việc

- Backlog, ưu tiên, trạng thái, card và plan đều nằm trên Notion.
- Notion không truy cập được, hoặc chưa có workspace: dừng việc queue. Chỉ làm việc owner giao trực tiếp trong phiên.
- Không tự tạo workspace, không tự đổi schema dùng chung, không chép nội dung đã duyệt từ Git sang Notion.
- Nội dung đã duyệt: spec, ADR, rule, evidence thuộc Git.

## Ngưỡng plan

| Quy mô viết tay | Bắt buộc |
| --- | --- |
| Dưới 200 dòng | Không cần card; vẫn phải có vết: commit, dòng trong card liên quan hoặc mục nhật ký |
| Từ 200 dòng | Phải có card Notion; card chính là plan chi tiết |
| Trên 1000 dòng, hoặc đổi schema, hoặc không revert được | Card đầy đủ: bối cảnh, estimate, chia lô, checkpoint, rủi ro, sổ quyết định |

Card theo chuẩn `using-agent-skills`: mục tiêu, phạm vi và ngoài phạm vi, các bước có điều kiện đạt, checkpoint, rủi ro. Trạng thái card do owner duyệt, agent không tự đổi từ draft sang approved.

## Design theo EGM

- Việc cần quyết định thiết kế trước khi code phải qua gm-draft rồi gm-review. Owner duyệt design trước khi code.
- Design đã duyệt nằm ở docs/designs/<feature>.md, card Notion link tới file đó.
- EGM cần subagent context sạch. Client không tạo được subagent thì dừng và báo owner, không rà trong cùng context.
- Không tạo template design riêng; EGM giữ template.
- gm-bootstrap chỉ dùng khi cần tạo hoặc cập nhật tài liệu cho codebase đã có.

## Bàn giao giữa các agent

- Không agent nào là agent chính. Ba client luân phiên theo phiên owner mở.
- Không gọi agent hệ khác: không `codex exec`, không spawn Claude, không tự mở subagent khác hệ. Chỉ owner yêu cầu thì mới làm.
- Phối hợp qua file trong repo và qua owner. Mỗi phiên để lại: STATE, commit, card, handoff ngắn.

## Vòng đời theo using-agent-skills

Chỉ giữ các bước có artifact trong repo này. Bước không sinh artifact thì không ghi.

| Phase | Skill | Artifact |
| --- | --- | --- |
| Define | interview-me, idea-refine | docs/discovery/intent.md |
| Define | egm-draft, egm-review | docs/designs/<feature>.md |
| Plan | planning-and-task-breakdown | card Notion, không lưu bản sao trong repo |
| Build | incremental-implementation, test-driven-development | source và test |
| Verify | test-driven-development, browser-testing-with-devtools | output gate, report khi cần giữ |
| Review | code-review-and-quality, code-simplification, security-and-hardening | ghi chú trong commit hoặc PR |
| Ship | git-workflow-and-versioning, documentation-and-adrs | commit, docs/decisions/ |
| Ops | debugging-and-error-recovery | docs/reports/ khi lỗi đáng ghi |

Ngoài các bước trên, không thêm thư mục mới. Muốn thêm thì phải có artifact thật.

## Agent stack dùng chung

| Thành phần | Cách dùng | Version |
| --- | --- | --- |
| Wrapper MCP | `C:\Users\halal\.codex\tooling\bin\mcp.ps1` với `graphify`, `serena`, `chrome-devtools` | dùng chung |
| Graphify | `mcp__graphify__*` ở DSH, `graphify` ở Codex và Claude | 0.9.97 |
| Serena | `mcp__serena__*` | 2.1.0 |
| chrome-devtools | `mcp__chrome-devtools__*` | 1.12.0 |
| Kho skill | `C:\Users\halal\.agents\skills` | 58 skill |

Không cài thêm MCP hay runtime cho project. Sửa file global phải hỏi owner.

## Dùng tool nào

1. Câu hỏi cấu trúc, quan hệ file, blast radius: Graphify trước.
2. Symbol, reference, refactor: Serena.
3. UI thật trong Chrome: chrome-devtools.
4. Vài file đã biết đường dẫn: đọc trực tiếp.

## Chú giải thuật ngữ

- **blast radius**: phạm vi thành phần có thể bị ảnh hưởng.
- **card**: dòng công việc trên Notion, chứa plan và trạng thái.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **SSoT**: nguồn chuẩn duy nhất cho một loại dữ liệu.
- **vết**: dấu để truy lại việc đã làm.
