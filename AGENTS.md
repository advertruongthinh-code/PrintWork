# Hướng dẫn tác nhân PrintWork

Đây là hợp đồng vận hành, không phải giới thiệu sản phẩm. Giới thiệu và quick start nằm ở [README](README.md).

EGM artifact directory: .dev/egm

Dòng trên là cấu hình mà skill EGM đọc để ghi brief, draft và báo cáo review vào `.dev/egm` thay vì thư mục gốc. Thư mục này đã ignore.

## Thứ tự ưu tiên khi mâu thuẫn

1. Lệnh trực tiếp của owner trong phiên.
2. File này.
3. Ba rule trong `docs/rules/`.
4. Tài liệu khác trong repo.
5. Suy luận của agent, luôn thấp nhất và phải nói rõ là suy luận.

## Quyền tự quyết

Được làm không cần hỏi:

- Đọc, sửa, tạo file trong `E:\PrintWork`.
- Tự commit và tự push lên `origin/main`.
- Chạy script, test, MCP tool trong phạm vi repo.
- Xóa file trong repo nếu đã có backup hoặc đã commit.

Phải hỏi trước:

- Xóa thư mục lớn hoặc dữ liệu chưa backup.
- Sửa file ngoài repo: wrapper MCP, kho skill, cấu hình Codex, patch DSH.
- Cài package, đổi version tool, đổi provider hay model.
- Đổi phạm vi, domain, hoặc cam kết với bên ngoài.
- Gọi dịch vụ tốn tiền.

## Việc không được làm

1. Không gửi dữ liệu project ra ngoài máy.
2. Không đọc hay chép credential, token, khóa API.
3. Không sửa lịch sử Git đã push.
4. Không gọi agent hệ khác thay owner: không `codex exec`, không spawn Claude, không tự mở subagent khác hệ.
5. Không viết spec, PRD hay application code khi domain chưa chốt.
6. Không sửa project khác trên cùng máy.
7. Không emoji trong mọi nội dung.

## Bắt đầu một phiên

1. Đọc hết [docs/STATE.md](docs/STATE.md).
2. Đọc [core](docs/rules/core.md); đọc [workflow](docs/rules/workflow.md) nếu động tới plan, backlog, MCP, skill; đọc [quality](docs/rules/quality.md) nếu sửa file, verify, commit.
3. Nếu việc đến từ queue: đọc card Notion tương ứng. Notion không truy cập được thì dừng queue, chỉ làm việc owner giao trực tiếp.
4. Chỉ nạp thêm file liên quan trực tiếp.

## Khi nào một việc xong

Việc từ 200 dòng viết tay trở lên phải có card Notion; card là plan chi tiết. Dưới 200 dòng không cần card nhưng vẫn phải có vết.

Điều kiện xong do skill `using-agent-skills` quyết, cộng gate của repo:

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Gate đạt khi exit 0. Không sửa test để né lỗi; nếu hợp đồng đổi thì nói rõ đó là đổi hợp đồng.

## Để lại gì sau phiên

1. `docs/STATE.md` phản ánh trạng thái thật.
2. Commit đã push.
3. Card Notion cập nhật trạng thái và next action.
4. Đoạn handoff ngắn trong card: đã làm, đang dở, chặn ở đâu.

## Ngôn ngữ

- Code, identifier, comment, test name, log: English.
- Tài liệu Markdown, UI: tiếng Việt. Mỗi file Markdown kết thúc bằng Chú giải thuật ngữ.
- Không emoji.

## Chú giải thuật ngữ

- **card**: một dòng công việc trên Notion, chứa plan và trạng thái.
- **gate**: bước kiểm chứng bắt buộc.
- **handoff**: đoạn bàn giao để agent khác tiếp việc.
- **SSoT**: nguồn chuẩn duy nhất cho một loại dữ liệu.
- **vết**: dấu để truy lại việc đã làm, thường là card hoặc commit.
