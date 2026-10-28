# Lệnh sản xuất và m² lý thuyết

*   **Author:** DSH (agent)
*   **Status:** Draft
*   **Date:** 2026-10-28

--------------------------------------------------------------------------------

## Overview

PrintWork ghi lệnh in thành một bản ghi dùng chung giữa văn phòng và xưởng, kèm m² lý thuyết tính từ kích thước và số lượng. Bản ghi này thay cho chuỗi Zalo cộng trí nhớ của người nhận, vốn không để lại dấu vết nào.

Phạm vi slice 1 là một đường chạy thật giữa hai máy: văn phòng tạo lệnh có nhiều component với kích thước và số lượng thật, thấy m² ngay khi nhập, phát hành khi mọi component đã gắn đường dẫn file. Lệnh tới máy xưởng qua internet, nhân viên in mở chi tiết lệnh, đổi trạng thái lệnh, và văn phòng thấy trạng thái mới cùng lịch sử còn nguyên sau khi khởi động lại server.

## The Problem

Hôm nay chưa có phần mềm nào quản lý lệnh in. Điều phối viên nhắn Zalo hoặc gọi điện xuống xưởng; xưởng vào Synology Drive hoặc trang web của Synology để lấy file trên NAS. Kết quả là:

*   Không có bản ghi lệnh. Muốn biết tháng trước in những gì phải dựng lại từ tin nhắn và trí nhớ.
*   Không ai cộng m². Con số diện tích in chỉ tồn tại nếu có người ngồi tính tay, và không gắn được với lệnh nào.
*   Không ai biết lệnh nào xong. Trạng thái nằm trong đầu nhân viên in.
*   File nằm rải trong `SanXuat` theo nhóm và ngày, có worker dọn định kỳ hai tuần một lần, nên đường dẫn cũ sẽ chết.

Điểm quan trọng: Zalo đã gửi được nội dung lệnh xuống xưởng. Cái thiếu không phải kênh truyền mà là bản ghi.

## Goals

*   **Bản ghi lệnh có địa chỉ.** Mỗi lệnh có mã, khách hàng, nhân viên phụ trách, ngày nhận, và 1..N component. Mở lại sau nhiều tháng vẫn đọc được.
*   **m² đúng, không mơ hồ, đổi được đơn vị.** Một công thức duy nhất, tính trên số nguyên, không dùng số thực, làm tròn đúng một lần khi hiển thị. Dimension nhập bằng mm, cm hoặc m, và cả hai chiều trong một component phải cùng một đơn vị. Diện tích hiển thị bằng mm², cm² hoặc m², độc lập với đơn vị nhập.
*   **Phát hành có điều kiện.** Lệnh không phát hành được khi còn component thiếu đường dẫn hợp lệ, và lỗi hiện đúng tại field.
*   **Lệnh tới được máy xưởng.** Máy xưởng đang mở app nhận lệnh trong vài giây; máy offline thì lệnh nằm trong hàng đợi và được gửi bù khi nối lại, không mất.
*   **Ba mốc giao nhìn thấy được.** Văn phòng phân biệt được đã gửi, đã nhận, và đã xem, trong đó "đã xem" là khi nhân viên in mở chi tiết lệnh.
*   **Trạng thái chạy ngược về.** Nhân viên in đổi trạng thái lệnh, văn phòng thấy trạng thái mới và lịch sử thay đổi, kể cả sau khi server khởi động lại.
*   **Chạy được ở điều kiện thật.** Từ máy Windows 7 ở xưởng, qua internet, đăng nhập bằng tài khoản domain.

## Non-Goals

*   Không đọc metadata từ file, không có extracted dimension. Kích thước do người dùng nhập.
*   Không mở, không tải, không kiểm tra file in. Chỉ giữ đường dẫn tương đối.
*   Không có trạng thái riêng cho từng component.
*   Không sửa nội dung lệnh sau phát hành ở slice 1; việc này thuộc task P1.
*   Không làm dashboard, báo cáo, export ở slice 1.
*   Không làm archive, ArchiveCatalog, Archive Viewer.
*   Không làm chat, bình luận, thông báo ra ngoài app.
*   Không làm hàng đợi offline dài hạn; chỉ cần command idempotent và hàng đợi gửi bù của server.
*   Không giải bài đóng port ở mạng văn phòng trong slice 1; chỉ giữ địa chỉ server ở dạng cấu hình được.

## Open Questions

*   **Keepalive WebSocket qua reverse proxy của Synology:** đo thời gian idle trước khi proxy cắt để chốt chu kỳ ping. Đây là phép đo trong Lô 1, không phải quyết định thiết kế.
*   **Thời gian giữ bản sao lưu:** đang đặt 14 ngày. Cần owner chốt con số thật vì nó phụ thuộc dung lượng NAS còn 899 GB và yêu cầu tra cứu của kế toán.

## Critical User Journeys (CUJs)

### CUJ 1: Điều phối viên tạo và phát hành lệnh

*   **Given**: user thuộc `OU=Office Dept.` đăng nhập được, server chạy, chứng chỉ của hostname hợp lệ.
*   **When**: tạo lệnh, thêm hai file, nhập dimension và quantity khác nhau, bấm phát hành.
*   **Then**: m² hiện đúng công thức đã chốt; lệnh có `published_at` và revision 1; máy xưởng nhận lệnh trong vài giây.

### CUJ 2: Nhân viên in nhận và đổi trạng thái

*   **Given**: máy Windows 7 mở app, user thuộc `OU=Production Dept.` đăng nhập được.
*   **When**: mở chi tiết lệnh, in, bấm Done.
*   **Then**: văn phòng thấy trạng thái Done và event tương ứng; ba mốc giao của revision hiện tại có đủ; sau khi khởi động lại server, lịch sử vẫn còn.

### CUJ 3: Máy xưởng offline đúng lúc phát hành

*   **Given**: app xưởng đang đóng hoặc mất mạng.
*   **When**: điều phối viên phát hành lệnh; sau đó máy xưởng mở lại.
*   **Then**: lệnh không mất, được đẩy bù khi kết nối lại, và chỉ có một bản ghi ack cho mỗi mốc.

### CUJ 4: Đăng nhập từ phòng ban không có quyền

*   **Given**: user thuộc `OU=Design Dept.`, không có trong ánh xạ OU sang role.
*   **When**: đăng nhập.
*   **Then**: bị từ chối, không cấp token, lý do ghi log nhưng không tiết lộ thông tin tài khoản.

### CUJ 5: Mở lệnh cũ sau khi file đã bị dọn

*   **Given**: lệnh đã phát hành từ lâu, file trong `SanXuat` đã bị worker dọn.
*   **When**: mở lệnh.
*   **Then**: app vẫn hiện lệnh, component, dimension và m²; đường dẫn được ghi là đường dẫn lưu trữ; không có lỗi và không có kiểm tra file.

## Technical Plan (Architecture)

```text
[PrintWork Office]  Qt 5.15 Widgets          [PrintWork Workshop]  Qt 5.15 Widgets
        |  HTTPS (REST)  + WSS                      |  HTTPS + WSS
        +---------------------+   +-------------------+
                              v   v
              DSM reverse proxy (443, chứng chỉ wildcard)
                              |
                              v
              Container: printwork-server (Rust, axum)
                  |            |             |
              SQLite        KDC 88        LDAP 389 (GSSAPI)
              /data         (NAS)         (NAS)
```

### Xác thực và phân quyền

1.  Client gửi `POST /api/login` với username và password qua TLS.
2.  Server gửi AS-REQ tới KDC bằng mật khẩu người dùng, nhận TGT. Không lưu mật khẩu.
3.  Server dùng TGT để bind GSSAPI vào LDAP, tìm chính user đó theo `sAMAccountName`, lấy `distinguishedName`.
4.  Server lấy OU đầu tiên trong DN và ánh xạ sang role theo cấu hình. Không khớp OU nào thì từ chối, không có role mặc định.
5.  Server cấp session token ngẫu nhiên, lưu hash trong bảng `sessions` kèm role và hạn. Client dùng token cho REST và WebSocket.
6.  Mỗi command kiểm lại quyền theo role trong session và theo trạng thái hiện tại của lệnh.

Ánh xạ OU mặc định: `Administration Dept.` là `manager`, `Office Dept.` là `coordinator`, `Production Dept.` là `operator`; OU khác bị từ chối.

### Mô hình dữ liệu

SQLite, một file, WAL. Mọi thời điểm ghi bằng số nguyên milli-giây UTC.

*   `orders(id, code, customer, assignee_username, received_at, published_at, revision, status, completed_at, created_at)`
*   `components(id, order_id, machine, material, width_cmm, length_cmm, dimension_unit, quantity, post_print, file_rel_path, delivery_at)`
*   `status_events(id, order_id, revision, from_status, to_status, reason, reason_source, actor, actor_display_name, occurred_at, source, command_id UNIQUE)`
*   `order_events(id, order_id, revision, before_json, after_json, reason, actor, occurred_at, command_id UNIQUE)`
*   `delivery_events(id, order_id, revision, device_id, milestone, occurred_at, command_id UNIQUE)`
*   `devices(id, username, name, last_seen_at)`
*   `sessions(token_hash, username, role, expires_at)`
*   `schema_migrations(version, applied_at)`

Khóa ngoại từ `components`, `status_events`, `order_events`, `delivery_events` sang `orders(id)` có `ON DELETE CASCADE`. `width_cmm` và `length_cmm` là số nguyên đơn vị 0,01 mm: 560 mm lưu là `56000`. Không có cột m²; m² suy ra khi đọc.

### Command, chống trùng và xóa

*   Mọi thay đổi đi qua `POST /api/commands` với `command_id`, `type`, `expected_revision`, `expected_status`, `payload`.
*   `command_id` có unique index; ghi bằng `INSERT ... ON CONFLICT DO NOTHING`, đọc lại bản ghi cũ nếu trùng.
*   Một luồng ghi duy nhất trong tiến trình nhận command qua kênh nội bộ. SQLite mở với `busy_timeout` 5 giây và `journal_mode=WAL`.
*   Command không khớp `expected_revision` hoặc `expected_status` bị từ chối với mã 409 kèm trạng thái và revision hiện tại.
*   Chỉ lệnh ở Draft hoặc Đã hủy được xóa. Lệnh Published hoặc Done phải hủy trước; lệnh Done muốn xóa thì phải qua archive.
*   Xóa lệnh xóa cascade component và toàn bộ event của lệnh đó. Đây là ngoại lệ duy nhất của append-only.
*   Mỗi lần xóa ghi log ngoài database gồm actor, `order_id`, trạng thái lúc xóa, số component và tổng m².

### Giao lệnh

*   Mỗi lần phát hành hoặc sửa nội dung sau phát hành tăng `revision` và ghi một `order_events`.
*   Server đẩy lệnh tới từng `device` của nhân viên phụ trách qua WebSocket. Mốc `sent` ghi khi gói đã vào socket; `delivered` ghi khi nhận ack tự động; `seen` ghi khi nhận ack mở chi tiết.
*   Mỗi mốc là một dòng `delivery_events`. Trạng thái hiện tại là mốc mới nhất theo `occurred_at` và thứ tự tự tăng.
*   Chỉ ghi event khi mốc đổi. Ack lặp bị chặn bởi unique index trên `command_id`. Không ghi event cho ping hay heartbeat.
*   Hàng đợi không có bảng riêng: khi client nối, server tìm lệnh có `revision` lớn hơn revision lớn nhất đã gửi cho thiết bị đó và đẩy bù theo thứ tự tăng dần.
*   Ack mang `command_id`, `order_id`, `revision`, `milestone`. Ack có revision cũ hơn bị bỏ qua và ghi log.

### Kênh WebSocket

*   Client nối `wss://<host>/ws` với token trong header `Authorization`.
*   Server gửi `hello` kèm số thứ tự hiện tại; client gửi `resume` với số thứ tự cuối cùng đã xử lý.
*   Message: `order`, `ack`, `ping`, `pong`, `error`.
*   Ping mỗi 25 giây; quá 60 giây không có pong thì client coi như mất kết nối và nối lại với backoff.
*   Nối lại dùng cùng token còn hạn; token hết hạn thì về màn hình đăng nhập.

### Đơn vị và m² lý thuyết

*   Canonical là centi-mm: `width_cmm` và `length_cmm` là số nguyên 0,01 mm, `quantity` là số nguyên. Mỗi component lưu `dimension_unit` để mở lại hiện đúng đơn vị đã nhập.
*   Hai chiều trong một component bắt buộc cùng đơn vị; server từ chối nếu lệch.
*   Quy đổi khi nhập: mm nhân 100, cm nhân 1.000, m nhân 100.000. Số lẻ vượt 0,01 mm bị từ chối tại field, không tự làm tròn.
*   Gọi `S = Σ(width_cmm × length_cmm × quantity)` trên các component được chọn, tính bằng `i128`, đơn vị `10^-10 m²`. m² = `S / 10^10`, cm² = `S / 10^6`, mm² = `S / 10^4`.
*   Người dùng chọn đơn vị diện tích mm², cm² hoặc m², độc lập với đơn vị nhập. Số chữ số thập phân chọn từ 0 đến 6, mặc định 4. Làm tròn nửa lên đúng một lần trên tổng `S`.
*   Ví dụ 560 × 222 mm, quantity 3: `S = 3.7296e9`, m² `0.3730`, cm² `3729.6000`, mm² `372960.0000`.
*   Test vector vàng là một file JSON dùng chung cho Rust và C++, mỗi dòng gồm đơn vị nhập, giá trị nhập, đơn vị diện tích, số chữ số và kết quả mong đợi.

### Đường dẫn file

*   Client lưu gốc cấu hình riêng theo máy. Server không biết gốc, chỉ nhận đường dẫn tương đối.
*   Server kiểm lúc lưu: đúng ba đoạn `<nhóm>\<ngày>\<file>`, không chứa `..`, ngày khớp `^\d{1,2}\.\d{1,2}\.\d{4}$`, đuôi file thuộc allowlist.
*   Allowlist đọc từ file cấu hình lúc khởi động, mặc định `tif, tiff, png, jpg, jpeg`. Đổi danh sách cần restart container.
*   Server không kiểm tra file tồn tại, không mở file, không tải file.

### Cấu hình và triển khai

*   File TOML trong container: `listen`, `db_path`, `backup_dir`, `realm`, `kdc`, `base_dn`, `ou_role_map`, `allowed_extensions`, `session_ttl_minutes`, `ws_ping_seconds`, `log_level`.
*   Image hai tầng: build bằng `rust:slim`, runtime `debian:bookworm-slim` cộng `libkrb5`, `libsasl2`, `ca-certificates`.
*   Container Manager trên DS923+, volume `/data` và `/backup` trỏ vào hai shared folder riêng, cả hai bị loại khỏi ShareSync.
*   Reverse proxy DSM: `printwork.nas-adver-tt-hq.synology.me` → `http://127.0.0.1:8080`, bật WebSocket, dùng chứng chỉ wildcard hiện có.
*   Container restart policy `unless-stopped`; health check gọi `/healthz`.

### Sao lưu và quan sát

*   Job hằng ngày sao lưu bằng backup API của `rusqlite` sang `/backup/printwork-YYYYMMDD.db`, giữ 14 bản.
*   Quy trình phục hồi đã chạy thử: dừng container, thay file, khởi động, kiểm `schema_migrations` và đếm `status_events`.
*   Log có cấu trúc qua `tracing`, mỗi request có `request_id`, mỗi command có `command_id`.
*   `/healthz` trả trạng thái DB và số kết nối WebSocket. Đếm publish bị chặn, login lỗi, ack trùng, ack revision cũ, lỗi ghi SQLite.

## Alternatives Considered

### Alternative A: Giữ Zalo, giữ Synology Drive, thay bảng tính bằng một trang tính m²

*   **Pros**: không phải build gì, không phải vận hành gì, file đã có đường tới xưởng, offline tự nhiên.
*   **Cons**: tin nhắn không phải bản ghi; không biết lệnh nào xong; m² trong trang tính không gắn được với lệnh; không có publish gate và không có lịch sử.
*   **Reason for Rejection**: đây là phương án mạnh nhất và vẫn là đường lùi. Nó chỉ thua đúng bốn điểm mà slice 1 nhắm tới.

### Alternative B: Kênh chat rỗng chạy trước, gắn lệnh sau

*   **Pros**: nhỏ, chứng minh kết nối hai máy nhanh.
*   **Cons**: không giao được giá trị của task P0; buộc định nghĩa khái niệm chat ngoài domain.
*   **Reason for Rejection**: kênh truyền không phải thứ đang thiếu. Zalo đã gửi được.

### Alternative C: Văn phòng làm web app, chỉ xưởng dùng Qt

*   **Pros**: giao diện văn phòng nhanh hơn để làm và sửa.
*   **Cons**: domain đã chốt hai app desktop Qt 5.15; đổi thì phải đổi domain.
*   **Reason for Rejection**: rủi ro nằm ở phía client xưởng, không phải văn phòng.

### Alternative D: Workshop làm trang web thay vì app Qt

*   **Pros**: không phải cài gì trên máy xưởng, không lo TLS và Qt trên Windows 7.
*   **Cons**: Windows 7 có trình duyệt cũ; kiểm soát bộ nhớ kém hơn app native.
*   **Reason for Rejection**: máy xưởng chỉ có 6 GB RAM và còn phải chạy RIP.

### Alternative E: SSE thay WebSocket

*   **Pros**: một chiều là đủ cho phần đẩy; ít khái niệm hơn.
*   **Cons**: Qt 5.15 không có client SSE đóng gói sẵn; proxy dễ đệm; không có resume nếu thiếu Last-Event-ID.
*   **Reason for Rejection**: Qt có `QWebSocket` sẵn, còn SSE phải tự phân tích và tự lo nối lại.

### Alternative F: Chỉ heartbeat, bỏ ba mốc giao

*   **Pros**: không cần bảng giao, không cần protocol ack.
*   **Cons**: văn phòng không phân biệt được đã gửi với đã xem.
*   **Reason for Rejection**: owner chọn hướng phần mềm nhắn tin, cần biết lệnh đã tới máy và đã được mở.

### Alternative G: PostgreSQL thay SQLite

*   **Pros**: ràng buộc mạnh, nhiều writer, công cụ quen thuộc.
*   **Cons**: NAS chưa cài, thêm service trong container, tốn RAM trong 2,1 GB còn trống.
*   **Reason for Rejection**: vài người dùng, một writer, dữ liệu nhỏ; backup chỉ là một file.

### Alternative H: Server C++ với Drogon

*   **Pros**: một implementation m² dùng chung với client Qt; MIT krb5 và GSSAPI trưởng thành.
*   **Cons**: thời gian viết lâu nhất; image build nặng; khó bảo trì nếu không quen C++ hiện đại.
*   **Reason for Rejection**: owner chọn Rust để có an toàn bộ nhớ và binary gọn, chấp nhận hai implementation m² khóa bằng test vector.

### Alternative I: Server Python với FastAPI

*   **Pros**: viết nhanh nhất; `gssapi` và `python-ldap` trưởng thành.
*   **Cons**: hai implementation m²; dấu chân RAM lớn hơn trên NAS còn 2,1 GB; phụ thuộc native build.
*   **Reason for Rejection**: RAM là ràng buộc thật, và lợi thế tốc độ viết không bù được việc nuôi hai implementation.

### Alternative J: Server Go

*   **Pros**: binary tĩnh, dấu chân nhỏ, deploy đơn giản.
*   **Cons**: hai implementation m²; đường bind GSSAPI vào LDAP ít người dùng hơn.
*   **Reason for Rejection**: rủi ro nằm đúng chỗ khó nhất là Kerberos cộng GSSAPI.

### Alternative K: Mỗi revision một dòng trạng thái giao

*   **Pros**: ít bảng nhất, truy vấn trạng thái hiện tại nhanh.
*   **Cons**: không thấy được lần thử gửi nào hỏng; "đã gửi" chỉ là một cột.
*   **Reason for Rejection**: owner chọn event log để giữ lịch sử từng mốc.

### Alternative L: Hàng đợi có máy trạng thái

*   **Pros**: mô hình rõ nhất cho retry và lỗi gửi.
*   **Cons**: nhiều bảng nhất; phải giữ máy trạng thái nhất quán.
*   **Reason for Rejection**: event log đã đủ để suy ra trạng thái và gửi bù.

### Alternative M: Role lấy từ nhóm Active Directory

*   **Pros**: chuẩn quen thuộc; directory đã có nhóm như `Machine Operators`.
*   **Cons**: nhóm hiện có là theo phòng ban, không theo vai trò PrintWork.
*   **Reason for Rejection**: OU đã mã hóa đúng phòng ban mà owner dùng để phân quyền.

### Alternative N: Bỏ test vector vàng, tin vào một implementation

*   **Pros**: bớt việc test.
*   **Cons**: hai implementation m² sẽ lệch nhau âm thầm.
*   **Reason for Rejection**: lệch số m² không phát hiện được bằng mắt.

--------------------------------------------------------------------------------

## Non-Functional Requirements

*   **Máy xưởng yếu.** Máy ở xưởng có 6 GB RAM và còn phải gánh phần mềm RIP. PrintWork Workshop phải nhẹ: không nhúng Chromium hay bất kỳ nhân trình duyệt nào, không nạp sẵn toàn bộ lệnh và component. Ngân sách đề xuất để đo, không phải cam kết: dưới 150 MB RAM khi đang mở danh sách lệnh.
*   **Server gánh phần nặng.** Tính m², kiểm đường dẫn, lọc và sắp xếp dữ liệu nằm ở server. Client chỉ hiển thị và gửi command.
*   **Không nhân trình duyệt ở bất kỳ đâu.** Cả hai app dùng Qt Widgets; không Qt WebEngine, không CEF, không Electron.
*   **Bảo mật.** Token lưu dạng hash; không lưu mật khẩu; endpoint đăng nhập công khai phải có giới hạn số lần thử và log.

--------------------------------------------------------------------------------

### Additional Resources

*   `docs/domain.md` — domain đã chốt, gồm ba trạng thái cấp lệnh, OU, đơn vị và cơ chế xóa.
*   `.dev/egm/concepts_brief.md` — brief P0 và sáu báo cáo Goldfish.
*   `docs/STATE.md` — trạng thái phiên và các phép đo đã làm.
*   Tài liệu Synology Directory Server về xác thực Kerberos và NTLM.
*   Tài liệu Qt 5.15 về `QWebSocket` và nền tảng Windows 7.

### Future Improvements

*   **Sửa nội dung sau phát hành:** hiện ngoài slice 1, thuộc task P1.
*   **Dashboard và export:** dùng cùng một quy tắc làm tròn đã chốt.
*   **Archive và Archive Viewer:** đã có rule đánh dấu `archived_batch_id`.
*   **Đóng port ở mạng văn phòng:** cần đường thay thế tương thích Windows 7.
*   **Chọn đơn vị ở mọi màn hình:** slice 1 mới có ở màn hình lệnh.

--------------------------------------------------------------------------------

## Detailed Implementation Plan

### Target Files to Create/Modify

#### 1. `Cargo.toml` (Create)

*   **Type / Scope**: Rust workspace manifest.
*   **Proposed Changes**: Khai báo hai thành viên `server` và `m2-core`. Không đặt `package.json` ở gốc nên không vi phạm test layout hiện có.

#### 2. `rust-toolchain.toml` (Create)

*   **Type / Scope**: Build configuration.
*   **Proposed Changes**: Ghim phiên bản Rust để máy dev và image build ra cùng kết quả.

#### 3. `apps/CMakeLists.txt` (Create)

*   **Type / Scope**: Build configuration cho hai app Qt.
*   **Proposed Changes**: Gọi hai thư mục con `office` và `workshop`, đặt chuẩn C++17 và Qt 5.15.

#### 4. `.gitignore` (Modify)

*   **Type / Scope**: Repository configuration.
*   **Proposed Changes**: Thêm `target/`, `build/`, `.cache/` của Rust và CMake.

#### 5. `m2-core/Cargo.toml` (Create)

*   **Type / Scope**: Rust library.
*   **Proposed Changes**: Khai báo crate tính m² từ centi-mm, không phụ thuộc axum.

#### 6. `m2-core/src/lib.rs` (Create)

*   **Type / Scope**: Rust library.
*   **Proposed Changes**: Hàm quy đổi đơn vị, hàm tính `S`, hàm làm tròn nửa lên theo số chữ số.

#### 7. `contracts/m2_vectors.json` (Create)

*   **Type / Scope**: Test fixture dùng chung.
*   **Proposed Changes**: Mỗi dòng gồm đơn vị nhập, giá trị nhập, đơn vị diện tích, số chữ số và kết quả mong đợi.

#### 8. `m2-core/tests/vectors.rs` (Create)

*   **Type / Scope**: Rust test.
*   **Proposed Changes**: Đọc file JSON và so khớp toàn bộ vector.

#### 9. `apps/office/src/m2.h`, `apps/office/src/m2.cpp` (Create)

*   **Type / Scope**: C++ Qt module.
*   **Proposed Changes**: Cài đặt C++ của cùng công thức, đọc cùng file vector.

#### 10. `apps/office/tests/test_m2.cpp` (Create)

*   **Type / Scope**: QtTest.
*   **Proposed Changes**: So khớp toàn bộ vector; lệch một dòng là chặn merge.

#### 11. `server/Cargo.toml` (Create)

*   **Type / Scope**: Rust service manifest.
*   **Proposed Changes**: Khai báo axum, tokio, rusqlite bundled, ldap3 gssapi, libgssapi, serde, tracing, toml.

#### 12. `server/src/main.rs` (Create)

*   **Type / Scope**: Rust entrypoint.
*   **Proposed Changes**: Nạp cấu hình, mở DB, chạy migration, dựng router, khởi động writer task và WebSocket.

#### 13. `server/src/config.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Đọc TOML và kiểm tra khóa bắt buộc khi khởi động.

#### 14. `server/src/error.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Kiểu lỗi chung và ánh xạ sang mã HTTP, gồm 409 cho xung đột trạng thái.

#### 15. `server/src/db/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Mở SQLite WAL, đặt `busy_timeout`, chạy migration, kiểm schema khi khởi động.

#### 16. `server/src/db/writer.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Một luồng ghi duy nhất nhận command qua kênh, trả kết quả; mọi ghi đi qua đây.

#### 17. `server/src/db/migrations/0001_init.sql` (Create)

*   **Type / Scope**: SQL migration.
*   **Proposed Changes**: Tạo toàn bộ bảng, unique index trên `command_id`, khóa ngoại cascade, index cho truy vấn revision.

#### 18. `server/src/auth/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Luồng đăng nhập: nhận username, password, gọi Kerberos, đọc OU, cấp token.

#### 19. `server/src/auth/kerberos.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: AS-REQ bằng mật khẩu qua `libgssapi`, nhận TGT, không lưu mật khẩu.

#### 20. `server/src/auth/ldap.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Bind GSSAPI bằng TGT, tìm `distinguishedName` theo `sAMAccountName`.

#### 21. `server/src/auth/roles.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Ánh xạ OU đầu tiên sang role, từ chối khi không khớp, không có role mặc định.

#### 22. `server/src/routes/login.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: `POST /api/login`, trả token và role, ghi log thất bại không lộ chi tiết.

#### 23. `server/src/routes/orders.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: Tạo, đọc, phát hành, xóa lệnh; phát hành tăng revision và tạo bản giao.

#### 24. `server/src/routes/components.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: Thêm, sửa component trước khi phát hành; kiểm đường dẫn và đơn vị.

#### 25. `server/src/routes/commands.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: Nhận command, kiểm `command_id` và `expected_revision`, đẩy vào writer.

#### 26. `server/src/delivery/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Ghi `delivery_events`, suy ra trạng thái hiện tại, bỏ qua ack revision cũ.

#### 27. `server/src/delivery/queue.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Tính danh sách lệnh cần đẩy bù bằng cách so revision hiện tại với revision đã gửi.

#### 28. `server/src/ws/mod.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Nâng cấp WebSocket, xác thực token, gửi `hello`, xử lý `resume`, `ack`, ping pong.

#### 29. `server/src/paths.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Kiểm đường dẫn tương đối: ba đoạn, không `..`, ngày `D.M.YYYY`, đuôi trong allowlist.

#### 30. `server/src/observability.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: `tracing`, `request_id`, đếm publish bị chặn, login lỗi, ack trùng.

#### 31. `server/src/health.rs` (Create)

*   **Type / Scope**: Rust HTTP route.
*   **Proposed Changes**: `GET /healthz` trả trạng thái DB và số kết nối WebSocket.

#### 32. `server/src/backup.rs` (Create)

*   **Type / Scope**: Rust module.
*   **Proposed Changes**: Sao lưu bằng backup API của `rusqlite` sang `backup_dir`, giữ 14 bản, đặt tên theo ngày.

#### 33. `server/tests/auth_ou.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Bảng OU sang role, từ chối khi không khớp, tách khỏi KDC thật bằng stub.

#### 34. `server/tests/commands_idempotency.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Retry cùng `command_id` không sinh event thứ hai; sai `expected_revision` trả 409.

#### 35. `server/tests/delivery_events.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Thứ tự mốc, ack trùng, ack revision cũ bị bỏ qua, gửi bù sau offline.

#### 36. `server/tests/path_validation.rs` (Create)

*   **Type / Scope**: Rust integration test.
*   **Proposed Changes**: Chặn `..`, sai số đoạn, ngày sai định dạng, đuôi ngoài allowlist.

#### 37. `apps/office/CMakeLists.txt` (Create)

*   **Type / Scope**: Qt build.
*   **Proposed Changes**: Qt 5.15 Widgets, Network; liên kết `contracts/m2_vectors.json` vào test.

#### 38. `apps/office/src/main.cpp` (Create)

*   **Type / Scope**: Qt application.
*   **Proposed Changes**: Khởi động app, đọc settings, mở màn hình đăng nhập.

#### 39. `apps/office/src/MainWindow.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Một trang liên tục cho tạo và phát hành lệnh.

#### 40. `apps/office/src/OrderEditor.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Nhập khách hàng, người phụ trách, ngày nhận; quản lý danh sách component.

#### 41. `apps/office/src/ComponentTable.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Bảng component, chọn đơn vị nhập, hiện m², highlight lỗi tại field.

#### 42. `apps/office/src/ApiClient.h`, `.cpp` (Create)

*   **Type / Scope**: Qt network.
*   **Proposed Changes**: Gọi REST, gắn token, ánh xạ 409 thành thông báo trạng thái đã đổi.

#### 43. `apps/office/src/Settings.h`, `.cpp` (Create)

*   **Type / Scope**: Qt settings.
*   **Proposed Changes**: Base URL, gốc đường dẫn file, đơn vị diện tích mặc định, số chữ số.

#### 44. `apps/workshop/CMakeLists.txt` (Create)

*   **Type / Scope**: Qt build.
*   **Proposed Changes**: Qt 5.15 Widgets, Network, WebSockets; build tối ưu cho Windows 7.

#### 45. `apps/workshop/src/main.cpp` (Create)

*   **Type / Scope**: Qt application.
*   **Proposed Changes**: Khởi động app, kiểm base URL đã cấu hình chưa, mở đăng nhập.

#### 46. `apps/workshop/src/OrderList.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Danh sách lệnh chưa Done, sắp theo hạn giao, nạp theo trang để giữ RAM thấp.

#### 47. `apps/workshop/src/OrderDetail.h`, `.cpp` (Create)

*   **Type / Scope**: Qt widget.
*   **Proposed Changes**: Chi tiết lệnh, danh sách component, nút mở đường dẫn lưu trữ, nút đổi trạng thái.

#### 48. `apps/workshop/src/ApiClient.h`, `.cpp` (Create)

*   **Type / Scope**: Qt network.
*   **Proposed Changes**: Gọi REST, gửi command kèm `command_id` và trạng thái mong đợi.

#### 49. `apps/workshop/src/WsClient.h`, `.cpp` (Create)

*   **Type / Scope**: Qt WebSocket.
*   **Proposed Changes**: `QWebSocket`, ping pong, backoff, xử lý `resume`, ack tự động và ack khi mở chi tiết.

#### 50. `apps/workshop/src/Settings.h`, `.cpp` (Create)

*   **Type / Scope**: Qt settings.
*   **Proposed Changes**: Base URL và gốc đường dẫn file theo máy.

#### 51. `container/Dockerfile` (Create)

*   **Type / Scope**: Container build.
*   **Proposed Changes**: Hai tầng: build bằng `rust:slim`, chạy bằng `debian:bookworm-slim` cộng `libkrb5`, `libsasl2`, `ca-certificates`.

#### 52. `container/printwork.toml.example` (Create)

*   **Type / Scope**: Configuration example.
*   **Proposed Changes**: Mẫu cấu hình đầy đủ, kèm chú thích cho từng khóa.

#### 53. `docs/operations/printwork-server.md` (Create)

*   **Type / Scope**: Runbook.
*   **Proposed Changes**: Cài Container Manager, rule reverse proxy, chứng chỉ, backup, phục hồi, xoay token.

#### 54. `scripts/tooling/verify.ps1` (Modify)

*   **Type / Scope**: Gate script.
*   **Proposed Changes**: Thêm `cargo fmt --check`, `cargo clippy`, `cargo test`, build CMake và QtTest. Đây là đổi hợp đồng gate, phải ghi rõ trong commit.

#### 55. `docs/designs/SITEMAP.md` (Modify)

*   **Type / Scope**: Documentation index.
*   **Proposed Changes**: Cập nhật trạng thái design sau khi owner duyệt.

#### 56. `docs/STATE.md` (Modify)

*   **Type / Scope**: Documentation.
*   **Proposed Changes**: Ghi bước chuyển sang code và các phép đo còn thiếu.

### Verification Plan

*   **Compilation/Build**: `cargo build --workspace` và `cmake --build build`; build lại trong Dockerfile.
*   **Unit Tests**: `cargo test --workspace` và `ctest` cho hai app Qt.
*   **Static Analysis & Linting**: `cargo clippy -- -D warnings`; Qt build với `-Wall -Wextra`.
*   **Test Coverage Requirement**: mọi nhánh xử lý lỗi của command, ack và đường dẫn phải có test; không đặt con số phần trăm khi chưa có hạ tầng đo.
*   **E2E/Integration**: test dựng SQLite tạm, chạy trọn luồng tạo lệnh, phát hành, đẩy, ack, đổi trạng thái, đọc lại; cộng phép đo tay trên hai máy thật.
*   **Restart proof**: chạy luồng, dừng container, khởi động lại, đọc lịch sử và revision, phải khớp.
*   **Backup and restore**: chạy backup, xóa DB tạm, phục hồi, đếm bản ghi trước và sau phải bằng nhau.

## Chú giải thuật ngữ

*   **bản giao**: một lần snapshot lệnh đã phát hành được đẩy tới máy của nhân viên in.
*   **command ID**: mã của một lệnh gửi lên server, dùng để retry không sinh bản ghi trùng.
*   **component**: một file output trong lệnh, gắn machine, material và dimension.
*   **m² lý thuyết**: diện tích từ dimension chuẩn hóa nhân số lượng, không phải m² tiêu thụ thực tế.
*   **publish gate**: điều kiện chặn phát hành khi còn component chưa gắn đường dẫn.
*   **revision**: số nguyên tăng mỗi lần phát hành hoặc sửa nội dung sau phát hành.

--------------------------------------------------------------------------------

<!-- Provenance: Indicates initial structural drafting via EGM. -->

*Drafted with EGM*
