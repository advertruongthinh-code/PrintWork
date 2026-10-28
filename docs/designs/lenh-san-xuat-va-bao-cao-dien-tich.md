# Lệnh sản xuất và báo cáo diện tích in

* **Author:** DSH agent, owner quyết định nghiệp vụ.
* **Status:** Draft, chưa duyệt.
* **Date:** 2026-10-29.

---

## Overview

PrintWork ghi mỗi lệnh in thành một bản ghi dùng chung giữa văn phòng và xưởng. Mỗi lệnh có đúng một file xuất in; diện tích in do người dùng gõ, số lượng bản in là một trường riêng. Cuối tháng, quản lý hoặc điều phối viên chốt báo cáo; các lệnh đã Done chuyển sang Đã báo cáo, và báo cáo đã xuất không đổi nữa.

## The Problem

Hôm nay chưa có phần mềm quản lý lệnh in. Điều phối viên nhắn Zalo hoặc gọi điện xuống xưởng; xưởng vào Synology Drive lấy file trên NAS.

*   Không có bản ghi lệnh. Muốn biết tháng trước in những gì phải dựng lại từ tin nhắn.
*   Không ai tổng hợp diện tích in theo nhân viên để tính lương.
*   Không ai biết lệnh nào xong. Trạng thái nằm trong đầu nhân viên in.
*   File nằm trong `SanXuat`, có worker dọn hai tuần một lần, nên đường dẫn cũ sẽ chết.

Zalo gửi được nội dung xuống xưởng. Cái thiếu là bản ghi có cấu trúc và con số tổng hợp đáng tin.

## Goals

*   **Bản ghi lệnh có địa chỉ.** Mỗi lệnh có mã, khách hàng, nhân viên phụ trách, ngày nhận, một file, diện tích, số lượng, và lịch sử trạng thái. Mở lại sau nhiều tháng vẫn đọc được.
*   **Phát hành có điều kiện.** Không phát hành khi thiếu đường dẫn, diện tích hoặc số lượng.
*   **Lệnh tới máy xưởng.** Máy đang mở app nhận lệnh dưới 5 giây; máy offline nhận bù khi nối lại.
*   **Ba mốc giao nhìn thấy được:** đã gửi, đã nhận, đã xem.
*   **Trạng thái chạy ngược về.** Nhân viên in đổi trạng thái; văn phòng thấy trạng thái và lịch sử.
*   **Báo cáo tháng đáng tin.** Quản lý hoặc điều phối viên chốt báo cáo; con số đã chốt không đổi; sửa muộn được ghi nhận là lệch.
*   **Chạy được ở điều kiện thật.** Từ máy Windows 7 ở xưởng, qua internet, đăng nhập bằng tài khoản domain.

## Non-Goals

*   Không đọc metadata hay dung lượng file in.
*   Không kiểm tra đường dẫn có tồn tại; không mở, không tải file.
*   Không có component; một lệnh một file.
*   Không có công thức m², đơn vị mm/cm/m, tách kích thước từ tên file.
*   Không tính hư hao, không mô hình tốc độ máy in.
*   Không mở lại lệnh Đã hủy.
*   Không có dashboard hay biểu đồ.
*   Không tính lương; chỉ xuất số liệu.

## Open Questions

*   **Sửa trong 15 ngày:** được sửa trường nào, ai được sửa, và báo cáo đánh dấu lệch bằng cách nào.
*   **Lưu trữ:** có màn hình xem lưu trữ riêng không, xóa hẳn có cần lý do.
*   **Cập nhật client:** ai đặt `min_version`, gói cập nhật có chữ ký hoặc hash không.
*   **Backup:** script DSM chạy sau marker, hay bỏ phần đặt giờ trong app.
*   **Múi giờ:** biên tháng theo giờ Việt Nam, lưu UTC.

## Critical User Journeys (CUJs)

### CUJ 1: Điều phối viên tạo và phát hành lệnh

*   **Given**: đăng nhập bằng tài khoản `Office Dept.`, server chạy.
*   **When**: tạo lệnh với khách hàng, nhân viên phụ trách, ngày nhận, đường dẫn file, diện tích và số lượng, rồi phát hành.
*   **Then**: lệnh có mã, trạng thái Chưa hoàn thành, được đẩy tới máy của nhân viên phụ trách; thiếu trường bắt buộc thì chặn tại field.

### CUJ 2: Nhân viên in nhận và đổi trạng thái

*   **Given**: máy xưởng đang mở app, đã đăng nhập.
*   **When**: lệnh mới tới; nhân viên mở chi tiết rồi bấm Hoàn thành hoặc Hủy kèm lý do.
*   **Then**: văn phòng thấy trạng thái mới trong 5 giây; lịch sử ghi người đổi, thời điểm, lý do.

### CUJ 3: Chốt báo cáo tháng

*   **Given**: tháng đã có lệnh Done.
*   **When**: quản lý hoặc điều phối viên chọn tháng và bấm chốt.
*   **Then**: các lệnh Done của tháng chuyển sang Đã báo cáo; báo cáo lưu ảnh chụp theo nhân viên; export CSV và XLSX khớp ảnh chụp.

### CUJ 4: Sửa lệnh sau khi đã báo cáo

*   **Given**: lệnh đã Đã báo cáo trong vòng 15 ngày.
*   **When**: người có quyền sửa diện tích, số lượng hoặc người phụ trách, kèm lý do.
*   **Then**: báo cáo đã chốt không đổi; báo cáo đánh dấu lệnh lệch, ghi lý do và người sửa; quá 15 ngày thì không sửa được.

### CUJ 5: Lưu trữ lệnh

*   **Given**: lệnh Đã hủy hoặc lệnh Done của tháng hiện tại.
*   **When**: người dùng bấm lưu trữ.
*   **Then**: lệnh rời danh sách đang làm và khỏi thống kê; dữ liệu còn nguyên; chỉ quản lý xóa hẳn được.

---

## Technical Plan (Architecture)

```text
[PrintWork Client]  Qt 5.15 Widgets, một bộ cài
        |  HTTPS (REST)  + WSS
        v
DSM reverse proxy (443, chứng chỉ wildcard)
        |
        v
Container: printwork-server (Rust, axum)
    |            |             |
SQLite        KDC 88        LDAP 389 (GSSAPI)
/data         (NAS)         (NAS)
```

### Client

*   Một bộ cài duy nhất `PrintWork Client` bằng Qt 5.15 Widgets; cùng REST và WebSocket, cùng màn hình đăng nhập.
*   Sau đăng nhập, server trả role; client chọn shell theo role, không cho chọn tay. `manager` và `coordinator` vào shell văn phòng, `operator` vào shell xưởng.
*   **Shell văn phòng:** tạo và phát hành lệnh, xem lịch sử, chốt báo cáo, export, Settings cho quản lý.
*   **Shell xưởng:** danh sách lệnh, chi tiết, mở đường dẫn, đổi trạng thái, lưu trữ.
*   **Chạy ẩn:** đóng cửa sổ thì thu xuống khay, giữ WebSocket; menu khay có mở cửa sổ, trạng thái, kiểm tra cập nhật, thoát.
*   **Thông báo:** bật tắt theo máy; bật thì balloon khi lệnh mới hoặc đổi trạng thái.
*   **Cập nhật:** kiểm tra khi khởi động và theo nút; gọi `GET /api/version`; thấp hơn `min_version` thì chặn đăng nhập.
*   **Một phiên bản chạy:** single-instance, mở lần hai thì đưa cửa sổ cũ lên.
*   Quyền do server quyết theo OU; giao diện chỉ ẩn nút.

### Prerequisites (đã đo ngày 29/10/2026)

*   Container Manager 24.0.2, Docker 24.0.2, `hello-world` chạy được; RAM khả dụng 1 933 MiB; container chạy với `--memory=256m`.
*   Bind GSSAPI bằng keytab đọc đúng DN của `In01`, SASL SSF 256; keytab đã xóa, `printwork-svc` đã tắt.
*   WebSocket qua reverse proxy: echo 457 ms, idle timeout 60 giây, ping 25 giây giữ kết nối qua 100 giây.
*   `Setup/PrintWork` có `data`, `backup`, `config`; `Setup` chưa bật Team Folder.
*   Chưa đo: AS-REQ bằng mật khẩu người dùng từ Rust; TLS từ máy Windows 7.

### Xác thực và phân quyền

1.  Client gửi `POST /api/login` với username và password qua TLS.
2.  Server gửi AS-REQ tới KDC bằng mật khẩu người dùng để xác thực, giữ TGT trong bộ nhớ.
3.  Server bind LDAP bằng GSSAPI với `printwork-svc` và keytab, tìm user theo `sAMAccountName`, lấy DN.
4.  Server lấy OU đầu tiên trong DN, ánh xạ role; OU lạ bị từ chối.
5.  Server cấp token ngẫu nhiên, lưu hash trong `sessions` kèm role, `role_checked_at`, hạn.
6.  Mỗi command tra lại OU nếu cache quá 60 giây; directory là nguồn sự thật, LDAP lỗi thì trả 503.

Ánh xạ OU: `Administration Dept.` là `manager`, `Office Dept.` là `coordinator`, `Production Dept.` là `operator`.

Keytab lưu `/config/printwork.keytab`, quyền 600, mount read-only, xoay 6 tháng.

### Mô hình dữ liệu

SQLite, WAL, mọi thời điểm lưu số nguyên milli-giây UTC.

*   `orders(id, code, customer, assignee_username, assignee_display_name, received_at, published_at, status, area_m2, quantity, file_rel_path, path_created_at, reported_at, report_period, archived_at, archived_by, created_at)`
*   `status_events(id, order_id, from_status, to_status, expected_status, reason, reason_source, actor, occurred_at, command_id UNIQUE)`
*   `order_events(id, order_id, before_json, after_json, reason, actor, occurred_at, command_id UNIQUE)`
*   `delivery_events(id, order_id, device_id, delivery_seq, milestone, occurred_at, last_sent_at, command_id)`
*   `devices(id, username, name, last_seen_at, last_acked_seq)`
*   `sessions(token_hash, username, role, role_checked_at, expires_at)`
*   `reason_catalog(id, kind, code, label, sort_order, active)` với `kind` là `status` hoặc `archive`
*   `report_periods(id, period, finalized_at, finalized_by, row_count, total_m2, payload_json)`
*   `settings(key, value, updated_at, updated_by)`
*   `schema_migrations(version, applied_at)`

`delivery_events` duy nhất theo `(order_id, device_id, milestone)`, không unique trên `command_id` vì một lần phát hành ghi nhiều dòng `sent` cho nhiều máy.

Khóa ngoại sang `orders(id)` có `ON DELETE CASCADE`; mỗi kết nối mở với `PRAGMA foreign_keys = ON`.

`area_m2` là số thập phân 4 chữ số, lớn hơn 0 và không quá 100 000. `quantity` là số nguyên dương.

### Trạng thái

| Từ | Sang | Ai được làm | Reason |
| --- | --- | --- | --- |
| `not_started` | `done` | cả ba role | Không bắt buộc |
| `done` | `not_started` | cả ba role | Bắt buộc, trừ manager |
| `not_started` | `cancelled` | cả ba role | Bắt buộc, trừ manager |
| `done` | `cancelled` | cả ba role | Bắt buộc, trừ manager |
| `done` | `reported` | coordinator, manager, khi chốt báo cáo | Hệ thống ghi |
| `reported` | không đổi | không ai | Khóa sau 15 ngày |

*   `cancelled` là trạng thái cuối; chỉ lưu trữ được.
*   `reported` không quay lại `done`; trong 15 ngày đầu chỉ sửa được diện tích, số lượng, người phụ trách, kèm lý do, và ghi vào `order_events`.
*   Manager không nhập reason; hệ thống ghi `Quản lý sản xuất - <display_name>`.

### Lưu trữ và xóa

*   Người dùng bấm **Lưu trữ** thay cho xóa; lệnh rời danh sách đang làm và khỏi thống kê, dữ liệu còn nguyên.
*   Chặn lưu trữ lệnh `done` của tháng đã qua; chỉ lưu trữ được lệnh `cancelled` hoặc lệnh của tháng hiện tại.
*   Chỉ manager xóa hẳn khỏi lưu trữ, phải nhập lý do; xóa hẳn cascade event và ghi `audit.log`.

### Lý do

*   Hai danh mục: `status` cho đổi trạng thái, `archive` cho lưu trữ và xóa hẳn.
*   Có seed mặc định nhà máy; manager thêm, sửa, ẩn, đổi thứ tự, khôi phục mặc định.
*   Một widget dùng chung: combo, mục "Khác" ở cuối, chọn thì hiện ô nhập tay.
*   Event lưu cả `code` và nhãn tại thời điểm dùng, để sửa danh mục sau không làm đổi lịch sử.

### Command

*   Mọi thay đổi nghiệp vụ đi qua `POST /api/commands` với `command_id`, `type`, `expected_status`, `payload`.
*   Type: `create_order`, `update_order`, `publish_order`, `change_status`, `archive_order`, `delete_archived`, `update_settings`.
*   Phát hành, đổi trạng thái, lưu trữ, chốt báo cáo đều idempotent theo `command_id`; retry trả kết quả cũ.
*   Ngoại lệ hạ tầng ghi ngoài command: login và tra OU ghi `sessions`, export ghi `audit.log`, migration ghi schema.
*   Một luồng ghi duy nhất; SQLite mở với `busy_timeout` 5 giây, `journal_mode=WAL`, `foreign_keys=ON`.
*   Sai `expected_status` trả 409 kèm trạng thái hiện tại.

### Giao lệnh

*   Server cấp `delivery_seq` tăng dần cho từng thiết bị, ghi `sent` khi gói vào socket, `delivered` khi có ack tự động, `seen` khi ack mở chi tiết.
*   Đẩy lại không tạo dòng mới: `sent` ghi lần đầu, lần sau chỉ cập nhật `last_sent_at`.
*   Client gửi `resume` kèm `last_acked_seq`; server đẩy bù.

### Kênh WebSocket

*   `wss://<host>/ws` với token trong header; server gửi `hello`, client gửi `resume`.
*   Ping 25 giây; quá một chu kỳ không phản hồi thì nối lại với backoff.
*   Fallback long-poll `GET /api/orders?updated_after=<seq>` mỗi 5 giây nếu proxy không nâng cấp được.

### Diện tích và số lượng

*   Diện tích do người dùng gõ cho lệnh, đơn vị m², bốn chữ số thập phân; không suy từ file, không tách từ tên file.
*   Số lượng là số nguyên dương, giữ để tham khảo và in lại.
*   Server kiểm kiểu, khoảng hợp lệ và lưu; client chỉ hiển thị.
*   Báo cáo dùng đúng con số đã lưu tại thời điểm chốt.

### Đường dẫn file

*   Lưu đường dẫn tương đối từ gốc `SanXuat`; client ghép gốc cấu hình theo máy.
*   Server từ chối đường dẫn tuyệt đối, chứa `..`, quá ba đoạn, hoặc đuôi ngoài allowlist.
*   Không kiểm tra tồn tại; giao diện hiện tuổi đường dẫn.

### Cấu hình và triển khai

*   TOML: `listen`, `db_path`, `backup_dir`, `realm`, `kdc`, `base_dn`, `ou_role_map`, `allowed_extensions`, `session_ttl_minutes`, `ws_ping_seconds`, `log_level`.
*   Container chạy `--memory=512m`, health check mỗi phút, restart `unless-stopped`, chỉ bind `127.0.0.1:8080`.
*   Reverse proxy `printwork.nas-adver-tt-hq.synology.me` → `127.0.0.1:8080`, bật WebSocket, chứng chỉ wildcard hết hạn 14/01/2027.
*   Log container 10 MB nhân 3 bản; `audit.log` 90 ngày; probe ngoài từ máy văn phòng mỗi 5 phút.

### Sao lưu

*   Job trong server chạy theo giờ manager đặt trong Settings, ghi `/backup/printwork-YYYYMMDD.db`, giữ 14 bản.
*   Dump xong ghi marker `/backup/last_dump.ok`.
*   Hyper Backup trên NAS sao lưu `/backup` lên Google Drive sau khi thấy marker; thiếu marker thì cảnh báo.
*   Bản ngoài gồm database dump, `printwork.toml`, `audit.log`; không gồm file in, image hay keytab.
*   Phục hồi phải tạo lại keytab và đăng nhập thử.

### Báo cáo tháng

*   Chốt báo cáo: quản lý hoặc điều phối viên chọn tháng, bấm chốt; server ghi `report_periods` với ảnh chụp JSON và chuyển các lệnh Done của tháng sang `reported`.
*   Nguồn: lệnh `reported` có `report_period` bằng tháng đó.
*   Nhóm theo `assignee_username`; tên lấy từ `assignee_display_name`.
*   Cột: nhân viên, số lệnh, tổng diện tích, tổng số lượng.
*   Export CSV UTF-8 có BOM và XLSX; tên file `printwork-report-YYYY-MM.csv` và `.xlsx`.
*   Sửa trong 15 ngày: báo cáo đã chốt không đổi; lệnh lệch được đánh dấu kèm lý do, người sửa, thời điểm.

---

## Alternatives Considered

### Alternative A: Giữ Zalo, thay bảng tính bằng một trang tính

*   **Pros**: không code, chạy ngay.
*   **Cons**: không có trạng thái, không có mốc giao, không tổng hợp được theo nhân viên.
*   **Reason for Rejection**: owner cần bản ghi và báo cáo tự động.

### Alternative B: Nhiều component trong một lệnh

*   **Pros**: gộp nhiều file vào một lệnh.
*   **Cons**: bảng phụ, công thức m², hai implementation, test vector.
*   **Reason for Rejection**: owner chốt mỗi lệnh một file và diện tích nhập tay.

### Alternative C: Tính hư hao theo thời gian và tốc độ máy in

*   **Pros**: phản ánh hao hụt khi hủy muộn.
*   **Cons**: là phỏng đoán, cần warm-up, tốc độ máy, hệ số chưa kiểm chứng.
*   **Reason for Rejection**: owner bỏ, chỉ thống kê lệnh Done.

### Alternative D: Cho Đã hủy quay lại Chưa hoàn thành

*   **Pros**: sửa được hủy nhầm.
*   **Cons**: làm số liệu tháng đổi sau khi đã trả.
*   **Reason for Rejection**: owner chọn trạng thái cuối; bù bằng lưu trữ.

### Alternative E: Báo cáo đọc trạng thái sống

*   **Pros**: đơn giản.
*   **Cons**: số lương đổi sau khi đã trả.
*   **Reason for Rejection**: cần mốc chốt.

### Alternative F: Hai bộ cài client

*   **Pros**: máy xưởng không mang code văn phòng.
*   **Cons**: hai đường cập nhật, dễ lệch phiên bản.
*   **Reason for Rejection**: owner muốn một bộ cài.

---

## Non-Functional Requirements

*   **Máy xưởng yếu.** 6 GB RAM, còn chạy RIP. Không nhúng Chromium; Qt Widgets; nạp theo trang; dưới 150 MB RAM khi mở danh sách.
*   **An toàn dữ liệu lương.** Báo cáo đã chốt không đổi; sửa muộn ghi nhận lệch; lưu trữ không xóa dữ liệu.
*   **Bảo mật.** Token lưu hash; không lưu mật khẩu; giới hạn đăng nhập sai.
*   **Rollout.** Thay image và restart; migration khi khởi động; backup trước khi nâng.

### Risks and Success Metrics

*   **Kerberos phía client.** Chưa đo AS-REQ từ Rust. Đạt: đăng nhập bằng `In01` trên server thật.
*   **TLS từ Windows 7.** Đạt: WSS từ đúng máy xưởng.
*   **Đường dẫn chết sau 14 ngày.** Đạt: giao diện hiện đường dẫn cũ, không lỗi.
*   **SQLite một writer.** Đạt: 50 command đồng thời không mất dữ liệu.
*   **Backup.** Đạt: phục hồi bản ngoài và đăng nhập lại được.
*   **Chứng chỉ hết hạn.** Đạt: gia hạn xong không đổi cấu hình client.

---

### Additional Resources

*   `docs/domain.md`
*   `.dev/egm/concepts_brief.md`
*   `docs/STATE.md`

### Future Improvements

*   **Dashboard và biểu đồ.**
*   **Archive Viewer** cho lưu trữ.
*   **Sửa nội dung sau phát hành** nếu cần.

---

## Detailed Implementation Plan

### Target Files to Create/Modify

#### 1. `server/Cargo.toml` (Create)

*   **Proposed Changes**: axum, tokio, rusqlite bundled, ldap3 gssapi, libgssapi, serde, tracing, toml, csv, rust_xlsxwriter.

#### 2. `server/src/main.rs` (Create)

*   **Proposed Changes**: Đọc TOML, mở DB với WAL và foreign_keys, chạy migration, dựng router, chạy job backup.

#### 3. `server/src/db.rs` (Create)

*   **Proposed Changes**: Pool một writer, `busy_timeout`, migration runner, seed reason catalog và settings mặc định.

#### 4. `server/src/auth.rs` (Create)

*   **Proposed Changes**: AS-REQ bằng mật khẩu, bind GSSAPI bằng keytab, đọc DN, map OU sang role.

#### 5. `server/src/session.rs` (Create)

*   **Proposed Changes**: Cấp token, lưu hash, tra lại OU mỗi 60 giây, fail-closed khi LDAP lỗi.

#### 6. `server/src/commands.rs` (Create)

*   **Proposed Changes**: Envelope command, idempotency theo `command_id`, một writer, trả 409 khi lệch trạng thái.

#### 7. `server/src/orders.rs` (Create)

*   **Proposed Changes**: Tạo, sửa, phát hành, đổi trạng thái, lưu trữ, xóa hẳn; chặn lưu trữ lệnh Done tháng cũ.

#### 8. `server/src/status.rs` (Create)

*   **Proposed Changes**: Máy trạng thái bốn giá trị, bảng chuyển, khóa 15 ngày sau báo cáo.

#### 9. `server/src/delivery.rs` (Create)

*   **Proposed Changes**: `delivery_seq`, ba mốc, đẩy bù, chống trùng.

#### 10. `server/src/ws.rs` (Create)

*   **Proposed Changes**: WebSocket, hello, resume, ping, long-poll fallback.

#### 11. `server/src/reports.rs` (Create)

*   **Proposed Changes**: Chốt tháng, ảnh chụp JSON, chuyển lệnh sang `reported`, tổng hợp theo nhân viên.

#### 12. `server/src/export.rs` (Create)

*   **Proposed Changes**: CSV UTF-8 BOM và XLSX từ cùng cấu trúc báo cáo.

#### 13. `server/src/reasons.rs` (Create)

*   **Proposed Changes**: Đọc và ghi `reason_catalog`, seed mặc định, ẩn thay vì xóa.

#### 14. `server/src/settings.rs` (Create)

*   **Proposed Changes**: Đọc ghi `settings`, giờ dump, số bản giữ; chỉ manager.

#### 15. `server/src/backup.rs` (Create)

*   **Proposed Changes**: Dump theo giờ, ghi marker, giữ 14 bản, dọn bản cũ.

#### 16. `server/src/routes/*.rs` (Create)

*   **Proposed Changes**: `orders`, `commands`, `reports`, `settings`, `version`, `ws`, `healthz`.

#### 17. `server/migrations/0001_init.sql` (Create)

*   **Proposed Changes**: Toàn bộ bảng, index, seed.

#### 18. `m2-core/` và `contracts/` (Remove)

*   **Proposed Changes**: Không còn dùng; xóa khỏi plan và repo sau khi owner duyệt.

#### 19. `apps/client/CMakeLists.txt` (Create)

*   **Proposed Changes**: Một binary, Qt Widgets, Network, WebSockets.

#### 20. `apps/client/src/main.cpp` (Create)

*   **Proposed Changes**: Single-instance, đọc QSettings, kiểm phiên bản, mở đăng nhập.

#### 21. `apps/client/src/LoginWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Đăng nhập, nhận role, chuyển MainWindow.

#### 22. `apps/client/src/MainWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Router role sang OfficeShell hoặc WorkshopShell.

#### 23. `apps/client/src/OfficeShell.h`, `.cpp` (Create)

*   **Proposed Changes**: Tạo lệnh, danh sách, báo cáo, Settings.

#### 24. `apps/client/src/WorkshopShell.h`, `.cpp` (Create)

*   **Proposed Changes**: Danh sách, chi tiết, đổi trạng thái, lưu trữ.

#### 25. `apps/client/src/OrderForm.h`, `.cpp` (Create)

*   **Proposed Changes**: Khách hàng, người phụ trách, ngày, đường dẫn, diện tích, số lượng.

#### 26. `apps/client/src/ReportWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Chọn tháng, chốt, xem lệch, export.

#### 27. `apps/client/src/SettingsWindow.h`, `.cpp` (Create)

*   **Proposed Changes**: Giờ dump, số bản giữ; chỉ manager.

#### 28. `apps/client/src/ReasonInput.h`, `.cpp` (Create)

*   **Proposed Changes**: Combo và ô nhập tay "Khác".

#### 29. `apps/client/src/TrayController.h`, `.cpp` (Create)

*   **Proposed Changes**: Khay, menu, balloon, đóng xuống khay.

#### 30. `apps/client/src/ApiClient.h`, `.cpp` (Create)

*   **Proposed Changes**: REST, token, 409/422.

#### 31. `apps/client/src/WsClient.h`, `.cpp` (Create)

*   **Proposed Changes**: QWebSocket, ping 25 giây, resume, ack.

#### 32. `apps/client/tests/*.cpp` (Create)

*   **Proposed Changes**: Test trạng thái, báo cáo, lý do, router role.

#### 33. `container/Dockerfile` (Create)

*   **Proposed Changes**: Hai tầng, cài `libsasl2-modules-gssapi-mit`.

#### 34. `container/printwork.toml.example` (Create)

*   **Proposed Changes**: Mẫu cấu hình đầy đủ.

#### 35. `docs/operations/printwork-server.md` (Create)

*   **Proposed Changes**: Runbook cài, backup, phục hồi, xoay keytab.

### Verification Plan

*   **Build**: `cargo build --workspace`, `cmake --build build`, build lại trong Dockerfile.
*   **Unit**: máy trạng thái bốn giá trị; chặn lưu trữ lệnh Done tháng cũ; khóa 15 ngày; seed reason.
*   **Report**: chốt tháng, export CSV/XLSX khớp ảnh chụp; sửa sau chốt không đổi báo cáo nhưng có đánh dấu lệch.
*   **Archive**: lưu trữ ẩn khỏi thống kê, dữ liệu còn; chỉ manager xóa hẳn.
*   **Auth**: đăng nhập `In01`, OU lạ bị từ chối, LDAP lỗi trả 503.
*   **Delivery**: hai máy, mất mạng, đẩy bù, ba mốc.
*   **Backup**: dump, marker, phục hồi, đăng nhập lại.
*   **Client**: khay, thông báo tắt, cập nhật, single-instance.

---

## Chú giải thuật ngữ

*   **bản ghi lệnh**: một dòng trong `orders`, gồm file, diện tích, số lượng và trạng thái.
*   **chốt báo cáo**: hành động tạo ảnh chụp tháng và chuyển lệnh Done sang Đã báo cáo.
*   **Đã báo cáo**: trạng thái của lệnh đã nằm trong một báo cáo tháng đã chốt.
*   **lưu trữ**: ẩn lệnh khỏi danh sách và thống kê mà không xóa dữ liệu.
*   **mốc giao**: một trong ba dấu đã gửi, đã nhận, đã xem.
*   **reason catalog**: danh mục lý do do quản lý sửa, có seed mặc định.
