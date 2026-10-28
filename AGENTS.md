# Hướng dẫn tác nhân PrintWork

## Sứ mệnh

PrintWork xây plugin và ứng dụng cho workflow thiết kế và sản xuất đồ gỗ nội thất dạng tấm: từ SketchUp, Blender, 3ds Max và AI; qua CAD/CAM; đến CNC, BOM và báo giá.

Sứ mệnh này chưa được chốt với owner. Card discovery xuất từ Notion mô tả một hệ thống lệnh sản xuất cho in ấn, không phải đồ gỗ. Không viết spec, PRD hay code cho tới khi owner chốt domain.

## Ranh giới

1. Chỉ sửa file trong `E:\PrintWork`. Thay đổi ngoài repo như wrapper MCP, kho skill, cấu hình Codex hay patch DSH phải được owner duyệt từng lần.
2. Không tạo application code, PRD hoặc kế hoạch v1 trước khi owner xác nhận intent.
3. Không nối Notion. Nội dung cũ nằm ở [docs/archive/notion-export](docs/archive/notion-export/index.md).
4. Không thêm runtime, skill, MCP hay persona theo project. Agent stack dùng user-global scope.
5. Không dùng emoji trong response, mã nguồn, test, log, tài liệu, commit hay issue.

## Bắt đầu

1. Đọc hết [docs/STATE.md](docs/STATE.md).
2. Đọc [Core rule](docs/rules/core.md), rồi module khớp trigger.
3. Chỉ nạp thêm file liên quan trực tiếp. Đọc evidence, không đoán.
4. Trước khi báo xong, chạy `pwsh -File scripts/tooling/verify.ps1` và ghi kết quả thật.

## Rule module

| Trigger | Bắt buộc đọc |
| --- | --- |
| Mọi task | [Core](docs/rules/core.md) |
| Tool, MCP, skill, plan, work item | [Workflow](docs/rules/workflow.md) |
| Sửa file, verify, commit, handoff | [Quality](docs/rules/quality.md) |

## Chính sách ngôn ngữ

1. Mã nguồn, identifier, comment, docstring, tên test, log kỹ thuật, ví dụ code viết bằng English.
2. Mọi tài liệu Markdown viết bằng tiếng Việt, giữ thuật ngữ English khi cần, kết thúc bằng phần Chú giải thuật ngữ.
3. UI PrintWork viết bằng tiếng Việt, gồm label, validation, notification, empty state và accessibility text.
4. Không emoji. Dùng chữ thuần.

## Chú giải thuật ngữ

- **domain**: miền sản phẩm cụ thể mà PrintWork phục vụ.
- **evidence**: bằng chứng tái lập được từ repo, test hoặc tool.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **rule module**: file rule theo chủ đề, bắt buộc đọc khi trigger khớp.
- **user-global**: phạm vi cấu hình dùng chung cho mọi project trên máy.
