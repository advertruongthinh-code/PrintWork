# Tài liệu PrintWork

Repo này giữ tri thức đã chấp nhận, rule vận hành và evidence.

Bắt đầu ở [STATE.md](STATE.md), rồi đọc [rule core](rules/core.md).

## Cấu trúc

| Đường dẫn | Mục đích |
| --- | --- |
| **STATE.md** | Snapshot ngắn: giai đoạn, ràng buộc, blocker, next action |
| **rules/** | Luật cho agent: core, workflow, quality |
| **domain.md** | Domain, quy tắc nghiệp vụ, hạ tầng, quyết định còn mở |
| **designs/** | Design doc đã duyệt |
| **decisions/** | ADR cho quyết định kiến trúc |
| **reports/** | Báo cáo kiểm chứng, research, incident |
| **operations/** | Quy tắc queue Notion và kế hoạch triển khai |

## Quy ước

- Markdown viết tiếng Việt, kết thúc bằng Chú giải thuật ngữ.
- Không emoji.
- Nội dung đã duyệt thuộc Git.
- Không lưu bản sao dữ liệu ngoài repo trong tài liệu.

## Chú giải thuật ngữ

- **ADR**: Architecture Decision Record, tài liệu ghi một quyết định kiến trúc.
- **archive**: nơi giữ tài liệu lịch sử, không dùng làm nguồn chuẩn.
- **backlog**: danh sách việc đang mở.
- **snapshot**: ảnh trạng thái ngắn tại một thời điểm.
