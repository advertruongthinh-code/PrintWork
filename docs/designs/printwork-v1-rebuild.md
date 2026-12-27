---
source:
  - server/src/events.rs
  - server/src/files.rs
  - server/src/nas_probe.rs
  - server/src/db/dropzone.rs
  - server/src/db/audit.rs
  - deploy/**
---
# PrintWork v1.0 — Hệ thống Quản lý Lệnh Sản xuất và Thống kê m² Lý thuyết

* **Tác giả:** advertruongthinh-code
* **Trạng thái:** Đã duyệt (2026-11-22)
* **Ngày:** 2026-11-22
* **Thay thế:** [lenh-san-xuat-va-bao-cao.md](lenh-san-xuat-va-bao-cao.md) (bản v0 lưu trữ tại tag `v0-legacy-2026-11-21`)

Quy tắc lưu và chỉnh thời điểm hoàn thành được cập nhật ngày 2026-12-05 trong [phụ lục S7–S8 đã duyệt](printwork-v1x-catalog-and-order-statistics.md).

--------------------------------------------------------------------------------

## Tổng quan

PrintWork v1.0 là hệ thống quản lý lệnh sản xuất và thống kê diện tích in lý thuyết (`m²`) viết mới nhằm thay thế quy trình giao việc thủ công qua Zalo và bản đặc tả v0 (`21` bảng cơ sở dữ liệu). Hệ thống phục vụ 3 nhóm vai trò phân quyền theo bảng ánh xạ `role-mapping.json` gán vai trò cho SID của tài khoản và nhóm Active Directory (`ADVER-TT.LOCAL`; từ v1.1, xem `printwork-v1x-deployer-and-ad-role-mapping.md`; bản v1.0 phân theo đơn vị tổ chức (OU) đầu tiên trong tên phân biệt (DN)):

1. **Quản lý sản xuất (nhóm AD `Administration Dept.`):** 1 người quản trị danh mục, cài đặt thời hạn dọn tệp, thu hồi phiên làm việc, xem và chốt báo cáo tháng toàn công ty.
2. **Điều phối viên (nhóm AD `Office Dept.`):** tối đa 3 người tiếp nhận tệp từ bộ phận Thiết kế, khởi tạo, phát hành, xử lý thay đổi tệp/máy in và chốt báo cáo tháng toàn công ty.
3. **Nhân viên in (nhóm AD `Production Dept.`):** nhóm thợ vận hành máy in tại xưởng nhận lệnh, sao chép tệp in về máy tính điều khiển đầu phun (RIP) và xác nhận hoàn thành sản lượng.

Hệ thống hướng tới lưu lượng vận hành khoảng 10 tệp/ngày (ước tính `~7 MB` dữ liệu SQLite/năm trên giả định ~3.600 lệnh/năm và ~2 KB mỗi lệnh kèm sự kiện) trên hai mạng LAN tách biệt địa lý:

* **Văn phòng (`DS923+`, DSM 7.3):** chạy máy chủ dịch vụ (`printwork-server`) trong Docker và đồng bộ một chiều thư mục chia sẻ `SanXuat` sang xưởng qua Synology Shared Folder Sync (`SanXuat to NAS-WS`, chế độ đồng bộ ngay khi có thay đổi).
* **Xưởng (`DS918+`, LAN xưởng `192.168.1.10`):** nhận bản đồng bộ `SanXuat` qua mạng riêng ảo Tailscale và phục vụ truy cập tệp qua mạng nội bộ (SMB) cho máy RIP mà không cài máy chủ hay cơ sở dữ liệu riêng.

Ứng dụng máy trạm Windows dùng chung một bộ cài C# WPF (`.NET Framework 4.8`) cho cả Windows 11, Windows 10 và Windows 7 SP1 (x64). Kiến trúc MVVM tách tầng xử lý nghiệp vụ (`PrintWork.Core`) khỏi tầng giao diện XAML (`PrintWork.Desktop`), cho phép thiết kế lại giao diện ở phiên bản v1.x mà không sửa máy chủ hay logic lõi. Toàn bộ chuỗi giao diện tiếng Việt tập trung trong tệp tài nguyên phía máy trạm, còn mã nguồn máy chủ và các mã trạng thái JSON sử dụng tiếng Anh thuần ASCII để kiểm chứng tự động theo Kim tự tháp Niềm tin.

## Vấn đề cần giải quyết

Quy trình hiện tại qua Zalo và bản thiết kế v0 còn 5 điểm nghẽn trực tiếp trong vận hành:

1. **Thất lạc thông tin và sai số liệu tính lương:** Giao việc qua nhóm chat không có mã lệnh cố định, không lưu dấu ai sửa tệp hay đổi máy in, và cộng tay dễ sai `m²`. Đồng thời báo cáo tháng của bản v0 lọc theo người tạo lệnh nên làm sót lệnh của các Điều phối viên khác.
2. **Cách ly Thiết kế khỏi `SanXuat` dễ sinh tệp trùng:** Active Directory không cấp quyền đọc hoặc ghi trực tiếp vào `SanXuat` cho bộ phận Thiết kế để bảo vệ tệp sản xuất. Nếu Văn phòng chép thủ công tệp từ khu vực Thiết kế sang `SanXuat`, NAS phát sinh hai bản sao tốn gấp đôi dung lượng và dễ lệch phiên bản khi chỉnh sửa.
3. **Khoảng trống quan sát 2 NAS, rủi ro in nhầm bản cũ và dọn tệp thủ công:** Khi máy tính xưởng tắt, văn phòng không biết tệp đã đồng bộ sang `DS918+` hay chưa; thợ in có thể mở nhầm bản cũ đã chép sẵn về PC RIP khi văn phòng ghi đè cùng tên tệp; và nhân viên đang phải tự dọn tệp cũ bằng tay sang thùng rác NAS.
4. **Hạn chế phần cứng và hệ điều hành ở máy RIP Windows 7 SP1:** Máy xưởng dùng Windows 7 SP1 (6 GB RAM) vừa chạy phần mềm RIP vừa mở PrintWork, không hỗ trợ `.NET 8`, WebView2 hoặc thư viện giao diện chỉ có trên Windows 10/11, và không cho phép ép khởi động lại máy đang xuất lệnh in.
5. **Phạm vi bản đặc tả v0 vượt nhu cầu ~10 tệp/ngày:** Bản v0 thiết kế 21 bảng cơ sở dữ liệu, cơ chế `Đóng sổ` nén lưu trữ lịch sử, giao thức WebSocket delta-replay, bộ lập lịch tự chốt tháng, xuất CSV, 3 bảng CRUD danh mục lý do và giao diện Qt 5.15, làm kéo dài thời gian dựng hệ thống ban đầu.

**Hướng giải quyết v1.0:**

* Chuẩn hóa mô hình `1 lệnh = 1 tệp = 1 nhân viên in` và tách `Dropzone` làm vùng nhận tệp riêng ngoài `SanXuat`.
* Khi phát hành, chuyển tệp không nhân bản vào thư mục cố định theo ngày (`SanXuat/<YYYY-MM-DD>/`) để đổi máy in về sau không buộc đồng bộ lại dữ liệu qua WAN Tailscale.
* Đối soát chỉ đọc từ `DS923+` qua IP Tailscale của `DS918+` trên RAM máy chủ để thông báo tiến độ tại Văn phòng và Xưởng (không lưu trạng thái NAS vào cơ sở dữ liệu).
* Tự động chuyển các tệp do PrintWork tạo từ `Dropzone` (đã quá hạn cài đặt, bản cũ bị thay hoặc lệnh hủy sau phát hành) vào thùng rác `SanXuat/#recycle` để lịch dọn thùng rác sẵn có trên DSM xử lý, tuyệt đối giữ nguyên các tệp nhập tay hoặc lệnh đang chờ in.
* Gắn phiên bản tệp (`V1`, `V2`...) kèm thời điểm phát hành từng bản và đẩy tín hiệu qua kênh SSE (kèm nhánh dự phòng Managed WebSocket RFC 6455).
* Xây dựng giao diện WPF chuẩn gồm 3 chế độ màu (`Sáng` bảng màu tem phiếu/hóa đơn, `Tối`, `Tự động`) cùng các cột và ngăn phụ co giãn, đóng mở được.

## Mục tiêu

1. **Mô hình lệnh gọn 1-1 và thống kê tháng toàn công ty:**
   * Mỗi lệnh mang mã `PW-YYYY-NNNNNN` gắn đúng 1 tệp in và 1 nhân viên in chịu trách nhiệm, tính diện tích bằng số nguyên milimet vuông để loại trừ sai số làm tròn.
   * Chấp nhận đường dẫn thủ công 2–6 đoạn (bao gồm cấu trúc ngày cũ `D.M.YYYY` và các định dạng `.tif`, `.tiff`, `.jpg`, `.jpeg`, `.png`, `.pdf`).
   * Cho phép các Điều phối viên xem chéo và hỗ trợ xử lý lệnh cho nhau; chốt báo cáo tháng bằng tay và xuất duy nhất định dạng `XLSX` tổng hợp toàn bộ lệnh `Hoàn thành` trong tháng trên toàn công ty.
2. **Chuyển tệp Dropzone không nhân bản, quản lý phiên bản (`V1`, `V2`...) và dọn vào `SanXuat/#recycle`:**
   * Thiết kế thả tệp vào `Dropzone` riêng; khi Điều phối viên bấm `Phát hành`, máy chủ chuyển tệp không tốn thêm dung lượng sang `SanXuat/<YYYY-MM-DD>/` ở `Phiên bản 1 (V1)` và xóa bản nguồn ở `Dropzone`.
   * Khi thay tệp sang `V2`/`V3`, hệ thống lưu lịch sử phiên bản trong cơ sở dữ liệu, thông báo khay hệ thống kèm đánh dấu màu cảnh báo xuống xưởng, đặt lại dấu `Đã xem`, khóa hoàn thành nhầm bản cũ, và chỉ đưa tệp `V(N)` cũ vào `SanXuat/#recycle` sau khi bản mới đồng bộ xong sang `DS918+` cộng đệm `120 giây`.
   * Quản lý sản xuất cấu hình được số ngày giữ tệp (mặc định `14 ngày`, nhập `0` để tắt) cho tác vụ dọn tự động vào `SanXuat/#recycle`; PrintWork không bao giờ tự xóa đường dẫn nhập tay hoặc tệp của lệnh chưa xong.
3. **Hiển thị trạng thái Dual-NAS trên RAM và Hoàn thành 1 lần bấm:** Văn phòng và Xưởng xem được 5 mức trạng thái tệp trên `DS923+` và `DS918+` (trạng thái `DS918+` chuyển sang `Không kiểm tra được` nếu NAS xưởng mất kết nối hoặc tắt nguồn). Trạng thái NAS giữ trên RAM để thông báo; thao tác `Hoàn thành` tại xưởng chốt trong 1 lần bấm không mở hộp thoại xác nhận phụ.
4. **Một bộ cài máy trạm cho Win 7 SP1/10/11 (x64) với giao diện WPF chuẩn co giãn:** Cài đặt theo từng người dùng dưới khay hệ thống, tự cập nhật im lặng không hỏi UAC và không ép khởi động lại máy đang in; tải bộ cài từ `DS923+`, xác thực `SHA-256` và 1 chữ ký số khóa công khai tích hợp sẵn của `.NET Framework 4.8` (không cần chứng chỉ CA trả phí), chặn mọi phiên bản dưới `min_supported_version`. Giao diện hỗ trợ co giãn độ rộng cột bảng, co giãn và đóng mở ngăn phụ (khung bảng lệnh chính luôn giữ cố định), cùng 3 chế độ màu (`Sáng` bảng màu tem phiếu/hóa đơn, `Tối`, `Tự động` ẩn trên Win 7 SP1).
5. **Ranh giới ngôn ngữ kiểm chứng tự động và bảo vệ truy cập công cộng:** Toàn bộ mã nguồn và hợp đồng API viết bằng tiếng Anh thuần ASCII; văn bản tiếng Việt chỉ đặt ở tài nguyên giao diện phía máy trạm, tài liệu Markdown, mã sinh của Visual Studio, ghi chú phát hành trong manifest và dữ liệu người dùng nhập. Truy cập qua `https://printwork.nas-adver-tt-hq.synology.me/` dùng khóa thiết bị riêng từng máy và bộ giới hạn tần suất trên RAM trước khi chạm KDC; container trên `DS923+` giữ dưới ngưỡng 512 MiB RAM; mã ứng dụng chỉ viết sau khi 7 thí nghiệm Giai đoạn 0 đạt chuẩn.

## Ngoài phạm vi

* **Nhiều tệp hoặc nhiều nhân viên in trong một lệnh:** Không gom nhiều tệp vào cùng một mã lệnh. Khi một khách có N tệp, Điều phối viên tách thành N lệnh `1-1` từ `Dropzone` hoặc dùng thao tác `Nhân bản`.
* **Các phân hệ đã cắt gọn từ v0:** Dời `Đóng sổ` nén lưu trữ lịch sử (`Archive ZIP`), bộ lập lịch tự chốt tháng, xuất CSV, WebSocket delta-replay và các bảng CRUD danh mục lý do ra khỏi v1.0. Tự chốt tháng có lại từ [#210](printwork-v1x-catalog-and-order-statistics.md#loại-bản-chốt-số-lệnh-lệch-và-tự-chốt-210).
* **Thư viện giao diện phụ thuộc Win 10/11 và engine docking ngoài:** Không dùng `BlurWindow`/Acrylic hay thư viện phụ thuộc Win 10/11 gây lỗi trên Windows 7 SP1, và không dùng engine docking rời (`AvalonDock`). Đợt đại tu UI/UX v1.x triển khai trên nền MVVM/XAML đã chuẩn bị với bộ `HandyControl` (bỏ `BlurWindow`), `gong-wpf-dragdrop`, `OxyPlot.Wpf` và `MahApps.Metro.IconPacks.Lucide`, hỗ trợ trình bày bảng kiểu Notion (kẻ ngang/dọc, zebra, đóng băng cột tương thích tạo nhanh) tại Văn phòng và chế độ mặc định Thẻ Notion (`[Thẻ Notion | Bảng]`) tại Xưởng, giữ ngưỡng RAM máy trạm `< 150 MiB`.
* **Tích hợp phần mềm RIP hoặc đọc nội dung tệp ảnh:** Không giải mã tệp đồ họa để đọc pixel, DPI hay khổ in bên trong tệp; không kết nối trực tiếp PrintExp hay PMS.
* **Nghiệp vụ kế toán, nhân sự và lập lịch sản xuất:** Không tính lương/đơn giá, chấm công, hao hụt vật tư, tốc độ máy in hay lập lịch/chèn hàng đợi tự động; riêng tab Báo cáo tháng hiển thị thẻ KPI và 2 biểu đồ cột ngang tổng hợp phía client theo thợ in và máy in (không đổi hợp đồng API).
* **Hạ tầng và vai trò ngoài biên đã chốt:** Không cài máy chủ hay SQLite lên `DS918+`; không bắt buộc cài Tailscale ở máy tính xưởng; không dựng Web GUI quản trị trên máy chủ; không thêm tài khoản đăng nhập cho Thiết kế; không hỗ trợ đa ngôn ngữ giao diện ngoài tiếng Việt.

## Câu hỏi mở cần xác nhận qua thí nghiệm thực địa

Các giả định về phần cứng Synology và Windows 7 SP1 được khóa thành 7 thí nghiệm Giai đoạn 0 (tiêu chí đạt/trượt định lượng chi tiết ghi tại [Kế hoạch kiểm chứng > 1. Cổng chặn Giai đoạn 0](#1-cổng-chặn-giai-đoạn-0-7-phase-0-spikes-trên-hạ-tầng-thật)):

* **Câu hỏi 1 (Win 7 TLS 1.2, kết nối & Kênh đẩy — Spike 0.1):** Máy RIP Windows 7 SP1 sau khi cài bộ bản vá nền TLS 1.2 có bắt tay HTTPS thành công qua Synology DSM 7.3 Reverse Proxy, giữ được kênh đẩy SSE (hoặc kích hoạt nhánh dự phòng Managed WebSocket nếu proxy đệm cứng SSE) quá 120 giây, và tải gói ~15 MB thành công không?
* **Câu hỏi 2 (Chuyển tệp không nhân bản & Phân quyền ACL — Spike 0.2):** Trong Docker trên `DS923+` chạy dưới tài khoản không đặc quyền trên gốc chung `/volume1`, việc kết hợp `ioctl(FICLONE)` tạo tệp tạm trong `SanXuat/<YYYY-MM-DD>/` và đổi tên nguyên tử qua SMB nội bộ (`127.0.0.1:445`) có đạt 0 byte đĩa tăng thêm, giữ đúng ACL chặn Thiết kế truy cập `SanXuat`, và kích hoạt đồng bộ `SanXuat to NAS-WS` ngay sang `DS918+` không?
* **Câu hỏi 3 (Phát hiện tệp SMB đang ghi dở — Spike 0.3):** Khi Thiết kế xuất tệp `.tif` 1 GB qua SMB vào `XuatFile` (`Dropzone`), việc theo dõi kích thước khối đĩa và dấu thời gian có phân biệt chính xác lúc Windows chưa ghi xong mà không làm treo vòng quét không?
* **Câu hỏi 4 (Đối soát `DS918+` qua Tailscale & Dọn vào `SanXuat/#recycle` — Spike 0.4):** Kết nối SMB chỉ đọc qua IP Tailscale của `DS918+` bằng tài khoản kỹ thuật nội bộ `printwork-probe` có phân biệt đúng tệp đồng bộ xong với tệp tạm ẩn `.<tên>.<6 ký tự>` của `rsync` không; xóa qua SMB nội bộ `127.0.0.1:445` có đưa đúng tệp PrintWork vào `SanXuat/#recycle/<YYYY-MM-DD>/` và đồng bộ xóa khỏi `SanXuat` hoạt động trên `DS918+` không?
* **Câu hỏi 5 (Xác thực Kerberos & LDAP GSSAPI không keytab trong Docker — Spike 0.5):** Container trên `DS923+` cô lập trọn khối xác thực theo luồng hệ điều hành riêng với bộ nhớ đệm vé tạm trên RAM có xử lý được 20 lượt đăng nhập đồng thời với `ADVER-TT.LOCAL` qua `NAS.adver-tt.local` không?
* **Câu hỏi 6 (Kiểm tra SMB cục bộ tại xưởng Win 7/10 — Spike 0.6):** Thao tác kiểm tra tồn tại tệp qua SMB nội bộ `\\192.168.1.10\SanXuat\` với tên tiếng Việt có dấu và đường dẫn 4 đoạn dưới tài khoản xưởng thực tế phản hồi trong ngưỡng nào và xử lý đứt mạng ra sao?
* **Câu hỏi 7 (Sao lưu SQLite nóng & Vòng đời tự cập nhật — Spike 0.7):** Kịch bản sao lưu SQLite trong container đang ghi WAL có an toàn không; và bộ cài theo người dùng đợi tiến trình cũ thoát -> cài đè -> tự khởi động lại ứng dụng khay có chạy im lặng không hỏi UAC trên cả Win 7 lẫn Win 10/11 không?

## Hành trình người dùng cốt lõi

### CUJ 1: Tiếp nhận tệp từ Dropzone, tạo lệnh nháp 1-1 và phát hành sang SanXuat

* **Cho trước:** Nhân viên Thiết kế đã xuất xong một hoặc nhiều tệp in vào `Dropzone` trên `DS923+`; Điều phối viên đã đăng nhập vào Shell Văn phòng.
* **Khi:** Điều phối viên chọn N tệp đã hết trạng thái `Đang ghi...` trong bảng `Hộp nhận tệp Dropzone`, điền thông số chung tùy chọn, bấm `Tạo N lệnh nháp`, rà soát thông số từng lệnh rồi bấm `Phát hành`.
* **Kết quả:** Hệ thống sinh N lệnh nháp `PW-YYYY-NNNNNN` độc lập (`1 lệnh = 1 tệp = 1 thợ in`), giữ nguyên tệp trong `Dropzone` suốt giai đoạn nháp. Khi bấm `Phát hành`, máy chủ chuyển tệp của lệnh này sang `SanXuat/<YYYY-MM-DD>/` ở `Phiên bản 1 (V1)` kèm thời điểm phát hành, xóa khỏi `Dropzone`, lưu nhật ký thao tác, đẩy tín hiệu làm mới tới xưởng và cập nhật trạng thái đồng bộ trên hai NAS.

### CUJ 2: Nhân viên in tại xưởng nhận lệnh, chép tệp từ DS918+ về PC RIP và chốt Hoàn thành

* **Cho trước:** Nhân viên in (ví dụ `In01`) đang mở Shell Xưởng chạy nền cùng phần mềm RIP trên Windows 7 SP1 hoặc Windows 10; có lệnh mới hoặc lệnh vừa thay đổi thuộc trách nhiệm của mình.
* **Khi:** Thợ bấm vào thông báo ở khay hệ thống hoặc chọn trực tiếp một dòng lệnh trong bảng chính ở Shell Xưởng, xem thông số ở ngăn phụ `Chi tiết lệnh`, bấm `Mở tệp` để mở đúng thư mục chứa tệp trên `\\192.168.1.10\SanXuat\...`, chép tệp về ổ cứng máy RIP in xong, rồi bấm `Hoàn thành`.
* **Kết quả:** Khi thợ bấm chọn dòng lệnh, hệ thống ghi nhận dấu mốc `Đã xem` (không làm tăng chỉ số đồng bộ `revision` của lệnh), hiển thị phiên bản tệp hiện hành (`V1`, `V2`...) kèm thời điểm phát hành và hai trạng thái `DS923+ (Văn phòng)` / `DS918+ (Xưởng)`. Thợ bấm `Hoàn thành` chốt trong 1 lần bấm không mở hộp thoại xác nhận phụ.

### CUJ 3: Thay tệp sang phiên bản mới (`V2`, `V3`...) hoặc đổi máy in sau khi đã phát hành

* **Cho trước:** Lệnh `PW-2026-000105` đang ở trạng thái `Đã phát hành` (đang chạy `Phiên bản 1 - V1`), có thể thợ in tại xưởng đã xem hoặc đã chép bản `V1` về ổ cứng máy RIP.
* **Khi:** Điều phối viên mở ngăn `Chi tiết lệnh`, chọn `Thay tệp (tạo Phiên bản V2)` với tệp mới từ `Dropzone` hoặc chọn `Đổi máy in` (ví dụ `Taimes` -> `WitColor`) kèm lý do chọn sẵn hoặc nhập tay.
* **Kết quả:**
  * Nếu thay tệp: máy chủ tạo tệp mới trong `SanXuat/<YYYY-MM-DD>/` gắn nhãn phiên bản mới kèm thời điểm phát hành, xóa tệp nguồn mới khỏi `Dropzone`, đặt lại dấu `Đã xem`, tăng chỉ số đồng bộ bản ghi để chặn hoàn thành nhầm bản cũ, gửi thông báo khay hệ thống kèm đánh dấu màu cảnh báo xuống xưởng nhắc thợ chép lại bản mới, và đưa tệp `V(N)` cũ vào `SanXuat/#recycle` sau khi bản mới đồng bộ xong sang `DS918+` cộng đệm `120 giây`.
  * Nếu đổi máy in: máy chủ kiểm tra khổ cuộn và ma trận vật liệu của máy in mới; nếu hợp lệ thì cập nhật máy in mới trong cơ sở dữ liệu và giữ nguyên đường dẫn tệp hiện hành (`0 byte` đồng bộ lại qua WAN Tailscale), đặt lại dấu `Đã xem`, và phát cảnh báo đổi máy xuống xưởng. (Nếu tệp cũ của lệnh chưa xong đã bị dọn vào thùng rác hoặc không còn trên `DS923+`, hệ thống chặn đổi máy in và yêu cầu gắn tệp mới.)

### CUJ 4: Xem chéo văn phòng, lọc lệnh và chốt báo cáo tháng toàn công ty (`XLSX`)

* **Cho trước:** Cuối tháng có nhiều Điều phối viên cùng tạo, hỗ trợ chéo và phát hành lệnh cho các máy in và thợ khác nhau.
* **Khi:** Một Điều phối viên hoặc Quản lý sản xuất mở tab `Lệnh sản xuất`, lọc theo `Của tôi / Tất cả`, `Tháng`, `Trạng thái`, `Máy in`, `Điều phối viên`, đối chiếu số liệu và bấm `Chốt báo cáo tháng`, sau đó bấm `Xuất Excel`.
* **Kết quả:** Mọi Điều phối viên đều xem được toàn bộ lệnh trong văn phòng và có thể hỗ trợ chỉnh sửa/thay tệp/hoàn thành hộ khi đồng nghiệp vắng mặt (ghi đúng tên người thao tác thật). Thao tác chốt báo cáo lấy theo thời điểm hoàn thành ở múi giờ Việt Nam (`UTC+07:00`), tạo ảnh chụp bất biến toàn bộ lệnh `Hoàn thành` trong tháng trên toàn công ty, khóa tổng `m²` quy đổi từ số nguyên milimet vuông và xuất ra 1 tệp `XLSX` có dấu tiếng Việt chuẩn gồm 2 trang tính (tổng hợp theo thợ in và chi tiết lệnh). Nếu lệnh thuộc tháng đã chốt phát sinh hoàn thành bổ sung, mở lại, hủy hoặc xóa mềm sau đó, hệ thống tự gắn cờ sai lệch sau chốt để lập bản chốt mới.

### CUJ 5: Kiểm tra cập nhật phiên bản và chặn bắt buộc dưới `min_supported_version`

* **Cho trước:** Quản trị phát hành phiên bản mới có thay đổi bắt buộc (nâng ngưỡng `min_supported_version`), trong khi một máy trạm đang chạy phiên bản thấp hơn ngưỡng này.
* **Khi:** Máy trạm khởi động hoặc thực hiện kiểm tra phiên bản định kỳ với máy chủ.
* **Kết quả:** Máy chủ từ chối mọi yêu cầu đăng nhập và nghiệp vụ bằng mã phản hồi bắt buộc nâng cấp (`HTTP 426`); máy trạm khóa màn hình tại cổng nâng cấp, tải trực tiếp bộ cài từ `DS923+`, xác thực `SHA-256`, chữ ký số `RSA-SHA256` và chặn hạ cấp phiên bản trước khi chạy cài đè im lặng theo quyền người dùng, đợi ứng dụng cũ thoát hẳn để mở khóa tệp rồi tự khởi động lại ứng dụng dưới khay hệ thống (không hỏi UAC, không ép khởi động lại Windows). Nếu đạt ngưỡng tối thiểu nhưng thấp hơn bản mới nhất, máy trạm chỉ nhắc nhẹ ở thanh trạng thái.

--------------------------------------------------------------------------------

## Kế hoạch kỹ thuật

### 1. Kiến trúc tổng thể và sơ đồ luồng dữ liệu

PrintWork v1.0 giữ kiến trúc tập trung tại NAS văn phòng `DS923+` và đối soát chỉ đọc qua mạng riêng ảo Tailscale tới NAS xưởng `DS918+`:

```text
[Client Văn phòng (Win 10/11, WPF .NET 4.8)]    [Client Xưởng (Win 7 SP1/10, WPF .NET 4.8)]
   | HTTPS 443 (REST + SSE/WS, TLS 1.2)             | HTTPS 443 (REST + SSE/WS)      | SMB LAN nội bộ
   +--------------------+---------------------------+                                v
                        v                                                    [DS918+ LAN 192.168.1.10]
       [DSM Reverse Proxy: printwork.nas-adver-tt-hq.synology.me]              /SanXuat (Read-only
                        | (wildcard cert, Device Key)                           cho máy RIP copy)
                        v                                                            ^
       [Docker Container: printwork-server (Rust axum, host network/127.0.0.1)]      |
         |            |              |                                               |
         v            v              v                                               |
    [SQLite WAL]  [AD KDC 88 +   [/mnt/volume1 -> XuatFile (Dropzone) & SanXuat]     |
      (/data)      LDAP 389]     (cùng gốc Btrfs + SMB2 127.0.0.1:445 printwork-svc) |
                   (GSSAPI)          |                  |                            |
         |                           |                  +----------------------------+
         v                           v                   SMB2 Read-only 24/7 qua Tailscale IP DS918+
    [/backup: DB snapshot]    [Shared Folder Sync]       (printwork-probe; DSM #recycle dọn theo lịch DSM)
    (chạy trong container)    (SanXuat to NAS-WS)
```

* **Đóng gói container và mạng Docker trên `DS923+` (`DSM 7.3`):** Chạy dịch vụ `printwork-server` trong container giới hạn RAM 512 MiB với chế độ mạng nhìn thấy giao diện Tailscale (`tailscale0`) và DNS nội bộ `ADVER-TT.LOCAL`, chỉ lắng nghe cổng nội bộ trên `127.0.0.1` cho DSM Reverse Proxy (tất cả tác vụ nền gồm cả chuyển tệp hết hạn vào `SanXuat/#recycle` chạy ngay trong container, không mở cổng HTTP phụ thứ hai). Tác vụ sao lưu hằng ngày chạy ngay từ bên trong container ra thư mục `/backup` nhằm bảo toàn nhất quán cơ sở dữ liệu và tệp ghi tạm WAL.
* **Một nguồn phiên bản duy nhất (`VERSION`):** Giá trị trong tệp `VERSION` gốc repository đồng bộ thống nhất cho Docker image (cấm dùng thẻ `:latest` ở môi trường thật), manifest phát hành đọc từ `/updates/release-manifest.json` trên đĩa máy chủ và số phiên bản bộ cài Windows.

### 2. Xác thực AD/Kerberos, bảo vệ Internet công cộng và cổng phiên bản (`HTTP 426`)

#### Chống tấn công khóa tài khoản AD từ Internet công cộng

* Tên miền phụ công cộng `https://printwork.nas-adver-tt-hq.synology.me/` định tuyến qua Reverse Proxy của Synology DSM (cấu hình TLS 1.2 cipher tương thích Windows 7 SP1).
* **Khóa thiết bị theo từng máy và tin cậy proxy nội bộ:** Máy chủ chỉ chấp nhận IP chuyển tiếp từ `127.0.0.1` (Reverse Proxy chạy cùng máy chủ `DS923+`). Mọi yêu cầu nghiệp vụ đều bắt buộc mang khóa thiết bị riêng từng máy (cấp thủ công ngoài luồng đăng nhập, đọc khi khởi động container — thêm/xóa máy chỉ cần khởi động lại container trong ~1–2 giây).
* **Giới hạn tần suất trên RAM:** Luồng đăng nhập đi qua bộ đếm trên RAM trong dịch vụ xác thực theo cặp IP và tên đăng nhập (tối đa `5` lần sai trong `15 phút` -> khóa `15 phút`), đặt chặt hơn chính sách khóa tài khoản AD để tránh nhân viên gõ sai làm khóa tài khoản thật.

#### Xác thực Kerberos không lưu keytab dịch vụ

* Máy chủ không lưu tệp keytab dịch vụ tĩnh trên đĩa NAS. Khi đăng nhập hợp lệ qua cổng khóa thiết bị và giới hạn tần suất:
  1. Máy chủ cô lập trọn khối xin vé Kerberos tạm trong RAM và truy vấn LDAP trên một luồng hệ điều hành riêng biệt để an toàn đa luồng cho thư viện C.
  2. Kết nối LDAP GSSAPI cổng 389 tới `ADVER-TT.LOCAL` bằng chính vé tạm của người dùng, trích xuất tên hiển thị, `objectSid` và `tokenGroups`, rồi tra bảng `role-mapping.json` để ra vai trò (từ v1.1; không khớp mục nào thì `ad_role_unmapped`, khớp hai vai trò khác nhau thì `ad_role_conflict`, cả hai trả 403). Bản v1.0 lấy **OU đầu tiên trong DN** (`Administration Dept.` -> Quản lý, `Office Dept.` -> Điều phối viên, `Production Dept.` -> Nhân viên in; từ chối mọi OU khác).
  3. Giải phóng ngay vé tạm, cấp token phiên ngẫu nhiên 256-bit cho máy trạm và chỉ lưu mã băm một chiều của token vào cơ sở dữ liệu (thời hạn 1 ca: `8 giờ` cho Văn phòng, `12 giờ` cho Xưởng).
  4. Quản lý sản xuất có 2 nút **Thu hồi phiên**: thu hồi từng phiên hoặc **Thu hồi toàn bộ phiên** để vô hiệu hóa ngay trong cơ sở dữ liệu và gửi tín hiệu cắt phiên tới máy trạm trong ngưỡng kênh đẩy (`<= 5 giây`).
* **Ghi chú đồng bộ `docs/domain.md`:** Quy tắc xác định vai trò lúc đăng nhập (từ v1.1 theo SID, trước đó theo OU) + phiên `8–12 giờ` + Quản lý thu hồi tức thì thay thế cho quy tắc gọi lại LDAP trên từng lệnh bằng keytab dịch vụ trong tài liệu cũ nhằm loại bỏ bí mật tĩnh trên NAS.

#### Cổng chặn phiên bản bắt buộc (`HTTP 426`) và cập nhật an toàn

* Máy trạm luôn gửi thông tin phiên bản hiện tại trên mọi yêu cầu API; máy chủ lấy ngưỡng `min_supported_version` và `latest_version` từ `/updates/release-manifest.json` trên đĩa (biến môi trường chỉ làm ngưỡng tối thiểu khởi tạo khi chưa đặt tệp manifest).
* Nếu phiên bản máy trạm nhỏ hơn `min_supported_version` (hoặc thiếu/sai định dạng): máy chủ trả `HTTP 426 Upgrade Required` cho đăng nhập và mọi API dữ liệu, chỉ mở luồng đọc thông tin phiên bản và tải bộ cài; máy trạm khóa màn hình tới khi nâng cấp đạt chuẩn. Từ `min_supported_version` đến dưới `latest_version`, máy trạm làm việc bình thường kèm nhắc nhẹ dưới thanh trạng thái.
* Bộ cài và manifest đặt tại `/updates` trên `DS923+` để máy RIP Windows 7 SP1 tải qua HTTPS TLS 1.2 không lệ thuộc GitHub CDN. Máy trạm xác thực `SHA-256`, chữ ký số `RSA-SHA256` (3072-bit PKCS#1 v1.5 dùng API tích hợp `.NET Framework 4.8` với 1 khóa công khai ghim sẵn) và chặn hạ cấp phiên bản trước khi gọi bộ cài im lặng theo quyền người dùng -> đợi tiến trình cũ thoát hẳn -> ghi đè -> tự khởi động lại ứng dụng khay hệ thống (rollback tệp do cơ chế giao dịch của Inno Setup bảo đảm).

### 3. Mô hình dữ liệu SQLite WAL (13 bảng) và quy tắc bất biến miền

Từ `21` bảng ở bản v0, hệ thống tinh gọn còn **13 thực thể** (dùng bộ đếm giới hạn tần suất trên RAM và bổ sung `app_settings` lưu số ngày giữ tệp; không lưu trạng thái tệp NAS vào cơ sở dữ liệu; kiểu dữ liệu, chỉ mục và chi tiết ràng buộc SQLite ghi tại [Kế hoạch triển khai chi tiết > Mục 14](#14-servermigrations0001_initial_schemasql-create)):

| # | Tên bảng | Khóa chính / Ràng buộc chính | Vai trò trong v1.0 |
| --- | --- | --- | --- |
| 1 | `printers` | `id` PK, `code` UNIQUE | Danh mục máy in (`code` ASCII bất biến tách khỏi tên hiển thị), khổ in tối đa, trạng thái hoạt động |
| 2 | `materials` | `id` PK, `name` UNIQUE | Danh mục vật liệu in và thứ tự hiển thị |
| 3 | `printer_materials` | `(printer_id, material_id)` PK | Ma trận tương thích hai chiều giữa máy in và vật liệu |
| 4 | `post_processes` | `id` PK, `name` UNIQUE | Danh mục gia công sau in (`Đóng khoen`, `Cán mờ`...) |
| 5 | `sessions` | `id` PK, `token_hash` UNIQUE (`SHA-256`) | Phiên đăng nhập AD gắn vai trò, `device_id`, thời hạn ca và dấu thu hồi |
| 6 | `app_settings` | `key` PK | Cấu hình hệ thống do Quản lý chỉnh sửa (gồm `file_retention_days`, mặc định `14`) và mẫu xuất Excel của từng tài khoản (`export_templates:<tên đăng nhập viết thường>`) |
| 7 | `order_sequences` | `year` PK | Bộ đếm cấp mã lệnh tuần tự `PW-YYYY-NNNNNN` an toàn đồng thời |
| 8 | `orders` | `id` PK, `code` UNIQUE | Lệnh sản xuất `1-1` (khách hàng, Điều phối viên, thợ in, thông số `mm`/`mm²`, đơn vị hiển thị, nguồn tệp hiện hành, `file_version`, các mốc thời gian và chỉ số đồng bộ `revision`) |
| 9 | `order_file_versions` | `id` PK, UNIQUE `(order_id, version_no)` | Lịch sử từng phiên bản tệp in (`V1`, `V2`...), nguồn gốc từng bản (`dropzone`/`manual`) để bảo vệ tệp nhập tay, tên/đường dẫn tệp và thời điểm/người phát hành |
| 10 | `order_post_processes` | `(order_id, post_process_id)` PK | Liên kết các mục gia công gắn với từng lệnh (`0..N`) |
| 11 | `order_events` | `id` PK | Bảng sự kiện hợp nhất lưu chuyển trạng thái, dữ liệu trước/sau chỉnh sửa, lý do và dấu vết xóa mềm |
| 12 | `monthly_reports` | `id` PK, UNIQUE `(year_month, revision_no)` | Lịch sử chốt báo cáo tháng toàn công ty, chốt tay hoặc máy chủ tự chốt, người chốt và cờ sai lệch sau chốt |
| 13 | `monthly_report_items` | `id` PK | Ảnh chụp bất biến toàn bộ lệnh `Hoàn thành` trong tháng trên toàn công ty tại thời điểm chốt |

Từ Migration `0009_order_deliveries.sql` (ADR #211), bảng `order_deliveries` giữ mốc đã gửi, đã nhận, đã xem của từng máy xưởng trong từng đợt giao, và `orders` có thêm `delivery_seq`, `last_dispatched_at`, `last_dispatch_reason`. Chi tiết ở [Giao lệnh ba mốc](printwork-v1x-delivery-milestones.md).

#### Ma trận chuyển trạng thái lệnh (v1.0)

| Trạng thái nguồn | Trạng thái đích / Thao tác | Vai trò được phép | Điều kiện & Lý do |
| --- | --- | --- | --- |
| `Nháp` (chưa phát hành) | `Đã phát hành` (`V1`) | Quản lý, Điều phối viên | Đủ thông số in + tệp sẵn sàng; chuyển tệp từ `Dropzone` (hoặc giữ đường dẫn thủ công) |
| `Nháp` (chưa phát hành) | `Đã hủy` | Quản lý, Điều phối viên | Không bắt lý do; tệp nguồn ở `Dropzone` giữ nguyên |
| `Đã phát hành` (`V1+`) | `Hoàn thành` | Nhân viên in (của lệnh), Quản lý, Điều phối viên | Nhân viên in/Quản lý: 1 lần bấm không cần lý do; Điều phối viên bấm hộ: bắt buộc lý do |
| `Đã phát hành` (`V1+`) | `Đã hủy` | Quản lý, Điều phối viên | Bắt buộc lý do (trừ Quản lý); đưa tệp PrintWork vào `SanXuat/#recycle` nếu không dùng chung + gửi cảnh báo xưởng |
| `Hoàn thành` | `Đã phát hành` (mở lại) | Quản lý, Điều phối viên | Bắt buộc lý do (trừ Quản lý); xóa dấu hoàn thành và dấu đã xem, bật cờ sai lệch nếu tháng đã chốt, gửi cảnh báo xưởng |
| `Hoàn thành` | `Đã hủy` | Quản lý, Điều phối viên | Bắt buộc lý do (trừ Quản lý); đưa tệp PrintWork vào `SanXuat/#recycle` nếu không dùng chung + bật cờ sai lệch nếu đã chốt |
| `Đã hủy` | `Xóa mềm` | Quản lý, Điều phối viên | Trạng thái cuối không phục hồi/không sửa; lưu vết xóa mềm kèm lý do (trừ Quản lý) + bật cờ sai lệch nếu tháng đã chốt |
| `Đã phát hành`, `Hoàn thành` | `Xóa mềm` | Quản lý, Điều phối viên | Chỉ khi client gửi `cancel_first`: Server hủy rồi xóa trong một giao dịch, theo mục Xóa lệnh của [domain.md](../domain.md) |

#### Quy tắc bất biến miền

* **Đơn vị đo nguyên, chống tràn và khổ cuộn:** Kích thước nhập theo `mm`/`cm`/`m` quy đổi thành số nguyên dương milimet; diện tích lưu bằng số nguyên `mm²` kiểm tra chống tràn số nguyên 64-bit có dấu của SQLite và chỉ quy đổi sang `m²` khi hiển thị hoặc xuất Excel; mọi lệnh phải thỏa mãn chiều nhỏ hơn vừa khổ cuộn tối đa của máy in đang chọn.
* **Trạng thái `Nháp`, đường dẫn thủ công và `Nhân bản`:** `Nháp` là lệnh đang chờ nhưng chưa phát hành (phiên bản tệp nội bộ `0`, không hiển thị trên giao diện). Lệnh tạo tay bằng đường dẫn sẵn có trong `SanXuat` giữ nguyên đường dẫn thủ công khi phát hành (không di chuyển hay đổi tên). Thao tác `Nhân bản` tạo lệnh nháp mới sao chép thông số từ lệnh cũ nhưng không gắn chung đường dẫn tệp.
* **Phạm vi dữ liệu và quyền chéo theo vai trò (`manager` / `coordinator` / `operator`):** Điều phối viên xem chéo toàn bộ lệnh văn phòng và có thể sửa, thay tệp, đổi máy in, hủy hoặc bấm `Hoàn thành` hộ đồng nghiệp (ghi đúng người thực hiện thật vào nhật ký; bấm hộ `Hoàn thành` bắt buộc lý do). Quản lý miễn lý do bắt buộc (hệ thống ghép tên hiển thị Quản lý tại máy trạm). Nhân viên in chỉ xem và thao tác `Đã xem` / `Hoàn thành` đúng các lệnh đã phát hành gắn tên mình.
* **Chuẩn hóa đường dẫn, phân tách chỉnh sửa vs đổi máy và kiểm soát xung đột:** Đường dẫn tương đối chuẩn hóa Unicode NFC, cấm đi ngược thư mục (`..`) và ký tự điều khiển, chấp nhận 2–6 đoạn (kể cả cấu trúc ngày cũ `D.M.YYYY`) với 6 định dạng ảnh/PDF in. Đường dẫn mới do PrintWork tạo giới hạn `<= 160` ký tự dưới ngưỡng `MAX_PATH = 260` trên máy RIP; đường dẫn nhập tay giữ ngưỡng tổng UNC `< 260`. Sau khi phát hành, cấm đổi máy in trong màn hình sửa thông số (phải đi qua thao tác đổi máy riêng) và khóa sửa/đổi máy trên lệnh `Hoàn thành` hoặc `Đã hủy` (muốn sửa phải mở lại lệnh trước). Thao tác cập nhật giữ kiểm soát chống ghi đè bằng chỉ số đồng bộ tăng dần (`HTTP 409`); riêng dấu `Đã xem` kiểm phiên bản tệp kỳ vọng để bỏ qua êm yêu cầu cũ mà không làm tăng chỉ số đồng bộ của lệnh.

### 4. Luồng tệp Dropzone -> SanXuat, dọn vào `#recycle` và theo dõi Dual-NAS trên RAM

#### Cách ly Dropzone (`XuatFile`) và chống tệp SMB đang ghi dở

* Sử dụng trực tiếp Shared Folder `/volume1/XuatFile` làm `DROPZONE_DIR` và gắn duy nhất một gốc chung `/volume1:/mnt/volume1` (do DSM 7 quản lý từng Shared Folder bằng một Btrfs subvolume độc lập nên hai điểm gắn tách rời sẽ dính `EXDEV` khi `FICLONE`). Thiết kế chỉ có quyền ghi trên `XuatFile` và bị chặn đọc/ghi trên `SanXuat`.
* Trình quét `Dropzone` bỏ qua thư mục lập chỉ mục DSM (`@eaDir`) và tệp ẩn/tạm (`.*`, `.tmp`, `.part`, `~$*`), yêu cầu `st_blocks > 0` cùng `(st_blocks, mtime)` đứng yên qua `5` lần kiểm `1 giây` (`5 giây`) trước khi cho chọn tạo nháp và ngay trước phát hành/thay tệp, đồng thời cảnh báo các tệp tồn đọng quá 7 ngày chưa phát hành.

#### Chuyển tệp kết hợp (`FICLONE` + SMB2 nội bộ) khi phát hành, thay tệp và dọn vào `#recycle`

* Mọi tác vụ đĩa chạy **ngoài giao dịch SQLite** dưới một khóa tuần tự đơn trong máy chủ thông qua hai tài khoản kỹ thuật nội bộ ngoài AD: `printwork-svc` trên `DS923+` (chỉ có quyền đọc/ghi đúng `XuatFile` và `SanXuat`) và `printwork-probe` trên `DS918+` (chỉ đọc đúng `SanXuat`):
  1. **Phát hành (`V1`) / Thay tệp (`V2`, `V3`...):** tạo tệp ẩn `.pw_tmp_<uuid>` ngay trong `/mnt/volume1/SanXuat/<YYYY-MM-DD>/`, nhân bản dữ liệu từ `XuatFile` bằng `ioctl(FICLONE)` (`0 byte` tăng thêm) và `fsync`, rồi đổi tên đích nguyên tử `PW-YYYY-NNNNNN_v<ver>_<safe_stem>.<ext>` bằng **SMB2 `rename` (`ReplaceIfExists=0`) qua `127.0.0.1:445`** (tài khoản `printwork-svc`) để dịch vụ `smbd` trên host phát sự kiện tới `synotifyd -> s2s_daemon` đẩy ngay sang `DS918+` mà vẫn giữ nguyên `is_inherit` ACL. Sau khi ghi SQLite thành công, xóa tệp nguồn ở `XuatFile` bằng SMB2 `del` (tránh vướng `@eaDir` thuộc `root`; giữ cột đối soát `pending_dropzone_cleanup_path` để tự dọn tệp mồ côi khi khởi động lại).
  2. **Đưa bản cũ `V(N)` vào thùng rác:** vòng đối soát tự phục hồi kiểm tra từng phiên bản tệp có nguồn gốc `dropzone` (bảo vệ tuyệt đối mọi phiên bản `manual`); khi bản mới nhất hiện hành đã đồng bộ sang `DS918+` cộng đệm `120 giây`, hệ thống chuyển bản `V(N)` cũ sang `SanXuat/#recycle/<YYYY-MM-DD>/`.
  3. **Dọn định kỳ theo `file_retention_days` và hủy lệnh:** Quản lý chỉnh số ngày giữ tệp (mặc định `14`, đặt `0` để tắt). PrintWork gọi **SMB2 `del` qua `127.0.0.1:445`** để NAS đưa vào `SanXuat/#recycle/<YYYY-MM-DD>/` và tự đồng bộ xóa trên `DS918+` cho **3 nhóm tệp do chính PrintWork tạo từ `Dropzone` trong `SanXuat/<YYYY-MM-DD>/`**: (a) tệp của lệnh `Hoàn thành` hoặc `Đã hủy` quá số ngày cài đặt, (b) bản `V(N)` cũ sau thay tệp, (c) tệp của lệnh bị hủy sau phát hành (khi không bị lệnh khác dùng chung). PrintWork **không bao giờ tự dọn** lệnh đang chờ in (`pending`), đường dẫn nhập tay (`manual`), hay thư mục cũ ngoài cấu trúc `SanXuat/<YYYY-MM-DD>/`; các tệp trong `SanXuat/#recycle` do lịch dọn thùng rác sẵn có trên Synology DSM xóa vĩnh viễn.
  4. **Đổi máy in (`change-printer`):** kiểm tra khổ cuộn, ma trận vật liệu và kiểm tra tệp cũ chưa bị dọn mất; chỉ cập nhật máy in (và vật liệu nếu yêu cầu gửi kèm `material_id`) trong SQLite, giữ nguyên đường dẫn tệp (`0 byte` tải lại qua Tailscale) và phát cảnh báo xuống xưởng.

#### Theo dõi Dual-NAS trên RAM (chỉ để thông báo, không lưu cơ sở dữ liệu)

* Máy chủ duy trì bảng trạng thái trên RAM, định kỳ kiểm tra cục bộ `DS923+` và đối soát chỉ đọc qua IP Tailscale của `DS918+` (`100.111.97.82:445` bằng tài khoản kỹ thuật nội bộ `printwork-probe` ngoài AD, lọc bỏ tệp tạm ẩn `rsync` có tiền tố chấm `.<tên>.<6 ký tự>`) cho các lệnh đang chờ in hoặc vừa hoàn thành trong `14 ngày gần nhất`.
* Máy chủ trả đúng **5 mã ASCII tiếng Anh bất biến** trong trường `nas_state`, toàn bộ nhãn tiếng Việt do máy trạm tra từ tệp tài nguyên (`Strings.resx`):

| Mã từ máy chủ (`nas_state`) | Nhãn tiếng Việt tại Máy trạm | Ý nghĩa nghiệp vụ |
| --- | --- | --- |
| `in_dropzone` | `DS923+`: `Trong khay nhập`; `DS918+`: `Chưa phát hành` | Lệnh đang ở trạng thái nháp và tệp nguồn nằm trong `Dropzone`. Mọi lệnh chưa phát hành đều ghi `DS918+`: `Chưa phát hành`, kể cả khi máy chủ trả `probe_unavailable`. Nháp chưa có tệp cũng nhận mã này; máy trạm tự ghi `DS923+`: `Chờ tệp` |
| `syncing` | `Chờ đồng bộ` | Tệp đã phát hành trên `DS923+`, chưa xác nhận hoàn tất trên `DS918+` |
| `ready` | `Sẵn sàng` | Đã xác nhận tệp đúng phiên bản hiện hành có mặt đầy đủ để sao chép/in |
| `cleaned_or_missing` | `Đã dọn / Không thấy` | Không thấy tệp trên đĩa (đã đưa vào thùng rác quá hạn hoặc bị xóa ngoài) |
| `probe_unavailable` | `Không kiểm tra được` | Mất kết nối đối soát tới `DS918+` hoặc thiết bị tắt nguồn (kèm giờ kiểm gần nhất) |

### 5. Tổng quan nhóm năng lực API và Kênh đẩy sự kiện

Toàn bộ API dùng JSON UTF-8, gắn bearer token sau đăng nhập và sử dụng mã khóa tiếng Anh thuần ASCII; chi tiết từng đường dẫn, tham số phân trang, schema sự kiện và tập mã đóng quy định đầy đủ ở [Kế hoạch triển khai chi tiết > Hợp đồng kỹ thuật đã khóa](#hợp-đồng-kỹ-thuật-đã-khóa-zero-decision).

* **Hệ thống & Cập nhật:** kiểm tra trạng thái máy chủ (`/api/health`), đọc manifest cập nhật (`/api/version`) và tải trực tiếp bộ cài từ `DS923+` (miễn cổng `HTTP 426` để máy trạm phiên bản cũ tự nâng cấp).
* **Xác thực & Phiên:** đăng nhập AD theo thiết bị, lấy thông tin phiên và đăng xuất.
* **Dropzone & Lệnh sản xuất:** liệt kê tệp ổn định/đang ghi/đã gắn/tồn quá 7 ngày; tạo nháp đơn lẻ/hàng loạt/`Nhân bản`, sửa thông số, phát hành `V1`, thay tệp `V(N+1)`, đổi máy in, đánh dấu đã xem, hoàn thành 1 lần bấm, mở lại, hủy lệnh và xóa mềm.
* **Báo cáo & Xuất Excel (`POST`):** chốt ảnh chụp tháng toàn công ty theo giờ Việt Nam, phát hiện sai lệch sau chốt và xuất `XLSX` 2 trang tính (máy trạm gửi kèm nhãn tiếng Việt từ `Strings.resx`, máy chủ giữ mặc định tiếng Anh thuần ASCII).
* **Quản trị & Kênh đẩy thời gian thực:** quản trị danh mục máy in/vật liệu/gia công, ma trận tương thích, cài đặt `file_retention_days`, thu hồi phiên 2 chế độ, và luồng sự kiện `GET /api/events` (ưu tiên SSE, tự chuyển nhánh dự phòng Managed WebSocket RFC 6455 trên `SslStream` nếu Reverse Proxy đệm cứng SSE; gửi 3 tín hiệu lọc bắt buộc theo phiên và quyền trước khi đẩy để máy trạm làm mới trong `<= 5 giây`).

### 6. Kiến trúc Client C# WPF (`.NET Framework 4.8`) và ranh giới tách UI Revamp

Ứng dụng máy trạm chia thành hai thành phần tách biệt để bảo vệ toàn bộ nghiệp vụ và kiểm thử trước đợt thiết kế lại giao diện ở v1.x (chi tiết tệp dự án, 9 mã màu hex, cấu hình DPI/TLS và từng màn hình XAML đặt ở [Kế hoạch triển khai chi tiết](#kế-hoạch-triển-khai-chi-tiết)):

1. **`PrintWork.Core` (Thư viện lớp `.NET Framework 4.8`, không tham chiếu WPF UI):** Chứa hợp đồng dữ liệu JSON, khóa bản địa hóa, giao tiếp HTTPS TLS 1.2, dịch vụ nghe sự kiện thời gian thực (SSE + nhánh dự phòng Managed RFC 6455 WebSocket), kiểm tra SMB cục bộ tại xưởng, dịch vụ tự cập nhật (kiểm `SHA-256` + `RSA-SHA256` 1 khóa ghim sẵn + chặn hạ cấp), lưu cấu hình cục bộ và 5 `ViewModel` phục vụ kiểm thử đơn vị xUnit.
2. **`PrintWork.Desktop` (Ứng dụng WPF `.NET Framework 4.8` duy nhất cho Win 7 SP1 / 10 / 11):**
   * **Một phiên bản chạy đồng thời & khay hệ thống:** Dùng chung named mutex để tránh mở hai cửa sổ, chạy nền dưới khay hệ thống (biểu tượng `.ico` chuẩn Win 7) và bật thông báo khi có bản in mới `V2`/`V3`, đổi máy in hoặc hủy lệnh.
   * **Giao diện WPF chuẩn co giãn ổn định trên Win 7 SP1:** Chỉ dùng điều khiển chuẩn của WPF; mọi cột bảng lệnh thay đổi được độ rộng và mọi ngăn phụ (`Dropzone`, `Bộ lọc`, `Chi tiết lệnh`) co giãn và đóng mở được (lưu cấu hình theo máy người dùng); riêng **khung bảng lệnh chính** luôn giữ cố định không cho thu gọn.
   * **Hệ thống 3 chế độ màu & Bảng màu Sáng kiểu tem phiếu/hóa đơn:** Tách rời màu sắc và chuỗi tiếng Việt vào tệp tài nguyên (`Themes` + `Strings.resx`). Chế độ `Sáng` sử dụng bảng màu giấy tem phiếu/hóa đơn đạt độ tương phản chữ/nền tối thiểu `4.5:1`; chế độ `Auto` theo dõi cài đặt Windows 10/11 và tự ẩn/chuyển về `Sáng` trên Windows 7 SP1.
   * **High-DPI và tương thích GPU cũ:** Khai báo nhận diện DPI đa màn hình trên Win 10/11 và có tùy chọn kết xuất phần mềm trên máy RIP Windows 7 nếu trình điều khiển GPU cũ gặp lỗi hiển thị.
   * **Mở rộng Đợt 3 (Ảnh xem trước & Dropzone Explorer):** Khay `Dropzone` hỗ trợ hai chế độ xem `Chi tiết` (`Details`) và `Nội dung` (`Content`) kèm chọn nhiều kiểu Explorer (`Ctrl+A`, giữ vùng chọn khi chuột phải, xác nhận khi `> 5` tệp, chặn tạo nháp `> 100` tệp); `DetailDrawer` hiển thị ảnh xem trước JPEG `<= 320 px` lấy từ `GET /api/dropzone/files/thumbnail` và `GET /api/orders/{id}/thumbnail` qua sidecar `printwork-thumbs` cô lập trên `DS923+` (khi sidecar tắt trả `HTTP 503 thumbnail_unavailable`, mọi thao tác lệnh và mở tệp SMB vẫn hoạt động bình thường).

--------------------------------------------------------------------------------

## Phương án đã cân nhắc

### Phương án 1: Một lệnh sản xuất chứa nhiều tệp (`1..N`) hoặc nhiều nhân viên in

* **Ưu điểm:** Gom nhiều bản in của cùng một khách hàng vào dưới một mã lệnh duy nhất.
* **Nhược điểm:** Làm phức tạp trạng thái hoàn thành từng phần, luồng thay thế riêng lẻ một tệp bị lỗi và cách chia nhỏ diện tích `m²` cho từng nhân viên in khi tổng hợp lương cuối tháng.
* **Lý do loại:** Làm phức tạp quyền sở hữu lệnh và tính toán sản lượng `m²`; trường hợp cùng khách có N tệp được giải quyết bằng chọn hàng loạt trong `Dropzone` để tách thành N lệnh nháp độc lập và nút `Nhân bản`.

### Phương án 2: Đặt PrintWork Server trên nền tảng cloud ngoài NAS

* **Ưu điểm:** Không cần mở cổng kết nối Reverse Proxy vào mạng văn phòng.
* **Nhược điểm:** Mất kết nối xác thực AD/Kerberos nội bộ trực tiếp, phát sinh độ trễ qua kênh tunnel và tăng rủi ro phơi bày thông tin xác thực domain ra hạ tầng bên thứ ba.
* **Lý do loại:** Vi phạm yêu cầu bảo mật và hạ tầng nội bộ; cần chạy Docker trực tiếp trên `DS923+` tại văn phòng để giữ toàn bộ luồng Kerberos và tệp `SanXuat` trong tầm kiểm soát nội bộ.

### Phương án 3: Xây dựng Web GUI quản trị riêng cho PrintWork Server

* **Ưu điểm:** Quản lý có thể mở trình duyệt bất kỳ để sửa danh mục máy in hoặc xem phiên đăng nhập.
* **Nhược điểm:** Tăng bề mặt tấn công web trên miền công cộng và nhân đôi công bảo trì giao diện chỉ để phục vụ 1 Quản lý và tối đa 3 Điều phối viên.
* **Lý do loại:** Phình phạm vi bảo trì không cần thiết; cấu hình quản trị được tích hợp thẳng vào tab quản trị của Shell Văn phòng và nhật ký vận hành xem qua Docker trên `DS923+`.

### Phương án 4: Dùng Electron / Tauri / WebView2 hoặc `.NET 8` cho ứng dụng Client

* **Ưu điểm:** Tận dụng hệ sinh thái giao diện web hoặc runtime `.NET` mới.
* **Nhược điểm:** Chiếm dụng nhiều RAM trên máy xưởng Windows 7 (6 GB RAM) đang chạy phần mềm RIP nặng, hoặc không cài đặt/khởi chạy được trên Windows 7 SP1.
* **Lý do loại:** Không đáp ứng ràng buộc phần cứng và hệ điều hành Windows 7 SP1 tại xưởng; phải dùng C# WPF (`.NET Framework 4.8`) để dùng chung một bộ cài nhẹ dưới khay hệ thống trên cả Win 7 SP1, 10 và 11.

### Phương án 5: Cho Thiết kế ghi thẳng vào `SanXuat` hoặc thêm vai trò đăng nhập thứ 4

* **Ưu điểm:** Bỏ thư mục trung gian `Dropzone` hoặc để Thiết kế tự nhập thông tin lệnh.
* **Nhược điểm:** Xóa rào chắn Active Directory bảo vệ `SanXuat` khỏi ghi đè/xóa nhầm, hoặc làm tăng tài khoản quản trị và giao diện đào tạo trong khi Thiết kế đã quen xuất tệp qua SMB.
* **Lý do loại:** Đánh đổi an toàn dữ liệu sản xuất và phát sinh vai trò thừa; giữ AD không cấp quyền đọc/ghi `SanXuat` cho Thiết kế và dùng `Dropzone` tách riêng.

### Phương án 6: Tự động tạo lệnh nháp từ `Dropzone` hoặc sao chép (Copy) tệp thay vì `FICLONE`

* **Ưu điểm:** Giảm thao tác chọn tệp khởi tạo nháp hoặc giữ thêm bản sao tại vùng Thiết kế.
* **Nhược điểm:** Không xác định được Điều phối viên chịu trách nhiệm lệnh và dễ sinh lệnh rác khi Thiết kế xuất thử; còn Copy nhân đôi dung lượng `.tif` hàng trăm MB và tạo 2 bản dễ lệch phiên bản.
* **Lý do loại:** Thiếu chủ sở hữu lệnh và gây lãng phí dung lượng đĩa NAS; Điều phối viên chủ động tạo nháp từ `Dropzone` và `Phát hành` dùng nhân bản Btrfs không nhân đôi (`FICLONE` + `unlink`).

### Phương án 7: Giữ nguyên toàn bộ phân hệ v0 (`Đóng sổ` ZIP, WebSocket delta-replay, lập lịch tự chốt tháng, CSV, CRUD lý do)

* **Ưu điểm:** Tái sử dụng toàn bộ thiết kế đã viết ở bản v0.
* **Nhược điểm:** Kéo dài thời gian triển khai và tăng điểm gãy với lưu lượng ~10 tệp/ngày.
* **Lý do loại:** Vượt xa nhu cầu vận hành v1.0 (~10 tệp/ngày); dời `Đóng sổ` sang v1.1+ và rút gọn còn 13 bảng, kênh đẩy nhẹ, báo cáo tay, `XLSX` và danh mục lý do gợi ý + nhập tay.

### Phương án 8: Chỉ khóa thao tác ghi khi máy trạm dưới `min_supported_version`

* **Ưu điểm:** Người dùng phiên bản cũ vẫn mở đọc danh sách lệnh trước khi nâng cấp.
* **Nhược điểm:** Nhân viên có thể xem nhầm trạng thái hoặc quy ước hiển thị cũ không còn khớp hợp đồng máy chủ mới rồi thao tác sai ngoài thực tế.
* **Lý do loại:** Nguy cơ hiển thị sai lệch giữa máy trạm cũ và máy chủ mới; bắt buộc chặn đăng nhập và trả `HTTP 426 Upgrade Required` tới khi cập nhật đạt `min_supported_version`.

### Phương án 9: Dùng keytab dịch vụ tĩnh và kiểm tra lại LDAP trên từng lệnh

* **Ưu điểm:** Ngăn tức thì quyền của tài khoản vừa đổi nhóm ngay ở lệnh kế tiếp.
* **Nhược điểm:** Bắt buộc lưu tệp keytab nhạy cảm tĩnh trên đĩa NAS (tăng rủi ro mất khóa khi sao lưu hoặc xâm nhập) và tăng độ trễ LDAP cho mọi API ghi.
* **Lý do loại:** Buộc lưu bí mật AD tĩnh trên NAS; chọn vé Kerberos tạm trong RAM lúc đăng nhập kết hợp phiên 8–12 giờ và 2 nút **Thu hồi phiên** của Quản lý.

### Phương án 10: Bỏ đối soát WAN 24/7 từ `DS923+` sang `DS918+` (chỉ kiểm tra tại máy RIP xưởng)

* **Ưu điểm:** `DS923+` không cần mở kết nối đọc chỉ đọc qua Tailscale sang `DS918+`.
* **Nhược điểm:** Văn phòng không quan sát được tiến độ đồng bộ trên `DS918+` khi máy RIP xưởng tắt; `FileSystemWatcher` trên Windows 7 qua SMB dễ mất sự kiện ngầm.
* **Lý do loại:** Khiến văn phòng mù trạng thái đồng bộ lúc máy xưởng tắt; cần giữ đối soát 24/7 chỉ đọc từ `DS923+` qua IP Tailscale của `DS918+` bằng 1 tài khoản kỹ thuật riêng ngoài AD.

### Phương án 11: Chỉ dùng thăm dò ngắn (5 giây) thay cho SSE + nhánh dự phòng Managed WebSocket RFC 6455

* **Ưu điểm:** Không cần duy trì kết nối đẩy dài hạn hoặc cài đặt giao thức WebSocket RFC 6455 trong `PrintWork.Core`.
* **Nhược điểm:** Phát sinh lưu lượng hỏi lặp liên tục và chịu trễ tới 5–15 giây thay vì đẩy tín hiệu trong ngưỡng `<= 5 giây` khi có thay đổi tệp hoặc thu hồi phiên.
* **Lý do loại:** Không đạt độ nhạy thông báo khi thay đổi bản in gấp tại xưởng và gây tải thăm dò nền liên tục; giữ SSE làm tuyến chính và Managed WebSocket RFC 6455 làm nhánh dự phòng nếu proxy đệm cứng SSE.

### Phương án 12: Ghi đè cùng tên tệp khi thay thế bản in hoặc phân thư mục theo máy in (`<folder_key>`) trên `SanXuat`

* **Ưu điểm:** Giữ nguyên tên cũ hoặc giữ thói quen duyệt Explorer theo tên máy in trên `\\192.168.1.10\SanXuat\`.
* **Nhược điểm:** Ghi đè cùng tên khiến thợ dễ mở nhầm bản cũ đã chép về máy RIP; còn nhúng tên thư mục máy in buộc Synology Shared Folder Sync tải lại toàn bộ 500 MB–1 GB qua mạng WAN Tailscale mỗi lần đổi máy in sau phát hành.
* **Lý do loại:** Gây rủi ro in nhầm bản cũ trên máy RIP và tốn `500 MB–1 GB` băng thông WAN mỗi lần đổi máy in; chọn gắn nhãn phiên bản kèm đệm dọn `120 giây` trên đường dẫn bất biến theo ngày `SanXuat/<YYYY-MM-DD>/PW-...`.

### Phương án 13: Dùng bộ thư viện giao diện Windows 11 bên thứ ba cho Client `.NET Framework 4.8`

* **Ưu điểm:** Cung cấp sẵn kiểu điều khiển bo góc hiện đại kiểu Windows 11.
* **Nhược điểm:** Thư viện giao diện Windows 11 hiện đại ngừng hỗ trợ Windows 7 SP1 hoặc kéo theo nhiều phụ thuộc đồ họa làm tăng tải bộ nhớ trên máy xưởng 6 GB RAM.
* **Lý do loại:** Không tương thích Windows 7 SP1 hoặc tăng tải tài nguyên không cần thiết ở v1.0; dùng điều khiển WPF chuẩn kết hợp `ResourceDictionary` nội bộ cùng bộ icon vector và tray icon tương thích Win 7 SP1.

### Phương án 14: Dùng khung kéo-thả tab docking và chuyển đổi `Bảng cột | Lưới thẻ` / 3 vị trí ở v1.0

* **Ưu điểm:** Hỗ trợ tách/ghép tab kiểu IDE ở văn phòng và nhiều kiểu bố cục ở xưởng ngay từ bản đầu.
* **Nhược điểm:** Làm tăng rủi ro lỗi tuần tự hóa bố cục và đồ họa trên Windows 7 SP1 với quy mô ~10 tệp/ngày, đồng thời phình phạm vi trước đợt thiết kế lại giao diện v1.x.
* **Lý do loại:** Dư thừa công năng cho ~10 tệp/ngày và tăng rủi ro hiển thị trên Windows 7 SP1; thống nhất cả hai Shell trên bố cục WPF chuẩn có co giãn cột bảng, co giãn và đóng mở ngăn phụ, giữ khung chính cố định kèm 3 chế độ màu.

### Phương án 15: Dùng PostgreSQL trong Docker thay cho SQLite WAL

* **Ưu điểm:** Hỗ trợ đồng thời nhiều kết nối ghi từ nhiều container và kiểu dữ liệu phong phú sẵn có.
* **Nhược điểm:** Tăng chi phí RAM và vận hành sao lưu/nâng cấp thêm 1 dịch vụ cơ sở dữ liệu riêng bên cạnh container máy chủ trong giới hạn 512 MiB RAM của `DS923+` cho tải ~10 tệp/ngày (`~7 MB/năm`).
* **Lý do loại:** Phát sinh thêm container và tốn RAM không tương xứng với tải ghi ~10 lệnh/ngày trên một máy chủ đơn; chọn `SQLite WAL` nhúng kèm sao lưu nóng hằng ngày từ trong container.

--------------------------------------------------------------------------------

## Yêu cầu phi chức năng

### Bảo mật và Quyền riêng tư

* **Không lưu thông tin đăng nhập AD dài hạn:** Xác thực Kerberos và LDAP sử dụng bộ nhớ đệm vé tạm cô lập trên luồng hệ điều hành riêng cho từng yêu cầu rồi giải phóng ngay; máy chủ không lưu mật khẩu người dùng và không dùng keytab dịch vụ tĩnh. Token phiên phát cho máy trạm được băm một chiều `SHA-256` trước khi lưu cơ sở dữ liệu.
* **Phân quyền cứng theo SID trong `role-mapping.json` và bảo vệ Internet công cộng:** Từ chối mọi tài khoản không khớp mục nào trong bảng (v1.0: nằm ngoài 3 OU quy định). Mọi API công cộng (trừ kiểm tra trạng thái và kiểm tra phiên bản) bắt buộc mang khóa thiết bị theo từng máy; riêng luồng đăng nhập đi qua bộ đếm giới hạn tần suất trên RAM kết hợp tin cậy địa chỉ IP từ proxy loopback `127.0.0.1` trước khi chạm tới KDC.
* **Mã hóa truyền tải và xác thực gói cập nhật:** Máy trạm ép dùng TLS 1.2 (Schannel) với giới hạn kết nối song song tối thiểu `16`; gói cài đặt từ `DS923+` bắt buộc khớp cả `SHA-256`, chữ ký số `RSA-SHA256` với 1 khóa công khai ghim sẵn và kiểm tra chặn hạ cấp phiên bản trước khi thực thi.
* **Ranh giới dữ liệu nhạy cảm trên GitHub:** Không đưa mật khẩu, khóa thiết bị, tài khoản kiểm tra trạng thái `DS918+`, `.env`, keytab, dữ liệu SQLite sản xuất hay tên khách hàng thật lên kho Git.

### Cưỡng chế ranh giới ngôn ngữ (Kim tự tháp Niềm tin)

* **Nguyên tắc phân tách ngôn ngữ:** Chỉ tệp tài nguyên UI (`Strings.resx`), tài liệu `.md`, mã sinh `.Designer.cs`, `release_notes` trong manifest phát hành và dữ liệu người dùng nhập mới chứa tiếng Việt. Phần mã nguồn và payload/enum máy chủ sử dụng tiếng Anh thuần ASCII (khi xuất Excel, client truyền nhãn tiếng Việt từ `Strings.resx` qua yêu cầu `POST`, máy chủ chỉ giữ chuỗi dự phòng tiếng Anh thuần ASCII).
* **3 lớp kiểm tra tự động:**
  1. **Lớp quét kho mã (`verify.ps1`):** Kiểm tra LF migration, không rò bí mật/ngoài SSoT (miễn `.env.example`), `0` emoji trên danh sách phần mở rộng văn bản, và `0` dấu tiếng Việt trên mã nguồn/cấu hình (trừ `.resx`, `.Designer.cs`, `.md`).
  2. **Lớp kiểm thử máy chủ (`cargo test`, dựng ở Giai đoạn 2):** Kiểm chứng mọi phản hồi lỗi, mã vai trò, mã lý do hệ thống và trạng thái NAS serialize từ Rust thuần ASCII.
  3. **Lớp kiểm thử hợp đồng UI (`dotnet test`, dựng ở Giai đoạn 3):** Kiểm tra tự động đảm bảo 100% mã trả về từ máy chủ đều có khóa dịch tiếng Việt không rỗng trong `Strings.resx`.

### Hiệu năng và Tài nguyên

* **Ngân sách máy chủ `DS923+`:** Container `printwork-server` giữ trong giới hạn cứng RAM `512 MiB`; dữ liệu `SQLite WAL` ước tính `~7 MB/năm`. Xuất `XLSX` ghi luồng qua tệp tạm đĩa trong `/data/tmp` kèm dọn tự động; chuyển tệp từ `Dropzone` sang `SanXuat` qua `ioctl(FICLONE)` đặt mục tiêu `< 50 ms` với `0 byte` đĩa tăng thêm; chuyển tệp dọn sang `SanXuat/#recycle` bằng đổi đường dẫn tức thì trong cùng subvolume.
* **Tách tải ghi DB khỏi theo dõi Dual-NAS:** Trạng thái `DS923+` và `DS918+` lưu trên RAM máy chủ, không phát sinh giao dịch ghi xuống SQLite; chỉ quét thư mục của các lệnh đang chờ in hoặc vừa xong trong `14 ngày gần nhất`.
* **Ngân sách máy xưởng Windows 7 SP1 (6 GB RAM cùng phần mềm RIP):** Ứng dụng WPF `.NET Framework 4.8` đặt mục tiêu tiêu thụ bộ nhớ làm việc `< 150 MiB` working set, nhận tín hiệu kênh đẩy `<= 5 giây` khi kết nối ổn định (thăm dò dự phòng `15 giây` khi mất mạng), và hỗ trợ chuyển kết xuất phần mềm nếu trình điều khiển GPU cũ gây lỗi hiển thị.

### Triển khai, Sao lưu và Khôi phục

* **Đồng bộ phát hành qua `VERSION` và `release-manifest.json`:** Mọi bản phát hành gắn tag Git `vX.Y.Z` đồng bộ sang Docker image `printwork-server:X.Y.Z` (cấm `:latest`/`:test` ở môi trường thật) và bộ cài + `release-manifest.json` chép vào `/updates` trên `DS923+`.
* **Tách gói tiền kiểm Windows 7 khỏi cập nhật thường kỳ:** Gói nền tảng hệ điều hành Windows 7 SP1 cài 1 lần bằng quyền Quản trị; mọi bản cập nhật PrintWork sau đó cài theo từng người dùng trong nền (đợi ứng dụng cũ thoát hẳn -> ghi đè -> tự khởi động lại), không hỏi UAC và không ép khởi động lại máy đang in.
* **Sao lưu và Quy trình hoàn tác:** Sao lưu nóng hằng ngày từ bên trong container ra `/backup` (giữ 14 bản, kết hợp Hyper Backup lên Google Drive có bật **mã hóa phía máy khách**; loại `/data` khỏi Shared Folder Sync) và diễn tập khôi phục định kỳ. Khi nâng cấp gặp lỗi: dừng container mới -> khôi phục bản `.db` trước nâng cấp (nếu đổi schema) -> chạy lại image trước đó -> cho máy chủ quét `SanXuat` nâng `order_sequences` vượt mã lớn nhất trên đĩa trước khi nhận lệnh mới, và chỉ hạ `min_supported_version` nếu bản lỗi trước đó đã tăng ngưỡng này.

--------------------------------------------------------------------------------

## Rủi ro và Giới hạn

| # | Rủi ro / Giới hạn | Tác động | Biện pháp giảm thiểu |
| --- | --- | --- | --- |
| 1 | Mất kết nối AD/KDC hoặc nghẽn luồng xác thực `krb5`/LDAP C FFI | Không thể đăng nhập phiên mới hoặc lẫn vé giữa các luồng | Phiên đã cấp (8h/12h) vẫn làm việc bình thường; cô lập `krb5` + LDAP trên luồng OS riêng với RAII và reset thread-local `ccache` |
| 2 | Đứt tuyến Tailscale hoặc `DS918+` mất điện | Không cập nhật được trạng thái xưởng | Văn phòng và `DS923+` tiếp tục tạo/phát hành lệnh; cột `DS918+` báo `Không kiểm tra được`; Shared Folder Sync tự đồng bộ bù khi có mạng lại |
| 3 | Khoảng mù thu hồi quyền AD trong ca `8–12 giờ` | Tài khoản bị khóa/đổi nhóm giữa ca vẫn thao tác nếu chưa hết ca | Quản lý dùng nút `Thu hồi phiên` hoặc `Thu hồi toàn bộ` để cắt phiên tức thì qua kênh đẩy (`<= 5 giây`) |
| 4 | Quyền container chuyển tệp sang `SanXuat/#recycle`, Shared Folder Sync bỏ sót thao tác container hoặc dư quyền AD trên `DS918+` | Không tự dọn được tệp hết hạn, không kích hoạt đồng bộ tức thì hoặc tài khoản đối soát dư quyền ghi | Đã xác thực ở Spike 0.4: xóa qua SMB2 nội bộ (`127.0.0.1:445`, tài khoản `printwork-svc`) đưa thẳng tệp PrintWork vào `SanXuat/#recycle`, kích hoạt đồng bộ xóa sang `DS918+` trong khi `S2S` tự loại `#recycle`; dùng riêng tài khoản chỉ đọc `printwork-probe` ngoài AD trên `DS918+`; Quản lý chỉnh `file_retention_days` (`0` để tắt) |
| 5 | `O_TMPFILE`/`linkat`, gắn tách subvolume Btrfs hoặc đổi tên ngoài host namespace gây `EXDEV` / không kích hoạt đồng bộ | Lỗi phát hành `EXDEV`, chậm hoặc trễ đồng bộ sang `DS918+` | Đã chốt ở Spike 0.2: bỏ `O_TMPFILE`/`linkat`, gắn duy nhất `/volume1:/mnt/volume1`, tạo `.pw_tmp_<uuid>` + `FICLONE` + `fsync` rồi đổi tên qua SMB2 `127.0.0.1:445` (`printwork-svc`) để giữ `0 byte` thêm, giữ nguyên `is_inherit` ACL và đẩy sang `DS918+` qua `synotifyd -> s2s_daemon` |
| 6 | DSM Reverse Proxy đệm cứng SSE hoặc lỗi cipher Win 7 SP1 | Kênh đẩy trễ hoặc máy xưởng không kết nối HTTPS | Cấu hình TLS profile DSM tương thích Win 7 + gói bản vá nền; tự động chuyển nhánh dự phòng Managed WebSocket RFC 6455 theo Spike 0.1 hoặc cấu hình |
| 7 | Tệp bỏ quên trong `Dropzone`, nghẽn container 512 MiB hoặc kẹt tệp `.exe` khi tự cập nhật Win 7 | Tốn dung lượng đĩa, tràn RAM xuất Excel hoặc lỗi ghi đè `.exe` | Cảnh báo tệp `Dropzone > 7 ngày`; phân trang mặc định `30 ngày`; ghi luồng `XLSX` ra `/data/tmp` có RAII xóa tệp tạm; Inno Setup `InitializeSetup()` đợi PID & Mutex thoát hẳn mới ghi đè và dùng giao dịch rollback của Inno Setup |
| 8 | Giới hạn phục hồi `order_sequences`, đường dẫn cục bộ RIP và Windows SmartScreen | Thiếu `last_seq` nếu lệnh cuối dùng `manual`/nháp; SmartScreen cảnh báo trên Win 10/11 | Quét `SanXuat` đồng bộ `last_seq` cho lệnh `Dropzone` còn trên đĩa; giới hạn `file_rel_path <= 160` ký tự chừa lề `MAX_PATH = 260` trên PC RIP; xử lý SmartScreen nội bộ qua Group Policy |

--------------------------------------------------------------------------------

## Tài nguyên tham chiếu

* [Quy tắc AI Agent và Gate kiểm chứng (`AGENTS.md`)](../../AGENTS.md)
* [Quy chuẩn nghiệp vụ nền (`docs/domain.md`)](../domain.md)
* [Đặc tả v0 đã lưu trữ (`docs/designs/lenh-san-xuat-va-bao-cao.md`)](lenh-san-xuat-va-bao-cao.md)
* [Danh mục thiết kế (`docs/designs/SITEMAP.md`)](SITEMAP.md)
* [Script kiểm chứng tự động (`scripts/tooling/verify.ps1`)](../../scripts/tooling/verify.ps1)

--------------------------------------------------------------------------------

## Phụ lục kiến trúc 2 NAS, Tailscale Funnel và Chịu đứt mạng WAN (duyệt 2026-11-23)

* **Tuyến 1a — Ngoài văn phòng (0 mở port router):** `printwork-server` lắng nghe trên `PUBLIC_LISTEN_ADDR=127.0.0.1:8080`, công bố qua **Tailscale Funnel** (`https://nas-hq.taila9d995.ts.net`, không NAT router) chỉ dành cho máy làm việc từ xa ngoài LAN văn phòng.
* **Tuyến 1b — Máy văn phòng trong LAN (`DS923+` Reverse Proxy, tránh vòng relay Tailscale):** Tailscale Funnel từ PC văn phòng đi vòng qua DERP relay ngoài Internet làm chậm bắt tay TLS và mỗi lượt gọi API. Vì vậy trên `DS923+` tạo 1 rule DSM Reverse Proxy `PrintWork-Office` (`https://10.0.0.10:8443` -> `http://localhost:8080`, bật WebSocket, timeout `60`/`3600`/`3600`, tường lửa mở TCP `8443` cho dải `10.0.0.0/8`), client văn phòng ghim `PinnedCertHost=10.0.0.10:8443` và `PinnedCertSha256` để đi thẳng mạng LAN.
* **Tuyến 2 — Máy RIP Xưởng (`Win 7 SP1` / `Win 10`, không Tailscale, DNS mặc định router):** Kết nối LAN tới `DS918+` qua 1 rule DSM Reverse Proxy (`https://192.168.1.10:8443` bật WebSocket và timeout `3600s`, chứng chỉ RSA-2048 tương thích Win 7 TLS 1.2) trỏ thẳng sang `TAILSCALE_LISTEN_ADDR=100.100.99.123:8080` trên `DS923+` qua đường hầm P2P WireGuard của Tailscale (không vòng qua Internet công cộng). Client gắn ghim theo đúng host:port (`PinnedCertHost`, `PinnedCertSha256` SHA-256 DER toàn chứng chỉ tương thích `.NET 4.8`) cho cả REST lẫn SSE/WebSocket; lỗi chứng chỉ/TLS chặn cứng, không rơi xuống chế độ Offline.
* **Lọc proxy chống giả mạo IP (`TRUSTED_PROXY_IPS`):** Máy chủ chỉ tin cậy `X-Forwarded-For` từ các proxy khai báo (`127.0.0.1,::1,100.111.97.82`), bóc từ phải sang trái để lấy đúng IP máy khách thật cho bộ giới hạn tần suất đăng nhập `20 lần/IP`.
* **Chịu đứt mạng WAN tại xưởng và chống xung đột A3:**
  * Máy xưởng lưu phiên ca theo từng tài khoản qua DPAPI (`session_<user>.dpapi`, không lưu mật khẩu AD), bản đệm danh mục (`catalogs_cache.json`), bản đệm lệnh (`orders_cache_<user>.json`), và hàng đợi đồng bộ (`offline_outbox_<user>.json`). Gặp lỗi mạng hoặc HTTP `502`/`503`/`504` từ proxy `DS918+`, ứng dụng vẫn mở Shell Xưởng ở Chế độ Offline, cho xem lệnh, bấm `Mở tệp` SMB trên `\\192.168.1.10\SanXuat`, và xếp hàng `Hoàn thành` gắn `client_op_id` duy nhất.
  * Schema `0001_initial_schema.sql` bổ sung trạng thái sự kiện `'offline_complete_conflict'` và cột `client_op_id` (unique partial index) ngay trong `order_events` để bảo đảm idempotent, giữ nguyên 13 bảng. Khi đồng bộ về `POST /api/orders/:id/complete`, máy chủ yêu cầu khớp đủ cả `expected_revision` lẫn `expected_file_version`, đúng thợ in và chưa hủy/xóa mềm; luôn dùng đồng hồ máy chủ làm `done_at`. Mọi sai lệch (đổi kích thước, số lượng, vật liệu, máy in, thay `V2`, hủy, xóa mềm hoặc đổi thợ) đều bị chặn ở mức `HTTP 409 offline_complete_conflict`, ghi nhận sự kiện đối chiếu và phát cảnh báo đỏ `OrderUrgentAlert` (`offline_conflict`) xuống cả Văn phòng và Xưởng.
* **Thí nghiệm thực địa bổ sung (`Spike 0.8`):** Kiểm chứng ngắt WAN thực tế 60 giây trên máy RIP `Win 7 SP1` nối `https://192.168.1.10:8443` và `\\192.168.1.10\SanXuat` (đọc SMB offline, bật lại app vào Offline Mode, đồng bộ bù `200 OK` và test ca xung đột `409` bật cảnh báo đỏ) trước khi xưởng vận hành chính thức.

--------------------------------------------------------------------------------

## Phụ lục thiết kế lại Dropzone v2 (duyệt 2026-11-23)

* **Không xóa tệp nguồn trong `XuatFile`:** `XuatFile` là thư mục chia sẻ do nhân viên thiết kế tự quản lý và dọn dẹp (có thể bật Recycle Bin `#recycle` và chứa nhiều tệp cũ/nháp). PrintWork tuyệt đối không xóa tệp trong `XuatFile` khi phát hành hoặc thay tệp (bỏ hoàn toàn `delete_dropzone_file`); thay vào đó vẫn dùng Btrfs `FICLONE` sao chép tức thì sang `SanXuat/<YYYY-MM-DD>/` và gỡ mục tương ứng khỏi khay chờ trên SQLite.
* **Khay chờ chủ động lưu trên máy chủ (`0002_dropzone_inbox.sql`, `PRAGMA user_version = 2`):** Bỏ cơ chế quét đệ quy toàn bộ cây thư mục `XuatFile`. Quản lý và Điều phối viên duyệt SMB như bình thường rồi **kéo thả nhiều tệp cùng lúc** vào ngăn Dropzone hoặc **nhấn để mở hộp thoại chọn nhiều tệp** (`OfficeDropzoneUncRoot`, mặc định `\\10.0.0.10\XuatFile`, hỗ trợ cả đường dẫn UNC lẫn ổ đĩa mạng ánh xạ qua `WNetGetConnection`).
* **Chặn rác hệ thống và theo dõi trạng thái `missing`:** Đường dẫn đưa vào khay chỉ chấp nhận tối đa `10` đoạn trong `XuatFile`, chặn tuyệt đối `#recycle`, `@eaDir`, `$RECYCLE.BIN`, `System Volume Information`, `Thumbs.db`, `desktop.ini`, tệp ẩn dấu chấm, `~$*`, `._*`, `.tmp`, `.part` và đuôi ngoài allowlist. Máy chủ kiểm tra có mục tiêu từng tệp đã ghim để báo 5 trạng thái (`ready`, `writing`, `attached`, `stale_gt_7d`, `missing` — "Không tìm thấy nữa" nếu thiết kế đã xóa/di chuyển tệp), phát sự kiện `orders_changed` đồng bộ giữa các máy văn phòng và cho phép gỡ mục khỏi khay qua `POST /api/dropzone/files/remove` mà không chạm tệp trên đĩa.

--------------------------------------------------------------------------------

## Cải tiến dự kiến cho các phiên bản sau

* **Thiết kế lại giao diện hiển thị (v1.x):** Thực hiện thiết kế lại giao diện tại tầng `PrintWork.Desktop` (`Themes/*.xaml` và XAML Views) mà không đụng tới máy chủ Rust hay `PrintWork.Core`.
* **Chức năng `Đóng sổ` lưu trữ lịch sử (`Archive ZIP`, v1.1+):** Đóng gói lệnh cũ theo khoảng tháng ra kho lưu trữ riêng kèm checksum `SHA-256` để mở xem chỉ đọc khi dữ liệu tích lũy nhiều năm.
* **Cảnh báo vận hành đồng bộ nâng cao (v1.x+):** Cảnh báo chủ động khi kênh đồng bộ `DS918+` trễ quá ngưỡng hoặc hỗ trợ đối soát hàng loạt lệnh quá hạn.

--------------------------------------------------------------------------------

## Kế hoạch triển khai chi tiết

### Thứ tự triển khai (5 giai đoạn, chia nhỏ chặng kiểm chứng)

1. **Giai đoạn 0 — Thí nghiệm thực địa (7 Phase 0 Spikes, cổng chặn bắt buộc trước khi viết mã ứng dụng Giai đoạn 2–3):** Hoàn tất 7 thí nghiệm `Spike 0.1–0.7` trên hạ tầng thật gồm `DS923+`, `DS918+` và một máy tính RIP Windows 7 SP1 (chạy song song trên các thiết bị độc lập). Lưu toàn bộ kết quả đo đạc trên Notion (không đẩy lên GitHub).
2. **Giai đoạn 1 — Khóa nền tảng repo và cổng kiểm chứng tự động:** Tạo tệp `VERSION`, giữ chuẩn đường dẫn tương đối `.agents/` trong `.agents/hooks.json`, mở rộng `scripts/tooling/verify.ps1` (miễn `\.env\.example$`, thêm `-Scope`, chuẩn hóa danh sách đuôi tệp, kiểm tra đường dẫn hook), và thiết lập `.github/workflows/ci.yml` (lọc vùng thay đổi + `gitleaks` + `actionlint` + smoke test Docker/bộ cài + `CI Gate`), `.github/workflows/security-weekly.yml`, `.github/workflows/release.yml` cùng `.github/release-checklist.md`. Gate đạt: `pwsh -File scripts/tooling/verify.ps1 -Scope Repo` thoát `0`.
3. **Giai đoạn 2 — Máy chủ Rust (`server/`) & Đóng gói Docker (`deploy/`):**
   * **Giai đoạn 2a (Lõi dữ liệu & miền):** Dựng Cargo workspace cấm `unwrap()`/`expect()`, migration `0001_initial_schema.sql` (`13` bảng `SQLite WAL`, `PRAGMA user_version`), `domain.rs` (kiểu đo, `build_safe_rel_path`), `error.rs`, `db.rs` và bộ unit test miền. Gate: `cargo fmt`, `cargo clippy`, `cargo test --workspace` và `verify.ps1` xanh.
   * **Giai đoạn 2b (Xác thực, tệp `#recycle`, API, SSE & báo cáo):** Dựng `config.rs`, `auth.rs` (RAM rate-limit, `X-Real-IP` loopback, `DEVICE_KEYS_FILE` tĩnh, bọc FFI `#[cfg(target_os = "linux")]` + stub kiểm thử Windows), `files.rs` (bọc syscall Linux + SMB2 nội bộ `#[cfg(target_os = "linux")]`, `Mutex<()>`, ngưỡng `5s` `(st_blocks, mtime)`, `.pw_tmp_<uuid>` + `FICLONE` + `SMB2 rename/del`, dọn tệp `XuatFile` sang `SanXuat/#recycle` theo `file_retention_days`), `nas_probe.rs`, `events.rs`, `reports.rs` (`POST` XLSX streaming `/data/tmp`), bộ route `routes/*` và `integration_api.rs`. Gate: `cargo test --workspace` + `verify.ps1` xanh.
   * **Giai đoạn 2c (Container & Sao lưu):** Dựng `deploy/Dockerfile`, `deploy/docker-compose.yml`, `deploy/.env.example`, `deploy/scripts/backup-sqlite.sh` và kiểm tra dựng image trên Linux/`DS923+`.
4. **Giai đoạn 3 — Máy trạm C# WPF `.NET Framework 4.8` (`client/`) & Bộ cài (`installer/`):** Dựng `PrintWork.Core` độc lập UI + `PrintWork.Core.Tests` (`LocalizationContractTests` đối chiếu 100% khóa trong `Strings.resx`) trước; tiếp theo xây `PrintWork.Desktop` (3 chế độ màu `Themes/*.xaml`, `Strings.resx`, 4 Window + 5 hộp thoại modal, `printwork.ico`) và `installer/` (`printwork-per-user.iss`, `win7-prereq-setup.ps1`). Gate: `pwsh -File scripts/tooling/verify.ps1` (hoặc `-Scope Repo,Client` trên Windows nếu không có môi trường Linux).
5. **Giai đoạn 4 — Nghiệm thu thực địa, đồng bộ tài liệu sống và phát hành `v1.0.0`:** Cài thử `v1.0.0-rc.1` kiểm toàn trình E2E (lưu báo cáo nghiệm thu trên Notion), trích bản thiết kế đã duyệt sang `docs/designs/printwork-v1-rebuild.md`, cập nhật đồng bộ `AGENTS.md`, `docs/domain.md`, `docs/designs/SITEMAP.md`, `docs/designs/lenh-san-xuat-va-bao-cao.md` (`superseded`), `README.md`, xác nhận `pwsh -File scripts/tooling/verify.ps1` thoát `0` trước khi gắn tag phát hành `v1.0.0`.

### Hợp đồng kỹ thuật đã khóa (Zero-Decision)

#### 1. Bảng tuyến REST API & SSE đầy đủ (`server/src/routes/*`)

| Nhóm | Phương thức & Đường dẫn | Vai trò | Hợp đồng tham số, thân yêu cầu & hành vi |
| --- | --- | --- | --- |
| Hệ thống | `GET /api/health` | Công khai (trước `426`) | Trả `{ status: "ok" \| "degraded", db_ok, manifest_ok, manifest_error, nas_probe_last_run_at, server_version, deployment_id }` |
| Cập nhật | `GET /api/version` | Công khai (trước `426`) | Đọc `/updates/release-manifest.json` đã kiểm đĩa; trả `{ latest_version, min_supported_version, filename, download_url, sha256, signature, release_notes }`; nếu manifest lỗi trả `503` |
| Cập nhật | `GET /api/updates/:filename` | Khóa thiết bị (**miễn cổng `426`**) | Truyền luồng tệp `.exe` trực tiếp từ `/updates`; không chặn bởi `X-PrintWork-Client-Version` thấp |
| Kênh đẩy | `GET /api/events` | Mọi vai trò đã đăng nhập | Hỗ trợ đồng thời SSE và WebSocket RFC 6455, gửi `stream_ready` kèm `deployment_id`, giữ nhịp 25 giây và lọc theo `session_id` và `ActorScope`. |
| Xác thực | `POST /api/auth/login` | Khóa thiết bị + RAM rate-limit | Nhận `{ username, password }`, kiểm định danh cụm nếu có, kiểm đếm sai 5 lần/15p rồi khóa 15p trên RAM, gọi KDC/LDAP và trả `{ token, expires_at, session_id, deployment_id, actor: { username, display_name, role_code } }`. |
| Xác thực | `POST /api/auth/logout`, `GET /api/auth/me` | Mọi vai trò đã đăng nhập | Đóng phiên hiện tại hoặc lấy thông tin phiên đang dùng |
| Dropzone | `GET /api/dropzone/files`, `POST /api/dropzone/files`, `POST /api/dropzone/files/remove` | Quản lý, Điều phối viên | Liệt kê khay chờ `dropzone_items` kèm `{ rel_path, size_bytes, modified_at, state: "ready" \| "writing" \| "attached" \| "stale_gt_7d" \| "missing", attached_order_code, added_at, added_by_display_name }`; thêm nhiều tệp hợp lệ từ `XuatFile` (chặn `#recycle`/tệp tạm/ngoài `XuatFile`); gỡ mục khỏi khay (giữ nháp đang gắn, không xóa đĩa) |
| Lệnh | `GET /api/orders` | Mọi vai trò (lọc theo quyền) | Phân trang `{ items, next_cursor }`; query: `limit` (mặc định `50`, tối đa `200`), `cursor` (Base64 cặp `(created_at, id)`), `scope` (`mine` \| `all`), `month` (`YYYY-MM`), `status`, `printer_id`, `assignee`, `performer`, `q`; mặc định chỉ trả `pending` + 30 ngày gần nhất (bỏ cửa sổ 30 ngày khi có `month`, `q`, hoặc `status=done\|cancelled`); mỗi dòng trả kèm `nas_status: { ds923, ds918, ds918_checked_at }` từ RAM, `delivery_seq`, `last_dispatched_at`, `delivery_summary` (Văn phòng) và `my_delivery` (máy xưởng đang gọi); `GET /api/order-statistics` trả cùng cấu trúc dòng |
| Lệnh | `GET /api/orders/:id` | Mọi vai trò (lọc theo quyền) | Trả chi tiết lệnh, `file_versions[]` (`version_no`, `path_source_type`, `file_name`, `file_rel_path`, `published_at`, `published_by_display_name`), `events[]`, `nas_status`, `delivery_summary`, `my_delivery` và `deliveries[]` (trạng thái từng máy của đợt giao hiện hành, chỉ Văn phòng) |
| Lệnh | `POST /api/orders/batch-draft` | Quản lý, Điều phối viên | Chọn N tệp `Dropzone` (`ready`) + thông số chung tùy chọn -> tạo N lệnh nháp `1-1` (`published_at = NULL`, `file_version = 0`) |
| Lệnh | `POST /api/orders` | Quản lý, Điều phối viên | Tạo 1 lệnh nháp nhập đường dẫn thủ công 2–6 đoạn trong `SanXuat` |
| Lệnh | `POST /api/orders/:id/duplicate` | Quản lý, Điều phối viên | Sao chép thông số sang lệnh nháp mới (`201 Created`), để trống `path_source_type` và `file_rel_path` |
| Lệnh | `PATCH /api/orders/:id` | Quản lý, Điều phối viên | Thân gồm `expected_revision`, trường sửa và `reason_code`/`reason_text`; khóa trên lệnh `done`/`cancelled` (`422`); cấm truyền `printer_id` sau phát hành (`422`); `material_id` không gửi là giữ nguyên, `null` là để trống và chỉ dùng được trên Nháp (lệnh đã phát hành trả `400 validation_failed`); cặp máy in và vật liệu không đổi thì không kiểm lại còn dùng và tương thích (khổ cuộn vẫn kiểm), nên Nháp có mục đã ngừng dùng vẫn sửa được trường khác; sửa 1 trong 6 thông số in đặt lại `seen_at = NULL` và phát cảnh báo xưởng |
| Lệnh | `POST /api/orders/:id/publish` | Quản lý, Điều phối viên | Nhận `{ expected_revision }`; kiểm đủ thông số bắt buộc; chuyển tệp `Dropzone` sang `SanXuat/<YYYY-MM-DD>/` thành `V1` hoặc giữ nguyên đường dẫn `manual`; phát `orders_changed` |
| Lệnh | `POST /api/orders/:id/replace-file` | Quản lý, Điều phối viên | Nhận `{ expected_revision, dropzone_rel_path, reason_code, reason_text }`; chặn `422` nếu `file_version = 0`, `done`, `cancelled`; `FICLONE` tạo `V(N+1)`, gỡ mục khỏi khay Dropzone (không xóa tệp trong `XuatFile`), reset `seen_at`, phát `order_urgent_alert` |
| Lệnh | `POST /api/orders/:id/change-printer` | Quản lý, Điều phối viên | Nhận `{ expected_revision, printer_id, material_id?, reason_code, reason_text }`; có `material_id` thì đổi cả hai trong một giao dịch, chỉ kiểm cặp mới (còn dùng, tương thích, khổ cuộn) và ghi một sự kiện `printer_changed`; bỏ trống hoặc `null` thì giữ vật liệu cũ; máy in không đổi mà vật liệu khác thì trả `400 validation_failed` (chỉ đổi vật liệu dùng `PATCH`); chặn `422` nếu `file_version = 0`, `done`, `cancelled` hoặc tệp đã mất trên đĩa; giữ nguyên `file_rel_path`, reset `seen_at`, phát `order_urgent_alert` |
| Lệnh | `POST /api/orders/:id/seen` | Nhân viên in (của lệnh) | Nhận `{ expected_file_version }`; cập nhật `seen_at`, **không tăng `orders.revision`**; nếu lệnh đã lên `file_version > expected_file_version` thì bỏ qua êm (`200 OK`); ghi luôn mốc đã xem của máy đang gọi trong `order_deliveries` |
| Giao lệnh | `POST /api/deliveries/ack` | Nhân viên in (của bản giao), qua `workshop_lan` | Bắt buộc `X-PrintWork-Deployment-Id` và `X-PrintWork-Device-Id` hợp lệ. Nhận `{ items: [1..50] }`, mỗi phần tử `{ delivery_id, order_id, delivery_seq, file_version, milestone: "received" \| "seen", queued_offline? }`; trả `results[]` với `status` là `applied`, `already_applied`, `ignored_stale` hoặc `rejected`; idempotent theo `(delivery_id, milestone)`, không tăng `orders.revision`. Hợp đồng ở [Giao lệnh ba mốc](printwork-v1x-delivery-milestones.md) |
| Lệnh | `POST /api/orders/:id/complete` | Nhân viên in (của lệnh), Quản lý, Điều phối viên | Nhận `{ expected_revision, reason_code, reason_text }`; Nhân viên in/Quản lý miễn lý do; Điều phối viên bấm hộ bắt buộc lý do; bật `has_post_finalize_changes` nếu tháng của `done_at` đã chốt |
| Lệnh | `POST /api/orders/:id/reopen` | Quản lý, Điều phối viên | Nhận `{ expected_revision, reason_code, reason_text }`; chuyển `done` -> `pending`, đặt `done_at = NULL`, `seen_at = NULL`, bật `has_post_finalize_changes` nếu tháng đã chốt, phát cảnh báo |
| Lệnh | `POST /api/orders/:id/cancel` | Quản lý, Điều phối viên | Nhận `{ expected_revision, reason_code, reason_text }`; chuyển sang `cancelled`; nếu sau phát hành thì đưa tệp `dropzone` (không dùng chung) vào `SanXuat/#recycle`, bật cờ sai lệch nếu đã chốt, phát cảnh báo |
| Lệnh | `POST /api/orders/:id/soft-delete` | Quản lý, Điều phối viên | Nhận `{ expected_revision, reason_code, reason_text, cancel_first? }` (dùng `POST` thay `DELETE` để truyền JSON body chuẩn trên `.NET 4.8`); chỉ cho phép lệnh `cancelled`; với `cancel_first: true` cho phép cả lệnh đã phát hành chưa hủy, được hủy trong cùng giao dịch; đặt `deleted_at` |
| Báo cáo & Excel | `GET /api/reports/monthly`, `POST /api/reports/monthly/:year_month/finalize` | Quản lý, Điều phối viên | Xem theo `done_at` (`Asia/Ho_Chi_Minh`) và tạo bản chốt bất biến (`revision_no`); bản mới có `has_post_finalize_changes = 0`; mỗi bản có `kind` và `changed_orders` ([#210](printwork-v1x-catalog-and-order-statistics.md#loại-bản-chốt-số-lệnh-lệch-và-tự-chốt-210)) |
| Báo cáo & Excel | `POST /api/reports/monthly/:id/xlsx`, `POST /api/exports/xlsx` | Quản lý, Điều phối viên | Client truyền `{ filters, labels: { sheet_summary, sheet_details, col_... } }`, nhãn lấy từ `Strings.resx` (Rust giữ fallback tiếng Anh thuần ASCII); stream `.xlsx` từ `$DATA_DIR/tmp`. Riêng bản chốt nhận thêm `columns` và `sort` tùy chọn, luôn xuất đủ dòng nên `filters` không có tác dụng ([đặc tả xuất](#3-schema-manifest-cập-nhật-chữ-ký-rsa-sha256-device_keys_file-sse--xlsx)) |
| Báo cáo & Excel | `GET /api/export-templates`, `PUT /api/export-templates/:id`, `DELETE /api/export-templates/:id` | Quản lý, Điều phối viên | Mẫu xuất của chính tài khoản đang đăng nhập, `id` là UUID do client tạo; cả ba trả `{ templates: [{ id, name, screen, filter, scope, sort: [{ key, dir }], columns }] }` theo thứ tự đã lưu. `PUT` nhận mẫu không có `id`: mẫu mới vào cuối, mẫu có sẵn thay tại chỗ. `DELETE` với `id` không có vẫn trả `200`. Giới hạn: 50 mẫu, `name` 1 đến 60 ký tự, `filter` tối đa 2.000 ký tự, `screen`, `scope` và mỗi khóa khớp `[A-Za-z0-9_]{1,32}` (`scope` được là `null`), `sort` tối đa 32 mức `asc` hoặc `desc`, `columns` 1 đến 32 khóa, khóa không trùng, thân tối đa 32 KiB, mỗi mẫu khi lưu tối đa 16 KiB và lồng tối đa 16 cấp; sai trả `400 validation_failed`. `name` được cắt khoảng trắng hai đầu, còn lại chữ trả về đúng như đã gõ, nên nơi hiển thị phải coi là dữ liệu không tin cậy. Trường lạ được giữ, riêng số trong đó có thể mất độ chính xác. Dữ liệu đã lưu không đọc được thì trả `500 internal_error` và không bị ghi đè |
| Quản trị | `GET /api/catalogs/:kind`, `POST /api/catalogs/:kind`, `PATCH /api/catalogs/:kind/:id`, `GET/PUT /api/catalogs/printers/:id/materials` | Mọi vai trò (`GET`), Quản lý (ghi) | Quản lý `printers`, `materials`, `post-processes` và ma trận tương thích `printer_materials` |
| Quản trị | `GET /api/admin/settings`, `PUT /api/admin/settings` | Quản lý | Đọc và cập nhật `file_retention_days` (`0..365`, mặc định `14`; `0` = tắt dọn định kỳ) và `monthly_auto_close` (mặc định tắt); `PUT` chỉ đổi trường được gửi ([#210](printwork-v1x-catalog-and-order-statistics.md#loại-bản-chốt-số-lệnh-lệch-và-tự-chốt-210)) |
| Quản trị | `GET /api/admin/sessions`, `POST /api/admin/sessions/:id/revoke`, `POST /api/admin/sessions/revoke-all` | Quản lý | Liệt kê phiên và thu hồi tức thì 2 chế độ (từng phiên hoặc toàn bộ) kèm đẩy `session_revoked` |
| Quản trị | `GET /api/admin/diagnostics` | Quản lý | Trả phiên bản và định danh cụm, trạng thái dịch vụ ảnh và NAS, số kết nối SSE/WS và trạng thái cấu hình AD. |

#### 2. Tập mã đóng thuần ASCII (`error_code`, `ReasonCode`, `event_type`, `RoleCode`, `NasState`)

* **`RoleCode`:** `"manager"`, `"coordinator"`, `"operator"`.
* **`NasState`:** `"in_dropzone"`, `"syncing"`, `"ready"`, `"cleaned_or_missing"`, `"probe_unavailable"`.
* **`ReasonCode`:** `"manager_override"`, `"customer_file_updated"`, `"print_defect_reprint"`, `"printer_maintenance_switch"`, `"printer_load_balance"`, `"customer_cancelled"`, `"duplicate_order"`, `"data_entry_correction"`, `"late_completion_cover"`, `"custom"`.
* **`event_type`:** `"draft_created"`, `"draft_duplicated"`, `"published"`, `"file_replaced"`, `"printer_changed"`, `"edited"`, `"completed"`, `"reopened"`, `"cancelled"`, `"soft_deleted"`.
* **`error_code` (ánh xạ HTTP):** nguồn đầy đủ là `ErrorCode::ALL` trong `server/src/error.rs` (`39` mã từ ADR #211) và `ServerCodes.ErrorCodes` phía máy trạm; danh sách dưới đây ghi các mã của v1.0 và của giao lệnh.
  * `400`: `"validation_failed"`, `"file_too_long_or_invalid"`.
  * `401`: `"device_key_required"`, `"device_key_invalid"`, `"ad_invalid_credentials"`, `"session_expired"`, `"session_revoked"`.
  * `403`: `"ad_role_unmapped"`, `"ad_role_conflict"`, `"forbidden_role"` (v1.0 dùng `"ad_ou_forbidden"`, đã bỏ từ v1.1), `"delivery_device_mismatch"` (ADR #211).
  * `404`: `"order_not_found"`, `"catalog_item_not_found"`, `"delivery_not_found"` (ADR #211).
  * `409`: `"revision_conflict"`, `"file_version_conflict"`.
  * `422`: `"roll_width_exceeded"`, `"material_incompatible"`, `"printer_change_forbidden_after_publish"`, `"order_immutable_in_status"`, `"file_writing_in_progress"`, `"file_already_attached"`, `"file_missing_for_operation"`.
  * `423`: `"ad_account_locked"`.
  * `426`: `"client_upgrade_required"`.
  * `429`: `"auth_rate_limited"`.
  * `500`: `"internal_error"`.
  * `503`: `"ad_unavailable"`, `"manifest_unavailable"`.

#### 3. Schema Manifest cập nhật, chữ ký `RSA-SHA256`, `DEVICE_KEYS_FILE`, `SSE` & `XLSX`

* **Schema `/updates/release-manifest.json`:** `{ "latest_version": "1.0.0", "min_supported_version": "1.0.0", "filename": "PrintWork-Setup-1.0.0-x64.exe", "sha256": "<64_hex_lowercase>", "signature": "<base64_rsa_sha256>", "release_notes": "..." }`. `GET /api/version` trả thêm `"download_url": "/api/updates/<filename>"`.
* **Quy ước ký cập nhật:** Chuỗi byte UTF-8 cần ký chính xác là `"{latest_version}:{sha256_lowercase}"` (không có tiền tố `v` trước `latest_version`, `sha256` gồm 64 ký tự hex viết thường); ký bằng `openssl dgst -sha256 -sign` với khóa riêng `RSA-SHA256` (3072-bit PKCS#1 v1.5) từ GitHub Secret `PRINTWORK_SIGNING_PRIVATE_KEY` và mã hóa **Base64**; máy trạm xác thực bằng `RSACryptoServiceProvider` đối chiếu 1 khóa công khai ghim cứng trong `TrustedUpdateKeys.cs`.
* **Schema `DEVICE_KEYS_FILE`:** Tệp JSON đọc tĩnh lúc khởi động container có dạng map `{ "<device_id>": "<sha256_hex_lowercase_of_raw_key>" }`.
* **Schema gói tin `GET /api/events` (SSE & WS):** JSON `{ "type": "orders_changed" | "order_urgent_alert" | "session_revoked", "order_id": <i64|null>, "target_username": <string|null>, "old_performer_username": <string|null>, "session_id": <i64|null>, "file_version": <i32|null>, "alert_kind": "file_replaced" | "printer_changed" | "order_cancelled" | "order_reopened" | null }`. Khi `PATCH` đổi `performer_username`, máy chủ đẩy `orders_changed` cho cả `old_performer_username` và `new_performer_username`. Trên `.NET 4.8`, `SseEventListener.cs` bắt buộc dùng `HttpCompletionOption.ResponseHeadersRead` và `Timeout = Timeout.InfiniteTimeSpan`.
* **Đặc tả xuất `XLSX` 2 trang tính:**
  * Sheet 1 (`Summary` mặc định / client truyền `Tổng hợp theo thợ in` từ `Strings.resx`): `Nhân viên in`, `Số lệnh hoàn thành`, `Tổng diện tích (m²)` (lưu số thực định dạng `0.00`).
  * Sheet 2 (`OrderDetails` mặc định / client truyền `Chi tiết lệnh` từ `Strings.resx`): mặc định gồm `Mã lệnh`, `Khách hàng`, `Điều phối viên`, `Nhân viên in`, `Máy in`, `Vật liệu`, `Gia công`, `Rộng (mm)`, `Dài (mm)`, `Số lượng`, `Diện tích (m²)`, `Phiên bản`, `Ngày nhận`, `Thời điểm giao dự kiến`, `Thời điểm hoàn thành`, `Ghi chú`, xếp theo thời điểm hoàn thành. `/api/exports/xlsx` thêm cột vùng mạng ở cuối cho Quản lý. Tên trùng Sheet 1 (không phân biệt hoa thường) thì đổi thành `OrderDetails`, hoặc `OrderDetails2` khi Sheet 1 đã mang tên `OrderDetails`.
  * Bản chốt tháng (`POST /api/reports/monthly/:id/xlsx`) nhận thêm hai trường tùy chọn cho Sheet 2; không gửi thì tệp như mặc định. Sheet 1 không đổi theo hai trường này, tổng diện tích luôn cộng từ mm² gốc của mọi dòng:
    * `columns`: mảng khóa, đúng thứ tự trong tệp. Khóa cho phép: `code, customer, assignee, performer, printer, material, finishes, dims, qty, area, version, received, due, doneAt, note`; `dims` ghi hai cột rộng và dài. Bắt buộc có `code, customer, performer, area, doneAt`.
    * `sort`: mảng `{ key, dir }`, `dir` là `asc` hoặc `desc`, cùng các khóa trên. Chữ xếp như bảng của Client (`Intl.Collator("vi")`): `ă`, `â`, `đ`, `ê`, `ô`, `ơ`, `ư` là chữ riêng đứng sau chữ không dấu tương ứng; dấu thanh rồi tới hoa thường chỉ phân định khi các chữ giống nhau; chữ số so từng ký tự (`In 10` trước `In 2`). Thợ in trùng tên tách theo tên đăng nhập. Số và ngày so theo giá trị, `dims` so theo rộng nhân dài. Ô trống luôn ở cuối, cả khi `desc`, như bảng của Client. Dòng bằng nhau giữ thứ tự mặc định (thời điểm hoàn thành, rồi ID lệnh), khác bảng của Client chỉ theo ID lệnh.
    * Khóa lạ (gồm `zone`), khóa trùng, thiếu cột bắt buộc hoặc `dir` sai: `400 validation_failed`, không tạo tệp.
  * Chống Formula Injection: mọi chuỗi ô text bắt đầu bằng `=`, `+`, `-`, `@`, `\t`, `\r` được thêm tiền tố `'`.

### Danh mục tệp dự kiến (khung tham chiếu mở khóa sau Phase 0 Spikes)

> **Lưu ý:** Danh sách **`51` mục (`86` tệp tính cả cặp `.xaml`/`.xaml.cs`)** dạng allowlist phẳng dưới đây làm ranh giới tạo/sửa tệp sau Giai đoạn 0. Tên crate xác thực (`Spike 0.5`), giao thức đẩy (`Spike 0.1`), giao thức probe qua Tailscale tới `DS918+` (`Spike 0.4`) và nhánh tạo tệp trên `/volume1` (`Spike 0.2`) được khóa chính thức từ kết quả đo thực địa Giai đoạn 0.

#### Nhóm A — Nền tảng repository, đồng bộ tài liệu sống và CI/CD

##### 1. `VERSION` (`Create`)
* **Loại / Phạm vi:** Tệp phiên bản chuẩn gốc repo.
* **Thay đổi & Lý do:** Lưu duy nhất chuỗi SemVer (`1.0.0-rc.1` khi thử nghiệm, nâng `1.0.0` khi phát hành) để đồng bộ giữa Git tag, Docker image `printwork-server:X.Y.Z`, `release-manifest.json` và bộ cài Windows.

##### 2. `.agents/hooks.json` (`Keep & Validate`)
* **Loại / Phạm vi:** Cấu hình hook bảo vệ lệnh shell.
* **Thay đổi & Lý do:** Antigravity chạy lệnh trong `hooks.json` với thư mục làm việc là `.agents/` (thư mục chứa `hooks.json`), nên giữ nguyên đường dẫn `./hooks/pre-tool-guard.ps1` ở dòng 9 và bổ sung kiểm tra tự động trong `scripts/tooling/verify.ps1` để bảo đảm mọi tệp `-File` trong `.agents/hooks.json` đều tồn tại tương đối theo `.agents/`.

##### 3. `scripts/tooling/verify.ps1` (`Modify`)
* **Loại / Phạm vi:** Gate kiểm chứng tự động cục bộ và CI (Lớp 1 Kim tự tháp Niềm tin).
* **Thay đổi & Lý do:** Giữ nguyên kiểm tra LF cho `server/migrations/*.sql`, SemVer `VERSION`, SSoT và `cargo`/`dotnet`, đồng thời bổ sung chính xác:
  1. Miễn trừ `\.env\.example$` khỏi `$forbiddenPatterns` để cho phép lưu `deploy/.env.example`.
  2. Thêm tham số `-Scope All | Repo | Server | Client` (mặc định `All`) để tách luồng kiểm tra trên CI Linux vs Windows; khi chạy cục bộ trên Windows, khối Rust gọi `cargo fmt`, `clippy` và `cargo test --workspace` trên tầng logic/hợp đồng (nhánh syscall Linux bọc sau `#[cfg(target_os = "linux")]`).
  3. Tách rạch ròi hai danh sách phần mở rộng: giữ nguyên 15 đuôi `$codeExtensions` hiện hữu (`.rs`, `.cs`, `.xaml`, `.ps1`, `.sql`, `.sh`, `.py`, v.v.) và mở rộng chặn dấu tiếng Việt sang `.toml`, `.yml`, `.yaml`, `.iss`, `.csproj`, `.sln`, `.props`, `.config`, `.manifest` và tên tệp `Dockerfile` qua `[System.IO.Path]::GetFileName` (chỉ miễn dấu tiếng Việt cho `.resx`, `.Designer.cs`, `.md`); đồng thời bổ sung `.iss`, `.csproj`, `.sln`, `.props`, `.config`, `.manifest`, `Dockerfile` vào `$textExtensions` quét emoji (kiểm mọi tệp trong danh sách mở rộng này, **không miễn `.md`**); kiểm tra mọi đường dẫn `-File` trong `.agents/hooks.json` hợp lệ tính từ thư mục `.agents/`.

##### 4. `docs/designs/printwork-v1-rebuild.md` (`Create`)
* **Loại / Phạm vi:** Living spec chính thức của PrintWork v1.0 trên GitHub.
* **Thay đổi & Lý do:** Chuyển bản đặc tả đã qua kiểm duyệt từ `.dev/egm/printwork-v1-rebuild.md` sang `docs/designs/printwork-v1-rebuild.md` với trạng thái `approved` ở Giai đoạn 4.

##### 5. `AGENTS.md` (`Modify`)
* **Loại / Phạm vi:** Quy tắc hợp nhất của AI Agent.
* **Thay đổi & Lý do:** Cập nhật đồng bộ phần môi trường và chính sách cập nhật với v1.0 (`Shared Folder Sync` cho `SanXuat`, cổng chặn cứng `HTTP 426` dưới `min_supported_version`, xác thực chữ ký `RSA-SHA256` + `SHA-256`).

##### 6. `docs/domain.md` (`Modify`)
* **Loại / Phạm vi:** Tài liệu sống về quy tắc nghiệp vụ.
* **Thay đổi & Lý do:** Đồng bộ hóa với đặc tả v1.0: Shared Folder Sync `SanXuat to NAS-WS`, giữ tệp ở `Dropzone` tới khi `Phát hành`, đường dẫn thủ công 2–6 đoạn và đường dẫn mới `SanXuat/<YYYY-MM-DD>/`, dọn tệp PrintWork vào `SanXuat/#recycle` theo `file_retention_days`, kiểm OU lúc đăng nhập + phiên 8–12 giờ + thu hồi 2 chế độ, quyền hỗ trợ chéo giữa các Điều phối viên, xóa mềm lệnh đã hủy, chặn tuyệt đối dưới `min_supported_version` (`HTTP 426`), và loại bỏ các phân hệ đã cắt gọn.

##### 7. `docs/designs/lenh-san-xuat-va-bao-cao.md` (`Modify`)
* **Loại / Phạm vi:** Đặc tả kiến trúc v0 đã lưu trữ.
* **Thay đổi & Lý do:** Cập nhật nhãn trạng thái sang `superseded` ở phần đầu tài liệu và gắn liên kết sang `docs/designs/printwork-v1-rebuild.md`.

##### 8. `docs/designs/SITEMAP.md` (`Modify`)
* **Loại / Phạm vi:** Chỉ mục living specs trên GitHub.
* **Thay đổi & Lý do:** Chuyển trạng thái dòng đặc tả v0 sang `superseded` và thêm bản ghi `docs/designs/printwork-v1-rebuild.md` ở trạng thái `approved`.

##### 9. `README.md` (`Modify`)
* **Loại / Phạm vi:** Hướng dẫn tổng quan và vận hành repository.
* **Thay đổi & Lý do:** Bổ sung hướng dẫn build/test cho máy chủ Rust (`cargo`) và client WPF (`.NET Framework 4.8`), quy trình triển khai Docker + tạo `/volume1/Setup/PrintWork/config/krb5.conf` + `DEVICE_KEYS_FILE` + đồng bộ cặp `.exe` và `release-manifest.json` lên `/updates` của `DS923+`, hướng dẫn bật Hyper Backup mã hóa phía máy khách lên Google Drive, và cập nhật bảng liên kết living specs v1.0.

##### 10. `.github/workflows/ci.yml` (`Create`)
* **Loại / Phạm vi:** GitHub Actions Continuous Integration gọn nhẹ. Từ ADR #66 (2026-12-06) mỗi phiên làm trên một worktree và nhánh riêng, vào `main` qua Pull Request; không còn push thẳng `main`.
* **Thay đổi & Lý do:**
  * `ci.yml` chạy trên mọi push lên `main` và Pull Request: job `repo-and-security` chạy `verify.ps1 -Scope Repo`, quét bí mật `gitleaks` và kiểm cú pháp workflow bằng `actionlint`; kích hoạt theo vùng thay đổi các job Linux `server-linux` (`verify.ps1 -Scope Server`) và `docker-smoke` (build `deploy/Dockerfile` và gọi `/api/health`); gộp vào check **`CI Gate`**. Client WPF Windows được kiểm bằng `verify.ps1` và `ui-smoke.ps1` cục bộ trong worktree của phiên trước khi push nhánh và merge PR, và đóng gói/ký ở release tag.

##### 11. `.github/workflows/release.yml` (`Create`) và `.github/release-checklist.md` (`Create`)
* **Loại / Phạm vi:** GitHub Actions Release Pipeline và mẫu checklist phát hành tiếng Việt.
* **Thay đổi & Lý do:** Kích hoạt khi gắn Git tag `vX.Y.Z`: đối chiếu khớp `VERSION` và cấm bỏ qua ngầm mọi thành phần (`Cargo.toml`, `deploy/Dockerfile`, `client/PrintWork.sln`, `installer/printwork-per-user.iss`, `TrustedUpdateKeys.cs`); quét bí mật `gitleaks`, `cargo audit` và lỗ hổng NuGet; build Docker image `printwork-server:X.Y.Z` và smoke test `/api/health` trước khi đóng gói `.tar.gz`; biên dịch bộ cài Inno Setup x64 ở bước sạch, sau đó chạy **bước ký cô lập** chỉ nạp `PRINTWORK_SIGNING_PRIVATE_KEY` để kiểm tra `min_supported_version <= latest_version`, tính `SHA-256`, ký `"{latest_version}:{sha256_lowercase}"` rồi **tự đối chiếu chữ ký `RSA-SHA256` với khóa công khai ghim trong `TrustedUpdateKeys.cs`**; cuối cùng xuất `release-manifest.json` và GitHub Release kèm nội dung tiếng Việt từ `.github/release-checklist.md` để vận hành tự triển khai lên `DS923+`.

#### Nhóm B — Máy chủ Rust trên `DS923+` (`server/`)

##### 12. `Cargo.toml` (`Create`)
* **Loại / Phạm vi:** Cấu hình Cargo Workspace gốc repo.
* **Thay đổi & Lý do:** Khai báo thành viên workspace `server`, thống nhất edition và cấu hình lint mặc định cấm `.unwrap()` / `.expect()`.

##### 13. `server/Cargo.toml` (`Create`)
* **Loại / Phạm vi:** Manifest gói máy chủ Rust `printwork-server`.
* **Thay đổi & Lý do:** Khai báo các crate phụ thuộc: `axum`, `tokio`, `tokio-util` (feature `io` để stream tệp `/data/tmp`), `tokio-tungstenite` (nhánh dự phòng RFC 6455 WS), `rusqlite` (`bundled`), `serde`, `serde_json`, `rust_xlsxwriter`, `unicode-normalization`, `sha2`, `rand`, `tracing`, `tracing-subscriber`; đặt `nix` (hoặc `libc`) vào dependency đích Linux (`[target.'cfg(target_os = "linux")'.dependencies]`) kèm binding `krb5`/LDAP GSSAPI xác nhận từ Spike 0.5.

##### 14. `server/migrations/0001_initial_schema.sql` (`Create`)
* **Loại / Phạm vi:** Schema SQLite WAL (chuẩn xuống dòng LF).
* **Thay đổi & Lý do:** Bật `PRAGMA journal_mode = WAL;` (các PRAGMA theo kết nối do `db.rs` thiết lập), quản lý phiên bản migration qua `PRAGMA user_version`, quy ước mọi dấu thời gian `*_at`/`expires_at` kiểu `INTEGER` (Unix epoch ms UTC), `received_date` kiểu `TEXT` (`YYYY-MM-DD`), `year_month` kiểu `TEXT` (`YYYY-MM`), cờ boolean kiểu `INTEGER NOT NULL DEFAULT 0 CHECK (x IN (0,1))`, các FK dùng `ON DELETE RESTRICT`, và tạo 13 bảng + chỉ mục:
  1. `printers`: `id INTEGER PK`, `code TEXT UNIQUE NOT NULL`, `name TEXT NOT NULL`, `max_width_mm INTEGER NOT NULL`, `active INTEGER NOT NULL DEFAULT 1`, `sort_order INTEGER NOT NULL`, `created_at INTEGER NOT NULL`.
  2. `materials`: `id INTEGER PK`, `name TEXT UNIQUE NOT NULL`, `active INTEGER NOT NULL DEFAULT 1`, `sort_order INTEGER NOT NULL`, `created_at INTEGER NOT NULL`.
  3. `printer_materials`: `(printer_id INTEGER, material_id INTEGER)` PK (FK tới `printers`, `materials`).
  4. `post_processes`: `id INTEGER PK`, `name TEXT UNIQUE NOT NULL`, `active INTEGER NOT NULL DEFAULT 1`, `sort_order INTEGER NOT NULL`, `created_at INTEGER NOT NULL`.
  5. `sessions`: `id INTEGER PK`, `token_hash TEXT UNIQUE NOT NULL`, `username TEXT NOT NULL`, `display_name TEXT NOT NULL`, `role_code TEXT NOT NULL`, `device_id TEXT NOT NULL`, `created_at INTEGER NOT NULL`, `expires_at INTEGER NOT NULL`, `revoked_at INTEGER NULL`, `revoked_by TEXT NULL`.
  6. `app_settings`: `key TEXT PK`, `value TEXT NOT NULL`, `updated_at INTEGER NOT NULL`, `updated_by_username TEXT NOT NULL` (khởi tạo `file_retention_days = "14"`).
  7. `order_sequences`: `year INTEGER PK`, `last_seq INTEGER NOT NULL`.
  8. `orders`: `id INTEGER PK`, `code TEXT UNIQUE NOT NULL`, `customer_name TEXT NULL`, `assignee_username TEXT NOT NULL`, `assignee_display_name TEXT NOT NULL`, `performer_username TEXT NULL`, `performer_display_name TEXT NULL`, `received_date TEXT NULL`, `printer_id INTEGER NULL` (FK), `material_id INTEGER NULL` (FK), `width_mm INTEGER NULL`, `height_mm INTEGER NULL`, `quantity INTEGER NULL`, `area_mm2 INTEGER NULL`, `dim_unit TEXT NOT NULL DEFAULT 'mm'`, `area_unit TEXT NOT NULL DEFAULT 'm2'`, `path_source_type TEXT NULL CHECK (path_source_type IN ('dropzone','manual'))`, `dropzone_rel_path TEXT NULL`, `pending_dropzone_cleanup_path TEXT NULL`, `file_rel_path TEXT NULL`, `file_version INTEGER NOT NULL DEFAULT 0`, `published_at INTEGER NULL`, `file_published_at INTEGER NULL`, `status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending','done','cancelled'))`, `seen_at INTEGER NULL`, `done_at INTEGER NULL`, `deleted_at INTEGER NULL`, `notes TEXT NULL`, `revision INTEGER NOT NULL DEFAULT 1`, `created_at INTEGER NOT NULL`, `updated_at INTEGER NOT NULL` (các cột `NULL`able trên phục vụ lệnh Nháp `published_at IS NULL` và `Nhân bản`; bắt buộc đủ trước khi `publish`).
  9. `order_file_versions`: `id INTEGER PK`, `order_id INTEGER NOT NULL` (FK), `version_no INTEGER NOT NULL`, `path_source_type TEXT NOT NULL CHECK (path_source_type IN ('dropzone','manual'))`, `file_name TEXT NOT NULL`, `file_rel_path TEXT NOT NULL`, `published_at INTEGER NOT NULL`, `published_by_display_name TEXT NOT NULL`, UNIQUE `(order_id, version_no)` (bỏ 3 cột trùng `published_by_username`/`reason_code`/`reason_text` vì đã ghi trong `order_events`).
  10. `order_post_processes`: `(order_id INTEGER, post_process_id INTEGER)` PK (FK tới `orders`, `post_processes`).
  11. `order_events`: `id INTEGER PK`, `order_id INTEGER NOT NULL` (FK), `event_type TEXT NOT NULL`, `actor_username TEXT NOT NULL`, `actor_display_name TEXT NOT NULL`, `reason_code TEXT NULL`, `reason_text TEXT NULL`, `before_json TEXT NULL`, `after_json TEXT NULL`, `created_at INTEGER NOT NULL`.
  12. `monthly_reports`: `id INTEGER PK`, `year_month TEXT NOT NULL`, `revision_no INTEGER NOT NULL`, `created_by_username TEXT NOT NULL`, `created_by_display_name TEXT NOT NULL`, `total_orders INTEGER NOT NULL`, `total_area_mm2 INTEGER NOT NULL`, `has_post_finalize_changes INTEGER NOT NULL DEFAULT 0`, `created_at INTEGER NOT NULL`, UNIQUE `(year_month, revision_no)`. Migration `0010` thêm `kind`, `changes_tracked`, bảng `monthly_report_changes (report_id, order_id)` và chỉ mục `idx_monthly_report_items_order(order_id)`.
  13. `monthly_report_items`: `id INTEGER PK`, `report_id INTEGER NOT NULL` (FK), `order_id INTEGER NOT NULL`, `order_code TEXT NOT NULL`, `customer_name TEXT NOT NULL`, `assignee_username TEXT NOT NULL`, `assignee_display_name TEXT NOT NULL`, `performer_username TEXT NOT NULL`, `performer_display_name TEXT NOT NULL`, `printer_code TEXT NOT NULL`, `printer_name TEXT NOT NULL`, `material_name TEXT NOT NULL`, `width_mm INTEGER NOT NULL`, `height_mm INTEGER NOT NULL`, `quantity INTEGER NOT NULL`, `area_mm2 INTEGER NOT NULL`, `done_at INTEGER NOT NULL`.
  * **Chỉ mục bắt buộc:** `idx_orders_queue(status, deleted_at, done_at)`, `idx_orders_performer(performer_username, status, deleted_at)`, `idx_orders_file_rel_path(file_rel_path)`, `idx_order_events_order(order_id, created_at)`, `idx_sessions_username(username, revoked_at)`, `idx_sessions_device(device_id, revoked_at)`, `idx_monthly_report_items_report(report_id)`.

##### 15. `server/src/main.rs` (`Create`)
* **Loại / Phạm vi:** Điểm khởi chạy dịch vụ máy chủ.
* **Thay đổi & Lý do:** Nạp cấu hình, tạo `$DATA_DIR/tmp`, mở `SQLite WAL`, kiểm tra/chạy migration (`PRAGMA user_version`), kiểm chứng `/updates/release-manifest.json`, quét `SanXuat` đồng bộ `order_sequences.last_seq`, dọn tệp `Dropzone` mồ côi dựa vào `orders.pending_dropzone_cleanup_path`, dọn tệp tạm `.pw_tmp_*` quá 1 giờ, khởi động các tác vụ nền (đối soát Dual-NAS trên RAM qua Tailscale, dọn `V(N)` tự phục hồi và dọn tệp `Dropzone` quá `file_retention_days` sang `SanXuat/#recycle`, dọn phiên hết hạn, tự chốt báo cáo tháng trước khi công tắc bật), và lắng nghe duy nhất `PUBLIC_LISTEN_ADDR` (`127.0.0.1:8080`) cho DSM Reverse Proxy.

##### 16. `server/src/config.rs` (`Create`)
* **Loại / Phạm vi:** Nạp và kiểm chứng cấu hình môi trường.
* **Thay đổi & Lý do:**
  * Biến bắt buộc: `PUBLIC_LISTEN_ADDR` (mặc định `127.0.0.1:8080`), `DATA_DIR`, `DROPZONE_DIR` (`/mnt/volume1/XuatFile`), `SANXUAT_DIR` (`/mnt/volume1/SanXuat`), `UPDATES_DIR`, `DS923_SMB_HOST` (mặc định `127.0.0.1`), `DS923_SMB_USERNAME` (`printwork-svc`), `DS923_SMB_SECRET_FILE`, `WORKSHOP_TAILSCALE_PROBE_TARGET` (`100.111.97.82`), `WORKSHOP_PROBE_USERNAME` (`printwork-probe`), `WORKSHOP_PROBE_SECRET_FILE`, `AD_REALM`, `AD_LDAP_URL` (`ldap://NAS.adver-tt.local:389`), `AD_BASE_DN`, `MIN_SUPPORTED_VERSION` (fallback khi chưa có manifest), `VERSION_FILE`.
  * Biến có giá trị mặc định gồm `DROPZONE_STABLE_SECS=5`, `V_CLEANUP_BUFFER_SECS=120`, `NAS_PROBE_INTERVAL_SECS=15` và `NAS_PROBE_TIMEOUT_MS=2000`. Từ v1.x, đặt `DEPLOYMENT_ID` bắt buộc bằng UUID v4 cấp cho cụm và giữ ổn định qua cập nhật thông thường.

##### 17. `server/src/domain.rs` (`Create`)
* **Loại / Phạm vi:** Kiểu dữ liệu và luật bất biến miền.
* **Thay đổi & Lý do:** Cưỡng chế bằng kiểu Rust cho `Mm(u32)` (`width_mm <= 100_000`, `height_mm <= 1_000_000`), `AreaMm2(i64)` (tích kiểm tràn nằm gọn `i64`), `ActorScope` (`Manager`, `Coordinator(username)`, `Operator(username)`), `RelativeSanXuatPath`, `OrderStatus`, `RoleCode`, `ReasonCode`, `NasState`, ma trận chuyển trạng thái hợp lệ và kiểm tra khổ cuộn. Đặc tả hàm `build_safe_rel_path`: chuẩn hóa Unicode NFC, thay ký tự cấm Windows (`\ / : * ? " < > |` và điều khiển `< 0x20`) bằng `_`, tiền tố `_` nếu stem trùng tên thiết bị Windows (`CON`, `PRN`, `AUX`, `NUL`, `COM1..9`, `LPT1..9`), fallback `"file"` nếu stem rỗng, cắt `<safe_stem>` theo số UTF-16 code units không cắt gãy surrogate pair để `SanXuat/<YYYY-MM-DD>/PW-YYYY-NNNNNN_v<ver>_<safe_stem>.<ext>` luôn `<= 160` ký tự (tính `<YYYY-MM-DD>` theo `Asia/Ho_Chi_Minh`). `0` chuỗi tiếng Việt trong tệp này.

##### 18. `server/src/error.rs` (`Create`)
* **Loại / Phạm vi:** Chuẩn hóa phản hồi lỗi HTTP.
* **Thay đổi & Lý do:** Ánh xạ đầy đủ tập đóng lỗi sang mã HTTP (`400`, `401`, `403`, `404`, `409`, `422`, `423`, `426`, `429`, `500`, `503`) kèm `error_code` thuần ASCII tiếng Anh (`0` chuỗi tiếng Việt).

##### 19. `server/src/db/` (`mod.rs`, `orders.rs`, `dropzone.rs`, `catalogs.rs`, `reports.rs`, `sessions.rs`, `audit.rs`) + `0003_deletion_audit_log.sql`
* **Loại / Phạm vi:** Tầng truy cập dữ liệu SQLite WAL (đã tách 7 mô-đun con từ Đợt 2 v1.x) và migration `PRAGMA user_version = 3`.
* **Thay đổi & Lý do:** Thiết lập PRAGMA mỗi kết nối (`PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;`), đồng bộ `order_sequences` từ đĩa lúc khởi động, giao dịch `BEGIN IMMEDIATE` cấp mã `PW-YYYY-NNNNNN`, nhúng `post_process_ids` trong `OrderRecord` qua 1 truy vấn lô, xóa cứng lệnh nháp `v0` (`delete_draft_order`) kèm ghi `deletion_audit_log` (`reason = NULL`, `snapshot_json`), kiểm `expected_revision`, `seen` kiểm `expected_file_version` (không tăng `revision`, bỏ qua êm nếu `file_version` đã vượt), `duplicate`, `complete`/`reopen`/`cancel`/`soft-delete`, khóa `done`/`cancelled` với cả `PATCH` và `change-printer` (`422`), cấm đổi `printer_id` trong `PATCH` sau phát hành (`422`), chặn `replace-file`/`change-printer` khi `file_version = 0` (`422`), đọc/ghi `app_settings` (`file_retention_days`), ghi `order_events`, cập nhật `has_post_finalize_changes` theo `done_at` (`Asia/Ho_Chi_Minh`), và truy vấn phân trang `cursor`.

##### 20. `server/src/auth.rs` (`Create`)
* **Loại / Phạm vi:** Xác thực AD/Kerberos và bảo vệ cổng truy cập API.
* **Thay đổi & Lý do:**
  * Mô hình Zero-Touch Device ID: client tự gửi header tùy chọn `X-PrintWork-Device-Id` (lấy tự động từ tên máy Windows, hợp lệ ASCII `[A-Za-z0-9._-]`, fallback `"unknown"`), không yêu cầu khóa thiết bị thủ công. Chỉ tin `X-Real-IP` từ TCP loopback `127.0.0.1`; giới hạn tần suất hai tầng trên RAM (tối đa `10_000` khóa): khóa toàn cục `5` lần sai/`15 phút` theo `username` (kiểm trước khi gọi KDC để chống khóa tài khoản AD) và `20` lần sai/`15 phút` theo IP.
  * Thứ tự kiểm request: (1) cổng `HTTP 426` kiểm `X-PrintWork-Client-Version` theo manifest hoặc `MIN_SUPPORTED_VERSION`, miễn `/api/health`, `/api/version` và `/api/updates/:filename`. (2) Đăng nhập và các route có phiên kiểm `X-PrintWork-Deployment-Id` nếu được gửi. UUID sai định dạng trả `400 validation_failed`, UUID khác cụm trả `409 deployment_mismatch`. (3) Kiểm bearer, `expires_at` và `device_id` trên các route yêu cầu phiên. Client v1.0 có thể bỏ header định danh trong giai đoạn chuyển tiếp.
  * Cô lập FFI `krb5`/`LDAP GSSAPI` (`MEMORY:<uuid>`, RAII `krb5_cc_destroy`, reset thread-local `gss_krb5_ccache_name(NULL)`, `SASL_NOCANON on`, kết nối `AD_LDAP_URL=ldap://NAS.adver-tt.local:389`, `sAMAccountName`, RFC 4515 escape, trích `objectSid` và `tokenGroups` từ v1.1; v1.0 trích **OU đầu tiên trong DN** dạng `CN=...,OU=<Role Dept.>,OU=BENTRE,DC=adver-tt,DC=local`) trong `tokio::task::spawn_blocking` sau trait + `#[cfg(target_os = "linux")]` (kèm mock/stub để chạy test trên Windows); ánh xạ rõ lỗi KDC (`423` / `401` / `503`); sinh token băm `SHA-256` (8h/12h), thu hồi 2 chế độ (`:id` hoặc `revoke-all`).

##### 21. `server/src/files.rs` (`Create`)
* **Loại / Phạm vi:** Xử lý Dropzone (`XuatFile`), chuyển tệp `SanXuat/<YYYY-MM-DD>/` và dọn vào `SanXuat/#recycle`.
* **Thay đổi & Lý do:** Bọc syscall Linux và thao tác SMB2 nội bộ sau trait + `#[cfg(target_os = "linux")]` kèm stub cho test Windows:
  * **Quét Dropzone (`XuatFile`):** Bỏ qua thư mục `@eaDir` của DSM và tệp ẩn/tạm (`.tmp`, `.part`, `~$*`, `.*`), yêu cầu `st_blocks > 0` và `(st_blocks, mtime)` đứng yên qua `DROPZONE_STABLE_SECS` (`5` lần kiểm `1s`) trước khi cho chọn tạo nháp và ngay trước phát hành/thay tệp, gắn nhãn cảnh báo tệp tồn đọng `> 7 ngày`.
  * **Chuyển tệp phát hành & thay tệp (Hybrid Zero-Copy):** Dùng 1 `Mutex<()>` đơn cho tác vụ phát hành/thay tệp; trên gốc gắn chung `/mnt/volume1` tạo tệp ẩn `.pw_tmp_<uuid>` ngay trong `/mnt/volume1/SanXuat/<YYYY-MM-DD>/` + `ioctl(FICLONE)` + `fsync` + `mtime`, rồi gọi **SMB2 `rename` (`ReplaceIfExists=0`) qua `127.0.0.1:445`** (`DS923_SMB_USERNAME=printwork-svc`) để `smbd` host kích hoạt `synotifyd -> s2s_daemon` đẩy ngay sang `DS918+` (dọn `.pw_tmp_*` quá 1 giờ lúc khởi động và loại `.pw_tmp_*` khỏi Shared Folder Sync); xóa tệp `XuatFile` nguồn ở cả `publish` lẫn `replace-file` qua SMB2 `del` (tránh vướng `@eaDir` quyền `root`) và xóa cột `pending_dropzone_cleanup_path` ngay sau khi xóa xong; giữ nguyên đường dẫn `manual`.
  * **Đưa tệp vào `SanXuat/#recycle`:** Hàm chung `move_to_recycle()` gọi **SMB2 `del` qua `127.0.0.1:445`** (`printwork-svc`) để NAS tự đưa tệp sang `SanXuat/#recycle/<YYYY-MM-DD>/` và đồng bộ xóa trên `DS918+` (chỉ áp dụng cho bản ghi `path_source_type = 'dropzone'` không bị lệnh hoạt động khác dùng chung; tuyệt đối không đụng `manual`, `pending` hay thư mục ngoài `SanXuat/<YYYY-MM-DD>/`) cho 3 trường hợp: (a) vòng dọn `V(N)` tự phục hồi đợi tệp hiện hành `orders.file_rel_path` đồng bộ xong sang `DS918+` cộng `V_CLEANUP_BUFFER_SECS` (`120s`) rồi đưa mọi `version_no < orders.file_version` vào `#recycle`, (b) hủy lệnh sau phát hành, và (c) vòng dọn định kỳ các lệnh `done`/`cancelled` quá `file_retention_days` (khi `> 0`).

##### 22. `server/src/nas_probe.rs` (`Create`)
* **Loại / Phạm vi:** Theo dõi trạng thái Dual-NAS trên RAM.
* **Thay đổi & Lý do:** Duy trì `RwLock<HashMap<OrderId, DualNasStatus>>` (không lưu vào SQLite), kiểm tra tệp cục bộ `DS923+` và đối soát chỉ đọc SMB2 qua IP Tailscale của `DS918+` (`WORKSHOP_TAILSCALE_PROBE_TARGET=100.111.97.82:445`, tài khoản kỹ thuật nội bộ chỉ đọc `WORKSHOP_PROBE_USERNAME=printwork-probe` ngoài AD, lọc bỏ tệp tạm ẩn `rsync` dạng `.<tên>.<6 ký tự>`) theo chu kỳ `NAS_PROBE_INTERVAL_SECS` với timeout `NAS_PROBE_TIMEOUT_MS` cho các lệnh `pending` hoặc `done` trong `14 ngày gần nhất`, trả đúng 5 mã `NasState` ASCII tiếng Anh.

##### 23. `server/src/events.rs` (`Create`)
* **Loại / Phạm vi:** Kênh đẩy sự kiện `GET /api/events` (SSE + fallback RFC 6455 WS).
* **Thay đổi & Lý do:** Dùng kênh `tokio::sync::broadcast` phát ba tín hiệu JSON (`orders_changed`, `order_urgent_alert`, `session_revoked`) với bộ lọc `session_id` và `ActorScope`. Khi `PATCH` đổi thợ in, gửi cho cả người cũ và người mới. Từ v1.x, `GET /api/events` phục vụ đồng thời SSE và WebSocket, gửi `stream_ready` kèm định danh cụm và giữ nhịp 25 giây. Server đăng ký nhận sự kiện trước khi kiểm phiên để giữ tín hiệu thu hồi đến trong lúc bắt tay. SSE giữ `Content-Type: text/event-stream`, `Cache-Control: no-cache` và `X-Accel-Buffering: no`.

##### 24. `server/src/reports.rs` (`Create`)
* **Loại / Phạm vi:** Chốt báo cáo tháng và xuất `XLSX`.
* **Thay đổi & Lý do:** Tổng hợp toàn bộ lệnh `done` toàn công ty theo `done_at` múi giờ `Asia/Ho_Chi_Minh` vào `monthly_reports` và `monthly_report_items` (giữ `has_post_finalize_changes = 1` ở bản chốt cũ làm vết lịch sử, khởi tạo `0` ở `revision_no + 1`), xuất `XLSX` 2 trang tính dùng bộ nhãn nhận từ payload `POST` (giữ mặc định dự phòng `Summary` / `OrderDetails` và tiêu đề cột tiếng Anh thuần ASCII trong `.rs`, `0` chuỗi tiếng Việt trong `.rs`), thêm tiền tố `'` chống Formula Injection, giữ số thực `0.00` cho `m²`, ghi vào `$DATA_DIR/tmp` rồi stream qua `tokio_util::io::ReaderStream` kèm RAII drop guard xóa ngay tệp tạm kể cả khi client ngắt kết nối.

##### 25. `server/src/routes/mod.rs`, `server/src/routes/orders.rs`, `server/src/routes/catalogs.rs`, `server/src/routes/system.rs` (`Create` — 4 tệp)
* **Loại / Phạm vi:** Bộ định tuyến REST API (`axum`).
* **Thay đổi & Lý do:** Lắp ghép middleware và một listener duy nhất (`mod.rs`); vòng đời lệnh gồm `GET /api/orders` (`cursor`), `DELETE /api/orders/{id}?expected_revision=N` (xóa cứng nháp `v0`, phát `order_deleted` chỉ tới Văn phòng), `duplicate`, `seen`, `soft-delete`, `Dropzone`, chốt báo cáo tháng và `POST` xuất `XLSX` (`orders.rs`); quản trị danh mục, ma trận `printer_materials`, cài đặt `GET/PUT /api/admin/settings` và thu hồi phiên 2 chế độ (`catalogs.rs`); `GET /api/health`, `GET /api/version`, `GET /api/updates/:filename` và luồng sự kiện (`system.rs`).

##### 26. `server/tests/integration_api.rs` (`Create`)
* **Loại / Phạm vi:** Kiểm thử tích hợp End-to-End và hợp đồng ngôn ngữ tầng máy chủ (Lớp 2 Kim tự tháp Niềm tin).
* **Thay đổi & Lý do:** Kiểm tra 5 CUJs; tranh chấp `publish` & `replace-file` đồng thời; xóa nguồn `Dropzone` khi `replace-file`; `seen` ở `V1` khi lệnh lên `V2` bỏ qua êm không gây `409` cho `complete`; cô lập quyền `operator` (chặn Nháp & lệnh thợ khác -> `403`/`404`); `PATCH` đổi `printer_id` sau phát hành (`422`); `PATCH`/`change-printer` trên `done`/`cancelled` (`422`); tràn `AreaMm2` & xoay khổ `min(w, h) <= max_width`; `replace-file` từ `Dropzone` trên lệnh `manual` giữ nguyên tệp `manual` `V1`; dọn `V(N)` liên tiếp `V1 -> V2 -> V3` và dọn theo `file_retention_days` sang `SanXuat/#recycle`; cả 4 thao tác làm bật `has_post_finalize_changes`; vô hiệu hóa Formula Injection `XLSX`; RAM rate-limit; thu hồi phiên `:id`/`revoke-all`; đồng bộ `order_sequences`; `HTTP 426` (và miễn `426` ở `/api/updates/:filename`); lọc sự kiện (gồm `old_performer` & `new_performer`); và xác nhận mọi mã serialize từ Rust thuần ASCII.

#### Nhóm C — Đóng gói Docker & Vận hành trên `DS923+` (`deploy/`)

##### 27. `deploy/Dockerfile` (`Create`)
* **Loại / Phạm vi:** Định nghĩa Docker image cho `DS923+`.
* **Thay đổi & Lý do:** Build multi-stage từ `rust` (cài `libkrb5-dev`, `clang`, `libclang-dev`, `pkg-config`, `libsasl2-dev`) sang `debian:trixie-slim` (cài `libkrb5-3`, `krb5-user`, `libsasl2-modules-gssapi-mit`, `smbclient`, `sqlite3`, `ca-certificates`, `tzdata`), chạy dưới tài khoản không đặc quyền `USER ${PRINTWORK_UID}:${PRINTWORK_GID}`.

##### 28. `deploy/docker-compose.yml` (`Create`)
* **Loại / Phạm vi:** Khai báo dịch vụ Docker trên DSM Container Manager.
* **Thay đổi & Lý do:** Đặt `container_name: printwork-server`, `image: printwork-server:${APP_VERSION}`, `user: "${PRINTWORK_UID}:${PRINTWORK_GID}"`, `mem_limit: 512m`, `network_mode: host` (máy chủ lắng nghe chỉ trên `127.0.0.1:8080`, nhìn thấy `tailscale0`, SMB `127.0.0.1:445` và DNS AD nội bộ), `extra_hosts: ["NAS.adver-tt.local:127.0.0.1"]`; gắn duy nhất gốc `/volume1:/mnt/volume1` (chống `EXDEV`), `/volume1/Setup/PrintWork/data:/data`, `/volume1/Setup/PrintWork/backup:/backup`, `/volume1/Setup/PrintWork/updates:/updates`, `/volume1/Setup/PrintWork/secrets:/secrets:ro`, và `/volume1/Setup/PrintWork/config/krb5.conf:/etc/krb5.conf:ro` (tệp Kerberos tối giản riêng cho container, không gắn trực tiếp `/etc/krb5.conf` của host DSM). Từ mốc M0b, một `tmpfs` rỗng chỉ đọc che thư mục PrintWork nhìn qua gốc volume (`PRINTWORK_HOME_IN_CONTAINER`, mặc định `/mnt/volume1/Setup/PrintWork`) để server không sửa được cấu hình và `deploy-state/` của Deployer; các thư mục server cần đều có điểm gắn riêng ở trên.

##### 29. `deploy/.env.example` (`Create`)
* **Loại / Phạm vi:** Mẫu cấu hình triển khai (không chứa bí mật).
* **Thay đổi & Lý do:** Liệt kê danh sách tên biến môi trường mẫu (`PUBLIC_LISTEN_ADDR`, `PRINTWORK_UID`, `PRINTWORK_GID`, `DROPZONE_DIR`, `SANXUAT_DIR`, `DROPZONE_STABLE_SECS`, `DS923_SMB_HOST`, `DS923_SMB_USERNAME`, `DS923_SMB_SECRET_FILE`, `WORKSHOP_TAILSCALE_PROBE_TARGET`, `WORKSHOP_PROBE_USERNAME`, `WORKSHOP_PROBE_SECRET_FILE`, `AD_REALM`, `AD_LDAP_URL`, `AD_BASE_DN`, `V_CLEANUP_BUFFER_SECS`, `NAS_PROBE_INTERVAL_SECS`, `NAS_PROBE_TIMEOUT_MS`, `EVENTS_TRANSPORT`, `MIN_SUPPORTED_VERSION`) cho môi trường `DS923+`.

##### 30. `deploy/scripts/backup-sqlite.sh` (`Create`)
* **Loại / Phạm vi:** Script sao lưu hằng ngày qua DSM Task Scheduler.
* **Thay đổi & Lý do:** Thực thi `docker exec printwork-server sqlite3 /data/printwork.db ".backup /backup/printwork-YYYYMMDD.db"` để sao lưu nhất quán cả tệp `-wal`/`-shm` đang có giao dịch ghi và xoay vòng giữ 14 bản gần nhất.

#### Nhóm D — Máy trạm C# WPF `.NET Framework 4.8` (`client/`)

##### 31. `client/PrintWork.sln` (`Create`)
* **Loại / Phạm vi:** Tệp Solution .NET Framework 4.8.
* **Thay đổi & Lý do:** Gom chung `PrintWork.Core`, `PrintWork.Desktop` và `PrintWork.Core.Tests` vào một lệnh build/test thống nhất cho `verify.ps1`.

##### 32. `client/Directory.Build.props` (`Create`)
* **Loại / Phạm vi:** Quy tắc biên dịch dùng chung phía C#.
* **Thay đổi & Lý do:** Bật `TreatWarningsAsErrors`, `Nullable`, `LangVersion=latest`, `AutoGenerateBindingRedirects=true` và Roslyn analyzers cho mọi project trong `client/`.

##### 33. `client/src/PrintWork.Core/PrintWork.Core.csproj` (`Create`)
* **Loại / Phạm vi:** Thư viện lõi `net48` không phụ thuộc UI.
* **Thay đổi & Lý do:** Tham chiếu `<Reference Include="System.Net.Http" />`, ghim gói NuGet tương thích `net48` (`System.Text.Json` `8.x` LTS, `CommunityToolkit.Mvvm` `8.x`), cô lập giao tiếp mạng, Managed RFC 6455 trên `SslStream`, xác thực chữ ký `RSA-SHA256`, `ViewModel`, thăm dò SMB và cập nhật khỏi tầng WPF.

##### 34. `client/src/PrintWork.Core/Contracts/ApiModels.cs` (`Create`)
* **Loại / Phạm vi:** DTO JSON hợp đồng với máy chủ Rust.
* **Thay đổi & Lý do:** Khai báo bản ghi cho lệnh, Dropzone, Dual-NAS (`nas_state`), `role_code`, `reason_code`/`reason_text`, `app_settings` (`file_retention_days`), payload `POST` xuất `XLSX`, manifest cập nhật (`sha256`, `signature`), tín hiệu SSE/WS và `error_code`.

##### 35. `client/src/PrintWork.Core/Contracts/LocalizationKeys.cs` (`Create`)
* **Loại / Phạm vi:** Tập hằng số tên khóa bản địa hóa phía Core.
* **Thay đổi & Lý do:** Định nghĩa danh sách khóa cho 100% `error_code`, `ReasonCode`, `NasState`, `RoleCode`, nhãn nút và tiêu đề cột/sheet Excel để `ViewModel` và `LocalizationContractTests.cs` kiểm chứng khớp hoàn toàn với `Strings.resx` mà không cần tham chiếu project WPF.

##### 36. `client/src/PrintWork.Core/Services/TrustedUpdateKeys.cs` (`Create`)
* **Loại / Phạm vi:** Khóa công khai ghim sẵn kiểm chứng cập nhật.
* **Thay đổi & Lý do:** Lưu duy nhất 1 khóa công khai `RSA-SHA256` (3072-bit) tương thích `RSACryptoServiceProvider` trên `.NET Framework 4.8`.

##### 37. `client/src/PrintWork.Core/Services/ApiClient.cs` (`Create`)
* **Loại / Phạm vi:** Lớp gọi REST API qua HTTPS.
* **Thay đổi & Lý do:** Ép `ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12` qua Schannel, đặt `ServicePointManager.DefaultConnectionLimit >= 16`, gắn header `X-PrintWork-Device-Id` (lấy tự động từ tên máy) và `X-PrintWork-Client-Version`, xử lý tập trung `426`, `409`, `422`, `423`, `503`.

##### 38. `client/src/PrintWork.Core/Services/SseEventListener.cs` (`Create`)
* **Loại / Phạm vi:** Dịch vụ nhận tín hiệu thời gian thực phía máy trạm.
* **Thay đổi & Lý do:** Duy trì kết nối `GET /api/events` (SSE dùng `HttpCompletionOption.ResponseHeadersRead` và `Timeout = Timeout.InfiniteTimeSpan`, và kích hoạt nhánh dự phòng **Managed RFC 6455 WebSocket trên `SslStream`** theo kết quả Spike 0.1/cấu hình), tự nối lại theo backoff (`2s -> 5s -> 15s -> 30s`) kèm thăm dò dự phòng mỗi `15 giây` lúc mất kết nối mạng.

##### 39. `client/src/PrintWork.Core/Services/LocalSmbProbe.cs` (`Create`)
* **Loại / Phạm vi:** Kiểm tra tệp SMB và mở Explorer tại xưởng.
* **Thay đổi & Lý do:** Chạy `File.Exists` trên `\\192.168.1.10\SanXuat\...` dưới quyền người dùng xưởng hiện tại (có timeout bất đồng bộ để không treo giao diện khi đứt mạng LAN) và mở Windows Explorer (`/select`) đúng vị trí tệp để thợ chép về PC RIP.

##### 40. `client/src/PrintWork.Core/Services/UpdateService.cs` (`Create`)
* **Loại / Phạm vi:** Kiểm tra và cài đặt bản cập nhật từ `DS923+`.
* **Thay đổi & Lý do:** Đối chiếu `GET /api/version`, kiểm chặn hạ cấp SemVer (`new_version > current_version`), tải gói cài về `%LOCALAPPDATA%\PrintWork\updates\`, xác thực đồng thời `SHA-256` và chữ ký `RSA-SHA256` bằng `TrustedUpdateKeys.cs` trên chuỗi `"{latest_version}:{sha256_lowercase}"`, rồi khởi chạy bộ cài truyền `/VERYSILENT /NORESTART /WAITPID=<pid>` và thoát ứng dụng cũ để giải phóng mutex (giao dịch tệp của Inno Setup đảm bảo hoàn tác an toàn nếu ghi đè thất bại).

##### 41. `client/src/PrintWork.Core/Services/LocalConfigStore.cs` (`Create`)
* **Loại / Phạm vi:** Quản lý cấu hình cục bộ theo người dùng.
* **Thay đổi & Lý do:** Đọc/ghi URL máy chủ, khóa thiết bị riêng của máy, chế độ màu (`Light` / `Dark` / `Auto`, tự chuyển về `Light` nếu mở cấu hình `Auto` trên Win 7 SP1), tùy chọn `RenderMode.SoftwareOnly`, kích thước cột bảng, kích thước & trạng thái đóng/mở các ngăn phụ (`ui_prefs.json`) và log tại `%LOCALAPPDATA%\PrintWork`.

##### 42. `client/src/PrintWork.Core/ViewModels/` — `LoginViewModel.cs`, `OfficeShellViewModel.cs`, `WorkshopShellViewModel.cs`, `OrderDetailViewModel.cs`, `AdminCatalogViewModel.cs` (`Create` — 5 tệp)
* **Loại / Phạm vi:** Tầng ViewModel MVVM.
* **Thay đổi & Lý do:** Triển khai trạng thái đăng nhập/nhập khóa thiết bị lần đầu, lọc xem chéo, chọn nhiều tệp Dropzone tạo N lệnh, thao tác `Nhân bản`, trạng thái đóng/mở ngăn phụ (luôn giữ trạng thái hiển thị khung bảng lệnh chính), sửa/hủy/hoàn thành hộ đồng nghiệp (gồm nhập lý do), chốt báo cáo tháng & xuất `XLSX` (đọc nhãn từ `LocalizationKeys`), chỉnh `file_retention_days` (Quản lý), quản trị danh mục/ma trận `printer_materials`/thu hồi phiên 2 chế độ, và ẩn `Auto` trên Win 7 SP1.

##### 43. `client/src/PrintWork.Desktop/PrintWork.Desktop.csproj` (`Create`)
* **Loại / Phạm vi:** Dự án ứng dụng WPF `.NET Framework 4.8` (x64).
* **Thay đổi & Lý do:** Liên kết `PrintWork.Core` cùng `MahApps.Metro.IconPacks.Lucide` và `Hardcodet.NotifyIcon.Wpf` trên nền điều khiển WPF chuẩn, khai báo `<ApplicationManifest>app.manifest</ApplicationManifest>` và nhúng `<Resource Include="Assets\printwork.ico" />`.

##### 44. `client/src/PrintWork.Desktop/Assets/printwork.ico` (`Create`)
* **Loại / Phạm vi:** Tài sản biểu tượng ứng dụng & khay hệ thống.
* **Thay đổi & Lý do:** Biểu tượng đa cỡ (`16x16`, `32x32`, `48x48`) dùng cho cửa sổ và `Hardcodet.NotifyIcon.Wpf` tương thích Windows 7 SP1/10/11.

##### 45. `client/src/PrintWork.Desktop/app.manifest` và `client/src/PrintWork.Desktop/App.config` (`Create` — 2 tệp)
* **Loại / Phạm vi:** Cấu hình tương thích hệ điều hành và DPI.
* **Thay đổi & Lý do:** Khai báo hỗ trợ Windows 7 SP1/10/11, bật `PerMonitorV2` + `true/pm` và `Switch.System.Windows.DoNotScaleForDpiChanges=false` cho màn hình văn phòng High-DPI.

##### 46. `client/src/PrintWork.Desktop/App.xaml` và `client/src/PrintWork.Desktop/App.xaml.cs` (`Create` — 2 tệp)
* **Loại / Phạm vi:** Vòng đời ứng dụng desktop và khay hệ thống.
* **Thay đổi & Lý do:** Ép `CultureInfo.DefaultThreadCurrentCulture` và `CultureInfo.DefaultThreadCurrentUICulture` sang `vi-VN` ngay đầu `OnStartup` (kèm `[assembly: NeutralResourcesLanguage("vi")]` để không lỗi trên Windows `en-US`), giới hạn một phiên bản chạy đồng thời bằng named mutex `Local\PrintWorkDesktopSingleInstance`, bật `RenderMode.SoftwareOnly` nếu cấu hình bật kết xuất phần mềm, khởi tạo `ThemeManager`, biểu tượng khay `NotifyIcon` dùng `printwork.ico`, và điều hướng sang màn hình chặn `HTTP 426`.

##### 47. `client/src/PrintWork.Desktop/Themes/` — `ThemeManager.cs`, `Light.xaml`, `Dark.xaml`, `BaseStyles.xaml` (`Create` — 4 tệp)
* **Loại / Phạm vi:** Hệ thống giao diện `ResourceDictionary` WPF tách rời (đại tu v1.x theo phong cách Notion).
* **Thay đổi & Lý do:** Định nghĩa 3 chế độ màu (`Light`, `Dark`, `Auto` đọc Registry `AppsUseLightTheme` trên Win 10/11 và ẩn/chuyển về `Light` trên Win 7 SP1). `Light.xaml` dùng bảng màu sáng trung tính hiện đại (`PaperBg` `#F7F8FA`, `ReceiptSurface` `#FFFFFF`, `StubSurface` `#F1F3F5`, `RuleBorder` `#DCE1E7`, `InkPrimary` `#111827`, `InkMuted` `#525C6A`, `StampAccent` `#1D5FA7`, `StampAlert` `#B92B27`, `StampOk` `#1E704B`) và `Dark.xaml` dùng Notion Charcoal (`#191919` / `#202020` / `#262626`) kèm các token chip trạng thái, tất cả đạt tương phản WCAG AA `>= 4.5:1`.

##### 48. `client/src/PrintWork.Desktop/Resources/Strings.resx` (`Create`)
* **Loại / Phạm vi:** Tài nguyên gốc trung tính chứa 100% chuỗi giao diện tiếng Việt.
* **Thay đổi & Lý do:** Tập trung toàn bộ nhãn nút (`Mở tệp`, `Thay tệp`, `Hộp nhận tệp Dropzone`...), tiêu đề cột, tên sheet/cột Excel (`Tổng hợp theo thợ in`, `Chi tiết lệnh`), tên vai trò, nhãn `nas_state`, `reason_code` (`manager_override` + `display_name`) và thông báo lỗi từ `error_code` vào `.resx` để mọi tệp code/XAML thuần ASCII và an toàn trên Windows bản tiếng Anh (`en-US`).

##### 49. `client/src/PrintWork.Desktop/Views/` — `LoginWindow.xaml`, `OfficeShellWindow.xaml`, `WorkshopShellWindow.xaml`, `UpdateGateWindow.xaml`, `ReasonDialog.xaml`, `ReplaceFileDialog.xaml`, `ChangePrinterDialog.xaml`, `SettingsDialog.xaml` (`Create` — các cửa sổ và hộp thoại + `ReportChartBuilder.cs`, `OfficeDragDropHandler.cs`)
* **Loại / Phạm vi:** Giao diện XAML WPF cho từng vai trò, hộp thoại thao tác và cổng cập nhật.
* **Thay đổi & Lý do:**
  * `OfficeShellWindow.xaml` dùng thanh điều hướng trái kiểu Notion trên nền `TabControl` gồm 3 tab (`Lệnh sản xuất`, `Báo cáo tháng & Xuất Excel`, `Danh mục & Thống kê`), dải thẻ KPI, lọc cột kiểu Access qua `TableFilterController`, tìm nhanh `hc:SearchBar`, kéo thả file từ `Dropzone` sang bảng lệnh / chi tiết qua `gong-wpf-dragdrop`, ngăn lịch sử `hc:Drawer` và thanh nút ghim cố định ở đáy chi tiết lệnh.
  * Tab `Báo cáo tháng & Xuất Excel` tích hợp 4 thẻ KPI và 2 biểu đồ cột ngang `OxyPlot.Wpf` (tổng hợp `m²` phía client theo thợ in và máy in từ danh sách lệnh tháng hiện tại, không thay đổi hợp đồng API).
  * `WorkshopShellWindow.xaml` bổ sung 4 thẻ KPI ca làm việc, thanh tìm/lọc trạng thái nhanh, lọc cột kiểu Access và thanh nút ghim cố định cho `Mở tệp` và `Hoàn thành` 1 lần bấm.
  * Dòng thêm mới trong bảng lệnh tạo nháp thủ công. Bốn hộp thoại (`ReasonDialog`, `ReplaceFileDialog`, `ChangePrinterDialog`, `SettingsDialog`) phục vụ nhập lý do, thay tệp, đổi máy in và cài đặt URL/chế độ màu/`RenderMode.SoftwareOnly`.

##### 50. `client/tests/PrintWork.Core.Tests/` — `PrintWork.Core.Tests.csproj`, `OrderViewModelTests.cs`, `UpdateServiceTests.cs`, `ApiClientVersionGateTests.cs`, `ThemePolicyTests.cs`, `LocalizationContractTests.cs` (`Create` — 6 tệp)
* **Loại / Phạm vi:** Bộ kiểm thử đơn vị xUnit cho máy trạm (gồm Lớp 3 Kim tự tháp Niềm tin).
* **Thay đổi & Lý do:** Kiểm chứng logic 5 `ViewModel`, trạng thái đóng/mở ngăn phụ trong `ViewModel` (luôn giữ trạng thái hiển thị bảng lệnh chính), `SHA-256` + chữ ký `RSA-SHA256` trên chuỗi `"{latest_version}:{sha256_lowercase}"` + chống hạ cấp SemVer, `HTTP 426`, fallback SSE/RFC 6455, quy tắc ẩn/chuyển về `Light` trên Win 7 SP1, và `LocalizationContractTests.cs` đọc XML `Strings.resx` qua đường dẫn tương đối của repo xác nhận 100% khóa trong `LocalizationKeys.cs` có bản dịch tiếng Việt không rỗng.

#### Nhóm E — Bộ cài đặt & Tiền kiểm Windows 7 (`installer/`)

##### 51. `installer/printwork-per-user.iss` (`Create`) và `installer/win7-prereq-setup.ps1` (`Create`) — 2 tệp
* **Loại / Phạm vi:** Kịch bản đóng gói Inno Setup và script chuẩn bị nền tảng Windows 7 SP1 (chạy quyền Quản trị 1 lần).
* **Thay đổi & Lý do:**
  * `printwork-per-user.iss`: tạo một bộ cài `x64` duy nhất cài vào `%LOCALAPPDATA%\Programs\PrintWork` (`PrivilegesRequired=lowest`), không hỏi UAC khi tự cập nhật; bỏ chặn sớm bằng chỉ thị tĩnh trên nhánh im lặng mà lập trình trực tiếp trong `InitializeSetup()` đọc `/WAITPID=<pid>`, gọi `OpenProcess`/`WaitForSingleObject` kết hợp vòng lặp `CheckForMutexes('Local\PrintWorkDesktopSingleInstance')` (tối đa `15 giây`) trước khi ghi đè; gắn số phiên bản từ `VERSION`; thêm `[Tasks]` ghi `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (mặc định chọn cho máy xưởng); dùng cơ chế giao dịch tệp sẵn có của Inno Setup để hoàn tác nếu ghi đè lỗi và tự khởi động lại ứng dụng khay hệ thống khi xong.
  * `win7-prereq-setup.ps1`: viết tương thích **PowerShell 2.0**, nhận tham số `-PackageDir` chứa các gói offline `.msu`/`.exe`/`.cer` nội bộ, kiểm tra và cài đặt từng gói `KB4474419`, `KB4019990`, `KB3140245` (TLS 1.2 Schannel Win 7), `.NET Framework 4.8` (báo mã thoát `3010` yêu cầu reboot khi cần), nhập chứng chỉ gốc `ISRG Root X1` vào `LocalMachine\Root`, và ghi đủ 4 nhánh Registry TLS 1.2 (`SCHANNEL\Protocols\TLS 1.2\Client` + `.NETFramework\v4.0.30319` cả 64-bit và `Wow6432Node`: `SchUseStrongCrypto=1`, `SystemDefaultTlsVersions=1`).

### Kế hoạch kiểm chứng

#### 1. Cổng chặn Giai đoạn 0 (7 Phase 0 Spikes trên hạ tầng thật)

Mọi dòng mã ứng dụng ở **Giai đoạn 2–3** chỉ được viết sau khi 7 thí nghiệm thực địa đạt đủ ngưỡng định lượng sau (tính đến `2026-11-22`, toàn bộ **Nhóm 1 trên `DS923+`/`DS918+`: `Spike 0.2, 0.3, 0.4, 0.5, 0.7a` đã đạt** và ghi nhận chi tiết tại Notion; **Nhóm 2 trên máy RIP Win 7 SP1: `Spike 0.1, 0.6, 0.7b` tạm dừng** chờ máy xưởng rảnh):

* **Spike 0.1 (Win 7 TLS 1.2 & Kênh đẩy — Chờ máy Win 7):** Máy RIP Windows 7 SP1 thật (sau `KB3140245` + `KB4474419` + `KB4019990`) bắt tay TLS 1.2 thành công qua DSM 7.3 Reverse Proxy (tỷ lệ lỗi `0%`), giữ luồng SSE hoặc kết nối Managed RFC 6455 WebSocket trên `SslStream` ổn định liên tục `>= 120 giây` và tải xong tệp thử `15 MB` với `0` lỗi.
* **Spike 0.2 (`FICLONE`, SMB2 nội bộ & ACL — Đạt):** Từ container `debian:trixie-slim` trên `DS923+` chạy user `PRINTWORK_UID:PRINTWORK_GID` gắn duy nhất gốc chung `/volume1:/mnt/volume1` (chống `EXDEV`), tạo `.pw_tmp_<uuid>` + `ioctl(FICLONE)` + `fsync` ngay trong `SanXuat/<YYYY-MM-DD>/` từ `XuatFile` và đổi tên đích qua SMB2 nội bộ `127.0.0.1:445` (`ReplaceIfExists=0`, `< 1 giây`, `0 byte` đĩa tăng thêm), giữ nguyên `is_inherit` ACL chặn Thiết kế, và kích hoạt `synotifyd -> s2s_daemon` đẩy ngay sang `DS918+`.
* **Spike 0.3 (Phát hiện ghi dở SMB 1 GB — Đạt):** Khi Thiết kế xuất tệp `.tif` qua SMB vào `XuatFile`, ngưỡng kiểm `st_blocks > 0` và `(st_blocks, mtime)` đứng yên trong `5` lần kiểm mỗi `1 giây` (`5 giây <= 10 giây`) giữ đúng trạng thái `writing` và chuyển sang `ready` `<= 10 giây` sau khi đóng tệp.
* **Spike 0.4 (Probe `DS918+` qua Tailscale & Dọn vào `SanXuat/#recycle` — Đạt):** Container `DS923+` đọc SMB2 qua IP Tailscale của `DS918+` (`100.111.97.82:445`) bằng tài khoản kỹ thuật chỉ đọc `printwork-probe` ngoài AD phản hồi `<= 2 giây/thư mục`, bỏ qua đúng tệp tạm ẩn `rsync` bắt đầu bằng `.` (`._<tên>.<6 ký tự>`); gọi SMB2 `del` qua `127.0.0.1:445` (`printwork-svc`) tự động đưa tệp hết hạn/bản cũ sang `SanXuat/#recycle/<YYYY-MM-DD>/` và đồng bộ xóa trên `DS918+` trong khi `S2S` tự loại trừ `#recycle`.
* **Spike 0.5 (`krb5` cô lập đa luồng & LDAP GSSAPI 389 — Đạt):** Chạy đồng thời `20` yêu cầu đăng nhập trong `tokio::task::spawn_blocking` (`MEMORY:<uuid>` + RAII `krb5_cc_destroy` + reset `gss_krb5_ccache_name(NULL)`, `SASL_NOCANON on`, kết nối `NAS.adver-tt.local:389` qua `extra_hosts`, `sAMAccountName`, trích OU đầu tiên từ DN dạng `OU=...,OU=BENTRE`) trả đúng OU với `0` lỗi lẫn danh tính.
* **Spike 0.6 (SMB cục bộ tại xưởng — Chờ máy Win 7):** `File.Exists` từ máy xưởng Win 7/10 tới `\\192.168.1.10\SanXuat\` với tên tiếng Việt NFC và đường dẫn 4 đoạn hoàn tất `<= 500 ms` và xử lý timeout `<= 3 giây` khi đứt cáp LAN.
* **Spike 0.7 (Backup SQLite & Tự cập nhật không UAC — `0.7a` Đạt / `0.7b` Chờ Win 7):** `docker exec ... sqlite3 .backup` chạy trong lúc có tải ghi SQLite WAL (20 giao dịch ghi liên tiếp đồng thời) hoàn tất trong `<= 2 giây` với `0` lỗi khóa/quyền; bộ cài Inno Setup per-user `/WAITPID` đợi ứng dụng cũ nhả mutex rồi ghi đè và tự mở lại bằng tài khoản người dùng thường trên Win 7 lẫn Win 10/11 với `0` hộp thoại UAC.

#### 2. Biên dịch, Lint và Kiểm thử tự động (Kim tự tháp Niềm tin — Cục bộ & CI)

Trước mọi lần báo hoàn thành hoặc push chính thức, chạy một lệnh gate duy nhất:

```powershell
pwsh -File scripts/tooling/verify.ps1
```

Gate chỉ đạt (`exit 0`) khi mã nguồn vượt qua đủ 3 lớp kiểm tra:

* **Lớp 1 — Quét kho mã & quy ước (`verify.ps1`):** `server/migrations/*.sql` dùng LF thuần; không tồn tại tệp nhạy cảm hoặc ngoài SSoT (miễn `\.env\.example$`); `0` ký tự emoji trong toàn bộ tệp thuộc danh sách `$textExtensions` (gồm cả `.md`, `.iss`, `.csproj`, `.sln`, `.props`, `.config`, `.manifest`, `Dockerfile`); `0` ký tự tiếng Việt có dấu trong toàn bộ mã nguồn/cấu hình thuộc `$codeExtensions` (mở rộng ở Giai đoạn 1 từ 15 đuôi sẵn có — `.rs`, `.cs`, `.xaml`, `.ps1`, `.sql`, `.sh`, `.py`, v.v. — sang thêm `.toml`, `.yml`, `.yaml`, `.iss`, `.csproj`, `.sln`, `.props`, `.config`, `.manifest`, `Dockerfile`; miễn dấu tiếng Việt cho `.resx`, `.Designer.cs`, `.md`); `VERSION` hợp lệ SemVer.
* **Lớp 2 — Máy chủ Rust (`cargo fmt`, `clippy`, `cargo test`, Giai đoạn 2):** `cargo fmt --all -- --check`, `cargo clippy --workspace --all-targets -- -D warnings`, `cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used`; và `cargo test --workspace` vượt qua toàn bộ unit test miền, `integration_api.rs` (gồm cô lập quyền `operator`, `422` khi đổi `printer_id`/sửa lệnh `done`/`cancelled`, giữ tệp `manual` khi thay tệp từ `Dropzone`, `seen` `V1`/`V2`, dọn sang `#recycle`, `has_post_finalize_changes`, Formula Injection) cùng kiểm tra mọi mã serialize từ Rust thuần ASCII.
* **Lớp 3 — Máy trạm C# & Hợp đồng UI (`dotnet build` & `dotnet test`, Giai đoạn 3):** `dotnet build client/PrintWork.sln --configuration Release -p:TreatWarningsAsErrors=true -p:EnforceCodeStyleInBuild=true` và `dotnet test client/PrintWork.sln --configuration Release --no-build` vượt qua toàn bộ kiểm thử hành vi trên 5 `ViewModel`, kiểm chữ ký `RSA-SHA256`/chống hạ cấp, `HTTP 426`/`409`/`422`, chính sách Win 7 và `LocalizationContractTests` xác nhận 100% khóa trong `LocalizationKeys.cs` đều có chuỗi tiếng Việt không rỗng trong `Strings.resx`.

#### 3. Kiểm chứng E2E trên hạ tầng thật & Bằng chứng nghiệm thu

Trước khi gắn tag phát hành `v1.0.0`, cài đặt bản thử nghiệm `v1.0.0-rc.1` trên `DS923+`, máy văn phòng Win 10/11 và máy RIP Win 7 SP1 để nghiệm thu đủ:

* Toàn bộ 5 CUJs đạt mọi bước kết quả kỳ vọng với dữ liệu thử; tệp `Dropzone` xóa khỏi nguồn sau `Phát hành` lẫn `Thay tệp`, xuất hiện trên `DS918+`, cả Văn phòng và Xưởng thấy trạng thái `DS923+` & `DS918+` cùng nhãn phiên bản (`V1`, `V2`...) + giờ phát hành, thông báo khay xưởng bật `<= 5 giây` khi kênh đẩy hoạt động, cảnh báo khi thay `V2`, đổi máy in hoặc hủy lệnh, xuất `XLSX` qua `POST` có tiếng Việt có dấu trên 2 trang tính khớp tổng `m²` toàn công ty khi mở bằng LibreOffice/Excel.
* Đổi máy in sau phát hành đạt `0 byte` đồng bộ lại qua Tailscale; hủy lệnh sau phát hành chuyển tệp PrintWork sang `SanXuat/#recycle` và cảnh báo xưởng; Quản lý chỉnh `file_retention_days` hoạt động đúng (giữ nguyên tệp `manual` và lệnh `pending`).
* Giao diện không cắt chữ, không tràn khung ở tỷ lệ DPI `100%` (Win 7 SP1) và `125%`/`150%` (Win 10/11) trên cả 3 chế độ màu (`Sáng` tem phiếu/hóa đơn `>= 4.5:1`, `Tối`, `Tự động` ẩn trên Win 7 SP1 và tự chuyển về `Sáng` khi đọc `ui_prefs.json` cũ đặt `Auto`); cột bảng co giãn được, ngăn phụ co giãn/đóng mở được và khung bảng lệnh chính giữ `MinWidth` cố định; ngắt mạng tới `192.168.1.10` không làm treo giao diện Win 7 SP1.
* Đỉnh RAM container `printwork-server` duy trì dưới `--memory=512m` và ứng dụng máy trạm Win 7 SP1 dưới `150 MiB` working set; cổng `426` chặn truy cập phiên bản cũ, `UpdateService` kiểm khớp chữ ký `RSA-SHA256` + `SHA-256` + chặn hạ cấp, gọi `/VERYSILENT /NORESTART /WAITPID=<pid>` rồi thoát để Inno Setup ghi đè và tự mở lại không hỏi UAC, không ép khởi động lại Windows.
* Chụp màn hình và tổng hợp kết quả đo đạc vào báo cáo nghiệm thu trên **Notion** (không đưa vào kho GitHub) cho chủ dự án trước khi phát hành chính thức `v1.0.0`.

--------------------------------------------------------------------------------

## Chú giải thuật ngữ

* **AD / Kerberos (`ADVER-TT.LOCAL`):** Hạ tầng xác thực tập trung Active Directory của công ty dùng để nhận diện người dùng và suy ra vai trò (v1.0: theo đơn vị tổ chức (OU) đầu tiên trong tên phân biệt (DN); từ v1.1: theo SID trong `role-mapping.json`).
* **ACL:** Danh sách kiểm soát truy cập tệp/thư mục của Synology DSM quyết định nhóm người dùng nào được đọc, ghi hoặc bị chặn khỏi `SanXuat`.
* **Btrfs subvolume:** Phân vùng logic độc lập trên ổ đĩa Btrfs; trên NAS Synology mỗi Shared Folder là một subvolume riêng biệt.
* **`ccache` (`MEMORY:`):** Bộ nhớ đệm chứa vé Kerberos tạm thời trong RAM cô lập cho một yêu cầu xác thực duy nhất, tự hủy ngay khi hoàn tất truy vấn LDAP mà không ghi ra ổ đĩa.
* **`Dropzone` (`/volume1/XuatFile`):** Shared Folder có sẵn trên `/volume1` của `DS923+` dùng làm hộp nhận tệp từ Thiết kế mà không cấp quyền vào `SanXuat`.
* **`expected_revision` / `expected_file_version`:** Chỉ số đồng bộ tăng dần của bản ghi lệnh (`HTTP 409` khi lệch) và số phiên bản tệp dùng chống ghi đè hoặc đánh dấu xem nhầm bản cũ.
* **`FICLONE` + SMB2 nội bộ (`127.0.0.1:445`):** Đường ống kết hợp nhân bản khối Btrfs không tốn dung lượng đĩa (`0 byte` tăng thêm) rồi đổi tên/xóa qua SMB2 nội bộ bằng tài khoản `printwork-svc` nhằm giữ nguyên `is_inherit` ACL, kích hoạt `synotifyd -> s2s_daemon` và tận dụng `#recycle` gốc DSM.
* **KDC / TGT / LDAP GSSAPI:** Máy chủ cấp phát vé Kerberos (KDC), vé phiên ban đầu (TGT) và giao thức truy vấn thư mục người dùng AD qua xác thực GSSAPI bằng chính vé đó.
* **Kim tự tháp Niềm tin:** Thứ tự ưu tiên kiểm chứng của dự án (`biên dịch/lint/test tự động > chạy kiểm chứng thực tế > quy tắc văn bản`), biến lỗi lặp lại thành chốt chặn tự động.
* **MVVM (Model-View-ViewModel):** Mô hình kiến trúc tách riêng logic trạng thái màn hình (`ViewModel`) khỏi giao diện hiển thị (`View` XAML).
* **OU (Organizational Unit):** Đơn vị tổ chức trong Active Directory (`Administration Dept.`, `Office Dept.`, `Production Dept.`, nằm dưới `OU=BENTRE`). Bản v1.0 dùng OU đầu tiên trong DN để phân vai trò; từ v1.1 vai trò theo SID trong `role-mapping.json`.
* **`Phase 0 Spikes`:** Nhóm 7 thí nghiệm kỹ thuật bắt buộc chạy trước trên NAS thật và máy Windows 7 SP1 để kiểm chứng các giả định rủi ro trước khi viết mã ứng dụng.
* **`printwork-svc` & `printwork-probe`:** Hai tài khoản kỹ thuật nội bộ ngoài AD: `printwork-svc` trên `DS923+` (đọc/ghi đúng `XuatFile` và `SanXuat` qua `127.0.0.1:445`) và `printwork-probe` trên `DS918+` (chỉ đọc đúng `SanXuat` qua IP Tailscale).
* **`#recycle`:** Thư mục thùng rác tích hợp của Shared Folder `SanXuat` trên Synology DSM; PrintWork gọi SMB2 `del` qua `127.0.0.1:445` để chuyển các tệp hết hạn hoặc bị thay/hủy do mình tạo từ `XuatFile` vào `SanXuat/#recycle` cho lịch dọn thùng rác sẵn có trên NAS tự xóa vĩnh viễn.
* **`ResourceDictionary`:** Tệp XAML tập trung định nghĩa màu sắc, cỡ chữ và kiểu dáng giao diện giúp hoán đổi 3 chế độ màu và nâng cấp UI độc lập với mã xử lý.
* **RIP (Raster Image Processor):** Phần mềm chuyển đổi tệp đồ họa lớn sang dữ liệu phun mực đặt trên máy tính xưởng kết nối trực tiếp tới máy in.
* **`RSA-SHA256`:** Thuật toán chữ ký số khóa công khai (3072-bit PKCS#1 v1.5) tích hợp sẵn trong `.NET Framework 4.8` dùng để xác minh tính xác thực của gói cập nhật trước khi chạy bộ cài.
* **`SanXuat` (`SanXuat to NAS-WS`):** Thư mục dùng chung gốc lưu tệp sản xuất sau phát hành theo cấu trúc ngày (`SanXuat/<YYYY-MM-DD>/`) trên `DS923+` và được đồng bộ một chiều sang `DS918+` tại xưởng.
* **Schannel / TLS 1.2:** Thành phần mã hóa HTTPS tích hợp trong Windows; bắt buộc cài bản vá `KB3140245` và bật cấu hình TLS 1.2 khi chạy trên Windows 7 SP1.
* **SMB / UNC:** Giao thức chia sẻ tệp mạng nội bộ Windows (`\\192.168.1.10\SanXuat\...`) dùng để Thiết kế thả tệp vào `Dropzone` và thợ in mở thư mục lấy tệp trên `DS918+`.
* **SSE (Server-Sent Events) & Managed RFC 6455 WebSocket:** Kênh truyền tín hiệu một chiều chính (`text/event-stream`) từ máy chủ xuống máy trạm và kênh WebSocket thuần C# trên `SslStream` dự phòng cho trường hợp Reverse Proxy đệm SSE trên Windows 7 SP1.
* **SSoT (Single Source of Truth):** Nguồn sự thật duy nhất (tài liệu thiết kế đã duyệt nằm trên GitHub, backlog/thử nghiệm tạm nằm trên Notion).

--------------------------------------------------------------------------------

*Soạn thảo theo quy trình EGM*
