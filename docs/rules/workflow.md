# Workflow rule

## Queue và plan

- Queue nằm ở project PrintWork trên Notion, chi tiết trong [notion.md](../operations/notion.md). Agent nhận việc từ đó; khi Notion không truy cập được thì dừng queue, chỉ làm việc owner giao trực tiếp.

### Năm câu hỏi phân mức

Trả lời trước khi nhận việc; ghi câu trả lời yes vào task.

1. Sai thì mất gì: dữ liệu, tiền, quyền truy cập, niềm tin?
2. Revert được trong 5 phút không, bằng lệnh nào?
3. Có đổi hợp đồng không: schema, REST/WS, đường dẫn file, config, queue?
4. Có điều chưa biết buộc phải thử: Qt 5.15 trên Win7, Kerberos, Docker trên NAS?
5. Có cần nhiều phiên hoặc nhiều agent, hay owner quyết định giữa đường không?

Không câu nào yes: Mức 0. Có yes: ghi câu yes vào task rồi phân mức.

### Ba mức

| Mức | Điều kiện | Artifact | Duyệt |
| --- | --- | --- | --- |
| 0 | cả năm câu không; revert được; gate kiểm được; không quá nửa phiên | một dòng task và commit | không |
| 1 | câu 4 hoặc 5 yes, hậu quả thấp; hoặc ước quá nửa phiên; hoặc trên 200 dòng đổi | plan ngắn 3-6 dòng trong task | owner duyệt trước |
| 2 | câu 1 yes hoặc câu 2 no; từ hai câu yes; hoặc chạm vùng nhạy cảm | plan đầy đủ trong task | owner duyệt trước |

LOC chỉ là tín hiệu effort để chọn Mức 0 hoặc 1; không dùng để chọn Mức 2.

Design là trục riêng: chạm schema, hợp đồng, migration, hệ thống mới thì design EGM approved trước, rồi plan Mức 2. Nếu design đã có bước và rollback, plan chỉ cần delta.

Vùng nhạy cảm mặc định Mức 2: auth, schema/migration, giao lệnh, publish hoặc sửa lệnh đã phát hành, backup/restore, cấu hình triển khai. LOC không hạ được mức này; chỉ owner hạ được.

Plan ngắn gồm mục tiêu, 3-6 bước, cách kiểm, rollback nếu có. Plan đầy đủ thêm trong và ngoài scope, checkpoint sau mỗi lô, rủi ro, estimate, rollback đã chạy thử, điểm dừng.

Replan khi: scope lớn hơn 20-30%, hợp đồng đổi, assumption sai, estimate vượt 1.5 lần, có dependency mới.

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

1. Cloud Graphify trước: câu hỏi graph-modeled về symbol, call, dependency, test, blast radius, purpose hoặc docs. Kiểm `graph_stats.freshness.commit` trước khi tin.
2. Local Graphify: fallback khi cloud lỗi, hết quota, index lệch, thiếu tool, câu hỏi chạm code chưa commit, hoặc owner chỉ định local. Chạy `graphify update` trước. Owner chỉ định cloud thì thử cloud, lỗi thì báo, không tự fallback.
3. Serena: chốt symbol, reference, diagnostics và edit sau khi Graphify chỉ ra file.
4. Chrome: UI thật.
5. Grep/read: literal, comment, file không index, hoặc file đã định vị.

Chi tiết và bảng fallback ở [agent-playbook](../operations/agent-playbook.md).

## Chú giải thuật ngữ

- **blast radius**: phạm vi thành phần có thể bị ảnh hưởng.
- **cloud**: Graphify Cloud MCP, graph index trên snapshot GitHub.
- **design**: tài liệu thiết kế được owner duyệt.
- **điểm dừng**: điều kiện buộc dừng và báo owner thay vì làm tiếp.
- **fallback**: chuyển sang local khi cloud lỗi, lệch hoặc thiếu.
- **LOC**: số dòng đổi (added + removed), chỉ là tín hiệu effort.
- **local**: Graphify OSS chạy trên working tree.
- **MCP**: giao thức nối agent với công cụ ngoài.
- **mức plan**: cấp 0, 1, 2 theo hậu quả và bất định; mức càng cao càng cần kiểm soát.
- **plan**: danh sách bước và điều kiện đạt cho một việc có hậu quả hoặc bất định, không chỉ việc lớn.
- **plan ngắn**: plan 3-6 dòng cho Mức 1.
- **queue**: hàng đợi công việc; hiện chưa có.
- **rollback**: cách đưa trạng thái về trước thay đổi, phải chạy thử trước khi cần.
- **spike**: thử nghiệm có thời hạn để trả lời một câu hỏi; kết quả là hiểu biết, không phải code sản phẩm.
- **source**: nguồn của một kết luận, kèm commit hoặc trạng thái dirty.
- **vùng nhạy cảm**: khu vực thay đổi mặc định cần Mức 2.
