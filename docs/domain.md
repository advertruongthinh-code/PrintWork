# Domain PrintWork

PrintWork là hệ thống tạo lệnh sản xuất và thống kê m² lý thuyết cho hoạt động in. Domain chốt ngày 2026-10-28, cập nhật cùng ngày sau hai vòng Goldfish.

## Người dùng và quyền

| Vai trò | Việc chính |
| --- | --- |
| Điều phối viên | Tạo, phát hành lệnh; sửa lệnh; đổi trạng thái lệnh |
| Quản lý sản xuất | Sửa và đổi trạng thái, được bỏ qua nhập reason, hệ thống tự ghi lý do kèm tên |
| Nhân viên in | Xem lệnh ở xưởng, mở đường dẫn file, đổi trạng thái lệnh, ghi chú |

Xác thực bằng tài khoản domain trên NAS qua Kerberos. Simple bind bị từ chối nên không có đường tài khoản local.

Role lấy từ OU chứa tài khoản: `Administration Dept.` là quản lý sản xuất, `Office Dept.` là điều phối viên, `Production Dept.` là nhân viên in. `Design Dept.` và mọi OU khác không có quyền vào PrintWork. Ánh xạ OU sang role là cấu hình, không phải code. Luật bắt buộc: không khớp OU nào thì từ chối, không có role mặc định; role được kiểm lại ở mỗi command chứ không chỉ lúc đăng nhập, vì command trong hàng đợi có thể tới sau khi quyền đã đổi.

Điều phối viên và nhân viên in phải nhập reason khi rời Done, khi chuyển sang hoặc rời Đã hủy. Quản lý sản xuất không phải nhập; hệ thống ghi `Quản lý sản xuất sửa - <display_name>`. `display_name` lấy từ directory tại đúng thời điểm tạo event và không bao giờ cập nhật lại; directory đổi tên thì event cũ vẫn giữ tên cũ.

## Lệnh sản xuất

- Setup trước danh mục máy in, model máy, vật liệu, quan hệ máy–vật liệu, kích thước in khả dụng, post-print và nhân viên.
- ProductionOrder giữ khách hàng, đúng một nhân viên in chịu trách nhiệm, ngày hoặc giờ nhận chung. Mỗi lệnh có 1..N file output.
- Mỗi file (OrderComponent) bắt buộc gắn một đường dẫn tới file, một machine, một material; lưu dimension, quantity, post-print, ngày giờ giao. Component không có trạng thái riêng.
- PrintWork không mở, không tải và không kiểm tra file. Đường dẫn lưu tương đối so với gốc do từng máy cấu hình, dạng `<nhóm thư mục>\<ngày xuất file>\<tên file>`. Gốc thực tế khác nhau giữa máy văn phòng và máy xưởng.
- Client bảo đảm file được chọn nằm dưới gốc cấu hình. Server không biết gốc nên chỉ kiểm hình dạng tương đối, không chứa `..`, đúng hai cấp cộng tên file, và đuôi file thuộc danh sách định dạng cho phép.
- Trước khi phát hành, chỉ cần một component thiếu dimension, quantity hoặc đường dẫn là toàn bộ order bị chặn phát hành và vẫn ở Draft. m² được tính lại trước khi phát hành.
- Component chỉ được xóa trước khi phát hành. Sau phát hành, component chỉ được sửa hoặc thay đường dẫn, không xóa.
- Trạng thái thuộc cấp order: Chưa hoàn thành, Done, Đã hủy. Không suy ra từ component.
- Thao tác ở cấp order là một lần đổi trạng thái của chính order.

### Draft và phát hành

Draft và Published không phải trạng thái thứ tư. Chúng là một mốc phát hành, lưu bằng `published_at` cộng một PublishEvent, tách hẳn khỏi ba trạng thái ở trên.

- Chưa có `published_at` thì order ở Draft.
- Phát hành ghi `published_at`, tăng `revision`, và tạo bản giao cho `revision` đó.
- Sửa nội dung sau phát hành cũng tăng `revision` và tạo bản giao mới.
- `revision` là số nguyên tăng dần theo từng order. Mọi bản giao và mọi ack đều mang `revision`.
- Ack cho `revision` cũ bị bỏ qua, không ghi đè mốc của `revision` mới.

## Kích thước và m² lý thuyết

- Trục X là chiều rộng, trục Y là chiều dài.
- Dimension lấy từ tên file xuất in hoặc do người dùng nhập, đơn vị mm, cm hoặc m. PrintWork không đọc metadata từ file.
- Khi kích thước phải nhập tay, hệ thống hiện cảnh báo và bắt buộc điều phối viên nhập lý do; quản lý sản xuất được bỏ qua và hệ thống ghi `Quản lý sản xuất sửa - <display_name>`. Cảnh báo không chặn phát hành. Nguồn kích thước được lưu là tách tự động hay nhập tay.
- mm là đơn vị chuẩn trong database; dimension lưu bằng số nguyên mm và giá trị lẻ hơn 1 mm bị từ chối.
- Dimension và quantity lưu bằng số nguyên; quantity là số nguyên đơn vị. Không dùng kiểu số thực ở bất kỳ bước nào.
- m² lý thuyết không lưu thành nguồn sự thật; nó được suy ra từ dimension và quantity mỗi khi cần. Tổng m² luôn cộng trên số nguyên rồi mới làm tròn.
- Làm tròn đúng một lần, tại ranh giới hiển thị hoặc export, theo luật nửa lên. Không làm tròn ở bước trung gian.
- Người dùng chọn đơn vị nhập cho dimension trong ba đơn vị mm, cm và m; cả hai chiều trong một component phải cùng một đơn vị. Đơn vị diện tích hiển thị chọn riêng trong mm², cm² hoặc m². Số chữ số thập phân chọn được từ 0 đến 6, mặc định 4.

## Trạng thái và lịch sử

- Order có đúng ba trạng thái: Chưa hoàn thành, Done, Đã hủy.
- Chưa hoàn thành sang Done không cần reason. Done về Chưa hoàn thành, sang hoặc rời Đã hủy cần reason theo quy tắc role.
- Đã hủy chỉ khôi phục về Chưa hoàn thành; không cho chuyển thẳng sang Done.
- Trục trặc hoặc tạm dừng chỉ ghi note, không tạo thêm trạng thái.
- Mọi thay đổi tạo event append-only. StatusChangeEvent gồm order, revision, trạng thái cũ và mới, reason có thể trống, reason_source `USER` hoặc `SYSTEM_MANAGER_OVERRIDE`, người đổi, ngày giờ tới phút, nguồn và command ID. Retry cùng command ID không tạo event trùng.
- OrderChangeEvent lưu dữ liệu trước và sau, actor, thời gian, reason khi sửa nội dung sau phát hành, và revision mới. Quản lý bỏ qua reason nhưng actor, diff và history không bỏ qua.
- Event không bao giờ bị sửa. Event chỉ bị xóa khi lệnh sản xuất chứa nó bị xóa, theo cascade. Archive đánh dấu `archived_batch_id` để loại khỏi báo cáo mà không xóa.
- Chỉ lệnh ở Draft hoặc Đã hủy được xóa. Lệnh Published hoặc Done phải hủy trước; lệnh Done muốn xóa thì phải qua archive. Xóa lệnh xóa cascade component và toàn bộ event của lệnh đó, và ghi log ngoài database gồm actor, order, trạng thái lúc xóa, số component và tổng m².
- Một order chỉ có một người ghi tại một thời điểm. Mọi command mang trạng thái mong đợi và số thứ tự; command không khớp trạng thái hiện tại bị từ chối kèm trạng thái hiện tại để client quyết định.

## Giao lệnh tới máy xưởng

- Mỗi nhân viên in gắn một hoặc nhiều máy xưởng đã đăng ký, mỗi máy có định danh riêng. Bản giao đi tới mọi máy đang hoạt động của nhân viên phụ trách.
- Đổi nhân viên phụ trách sau khi phát hành là một lần sửa nội dung: tăng `revision` và tạo bản giao mới cho máy của người mới.
- Mỗi lần phát hành hoặc sửa nội dung sau phát hành, server tạo một bản giao cho máy của nhân viên in phụ trách, gắn với `revision` tương ứng. Một lần gửi nhiều lệnh là nhiều bản giao độc lập, không có ack chung.
- Bản giao có ba mốc: đã gửi, đã nhận, đã xem. Đã nhận là client xác nhận tự động khi nhận gói. Đã xem là khi nhân viên in mở chi tiết lệnh.
- Mỗi mốc gắn với một `revision`. Khi có revision mới, ba mốc của revision cũ không còn ý nghĩa và không được dùng để hiển thị.
- Đã nhận không phải bằng chứng người đã thấy. Giao diện văn phòng phải ghi rõ ba mốc này là trạng thái máy, không phải trạng thái người.
- Kênh đẩy là WebSocket, có fallback long-poll nếu reverse proxy không nâng cấp được. Phải có ping và pong để phân biệt máy offline với kết nối bị proxy cắt.
- Máy xưởng offline thì bản giao nằm trong hàng đợi phía server và gửi bù khi nối lại, theo số thứ tự. Mỗi lần xác nhận idempotent theo command ID.

## Sửa lệnh đã phát hành

- Trước Published: điều phối viên sửa nội dung không bắt buộc reason.
- Sau Published: được thêm component, relink, sửa nội dung; điều phối viên nhập reason, quản lý sản xuất được hệ thống ghi reason. Mỗi lần sửa tăng `revision` và tạo bản giao mới.
- Sau Done: vẫn sửa trực tiếp với history; sửa nội dung không tự đổi trạng thái.
- File in bị dọn định kỳ nên component có thể trỏ tới file không còn tồn tại. Đó là trạng thái bình thường, không phải lỗi, và không phải lý do xóa component.

## Hạ tầng

| Thành phần | Vai trò |
| --- | --- |
| PrintWork Server trên DS923+ | Dự kiến chạy trong container sau khi cài Container Manager; database SQLite; xác thực qua Synology Directory Server |
| DS918+ | Kế hoạch tương lai tại xưởng: đồng bộ shared folder `SanXuat` từ DS923+; không chạy PrintWork, không giữ database, không chứa business rule |
| App xưởng | Kết nối HTTPS và WebSocket qua DDNS; mở đường dẫn file theo gốc cấu hình trên máy, không tải file lớn qua API |

- File database SQLite nằm trong shared folder riêng, không nằm trong `SanXuat`, và phải bị loại khỏi ShareSync cùng mọi bản sao của nó. File WAL và SHM đang mở không được để bất kỳ công cụ đồng bộ nào chạm vào.
- PrintWork không kiểm tra và không hiển thị trạng thái sync tới DS918+; phần đó ngoài boundary.

## Ứng dụng desktop

Hai ứng dụng portable, C++ với Qt 5.15 Widgets, không nhúng Chromium. Qt 5.15 là bản cuối còn hỗ trợ Windows 7, máy xưởng đang chạy Windows 7.

- PrintWork Office cho điều phối viên và quản lý sản xuất: một trang liên tục, thêm nhiều file cùng lúc, mỗi file thành component, gán hàng loạt rồi chỉnh riêng, tự lưu Draft, phát hành chủ động, highlight lỗi tại field.
- PrintWork Workshop cho nhân viên in: hiển thị lệnh theo máy của mình, xếp lệnh chưa Done theo hạn giao, mở đường dẫn file theo gốc cấu hình trên máy, có indicator kết nối, và hàng đợi command idempotent khi mất mạng.
- Cả hai cho phép export, import, reset settings; không export credential, session, dữ liệu nghiệp vụ hay cache.

## Database và archive

- SQLite là database vận hành trên DS923+, không lưu binary file in, chỉ path, metadata và business data. Ghi tuần tự qua một luồng ghi duy nhất trong tiến trình server, có timeout chờ khóa và trả lỗi tường minh khi bận.
- Archive là gói ZIP gồm `archive.sqlite` riêng, `manifest.json`, checksum SHA-256; không chứa binary ảnh mặc định.
- Archive do điều phối viên hoặc quản lý sản xuất chọn cutoff; chỉ order Done hoặc Đã hủy không còn thay đổi mới đủ điều kiện.
- Database vận hành giữ ArchiveCatalog nhỏ để tìm nhanh và mở archive mà không phải giải nén mọi gói.
- Cắt dữ liệu là đánh dấu `archived_batch_id`, không xóa cứng. Chỉ đánh dấu sau khi tạo gói, kiểm row count, mở thử, xác minh checksum và ghi location.
- Phải có lịch sao lưu bằng lệnh `.backup` ra một folder khác cũng bị loại khỏi sync, và đã thử phục hồi, trước khi coi database là nơi lưu thật.

## Dashboard

- Dashboard thuộc PrintWork tại trụ sở; app xưởng không có analytics.
- Tổng hợp m², máy, vật liệu từ OrderComponent; đếm lệnh theo ProductionOrder distinct.
- Bốn date basis, mỗi basis map đúng một field, không fallback; field null vào bucket riêng: ngày nhận lệnh, ngày phát lệnh (`published_at`), ngày giao file, ngày hoàn thành lệnh (`completed_at`).
- Bỏ basis "ngày hoàn thành file" vì component không còn trạng thái riêng nên không có mốc đó.
- Export XLSX hoặc CSV một dòng mỗi component, dùng cùng quy tắc làm tròn một lần như màn hình.
- Báo cáo tháng nhóm theo nhân viên phụ trách, nguồn là `status_events` lần vào Done, export CSV và XLSX; dùng làm số liệu tính lương nhưng PrintWork không tính lương.

## Ngoài scope

- Đọc metadata từ file: pixel dimension, resolution, extracted so với declared.
- m² thực tế, hư hao, waste attribution.
- RIP, PRN/TPF lineage, log ingestion từ PrintExp hoặc PMS, machine-side audit.
- AI, RAG, gợi ý merge/split, raster placement.
- Payroll, chấm công, tính lương, anti-fraud, evidence chain. Export số liệu tháng cho lương nằm trong phạm vi, phần tính lương thì không.
- Timeline, queue, chen đơn, scheduler, nhiều nhân viên cho một job.
- Theo dõi thao tác RIP thủ công; nhân viên in vẫn tự merge file ngoài hệ thống.

## Quyết định còn mở

1. Giá trị mặc định của danh sách đuôi file cho phép, hiện là TIF, TIFF, PNG, JPG, và ai được đổi danh sách đó.
2. Thời gian giữ bản sao lưu dữ liệu vận hành.
3. Phạm vi dashboard; báo cáo tháng đã chốt dùng cho tính lương.
4. Archive Viewer.
5. Cập nhật phiên bản ứng dụng.
6. FQDN và chứng chỉ cho hostname riêng của PrintWork, nếu tách khỏi hostname DSM.

## Chú giải thuật ngữ

- **ProductionOrder**: lệnh sản xuất do điều phối viên phát hành.
- **OrderComponent**: một file output trong lệnh, gắn machine, material và dimension.
- **bản giao**: một lần snapshot lệnh đã phát hành được đẩy tới máy của nhân viên in.
- **revision**: số nguyên tăng mỗi lần phát hành hoặc sửa nội dung sau phát hành.
- **m² lý thuyết**: diện tích từ dimension chuẩn hóa nhân số lượng, không phải m² tiêu thụ thực tế.
- **post-print**: công đoạn sau in như cán màng, bế.
- **reason**: lý do bắt buộc khi đổi trạng thái theo quy tắc role.
- **append-only**: chỉ thêm, không sửa và không xóa cứng bản ghi cũ.
- **Draft**: trạng thái của order chưa có `published_at`.
- **Published**: order đã có `published_at`, không phải một trạng thái trong ba trạng thái.
