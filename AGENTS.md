# Quy tắc làm việc cho AI Agent — PrintWork

Tài liệu quy tắc hợp nhất duy nhất cho Google Antigravity trên `E:\PrintWork`. Giới thiệu và hướng dẫn chạy ở [README.md](README.md), nghiệp vụ ở [docs/domain.md](docs/domain.md), danh mục thiết kế đã duyệt ở [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md).

## 1. Bối cảnh sản phẩm và ràng buộc kỹ thuật

- **Sản phẩm:** PrintWork quản lý lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in (3 vai trò phân theo OU đầu tiên trong AD DN: Quản lý sản xuất, Điều phối viên, Nhân viên in).
- **Ràng buộc hạ tầng bắt buộc:**
  - Máy xưởng chạy **Windows 7**: client phải tương thích Win7 (dùng Qt 5.15.2 + OpenSSL 1.1.1w, không dùng Qt 6, không dùng OpenSSL 3, không dùng Tailscale ở máy xưởng).
  - Server triển khai trên **NAS Synology DS923+ (DSM 7.3)**, xác thực qua Active Directory / Kerberos (`ADVER-TT.LOCAL`, LDAP GSSAPI cổng 389, không simple bind), cơ sở dữ liệu SQLite (WAL, `foreign_keys=ON`, migration kiểm SHA-256 với kết thúc dòng `LF`).

## 2. Bản đồ SSoT (GitHub — Notion — Local)

Dự án có nhiều người tham gia nên tách bạch rõ nguồn chân lý:

| Nơi lưu | Vai trò SSoT | Nội dung được phép lưu |
| --- | --- | --- |
| **GitHub** (`E:\PrintWork`) | SSoT sản phẩm | Code ứng dụng, script build/verify, hướng dẫn cài đặt/giới thiệu/chạy (`README.md`), **living specs đã duyệt** (`docs/domain.md`, `docs/designs/*`), và `AGENTS.md` |
| **Notion** (nhóm làm việc) | SSoT vận hành & thảo luận | Backlog/task, quyết định nội bộ (ADR), bản nháp chưa duyệt, trạng thái phiên, nhật ký trao đổi với owner và triển khai. Project PrintWork: `40733284-9a0e-8178-b71c-e62c49504ec4`, Tasks DB: `40733284-9a0e-8142-a87f-f9523097f451` |
| **Local `.dev/`** (gitignore) | Nháp tạm cục bộ | File nháp EGM, ghi chú tạm, không bao giờ đẩy lên GitHub |

- Tuyệt đối **không đẩy lên GitHub** backlog, quyết định nội bộ, bản nháp thiết kế chưa duyệt, nhật ký trò chuyện hay file trạng thái phiên.
- Liên kết một chiều: Notion trỏ link về commit/spec trên GitHub, không chép ngược nội dung thảo luận từ Notion lên GitHub. Khi Notion không truy cập được thì dừng lấy việc từ queue và chỉ làm việc owner giao trực tiếp.

## 3. Thứ tự ưu tiên, quyền hạn và ranh giới

**Thứ tự ưu tiên khi mâu thuẫn:** Lệnh trực tiếp của owner trong phiên > File này > `docs/domain.md` và living specs đã duyệt > suy luận của agent (phải nói rõ là suy luận).

**Được làm không cần hỏi:**
- Đọc, sửa, tạo file trong `E:\PrintWork` theo đúng phạm vi SSoT.
- Chạy script, build và test trong phạm vi repo.
- Tự commit và push gọn lên `origin/main` sau khi đạt gate.

**Phải hỏi owner trước:**
- Xóa thư mục lớn hoặc dữ liệu chưa backup/tag.
- Sửa file ngoài repo `E:\PrintWork`.
- Cài package, đổi version tool, đổi provider hay model.
- Đổi phạm vi sản phẩm, nghiệp vụ, hoặc cam kết với bên ngoài.
- Gọi dịch vụ tốn tiền.

**Cấm tuyệt đối:**
1. Không đọc, in, commit hoặc gửi ra ngoài credential, token, khóa API, `.env`, `*.keytab`, database thật hoặc dữ liệu khách hàng thật.
2. Không sửa lịch sử Git đã push.
3. Không tạo PR lẻ tẻ; làm và đẩy gọn trên `main` (chỉ mở PR khi owner yêu cầu cho đợt lớn).
4. Không viết application code trước khi có design được owner duyệt.
5. Không sửa project khác trên cùng máy.
6. Không dùng emoji trong mọi nội dung.

## 4. Quy trình làm việc và điều phối skill (cho chủ dự án non-tech)

**Đầu phiên:** Đọc phần liên quan trong [docs/domain.md](docs/domain.md) và [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md); kiểm tra task trên Notion (nếu truy cập được) và `git status`. Khảo sát code trực tiếp trên working tree và kiểm chứng lại bằng compiler/test.

**Hai mức plan:**
- **Mức 0 (việc nhỏ):** Thay đổi nhỏ, dễ revert trong 5 phút, không đổi hợp đồng, không chạm vùng nhạy cảm -> làm thẳng, chạy gate, commit.
- **Mức 1 (việc lớn / đổi hợp đồng / vùng nhạy cảm):** Đổi schema, API/WS, đường dẫn file, config hoặc chạm **vùng nhạy cảm** (`auth` AD/Kerberos, `schema/migration`, giao lệnh/WebSocket, publish hoặc sửa lệnh đã phát hành, backup/restore, cấu hình deploy NAS) -> lập plan rõ phạm vi, bước làm, rủi ro, rollback và chờ owner duyệt trước. Agent không tự chuyển design/plan sang `approved`.

**Điều phối 3 chặng EGM + `addyosmani/agent-skills`:**
- **Giao tiếp thân thiện non-tech:** Giải thích tác động theo ngôn ngữ vận hành xưởng và văn phòng; khi cần owner quyết định thì hỏi từng câu ngắn (ưu tiên trắc nghiệm) kèm 1 lựa chọn đề xuất `(Recommended)` và lý do ngắn; tóm tắt rủi ro, không đổ raw log hay tường thuật ngữ kỹ thuật.
- **Chặng 1 — Thiết kế (tính năng mới, đổi nghiệp vụ, hoặc vùng nhạy cảm):** Dùng **EGM** (`/egm:egm-brainstorm` -> `/egm:egm-draft` -> `/egm:egm-review`) kết hợp cách hỏi từng câu của `interview-me` / `/grill-me`. Vì 7/8 skill EGM có cờ `disable-model-invocation: true`, agent phải dừng trước khi code và chủ động nhắc owner gọi lệnh EGM tương ứng, rồi tóm tắt kết quả phản biện Goldfish thành rủi ro nghiệp vụ để owner duyệt. Chỉ lưu bản đã duyệt vào `docs/designs/` và cập nhật `SITEMAP.md`. Không dùng `spec-driven-development`.
- **Chặng 2 — Thi công, test & sửa lỗi (việc nhỏ đi thẳng vào đây, không kéo EGM):** Dùng nhóm lõi **Addy Osmani** tự kích hoạt (`planning-and-task-breakdown`, `incremental-implementation`, `test-driven-development`, `debugging-and-error-recovery`, `doubt-driven-development`) kết hợp `ponytail` mức `ultra`. Không dùng `egm-lite` cho việc nhỏ.
- **Chặng 3 — Nghiệm thu & phát hành:** Dùng **Addy Osmani** (`code-review-and-quality`, `security-and-hardening` cùng 3 persona `code-reviewer`, `security-auditor`, `test-engineer`) để rà code và bảo mật; dùng **EGM** (`/egm:egm-drift-report`) để đối chiếu code với living specs đã duyệt.
- **Bỏ qua trong PrintWork (app desktop Qt 5.15):** `spec-driven-development`, `frontend-ui-engineering`, `accessibility-engineering`, `browser-testing-with-devtools`, `web-performance-auditor`, `accessibility-auditor`.

## 5. Lệnh kiểm chứng và tiêu chuẩn chất lượng

Gate bắt buộc trước khi báo xong hoặc commit:

```powershell
pwsh -File scripts/tooling/verify.ps1
```

- Gate đạt khi `exit 0`. Khi có mã nguồn, chạy thêm bộ test tương ứng (`cargo test --workspace`, build + `ctest` cho client) và tích hợp vào `verify.ps1`.
- Mỗi claim cần bằng chứng thật (lệnh, output, đường dẫn file). Không sửa test để né lỗi; nếu đổi hợp đồng thì cập nhật đồng bộ living specs (`docs/domain.md`, `docs/designs/*`) và nêu rõ.
- Commit nhỏ, rõ ràng, theo **Conventional Commits** bằng tiếng Anh. Trước thao tác phá hủy phải commit, tag và push trước khi xóa.
- Cuối phiên cập nhật trạng thái/evidence/next action trên Notion (nếu truy cập được) và gửi handoff ngắn: đã làm, đang dở, chặn ở đâu.

## 6. Ngôn ngữ và phong cách mặc định

- **File trên GitHub:**
  - Toàn bộ code (kể cả comment, identifier, tên test, log) và commit message: **tiếng Anh**.
  - Toàn bộ file `.md`: **tiếng Việt**, không emoji.
- **Phong cách mặc định:**
  - **`ponytail` mức `ultra`:** Luôn bật mặc định cho mọi tác vụ viết, sửa, refactor hoặc review code — chọn giải pháp tối giản nhất đáp ứng đủ yêu cầu, tránh over-engineering.
  - **`i-have-adhd`:** Luôn bật mặc định khi giao tiếp với owner — đưa trạng thái hoặc next action lên đầu, đánh số bước ngắn gọn kèm điều kiện đạt (tối đa 5 bước), bỏ lan man, kết thúc bằng 1 hành động dưới 2 phút. Không áp dụng vào source code, commit message, tài liệu kỹ thuật hoặc prompt subagent.
  - **`caveman*`:** Giữ sẵn để dùng khi owner gọi hoặc yêu cầu nén ngắn tối đa.

## Chú giải thuật ngữ

- **living specs**: tài liệu nghiệp vụ và thiết kế đã duyệt trên GitHub, luôn được cập nhật khớp với code thật.
- **gate**: bước kiểm chứng bắt buộc trước khi báo hoàn thành.
- **SSoT**: Single Source of Truth, nguồn chân lý duy nhất cho từng loại thông tin.
- **vùng nhạy cảm**: khu vực thay đổi có rủi ro cao, bắt buộc lập plan và owner duyệt trước khi thực thi.
