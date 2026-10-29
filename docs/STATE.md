# Trạng thái hiện tại

- Cập nhật: 2026-10-29.
- Giai đoạn: design P0 đã duyệt; lô code 1 đang chạy, bước 1 xong. Infrastructure gate của lô còn mục 1 (AS-REQ từ Rust), 3 (script backup) và 4 (keytab production); mục 2 owner đã bỏ qua ngày 29/10.
- Domain: hệ thống lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Chi tiết ở [domain](domain.md). Bản cập nhật 2026-10-28 chuyển trạng thái sang cấp lệnh, dùng SQLite, lưu đường dẫn file tương đối, bỏ extracted dimension, và thêm mục giao lệnh với ba mốc.
- Rà lại: vòng Goldfish thứ hai gồm bốn lens, chạy trên chính D7, D8, D18. Sáu lỗi tìm ra đã sửa trong domain: Draft và Published chưa định nghĩa; append-only xung đột với cắt dữ liệu archive; D7 chưa vào domain; D18 chưa vào domain; file SQLite nằm trong shared folder bị ShareSync; sửa nội dung sau phát hành không có revision. Ba việc còn lại chuyển sang design: hình dạng bảng giao, nội dung ack, luật tranh chấp ghi của SQLite.
- Application code: lô code 1 bước 1, 1b và phần lõi bước 2 xong ngày 29/10. Bước 2 đã có `role` map OU, `session` lưu hash token với hạn và purge, `auth` với lockout, kiểm mật khẩu, tra directory; 35 test đạt. Chưa có adapter Kerberos và LDAP thật. Bước 3 đến 6 chưa làm.
- Ràng buộc: không viết code trước khi có design được owner duyệt.
- Design: [SITEMAP](designs/SITEMAP.md) có design [lệnh sản xuất và báo cáo diện tích in](designs/lenh-san-xuat-va-bao-cao.md) ở trạng thái approved. Bản 2026-10-29 viết lại theo brainstorm: mỗi lệnh một file, diện tích gõ tay, bốn trạng thái gồm Đã báo cáo, xóa trực tiếp có cảnh báo, báo cáo tháng CSV/XLSX, một bộ cài client có khay và cập nhật, backup bằng script DSM đẩy lên Google Drive.
- Addendum dashboard 29/10: [bản draft](designs/lenh-san-xuat-va-bao-cao-addendum-dashboard.md) sửa Non-Goals và NFR, thêm `GET /api/dashboard`, tile theo vai trò, lộ trình Widgets trước, và hợp đồng test bốn mức (QtTest widget với `FakeOrderApi`, selftest offscreen, script `client-agent-check.ps1` làm goal cho vòng lặp agent). Chờ owner duyệt; chưa code. Nguồn: `.dev/egm/concepts_brief_client_dashboard.md`.
- Queue: task P0 "Design đầu tiên: lệnh sản xuất và m² lý thuyết", trạng thái doing, agent DSH.
- EGM: lần chạy đầu trên DSH đã kiểm chứng cả ba điểm cần đo. Tạo được subagent, đọc được file persona trong `C:\Users\halal\.agents\vendor\elephant-goldfish-model\agents`, ghi đúng `.dev/egm`. Sáu reviewer Goldfish chạy song song, tổng hợp trực tiếp thay vì qua synthesizer vì DSH chưa xác nhận được khả năng lồng subagent. Artifact trong `.dev/egm`: `concepts_brief.md` là brief chính, kèm `working_hypothesis.md`, `hosting_options.md`, `nas_probe.sh`. Thư mục này đã ignore, không commit.
- Phát hiện kỹ thuật đã đo trong phiên:
  - NAS DS923+ chạy DSM 7.3.2, 4 lõi, RAM khả dụng 1 898 MiB, volume còn 899 GB. Không có Docker, Container Manager, PostgreSQL, Web Station hay MariaDB. Muốn chạy server trên NAS phải cài Container Manager.
  - Synology Directory Server từ chối LDAP simple bind với lỗi "Strong authentication is required". Kerberos 88 và 464 mở. Xác thực phải đi qua Kerberos.
  - Chứng chỉ Let's Encrypt cho `*.nas-adver-tt-hq.synology.me` hợp lệ tới 14/01/2027. 443 mở. Các cổng 88, 389, 445 và 2244 cũng đang mở ra internet.
  - Máy xưởng chạy Windows 7. Qt 5.15 hỗ trợ Win7, Qt 6 không. Tailscale không dùng được trên Win7.
  - Cấu trúc `SanXuat` trên NAS khớp dạng `<nhóm>\<ngày D.M.YYYY>\<tên file>`, nhưng cấp một trộn tên máy in với tên máy cắt và nhóm công việc, nên không suy được đường dẫn từ field machine.
  - Shell DSH trên `E:\PrintWork` lỗi `SetNamedSecurityInfoW ... grantWrite`; đã cấp quyền thư mục cho tài khoản hiện tại, `pwsh` chạy lại được. Báo cáo ở `.dev/acl-report`, đã ignore.
- Quyết định owner đã chốt trong phiên: ba trạng thái ở cấp lệnh; SQLite thay PostgreSQL; server chạy trong container trên NAS; đăng nhập bằng tài khoản domain trên NAS; file trong `SanXuat` bị worker dọn định kỳ hai tuần một lần; đường dẫn file lưu tương đối.
- Quyết định còn mở trước khi viết design: không còn. D4, D7, D8, D18 đã chốt trong phiên.
- Quyết định thêm khi rà design: mm là đơn vị chuẩn trong database; kích thước tách từ tên file xuất in hoặc nhập tay; điều phối viên phải nêu lý do khi nhập tay, quản lý sản xuất được miễn và hệ thống ghi tên; nhân viên in được cả ba chuyển đổi trạng thái.
- Rà design: báo cáo trong `.dev/egm`: `zoom_out_report.md`, `comprehension_report.md`, `critic_report.md`, `goldfish_review_report.md`, `nas-infrastructure-report-2026-10-29.md`, `lo-1-runbook.md`, `intermediate_zoom_out_report.md`. Vòng 1 sửa 26 đề xuất; vòng 2 có 1 blocker và 17 major, đã sửa; vòng 3 có 1 blocker và 5 major, đã sửa. Stage 8 có 3 blocker và 4 major; owner chốt giữ client tự tính m², backup đi Google Drive, thêm báo cáo tháng và Settings cho lịch backup; các điểm còn lại đã ghi vào design.
- Lô 1: owner duyệt bước 1 đến 4, đã đạt cả bốn. Bước 1: Docker 24.0.2, `hello-world`, RAM khả dụng 1 933 MiB, `--memory=256m`. Bước 2: tạo `Setup/PrintWork/data` và `backup`, xóa share `PrintWork` cũ sau khi kiểm rỗng. Bước 3: GSSAPI đọc đúng DN của `In01`, keytab đã xóa, `printwork-svc` đã tắt. Bước 4: WebSocket đi qua reverse proxy, echo 457 ms, idle timeout 60 giây, ping 25 giây giữ kết nối qua 100 giây. Container `printwork-ws-test` chỉ để thử, cần xóa sau khi owner xác nhận.
- Agent stack: graphify 0.9.97, serena 2.1.0, chrome-devtools 1.12.0, wrapper `C:\Users\halal\.codex\tooling\bin\mcp.ps1`, kho skill `C:\Users\halal\.agents\skills`.
- Playbook: [agent-playbook](operations/agent-playbook.md); Cloud first, local fallback khi cloud lỗi hoặc owner chỉ định local; DSH có `graphify` local và `graphify-cloud`.
- DSH cloud: chạy qua protocol proxy 2025-06-18; `list_workspaces`, `list_repositories`, `graph_stats` gọi được. Cloud index `912fa77`, 57 node tại lần kiểm; local cho code mới hơn.
- Cloud query domain docs: `query_graph` trả `grounded=false`, top 0.33 dưới floor 0.35 tại `912fa77`; local có docs.
- Local Graphify: 337 node/464 edge tại `691d24f`; chạy `graphify update` trước query.
- Cloud: PrintWork index `912fa77`, 57 node; TruongThinhWebsite ready 1.888 node.
- Codex CLI: `graphify` local và `graphify-cloud` gọi được; skill 75. Claude 48 theo handoff.
- Skill packs: agent-skills 25/25, using-agent-skills upstream, 4 persona; EGM 7/7.
- Tooling đã kiểm: cloud 27 tool, local Graphify 10 tool, Serena 23 tool, chrome 32 tool, skill 66 (7 EGM).
- Gate: `pwsh -File scripts/tooling/verify.ps1` exit 0.
- Luật plan: từ 2026-10-28 thay ngưỡng 200 dòng bằng năm câu hỏi và ba mức, chi tiết ở [workflow](rules/workflow.md). Owner đã chốt.
- Quyết định còn mở của domain: note tại Workshop, phạm vi dashboard, Archive Viewer, cập nhật phiên bản, cơ chế sao lưu và phục hồi, FQDN cho hostname riêng của PrintWork.
- Bàn giao: ChatGPT tiếp quản luồng EGM còn dở và khảo sát NAS theo `.dev/egm/handoff-to-chatgpt-2026-10-29.md`.
- Design đã qua 3 vòng loop lần một và 4 vòng loop lần hai, chấp nhận ở giới hạn 5 vòng; owner đã duyệt, SITEMAP chuyển `approved`.
- Môi trường build ngày 29/10: Rust 1.99.1 cài bằng winget, toolchain `stable-x86_64-pc-windows-msvc`. MSVC 14.44 và 14.51 trả `D8050` khi biên dịch `sqlite3.c` với `/Z7`; xử lý bằng `[profile.dev] debug = 0`. Thư mục temp hệ thống từ chối tạo thư mục từ tiến trình test, nên test dùng `target/test-data`.
- Quyết định owner chốt 29/10 cho lô code 1: mã lệnh `PW-YYYY-NNNNNN` cấp lúc tạo nháp, năm đóng băng lúc cấp, số reset mỗi 1/1 theo giờ Việt Nam, tối thiểu 6 chữ số và tối đa 9; khóa chính vẫn là `orders.id` số nguyên, `order_code` là cột TEXT thường có unique index để tìm tiền tố; khóa ngoại giữ số nguyên. Người tạo gộp vào `assignee`, server lấy từ phiên và bắt buộc; các cột nội dung khác của nháp được NULL. Bỏ hẳn polling và long-poll, chỉ WebSocket, resume bằng `change_log`; kênh `office:<username>` và `office:all` lọc theo `visible_orders`; điều phối viên chỉ thấy lệnh mình tạo. Design đã cập nhật theo các quyết định này.
- Brainstorm 29/10: sáu Goldfish chạy trên giả thuyết mã lệnh, brief ở `.dev/egm/concepts_brief_order_number.md`. Ba lỗi nặng được sửa trong design: `updated_seq` không có nguồn bền (thay bằng `change_log`), xóa hẳn làm client offline giữ lệnh ma (resume đọc cả dòng xóa), báo cáo không in lại được mã (chụp `order_code` và `order_year` trong `report_lines`).
- Review 29/10 (consolidated, đủ 5 stage, 9 reviewer): 12 blocker, 11 major, 24 việc. Báo cáo ở `.dev/egm/consolidated_review_report.md`. Owner chốt bốn điểm: giữ một cột `assignee` cho người tạo và người phụ trách, không có `created_by`; chỉ quản lý đóng sổ; sửa `0001` tại chỗ; `order_code` là cột TEXT thường. Design, plan và schema đã sửa theo bốn điểm này; các blocker schema, checksum, cấp số và tìm tiền tố đã xong ở bước 1b.
- Còn mở sau review: hợp đồng route search, `change_log` kind và retention cho bước 4, bảng route đầy đủ, khối lượng và tiêu chí sản phẩm, RTO một NAS, cảnh báo hạn chứng chỉ.
- `printwork-svc` đã bật lại ngày 29/10 bằng `samba-tool user enable`, đặt mật khẩu ngẫu nhiên không ghi lại. Keytab xuất bằng `samba-tool domain exportkeytab` ra `/volume1/Setup/PrintWork/config/printwork.keytab`, quyền `600`, chủ `root:root`; `kinit -k` chạy được và bind GSSAPI đọc đúng DN của `In01`. Tài khoản chỉ thuộc `Domain Users`, chưa cần quyền ghi directory.
- Directory là AD domain do Synology Directory Server dựng: domain `adver-tt.local`, DC `NAS.adver-tt.local`, single domain with OUs. Truy vấn qua LDAP v3 cổng 389 với GSSAPI, không simple bind. Realm `ADVER-TT.LOCAL`, base DN `DC=adver-tt,DC=local`, user dưới `OU=BENTRE`. AS-REQ từ Rust đạt với `In01`; bind GSSAPI đạt khi đặt `SASL_NOCANON on`. LDAPS 636 đóng, StartTLS hỏng. Báo cáo ở `.dev/egm/asreq-spike-2026-10-29.md` và `.dev/egm/ldap-gssapi-spike-2026-10-29.md`.
- Adapter Linux đã viết ngày 29/10: `krb5.rs` kiểm mật khẩu qua shim C gọi `krb5_get_init_creds_password` (dùng `krb5_free_cred_contents` cho struct trên stack, không dùng `krb5_free_creds`); `ad.rs` bind AD qua `ldap3` + GSSAPI, tìm theo `sAMAccountName`, trả DN và display name. Chạy trong container với keytab: `LOGIN_OK user=In01 display=Nguyễn Quang Thoại role=Operator token_len=64`. `ldap3` nhận hostname, tự thêm `ldap@`. Đã thêm SPN `ldap/10.0.0.10` và `ldap/100.100.99.123` cho `NAS$`.
- Route login xong ngày 29/10: axum phục vụ `/healthz` và `POST /api/login`, gọi adapter trong `spawn_blocking`, trả token và role; sai mật khẩu 401, khóa 423, directory lỗi 503. Chạy trong container với keytab: `healthz=200`, `login_status=200` kèm token và `role=operator`, `wrong_status=401`.
- Container thật đã dựng và chạy thử ngày 29/10: `container/Dockerfile` hai tầng, entrypoint `kinit -k` rồi start server, renew 6 giờ, healthcheck `/healthz`. Image `printwork-server:test` chạy `--network host` trên NAS trả `healthz=200` và login `200` với token, role `operator`.
- Deploy 29/10: container `printwork` chạy trên NAS với `--network host --memory=512m`, mount `/volume1/Setup/PrintWork/config` vào `/config` (read-only) và `data` vào `/data`; reverse proxy có sẵn từ Lô 1 trỏ `printwork.nas-adver-tt-hq.synology.me:443` về `localhost:8080`. Kiểm từ ngoài: `healthz=200`, login đúng `200` kèm token, sai mật khẩu `401`. Image hiện tag `printwork-server:test`, cần đặt tag phiên bản trước khi dùng thật.
- Bước 3 xong phần lõi ngày 29/10: phát hành kiểm đủ trường, khổ máy in và quan hệ máy in–vật liệu; sáu chuyển trạng thái đúng ma trận với điều kiện lý do; sửa sau phát hành tạo `order_versions`; xóa chỉ với Đã hủy, kiểm lý do trong catalog và ghi `audit.log` kèm tombstone; `POST /api/commands` idempotent theo `command_id`, kiểm `expected_status`/`expected_published`. 52 test đạt.
- Bước 4 phần lõi xong ngày 29/10: đăng ký thiết bị, phát hành tạo một dòng `queued` cho mỗi thiết bị của người thực hiện, đánh dấu `sent` khi đẩy, ack `delivered`/`seen`, resume đọc `delivery_events` và `change_log` lọc theo role; WebSocket `/ws` có hello, resume, ack, ping và đẩy sự kiện trực tiếp cho cả hai shell. 55 test đạt. Chưa chạy thử WebSocket trong container.
- Bước 6 phần máy chủ xong ngày 29/10: `reports::finalize` chụp lệnh done theo tháng giờ Việt Nam, tạo bản 1 rồi bản sửa, `report_lines` giữ mã và năm; export CSV UTF-8 BOM, dấu `;`, số thập phân dấu phẩy. Route `POST /api/reports/finalize` và `GET /api/reports/{id}/export.csv`. 62 test đạt. Chưa có lịch tự chạy.
- Scheduler báo cáo xong ngày 29/10: chạy mỗi giờ, sau `report_day` của tháng thì chốt tháng trước nếu chưa có báo cáo, actor `system`; chạy bù sau downtime. 63 test đạt.
- Bước 5 mở khoá ngày 29/10: cài Qt 5.15.2 `win64_msvc2019_64` bằng aqtinstall vào `C:\Qt\5.15.2\msvc2019_64`, CMake 4.4.4 bằng winget. Client `apps/client` build bằng MSVC 2022, có `api` parse login, `LoginWindow`, `MainWindow` router theo role; test QtTest đạt; chạy `--selftest` với `QT_QPA_PLATFORM=offscreen` đăng nhập thật qua HTTPS và thoát 0. Chưa có form tạo lệnh, danh sách và chi tiết.
- Client có thêm danh sách lệnh cho cả hai shell, nút Tải lại, ô chọn dòng; shell văn phòng có dialog tạo nháp và nút Phát hành, shell xưởng có nút Hoàn thành gửi `change_status`. Bảng hiển thị mã, khách hàng, người thực hiện, nhãn trạng thái tiếng Việt. Test QtTest thêm case parse danh sách; selftest offscreen đăng nhập, tải danh sách và thoát 0.
- E2E máy chủ 29/10: tạo `PW-2026-000001`, phát hành, thiết bị `In01` đăng ký, chuyển Hoàn thành; báo cáo `2026-10` ra CSV `In 01;1;1,000000;2`. Lệnh thứ hai tạo dòng giao `queued` cho thiết bị 1.
- WS E2E 29/10: publish khi offline (`PW-2026-000007`) được đẩy bù khi kết nối lại; publish khi online (`PW-2026-000008`) tới ngay trên socket; client Python nhận `hello`, `order`, gửi đổi trạng thái. Ack `delivered`/`seen` mới kiểm ở mức đơn vị.
- Client GUI 29/10: lỗi "no Qt platform plugin" do `QT_QPA_PLATFORM` bị đặt thành một dấu cách; app bỏ qua biến rỗng, cửa sổ mở đúng `PrintWork - Đăng nhập`, RAM 30,3 MB khi ở màn đăng nhập.
- Kiểm lại sau khi ngắt Tailscale 29/10: HTTPS public `healthz=200`, login quản lý được, 8 lệnh, báo cáo `2026-10` version 2, CSV `In 01;3;1,420000;4`; SSH qua `nas-adver-tt-hq.synology.me:2244`; container healthy; WS đẩy bù 7 lệnh và nhận lệnh live; client Qt selftest đăng nhập được. Client cần `libssl-1_1-x64.dll` và `libcrypto-1_1-x64.dll` bản 1.1.1w cạnh exe vì Qt 5.15 dùng OpenSSL, không dùng Schannel; bản 1.1.0l có sẵn trên máy không nạp được.
- Vá bảo mật WS 29/10: `delivery::device_owned_by` chặn `device_id` của người khác trước khi replay pending và trước khi nhận ack; `send_pending` không còn đọc id chưa xác thực. Thêm test `a_device_belongs_only_to_its_owner`. Contract server/src và drift report cập nhật theo.
- Deploy bản vá WS 29/10: build lại image trên NAS từ archive LF, container `printwork` recreate với `--network host --memory=512m` và hai mount cũ; `healthz=200`, login manager `200`. Kiểm sống: WS của `In01` nêu device của manager nhận `hello.device_id=null`, nêu device 1 của chính mình nhận `device_id=1`.
- Sự cố checksum khi deploy: `git archive` trên Windows xuất `0001_init.sql` bằng CRLF, database đang giữ checksum bản LF nên server dừng với `ChecksumMismatch`. Đã thêm `*.sql text eol=lf` vào `.gitattributes` và build lại từ bản LF. Nếu có checkout tương lai vẫn CRLF thì cần chuẩn hoá CRLF trong `db::checksum_of` hoặc chấp nhận checksum cũ khi migrate.
- Next action: đóng gói client kèm OpenSSL 1.1.1w và Qt DLL; lô 1 không còn việc bắt buộc.

## Chú giải thuật ngữ

- **brief**: bản tổng hợp concept sau khi qua Goldfish, đầu vào của `egm-draft`.
- **cloud**: Graphify Cloud MCP, graph index trên snapshot GitHub.
- **design**: tài liệu thiết kế được owner duyệt trước khi code.
- **domain**: miền sản phẩm và quy tắc nghiệp vụ.
- **fallback**: chuyển sang local khi cloud lỗi, lệch hoặc thiếu.
- **gate**: bước kiểm chứng bắt buộc.
- **Goldfish**: reviewer chạy trong context sạch của EGM.
- **local**: Graphify OSS chạy trên working tree.
- **playbook**: bảng chọn nguồn, tool và skill cho agent.
- **queue**: hàng đợi công việc trên Notion.





