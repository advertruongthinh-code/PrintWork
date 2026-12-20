---
source:
  - server/src/config.rs
---
# PrintWork Wave 7 — Phân vùng mạng, nguồn thao tác và tùy chọn cột

- **Tác giả** `advertruongthinh-code`
- **Trạng thái** Đã duyệt
- **Ngày duyệt** 2026-11-28
- **Mốc khảo sát** `e9e21c3`

## Tổng quan và mục tiêu

Nhân viên in chỉ sử dụng PrintWork qua tuyến xưởng DS918+. Quản lý sản xuất cần biết thao tác đến từ tuyến nào, kể cả khi cùng một phiên chuyển mạng. Người dùng cần thu gọn bảng theo công việc và lấy lại bố cục mặc định khi cần. Wave 7 tách tuyến Internet trên NAS văn phòng, kiểm tra quyền trên từng kết nối, lưu nguồn của thao tác tại thời điểm máy chủ nhận yêu cầu và cho người dùng tự chọn cột.

| Slice | Kết quả nghiệm thu |
| --- | --- |
| 7A | Ba tuyến server mang ba vùng cố định theo listener. Tuyến xưởng khi triển khai chính thức chỉ nhận kết nối từ DS918+. |
| 7B | Đăng nhập, API đã xác thực và bắt tay luồng sự kiện của `operator` chỉ qua tuyến xưởng. Đi nhầm tuyến có hướng dẫn tiếng Việt và dữ liệu chờ gửi còn nguyên. |
| 7C | Mỗi thay đổi nghiệp vụ thành công có nguồn từ yêu cầu tương ứng. Chỉ `manager` thấy nguồn trên API, sự kiện, báo cáo và giao diện. |
| 7D | Cả tám khai báo DataGrid có bộ chọn cột, với chín bố cục độc lập vì hai danh mục dùng chung một view. Dòng thêm nhanh khớp cột đang hiện. |

Phạm vi vận hành giữ Portable `.zip` x64 cho Windows 7/10/11, TLS 1.2 và tiền kiểm `deployment_id`. Máy trạm dùng LAN hoặc HTTPS công cộng theo vai trò, với 0 máy trạm cài Tailscale. Giữ polling 15 giây và Shared Folder Sync hiện có. Dev/QA dùng dải `0.x.y`, chạy cùng bộ client/server Wave 7. Việc tạo tag Release chỉ diễn ra sau khi owner hoàn tất QA thủ công. Phạm vi Wave 7 giới hạn ở ứng dụng PrintWork và tuyến `pw.truongthinhads.vn`.

## Hợp đồng kế thừa và phạm vi

| Nguồn hiện hành | Thay đổi của Wave 7 |
| --- | --- |
| [Wave 6, §7.1, §7.5 và Slice 6C](printwork-v1x-wave6-connectivity-ui.md) | Chuyển ingress tunnel từ cổng 8080 sang 8081. Office giữ 8080. Chỉ listener tunnel dùng `CF-Connecting-IP`. Giữ nguyên điều kiện báo owner trước khi lưu cấu hình Cloudflare. |
| [Thiết kế rebuild, Xác thực Kerberos và Phương án 7/9](printwork-v1-rebuild.md) | Giữ xác thực Kerberos, thời hạn và thu hồi phiên. Thêm nguồn theo yêu cầu và kiểm tuyến sau khi xác thực. |
| [Thiết kế Deployer và phân vai theo SID](printwork-v1x-deployer-and-ad-role-mapping.md) | Vai trò phiên lấy từ `role-mapping.json` theo SID tài khoản và nhóm. Wave 7 kiểm vùng sau khi xác định vai trò. |
| [Domain](../domain.md) | Đồng bộ phần quyền, kết nối và báo cáo với đặc tả đã duyệt. Quy tắc tái hỏi LDAP mỗi command và các tính năng lưu trữ ZIP đóng sổ, CSV, báo cáo tự động trong domain cũ đã được hoãn hoặc thay thế bởi thiết kế rebuild. |

Ngoài phạm vi có kiểm tra LDAP liên tục, quyền ngoại lệ cho nhân viên in, giao diện duyệt log quản trị mới, ZIP đóng sổ, báo cáo tự động, CSV và thay đổi bộ khóa màu. Bản SQLite sao lưu đầy đủ vẫn ở kho quản trị triển khai. Khi xây luồng đóng sổ sau này, phải lọc trường nguồn theo quyền trước khi tạo bản người dùng mở trực tiếp.

## Hành trình nghiệm thu

1. **Mạng xưởng gián đoạn.** Nhân viên in đang có phiên và có lệnh hoàn tất trong hàng đợi. Khi ứng dụng chuyển sang Internet, máy chủ từ chối thao tác và kết nối sự kiện. Ứng dụng hướng dẫn kiểm tra mạng nội bộ xưởng, tiếp tục cho xem dữ liệu ngoại tuyến đã có và giữ hàng đợi cùng phiên. Khi DS918+ hoạt động lại tại `https://192.168.1.10:8443`, cùng phiên gửi lại các mục chờ qua tuyến đã xác minh.
2. **Quản lý chuyển mạng.** Quản lý đăng nhập ở văn phòng, sau đó sửa lệnh qua Internet bằng cùng phiên. Nguồn tạo phiên vẫn là **Văn phòng**, nguồn hoạt động gần nhất được ghi nhận của phiên và nguồn sửa lệnh là **Internet ngoài**. Một điều phối viên đọc chính lệnh đó qua API, nhận sự kiện hoặc xuất Excel chỉ thấy dữ liệu được cấp quyền.
3. **Chốt báo cáo và thu hồi phiên.** Quản lý chốt một báo cáo qua tuyến xưởng rồi thu hồi một phiên qua Internet. Báo cáo giữ nguồn **Xưởng** kể cả khi lệnh phát sinh thay đổi sau chốt. Nhật ký quản trị ghi người thực hiện và **Internet ngoài**. Nguồn hoạt động gần nhất của phiên bị thu hồi vẫn phản ánh hoạt động của chính phiên đó.
4. **Tùy chỉnh bảng.** Quản lý ẩn cột nguồn và một cột nằm giữa các ô nhập nhanh, kéo đổi thứ tự, rồi mở lại ứng dụng. Bố cục được phục hồi, dòng thêm nhanh khớp bảng và vẫn nhập được bằng bàn phím. Khôi phục mặc định áp dụng cho bảng đang mở. Điều phối viên dùng chung cấu hình máy vẫn chỉ thấy các cột hợp lệ với vai trò của mình.

## Kiến trúc và hợp đồng

### 7A — Vùng do listener quyết định

| Tuyến đến DS923+ | Listener | Vùng |
| --- | --- | --- |
| Máy văn phòng → DSM Reverse Proxy | `PUBLIC_LISTEN_ADDR=127.0.0.1:8080` | `office_lan` |
| Máy xưởng → DSM Reverse Proxy DS918+ → Tailscale | `TAILSCALE_LISTEN_ADDR=100.100.99.123:8080` | `workshop_lan` khi peer hợp lệ |
| Internet → Cloudflare → cloudflared chạy trên DS923+ | `TUNNEL_LISTEN_ADDR=127.0.0.1:8081` | `external_internet` |

Cả ba listener dùng chung trạng thái, DB và bộ phát sự kiện. Router của mỗi listener mang ngữ cảnh vùng bất biến đặt tại server. Thiếu ngữ cảnh vùng hoặc sai peer xưởng thì từ chối trước khi xác thực hoặc ghi. Công cụ test gắn ngữ cảnh rõ ràng. Header từ máy trạm và tên miền đích không tham gia phân loại. `CF-Connecting-IP` chỉ phục vụ nhận diện IP/rate limit ở listener tunnel khi peer thuộc danh sách proxy tin cậy. DSM giữ cơ chế xác định IP riêng từ proxy được xác minh cấu hình, với peer TCP làm giá trị dự phòng.

```mermaid
flowchart LR
    O["LAN văn phòng → DSM DS923+"] --> P["8080 office_lan"]
    W["LAN xưởng → DSM DS918+ → Tailscale"] --> Q["Peer DS918+ → workshop_lan"]
    I["Internet → Cloudflare Tunnel"] --> T["8081 external_internet"]
    P --> A["Xác thực, kiểm vùng và quyền"]
    Q --> A
    T --> A
    A --> D["Giao dịch và nguồn → SQLite"]
    A --> R["Chiếu theo quyền → API, SSE/WS, XLSX"]
```

`WORKSHOP_PROXY_TAILSCALE_IP` là một IP peer TCP. Khi đặt, mọi kết nối sai IP tại listener xưởng bị từ chối, kể cả truy cập health trên listener đó. Compose QA có thể để trống để nối trực tiếp từ máy dev. Tệp Compose production ghim hai listener loopback, yêu cầu địa chỉ Tailscale và IP peer. Giá trị peer dự kiến là `100.111.97.82`, xác nhận lại với quản trị NAS. Sai định dạng, địa chỉ trùng hoặc không bind được listener đã cấu hình làm khởi động thất bại. Các listener cấu hình thành công hết trước khi mở nhận yêu cầu.

DSM của DS918+ chỉ mở HTTPS proxy cho dải LAN xưởng được quản trị duyệt. DSM của DS923+ chỉ mở proxy văn phòng cho LAN văn phòng được duyệt. Kênh quản trị NAS, Tailscale của máy dev, alias công cộng cũ và Internet không được đi vào các cổng proxy LAN. Điều kiện nghiệm thu gồm xác nhận kết nối từ đúng hai LAN, loopback từ bên trong DS923+ và đường vào công cộng duy nhất qua cloudflared. DS918+ được tin cậy chuyển tiếp người dùng LAN xưởng. Địa chỉ IP máy trạm không được dùng để cấp quyền.

### 7B — Quyền truy cập và khôi phục kết nối

| Bề mặt | Kiểm tra |
| --- | --- |
| `POST /api/auth/login` | Xác thực AD để xác định vai trò, kiểm tra vùng ngay trước khi tạo phiên hoặc phát token. |
| API đã xác thực, gồm `/api/auth/me`, đăng xuất và thao tác hàng loạt | Dùng chung kiểm tra trong `AuthSession` sau khi xác thực token, thiết bị, hạn và trạng thái thu hồi, trước logic nghiệp vụ. |
| SSE và bắt tay WebSocket tại `/api/events` | Kiểm tra bằng cùng extractor trước response stream/HTTP 101. Kết nối đang mở gắn với đúng listener cho đến khi đóng. Mỗi lần kết nối lại được kiểm tra lại. |
| Health, phiên bản và tải gói cập nhật | Giữ truy cập công khai theo hợp đồng hiện hành. Kết quả health không cấp quyền vào nghiệp vụ. |

`operator` ở tuyến văn phòng hoặc Internet nhận HTTP 403 với mã `network_zone_forbidden`. `coordinator` và `manager` dùng được cả ba tuyến đã xác minh trong phạm vi quyền hiện hành. Giữ thứ tự hiện có: kiểm cổng phiên bản, deployment, thông tin xác thực và hạn/thu hồi trước khi xét vùng và quyền nghiệp vụ. Yêu cầu bị chặn theo vùng không tạo phiên, cập nhật bản ghi hay phát sự kiện. Quyền của client chỉ giúp hiển thị và khôi phục, server luôn quyết định.

Vai trò xác định từ SID theo `role-mapping.json` khi tạo phiên, dùng tới lúc hết hạn hoặc bị thu hồi. Đổi ánh xạ và khởi động lại sẽ thu hồi phiên có mã băm ánh xạ khác. Khi quản trị thay đổi thành viên AD mà bảng ánh xạ giữ nguyên, thu hồi phiên đang hoạt động trước khi cấp lại quyền phiên mới. Tín hiệu thu hồi hiện hành đóng SSE/WS và yêu cầu đăng nhập lại. Bắt tay mới từ token hết hạn hoặc bị thu hồi nhận 401. Không gửi thông tin nguồn thêm sau khi luồng xử lý tín hiệu thu hồi.

| Tình huống nhận 403 vùng | Hành vi client |
| --- | --- |
| Đăng nhập lần đầu | Báo cần vào mạng xưởng và chọn tuyến DS918+ đã xác minh. Mật khẩu chỉ gửi khi người dùng chủ động thử lại theo tiền kiểm origin, TLS và deployment hiện có. |
| REST, khôi phục DPAPI hoặc bắt tay SSE/WS | Giữ token, DPAPI, dữ liệu ngoại tuyến theo deployment/user và `client_op_id`. Đưa phiên nhân viên in về chờ tuyến xưởng. Khi mở ứng dụng, dùng lại nhánh bind phiên ngoại tuyến đã xác minh. SSE từ chối theo vùng không thử WS trên cùng origin. |
| Gửi thao tác chờ | Dừng lượt khi gặp 403 cấp request. Các mục chưa xác nhận vẫn pending. Nếu lần gửi trước đã được xử lý, cơ chế chống trùng trả kết quả cũ. |
| Người dùng chủ động đăng xuất | Giữ luồng xác nhận khi còn hàng đợi. Sau khi xác nhận, kết thúc phiên và bỏ DPAPI tại máy, giữ các mục chờ theo quy tắc hiện có. Yêu cầu thu hồi phía server chỉ thành công từ tuyến được phép. Nếu đang chờ tuyến, báo đăng xuất tại máy và để quản lý thu hồi ngay hoặc để phiên hết hạn. |

Sau 403 vùng, client mở tối đa một lượt phục hồi cho phiên và bỏ origin đã bị từ chối trong lượt đó. Thử các ứng viên còn lại dù tuyến văn phòng nhanh hơn. Chỉ gửi bearer tới origin hợp lệ theo Wave 6, cùng TLS/deployment đã xác minh. Gọi `GET /api/auth/me` ngay trên origin ứng viên. Chốt origin đã xác thực theo phiên, tài khoản và deployment cho REST, SSE/WS và lượt gửi hàng đợi. Lượt health thường không thay được tuyến nghiệp vụ đang giữ. Nếu phiên hoặc tuyến đổi giữa xác nhận và gửi, hủy kết quả cũ và kiểm lại. Khi hết ứng viên, chờ theo backoff hiện có và bắt đầu lượt mới. 401 và 426 giữ luồng xử lý phiên hoặc cập nhật hiện hành.

REST và SSE đọc mã lỗi JSON. WPF dùng kết quả `/api/auth/me` trên cùng origin đã xác minh để phân biệt HTTP 403 từ bắt tay WS với 403 do proxy. Chỉ vào trạng thái chờ tuyến khi mã là `network_zone_forbidden`. Giữ các mốc Wave 6: 1200 ms giới hạn health probe và 300 ms là cửa sổ ưu tiên LAN. Chúng không phải thời gian chờ của API có xác thực.

Trước khi đưa ra xưởng, cấu hình quản trị hiện có trong `%ProgramData%\PrintWork\trusted-endpoints.json` phải cấp đúng origin DS918+, UUID cụm và thông tin TLS. Nghiệm thu từ gói Portable và hồ sơ quản trị dự định dùng, xác nhận cùng phiên gửi lại được mà không cần một lượt cấp tin cậy mới. Máy chỉ có origin tự thêm/đã ghi nhớ mà thiếu origin DS918+ được tin cậy giữ hàng đợi và cần quản trị bổ sung hồ sơ. Không gửi bearer tới origin chưa được cấp quyền.

### 7C — Lưu nguồn, kiểm toán và phân quyền đầu ra

Hợp đồng vùng dùng ba giá trị chữ thường trong bảng tuyến. Nguồn ghi và sự kiện lấy từ yêu cầu server đã chấp nhận. Request body, header, thời điểm người dùng bấm khi ngoại tuyến và vùng tạo phiên không gán nguồn cho lần ghi. Một batch dùng cùng vùng cho từng mục đã ghi mới. Replay, từ chối, thất bại và no-op không đổi nguồn của đối tượng nghiệp vụ. Biên nhận chống trùng giữ nguồn thao tác lần đầu, nếu có. Lần trả lại biên nhận áp quyền hiện tại và không phát sự kiện mới. Nếu hiện hành tạo bản ghi `offline_complete_conflict`, bản ghi mới có nguồn của request phát hiện xung đột, còn lệnh giữ nguồn thao tác cuối trước đó. Đồng bộ NAS, purge và cập nhật kỹ thuật nền không gán vùng người dùng.

| Nơi lưu | Nguồn và thời điểm |
| --- | --- |
| `sessions` | `created_network_zone` bất biến. `last_network_zone` bắt đầu bằng vùng đăng nhập, cập nhật khi chấp nhận mở SSE/WS, có giao dịch nghiệp vụ mới hoặc tự đăng xuất. Lần đọc thường, heartbeat và việc quản lý thu hồi phiên của người khác không đổi nguồn hoạt động gần nhất của phiên đích. Ghi cùng giao dịch nghiệp vụ khi có giao dịch và bỏ lượt cập nhật nếu vùng không đổi. |
| `orders` | `last_network_zone` đổi cùng giao dịch tạo/sửa/chuyển trạng thái có hiệu lực hoặc xác nhận đã thấy lần đầu. Xác nhận đã thấy giữ hợp đồng hiện có về revision và loại sự kiện. |
| `order_events`, `order_file_versions`, `deletion_audit_log` | `network_zone` gắn với mỗi sự kiện, phiên bản tệp hoặc bản ghi xóa thực tế. Những thao tác thay đổi nhiều bản ghi ghi nguồn cùng giao dịch hiện có. |
| `monthly_reports` | `network_zone` là vùng chốt từng revision. Snapshot và Excel báo cáo đã chốt dùng nguồn lần chốt đó. Đánh dấu có thay đổi sau chốt không ghi lại nguồn. |
| `app_settings` | `network_zone` là vùng của lần ghi cấu hình gần nhất. |
| `admin_audit_log` | Thêm dòng khi tạo/sửa danh mục, đổi liên kết máy–vật liệu, cập nhật cài đặt, thu hồi phiên quản trị hoặc cập nhật danh sách khay Dropzone độc lập với lệnh. Mỗi bản ghi gồm ID, thời điểm server, username người thực hiện, loại thao tác, loại đích, định danh đích, vùng và `affected_count` có thể để trống. Thu hồi ghi một dòng mỗi phiên thực sự thay đổi. Khay Dropzone ghi `affected_count` là số mục DB thực sự thêm/bỏ. Ghi cùng giao dịch với thay đổi DB và giữ xử lý tệp/cleanup hiện có. |

Migration `0005` thêm trường nullable có ràng buộc miền giá trị vào các bảng hiện có, tạo bảng audit và tiến `PRAGMA user_version` trong cùng giao dịch. Dữ liệu lịch sử giữ `NULL`; giao diện quản lý dùng dấu `—`. `admin_audit_log` chỉ nhận sự kiện mới với vùng hợp lệ. Định danh đích dùng ID hoặc khóa đã định danh sẵn, không lưu thông tin xác thực, IP hay nội dung tệp. Nhật ký độc lập với thời hạn phiên và giữ theo chính sách sao lưu của triển khai. Wave 7 chưa đặt lịch xóa audit. Kiểm số bản ghi phát sinh theo batch và theo dõi kích thước trên bộ QA trước khi đưa ra công ty. Server phát sự kiện sau khi commit và giữ quy tắc lọc người nhận hiện có.

Với cấu hình và danh mục, so sánh dữ liệu sau chuẩn hóa bằng các quy tắc hiện có, gồm so sánh tập ID máy–vật liệu. Cùng giá trị là no-op. Thu hồi một phiên phân biệt không tìm thấy, đã thu hồi và vừa thu hồi. Giữ kết quả HTTP hiện hành với phiên đã thu hồi. Chỉ ghi audit, cập nhật nguồn phiên thực hiện và phát tín hiệu khi chuyển trạng thái.

| Đầu ra | Nguồn quản lý được xem |
| --- | --- |
| Danh sách/chi tiết lệnh, kết quả ghi và batch | `last_network_zone` trên lệnh. `network_zone` trên sự kiện và phiên bản tệp được trả trong chi tiết. |
| Danh sách phiên quản trị | `created_network_zone` và `last_network_zone`. Xem dưới nhãn **Nguồn đăng nhập** và **Nguồn hoạt động gần nhất**. |
| Báo cáo và cấu hình được trả về | `network_zone` trên revision đã chốt và cấu hình nếu response chứa bản ghi cấu hình. Dòng báo cáo trực tiếp dùng `last_network_zone` của lệnh; bản đã chốt dùng nguồn chốt ở cấp báo cáo. Tác vụ nền nếu được triển khai sau này để nguồn chốt `NULL`. |
| SSE/WS | `network_zone` của biến cố do một request đã ghi thành công. Batch có cùng nguồn dùng trường chung. Thông báo nền, gộp nhiều nguồn, heartbeat và tín hiệu đóng phiên không mang trường. |
| XLSX server và WPF | Báo cáo chốt có nguồn lần chốt ở phần tóm tắt. Xuất lệnh đã chọn, lệnh lọc và báo cáo trực tiếp có cột **Nguồn thao tác cuối** trong phần chi tiết cho quản lý. |

Tại ranh giới HTTP, batch, SSE/WS và xuất tệp, chọn dữ liệu theo `ActorScope` hoặc phiên đã xác thực của client khi xuất cục bộ. JSON bỏ khóa nguồn khi giá trị trống. Điều phối viên và nhân viên in không nhận các khóa này ở bất kỳ cấp lồng nào hoặc trong JSON snapshot. Workbook cho các vai trò đó giữ hình dạng hiện hành, kể cả sheet ẩn, metadata và chuỗi dùng chung. Log xóa và log quản trị ở phạm vi kiểm toán phía máy chủ, theo chính sách đọc của từng kho; Wave 7 không công bố endpoint đọc log mới.

### 7D — Cột theo bảng và theo vai trò

Nút **Cột** trên bảng Lệnh văn phòng và bảng Lệnh xưởng, cùng menu tiêu đề trên mọi DataGrid, mở cùng danh sách checkbox và **Khôi phục mặc định**. Chuột phải hoặc phím Menu/`Shift+F10` khi tiêu đề có focus mở menu. Nút hỗ trợ Enter/Space và trả focus về điểm mở sau khi đóng. Lưu bố cục bằng khóa cột ổn định và tiếp tục dùng các khóa bảng hiện có. Khi nâng bố cục v2 lên v3, giữ chiều rộng và thứ tự, dùng mặc định cho độ hiển thị vì v2 chỉ lưu ảnh chụp trạng thái UI. Bố cục v3 thiếu lựa chọn hoặc cột mới cũng dùng mặc định của cột. Đổi ẩn/hiện giữ chiều rộng và thứ tự. Khôi phục đặt lại ba thuộc tính ở các cột vai trò hiện tại điều chỉnh được.

| Khóa bảng | Cột luôn hiện khi người dùng có quyền vào bảng | Điểm mở |
| --- | --- | --- |
| `office.orders` | Mã lệnh (`Code`) | Nút Cột và tiêu đề |
| `workshop.orders` | Mã lệnh (`Code`) | Nút Cột và tiêu đề |
| `reports.monthly` | Phiên bản báo cáo (`Revision`) | Tiêu đề |
| `reports.live` | Mã lệnh (`OrderCode`) | Tiêu đề |
| `admin.sessions` | Tài khoản (`Username`) | Tiêu đề |
| `admin.printers` | Mã và tên máy (`Code`, `Name`) | Tiêu đề |
| `admin.materials` | Tên (`Name`) | Tiêu đề |
| `admin.postprocesses` | Tên (`Name`) | Tiêu đề |
| `admin.crossstats` | Máy in và vật liệu (`Printer`, `Material`) | Tiêu đề |

Giữ quyền vào bảng theo vai trò hiện có. Quyền của từng cột ưu tiên trước bố cục đã lưu và khôi phục. Cột nguồn mặc định hiện cho quản lý, có thể ẩn. Cột và giá trị nguồn vắng mặt trong menu, ô, clipboard, bộ lọc và UI Automation đối với vai trò khác. Cột thao tác dùng điều kiện quyền hiện có và giữ hiện khi chức năng nhập nhanh cần nút thực thi. Vai trò khác không ghi đè lựa chọn đã lưu của cột họ không có quyền thấy.

`QuickAddRowPresenter` cập nhật theo `Visibility`, thứ tự và bề rộng. Khi dòng thêm mở, giữ hiện `Customer`, `ReceivedDate` và `AreaM2` (nút tạo/hủy) tại Lệnh văn phòng, `MaxWidthMm` và `Actions` tại Máy in, `Actions` tại Vật liệu/Gia công. Cột định danh luôn hiện theo bảng trên. Hiện lý do trong bộ chọn nếu mục khóa tạm và khôi phục sở thích khi gửi thành công hoặc hủy dòng. Chỉ lưu lựa chọn thực tế của người dùng. Tái dùng bộ brush Light/Dark hiện có. Chi tiết, sự kiện, phiên bản tệp, phiên và báo cáo dùng nhãn **Văn phòng**, **Xưởng**, **Internet ngoài**. Màu hỗ trợ nhận diện, nhãn thể hiện đầy đủ ý nghĩa.

## Phương án đã cân nhắc

| Phương án | Lợi ích | Lý do tác giả loại |
| --- | --- | --- |
| Một cổng office và tunnel, phân vùng từ header | Ít cấu hình triển khai | Header ở cổng dùng chung không chứng minh đường đi vật lý. |
| Chỉ lưu vùng lúc đăng nhập | Mỗi phiên chỉ cần một lần ghi | Phiên có thể đổi mạng mà tiếp tục hoạt động trong cùng deployment. |
| Chỉ dùng menu chuột phải tiêu đề | Không tốn chỗ thanh công cụ | Khó tìm trong bảng thao tác thường xuyên, nhất là khi dùng bàn phím. |

## Triển khai, quay lui và điều kiện phát hành

1. Trên QA, đồng bộ phiên bản server, client Portable và ngưỡng manifest về cùng nhánh `0.x.y`. `VERSION`, phiên bản workspace Rust và cấu hình mẫu ở mốc bàn giao đang là `1.0.0`. Dự kiến `0.7.0` cho nguồn và gói Wave 7, triển khai thử trên endpoint/manifest QA riêng với bộ Portable sạch. Manifest QA có phiên bản mới nhất và ngưỡng tối thiểu bằng bản Wave 7 đang thử; client dưới ngưỡng nhận 426. Chỉ cập nhật manifest chính thức sau khi chủ dự án QA và máy trạm xác minh tải được ZIP có SHA-256 và chữ ký RSA hợp lệ. Giữ quy tắc updater không hạ phiên bản.
2. Tạo và diễn tập khôi phục backup SQLite bằng quy trình hiện có. Ghi lại image và cấu hình tuyến. Trước khi khởi động server Wave 7, đóng truy cập nghiệp vụ của ba tuyến trong cửa sổ chuyển đổi, bao gồm đường vào cũ nếu còn hoạt động. Báo owner trước khi lưu cấu hình Cloudflare. Khởi động với ba listener, chuyển ingress tunnel sang `8081`, giữ DSM văn phòng ở `8080` và DS918+ tại địa chỉ Tailscale. Giữ hostname PrintWork, chứng chỉ và pin hiện có.
3. Kiểm trước trên môi trường QA cô lập: từ mỗi ingress, xác minh deployment, ghi thao tác tổng hợp với quyền quản lý, xem nguồn và kiểm ca cho phép/từ chối theo vai trò. Trong cửa sổ chuyển thật, đối chiếu cấu hình đích do quản trị duyệt, kiểm health, peer và tình trạng khóa các đường cũ trước khi mở từng tuyến. Mở văn phòng, xưởng, rồi tunnel; chạy ngay lại kiểm tra quyền và nguồn với tài khoản thử được duyệt. Đóng lại tuyến vừa mở nếu sai vùng, sai quyền hoặc sai peer. Dữ liệu công ty không dùng làm fixture.
4. Nếu chỉ lỗi tunnel, khóa tuyến này và giữ các tuyến đã kiểm còn chạy Wave 7. Nếu phải quay về server trước Wave 7, giữ đóng nghiệp vụ trên cả ba tuyến và giữ manifest ở mốc an toàn trước cutover. Sau khi Wave 7 đã nhận một lượt ghi nghiệp vụ, phương án mặc định là dừng ghi, sao lưu nhất quán và giữ nguyên SQLite v5 để sửa rồi khởi động lại bằng bản thực thi chính sách. Bản cũ chỉ chạy trong môi trường bảo trì với dữ liệu riêng. Nhờ đó lệnh, nguồn và biên nhận chống trùng mới vẫn nằm trong DB v5. Chỉ dùng backup v4 theo quy trình này khi đã xác nhận chưa có lượt ghi nghiệp vụ sau migration. Trước khi mở lại từ bất kỳ bản backup nào, vô hiệu hóa toàn bộ phiên được phục hồi và kiểm token từng bị thu hồi vẫn bị từ chối. Nếu chưa xác minh được dữ liệu hoặc chính sách, duy trì cửa sổ bảo trì.
5. Triển khai chính thức khi xác nhận IP proxy DS918+, kiểm đủ ba tuyến và có kết quả QA thủ công của owner. Không tự tạo tag Release.

Các slice có thể tích hợp lần lượt trong môi trường dev. Bản QA nghiệm thu ghép client và server Wave 7 cùng phiên bản. Nhóm thử dùng gói Portable mới qua tuyến QA trước khi đổi tuyến triển khai thật. Các cặp Wave 6/Wave 7 chéo phiên bản chỉ có giá trị kiểm tra dừng an toàn ở môi trường cô lập và không phải mốc triển khai. Chốt chặn 7B luôn có hiệu lực trên server Wave 7. Client cũ gặp 403 khi sai vùng và cần thay bằng gói QA đã chốt; server cũ không có chốt vùng Wave 7 nên không mở nghiệp vụ cho client Wave 7 khi quay lui. Ngưỡng cập nhật chính thức chỉ nâng sau khi xác nhận đường tải gói cập nhật đã ký.

## Kế hoạch triển khai chi tiết

### 7A — Cổng và ngữ cảnh vùng

- `server/src/config.rs`, `server/src/main.rs`: đọc/kiểm địa chỉ và IP, khởi tạo listener, gắn router theo vùng, kiểm tra peer xưởng trước khi xử lý và đưa các listener vào shutdown chung.
- `server/src/routes/mod.rs`, `server/src/auth.rs`, `server/src/domain.rs`: đưa ngữ cảnh vùng vào request, khai báo kiểu vùng dùng xuyên suốt và tách quy tắc chọn IP cho tunnel khỏi việc chọn vùng.
- `deploy/.env.example`, `deploy/docker-compose.yml`, tệp mới `deploy/docker-compose.production.yml` và `.github/release-checklist.md`: khai báo biến mẫu, cấu hình bắt buộc trong production và checklist ingress/peer, kiểm tra cả ba tuyến, thông báo owner trước khi lưu ingress Cloudflare, trình tự quay lui và cấp hồ sơ quản trị DS918+. Ghi lệnh chạy ghép `docker compose -f docker-compose.yml -f docker-compose.production.yml --profile tunnel up -d` từ thư mục `deploy`. Giữ Docker healthcheck hiện có ở 8080. `scripts/tooling/compute-fingerprints.ps1` đưa overlay mới vào SHA-256 của verify. Kiểm config bằng lệnh ghép tương ứng với `config --quiet` và biến giả lập. CI/release smoke dùng Docker bridge riêng, giữ cấu hình đó.

### 7B — Chặn vai trò và giữ hàng đợi

- `server/src/error.rs`, `server/src/routes/mod.rs`, `server/src/routes/system.rs`: thêm mã lỗi 403, kiểm tra trước tạo phiên/ghi/đăng ký stream, truyền ngữ cảnh đã xác thực sang handler.
- `client/src/PrintWork.Core/Services/ApiClient.cs`, `RouteSelector.cs`, `SseEventListener.cs` trong cùng thư mục: giữ một trạng thái phục hồi theo phiên, gọi `/api/auth/me` theo origin ứng viên, ràng buộc kết quả với lần chọn tuyến và phiên đã kiểm. REST, WPF event listener và Outbox phải dùng origin đã chốt. Phân biệt HTTP 403 khi bắt tay WS bằng phép kiểm nêu ở 7B. Tái dùng giới hạn health và chứng thực origin ở Wave 6 §7.1–7.2.
- `client/src/PrintWork.Core/ViewModels/LoginViewModel.cs`, `WorkshopShellViewModel.cs` trong cùng thư mục, `client/src/PrintWork.Desktop/App.xaml.cs`: chuyển lỗi thành trạng thái có thể khôi phục, kết nối lại mà không xóa phiên hoặc outbox. `client/src/PrintWork.Core/Contracts/LocalizationKeys.cs` và `client/src/PrintWork.Desktop/Resources/Strings.resx` cung cấp thông điệp.

### 7C — Migration, ghi theo yêu cầu và bảo vệ đầu ra

- Tạo `server/migrations/0005_network_zone.sql`; cập nhật `server/src/db/mod.rs` và các module cùng thư mục `audit.rs`, `orders.rs`, `dropzone.rs`, `sessions.rs`, `reports.rs`, `catalogs.rs` để dùng migration, giao dịch, batch và loại bản ghi tương ứng.
- `server/src/routes/orders.rs`, `catalogs.rs`, `system.rs` trong cùng thư mục và `server/src/events.rs`: chuyển vùng server vào lệnh ghi, lọc DTO đọc/ghi và cả hai transport theo quyền hiện tại. Tách kết quả đã ghi mới và biên nhận trả lại để chỉ phát sự kiện cho thay đổi mới. Hai route xuất báo cáo/lệnh truyền kiểu xuất và quyền đã xác thực vào `server/src/reports.rs`. Route báo cáo đọc metadata nguồn của revision cùng dữ liệu snapshot, bộ ghi XLSX dùng metadata đó ở phần tóm tắt.
- `client/src/PrintWork.Core/Contracts/ApiModels.cs`, `LocalizationKeys.cs` trong cùng thư mục; `client/src/PrintWork.Core/ViewModels/OrderDetailViewModel.cs`, `OrderPresentationModels.cs`, `OfficeShellViewModel.cs`, `AdminCatalogViewModel.cs` trong cùng thư mục; `client/src/PrintWork.Desktop/Resources/Strings.resx`: truyền nguồn từ DTO đến nhãn bản địa hóa. Hiển thị tại `client/src/PrintWork.Desktop/Views/Tabs/OrdersWorkspaceView.xaml`, `ReportsWorkspaceView.xaml` và `client/src/PrintWork.Desktop/Views/Admin/AdminSystemSessionsView.xaml`. `OfficeShellViewModel.cs` dựng danh sách cột và dữ liệu theo vai trò trước khi gọi bộ xuất XLSX cục bộ hiện có.

### 7D — Bộ chọn cột và đồng bộ dòng nhập

- `client/src/PrintWork.Core/Services/LocalConfigStore.cs`, `client/src/PrintWork.Desktop/Views/UiHelpers.cs`, `client/src/PrintWork.Desktop/Controls/QuickAddRowPresenter.cs`: đọc và lưu cột, áp dụng ràng buộc quyền, theo dõi thay đổi bố cục và gỡ đăng ký khi view bị tháo.
- `client/src/PrintWork.Desktop/Views/Tabs/OrdersWorkspaceView.xaml`, `OrdersWorkspaceView.xaml.cs`, `ReportsWorkspaceView.xaml.cs` trong cùng thư mục; `client/src/PrintWork.Desktop/Views/WorkshopShellWindow.xaml`, `WorkshopShellWindow.xaml.cs` trong cùng thư mục; các code-behind `AdminPrintersView.xaml.cs`, `AdminSystemSessionsView.xaml.cs`, `AdminCrossStatsView.xaml.cs` và `SimpleCatalogView.xaml.cs` trong `client/src/PrintWork.Desktop/Views/Admin/`: nối bộ chọn cho tám DataGrid, chín khóa lưu và cấp danh sách cột định danh/quyền. Thêm nhãn vào `LocalizationKeys.cs` và `Strings.resx` theo các đường dẫn trên.

### Tài liệu, phiên bản và kiểm chứng cho cả bốn slice

- `docs/domain.md`, `docs/designs/printwork-v1x-wave6-connectivity-ui.md`: cập nhật hợp đồng quyền, nguồn và ingress ở đợt code tương ứng. `docs/designs/printwork-v1x-wave7-network-zone-and-columns.md` và `docs/designs/SITEMAP.md`: lưu và lập chỉ mục sau duyệt thiết kế.
- `VERSION`, `Cargo.toml`, `Cargo.lock` và `deploy/.env.example`: đồng bộ phiên bản QA và ngưỡng tối thiểu giả lập khi triển khai kiểm thử cùng bộ. Bước này không gắn tag.
- `server/tests/integration_api.rs`, các module server đã nêu và `server/src/reports.rs`: thêm kiểm thử ba listener, migration, cập nhật nguồn và hai loại XLSX server theo ma trận dưới. Dùng dữ liệu tổng hợp.
- `client/tests/PrintWork.Core.Tests/TrustedRouteTests.cs`, `EventListenerTests.cs`, `OfflineWorkshopResilienceTests.cs`, `OrderViewModelTests.cs` và `Wave5BatchCoreTests.cs` trong cùng thư mục: thử từ chối do vùng, tự phục hồi qua DS918+ dù origin văn phòng nhanh hơn, phiên DPAPI và trạng thái pending, khôi phục cấu hình cột cũ và kiểm cả workbook cục bộ theo vai trò.
- `client/tests/PrintWork.InteractiveAudit/ColumnLayoutAudit.cs`, `Program.cs` trong cùng thư mục và `client/src/PrintWork.Desktop/SmokeScreenshotRunner.cs`: kiểm tra chín bố cục, đổi vai trò, reset, bàn phím, dòng nhập và ảnh Light/Dark thực tế. Chạy `pwsh -File scripts/tooling/verify.ps1`, mở PNG sau lần cập nhật UI cuối và lưu bằng chứng theo từng lát cắt.

| Slice | Bằng chứng để đi tiếp |
| --- | --- |
| 7A | Fixture TCP truy cập cả ba listener, kiểm vùng gắn đúng theo cổng, input header không đổi vùng, peer xưởng sai bị từ chối và cấu hình production thiếu peer bị chặn. `docker compose config --quiet` với cấu hình giả lập, health ở cổng cũ và danh sách ingress đã kiểm. |
| 7B | Ma trận 3 tuyến × 3 vai trò trên login, REST, SSE, WS. Xác minh 401, 403 vùng, 426 riêng. Thu hồi/hết hạn trong hoặc sau bắt tay đóng luồng. Với WS 403 từ proxy, thử `/api/auth/me` trả 200 hoặc 403 thường và xác nhận client giữ cách xử lý WS cũ. Nếu API trả mã vùng, chỉ mở một lượt phục hồi dù REST và stream cùng bị từ chối. Sau khởi động lại bằng DPAPI, outbox còn pending khi văn phòng/tunnel khỏe và được gửi qua DS918+ khi tái xuất hiện. Đổi origin giữa kiểm `/api/auth/me` và replay phải chặn replay cho tới khi kiểm lại. |
| 7C | SQLite mới và fixture v4 lên v5. Thử giao dịch lỗi, mục thành công/thất bại trong batch, replay và bảo toàn nguồn. Kiểm API lệnh, lịch sử, phiên, báo cáo, đầu ra ghi và cả SSE/WS theo vai trò. XLSX server gồm báo cáo chốt và lệnh lọc. XLSX WPF gồm lệnh chọn, lệnh lọc và báo cáo trực tiếp. Quản lý thấy đúng vị trí và nguồn, điều phối viên/nhân viên in chỉ có đầu ra họ được cấp và không có dữ liệu nguồn trong các phần workbook. |
| 7D | Mỗi khóa bảng chịu lọc theo vai trò. Thử bố cục v2 lên v3, ẩn/hiện, thứ tự, độ rộng, khôi phục mặc định và bàn phím. Kiểm mở, tạo, hủy dòng tại bốn bảng nhập nhanh. Quản lý ẩn cột nguồn, điều phối viên khôi phục mặc định rồi quản lý vào lại vẫn giữ lựa chọn cột nguồn. PNG Light/Dark, DPI 125% và 150% trên Win 10/11. |
| Nghiệm thu chung | Portable trên Win 7/10/11 x64, máy xưởng nối LAN và không cài Tailscale. Thử ngắt tuyến và phục hồi cùng phiên. Diễn tập bảo toàn lệnh, vùng và biên nhận phát sinh trên SQLite v5 khi phải dừng sau migration. Thử khôi phục backup và xác nhận cả token từng thu hồi lẫn token cũ trong bản backup bị từ chối. Xác nhận `NAS_PROBE_INTERVAL_SECS=15` và đối chiếu khoảng thời gian quan sát giữa các lần probe trên QA. Đạt điều kiện triển khai trước khi đề xuất tag Release. |

## Chú giải

- **Listener** là địa chỉ và cổng mà server tiếp nhận kết nối.
- **Nguồn thao tác** là vùng kết nối do PrintWork xác định tại server.
- **Outbox** là hàng đợi cục bộ của thao tác đã thực hiện khi mất kết nối.
- **SSE/WS** là hai cách nhận sự kiện trực tiếp, cùng dùng tuyến đã qua xác minh.
- **`deployment_id`** là UUID nhận diện cụm PrintWork, dùng để xác minh đang kết nối đúng server.
