# Trạng thái hiện tại

- Cập nhật: 2026-10-28.
- Giai đoạn: discovery đang mở; blocker là chưa chốt domain sản phẩm.
- Application code: chưa bắt đầu. Chưa có spec, PRD hay ADR sản phẩm.
- Ràng buộc: không viết spec, PRD hay code trước khi owner chốt domain.
- Domain chưa chốt: AGENTS.md nói đồ gỗ nội thất dạng tấm; [card discovery](archive/notion-export/05-discovery-card.md) nói hệ thống lệnh sản xuất cho in ấn.
- Công việc: xem [backlog](work/backlog.md). Ưu tiên hiện tại là PW-001 chốt domain.
- Agent stack dùng chung: graphify 0.9.97, serena 2.1.0, chrome-devtools 1.12.0, wrapper `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, kho skill `C:\Users\halal\.agents\skills`. DSH và Codex đã kiểm chứng; Claude chờ quota.
- Notion: toàn bộ object PrintWork đã archive ngày 2026-10-28; bản xuất ở [archive/notion-export](archive/notion-export/index.md). Không nối lại khi chưa có workspace riêng.
- Đóng băng: commit `7b89a29`, tag `pre-nuke-2026-10-28` đã push. Backup ở `E:\PrintWork-backup\printwork-pre-nuke-20261028.tar.gz`.
- Gate: `pwsh -File scripts/tooling/verify.ps1` exit 0 sau khi cập nhật ba file kiểm chứng.
- Blocker: domain chưa chốt; thư mục rỗng `E:\PrintWork\ref` đang bị tiến trình giữ.
- Next action: owner trả lời PW-001, in ấn hay đồ gỗ.

## Chú giải thuật ngữ

- **agent stack**: bộ tool và skill dùng chung cho Claude, Codex và DSH.
- **domain**: miền sản phẩm cụ thể của PrintWork.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **snapshot**: ảnh trạng thái ngắn tại một thời điểm.
