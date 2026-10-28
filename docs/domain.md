# Domain PrintWork

PrintWork là hệ thống tạo lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Đây là domain đã chốt ngày 2026-10-28, thay cho mô tả đồ gỗ nội thất trước đó.

## Người dùng và quyền

| Vai trò | Việc chính |
| --- | --- |
| Điều phối viên | Tạo, phát hành lệnh; sửa lệnh; đổi trạng thái file |
| Quản lý sản xuất | Sửa và đổi trạng thái, được bỏ qua nhập reason, hệ thống tự ghi lý do kèm tên |
| Nhân viên in | Mở file ở xưởng, đổi trạng thái file, gửi Done hoặc ghi chú |

Điều phối viên và nhân viên in phải nhập reason khi rời Done, khi chuyển sang hoặc rời Đã hủy. Quản lý sản xuất không phải nhập; hệ thống ghi `Quản lý sản xuất sửa - <display_name>`.

## Lệnh sản xuất

- Setup trước danh mục máy in, model máy, vật liệu, quan hệ máy–vật liệu, kích thước in khả dụng, post-print và nhân viên.
- ProductionOrder giữ khách hàng, đúng một nhân viên in chịu trách nhiệm, ngày hoặc giờ nhận chung. Mỗi lệnh có 1..N file output.
- Mỗi file (OrderComponent) bắt buộc gắn đúng một file TIF/TIFF, PNG hoặc JPG/JPEG, một machine, một material; lưu dimension, quantity, m² lý thuyết, post-print, ngày giờ giao và trạng thái riêng.
- Trước Published, chỉ cần một component thiếu file là toàn bộ order bị chặn Published và vẫn ở Draft.
- Trạng thái order suy ra từ các file: Done khi mọi component còn hiệu lực đều Done, Chưa hoàn thành khi còn component chưa Done, Đã hủy khi không còn component hiệu lực hoặc user hủy toàn order.
- Thao tác ở cấp order là bulk action lên các file, không tạo trạng thái mâu thuẫn.

## Kích thước và m² lý thuyết

- Trục X là chiều rộng, trục Y là chiều dài. Giữ metadata gốc như pixel dimension, resolution, unit, cùng dimension mm suy ra.
- Lưu canonical bằng mm nhưng không ép số chữ số thập phân khi ingest. Giữ đúng độ chính xác từ file hoặc user nhập.
- User chọn display unit và số chữ số thập phân khi hiển thị hoặc export. Phép tính không dùng giá trị đã format.
- Không làm tròn trước khi tính m².
- Lệch declared và extracted chỉ hiển thị cảnh báo, không dùng tolerance và không chặn lưu.
- Đồng bộ kích thước từ file sao chép extracted sang declared rồi tính lại m².

## Trạng thái và lịch sử

- File có đúng ba trạng thái: Chưa hoàn thành, Done, Đã hủy.
- Chưa hoàn thành sang Done không cần reason. Done về Chưa hoàn thành, sang hoặc rời Đã hủy cần reason theo quy tắc role.
- Đã hủy chỉ khôi phục về Chưa hoàn thành; không cho chuyển thẳng sang Done.
- Trục trặc hoặc tạm dừng chỉ ghi note, không tạo thêm trạng thái.
- Mọi thay đổi tạo event append-only. StatusChangeEvent gồm target, trạng thái cũ và mới, reason có thể trống, reason_source `USER` hoặc `SYSTEM_MANAGER_OVERRIDE`, người đổi, ngày giờ tới phút, nguồn và command ID. Retry cùng command ID không tạo event trùng.
- OrderChangeEvent lưu dữ liệu trước và sau, actor, thời gian. Quản lý bỏ qua reason nhưng actor, diff và history không bỏ qua.

## Sửa lệnh đã phát hành

- Trước Published: điều phối viên sửa nội dung không bắt buộc reason.
- Sau Published: được thêm component, relink, sync metadata, sửa nội dung; điều phối viên nhập reason, quản lý sản xuất được hệ thống ghi reason.
- Sau Done: vẫn sửa trực tiếp với history; sửa nội dung không tự đổi trạng thái component.
- Component có file không tồn tại được phép xóa; snapshot vẫn nằm trong revision history.

## Hạ tầng

| Thành phần | Vai trò |
| --- | --- |
| PrintWork Server trên DS923+ | Chạy PostgreSQL, xác thực qua Synology Directory Server |
| DS918+ | Chỉ phục vụ file qua Synology Drive ShareSync và SMB cho Windows 7; không chạy PrintWork, không giữ database, không chứa business rule |
| App xưởng | Kết nối HTTPS hoặc SSE qua DDNS, mở file bằng UNC path, không tải file lớn qua API |

PrintWork không kiểm tra và không hiển thị trạng thái sync tới DS918+; phần đó ngoài boundary.

## Ứng dụng desktop

Hai ứng dụng portable, C++ với Qt 5.15 Widgets, không nhúng Chromium.

- PrintWork Office cho điều phối viên và quản lý sản xuất: một trang liên tục, thêm nhiều file cùng lúc, mỗi file thành component, gán hàng loạt rồi chỉnh riêng, tự lưu Draft, phát hành chủ động, highlight lỗi tại field.
- PrintWork Workshop cho nhân viên in: hiển thị component theo lệnh, ưu tiên mục cần xử lý, mỗi máy có thư mục sync riêng, có indicator kết nối và hỗ trợ offline command idempotent.
- Cả hai cho phép export, import, reset settings; không export credential, session, dữ liệu nghiệp vụ hay cache.

## Database và archive

- PostgreSQL là database vận hành trên DS923+, không lưu binary file in, chỉ path, metadata và business data. Tối đa 50 user đồng thời.
- SQLite chỉ dùng làm archive portable read-only.
- Archive do điều phối viên hoặc quản lý sản xuất chọn cutoff; chỉ order Done hoặc Đã hủy không còn thay đổi mới đủ điều kiện.
- Mỗi batch là ZIP gồm `archive.sqlite`, `manifest.json`, checksum SHA-256; không chứa binary ảnh mặc định.
- PostgreSQL giữ ArchiveCatalog nhỏ để tìm nhanh và mở archive mà không phải giải nén mọi gói.
- Chỉ cắt dữ liệu sau khi tạo gói, kiểm row count, mở thử, xác minh checksum và ghi location.

## Dashboard

- Dashboard thuộc PrintWork tại trụ sở; app xưởng không có analytics.
- Tổng hợp m², máy, vật liệu từ OrderComponent; đếm lệnh theo ProductionOrder distinct.
- Năm date basis: ngày hoàn thành file mặc định, ngày nhận lệnh, ngày phát lệnh, ngày giao file, ngày hoàn thành lệnh. Mỗi basis map đúng một field, không fallback; field null vào bucket riêng.
- Export XLSX hoặc CSV một dòng mỗi component, dùng cùng display precision.

## Ngoài scope

- m² thực tế, hư hao, waste attribution.
- RIP, PRN/TPF lineage, log ingestion từ PrintExp hoặc PMS, machine-side audit.
- AI, RAG, gợi ý merge/split, raster placement.
- Payroll, chấm công, anti-fraud, evidence chain.
- Timeline, queue, chen đơn, scheduler, nhiều nhân viên cho một job.
- Theo dõi thao tác RIP thủ công; nhân viên in vẫn tự merge file ngoài hệ thống.

## Quyết định còn mở

1. Cơ chế thay đổi sau phát hành: đã có hướng nhưng chưa chốt thành requirement.
2. Trạng thái hoặc note tại Workshop.
3. Phạm vi dashboard và báo cáo.
4. Archive Viewer.
5. Cập nhật phiên bản ứng dụng.
6. FQDN, TLS, reverse proxy, SSE timeout và benchmark chốt ở design triển khai.

## Chú giải thuật ngữ

- **ProductionOrder**: lệnh sản xuất do điều phối viên phát hành.
- **OrderComponent**: một file output trong lệnh, gắn machine, material và dimension.
- **m² lý thuyết**: diện tích từ dimension chuẩn hóa nhân số lượng, không phải m² tiêu thụ thực tế.
- **post-print**: công đoạn sau in như cán màng, bế.
- **reason**: lý do bắt buộc khi đổi trạng thái theo quy tắc role.
- **append-only**: chỉ thêm, không sửa hay xóa bản ghi cũ.
