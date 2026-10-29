# Plan Mức 2: lô code đầu tiên

- Ngày: 2026-10-29.
- Design nguồn: `docs/designs/lenh-san-xuat-va-bao-cao.md`, trạng thái approved.
- Mức: 2, cần owner duyệt trước khi viết code.

## Mục tiêu

Chạy được một đường thật giữa văn phòng và xưởng: tạo lệnh, phát hành, máy xưởng nhận và đổi trạng thái, văn phòng thấy trạng thái, cuối tháng có báo cáo tự động và export CSV.

## Trong phạm vi

- Server Rust: SQLite, migration, ba trạng thái, command envelope, API lệnh, WebSocket, auth Kerberos.
- Client Qt một bộ cài: đăng nhập, shell văn phòng tạo và phát hành lệnh, shell xưởng nhận và đổi trạng thái.
- Báo cáo tự động theo tháng, bản sửa, export CSV.
- Version lệnh khi sửa sau phát hành.

## Ngoài phạm vi

- Đóng sổ và gói archive.
- Export XLSX, chế độ xem lịch sử trên giao diện.
- Khay hệ thống, thông báo, kiểm tra cập nhật.
- Quản lý danh mục trên giao diện.

## Cổng hạ tầng trước khi code

1. AS-REQ bằng mật khẩu người dùng từ Rust, bind GSSAPI đọc đúng DN của `In01`.
2. TLS từ đúng máy Windows 7 tới hostname PrintWork. Owner bỏ qua phép đo này ngày 29/10; rủi ro được chấp nhận, nếu handshake lỗi thì bundle ISRG Root X1 vào client.
3. Script `sqlite3 .backup` chạy trên DSM, phục hồi được một bản và đăng nhập lại.
4. Tạo lại `printwork-svc` và keytab production, quyền 600, mount read-only.

Điều kiện dừng: mục 1 hoặc 2 thất bại thì dừng, không viết code.

## Các bước

### Bước 1. Khung server và database

- Tạo workspace Rust, module cấu hình, mở SQLite với WAL và `foreign_keys=ON`.
- Migration `0001_init.sql` gồm bảng theo design, seed lý do mặc định.
- Đạt: `cargo test` chạy, migration tạo đủ bảng, seed đúng.

### Bước 2. Auth và phiên

- AS-REQ, bind GSSAPI, map OU sang role, session token.
- Đạt: đăng nhập bằng `In01`; OU lạ bị từ chối; LDAP lỗi trả 503.

### Bước 3. Lệnh và trạng thái

- Tạo, sửa, phát hành, đổi trạng thái, version khi sửa sau phát hành.
- Đạt: sáu chuyển đổi đúng ma trận; nháp hủy không cần lý do; sửa sau phát hành tạo `order_versions`; xóa chỉ với Đã hủy.

### Bước 4. Giao lệnh

- Dòng `queued` khi phát hành, WebSocket đẩy, ack ba mốc, resume và long-poll.
- Đạt: máy offline nhận bù; đổi người thực hiện giao lại; `deleted` bỏ lệnh khỏi danh sách.

### Bước 5. Client Qt

- Một binary, đăng nhập, router theo role, form tạo lệnh, danh sách và chi tiết ở xưởng.
- Đạt: tạo và phát hành từ văn phòng, nhận và đổi trạng thái ở xưởng, RAM dưới 150 MB.

### Bước 6. Báo cáo

- Báo cáo tháng tự chạy theo lịch, bản sửa, export CSV bốn cột.
- Đạt: export khớp ảnh chụp; tạo được bản sửa; không đổi trạng thái lệnh.

## Test bắt buộc

- Sáu chuyển đổi trạng thái và điều kiện lý do.
- Version: sửa nháp không tạo, sửa sau phát hành tạo.
- Phân quyền: operator không tạo lệnh; xưởng chỉ thấy lệnh của mình.
- Giao lệnh: ba mốc, mất mạng, đẩy bù, `deleted`.
- Báo cáo: chốt tháng, bản sửa, export CSV.

## Gate

`pwsh -File scripts/tooling/verify.ps1` exit 0, cộng test Rust và Qt.

## Chú giải thuật ngữ

- **lô code**: một đợt triển khai có phạm vi và điều kiện đạt riêng.
- **plan Mức 2**: plan cần owner duyệt trước khi thực hiện.
- **version**: ảnh chụp lệnh trước khi sửa sau phát hành.

