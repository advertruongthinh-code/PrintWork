# PrintWork

PrintWork xây plugin và ứng dụng cho workflow sản xuất đồ gỗ nội thất dạng tấm: từ SketchUp, Blender, 3ds Max và AI; qua CAD/CAM; đến CNC, BOM và báo giá.

Trạng thái hiện tại: chưa có application code, spec hay PRD. Domain sản phẩm đang xung đột giữa hai nguồn: mô tả đồ gỗ ở trên và một card discovery cũ mô tả hệ thống lệnh sản xuất cho in ấn. Owner chưa chốt, xem [STATE](docs/STATE.md).

## Bắt đầu

Máy cần Git và agent stack đã cấu hình ở user-global: wrapper MCP `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, kho skill `C:\Users\halal\.agents\skills`. Repo không tự cài skill, MCP hay runtime.

```powershell
git clone https://github.com/advertruongthinh-code/PrintWork.git PrintWork
cd PrintWork
pwsh -File scripts/tooling/bootstrap.ps1
pwsh -File scripts/tooling/verify.ps1
```

`verify.ps1` phải exit 0 trước khi báo hoàn thành bất kỳ việc gì.

## Dành cho agent

Đọc [AGENTS.md](AGENTS.md) trước khi làm. Ba file rule: [core](docs/rules/core.md), [workflow](docs/rules/workflow.md), [quality](docs/rules/quality.md).

## Tài liệu

| Tài liệu | Nội dung |
| --- | --- |
| [docs/STATE.md](docs/STATE.md) | Snapshot trạng thái, blocker, next action |
| [docs/rules/](docs/rules/core.md) | Luật vận hành cho agent |
| [docs/discovery/intent.md](docs/discovery/intent.md) | Biên bản intent và câu hỏi mở |
| [docs/operations/tooling.md](docs/operations/tooling.md) | Runbook tooling |
| [docs/operations/claude-handoff.md](docs/operations/claude-handoff.md) | Bàn giao cấu hình MCP và skill cho Claude |
| [docs/archive/notion-export/index.md](docs/archive/notion-export/index.md) | Bản xuất Notion cũ, chỉ để truy |

## Chú giải thuật ngữ

- **agent stack**: bộ tool và skill dùng chung cho Claude, Codex và DSH.
- **domain**: miền sản phẩm cụ thể của PrintWork.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **SSoT**: single source of truth, nguồn chuẩn duy nhất cho một loại dữ liệu.
