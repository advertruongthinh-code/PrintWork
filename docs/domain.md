---
source:
  - server/src/domain.rs
  - server/src/routes/**
  - server/migrations/**
  - client/src/PrintWork.Core/Contracts/**
---
# Domain PrintWork

PrintWork là hệ thống quản lý lệnh sản xuất cho hoạt động in (tiếp nhận tệp từ Dropzone, điều phối máy in/vật liệu/gia công, đồng bộ tệp hai NAS, cập nhật tiến độ xưởng thời gian thực, chốt báo cáo tháng và thống kê sản lượng). Domain chốt ngày 2026-10-28, cập nhật ngày 2026-10-29 sau phiên brainstorm: mỗi lệnh một file, kích thước nhập tay, ba trạng thái, xóa trực tiếp, báo cáo tháng có mốc chốt.

## Người dùng và quyền

| Vai trò | Việc chính |
| --- | --- |
| Điều phối viên | Tạo, phát hành, sửa lệnh; đổi trạng thái; chốt báo cáo; xóa lệnh |
| Quản lý sản xuất | Sửa và đổi trạng thái, được bỏ qua nhập lý do; chốt báo cáo; xóa lệnh |
| Nhân viên in | Xem lệnh ở xưởng, mở đường dẫn file, đổi trạng thái |

Xác thực bằng tài khoản domain trên NAS qua Kerberos. Role lấy từ bảng ánh xạ `role-mapping.json` theo `objectSid` của tài khoản và của các nhóm mà tài khoản thuộc về (kể cả nhóm lồng nhau). Không còn dựa vào OU. Mô tả đầy đủ ở mục [Phân vai trò theo SID](#phân-vai-trò-theo-sid).

Role được tính một lần lúc đăng nhập và giữ cố định trong phiên (8 đến 12 giờ) tới khi phiên hết hạn hoặc bị thu hồi. Đổi nhóm trong AD không có hiệu lực ngay; muốn cắt quyền tức thì thì Quản lý dùng `Thu hồi phiên`, hoặc đổi bảng ánh xạ: lưu trong PrintWork thì chỉ người bị đổi quyền phải đăng nhập lại, còn đổi tệp rồi khởi động lại container thì mọi phiên cũ bị thu hồi (hiện làm tay, Deployer sẽ tự làm). LDAP lỗi lúc đăng nhập thì từ chối đăng nhập.

Điều phối viên và nhân viên in phải chọn lý do khi đổi trạng thái rời Done hoặc sang Đã hủy. Quản lý sản xuất không phải nhập; hệ thống ghi `Quản lý sản xuất - <display_name>`. `display_name` lấy tại thời điểm tạo event và không cập nhật lại.

## Phân vai trò theo SID

- Bảng ánh xạ là tệp `role-mapping.json` trong thư mục dữ liệu của server (cạnh SQLite). Mỗi mục có `sid`, `kind` (`group` hoặc `user`), `role` (`manager`, `coordinator`, `operator`) và `display_name_snapshot` (chỉ để người đọc). Mỗi `sid` chỉ xuất hiện một lần và bảng phải có ít nhất một `manager`.
- Lúc đăng nhập, server lấy `objectSid` của tài khoản cùng `tokenGroups` (đã gồm nhóm lồng nhau) và đối chiếu với bảng. Nhiều mục cùng một role là hợp lệ. Hai role khác nhau cho cùng một tài khoản thì từ chối với `ad_role_conflict` (403); không mục nào khớp thì từ chối với `ad_role_unmapped` (403). Không có role mặc định.
- Server nạp tệp một lần lúc khởi động. Tệp mất hoặc hỏng thì mọi đăng nhập đúng thông tin bị từ chối (503 `ad_unavailable`) trong khi `/api/health` vẫn trả 200 với `role_mapping.loaded = false`. Sửa tay tệp không có hiệu lực cho tới khi khởi động lại container. Quản lý sản xuất có thể xem và cập nhật bảng ánh xạ qua `GET/PUT /api/admin/role-mapping` (chỉ qua `office_lan`, thiết kế chi tiết tại [Client v2 WebUI](designs/printwork-client-v2-webui.md)). Khi PUT gặp tệp đã sửa tay mà chưa nạp (lệch bản RAM đang hiệu lực) thì trả `409 role_mapping_drift`, không ghi; khởi động lại container để nạp bản trên đĩa. PUT chỉ nhận phiên đăng nhập trong vòng `15` phút; phiên cũ hơn bị thu hồi và trả `401 session_revoked` để Quản lý đăng nhập lại, nhờ đó Server đọc lại nhóm AD (người vừa bị gỡ khỏi nhóm Quản lý không tự cấp lại quyền bằng phiên cũ).
- Mỗi phiên lưu mã băm của bảng đang nạp. Mã băm khác, thiếu, hoặc bảng chưa nạp được thì phiên bị thu hồi ở request kế tiếp (`session_revoked`). Lần nâng cấp đầu tiên lên bản có cơ chế này thu hồi mọi phiên cũ một lần; người dùng đăng nhập lại.
- Quản lý lưu bảng qua `PUT /api/admin/role-mapping` thì chỉ người bị đổi quyền phải đăng nhập lại (chủ dự án duyệt ngày 2026-12-26). Trong chính giao dịch lưu, server tính lại vai trò của từng phiên đang mở theo bảng mới, từ danh sách SID đã lưu lúc đăng nhập. Phiên được giữ và chuyển sang mã băm mới khi nó thuộc bảng ngay trước đó và vai trò tính lại đúng bằng vai trò đang có; người đang lưu cũng theo quy tắc này. Phiên đổi vai trò, mất ánh xạ, xung đột, thiếu hoặc hỏng danh sách SID, hoặc mang mã băm khác thì bị thu hồi ngay. Sửa tay tệp rồi khởi động lại container, hoặc nâng cấp bằng Deployer có đổi bảng, vẫn thu hồi mọi phiên.
- Mã băm là SHA-256 của dạng chuẩn hóa (JSON gọn, các mục sắp theo `sid`, bỏ `updated_utc` và `display_name_snapshot`), nên đổi tên hiển thị không làm thu hồi phiên. Vector kiểm chứng dùng chung ở `server/tests/fixtures/role_mapping_vectors.json`.
- Mỗi phiên bị thu hồi do đổi bảng ghi một dòng `admin_audit_log` với `actor_username` bắt đầu bằng `system:` (ví dụ `system:role-mapping-change`). Cột `network_zone` là bắt buộc nên các dòng `system:` ghi `office_lan` theo quy ước; giá trị này không phản ánh nguồn thật của thao tác.
- Không gán nhóm quá rộng (ví dụ Domain Users, Authenticated Users): cả domain sẽ vào được PrintWork. Khi triển khai Client v2 (ADR #128), Server chặn thêm mới hoặc đổi vai trò của SID rộng (tập `RoleMappingValidator.IsBroad`) bằng `400 validation_failed`; mục SID rộng đã có trong bản đang hiệu lực được giữ để PUT chỉ đổi nhãn không bị chặn. Deployer cảnh báo nhóm rộng.

Khi chưa có Deployer, chủ dự án tạo tay `role-mapping.json` (ví dụ dưới đây dùng SID giả) rồi khởi động lại container `printwork-server`:

```json
{
  "schema_version": 1,
  "updated_utc": "2026-11-29T00:00:00Z",
  "entries": [
    { "sid": "S-1-5-21-1111111111-2222222222-3333333333-1105", "kind": "group", "role": "manager", "display_name_snapshot": "Administration Dept." },
    { "sid": "S-1-5-21-1111111111-2222222222-3333333333-1106", "kind": "group", "role": "coordinator", "display_name_snapshot": "Office Dept." },
    { "sid": "S-1-5-21-1111111111-2222222222-3333333333-1107", "kind": "group", "role": "operator", "display_name_snapshot": "Production Dept." }
  ]
}
```

Lấy `objectSid` trên DS923+ bằng SSH (cần `sudo`, và PATH của SSH không có `/usr/local/bin` nên dùng đường dẫn tuyệt đối): `sudo /usr/local/bin/ldbsearch -H /var/packages/DirectoryServerForWindowsDomain/var/private/sam.ldb "(sAMAccountName=<tên>)" objectSid`. Với nhóm, `samba-tool group list` liệt kê tên nhóm rồi dùng cùng lệnh `ldbsearch`.

## Lệnh sản xuất

- Mỗi lệnh có khách hàng, đúng một nhân viên phụ trách, ngày nhận, chiều dài, chiều rộng, số lượng, máy in, vật liệu và các post-process. Lệnh đã phát hành có đúng một file xuất in; lệnh nháp có thể chưa có file, và chưa phát hành được cho tới khi có file.
- Khi tạo lệnh, số lượng, máy in và vật liệu mở sẵn, không phải nhập chiều dài và chiều rộng trước (chủ dự án chốt 2026-12-26).
- Database lưu chiều dài và chiều rộng bằng mm; diện tích lưu bằng m², tính bằng `dài × rộng × số lượng / 1 000 000`, làm tròn 6 chữ số.
- Mỗi lệnh lưu hai đơn vị hiển thị riêng: một cho dài rộng (mm, cm, m) và một cho diện tích (mm², cm², m²).
- Máy in có chiều rộng tối đa; chiều dài không giới hạn vì dùng cuộn. Điều kiện vừa khổ là `min(dài, rộng) <= chiều rộng tối đa`, vì file xoay được.
- Chọn máy in thì chỉ hiện vật liệu máy đó in được; chọn vật liệu không lọc máy in, mọi máy in đang dùng vẫn hiện. Đổi sang máy in không in được vật liệu đang chọn thì vật liệu để trống và người dùng chọn lại, không tự thay loại khác (chủ dự án chốt 2026-12-26). Đổi kích thước làm máy in không còn vừa khổ thì báo lỗi tại field.
- Post-process là danh mục riêng, một lệnh chọn được nhiều mục.
- Không có component; mỗi lệnh một file. Không tách kích thước từ tên file, không đọc metadata.
- PrintWork không đọc nội dung hay metadata bên trong file (pixel, độ phân giải, dung lượng) để điền thông số đơn, nhưng theo dõi sự tồn tại của file trên thư mục `SanXuat` do từng máy cấu hình và tiếp nhận file từ Dropzone (riêng ảnh xem trước JPEG `<= 320 px` do sidecar cô lập tạo theo mục [Ảnh xem trước (Đợt 3)](#ảnh-xem-trước-đợt-3) bên dưới). Đường dẫn lưu tương đối so với gốc `SanXuat` (Văn phòng: `\\10.0.0.10\SanXuat`; Xưởng: `\\192.168.1.10\SanXuat`).
- Quy tắc đường dẫn phân biệt theo nguồn: tệp nguồn trước phát hành từ Dropzone (`XuatFile`), đường dẫn tương đối nhập tay theo allowlist hiện có, và kết quả do Server tạo sau phát hành (`SanXuat/<YYYY-MM-DD>/<file>`). Quy tắc kiểm tra phía Server hiện tại giữ nguyên (tương đối, không chứa `..`, đuôi file thuộc allowlist; nguồn Dropzone 1 đến 10 đoạn, đường dẫn nhập tay 2 đến 6 đoạn, kết quả do Server tạo luôn là ngày và tên tệp dưới `SanXuat`); nếu cần thay đổi chính sách nhận đường dẫn sẽ trình riêng.
- Phát hành bị chặn khi thiếu đường dẫn, chiều dài, chiều rộng hoặc số lượng; lỗi hiện tại field.
- Phát hành ghi `published_at`; không có revision, mỗi lệnh chỉ phát hành một lần.

### Thời điểm giao dự kiến (`expected_delivery_at`)

- Mỗi lệnh có thêm trường tùy chọn `expected_delivery_at`: mốc giao dự kiến, lưu là số nguyên giây Unix (UTC) hoặc `NULL` khi chưa đặt. Cột `orders.expected_delivery_at` có chỉ mục riêng cho các dòng khác `NULL`.
- Client và server quy đổi thống nhất theo múi giờ `Asia/Ho_Chi_Minh` (UTC+7). Giao diện hiển thị giờ 12h `AM/PM` (`dd/MM/yyyy hh:mm tt`); xuất Excel dùng cùng định dạng, để trống khi `NULL`.
- Bất biến: ngày theo giờ Việt Nam của `expected_delivery_at` phải lớn hơn hoặc bằng `received_date`. Tạo hoặc sửa vi phạm thì server trả `400 validation_failed`. Sửa `received_date` lùi tới sau hạn giao hiện có (mà không đồng thời sửa hoặc xóa hạn giao) cũng bị `400`.
- Sửa lệnh (`PATCH`, và sửa loạt): bỏ qua trường nghĩa là giữ nguyên; gửi `null` là xóa hạn giao. Sau phát hành, đổi hạn giao tính là sửa nội dung nên bắt buộc lý do như mọi sửa khác (trừ quản lý).
- Cảnh báo quá hạn chỉ áp dụng cho lệnh ở trạng thái `pending`; lệnh Hoàn thành hoặc Đã hủy không bị tô quá hạn. Nhân bản lệnh không chép hạn giao.

## Trạng thái

- Ba trạng thái: Chưa hoàn thành, Hoàn thành, Đã hủy. Nháp là Chưa hoàn thành nhưng chưa có `published_at`, không phải trạng thái riêng.
- Lệnh nháp do nhân viên văn phòng tạo thì hệ thống điền chính người đó vào người phụ trách và không sửa được.
- Nháp sang Đã hủy: nhân viên văn phòng, không cần lý do.
- Chưa hoàn thành đã phát hành sang Hoàn thành: nhân viên in không cần lý do; role khác cần lý do, trừ quản lý.
- Hoàn thành về Chưa hoàn thành: nhân viên văn phòng, bắt buộc lý do, trừ quản lý.
- Chưa hoàn thành hoặc Hoàn thành sang Đã hủy: nhân viên văn phòng, bắt buộc lý do, trừ quản lý.
- Đã hủy là dead end: không chuyển đi đâu, không sửa, chỉ xóa. Lệnh chưa hủy được xóa thẳng khi client gửi `cancel_first`, xem mục Xóa lệnh.

Khi triển khai #43, mỗi lần thật sự chuyển sang Hoàn thành, server ghi đè **Thời điểm hoàn thành** (`done_at`). Khi mở lại hoặc hủy, giữ mốc để tra cứu. Lệnh đang Hoàn thành mới được sửa mốc theo quyền, lý do và quy tắc chốt tháng. UI và Excel dùng ngày giờ 12h AM/PM theo giờ Việt Nam. Chi tiết và các quy tắc mới cho Danh mục, Thống kê và Lịch Tuần nằm trong [phụ lục S7–S8 đã duyệt](designs/printwork-v1x-catalog-and-order-statistics.md).

## Sửa lệnh và version

- Nháp: sửa mọi trường trừ người phụ trách; không bắt lý do, không tạo version.
- Đã phát hành và Chưa hoàn thành: sửa mọi trường, bắt buộc lý do, trừ quản lý; mỗi lần sửa ghi vào `order_events` cả nội dung trước và sau.
- Hoàn thành: phải Mở lại trước rồi mới sửa; riêng Thời điểm hoàn thành sửa được ngay như trên.
- Vật liệu khi sửa một lệnh (`PATCH`): không gửi `material_id` nghĩa là giữ nguyên; gửi `null` là để trống, chỉ dùng được trên nháp, kể cả khi máy in của nháp đã ngừng dùng (kích thước mới gửi kèm vẫn phải vừa khổ). Lệnh đã phát hành luôn phải có vật liệu; nháp thiếu vật liệu không phát hành được.
- Đổi máy in trên lệnh đã phát hành (`change-printer`) có thể gửi kèm `material_id` để đổi cả hai trong một lần: server chỉ kiểm cặp mới, ghi một sự kiện `printer_changed` nêu cả hai thay đổi, mở một đợt giao và báo xưởng như đổi máy in. Đổi máy in hàng loạt không nhận vật liệu. Chỉ đổi vật liệu mà giữ máy in thì sửa bằng `PATCH`; `change-printer` từ chối (`400 validation_failed`).
- Nháp giữ nguyên cặp máy in và vật liệu đã lưu thì sửa được trường khác, kể cả khi máy in hoặc vật liệu đó đã ngừng dùng hay không còn tương thích; khổ in vẫn được kiểm. Chọn cặp khác và phát hành vẫn đòi máy in, vật liệu còn dùng và tương thích.
- Tên khách tối đa 200 ký tự, ghi chú tối đa 2.000 ký tự (đếm sau khi bỏ khoảng trắng hai đầu), khi tạo, sửa, nhân bản, một lệnh hay hàng loạt; dài hơn thì server từ chối bằng `validation_failed` (mã 400; nhân bản hoặc sửa ghi chú hàng loạt thì báo ở từng lệnh lỗi). Khi sửa một lệnh chỉ kiểm trường có nội dung thay đổi, nên lệnh lưu chữ dài hơn từ trước vẫn sửa được trường khác. Nhân bản lệnh có chữ dài hơn mức này thì phải rút ngắn trước: lệnh Hoàn thành phải Mở lại mới sửa được, lệnh Đã hủy không sửa được nên không nhân bản được; lệnh Đã hủy khác vẫn nhân bản bình thường.
- Đã hủy: không sửa.

## Xóa lệnh

- Lệnh nháp chưa phát hành (`v0`, `file_version = 0`, `published_at IS NULL`): Quản lý sản xuất hoặc Điều phối viên có thể xóa trực tiếp (`DELETE /api/orders/{id}?expected_revision=N`) mà không cần lý do. Hệ thống xóa cứng khỏi `orders` (giải phóng tệp Dropzone đang gắn nếu có), giữ nguyên `order_sequences`, ghi nhật ký `deletion_audit_log` (ảnh chụp JSON chi tiết lệnh, `reason = NULL`) và phát sự kiện `order_deleted` chỉ tới Văn phòng.
- Lệnh đã phát hành ở cả ba trạng thái (lệnh chưa hủy cần `cancel_first`, xem dòng dưới): chỉ nhân viên văn phòng xóa được, một lệnh hoặc hàng loạt; nhân viên in không có quyền; bắt buộc lý do, trừ quản lý. Nháp đã hủy cũng xóa theo đường này; nháp chưa hủy bị từ chối và dùng đường xóa nháp ở trên.
- Trường `cancel_first` trong thân yêu cầu của `POST /api/orders/{id}/soft-delete` và `/api/orders/batch/soft-delete`, một giá trị cho cả lượt gọi. `true`: xóa được cả lệnh chưa hủy theo các dòng dưới. Thiếu hoặc `false` (client 0.8.0 chưa cập nhật): chỉ xóa lệnh đã hủy, lệnh khác trả `422 order_immutable_in_status` và giữ nguyên.
- Xóa lệnh chưa hủy thì hệ thống hủy trước rồi xóa trong cùng một bước: nhật ký có đủ `cancelled` và `soft_deleted` cùng lý do, `revision` tăng 2 (lệnh đã hủy sẵn tăng 1), tệp PrintWork đã đưa vào `SanXuat` được chuyển vào thùng rác như khi hủy, trừ tệp lệnh khác còn dùng.
- Thẻ lệnh biến khỏi màn hình xưởng, nhân viên in phụ trách nhận cảnh báo "Lệnh đã bị hủy". Máy mất kết nối mà PrintWork vẫn mở nhận cảnh báo đó khi nối lại, dù lệnh đã xóa; cảnh báo thay tệp, đổi máy in và mở lại của lệnh đã xóa thì không gửi lại. Văn phòng nối lại còn nhận cả cảnh báo xung đột hoàn thành lúc mất mạng của lệnh đã xóa. Lệnh đã hủy từ trước rồi mới xóa thì không báo thêm lần nữa.
- Nhân viên in bấm Hoàn thành lúc mất mạng cho lệnh vừa bị xóa: server trả xung đột `409 offline_complete_conflict`, lệnh vẫn là đã xóa và máy xưởng không gửi lại.
- Không có chức năng khôi phục lệnh đã xóa. Dữ liệu và nhật ký của lệnh vẫn nằm trong database để tra cứu.
- Báo cáo tháng đã chốt giữ nguyên ảnh chụp và được đánh dấu có thay đổi sau chốt; tháng chưa chốt không còn tính lệnh đã xóa.

## Đóng sổ

- Quản lý và điều phối viên chọn khoảng tháng A đến B và đóng gói dữ liệu ra khỏi database chính.
- Gói là ZIP chứa `archive.sqlite`, `manifest.json` và checksum SHA-256 của `archive.sqlite`, lưu trong `Setup/PrintWork/backup/archive/`.
- Chỉ xóa dòng khỏi database chính sau khi gói được tạo và kiểm row count, checksum; lỗi giữa đường thì không xóa.
- Shell văn phòng mở gói để xem read-only: danh sách lệnh, chi tiết, sự kiện. Không sửa, không xóa.
- Gói không chứa file in, keytab hay ảnh.

## Báo cáo tháng

- Báo cáo tháng là ảnh chụp các lệnh Hoàn thành theo `done_at`; không đổi trạng thái lệnh.
- Tự chốt tháng là công tắc trong phần mềm, mặc định tắt, chỉ Quản lý sản xuất bật hoặc tắt. Khi bật, máy chủ tự chốt tháng trước lúc 23:59 ngày 1 (giờ Việt Nam) nếu tháng đó chưa được chốt và có lệnh Hoàn thành. Bật giữa tháng, hoặc máy chủ tắt đúng lúc đó, thì tháng trước được chốt ngay ở lượt kiểm kế tiếp (30 giây một lượt); không chốt lùi các tháng cũ hơn. Tắt công tắc thì máy chủ ngừng tự chốt, bản đã chốt giữ nguyên.
- Tháng được coi là đã chốt khi có bản chốt tạo từ lúc tháng kết thúc trở đi. Văn phòng chốt sớm khi tháng chưa hết thì máy chủ vẫn chốt thêm một bản đầy đủ mang số phiên bản kế tiếp, bản chốt sớm giữ nguyên. Văn phòng chốt thêm bản mới lúc nào cũng được, bản cũ giữ nguyên.
- Đồng hồ NAS chạy nhanh sang tháng sau có thể làm tháng đang chạy bị tự chốt sớm; khi đó văn phòng chốt thêm một bản bằng tay.
- Mỗi bản chốt ghi ngày giờ tạo, người tạo và loại: `auto` hoặc `manual`. Tệp xuất XLSX và CSV không ghi các thông tin này; xem ở `Lịch sử chốt tháng` (chủ dự án chốt 2026-12-26). Bản `auto` do máy chủ tự chốt, người tạo ghi `Hệ thống` và không có vùng mạng. Mọi bản sửa đều do người chốt nên là `manual`.
- Mỗi bản chốt đếm số lệnh đã thay đổi sau khi chốt: hoàn thành thêm vào tháng đó, mở lại, hủy, xóa mềm, hoặc sửa thời điểm hoàn thành vào, ra hay trong tháng đó. Một lệnh đổi nhiều lần tính một. Lệnh đổi rồi trả lại như cũ, hoặc bị xóa sau đó, vẫn tính. Lệnh đã mở lại từ trước khi chốt rồi mới bị hủy thì không tính, vì bản chốt không có lệnh đó. Bản chốt đã có thay đổi từ trước Migration `0010` không có số này, chỉ báo có thay đổi.
- Có hai chế độ xem: lịch sử gồm mọi version của lệnh kèm lý do và người sửa; hiện tại chỉ dữ liệu mới nhất.
- Xuất số liệu thủ công chọn khoảng ngày A đến B, không đổi trạng thái, cũng có hai chế độ xem.
- Định dạng CSV UTF-8 có BOM và XLSX, mở được bằng LibreOffice.
- Bảng hiện hành của tháng hiện phiên bản tệp (`file_version`) và thời điểm giao dự kiến (`expected_delivery_at`) lấy từ lệnh hiện tại; các bản đã chốt giữ nguyên dữ liệu lúc chốt và không lưu hai giá trị này. Tệp Excel của bản đã chốt lấy hai cột này, ngày nhận và ghi chú từ lệnh tại lúc xuất.
- Mỗi dòng báo cáo đã chốt đóng băng thêm `post_process_names`: tên các gia công của lệnh tại thời điểm chốt, sắp theo tên và nối bằng `, ` (rỗng nếu không có). Migration `0007` điền ngược giá trị này cho các dòng cũ từ tên danh mục hiện có.
- Kiểm tra lệch sau chốt so sánh theo định danh bất biến (máy in, vật liệu, tập gia công, kích thước, số lượng, diện tích), không so tên hiển thị, nên đổi tên danh mục không gây báo lệch giả.
- Mẫu xuất Excel (tên, màn, bộ lọc, phạm vi thời gian, cách xếp, danh sách cột) lưu trên máy chủ theo tài khoản, tối đa 50 mẫu mỗi tài khoản. Quản lý sản xuất và Điều phối viên đọc, lưu và xóa mẫu của chính mình ở máy nào cũng được, không thấy mẫu của người khác; nhân viên in không có quyền. Mẫu đi theo tên đăng nhập, nên cấp lại một tên cũ cho người mới thì người đó thấy các mẫu cũ. Máy chủ chỉ kiểm hình dạng và độ dài của mẫu, không kiểm cột hay phạm vi có tồn tại hay không.
- Cột bắt buộc của tệp xuất theo mẫu: Lệnh sản xuất có Mã lệnh, Khách hàng, Trạng thái; Báo cáo tháng, gồm cả bản đã chốt, có Mã lệnh, Khách hàng, Nhân viên in, Diện tích, Thời điểm hoàn thành. Yêu cầu xuất thiếu cột bắt buộc thì bị từ chối, riêng bản đã chốt máy chủ cũng kiểm. Mẫu xuất thiếu các cột này vẫn lưu được. Bản đã chốt không gửi cột thì tệp có đủ cột.
- Tệp Excel của tháng đã chốt luôn có đủ mọi lệnh của bản chốt, không lọc bớt dòng.
- Tệp Excel do server hoặc máy trạm xuất: chữ dài quá mức của một ô Excel (32.767 đơn vị UTF-16) bị cắt trong tệp, dữ liệu gốc không đổi.
- PrintWork xuất số liệu, không tính lương. Lương do quản lý tính dựa trên nhiều nguồn.

## Lý do

- Ba danh mục: lý do đổi trạng thái, lý do sửa lệnh, lý do xóa.
- PrintWork có seed mặc định nhà máy; quản lý sản xuất thêm, sửa, ẩn, đổi thứ tự và khôi phục mặc định.
- Một widget dùng chung: combo, mục "Khác" ở cuối, chọn thì hiện ô nhập tay.
- Event lưu cả mã và nhãn tại thời điểm dùng, để sửa danh mục sau không làm đổi lịch sử.
- Kiểm tra phía server cho mọi thao tác có lý do, cả endpoint đơn lẻ và `/api/orders/batch/*` (dùng chung một hàm `validate_reason`):
  - `manager_override` chỉ dành cho vai trò Quản lý sản xuất; vai trò khác gửi mã này nhận `403 forbidden_role`. Quản lý không gửi mã thì hệ thống tự ghi `manager_override`.
  - Mã `custom` bắt buộc có `reason_text` với ít nhất 5 ký tự chữ hoặc số sau khi cắt khoảng trắng đầu cuối; chuỗi chỉ gồm dấu câu như `.....` bị `400 validation_failed`.
  - Mỗi thao tác chỉ nhận nhóm mã của nó (cộng `custom` và `manager_override`): sửa lệnh (`customer_file_updated`, `print_defect_reprint`, `printer_maintenance_switch`, `printer_load_balance`, `data_entry_correction`), thay tệp (`customer_file_updated`, `print_defect_reprint`, `data_entry_correction`), đổi máy in (`printer_maintenance_switch`, `printer_load_balance`, `data_entry_correction`), hoàn thành (`late_completion_cover`, `data_entry_correction`), mở lại (`print_defect_reprint`, `customer_file_updated`, `data_entry_correction`), hủy và xóa lệnh (`customer_cancelled`, `duplicate_order`, `data_entry_correction`). Mã sai nhóm trả `400 validation_failed`.

## Danh mục máy in, vật liệu và gia công

- Ba danh mục quan hệ (`printers`, `materials`, `post-processes`) hỗ trợ CRUD và gán vật liệu máy in. Theo ADR #128 (triển khai từ Client v2 Lát 0), cả Điều phối viên và Quản lý sản xuất đều được tạo, sửa, xóa danh mục và gán vật liệu máy in (giữ kiểm tra phiên bản và quy tắc xóa thông minh); Nhân viên in không có quyền ghi. Quản lý phiên hệ thống và `GET/PUT /api/admin/role-mapping` vẫn chỉ dành cho Quản lý sản xuất.
- Xóa thông minh (`DELETE`, chạy trong một giao dịch `BEGIN IMMEDIATE`): nếu mục chưa được dùng ở `orders`, `printer_materials` hoặc `order_post_processes` thì xóa hẳn và trả `200 {"action":"hard_deleted","id":...}`; nếu đã được dùng thì chỉ đặt `active = 0` (ẩn khỏi lựa chọn mới, lệnh cũ giữ nguyên) và trả `200 {"action":"archived","id":...}`.
- Khôi phục: `PATCH` với `{"active": true}` đưa mục đã ẩn về trạng thái dùng được.
- Mỗi lần xóa, ẩn hoặc khôi phục server phát sự kiện SSE `catalog.updated` để client tải lại danh mục.
- Đổi tên một mục danh mục tự phản ánh trên mọi lệnh chưa chốt (liên kết theo `id`); báo cáo tháng đã chốt giữ tên tại thời điểm chốt.

## Giao lệnh tới máy xưởng

- Mỗi máy client tự gửi định danh máy (`X-PrintWork-Device-Id`, lấy mặc định từ tên máy Windows) khi đăng nhập và đồng bộ; không yêu cầu nhân viên nhập khóa thiết bị hay mã thiết bị thủ công. Server bảo vệ tài khoản AD bằng giới hạn tần suất hai tầng trên RAM (`5` lần sai/tài khoản trong `15` phút và `20` lần sai/IP trong `15` phút).
- Bản giao đi tới mọi máy đang hoạt động của nhân viên phụ trách. Máy đang hoạt động là máy còn phiên đăng nhập của người đó (phiên 12 giờ, gồm cả máy đã tắt trong ca). Máy đăng nhập sau tự nhận các lệnh đang chờ in. Mỗi đợt giao ghi mốc cho tối đa 8 máy. Chưa có máy nào đăng nhập thì Văn phòng thấy `Chờ máy xưởng` (`waiting_device`).
- Ba mốc, ghi riêng cho từng máy: đã gửi, đã nhận, đã xem. Đã nhận là client xác nhận tự động; đã xem là khi nhân viên mở chi tiết. Hai máy mà mới một máy nhận thì hiện `Đã nhận (máy) 1/2`; `Đã xem` chỉ cần một máy mở chi tiết.
- Trên lệnh đã phát hành, thay tệp, đổi máy in, mở lại, đổi thợ hoặc sửa thông số in mở một **đợt giao** mới; dấu của đợt trước không còn tính. Sửa khách hàng, ngày nhận, ngày giao dự kiến hoặc ghi chú giữ nguyên đợt giao và dấu xem. Hoàn thành không đóng đợt hiện hành.
- Đã nhận không phải bằng chứng người đã thấy; giao diện phải ghi rõ đây là trạng thái máy.
- Kênh đẩy là `Auto (SSE <-> WebSocket)`, nhịp giữ kết nối và Ping `25` giây để phân biệt máy offline với kết nối bị cắt, tín hiệu tới trong `<= 5` giây khi ổn định. Khi cả hai kênh đẩy lỗi, máy hỏi lại danh sách mỗi `15` giây; không dùng long-poll.
- Máy offline thì lệnh chưa gửi nằm trong hàng đợi trên chính máy xưởng và được gửi bù khi nối lại (sau khi phiên bị thu hồi thì máy đăng nhập lại rồi gửi tiếp). Mỗi ack giao lệnh idempotent trực tiếp theo cặp `(delivery_id, milestone)`, không cần command ID vì `delivery_id` là mã duy nhất theo lệnh, đợt giao và máy. Dấu đã nhận không lưu trên máy: nối lại thì máy tự gửi theo trạng thái Server trả. Dấu đã xem được lưu bền; gửi bù thì giờ xem là giờ máy chủ nhận được, kèm chữ `gửi bù`. Lỗi gửi dấu không chặn thao tác Hoàn thành. Server không đếm được hàng đợi này.
- Hợp đồng đầy đủ và điều kiện kiểm thử nằm trong [thiết kế giao lệnh ba mốc](designs/printwork-v1x-delivery-milestones.md) (ADR #211, duyệt ngày 2026-12-25).
- **Theo dõi đồng bộ file tại xưởng (Observer):** Client máy xưởng cấu hình đường dẫn thư mục gốc `SanXuat` trên NAS xưởng (`WorkshopUncRoot`, ví dụ `\\192.168.1.10\SanXuat`) và dùng một `FileSystemWatcher` đệ quy (vì Server lưu tệp theo ngày `YYYY-MM-DD/`, còn đường dẫn thủ công cũng tính từ gốc `SanXuat`) kết hợp kiểm tra dự phòng khi nhận lệnh, sau khi nối lại SMB và định kỳ mỗi 30 giây chỉ khi watcher hoặc gốc đang lỗi (bỏ qua file tạm `rsync`) để biết file in từ DS923+ đã đồng bộ về DS918+ hay chưa, hiển thị trạng thái `Chờ đồng bộ về DS918+` hoặc `File đã sẵn sàng`. Trên Client v2, việc theo dõi này giao cho `WorkshopDeliveryService` trong `PrintWork.Core`.

## Tiếp nhận file thiết kế (Dropzone)

- Nhân viên thiết kế không có vai trò đăng nhập trong PrintWork và không có quyền ghi trực tiếp vào `SanXuat`, nhằm tách hoàn toàn khỏi khâu điều phối lệnh sản xuất.
- Thiết kế đặt file xuất in vào chia sẻ SMB `XuatFile` trên `DS923+` và tự quản lý, tự dọn dẹp thư mục này. PrintWork **không bao giờ xóa file gốc trong `XuatFile`**.
- Quản lý và Điều phối viên duyệt trên SMB rồi **kéo thả nhiều file cùng lúc** vào ngăn Dropzone hoặc **nhấn để mở hộp thoại chọn nhiều file** từ `XuatFile` (hỗ trợ UNC lẫn ổ đĩa ánh xạ; chặn `#recycle`, `@eaDir` và file tạm).
- Khay chờ Dropzone lưu danh sách dùng chung trên máy chủ và theo dõi tình trạng từng file (`Sẵn sàng`, `Đang ghi`, `Đã gắn nháp`, `Tồn quá 7 ngày`, `Không tìm thấy nữa`). Khi phát hành hoặc thay file, server `FICLONE` bản in vào `SanXuat/<YYYY-MM-DD>/` và gỡ mục khỏi khay chờ.
- Khay Dropzone có một kiểu danh sách ở Client v2; hai chế độ xem `Chi tiết` (`Details`) và `Nội dung` (`Content`) chỉ có ở màn hình WPF. Khay hỗ trợ chọn nhiều kiểu Explorer (`Ctrl+A`, giữ vùng chọn khi chuột phải), xác nhận khi thao tác `> 5` tệp (gỡ tới 5 tệp thì chạy ngay), chặn tạo nháp quá `100` tệp mỗi lượt và tự chia đoạn `<= 100` tệp khi gỡ khỏi khay chờ.

## Ảnh xem trước (Đợt 3)

- Dropzone và chi tiết lệnh dùng JPEG sRGB có cạnh dài tối đa 320 px. Thiết kế hỗ trợ TIFF, PDF, JPEG, PNG và WebP. TIFF CMYK hoặc CMYK+Alpha dưới 4 GB có thể dùng đường đọc rút gọn nếu bố cục dải phù hợp.
- Xưởng chỉ xem ảnh của bản lệnh đã phát hành và được giao cho người đang đăng nhập. Ảnh gắn với thế hệ tệp nguồn. Khi ảnh chưa sẵn sàng, thao tác trên lệnh và việc mở đường dẫn tệp vẫn hoạt động. [Thiết kế dịch vụ ảnh xem trước](designs/printwork-v1x-ux-overhaul.md#phân-hệ-1-dịch-vụ-ảnh-xem-trước-cô-lập-printwork-thumbs-trên-ds923)

## Sửa lệnh

- Trước phát hành: điều phối viên sửa tự do, không bắt lý do.
- Sau phát hành, trước báo cáo: sửa nội dung kèm lý do; quản lý sản xuất được hệ thống ghi lý do.
- File in bị dọn định kỳ nên đường dẫn có thể chết. Đó là bình thường, không phải lý do xóa lệnh. Khi chu kỳ dọn (`file_retention_days`, do Quản lý sản xuất cấu hình) xóa hết tệp PrintWork hết hạn trong `SanXuat/<YYYY-MM-DD>/` (qua cơ chế xóa SMB vào thùng rác NAS, không bao giờ xóa trong `#recycle`), server đồng thời dọn các thư mục ngày `YYYY-MM-DD` đã rỗng của những ngày trước hôm nay và vẫn giữ nguyên thư mục thủ công hay thư mục còn tệp.

## Hạ tầng

| Thành phần | Vai trò |
| --- | --- |
| PrintWork Server trên DS923+ | Docker container (Rust `axum` + SQLite WAL), xác thực qua Synology Directory Server, quản lý Dropzone, polling trạng thái đồng bộ `DS918+` mỗi 15 giây |
| DS918+ tại xưởng | Đang vận hành: gia nhập domain DS923+ qua Tailscale, đồng bộ một chiều `SanXuat` từ DS923+ qua Synology Shared Folder Sync trên Tailscale (chạy trên nền `rsync`), DS923+ kiểm trạng thái đồng bộ mỗi 15 giây, phục vụ máy xưởng qua SMB (`192.168.1.10`); không chạy PrintWork, không giữ database |
| PrintWork Deployer (đã duyệt thiết kế, chưa phát hành) | Công cụ WPF chạy trên máy quản trị (gói `PrintWork-Deployer-<ver>-x64.zip`, cùng khóa ký với gói client): triển khai, nâng cấp, chẩn đoán, sao lưu, khôi phục và xóa PrintWork trên DS923+ (và DS918+ khi cần) qua SSH; ghi `role-mapping.json`. Chỉ nạp gói có `deploy-manifest.json` ký hợp lệ |
| Client | Client v2: lõi C# (`.NET Framework 4.8`) và giao diện Web nhúng trên `127.0.0.1`, còn màn hình WPF cho tới khi gỡ ở Lát 3b; nối tới server DS923+ qua HTTPS và kênh đẩy (SSE hoặc WebSocket); mở và theo dõi file qua SMB trên LAN cục bộ; **0 máy trạm văn phòng/xưởng cài Tailscale** (chỉ 2 NAS và máy dev có Tailscale) |

- Database SQLite nằm trong `Setup/PrintWork/data`, loại khỏi ShareSync; WAL và SHM không để công cụ đồng bộ chạm vào.
- Script DSM chạy `sqlite3 .backup` ra `Setup/PrintWork/backup` hằng ngày, giữ 14 bản; Hyper Backup chép thư mục này lên Google Drive. Không có job backup trong app.
- Bản ngoài không chứa keytab; phục hồi phải tạo lại keytab và đăng nhập thử.
- **Sao lưu có nhãn phiên bản (Deployer, đã duyệt thiết kế, chưa phát hành):** mỗi bản là `printwork-db-<app_version>-s<schema>-<yyyyMMddTHHmmssZ>.sqlite` trong `backup/`, kèm tệp mô tả (`app_version`, `schema_version`, `deployment_id`, `sha256`, kết quả `integrity_check`). Deployer chỉ quản lý các tệp có tiền tố `printwork-db-`, mặc định giữ 14 bản gần nhất, bổ sung chứ không thay script DSM. Tự chạy trước nâng cấp và trước khi xóa Mức 2, Mức 3. Từ Migration `0008` (Client v2 Lát 0), bản sao lưu DB chứa tập SID của phiên còn hoạt động (`ad_sids_json`; phiên hết hạn được xóa tập SID ở lượt dọn mỗi giờ) và bảng `role_mapping_history` ghi lại nội dung ánh xạ sau mỗi lần PUT.
- **Khôi phục (Deployer, chưa phát hành):** chỉ nhận bản có mô tả hợp lệ (`sha256` khớp, `integrity_check = ok`) và `schema_version` không lớn hơn `max_schema_version` của image sẽ chạy. Trình tự: tạo bản `pre-restore`, thay SQLite, thu hồi mọi phiên, khởi động, kiểm tra như lúc triển khai.
- **Xóa 3 mức (Deployer, chưa phát hành):** Mức 1 xóa bản sao lưu; Mức 2 gỡ PrintWork khỏi NAS và giữ dữ liệu; Mức 3 xóa luôn database đang chạy. Mức 2 và 3 tự tạo bản `pre-delete` đã kiểm chứng và yêu cầu gõ lại tên NAS; Mức 3 thêm cụm xác nhận riêng. Sau Mức 3, `DEPLOYMENT_ID` đổi nên máy xưởng còn hàng đợi chưa gửi sẽ bị từ chối.
- **Bản sao cấu hình `deploy-state/` (Deployer, chưa phát hành):** Deployer chép `.env`, compose và `role-mapping.json` vào `${PRINTWORK_HOME}/deploy-state/<mốc thời gian>/` (ngoài `backup/`, thuộc `root:root 0700`, bị che trong container server). Nhật ký từng lượt triển khai nằm cùng thư mục; còn lượt chưa đóng thì Deployer chặn triển khai mới cho tới khi chủ dự án xử lý. `.env` chứa token Cloudflare nên nên loại thư mục này khỏi Hyper Backup. Ngoài bản chép này (nằm cùng NAS), từ Migration `0008` lịch sử nội dung ánh xạ sau mỗi lần PUT còn nằm trong bảng `role_mapping_history` của DB.
- **Vùng mạng cố định (Wave 7):** Server phân tách 3 listener/vùng mạng (`office_lan`, `workshop_lan` qua cổng riêng có kiểm tra peer Tailscale của DS918+, và `external_internet` qua Cloudflare Tunnel `127.0.0.1:8081`). Vai trò `operator` chỉ được phép truy cập từ `workshop_lan` (trả `403 network_zone_forbidden` nếu đi qua vùng khác, client tự dò lại route xưởng và giữ nguyên hàng đợi offline/phiên DPAPI); chỉ Quản lý sản xuất xem được vùng mạng nguồn và `admin_audit_log`.

## Ứng dụng desktop

Một gói **Portable duy nhất (`PrintWork-Portable-<ver>-x64.zip`)** giải nén chạy thẳng trên **Windows 11, Windows 10 và Windows 7 (x64)** không cần cài đặt (tương thích ngược Windows 7 SP1 cho máy xưởng; hỗ trợ High-DPI cho màn hình văn phòng Win 10/11; lưu cấu hình và log tại `%LOCALAPPDATA%\PrintWork`).

- Sau đăng nhập, client chọn shell theo role: quản lý và điều phối viên vào shell văn phòng, nhân viên in vào shell xưởng.
- Shell văn phòng: tạo và phát hành lệnh, xem lịch sử, chốt báo cáo, export, Settings.
- Shell xưởng: danh sách lệnh, chi tiết, mở đường dẫn, đổi trạng thái.
- Chạy ẩn dưới khay, giữ kênh đẩy (SSE hoặc WebSocket). Thông báo luôn hiện, không có nút tắt theo máy (chủ dự án chốt 2026-12-26).
- **Kiểm tra cập nhật phiên bản mới:** client gọi `GET /api/version` khi khởi động, sau khi đăng nhập, khi người dùng bấm kiểm tra trong Settings và ở màn hình cập nhật bắt buộc (HTTP `426`); không hỏi định kỳ theo thời gian (chủ dự án duyệt 2026-12-25); thay vào đó mỗi lần nối SSE `/api/events`, Server gửi trước tiên sự kiện `server.hello` kèm `latest_version` và `min_supported_version`, client so với bản đang chạy để nhắc bản mới (Server chỉ đổi phiên bản khi triển khai lại, lúc đó mọi luồng SSE rớt và nối lại). Server trả `latest_version`, `min_supported_version`, `download_url`, `sha256`, `signature`, `release_notes`. Dưới `min_supported_version` thì bắt buộc cập nhật (khóa thao tác ghi); còn lại chỉ nhắc mềm để không gián đoạn in ấn. Luôn kiểm khớp `SHA-256` và chữ ký `RSA-SHA256` trước khi giải nén gói Portable `.zip` mới, thay thế tệp trong thư mục đang chạy và khởi động lại; không ép khởi động lại máy xưởng đang chạy RIP.
- **Kiến trúc Client v2 (Embedded Web UI, ADR #128):** Dải phiên bản phát triển là `0.x.x` lấy từ `VERSION`. Lõi C# `.NET Framework 4.8` (`PrintWork.Core`) giữ phiên máy chủ, mở SMB, xuất Excel, kiểm chữ ký cập nhật và quản lý khay; Embedded Web UI trên `127.0.0.1` (WebView2 trên Win10/11, Chrome 109 `--app=` trên Win7 x64) chỉ gọi thao tác được phép. Giữ dò 3 tuyến mạng (văn phòng mặc định hiển thị 2 tuyến về DS923+); giữ WPF tới khi đạt mốc gỡ 3b. Chức năng đóng sổ/lưu trữ ZIP trên bản thật vẫn chờ wave Server riêng (xem [printwork-client-v2-webui.md](designs/printwork-client-v2-webui.md)).
- Một phiên bản chạy tại một thời điểm; mở lần hai thì đưa cửa sổ cũ lên.
- Người dùng có thể ẩn/hiện cột trên các bảng công việc (schema v3; giao diện Web lưu riêng từng tài khoản trong `ui_prefs_<mã>.json`, màn hình WPF dùng chung `ui_prefs.json`; khóa bảo vệ các cột định danh và cột phục vụ thêm nhanh khi hàng thêm nhanh đang mở; chỉ Quản lý sản xuất thấy các cột nguồn vùng mạng).

## Ngoài scope

- Đọc metadata từ file: pixel, resolution, dung lượng.
- Hư hao, waste attribution, tốc độ máy in, warm-up.
- Nhiều file trong một lệnh, bảng component.
- Công thức m², đơn vị mm, cm, tách kích thước từ tên file.
- RIP, PRN/TPF, log ingestion từ PrintExp hoặc PMS.
- AI, RAG, gợi ý merge, raster placement.
- Tính lương, chấm công, anti-fraud.
- Timeline, queue, chen đơn, scheduler.
- Tab Thống kê lệnh sản xuất của Văn phòng mặc định quý hiện tại và cho chọn khoảng ngày theo giờ Việt Nam. Lệnh đang Hoàn thành lọc theo Thời điểm hoàn thành; các trạng thái khác lọc theo ngày nhận. Bảng và Excel dùng cùng tập kết quả được cấp quyền, bộ lọc cột và lựa chọn dòng theo [thiết kế S7–S8](designs/printwork-v1x-catalog-and-order-statistics.md). Báo cáo tháng có thẻ KPI và biểu đồ theo thợ in và máy in từ dữ liệu tháng đang mở.

## Quyết định còn mở


## Chú giải thuật ngữ

- **bản ghi lệnh**: một dòng trong `orders`, gồm file, diện tích, số lượng và trạng thái.
- **bản giao**: một lần đẩy lệnh đã phát hành tới máy của nhân viên in.
- **phiên bản báo cáo**: mỗi lần lập hoặc cập nhật báo cáo tháng tạo một bản mới, bản cũ giữ nguyên.
- **đóng sổ**: gói dữ liệu một khoảng tháng ra khỏi database chính, mở lại để xem read-only.
- **xóa hẳn**: gỡ bản ghi khỏi database. Chỉ áp dụng cho nháp chưa phát hành (dấu vết còn trong `deletion_audit_log`) và mục danh mục chưa được dùng.
- **xóa lệnh**: ẩn lệnh đã phát hành khỏi mọi danh sách; dữ liệu, lịch sử và ảnh chụp báo cáo đã chốt vẫn còn, xem mục Xóa lệnh.
- **mốc giao**: một trong ba dấu đã gửi, đã nhận, đã xem.
- **reason catalog**: danh mục lý do do quản lý sửa, có seed mặc định.
- **SID (`objectSid`)**: mã định danh bất biến của tài khoản hoặc nhóm trong Active Directory, dạng `S-1-5-21-...`; đổi tên không làm đổi SID.
- **`tokenGroups`**: danh sách SID mọi nhóm của một tài khoản, đã gồm nhóm lồng nhau, do AD tính sẵn.
- **bảng ánh xạ**: tệp `role-mapping.json` gán role cho SID.
- **Deployer**: công cụ WPF triển khai và vận hành PrintWork trên NAS (đã duyệt thiết kế, chưa phát hành).









