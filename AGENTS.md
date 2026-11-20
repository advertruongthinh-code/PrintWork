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

## Điều phối EGM và addyosmani/agent-skills (cho chủ dự án non-tech)

- **Giao tiếp thân thiện non-tech:** giải thích tác động theo ngôn ngữ vận hành xưởng và văn phòng; khi cần owner chốt quyết định thì hỏi từng câu ngắn (ưu tiên trắc nghiệm) kèm một lựa chọn đề xuất `(Recommended)` và lý do ngắn; tóm tắt rủi ro, không đổ raw log hay tường thuật ngữ kỹ thuật.
- **Chặng 1 — Thiết kế (tính năng mới, đổi nghiệp vụ, hoặc chạm vùng nhạy cảm):** Dùng bộ **EGM** (`/egm:egm-brainstorm` -> `/egm:egm-draft` -> `/egm:egm-review`) kết hợp cách hỏi từng câu một của `interview-me` / `/grill-me`. Vì 7/8 skill EGM có cờ `disable-model-invocation: true` không tự kích hoạt, agent phải dừng trước khi viết code và chủ động nhắc owner gọi đúng lệnh EGM tương ứng, rồi tóm tắt kết quả phản biện Goldfish thành rủi ro nghiệp vụ để owner duyệt. Không dùng `spec-driven-development`.
- **Chặng 2 — Thi công, test & sửa lỗi (việc nhỏ đi thẳng vào đây, không kéo EGM):** Dùng nhóm lõi **Addy Osmani** tự kích hoạt (`planning-and-task-breakdown`, `incremental-implementation`, `test-driven-development`, `debugging-and-error-recovery`, `doubt-driven-development`) kết hợp `ponytail` mức `ultra`. Không dùng `egm-lite` cho việc nhỏ.
- **Chặng 3 — Nghiệm thu & phát hành:** Dùng **Addy Osmani** (`code-review-and-quality`, `security-and-hardening` cùng 3 persona `code-reviewer`, `security-auditor`, `test-engineer`) để rà chất lượng và bảo mật code; dùng **EGM** (`/egm:egm-drift-report`) khi cần đối chiếu code với bản thiết kế đã duyệt.
- **Bỏ qua trong PrintWork (app desktop Qt 5.15):** `spec-driven-development`, `frontend-ui-engineering`, `accessibility-engineering`, `browser-testing-with-devtools`, `web-performance-auditor`, `accessibility-auditor`.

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

## Phong cách mặc định

- **`ponytail` mức `ultra`:** luôn bật mặc định cho mọi tác vụ viết, sửa, refactor hoặc review code — chọn giải pháp tối giản nhất đáp ứng đủ yêu cầu, tránh over-engineering và code thừa.
- **`i-have-adhd`:** luôn bật mặc định khi giao tiếp với owner — đưa trạng thái hoặc next action lên đầu, đánh số bước ngắn gọn kèm điều kiện đạt, bỏ lan man, kết thúc bằng một hành động dưới 2 phút. Không áp dụng phong cách này vào source code, commit message, tài liệu kỹ thuật hoặc prompt subagent.
- **`caveman*`:** giữ sẵn trong Antigravity để dùng khi owner gọi hoặc yêu cầu nén ngắn tối đa.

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
