# PrintWork

PrintWork là hệ thống tạo lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Điều phối viên tạo và phát hành lệnh; nhân viên in xem lệnh, mở đường dẫn file và cập nhật trạng thái lệnh; quản lý sản xuất giám sát qua dashboard.

Trạng thái: domain đã chốt, chưa có application code và chưa có design đã duyệt. Xem [domain](docs/domain.md) và [STATE](docs/STATE.md).

## Bắt đầu

Máy cần Git và agent stack ở user-global: wrapper MCP `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, kho skill `C:\Users\halal\.agents\skills`. Repo không cài skill, MCP hay runtime.

```powershell
git clone https://github.com/advertruongthinh-code/PrintWork.git PrintWork
cd PrintWork
pwsh -File scripts/tooling/bootstrap.ps1
pwsh -File scripts/tooling/verify.ps1
```

`verify.ps1` phải exit 0 trước khi báo hoàn thành bất kỳ việc gì.

## Dành cho agent

Đọc [AGENTS.md](AGENTS.md) trước khi làm. Ba rule: [core](docs/rules/core.md), [workflow](docs/rules/workflow.md), [quality](docs/rules/quality.md).

## Tài liệu

| Tài liệu | Nội dung |
| --- | --- |
| [docs/STATE.md](docs/STATE.md) | Snapshot trạng thái, blocker, next action |
| [docs/domain.md](docs/domain.md) | Domain, quy tắc nghiệp vụ, hạ tầng, quyết định còn mở |
| [docs/rules/](docs/rules/core.md) | Luật vận hành cho agent |
| [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md) | Chỉ mục design đã duyệt |
| [docs/operations/tooling.md](docs/operations/tooling.md) | Tooling, EGM, lệnh vận hành |
| [docs/operations/notion.md](docs/operations/notion.md) | Project PrintWork trên Notion, quy tắc queue |
| [docs/operations/claude-handoff.md](docs/operations/claude-handoff.md) | Bàn giao cấu hình MCP và skill cho Claude |

## Chú giải thuật ngữ

- **agent stack**: bộ tool và skill dùng chung cho Claude, Codex và DSH.
- **domain**: miền sản phẩm và quy tắc nghiệp vụ của PrintWork.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **m² lý thuyết**: diện tích từ dimension chuẩn hóa nhân số lượng.
