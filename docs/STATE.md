# Trạng thái hiện tại

- Cập nhật: 2026-10-28.
- Giai đoạn: discovery đang mở. Hai blocker: domain chưa chốt, và Notion workspace cho PrintWork chưa tồn tại.
- Application code: chưa bắt đầu. Chưa có spec, PRD hay ADR sản phẩm.
- Ràng buộc: không viết spec, PRD hay code trước khi owner chốt domain.
- Domain chưa chốt: README và AGENTS.md nói đồ gỗ nội thất dạng tấm; card discovery tại `E:\PrintWork-backup\notion-export-20261028\05-discovery-card.md` nói hệ thống lệnh sản xuất cho in ấn.
- Công việc: Notion là SSoT. Chưa có workspace nên queue đang dừng; agent chỉ làm việc owner giao trực tiếp. Vết phiên ghi ở [work/log.md](work/log.md).
- Agent stack dùng chung: graphify 0.9.97, serena 2.1.0, chrome-devtools 1.12.0, wrapper `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, kho skill `C:\Users\halal\.agents\skills`. DSH và Codex đã kiểm chứng; Claude chờ quota.
- Docs theo chuẩn EGM: design đã duyệt ở `docs/designs/`, skill `egm-*` cài cho Claude, Codex và DSH. EGM chưa chạy lần nào vì chưa có design cần duyệt.
- EGM đã cài cho ba client. Design artifact theo dõi ở [SITEMAP](designs/SITEMAP.md); hiện chưa có design vì domain chưa chốt.
- Rule vận hành: [AGENTS.md](../AGENTS.md), [core](rules/core.md), [workflow](rules/workflow.md), [quality](rules/quality.md). Chốt ngày 2026-10-28.
- Quyền tự quyết: agent tự sửa file trong repo, tự commit, tự push. Phải hỏi khi đụng ngoài repo, xóa dữ liệu chưa backup, cài package, đổi domain.
- Ngưỡng plan: 200 dòng viết tay. Từ mức đó phải có card Notion, card là plan chi tiết.
- Notion cũ: đã archive, bản xuất ở `E:\PrintWork-backup\notion-export-20261028`.
- Gate: `pwsh -File scripts/tooling/verify.ps1` exit 0.
- Next action: owner tạo workspace Notion cho PrintWork và trả lời domain, hoặc tiếp tục giao việc trực tiếp trong phiên.

## Chú giải thuật ngữ

- **blocker**: điều kiện chặn tiến độ.
- **domain**: miền sản phẩm cụ thể của PrintWork.
- **gate**: bước kiểm chứng bắt buộc.
- **SSoT**: nguồn chuẩn duy nhất cho một loại dữ liệu.
