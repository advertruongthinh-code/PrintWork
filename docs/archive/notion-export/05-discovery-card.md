# Chốt kiến trúc PrintWork: lệnh sản xuất, sync, archive và m2 lý thuyết

- Nguồn: Notion page 3b733284-9a0e-813d-b22a-df4871da4430
- Xuất ngày: 2026-10-28
- Số block gốc: 93

---

## Thuộc tính Notion

| Trường | Giá trị |
| --- | --- |
| Name | Chốt kiến trúc PrintWork: lệnh sản xuất, sync, archive và m² lý thuyết |
| Status | In progress |
| Project | 40733284-9a0e-81bb-a0ad-fe6a12bddf86 |

## Mục tiêu hiện tại

PrintWork là hệ thống tạo lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Điều phối viên tạo và phát hành lệnh; điều phối viên và nhân viên in đều có thể đổi trạng thái file hoặc ProductionOrder. Mỗi file chỉ có ba trạng thái sản xuất: Chưa hoàn thành, Done, Đã hủy. Mọi thay đổi được lưu history; điều phối viên và nhân viên in phải nhập reason khi rời Done, chuyển sang hoặc rời Đã hủy. Quản lý sản xuất không phải nhập reason; PrintWork tự ghi Quản lý sản xuất sửa - <display_name>. Chưa viết PRD, Git spec hoặc application code.

## Scope sản phẩm đang chốt

- Setup trước danh mục máy in, loại hoặc model máy, vật liệu, quan hệ máy–vật liệu, kích thước in khả dụng, công tác post-print và nhân viên.
- ProductionOrder giữ khách hàng, đúng một nhân viên in chịu trách nhiệm và ngày hoặc giờ nhận chung. Mỗi lệnh có 1..N file output.
- Mỗi file có machine và material riêng, dimension, quantity, m² lý thuyết, ngày hoặc giờ giao riêng và zero hoặc nhiều post-print. Các file trong cùng lệnh có thể dùng cùng hoặc khác machine hoặc material.
- Lưu chiều dài canonical bằng mm nhưng không ép số chữ số thập phân khi ingest. Giữ đúng độ chính xác từ file hoặc user nhập. User được chọn display unit và số chữ số thập phân khi hiển thị hoặc export; phép tính không dùng giá trị đã format.
- App xưởng mở file từ DS918+ và cho nhân viên in đổi trạng thái file hoặc ProductionOrder; điều phối viên có cùng quyền. Chưa hoàn thành sang Done không cần reason. Với nhân viên in và điều phối viên, rời Done, chuyển sang hoặc rời Đã hủy bắt buộc nhập reason. Quản lý sản xuất được bypass nhập reason; hệ thống tự ghi reason chuẩn kèm tên quản lý. ProductionOrder tự thành Done khi mọi file còn hiệu lực đều Done.
## File output, deadline và completion

- Mỗi OrderComponent bắt buộc gắn đúng một file TIF/TIFF, PNG hoặc JPG/JPEG, một machine và một material; lưu dimension, quantity, m² lý thuyết, post-print, ngày hoặc giờ giao, một trong ba status Chưa hoàn thành, Done, Đã hủy và ngày hoặc giờ hoàn thành riêng. Trước Published, chỉ cần một component có field file trống thì toàn ProductionOrder bị chặn Published và vẫn ở Draft.
- App xưởng dùng path tương đối cùng cấu hình root DS918+ để mở UNC path cục bộ; không tải file lớn qua PrintWork API.
- Quy ước dimension: trục X là chiều rộng (width), trục Y là chiều dài (length). PrintWork giữ metadata gốc như pixel dimension, resolution và unit cùng dimension mm được suy ra. Không làm tròn trước khi tính m². Sau khi đổi cả hai giá trị về canonical mm, chỉ cần declared X hoặc Y khác extracted X hoặc Y là hiển thị indicator cảnh báo; không dùng tolerance tuyệt đối hoặc phần trăm và không chặn lưu. Sau relink, hệ thống đọc lại metadata của file mới; chức năng Đồng bộ kích thước từ file sao chép extracted X hoặc Y sang declared X hoặc Y và tính lại m².
- PrintWork kiểm tra file nguồn trên DS923+: khi file nguồn không còn tồn tại, field file của component được đặt trống và hiển thị indicator; trước Published, order bị chặn và vẫn ở Draft. User có thể relink hoặc xóa component; sau Published hoặc Done, điều phối viên phải nhập reason, còn quản lý sản xuất được hệ thống tự ghi reason; mọi trường hợp đều tạo OrderChangeEvent.
- PrintWork không kiểm tra, không xác nhận và không hiển thị trạng thái file đã sync tới DS918+ hay chưa. Synology Drive ShareSync cùng DS918+ thuộc hạ tầng phân phối file ngoài boundary nghiệp vụ của PrintWork.
- File có status Chưa hoàn thành, Done hoặc Đã hủy. ProductionOrder có status suy ra từ các file; thao tác ở cấp order là bulk action lên các file để không tạo trạng thái mâu thuẫn.
## Chỉnh sửa lệnh đã phát hành hoặc Done

- Trước Published, điều phối viên được sửa nội dung lệnh mà không bắt buộc reason; component vẫn phải có file trước khi Published.
- Sau Published, điều phối viên hoặc quản lý sản xuất được thêm component, relink file, sync metadata hoặc sửa nội dung. Điều phối viên bắt buộc nhập reason; quản lý sản xuất không phải nhập, PrintWork tự ghi Quản lý sản xuất sửa - <display_name>. Mọi lần lưu đều tạo OrderChangeEvent append-only chứa dữ liệu trước hoặc sau, actor và thời gian; app xưởng nhận thông báo lệnh đã cập nhật.
- Sau Done, hai role trên vẫn được sửa trực tiếp với cùng history kiểu Git; không bắt buộc mở lại trước khi sửa. Chỉnh nội dung không tự đổi status của component đã Done. Nếu cần làm lại, user chủ động chuyển status về Chưa hoàn thành; quy tắc reason áp dụng theo role.
- Thêm component mới vào order Done tạo component Chưa hoàn thành, vì vậy status suy ra của order trở lại Chưa hoàn thành. Component có file không tồn tại được phép xóa; sau Published hoặc Done, snapshot component bị xóa vẫn nằm trong revision history. Nếu không còn component active, order trở thành Đã hủy.
## Lifecycle và lịch sử trạng thái

- File có đúng ba status: Chưa hoàn thành, Done, Đã hủy.
- Chưa hoàn thành sang Done là transition thuận tự nhiên, không cần reason. Với điều phối viên hoặc nhân viên in, Done sang Chưa hoàn thành bắt buộc nhập reason; với quản lý sản xuất, hệ thống tự ghi reason chuẩn.
- Chưa hoàn thành hoặc Done đều được chuyển sang Đã hủy; actor phải có quyền và xác nhận thao tác. Điều phối viên hoặc nhân viên in phải nhập reason, còn quản lý sản xuất được hệ thống tự ghi reason. Đã hủy chỉ được khôi phục về Chưa hoàn thành theo cùng quy tắc; không cho chuyển thẳng từ Đã hủy sang Done.
- Điều phối viên, quản lý sản xuất và nhân viên in được thực hiện transition status. Trục trặc hoặc tạm dừng chỉ ghi note, không tạo thêm status.
- ProductionOrder tự là Done khi mọi component active đều Done, là Chưa hoàn thành khi còn component active chưa Done, và là Đã hủy khi không còn component active hoặc user hủy toàn order. Hủy toàn order là bulk action chuyển component active sang Đã hủy bằng một reason chung.
- Mỗi thay đổi tạo một StatusChangeEvent append-only gồm target, trạng thái cũ hoặc mới, reason có thể để trống, reason_source là USER hoặc SYSTEM_MANAGER_OVERRIDE, người đổi, ngày, giờ tới phút, nguồn USER hoặc SYSTEM và command ID. Quản lý bypass nhập reason nhưng actor, diff và history không được bypass. Retry cùng command ID không tạo event trùng.
## Luồng file và lệnh sản xuất

1. Phân phối file: Synology Drive ShareSync chuyển file từ DS923+ sang DS918+; DS918+ cung cấp SMB cho Windows 7. PrintWork không theo dõi hoặc xác nhận quá trình sync.
1. Lệnh sản xuất: app Windows 7 kết nối HTTPS hoặc SSE qua DDNS tới PrintWork Server; nhận Published hoặc order update, rồi gửi Done hoặc note.
DS918+ không chạy thành phần PrintWork, không giữ database, không chứa business rule và không xác thực PrintWork.

## Identity và đăng nhập

- DS923+ chạy Synology Directory Server và là nguồn xác thực danh tính cho toàn bộ nhân sự, gồm nhân viên in, điều phối viên và lãnh đạo. PrintWork chỉ dùng thông tin đăng nhập từ Domain; role và phân quyền do PrintWork lưu, quản lý độc lập với OU hoặc Domain group.
- DSM trên DS918+ hiện hiển thị nhân viên dưới Domain/LDAP User; SMB và PrintWork dùng cùng directory identity.
- Máy Windows 7 không join domain. App không đọc mật khẩu SMB đã lưu trong Windows Credential Manager.
- Domain user hiện đăng nhập được DSM trên DS923+ và có quyền dùng ứng dụng DSM. Hướng auth candidate: nhân viên nhập domain credential vào PrintWork qua HTTPS; server gọi DSM Login Web API nội bộ trên DS923+ để xác thực, không lưu password hoặc DSM session, rồi cấp session PrintWork riêng. Tài khoản hiện không bật hoặc bị bắt buộc dùng 2FA; exact account format, token lifetime và revoke còn phải kiểm chứng bằng tài khoản thật.
- Nguồn: Synology Domain, DSM Login Web API Guide.
## Database và archive

- Chọn PostgreSQL làm database vận hành trên DS923+; không lưu binary file in trong database, chỉ lưu path, metadata và business data. Tối đa 50 user đồng thời dùng connection pool nhỏ và index theo query thực tế.
- SQLite không dùng làm database vận hành vì WAL vẫn chỉ có một writer; SQLite chỉ dùng làm định dạng archive portable, read-only.
- Archive do điều phối viên hoặc quản lý sản xuất chủ động chọn cutoff. Chỉ order Done hoặc Đã hủy không còn thay đổi sau cutoff mới đủ điều kiện.
- Mỗi ArchiveBatch tạo một gói ZIP gồm archive.sqlite, manifest.json và checksum SHA-256; chứa order, component, metadata file, master-data snapshot, StatusChangeEvent và OrderChangeEvent, không chứa binary TIF, TIFF, PNG hoặc JPG mặc định.
- PostgreSQL giữ ArchiveCatalog nhỏ với batch ID, khoảng dữ liệu, order search projection, package path, checksum, schema version, row count và trạng thái. Vì vậy dashboard Archive tìm nhanh theo mã lệnh, khách hàng, ngày, nhân viên, máy, vật liệu hoặc status mà không phải mở mọi ZIP.
- Archive Viewer cho phép mở batch hoặc order read-only, xem lệnh, component, note và revision history, chạy lại export và restore có kiểm soát. Viewer xác minh checksum, giải nén vào cache tạm và mở SQLite bằng read-only hoặc immutable mode; archive cũ không bị sửa. Reader hỗ trợ schema_version để đọc package nhiều thế hệ.
- Chỉ cắt dữ liệu khỏi PostgreSQL sau khi tạo gói, kiểm tra row count, mở thử archive, xác minh checksum và ghi nhận archive location. Dữ liệu hot bị xóa theo transaction; catalog vẫn còn và có thể rebuild bằng cách scan manifest.json. Chưa dùng table partitioning ngay; chỉ thêm khi dữ liệu thực tế đủ lớn và benchmark chứng minh cần.
- PostgreSQL autovacuum được giữ bật để tái sử dụng không gian do update hoặc delete; index tập trung vào status, các mốc thời gian, employee, machine, material và active rows.
## Dashboard và báo cáo

- Dashboard thuộc PrintWork tại trụ sở; companion app Windows 7 không có analytics.
- M², machine và material được tổng hợp từ OrderComponent; số lệnh được đếm theo ProductionOrder distinct.
- User chọn khoảng thời gian tới phút, status, machine, vật liệu và nhân viên. Date basis mặc định là Ngày hoàn thành file; user có thể đổi sang Ngày nhận lệnh, Ngày phát lệnh, Ngày giao file hoặc Ngày hoàn thành lệnh.
- Mỗi basis map đúng một field, không fallback. Field null nằm riêng trong bucket Không có mốc hoặc Chưa hoàn tất.
- Export XLSX hoặc CSV dùng một dòng cho mỗi file component. Dashboard và export dùng cùng display precision do user chọn; dữ liệu số và tổng vẫn tính từ giá trị đầy đủ, không từ giá trị đã làm tròn.
## Ngoài scope hiện tại

- m² thực tế, hư hao, nguyên nhân lỗi và waste attribution.
- RIP, PRN/TPF lineage, PrintExp hoặc PMS log ingestion và machine-side audit.
- AI, RAG, gợi ý merge/split, raster placement và ảnh minh họa merge.
- Payroll, chấm công cuối cùng, anti-fraud, evidence chain và approval của quản lý sản xuất.
- Timeline, queue, chen đơn, scheduler, ưu tiên, nhiều nhân viên cho một job và theo dõi thao tác RIP thủ công.
Nhân viên in vẫn có thể tự merge file từ nhiều lệnh khi RIP; PrintWork không quản hoặc suy diễn execution đó trong scope hiện tại.

## Trạng thái

- Card: In progress.
- Đang chốt kiến trúc full app; không giới hạn ở MVP. Discovery cũ về RIP evidence, waste, merge và anti-fraud đã bị thay thế, không còn là baseline.
- Chưa có Git spec và chưa bắt đầu application code.
## Checkpoint ứng dụng người dùng — 2026-08-11

- Đã chốt hai ứng dụng desktop: PrintWork Office cho Điều phối viên và Quản lý sản xuất; PrintWork Workshop cho Nhân viên in.
- Cả hai là ứng dụng portable, nhẹ, không cần cài đặt; định hướng C++ với Qt 5.15 Widgets, không nhúng Chromium hoặc Qt WebEngine.
- Toàn bộ cột cho phép resize, wrap nội dung, kéo đổi thứ tự và ẩn/hiện. Trạng thái UI được lưu; nút Reset UI chỉ đưa bố cục giao diện về mặc định.
- Mọi ứng dụng cho phép export/import/reset settings. Không export credential, session, dữ liệu nghiệp vụ, cache ảnh hoặc hàng đợi thao tác offline.
- Preview hỗ trợ thumbnail và panel co giãn/collapse; zoom, fit, pan, rotate, flip; chỉ phục vụ kiểm tra bố cục tổng thể. Danh sách dùng virtualized scrolling, không hiển thị paging.
- Office dùng một trang liên tục để tạo và sửa lệnh, không dùng wizard. Có thể thêm đồng thời nhiều file; mỗi file thành một component, tự đọc kích thước, hỗ trợ gán hàng loạt máy in, vật liệu, ngày giao và post-print rồi chỉnh riêng. Bố cục có hai vùng: danh sách lệnh sản xuất và chi tiết lệnh. Chi tiết mặc định nhóm component theo máy in; có thể đổi sang nhóm theo vật liệu hoặc không nhóm. Post-print hiển thị nhiều tag, không dùng làm tiêu chí nhóm.
- Office tự động lưu Draft và hiển thị trạng thái lưu. Phát hành là thao tác chủ động; lỗi và cảnh báo được highlight trực tiếp tại field/component, không mở bảng tổng hợp. Thiếu file hoặc file nguồn không tồn tại chặn phát hành; lệch kích thước chỉ cảnh báo. Revision sau phát hành vẫn đang chờ owner duyệt.
- Workshop hiển thị component theo lệnh sản xuất, ưu tiên mục cần xử lý; mỗi máy thiết lập thư mục đã sync riêng theo machine_id.
- Ứng dụng có indicator kết nối server, thông báo và âm thanh phân biệt loại sự kiện, hỗ trợ offline command idempotent. Nhân viên đăng nhập/logout thủ công; không lưu tên đăng nhập hoặc mật khẩu.
## Checkpoint kết thúc session — 2026-08-11

- Owner đã chốt Office dùng một trang liên tục để tạo hoặc sửa lệnh.
- Owner đã chốt nhập nhiều file cùng lúc, mỗi file thành một component, có batch assignment rồi chỉnh riêng.
- Draft autosave, phát hành chủ động, inline highlight, missing-file blocker và dimension-mismatch warning đã chốt.
- Revision sau phát hành chưa được duyệt; giữ là open decision, không đưa vào requirement.
- Session tạm kết thúc; card tiếp tục In progress.
## Cần chốt tiếp

1. Còn tối đa 5 câu: hoàn tất thay đổi sau phát hành; trạng thái hoặc note tại Workshop; dashboard/report; archive viewer; cập nhật phiên bản.
1. Sau đó hoặc sớm hơn nếu đủ rõ: owner xác nhận kết thúc discovery, chuyển thành spec trong Git và ngừng mở rộng scope.
1. FQDN, TLS certificate, reverse proxy, SSE timeout và benchmark thật được chốt ở implementation design.
## Liên kết

- Discovery working brief
- Git architecture spec chỉ tạo sau khi owner xác nhận nốt các quyết định mở của full app.
## Thuật ngữ

- m² lý thuyết: diện tích từ dimension đã chuẩn hóa nhân số lượng; không phải media tiêu thụ hoặc m² thực tế.
- production order: lệnh sản xuất được điều phối viên phát hành cho xưởng.
- companion app: app cực nhẹ ở xưởng, chỉ hiển thị lệnh và gửi Done hoặc ghi chú.
- directory identity: tài khoản do Synology Directory Server trên DS923+ quản lý.
- ArchiveCatalog: chỉ mục nhỏ trong PostgreSQL dùng tìm và mở dữ liệu đã cắt khỏi hot tables.
[page: PrintWork — workspace]


## Chú giải thuật ngữ

- **export**: bản chép nội dung từ Notion sang Markdown local.
- **block**: đơn vị nội dung trong Notion, tương ứng một đoạn, mục hay checkbox.


