# Quy tắc làm việc cho AI Agent — PrintWork

Tài liệu quy tắc hợp nhất duy nhất cho Google Antigravity trên `E:\PrintWork`. Giới thiệu và hướng dẫn chạy ở [README.md](README.md), nghiệp vụ ở [docs/domain.md](docs/domain.md), danh mục thiết kế đã duyệt ở [docs/designs/SITEMAP.md](docs/designs/SITEMAP.md).

## 1. Bối cảnh sản phẩm và môi trường vận hành

- **Sản phẩm:** PrintWork quản lý lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in (3 vai trò phân theo OU đầu tiên trong AD DN: Quản lý sản xuất, Điều phối viên, Nhân viên in).
- **Môi trường bắt buộc:**
  - **Client:** chạy trên **Windows 11, Windows 10 và Windows 7 (x64)** bằng một bộ cài duy nhất; hỗ trợ High-DPI trên Win 10/11; lưu cấu hình/log ở `%LOCALAPPDATA%\PrintWork` (không ghi vào `Program Files`); không yêu cầu Tailscale ở máy xưởng; có tính năng **kiểm tra cập nhật phiên bản mới** qua `GET /api/version` (kiểm `SHA-256` + chữ ký `RSA-SHA256`, hỗ trợ nhắc mềm và chặn cứng `HTTP 426` bắt buộc cập nhật khi dưới `min_supported_version`, không ép khởi động lại máy đang in).
  - **Server:** triển khai bằng Docker trên **NAS Synology DS923+ (DSM 7.3)** tại văn phòng, xác thực qua Active Directory / Kerberos (`ADVER-TT.LOCAL`, LDAP GSSAPI cổng 389, không simple bind). Xưởng ở mạng LAN khác dùng **NAS DS918+** (đồng bộ một chiều `SanXuat` từ DS923+ qua Synology Shared Folder Sync trên Tailscale, phục vụ SMB tại `192.168.1.10`).
- **Tech stack (đã chốt):**
  - **Server:** **Rust (`axum` + SQLite WAL)**. Cưỡng chế bằng máy: `cargo fmt --check`, `cargo clippy --workspace --all-targets -- -D warnings`, cấm `unwrap()`/`expect()` trong production code, dùng newtype cho đơn vị đo/quyền (`Mm`, `AreaMm2`, `ActorScope`).
  - **Client:** **C# WPF (`.NET Framework 4.8`, SDK-style `.csproj`)** chạy nhẹ dưới khay hệ thống trên Win 11/10/7 x64, ép TLS 1.2 (Schannel). Cưỡng chế bằng máy: `TreatWarningsAsErrors`, bật `Nullable`, Roslyn analyzers và `dotnet test` (xUnit).

## 2. Bản đồ SSoT và quy trình Notion (nhóm nhiều người)

| Nơi lưu | Vai trò SSoT | Nội dung được phép lưu |
| --- | --- | --- |
| **GitHub** (`E:\PrintWork`) | SSoT sản phẩm | Code ứng dụng, script build/verify, hướng dẫn cài đặt/giới thiệu/chạy (`README.md`), **living specs đã duyệt** (`docs/domain.md`, `docs/designs/*`), `.agents/hooks.json`, `.serena/project.yml`, `.graphifyignore`, và `AGENTS.md` |
| **Notion** (nhóm làm việc) | SSoT vận hành & thảo luận | Backlog/task, quyết định nội bộ (ADR), bản nháp chưa duyệt, trạng thái phiên, trao đổi với owner, nhật ký triển khai. Project PrintWork: `40733284-9a0e-8178-b71c-e62c49504ec4`, Tasks DB: `40733284-9a0e-8142-a87f-f9523097f451` |
| **Local `.dev/`** (gitignore) | Nháp tạm cục bộ | File nháp EGM, ghi chú tạm, không bao giờ đẩy lên GitHub |

- Tuyệt đối không đẩy backlog, quyết định nội bộ, bản nháp chưa duyệt, nhật ký trò chuyện hay file trạng thái phiên lên GitHub.
- Chống giẫm chân nhau trong nhóm: trước khi làm, gán `Assignee` và chuyển task sang `doing` trên Notion; hai người không sửa cùng một vùng nhạy cảm cùng lúc.
- Liên kết một chiều: Notion trỏ link về commit/tag/spec trên GitHub; khi Notion không truy cập được thì dừng lấy việc từ queue và chỉ làm việc owner giao trực tiếp.

## 3. Kim tự tháp Niềm tin và tiến hóa Rule (Living Rules)

- **Ưu tiên cưỡng chế bằng máy:** Compiler/type/linter/test/hook > Kiểm chứng chạy thật (Runtime Verification) > Văn bản (`AGENTS.md`).
- **Mọi lỗi lặp lại phải thành check tự động:** Mỗi khi AI mắc một lỗi có thể tái diễn, không chỉ nhắc lại bằng chữ — phải thêm test, lint rule, check trong `verify.ps1`, hoặc hook để chặn lỗi đó vĩnh viễn.
- **Bằng chứng chạy thật cho chủ dự án non-tech:** Thay đổi giao diện hoặc luồng nghiệp vụ phải kèm verification artifact (kết quả test + ảnh chụp màn hình hoặc smoke test E2E) để owner kiểm chứng nhanh.
- **Rule là tài liệu sống:** Rule được phép cập nhật khi PrintWork phát triển hoặc đổi tech stack (cần owner duyệt, ghi lý do trên Notion). Khi một quy tắc văn xuôi đã được cưỡng chế bằng check tự động thì rút gọn phần văn xuôi để `AGENTS.md` luôn ngắn gọn.

## 4. Quyền hạn, ranh giới và vùng nhạy cảm

**Thứ tự ưu tiên khi mâu thuẫn:** Lệnh trực tiếp của owner trong phiên > File này > `docs/domain.md` và living specs đã duyệt > suy luận của agent (phải nói rõ là suy luận).

- **Tự làm:** Đọc/sửa/tạo file trong `E:\PrintWork` đúng phạm vi SSoT; chạy build/test/verify; tạo nhánh ngắn, commit, đẩy nhánh và mở Pull Request vào `main` (PR thường được tự động squash-merge và xóa nhánh sau khi `CI Gate` xanh; dùng Draft PR hoặc nhãn `no-auto-merge` khi cần review tay trước khi gộp).
- **Phải hỏi owner trước:** Xóa thư mục lớn hoặc dữ liệu chưa backup/tag; sửa file ngoài `E:\PrintWork`; cài package hoặc đổi version tool/provider/model; đổi phạm vi nghiệp vụ hoặc quy tắc; gọi dịch vụ tốn tiền.
- **Cấm tuyệt đối:**
  1. Không đọc, in, commit hoặc gửi ra ngoài credential, token, khóa API, `.env`, `*.keytab`, database thật hoặc dữ liệu khách hàng thật.
  2. Không sửa lịch sử Git đã push; không push thẳng lên `main` (mọi thay đổi vào `main` phải đi qua Pull Request đạt `CI Gate`).
  3. Không viết application code trước khi có design được owner duyệt.
  4. Không dùng emoji trong mọi nội dung.
- **Hai mức plan:**
  - **Mức 0 (việc nhỏ):** Dễ revert trong 5 phút, không đổi hợp đồng, không chạm vùng nhạy cảm -> làm thẳng, chạy gate, commit.
  - **Mức 1 (việc lớn / đổi hợp đồng / vùng nhạy cảm):** Đổi schema, API/WS, cấu hình hoặc chạm **vùng nhạy cảm** (`auth` AD/Kerberos, `schema/migration`, giao lệnh/WebSocket, publish/sửa lệnh đã phát hành, cơ chế update, backup/restore, cấu hình deploy NAS) -> lập plan rõ phạm vi, rủi ro, rollback và chờ owner duyệt trước.

## 5. Điều phối EGM và `addyosmani/agent-skills` (cho chủ dự án non-tech)

- **Giao tiếp:** Giải thích tác động theo ngôn ngữ vận hành xưởng và văn phòng; khi cần owner quyết định thì hỏi từng câu ngắn (ưu tiên trắc nghiệm) kèm 1 lựa chọn `(Recommended)` và lý do ngắn; tóm tắt rủi ro, không đổ raw log.
- **Chặng 1 — Thiết kế (tính năng mới, đổi nghiệp vụ, vùng nhạy cảm):** Dùng **EGM** (`/egm:egm-brainstorm` -> `/egm:egm-draft` -> `/egm:egm-review`) kết hợp hỏi từng câu kiểu `/grill-me`. Vì 7/8 skill EGM không tự kích hoạt, agent phải dừng trước khi code và nhắc owner gọi đúng lệnh EGM, rồi tóm tắt phản biện Goldfish thành rủi ro nghiệp vụ để owner duyệt. Chỉ lưu bản đã duyệt vào `docs/designs/` và cập nhật `SITEMAP.md`. Không dùng `spec-driven-development`.
- **Chặng 2 — Thi công, test & sửa lỗi (việc nhỏ đi thẳng vào đây):** Dùng bộ **Addy Osmani** tự kích hoạt kết hợp `ponytail` mức `ultra`. Không dùng `egm-lite` cho việc nhỏ.
- **Chặng 3 — Nghiệm thu & phát hành:** Dùng **Addy Osmani** (review code, bảo mật, test) và **EGM** (`/egm:egm-drift-report`) để đối chiếu code với living specs đã duyệt.
- **Skill tạm bỏ qua (cập nhật lại nếu tech stack đổi sang web):** `spec-driven-development`, `frontend-ui-engineering`, `accessibility-engineering`, `browser-testing-with-devtools`, `web-performance-auditor`, `accessibility-auditor`.

### Khảo sát và sửa mã nguồn (Graphify & Serena)

- **Khi chạy cục bộ / Remote Control (có MCP):** Áp dụng tối đa trong pha code:
  - Dùng **Graphify** (MCP `graphify` hoặc skill `graphify`) trước khi đọc rộng để nắm kiến trúc, phụ thuộc liên tệp và blast radius (`graphify-out/graph.json`).
  - Dùng **Serena** (MCP `serena`) để tra tổng quan symbol, tìm tham chiếu và sửa/refactor theo symbol trên mã Rust (`server/`) và sau này là C# (`client/`), hạn chế đọc tràn toàn bộ tệp lớn khi chỉ cần một symbol.
  - Chỉ dùng công cụ đọc/tìm tệp thường cho chuỗi literal, tài liệu `.md`/`.resx`/`.sql`/cấu hình, hoặc tệp đã khoanh vùng.
- **Chính sách semantic & checkpoint pha code C#:**
  - Chỉ chạy **Graphify semantic extraction** (trích xuất tài liệu `.md` tốn token) khi owner yêu cầu rõ; cập nhật cấu trúc AST chạy bình thường qua `graphify` / watcher nền.
  - **Checkpoint trước pha code C# Client:** Khi bắt đầu khởi tạo `client/PrintWork.sln` (`.NET Framework 4.8`), agent phải chủ động nhắc owner rà soát và cấu hình kỹ lại `.serena/project.yml` (thêm language server `csharp`, cập nhật `ls_workspace_folders`/`ignored_paths`, chạy index lại) và `.graphifyignore` trước khi triển khai code rộng.
- **Fallback cho Remote Agents (Cloud) & khi lỗi MCP:** Khi chạy trong phiên không có MCP cục bộ (như Antigravity Remote Agents trên Cloud) hoặc khi MCP lỗi/chưa sẵn sàng, ghi chú ngắn lý do rồi chuyển êm sang công cụ đọc/tìm/sửa chuẩn của Antigravity và kiểm chứng bằng `verify.ps1`, không chặn oan luồng làm việc.
- **Ranh giới SSoT:** Chỉ lưu `.serena/project.yml` và `.graphifyignore` trên GitHub; giữ nguyên `.gitignore` cho `graphify-out/` và trạng thái cục bộ `.serena/*`. Không đẩy đường dẫn máy cá nhân lên repo, không dùng Graphify Cloud.

## 6. Đánh số phiên bản (SemVer), CI/CD và Gate

- **SemVer `vX.Y.Z`:** `MAJOR` cho thay đổi phá tương thích (bắt buộc nâng `min_supported_version`); `MINOR` cho tính năng mới tương thích ngược; `PATCH` cho sửa lỗi/vá bảo mật; `vX.Y.Z-rc.N` cho bản thử nghiệm (không đẩy lên kênh xưởng). Giữ 1 nguồn phiên bản duy nhất (`VERSION` ở gốc repo) đồng bộ Git tag, server image (`printwork-server:X.Y.Z`, cấm `:latest`/`:test` ở production), bộ cài client và `GET /api/version`.
- **CI/CD (bắt buộc Pull Request vào `main`):**
  - **CI trên mọi Pull Request và push lên `main` ([ci.yml](.github/workflows/ci.yml)):** Chạy `verify.ps1 -Scope Repo`, quét bí mật `gitleaks`, kiểm cú pháp `actionlint`, chạy theo vùng thay đổi (`verify.ps1 -Scope Server` trên Linux, smoke test Docker `/api/health`, `verify.ps1 -Scope Client` trên Windows, biên dịch thử bộ cài Inno Setup) và gộp vào 1 check bắt buộc **`CI Gate`**. Khi `CI Gate` đạt trên Pull Request (không phải Draft và không gắn nhãn `no-auto-merge`), workflow tự động squash-merge vào `main` và xóa nhánh nguồn. Nếu `main` đỏ CI, ưu tiên số 1 là sửa xanh hoặc revert qua PR mới.
  - **Quét bảo mật hàng tuần ([security-weekly.yml](.github/workflows/security-weekly.yml)):** Quét toàn lịch sử Git bằng `gitleaks`, `cargo audit` và kiểm tra lỗ hổng NuGet.
  - **CD/Release khi gắn tag `vX.Y.Z` ([release.yml](.github/workflows/release.yml)):** Cấm bỏ qua ngầm; smoke test container `/api/health`; build và ký bộ cài Windows (`SHA-256` + `RSA-SHA256`) kèm tự đối chiếu chữ ký với khóa công khai trong client; xuất GitHub Release kèm checklist tiếng Việt triển khai lên `DS923+` (không tự động đẩy thẳng sang NAS).
  - **Chốt chặn cục bộ cho kho Private Free:** Vì gói Private Free chưa có GitHub Ruleset, mọi máy làm việc bật hook phiên bản hóa `.githooks/pre-push` (chạy 1 lần: `git config core.hooksPath .githooks`) kết hợp `.agents/hooks/pre-tool-guard.ps1` (chặn đẩy thẳng `main`, `--no-verify` và sửa `core.hooksPath`); `verify.ps1` tự kiểm chứng cả hai.
- **Gate cục bộ bắt buộc trước khi báo xong hoặc commit:**
  ```powershell
  pwsh -File scripts/tooling/verify.ps1
  ```
  Đạt khi `exit 0`. Không sửa test để né lỗi; khi đổi hợp đồng phải cập nhật đồng bộ living specs (`docs/domain.md`, `docs/designs/*`). Trước thao tác phá hủy phải commit, tag và push trước.

## 7. Ngôn ngữ và phong cách mặc định

- **Trên GitHub:** Toàn bộ code (kể cả comment, identifier, tên test, log, `.xaml`) và commit message (**Conventional Commits**) bằng **tiếng Anh**; chuỗi hiển thị giao diện tiếng Việt tách riêng vào file resource (`.resx`); toàn bộ file `.md` bằng **tiếng Việt**, không emoji (chỉ cần Chú giải thuật ngữ ở các file spec/domain dài).
- **Phong cách mặc định:** Luôn bật **`ponytail` mức `ultra`** khi làm code và **`i-have-adhd`** khi giao tiếp với owner (đưa trạng thái/next action lên đầu, tối đa 5 bước kèm điều kiện đạt, kết thúc bằng 1 hành động dưới 2 phút; không áp dụng vào code, commit, tài liệu kỹ thuật hoặc prompt subagent). Giữ sẵn **`caveman*`** khi owner gọi.
