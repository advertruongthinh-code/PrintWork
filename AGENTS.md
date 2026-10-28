# Hướng dẫn tác nhân PrintWork

## Sứ mệnh và ranh giới

PrintWork tạo plugin và ứng dụng cho workflow thiết kế và sản xuất đồ gỗ nội thất dạng tấm: từ SketchUp, Blender, 3ds Max và AI; qua CAD/CAM; đến CNC, BOM và báo giá.

- Chưa viết application code, PRD sản phẩm hoặc kế hoạch v1 đầy đủ trước khi discovery xác nhận intent.
- Không mang rule sản phẩm của repository khác vào PrintWork.
- Không thêm runtime, skill, MCP hoặc persona theo project; Agent Skills và reusable tooling dùng user-global scope.
- Không dùng Codex lifecycle hooks. Graphify Git hooks là hook Git chính thức, không phải lifecycle hook.

## Bắt đầu

1. Mọi role dùng **i-have-adhd**, **caveman** ở chế độ **full** và **ponytail** ở chế độ **ultra**. Safety và clarity luôn thắng nén prose.
2. Đọc hết **docs/STATE.md**, rồi đọc [Core rule](docs/operations/agent-rules/core.md). STATE là snapshot ngắn, không thay accepted evidence hoặc [biên bản intent local](docs/discovery/intent.md). Toàn bộ công việc lưu local.
3. Chọn module theo trigger bên dưới. Link là rule bắt buộc khi trigger khớp.
4. Sau đó chỉ nạp spec, source, test và một pattern liên quan trực tiếp. Đọc evidence; không đoán.

## Rule module

| Trigger | Phải đọc |
| --- | --- |
| Mọi task | [Core](docs/operations/agent-rules/core.md) |
| Discovery, plan hoặc work item | [Knowledge và discovery local](docs/operations/agent-rules/knowledge.md) |
| Codebase, tooling, Graphify, Serena hoặc UI | [Workflow và tool](docs/operations/agent-rules/workflow-tools.md) |
| Change, QA, release hoặc handoff | [Evidence, QA và handoff](docs/operations/agent-rules/evidence-qa-handoff.md) |
| Setup, repair hoặc cần command | [Scripts map](docs/operations/agent-rules/scripts.md) |

## Scripts map

Automation sở hữu Graphify structural refresh và Serena startup sync. Normal task không chạy lại mechanics sau mỗi edit; chỉ dùng fallback trong [Scripts map](docs/operations/agent-rules/scripts.md) khi tool báo lỗi, bị blocked hoặc owner yêu cầu rõ.

| Nhu cầu | Entrypoint |
| --- | --- |
| Graphify query | `& ".\scripts\tooling\invoke-graphify.ps1" query "specific question"` |
| Full verification | `pwsh -File scripts/tooling/verify.ps1` |
| Setup, repair hoặc script khác | [Scripts map đầy đủ](docs/operations/agent-rules/scripts.md) |

## Chính sách ngôn ngữ

1. Source code, identifier, comment, docstring, test name, developer-facing log, code example và pseudocode viết bằng English.
2. Toàn bộ tài liệu Markdown viết bằng tiếng Việt; giữ thuật ngữ English khi cần và kết thúc mỗi file bằng phần Chú giải thuật ngữ.
3. UI PrintWork viết bằng tiếng Việt, gồm label, validation, notification, empty state và accessibility text.
4. Tuyệt đối không dùng emoji trong response, source, test, log, tài liệu, commit, issue hoặc card; dùng chữ thuần thay thế.

## Chú giải thuật ngữ

- **acceptance evidence**: bằng chứng đo được cho tiêu chí chấp nhận.
- **blast radius**: phạm vi thành phần có thể bị ảnh hưởng bởi thay đổi.
- **rule module**: file rule theo chủ đề, bắt buộc đọc khi trigger khớp.
- **structural graph**: đồ thị quan hệ cấu trúc của code và tài liệu.
- **thin slice**: lát cắt nhỏ chạy xuyên suốt nhưng tạo giá trị kiểm chứng được.
