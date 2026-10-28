# Lệnh sản xuất và m² lý thuyết

- **Tác giả:** DSH (agent)
- **Trạng thái:** Draft
- **Ngày:** 2026-10-28

---

## Overview

PrintWork ghi lệnh in thành một bản ghi dùng chung giữa văn phòng và xưởng, kèm m² lý thuyết tính từ kích thước và số lượng. Bản ghi này thay cho chuỗi Zalo cộng trí nhớ của người nhận, vốn không để lại dấu vết nào.

Phạm vi slice 1 là một đường chạy thật giữa hai máy: văn phòng tạo lệnh có nhiều component với kích thước và số lượng thật, thấy m² ngay khi nhập, phát hành khi mọi component đã gắn đường dẫn file. Lệnh tới máy xưởng qua internet, nhân viên in mở chi tiết lệnh, đổi trạng thái lệnh, và văn phòng thấy trạng thái mới cùng lịch sử còn nguyên sau khi khởi động lại server.

Người dùng đầu tiên là điều phối viên tạo và phát hành lệnh, nhân viên in cập nhật trạng thái ở xưởng, quản lý sản xuất đọc lại và sửa khi cần.

## The Problem

Hôm nay chưa có phần mềm nào quản lý lệnh in. Điều phối viên nhắn Zalo hoặc gọi điện xuống xưởng; xưởng vào Synology Drive hoặc trang web của Synology để lấy file trên NAS. Kết quả là:

- Không có bản ghi lệnh. Muốn biết tháng trước in những gì phải dựng lại từ tin nhắn và trí nhớ.
- Không ai cộng m². Con số diện tích in chỉ tồn tại nếu có người ngồi tính tay, và không gắn được với lệnh nào.
- Không ai biết lệnh nào xong. Trạng thái nằm trong đầu nhân viên in.
- File nằm rải trong `SanXuat` theo nhóm và ngày, có worker dọn định kỳ hai tuần một lần, nên đường dẫn cũ sẽ chết.

Điểm quan trọng: Zalo đã gửi được nội dung lệnh xuống xưởng. Cái thiếu không phải kênh truyền mà là bản ghi. Vì thế một sản phẩm chỉ làm kênh truyền tốt hơn không giải quyết vấn đề nào ở trên.

## Goals

Mỗi mục dưới đây là điều kiện đạt, không phải mong muốn.

1. **Bản ghi lệnh có địa chỉ.** Mỗi lệnh có mã, khách hàng, nhân viên phụ trách, ngày nhận, và 1..N component. Mở lại sau nhiều tháng vẫn đọc được.
2. **m² đúng, không mơ hồ, đổi được đơn vị.** Một công thức duy nhất, tính trên số nguyên, không dùng số thực, làm tròn đúng một lần khi hiển thị. Dimension nhập bằng mm, cm hoặc m, và cả hai chiều trong một component phải cùng một đơn vị. Diện tích hiển thị bằng mm², cm² hoặc m², độc lập với đơn vị nhập. Cùng dữ liệu vào cho cùng kết quả ở mọi đơn vị và ở export.
3. **Phát hành có điều kiện.** Lệnh không phát hành được khi còn component thiếu đường dẫn hợp lệ, và lỗi hiện đúng tại field.
4. **Lệnh tới được máy xưởng.** Máy xưởng đang mở app nhận lệnh trong vài giây; máy offline thì lệnh nằm trong hàng đợi và được gửi bù khi nối lại, không mất.
5. **Ba mốc giao nhìn thấy được.** Văn phòng phân biệt được đã gửi, đã nhận, và đã xem, trong đó "đã xem" là khi nhân viên in mở chi tiết lệnh.
6. **Trạng thái chạy ngược về.** Nhân viên in đổi trạng thái lệnh, văn phòng thấy trạng thái mới và lịch sử thay đổi, kể cả sau khi server khởi động lại.
7. **Chạy được ở điều kiện thật.** Từ máy Windows 7 ở xưởng, qua internet, đăng nhập bằng tài khoản domain.

## Non-Goals

- Không đọc metadata từ file, không có extracted dimension. Kích thước do người dùng nhập.
- Không mở, không tải, không kiểm tra file in. Chỉ giữ đường dẫn tương đối.
- Không có trạng thái riêng cho từng component.
- Không sửa nội dung lệnh sau phát hành ở slice 1; việc này thuộc task P1.
- Không làm dashboard, báo cáo, export ở slice 1.
- Không làm archive, ArchiveCatalog, Archive Viewer.
- Không làm chat, bình luận, thông báo ra ngoài app.
- Không làm hàng đợi offline dài hạn; chỉ cần command idempotent và hàng đợi gửi bù của server.
- Không giải bài đóng port ở mạng văn phòng trong slice 1; chỉ giữ địa chỉ server ở dạng cấu hình được.

## Open Questions

1. **Keepalive WebSocket qua reverse proxy của Synology:** đo thời gian idle trước khi proxy cắt để chốt chu kỳ ping. Đây là phép đo trong Lô 1, không phải quyết định thiết kế.
2. **Thời gian giữ bản sao lưu:** đang đặt 14 ngày. Cần owner chốt con số thật vì nó phụ thuộc dung lượng NAS còn 899 GB và yêu cầu tra cứu của kế toán.

## Critical User Journeys (CUJs)

### CUJ 1: Điều phối viên tạo và phát hành lệnh

- **Given**: user thuộc `OU=Office Dept.` đăng nhập được, server chạy, chứng chỉ của hostname hợp lệ.
- **When**: tạo lệnh, thêm hai file, nhập dimension và quantity khác nhau, bấm phát hành.
- **Then**: m² hiện đúng công thức đã chốt; lệnh có `published_at` và revision 1; máy xưởng nhận lệnh trong vài giây.

### CUJ 2: Nhân viên in nhận và đổi trạng thái

- **Given**: máy Windows 7 mở app, user thuộc `OU=Production Dept.` đăng nhập được.
- **When**: mở chi tiết lệnh, in, bấm Done.
- **Then**: văn phòng thấy trạng thái Done và event tương ứng; ba mốc giao của revision hiện tại có đủ; sau khi khởi động lại server, lịch sử vẫn còn.

### CUJ 3: Máy xưởng offline đúng lúc phát hành

- **Given**: app xưởng đang đóng hoặc mất mạng.
- **When**: điều phối viên phát hành lệnh; sau đó máy xưởng mở lại.
- **Then**: lệnh không mất, được đẩy bù khi kết nối lại, và chỉ có một bản ghi ack cho mỗi mốc.

### CUJ 4: Đăng nhập từ phòng ban không có quyền

- **Given**: user thuộc `OU=Design Dept.`, không có trong ánh xạ OU sang role.
- **When**: đăng nhập.
- **Then**: bị từ chối, không cấp token, và lý do từ chối được ghi log nhưng không tiết lộ thông tin tài khoản.

### CUJ 5: Mở lệnh cũ sau khi file đã bị dọn

- **Given**: lệnh đã phát hành từ lâu, file trong `SanXuat` đã bị worker dọn.
- **When**: mở lệnh.
- **Then**: app vẫn hiện lệnh, component, dimension và m²; đường dẫn được ghi là đường dẫn lưu trữ; không có lỗi và không có kiểm tra file.

## Technical Plan (Architecture)

### Thành phần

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

- Server: Rust, axum trên tokio, WebSocket qua axum, `rusqlite` với SQLite bundled, `ldap3` với feature gssapi, `libgssapi` cho Kerberos, `serde`, `tracing`.
- Client: Qt 5.15 Widgets, `QNetworkAccessManager` cho REST, `QWebSocket` cho kênh đẩy, OpenSSL đi kèm Qt.
- Không thành phần nào nhúng nhân trình duyệt.

### Xác thực và phân quyền

1. Client gửi `POST /api/login` với username và password qua TLS.
2. Server gửi AS-REQ tới KDC bằng mật khẩu người dùng, nhận TGT. Không lưu mật khẩu.
3. Server dùng TGT để bind GSSAPI vào LDAP, tìm chính user đó theo `sAMAccountName`, lấy `distinguishedName`.
4. Server lấy OU đầu tiên trong DN và ánh xạ sang role theo cấu hình. Không khớp OU nào thì từ chối, không có role mặc định.
5. Server cấp session token ngẫu nhiên, lưu hash trong bảng `sessions` kèm role và hạn. Client dùng token cho REST và WebSocket.
6. Mỗi command kiểm lại quyền theo role trong session và theo trạng thái hiện tại của lệnh.

Ánh xạ OU mặc định:

| OU đầu tiên trong DN | Role |
| --- | --- |
| `OU=Administration Dept.` | `manager` |
| `OU=Office Dept.` | `coordinator` |
| `OU=Production Dept.` | `operator` |
| khác | từ chối |

### Mô hình dữ liệu

SQLite, một file, WAL. Mọi thời điểm ghi bằng số nguyên milli-giây UTC.

- `orders(id, code, customer, assignee_username, received_at, published_at, revision, status, completed_at, created_at)`
- `components(id, order_id, machine, material, width_cmm, length_cmm, dimension_unit, quantity, post_print, file_rel_path, delivery_at)`
- `status_events(id, order_id, revision, from_status, to_status, reason, reason_source, actor, actor_display_name, occurred_at, source, command_id UNIQUE)`
- `order_events(id, order_id, revision, before_json, after_json, reason, actor, occurred_at, command_id UNIQUE)`
- `delivery_events(id, order_id, revision, device_id, milestone, occurred_at, command_id UNIQUE)`
- `devices(id, username, name, last_seen_at)`
- `sessions(token_hash, username, role, expires_at)`
- `schema_migrations(version, applied_at)`

- Khóa ngoại từ `components`, `status_events`, `order_events`, `delivery_events` sang `orders(id)` có `ON DELETE CASCADE`.

`width_cmm` và `length_cmm` là số nguyên đơn vị 0,01 mm: 560 mm lưu là `56000`. `quantity` là số nguyên. Không có cột m²; m² suy ra khi đọc.

Bảng event không có lệnh UPDATE hay DELETE trong code. Archive đánh dấu `archived_batch_id` trên `orders`, không xóa dòng.

### Command và chống trùng

- Mọi thay đổi đi qua `POST /api/commands` với `command_id`, `type`, `expected_revision`, `expected_status`, `payload`.
- `command_id` có unique index. Ghi bằng `INSERT ... ON CONFLICT DO NOTHING`, đọc lại bản ghi cũ nếu trùng, nên retry không sinh event thứ hai.
- Một luồng ghi duy nhất trong tiến trình nhận command qua kênh nội bộ. SQLite mở với `busy_timeout` 5 giây và `journal_mode=WAL`.
- Command không khớp `expected_revision` hoặc `expected_status` bị từ chối với mã 409 kèm trạng thái và revision hiện tại để client quyết định.

### Xóa lệnh

- Chỉ lệnh ở trạng thái Draft hoặc Đã hủy được xóa. Lệnh Published hoặc Done phải hủy trước; lệnh Done muốn xóa thì phải đưa vào archive trước.
- Xóa là một command có `command_id`, kiểm `expected_status` như mọi command khác.
- Xóa lệnh xóa cascade component và toàn bộ event của lệnh đó. Đây là ngoại lệ duy nhất của append-only: event không bị sửa và không bị xóa riêng lẻ, nhưng bị xóa khi lệnh chứa nó bị xóa.
- Mỗi lần xóa ghi một dòng log có cấu trúc gồm actor, `order_id`, trạng thái tại lúc xóa, số component và tổng m². Log này nằm ngoài database nên không bị xóa theo.
- Giao diện hỏi lại trước khi xóa và hiện rõ rằng thao tác này không hoàn tác được.

### Giao lệnh

- Mỗi lần phát hành hoặc sửa nội dung sau phát hành tăng `revision` và ghi một `order_events`.
- Server đẩy lệnh tới từng `device` của nhân viên phụ trách qua WebSocket. Mốc `sent` ghi khi gói đã được ghi vào socket; `delivered` ghi khi nhận ack tự động; `seen` ghi khi nhận ack mở chi tiết.
- Mỗi mốc là một dòng `delivery_events`. Trạng thái hiện tại của một cặp lệnh, revision, thiết bị là mốc mới nhất theo `occurred_at` và thứ tự tự tăng.
- Chỉ ghi event khi mốc đổi. Ack lặp lại bị chặn bởi unique index trên `command_id`. Không ghi event cho ping hay heartbeat.
- Hàng đợi không có bảng riêng: khi client nối, server tìm các lệnh có `revision` lớn hơn revision lớn nhất đã gửi cho thiết bị đó và đẩy bù theo thứ tự tăng dần.
- Ack mang `command_id`, `order_id`, `revision`, `milestone`. Ack có revision nhỏ hơn revision hiện tại bị bỏ qua và ghi log.

### Kênh WebSocket

- Client nối `wss://<host>/ws` với token trong header `Authorization`.
- Server gửi `hello` kèm số thứ tự hiện tại; client gửi `resume` với số thứ tự cuối cùng đã xử lý.
- Message: `order`, `ack`, `ping`, `pong`, `error`.
- Ping mỗi 25 giây. Nếu quá 60 giây không có pong, client coi như mất kết nối và nối lại với backoff.
- Nối lại dùng cùng token còn hạn; token hết hạn thì về màn hình đăng nhập.

### Đơn vị và m² lý thuyết

**Lưu trữ.** Canonical là centi-mm: `width_cmm` và `length_cmm` là số nguyên đơn vị 0,01 mm, `quantity` là số nguyên. Mỗi component lưu `dimension_unit` là đơn vị người dùng đã nhập, để mở lại hiện đúng đơn vị đó. Hai chiều trong một component bắt buộc cùng đơn vị; server từ chối nếu lệch.

**Quy đổi khi nhập.** mm nhân 100, cm nhân 1.000, m nhân 100.000 để ra centi-mm. Cho phép số lẻ tới 0,01 mm; giá trị lẻ hơn bị từ chối tại field chứ không tự làm tròn.

**Tính toán.** Gọi `S = Σ(width_cmm × length_cmm × quantity)` trên các component được chọn, tính bằng `i128`. `S` có đơn vị `10^-10 m²`.

- m² = `S / 10^10`
- cm² = `S / 10^6`
- mm² = `S / 10^4`

**Hiển thị.** Người dùng chọn đơn vị diện tích mm², cm² hoặc m², độc lập với đơn vị nhập. Số chữ số thập phân chọn được từ 0 đến 6, mặc định 4. Làm tròn nửa lên đúng một lần, tại bước hiển thị hoặc export, trên tổng `S` chứ không trên từng component.

**Ví dụ.** 560 × 222 mm, quantity 3 → `S = 56000 × 22200 × 3 = 3.7296e9`.

- m²: 0,37296 → hiển thị `0.3730`
- cm²: 3.729,6 → hiển thị `3729.6000`
- mm²: 372.960 → hiển thị `372960.0000`

**Ví dụ nhỏ.** 85 × 54 mm, quantity 1 → `S = 4.59e7` → m² 0,00459 → hiển thị `0.0046`.

**Test vector vàng.** Một file JSON dùng chung cho Rust và C++, mỗi dòng gồm đơn vị nhập, giá trị nhập, đơn vị diện tích, số chữ số, và kết quả mong đợi. Cả hai phía đọc cùng file; test fail ở một phía là chặn merge.

### Đường dẫn file

- Client lưu gốc cấu hình riêng theo máy. Server không biết gốc, chỉ nhận đường dẫn tương đối.
- Server kiểm lúc lưu: đúng ba đoạn dạng `<nhóm>\<ngày>\<file>`, không chứa `..`, ngày khớp `^\d{1,2}\.\d{1,2}\.\d{4}$`, đuôi file thuộc allowlist.
- Allowlist đọc từ file cấu hình lúc khởi động, mặc định `tif, tiff, png, jpg, jpeg`. Đổi danh sách cần restart container.
- Server không kiểm tra file tồn tại, không mở file, không tải file.

### Cấu hình

File TOML trong container:

- `listen`, `db_path`, `backup_dir`
- `realm`, `kdc`, `base_dn`, `ou_role_map`
- `allowed_extensions`
- `session_ttl_minutes`, `ws_ping_seconds`
- `log_level`

### Triển khai

- Image nhiều tầng: build bằng `rust:slim`, runtime `debian:bookworm-slim` cộng `libkrb5`, `libsasl2`, `ca-certificates`.
- Container Manager trên DS923+, volume `/data` trỏ vào shared folder riêng, volume `/backup` trỏ folder khác. Cả hai bị loại khỏi ShareSync.
- Reverse proxy DSM: `printwork.nas-adver-tt-hq.synology.me` → `http://127.0.0.1:8080`, bật WebSocket, dùng chứng chỉ wildcard hiện có.
- Container restart policy `unless-stopped`; health check gọi `/healthz`.

### Sao lưu và phục hồi

- Job hằng ngày gọi `VACUUM INTO` hoặc backup API của `rusqlite` sang `/backup/printwork-YYYYMMDD.db`, giữ 14 bản.
- Có quy trình phục hồi đã chạy thử: dừng container, thay file, khởi động, kiểm `schema_migrations` và đếm `status_events`.
- Không copy file đang mở bằng công cụ đồng bộ.

### Quan sát

- Log có cấu trúc qua `tracing`, mỗi request có `request_id`, mỗi command có `command_id`.
- `/healthz` trả trạng thái DB và số kết nối WebSocket.
- Đếm và ghi log các sự kiện: publish bị chặn, login thất bại, ack trùng, ack revision cũ, lỗi ghi SQLite.

## Alternatives Considered

### Alternative A: Giữ Zalo, giữ Synology Drive, thay bảng tính bằng một trang tính m²

- **Pros**: không phải build gì, không phải vận hành gì, file đã có đường tới xưởng, offline tự nhiên.
- **Cons**: tin nhắn không phải bản ghi; không biết lệnh nào xong; m² trong trang tính không gắn được với lệnh; không có publish gate và không có lịch sử.
- **Reason for Rejection**: đây là phương án mạnh nhất và vẫn là đường lùi. Nó chỉ thua đúng bốn điểm mà slice 1 nhắm tới, nên nếu design này không chứng minh được bốn điểm đó thì nên chọn nó.

### Alternative B: Kênh chat rỗng chạy trước, gắn lệnh sau

- **Pros**: nhỏ, chứng minh được kết nối hai máy nhanh.
- **Cons**: không giao được giá trị của task P0; buộc định nghĩa khái niệm chat ngoài domain.
- **Reason for Rejection**: kênh truyền không phải thứ đang thiếu. Zalo đã gửi được.

### Alternative C: Văn phòng làm web app, chỉ xưởng dùng Qt

- **Pros**: giao diện văn phòng nhanh hơn để làm và sửa.
- **Cons**: domain đã chốt hai app desktop Qt 5.15; đổi thì phải đổi domain.
- **Reason for Rejection**: đổi một quyết định đã chốt để tiết kiệm thời gian viết, trong khi rủi ro nằm ở phía client xưởng chứ không phải văn phòng.

### Alternative D: Workshop làm trang web thay vì app Qt

- **Pros**: không phải cài đặt gì trên máy xưởng, không phải lo TLS và Qt trên Windows 7.
- **Cons**: Windows 7 có trình duyệt cũ; hiệu năng và khả năng kiểm soát bộ nhớ kém hơn app native.
- **Reason for Rejection**: máy xưởng chỉ có 6 GB RAM và còn phải chạy RIP. Đổi một rủi ro sang một rủi ro lớn hơn.

### Alternative E: SSE thay WebSocket

- **Pros**: một chiều là đủ cho phần đẩy; ít khái niệm hơn WebSocket.
- **Cons**: Qt 5.15 không có client SSE đóng gói sẵn; reverse proxy dễ đệm; không có resume nếu thiếu Last-Event-ID.
- **Reason for Rejection**: Qt có `QWebSocket` sẵn, còn SSE phải tự phân tích cú pháp và tự lo nối lại.

### Alternative F: Chỉ heartbeat, bỏ ba mốc giao

- **Pros**: không cần bảng giao, không cần protocol ack; chỉ một cột thời điểm poll gần nhất.
- **Cons**: văn phòng không phân biệt được đã gửi với đã xem; đúng câu hỏi owner cần trả lời lại không trả lời được.
- **Reason for Rejection**: owner chọn hướng phần mềm nhắn tin, cần biết lệnh đã tới máy và đã được mở.

### Alternative G: PostgreSQL thay SQLite

- **Pros**: ràng buộc mạnh, nhiều writer, công cụ quen thuộc, đúng domain cũ.
- **Cons**: NAS chưa cài, phải thêm service trong container, tốn RAM trong 2,1 GB còn trống, thêm một thứ phải sao lưu và nâng cấp.
- **Reason for Rejection**: vài người dùng, một writer, dữ liệu nhỏ. SQLite đủ và backup chỉ là một file.

### Alternative H: Server C++ với Drogon

- **Pros**: một implementation m² dùng chung với client Qt; MIT krb5 và GSSAPI trưởng thành; một toolchain.
- **Cons**: thời gian viết lâu nhất; image build nặng; khó bảo trì nếu không quen C++ hiện đại.
- **Reason for Rejection**: owner chọn Rust để có an toàn bộ nhớ và binary gọn, chấp nhận hai implementation m² khóa bằng test vector.

### Alternative I: Server Python với FastAPI

- **Pros**: viết nhanh nhất; `gssapi` và `python-ldap` trưởng thành.
- **Cons**: hai implementation m²; dấu chân RAM lớn hơn trên NAS chỉ còn 2,1 GB; phụ thuộc native build.
- **Reason for Rejection**: RAM là ràng buộc thật trên NAS, và lợi thế tốc độ viết không bù được việc phải nuôi hai implementation.

### Alternative J: Server Go

- **Pros**: binary tĩnh, dấu chân nhỏ, deploy đơn giản.
- **Cons**: hai implementation m²; đường bind GSSAPI vào LDAP ít người dùng hơn C++ và Python.
- **Reason for Rejection**: rủi ro nằm đúng chỗ khó nhất là Kerberos cộng GSSAPI, và Rust được chọn cho cùng mục tiêu với mức rủi ro tương đương nhưng có kiểm tra bộ nhớ.

### Alternative K: Mỗi revision một dòng trạng thái giao

- **Pros**: ít bảng nhất, truy vấn trạng thái hiện tại nhanh.
- **Cons**: không thấy được lần thử gửi nào hỏng; "đã gửi" chỉ là một cột.
- **Reason for Rejection**: owner chọn event log để giữ lịch sử từng mốc.

### Alternative L: Hàng đợi có máy trạng thái

- **Pros**: mô hình rõ nhất cho retry và lỗi gửi.
- **Cons**: nhiều bảng nhất; phải giữ máy trạng thái nhất quán; nặng hơn nhu cầu vài lệnh mỗi ngày.
- **Reason for Rejection**: event log đã đủ để suy ra trạng thái và gửi bù.

### Alternative M: Role lấy từ nhóm Active Directory

- **Pros**: chuẩn quen thuộc; directory đã có nhóm như `Machine Operators`.
- **Cons**: nhóm hiện có là theo phòng ban, không theo vai trò PrintWork; dùng nhóm sẽ phải tạo thêm nhóm song song với OU.
- **Reason for Rejection**: OU đã mã hóa đúng phòng ban mà owner dùng để phân quyền, nên đọc OU là đọc đúng một nguồn sự thật.

### Alternative N: Bỏ test vector vàng, tin vào một implementation

- **Pros**: bớt việc test.
- **Cons**: hai implementation m² sẽ lệch nhau âm thầm; m² là con số cốt lõi của sản phẩm.
- **Reason for Rejection**: lệch số m² không phát hiện được bằng mắt và làm hỏng niềm tin vào báo cáo.

## Non-Functional Requirements

- **Máy xưởng yếu.** Máy ở xưởng có 6 GB RAM và còn phải gánh phần mềm RIP file in. PrintWork Workshop phải nhẹ: không nhúng Chromium hay bất kỳ nhân trình duyệt nào, không nạp sẵn toàn bộ lệnh và component, và có ngân sách bộ nhớ phải đo trong Lô 1. Ngân sách đề xuất để đo, không phải cam kết: dưới 150 MB RAM khi đang mở danh sách lệnh.
- **Server gánh phần nặng.** Tính m², kiểm đường dẫn, lọc và sắp xếp dữ liệu nằm ở server. Client chỉ hiển thị và gửi command.
- **Không nhân trình duyệt ở bất kỳ đâu.** Cả hai app dùng Qt Widgets; không Qt WebEngine, không CEF, không Electron.

---

## Detailed Implementation Plan

Không có file production nào được tạo trong phiên này. Kế hoạch dưới đây là danh sách việc cho phiên code.

### Target Files to Create/Modify

#### Gốc repo và build

| File | Việc | Nội dung và lý do |
| --- | --- | --- |
| `Cargo.toml` | Create | Workspace gồm `server` và `m2-core`. Không đặt `package.json` ở gốc nên không vi phạm test layout hiện có |
| `rust-toolchain.toml` | Create | Ghim phiên bản Rust, để máy dev và image build ra cùng kết quả |
| `apps/CMakeLists.txt` | Create | Build chung hai app Qt, gọi hai thư mục con |
| `.gitignore` | Modify | Thêm `target/`, `build/`, `.cache/` của Rust và CMake |

#### Shared m² và hợp đồng số

| File | Việc | Nội dung và lý do |
| --- | --- | --- |
| `m2-core/Cargo.toml` | Create | Thư viện Rust tính m² từ số nguyên centi-mm, không phụ thuộc axum |
| `m2-core/src/lib.rs` | Create | Hàm quy đổi đơn vị, hàm tính `S`, hàm làm tròn nửa lên theo số chữ số |
| `contracts/m2_vectors.json` | Create | Test vector vàng dùng chung cho Rust và C++, có cả ba đơn vị nhập và ba đơn vị diện tích |
| `m2-core/tests/vectors.rs` | Create | Đọc file JSON và so khớp toàn bộ vector |
| `apps/office/src/m2.h`, `apps/office/src/m2.cpp` | Create | Cài đặt C++ của cùng công thức, đọc cùng file vector |
| `apps/office/tests/test_m2.cpp` | Create | QtTest đọc `contracts/m2_vectors.json`; fail là chặn merge |

#### Server Rust

| File | Việc | Nội dung và lý do |
| --- | --- | --- |
| `server/Cargo.toml` | Create | Khai báo axum, tokio, rusqlite bundled, ldap3 gssapi, libgssapi, serde, tracing, toml |
| `server/src/main.rs` | Create | Nạp cấu hình, mở DB, chạy migration, dựng router, khởi động writer task và WebSocket |
| `server/src/config.rs` | Create | Đọc TOML: listen, db_path, backup_dir, realm, kdc, base_dn, ou_role_map, allowed_extensions, ttl |
| `server/src/error.rs` | Create | Kiểu lỗi chung và ánh xạ sang mã HTTP, gồm 409 cho xung đột trạng thái |
| `server/src/db/mod.rs` | Create | Mở SQLite WAL, `busy_timeout`, chạy migration, kiểm tra schema khi khởi động |
| `server/src/db/writer.rs` | Create | Một luồng ghi duy nhất nhận command qua kênh, trả kết quả; mọi ghi đi qua đây |
| `server/src/db/migrations/0001_init.sql` | Create | Tạo toàn bộ bảng ở Technical Plan, unique index trên `command_id`, index cho truy vấn revision |
| `server/src/auth/mod.rs` | Create | Luồng đăng nhập: nhận username, password, gọi Kerberos, đọc OU, cấp token |
| `server/src/auth/kerberos.rs` | Create | AS-REQ bằng mật khẩu qua `libgssapi`, nhận TGT, không lưu mật khẩu |
| `server/src/auth/ldap.rs` | Create | Bind GSSAPI bằng TGT, tìm `distinguishedName` theo `sAMAccountName` |
| `server/src/auth/roles.rs` | Create | Ánh xạ OU đầu tiên sang role, từ chối khi không khớp, không có role mặc định |
| `server/src/routes/login.rs` | Create | `POST /api/login`, trả token và role, ghi log thất bại không lộ chi tiết |
| `server/src/routes/orders.rs` | Create | Tạo, đọc, phát hành lệnh; phát hành tăng revision và tạo bản giao |
| `server/src/routes/components.rs` | Create | Thêm, sửa, xóa component trước khi phát hành; kiểm đường dẫn và đơn vị |
| `server/src/routes/commands.rs` | Create | Nhận command, kiểm `command_id`, kiểm `expected_revision`, đẩy vào writer |
| `server/src/delivery/mod.rs` | Create | Ghi `delivery_events`, suy ra trạng thái hiện tại, bỏ qua ack revision cũ |
| `server/src/delivery/queue.rs` | Create | Tính danh sách lệnh cần đẩy bù bằng cách so revision hiện tại với revision đã gửi |
| `server/src/ws/mod.rs` | Create | Nâng cấp WebSocket, xác thực token, gửi `hello`, xử lý `resume`, `ack`, ping pong |
| `server/src/paths.rs` | Create | Kiểm đường dẫn tương đối: ba đoạn, không `..`, ngày `D.M.YYYY`, đuôi trong allowlist |
| `server/src/observability.rs` | Create | `tracing`, `request_id`, đếm sự kiện publish bị chặn, login lỗi, ack trùng |
| `server/src/health.rs` | Create | `GET /healthz` trả trạng thái DB và số kết nối WebSocket |
| `server/src/backup.rs` | Create | Sao lưu bằng backup API của `rusqlite` sang `backup_dir`, giữ 14 bản, đặt tên theo ngày |
| `server/tests/auth_ou.rs` | Create | Bảng OU sang role, từ chối khi không khớp, tách khỏi KDC thật bằng stub |
| `server/tests/commands_idempotency.rs` | Create | Retry cùng `command_id` không sinh event thứ hai; sai `expected_revision` trả 409 |
| `server/tests/delivery_events.rs` | Create | Thứ tự mốc, ack trùng, ack revision cũ bị bỏ qua, gửi bù sau offline |
| `server/tests/path_validation.rs` | Create | Chặn `..`, sai số đoạn, ngày sai định dạng, đuôi ngoài allowlist |

#### App Qt Office

| File | Việc | Nội dung và lý do |
| --- | --- | --- |
| `apps/office/CMakeLists.txt` | Create | Qt 5.15 Widgets, Network, WebSockets; liên kết `contracts/m2_vectors.json` vào test |
| `apps/office/src/main.cpp` | Create | Khởi động app, đọc settings, mở màn hình đăng nhập |
| `apps/office/src/MainWindow.h`, `.cpp` | Create | Một trang liên tục cho tạo và phát hành lệnh |
| `apps/office/src/OrderEditor.h`, `.cpp` | Create | Nhập khách hàng, người phụ trách, ngày nhận; quản lý danh sách component |
| `apps/office/src/ComponentTable.h`, `.cpp` | Create | Bảng component, chọn đơn vị nhập, hiện m², highlight lỗi tại field |
| `apps/office/src/ApiClient.h`, `.cpp` | Create | Gọi REST, gắn token, ánh xạ 409 thành thông báo trạng thái đã đổi |
| `apps/office/src/Settings.h`, `.cpp` | Create | Base URL, gốc đường dẫn file, đơn vị diện tích mặc định, số chữ số |
| `apps/office/src/m2.h`, `.cpp` | Create | Bản C++ của công thức, dùng chung vector với Rust |

#### App Qt Workshop

| File | Việc | Nội dung và lý do |
| --- | --- | --- |
| `apps/workshop/CMakeLists.txt` | Create | Qt 5.15 Widgets, Network, WebSockets; build tối ưu cho Windows 7 |
| `apps/workshop/src/main.cpp` | Create | Khởi động app, kiểm base URL đã cấu hình chưa, mở đăng nhập |
| `apps/workshop/src/OrderList.h`, `.cpp` | Create | Danh sách lệnh chưa Done, sắp theo hạn giao, nạp theo trang để giữ RAM thấp |
| `apps/workshop/src/OrderDetail.h`, `.cpp` | Create | Chi tiết lệnh, danh sách component, nút mở đường dẫn lưu trữ, nút đổi trạng thái |
| `apps/workshop/src/ApiClient.h`, `.cpp` | Create | Gọi REST, gửi command kèm `command_id` và trạng thái mong đợi |
| `apps/workshop/src/WsClient.h`, `.cpp` | Create | `QWebSocket`, ping pong, backoff, xử lý `resume`, ack tự động và ack khi mở chi tiết |
| `apps/workshop/src/Settings.h`, `.cpp` | Create | Base URL và gốc đường dẫn file theo máy |

#### Container, vận hành, gate

| File | Việc | Nội dung và lý do |
| --- | --- | --- |
| `container/Dockerfile` | Create | Hai tầng: build bằng `rust:slim`, chạy bằng `debian:bookworm-slim` cộng `libkrb5`, `libsasl2`, `ca-certificates` |
| `container/printwork.toml.example` | Create | Mẫu cấu hình đầy đủ, kèm chú thích cho từng khóa |
| `docs/operations/printwork-server.md` | Create | Runbook: cài Container Manager, rule reverse proxy, chứng chỉ, backup, phục hồi, xoay token |
| `scripts/tooling/verify.ps1` | Modify | Thêm `cargo fmt --check`, `cargo clippy`, `cargo test`, build CMake và chạy QtTest. Đây là đổi hợp đồng gate, phải ghi rõ trong commit |
| `docs/designs/SITEMAP.md` | Modify | Thêm dòng cho design này sau khi owner duyệt |
| `docs/STATE.md` | Modify | Ghi bước chuyển sang code và các phép đo còn thiếu |

### Verification Plan

- **Build**: `cargo build --workspace` và `cmake --build build` ở máy dev; build lại trong Dockerfile.
- **Unit test**: `cargo test --workspace` cho server và `m2-core`; `ctest` cho hai app Qt.
- **Test vector vàng**: chạy cả hai phía trên cùng `contracts/m2_vectors.json`. Lệch một dòng là chặn merge.
- **Tích hợp**: test dựng SQLite tạm, chạy trọn luồng tạo lệnh, phát hành, đẩy, ack, đổi trạng thái, đọc lại.
- **Idempotency**: gửi lại cùng `command_id` mười lần, đếm event phải bằng một.
- **Đường dẫn**: bộ test chặn `..`, sai số đoạn, ngày sai, đuôi ngoài allowlist.
- **Restart proof**: chạy luồng, dừng container, khởi động lại, đọc lịch sử và revision, phải khớp.
- **Backup và phục hồi**: chạy backup, xóa DB tạm, phục hồi, đếm bản ghi trước và sau phải bằng nhau.
- **Đo trên máy thật**: TLS từ Windows 7, độ trễ đẩy, thời gian idle WebSocket qua proxy, RAM client xưởng khi mở danh sách lệnh.
- **Static analysis**: `cargo clippy -- -D warnings`; Qt build với `-Wall -Wextra`.
- **Gate**: `pwsh -File scripts/tooling/verify.ps1` phải exit 0. Hợp đồng gate đổi so với bản chỉ có PowerShell, và thay đổi đó phải được ghi trong commit đầu tiên có code.

*Drafted with EGM*

