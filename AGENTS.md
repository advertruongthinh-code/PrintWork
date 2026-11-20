# Hướng dẫn tác nhân PrintWork

Hợp đồng vận hành cho Google Antigravity trên `E:\PrintWork`. Giới thiệu sản phẩm ở [README](README.md), domain và quy tắc nghiệp vụ ở [docs/domain.md](docs/domain.md). Thư mục `.dev/` đã gitignore dùng cho nháp tạm hoặc ghi chú phiên nếu cần.

## Thứ tự ưu tiên khi mâu thuẫn

1. Lệnh trực tiếp của owner trong phiên.
2. File này.
3. Ba rule trong `docs/rules/`.
4. `docs/domain.md` và tài liệu khác trong repo.
5. Suy luận của agent, luôn thấp nhất và phải nói rõ là suy luận.

## Quyền tự quyết

Được làm không cần hỏi:

- Đọc, sửa, tạo file trong `E:\PrintWork`.
- Tự commit và tự push lên `origin/main`.
- Chạy script, test trong phạm vi repo.
- Xóa file trong repo nếu đã có backup hoặc đã commit.

Phải hỏi trước:

- Xóa thư mục lớn hoặc dữ liệu chưa backup.
- Sửa file ngoài repo `E:\PrintWork`.
- Cài package, đổi version tool, đổi provider hay model.
- Đổi phạm vi, domain, hoặc cam kết với bên ngoài.
- Gọi dịch vụ tốn tiền.

## Việc không được làm

1. Không đọc, in, commit hoặc gửi ra ngoài credential, token, khóa API, `.env`, `*.keytab`, database thật hoặc dữ liệu khách hàng thật.
2. Không sửa lịch sử Git đã push.
3. Không viết application code trước khi có design được owner duyệt.
4. Không sửa project khác trên cùng máy.
5. Không emoji trong mọi nội dung.

## Bắt đầu một phiên

1. Đọc hết [docs/STATE.md](docs/STATE.md).
2. Đọc [core](docs/rules/core.md); đọc [workflow](docs/rules/workflow.md) nếu động tới plan hoặc design; đọc [quality](docs/rules/quality.md) nếu sửa file, verify, commit.
3. Đọc phần liên quan trong [docs/domain.md](docs/domain.md) trước khi bàn nghiệp vụ. Việc đến từ queue thì đọc task tương ứng trong project PrintWork trên Notion; Notion không truy cập được thì chỉ làm việc owner giao trực tiếp.
4. Chỉ nạp thêm file liên quan trực tiếp.

## Khảo sát codebase

- Khảo sát trực tiếp trên working tree bằng công cụ đọc/tìm kiếm file và kiểm chứng lại qua compiler hoặc bộ test (`cargo test`, `cmake`/`ctest`).
- Không trình bày suy đoán từ tên file hoặc trí nhớ như fact.

## Khi nào một việc xong

Plan theo [workflow](docs/rules/workflow.md): Mức 1 cần owner duyệt trước; Mức 0 làm thẳng và commit.

Gate bắt buộc của repo:

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Gate đạt khi exit 0. Không sửa test để né lỗi; nếu hợp đồng đổi thì nói rõ đó là đổi hợp đồng.

## Để lại gì sau phiên

1. `docs/STATE.md` phản ánh trạng thái thật.
2. Commit đã push.
3. Task Notion cập nhật trạng thái, evidence và next action (nếu đang dùng queue Notion).
4. Handoff ngắn: đã làm, đang dở, chặn ở đâu.

## Ngôn ngữ

- Code, identifier, comment, test name, log: English.
- Tài liệu Markdown, UI: tiếng Việt. Mỗi file Markdown kết thúc bằng Chú giải thuật ngữ.
- Không emoji.

## Chú giải thuật ngữ

- **design**: tài liệu thiết kế được owner duyệt trước khi code.
- **gate**: bước kiểm chứng bắt buộc.
- **handoff**: đoạn bàn giao để phiên sau tiếp việc.
- **mức plan**: cấp 0 hoặc 1 theo [workflow](docs/rules/workflow.md); chạm vùng nhạy cảm hoặc đổi hợp đồng cần owner duyệt trước.
- **plan**: danh sách bước và điều kiện đạt cho một việc có hậu quả hoặc bất định.
- **source**: nguồn của một kết luận, kèm commit hoặc trạng thái dirty.
- **vết**: dấu để truy lại việc đã làm, thường là commit.
