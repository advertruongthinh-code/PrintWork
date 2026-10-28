# Hướng dẫn tác nhân PrintWork

Hợp đồng vận hành. Giới thiệu sản phẩm ở [README](README.md), domain và quy tắc nghiệp vụ ở [docs/domain.md](docs/domain.md).

EGM artifact directory: .dev/egm

Dòng trên là cấu hình skill EGM đọc để ghi brief, draft và báo cáo review vào `.dev/egm`. Thư mục này đã ignore.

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
4. Không gọi agent hệ khác thay owner.
5. Không viết application code trước khi có design được owner duyệt.
6. Không sửa project khác trên cùng máy.
7. Không emoji trong mọi nội dung.

## Bắt đầu một phiên

1. Đọc hết [docs/STATE.md](docs/STATE.md).
2. Đọc [core](docs/rules/core.md); đọc [workflow](docs/rules/workflow.md) nếu động tới plan, design, EGM, MCP, skill; đọc [quality](docs/rules/quality.md) nếu sửa file, verify, commit.
3. Đọc phần liên quan trong [docs/domain.md](docs/domain.md) trước khi bàn nghiệp vụ. Việc đến từ queue thì đọc task tương ứng trong project PrintWork trên Notion; Notion không truy cập được thì chỉ làm việc owner giao trực tiếp.
4. Chỉ nạp thêm file liên quan trực tiếp.

## Khảo sát codebase

- Cloud Graphify là nguồn đầu tiên; Local OSS là fallback khi cloud lỗi, hết quota, thiếu tool, index lệch, dữ liệu nhạy cảm, hoặc owner chỉ định local. Owner chỉ định cloud thì không tự fallback; báo lỗi.
- Dùng Graphify trước grep hoặc đọc file cho định nghĩa symbol, call, dependency, test, blast radius. Grep/read chỉ cho literal, comment, file không index, hoặc file đã định vị.
- Trước cloud: so `graph_stats.freshness.commit` với HEAD. Lệch hoặc `not_started`: cloud là snapshot cũ; dùng local cho code hiện tại.
- Trước local: chạy `graphify update`; không dựa vào fingerprint.
- Thử cloud một lần mỗi survey; lỗi thì dùng local cho phần còn lại, trừ khi owner yêu cầu thử lại. Ghi nguồn, commit và lý do fallback.
- Cloud gửi code ra ngoài máy; chỉ dùng cho repo owner cho phép.

## Khi nào một việc xong

Plan theo [workflow](docs/rules/workflow.md): Mức 1 và Mức 2 cần owner duyệt trước; Mức 0 chỉ cần một dòng task và commit.

Điều kiện xong do skill `using-agent-skills` quyết, cộng gate của repo:

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Gate đạt khi exit 0. Không sửa test để né lỗi; nếu hợp đồng đổi thì nói rõ đó là đổi hợp đồng.

## Để lại gì sau phiên

1. `docs/STATE.md` phản ánh trạng thái thật.
2. Commit đã push.
3. Task Notion cập nhật trạng thái, evidence và next action.
4. Handoff ngắn: đã làm, đang dở, chặn ở đâu.

## Skill style

- Ponytail mức ultra: bật khi vào code, sau design approved.
- Caveman: chỉ khi owner yêu cầu.
- i-have-adhd: chỉ cho phản hồi với owner; không dùng trong tài liệu, code, prompt subagent.
- Không nạp tất cả skill; xem [playbook](docs/operations/agent-playbook.md).

## Ngôn ngữ

- Code, identifier, comment, test name, log: English.
- Tài liệu Markdown, UI: tiếng Việt. Mỗi file Markdown kết thúc bằng Chú giải thuật ngữ.
- Không emoji.

## Chú giải thuật ngữ

- **cloud**: Graphify Cloud MCP, graph index trên snapshot GitHub.
- **design**: tài liệu thiết kế được owner duyệt trước khi code.
- **fallback**: chuyển sang local khi cloud lỗi, lệch hoặc thiếu.
- **gate**: bước kiểm chứng bắt buộc.
- **handoff**: đoạn bàn giao để agent khác tiếp việc.
- **local**: Graphify OSS chạy trên working tree.
- **mức plan**: cấp 0, 1, 2 theo [workflow](docs/rules/workflow.md); mức càng cao càng cần kiểm soát.
- **plan**: danh sách bước và điều kiện đạt cho một việc có hậu quả hoặc bất định, không chỉ việc lớn.
- **playbook**: bảng chọn nguồn, tool và skill cho agent.
- **source**: nguồn của một kết luận, kèm commit hoặc trạng thái dirty.
- **vết**: dấu để truy lại việc đã làm, thường là commit.
