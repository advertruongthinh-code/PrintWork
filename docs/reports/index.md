# Báo cáo

Lưu các tóm tắt bền vững mà owner hoặc tác nhân sau cần để kiểm chứng decision hay accepted slice. Raw log, cache và machine-generated current-state output ở thư mục tooling bị ignore.

## Phân loại

| Category | Cách dùng |
| --- | --- |
| **verification** | Evidence cho test, bootstrap và acceptance |
| **research** | Điều tra và so sánh dựa trên source |
| **security** | Threat review, finding và evidence remediation |
| **incidents** | Timeline lỗi, impact, cause và prevention |

Mọi report nằm trực tiếp trong **docs/reports/**, không chia folder theo năm hoặc category. Dùng tên file mô tả rõ nội dung; giữ ngày và category trong front matter. Mỗi report liên kết spec và ADR liên quan.

## Report hiện có

| Report | Vai trò |
| --- | --- |
| [discovery-local-handoff.md](discovery-local-handoff.md) | Bàn giao intent và chuyển toàn bộ công việc sang local ngày 2026-10-28 |
| [global-agent-stack-migration.md](global-agent-stack-migration.md) | Evidence lịch sử cho migration global agent stack |
| [tooling-installation.md](tooling-installation.md) | Historical evidence của cài đặt project-local ban đầu |

## Chú giải thuật ngữ

- **incident**: sự cố có tác động cần được phân tích.
- **front matter**: metadata ở đầu file Markdown.
- **remediation**: hành động xử lý nguyên nhân hoặc giảm rủi ro.
- **raw log**: log nguyên bản, thường không cần commit.
