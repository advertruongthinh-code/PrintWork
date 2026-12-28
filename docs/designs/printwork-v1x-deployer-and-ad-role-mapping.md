---
source:
  - server/src/auth.rs
  - server/src/role_mapping.rs
  - server/src/krb5_shim.c
  - server/src/db/role_mapping_change.rs
  - server/src/db/sessions.rs
  - client/src/PrintWork.Deployer/**
  - client/src/PrintWork.Deployer.Core/**
  - client/src/PrintWork.Deployer.Remote/**
  - scripts/release/**
---
# PrintWork.Deployer: triển khai NAS và ánh xạ vai trò AD theo SID

*   **Tác giả:** advertruongthinh-code
*   **Trạng thái:** Approved ngày 2026-11-29 (đã áp dụng kết quả rà soát EGM giai đoạn 5 đến 9, ngày 2026-11-28 đến 2026-11-29; chủ dự án đã duyệt bản cuối và đã đăng ký `approved` trong `SITEMAP.md`)
*   **Ngày:** 2026-11-28 (cập nhật 2026-11-29)
*   **Nguồn:** tài liệu brainstorm cục bộ (`.dev/egm/deployer/concepts_brief.md`, không có trên GitHub). Tài liệu này tóm tắt đủ các quyết định cần thiết nên không cần đọc nó. Thuật ngữ xem **Chú giải thuật ngữ** ở cuối tài liệu.

--------------------------------------------------------------------------------

## Overview (Tổng quan)

`PrintWork.Deployer` là ứng dụng Windows Portable (WPF, `.NET Framework 4.8`, giải nén chạy thẳng, đi kèm GitHub Release) để chủ dự án triển khai, nâng cấp, sao lưu, khôi phục và gỡ PrintWork trên hai NAS Synology:

*   `DS923+` ở văn phòng: chạy `printwork-server`, SQLite, Active Directory (AD) và chia sẻ `XuatFile`. Mọi thao tác ghi của Deployer nằm trên máy này.
*   `DS918+` ở xưởng: nhận đồng bộ một chiều thư mục `SanXuat` từ `DS923+` (Shared Folder Sync) và phục vụ SMB cho máy xưởng. **Deployer chỉ kiểm tra `DS918+` (SMB, ACL, health), không cài hay sửa gì trên đó.** Việc dựng `DS918+` (tạo chia sẻ `SanXuat`, bật Shared Folder Sync, gia nhập domain, Tailscale) là tiền điều kiện làm tay, giữ nguyên như hiện nay.

**Bối cảnh nghiệp vụ (tóm tắt từ `docs/domain.md`).** Thiết kế đặt tệp in vào `XuatFile` (SMB trên `DS923+`). Quản lý và điều phối viên duyệt tệp rồi kéo vào ngăn Dropzone của PrintWork. Khi một lệnh in được phát hành, server sao chép nhanh (`FICLONE`) tệp từ `XuatFile` sang `SanXuat/<YYYY-MM-DD>/`; `SanXuat` đồng bộ sang `DS918+` để máy in ở xưởng đọc. Máy xưởng nhận lệnh qua server; nếu mất kết nối, lệnh chưa gửi nằm trong hàng đợi trên chính máy xưởng.

**Chế độ và vùng mạng.**

*   **Bootstrap:** dựng PrintWork từ đầu sau khi NAS bị factory reset. **Upgrade:** nâng cấp bản đang chạy, giữ `DEPLOYMENT_ID`, chặn hạ phiên bản.
*   Server có ba **vùng mạng**, mỗi vùng một đường vào: `office_lan` (LAN văn phòng, `127.0.0.1:8080` sau DSM Reverse Proxy), `workshop_lan` (LAN xưởng, đi qua `DS918+` và Tailscale) và `external_internet` (Cloudflare Tunnel, `127.0.0.1:8081`). Văn bản dưới đây gọi chung là "vùng mạng".
*   Deployer chỉ chạy ở LAN văn phòng. Máy quản trị không cài Tailscale; muốn kiểm tra `DS918+` thì đi qua `DS923+` bằng SSH Jump (chuyển tiếp cổng).

**Phân vai trò.** Hiện server lấy vai trò từ OU đầu tiên trong DN của tài khoản AD. Sau thay đổi, chủ dự án ánh xạ từng AD Group và/hoặc từng User vào 3 vai trò theo `objectSid`; một tài khoản chỉ được khớp tối đa một vai trò. Đây là thay đổi ở server (`printwork-server`); Deployer chỉ là nơi duy nhất ghi bảng ánh xạ.

| Tên hiển thị | Mã trong `role-mapping.json` | OU cũ (đang dùng) |
| --- | --- | --- |
| Quản lý sản xuất | `manager` | `Administration Dept.` |
| Điều phối viên | `coordinator` | `Office Dept.` |
| Nhân viên in | `operator` | `Production Dept.` |

Nhân viên thiết kế không có vai trò đăng nhập PrintWork; họ chỉ là chủ thể SMB trên `XuatFile`.

Ngoài triển khai, Deployer còn **sao lưu database kèm nhãn phiên bản**, **xóa 3 mức** và **khôi phục tối thiểu** từ bản sao lưu.

## The Problem (Vấn đề)

Cách triển khai hiện tại là danh sách thủ công trong `.github/release-checklist.md`: nạp image Docker trên DSM, sửa `.env`, chạy `docker compose`, chỉnh DSM Reverse Proxy, chép gói client Portable vào thư mục cập nhật, rồi tự kiểm từng bước. Tám điểm sau làm cách này dễ sai hoặc chưa an toàn:

1.  **Cài lại sau factory reset không có đường đi tự động.** Người triển khai phải nhớ đủ tham số (đường dẫn thư mục, UID/GID, Base DN, listener, token Cloudflare) và làm đúng thứ tự.
2.  **Phân vai trò theo OU dễ lỗi.** Đổi tên hoặc chuyển OU trong AD làm đổi vai trò mà không ai được hỏi. Vai trò gắn cứng tên OU và không cho gán riêng một người hay một nhóm. Nhóm lồng nhau trên Samba 4 có thể bị sót nếu không đọc `tokenGroups`.
3.  **Quyền thư mục chỉ kiểm bằng mắt.** Synology tính quyền hiệu lực từ giao của quyền chia sẻ SMB và SynoACL (kế thừa, `DENY` thắng, nhóm lồng nhau). Sai một lớp thì lệnh in hoặc đồng bộ `SanXuat` lỗi muộn, lúc đã có lệnh đang sản xuất.
4.  **`FICLONE` lỗi khi `XuatFile` và `SanXuat` khác hệ thống tệp Btrfs** (`EXDEV`). Ngoài ra `deploy/docker-compose.yml` ghi cứng `/volume1` và `extra_hosts: "NAS.adver-tt.local:127.0.0.1"`.
5.  **Gói server chưa có chữ ký số.** `release.yml` mới ký `RSA-SHA256` cho gói client Portable trong `release-manifest.json`. Hai tệp `printwork-server-*.tar.gz` và `printwork-thumbs-*.tar.gz` chỉ có `.sha256`, nên không xác minh được nguồn gốc trước khi nạp lên NAS.
6.  **Đặt `MIN_SUPPORTED_VERSION` quá sớm có thể khóa cả xưởng.** Nếu đặt bằng phiên bản mới trước khi chắc chắn máy trạm tải được gói client từ `/updates/`, mọi máy cũ nhận `HTTP 426` và không tự cập nhật được.
7.  **Lỗi nửa chừng trên hai NAS không có đường quay lui:** chưa có khóa triển khai, sao lưu SQLite trước khi nâng cấp, kiểm tra sau khi chạy và nút quay lui.
8.  **Không có đường sao lưu, khôi phục và xóa dữ liệu an toàn có kiểm chứng.** Hiện chỉ có script DSM sao lưu hằng ngày giữ 14 bản (`docs/domain.md`), không gắn nhãn phiên bản, không kiểm chứng và không có thao tác gỡ hay khôi phục.

Giải pháp đề xuất: một ứng dụng giao diện có hai tab (ba tab: `Cơ bản` là wizard 4 màn hình W1 đến W4, `Nâng cao` và `Dữ liệu`), tự dò NAS và AD, kiểm tra trước khi làm, triển khai theo 10 giai đoạn P1 đến P10, và chỉ nâng ngưỡng phiên bản sau khi tải thử gói client thành công. Công việc gồm Lát 0 (khảo sát trên máy thật, không có mã sản phẩm) và 5 lát cắt theo tầng kỹ thuật trong một đặc tả: Lát 1 server và release, Lát 2 `PrintWork.Deployer.Core`, Lát 3 SSH và adapter Synology, Lát 4 giao diện WPF và đóng gói Deployer, Lát 5 là cổng QA để bật các tính năng rủi ro cao (`Tự áp chuẩn quyền`, khôi phục, xóa Mức 3) bằng cờ; mã của các tính năng này đã có từ Lát 2 đến 4 và chỉ bị ẩn.

## Goals (Mục tiêu)

*   G1. Một ứng dụng Windows Portable `PrintWork.Deployer` chạy từ LAN văn phòng `DS923+`, đóng gói thành gói Deployer `PrintWork-Deployer-<ver>-x64.zip` trong GitHub Release.
*   G2. Hai chế độ `Bootstrap` và `Upgrade`, nhận theo **trạng thái database** chứ không theo `.env`: có `deployment_identity` trong SQLite thì dùng `DEPLOYMENT_ID` đó; không có database thì sinh mới. Chặn hạ phiên bản server (xem bảng trạng thái ở mục 5).
*   G3. Tự dò NAS, domain, AD Group và User (qua phiên SSH tạm trên `DS923+`), vẫn cho nhập tay IP, cổng SSH, domain và đường dẫn thư mục.
*   G4. Ánh xạ từng AD Group và/hoặc từng User vào 3 vai trò theo `objectSid`, lưu trong `role-mapping.json`. **Cấm xung đột vai trò**: một tài khoản chỉ được khớp tối đa một vai trò (nhiều mục cùng trỏ về một vai trò vẫn hợp lệ). Chặn ở giao diện và fail-closed ở server: khớp 0 vai trò trả `403 ad_role_unmapped`; khớp từ 2 vai trò khác nhau trở lên trả `403 ad_role_conflict`. Bảng ánh xạ bắt buộc có ít nhất một `manager`.
*   G5. Khi nâng cấp lần đầu từ server dùng OU cũ, Deployer đọc từng người dùng trong 3 OU hiện có để điền sẵn bảng ánh xạ mới; chủ dự án bắt buộc xác nhận trước khi nâng cấp.
*   G6. Khi mã băm `role-mapping.json` đổi, mọi phiên đang hoạt động bị thu hồi (cơ chế và ngoại lệ khi Quản lý lưu trong PrintWork ở mục 2.3). Nếu mã băm không đổi thì giữ phiên.
*   G7. Cho chọn thủ công thư mục `XuatFile`, `SanXuat` và thư mục dữ liệu. Trước khi chạy bản mới (P4) phải kiểm bằng phép thử thật trong container tạm (mục 4.3): nhân bản `FICLONE` từ `XuatFile` sang `SanXuat`, đọc `XuatFile`, ghi `SanXuat` và thư mục dữ liệu bằng tài khoản chạy server (`PRINTWORK_UID`); chỉ khi phép thử thật thất bại mới chặn triển khai. Quyền của các chủ thể SMB khác (nhân viên thiết kế, quản lý, điều phối viên, nhân viên in) không thử thật được vì Deployer không có mật khẩu của họ, nên được tính từ giao của SMB Share và SynoACL trên cả hai NAS và hiển thị dưới dạng cảnh báo, bỏ qua được có xác nhận và ghi nhật ký. Nút `Tự áp chuẩn quyền` **chỉ áp trên `DS923+`, chỉ đổi SynoACL, không đổi quyền chia sẻ SMB**, kèm bảng xem trước và hoàn tác (xem D2).
*   G8. Ký `RSA-SHA256` toàn bộ gói release (server, thumbs, client Portable, win7-prereq, Deployer) trong `deploy-manifest.json`, ở một bước ký cô lập. Deployer xác minh chữ ký và `SHA-256` trước khi nạp. Nguồn gói: GitHub Release hoặc thư mục cục bộ.
*   G9. Tham số hóa `deploy/docker-compose.yml` và `.env.example` (đường dẫn mount cho `printwork-thumbs`; server dùng một gốc volume, `AD_DC_HOST`, `AD_DC_IP`, `NAS_VOLUME_ROOT`, `PRINTWORK_HOME`), bỏ ghi cứng `/volume1`.
*   G10. Chỉ nâng `min_supported_version` sau khi gói client Portable đã được đẩy lên `/updates/`, manifest mới đã ghi (giữ ngưỡng cũ) và tải thử thành công (khớp `SHA-256` và `RSA-SHA256`). Ở Upgrade có ô tick giữ ngưỡng cũ (Bootstrap không có ô này).
*   G11. Kiểm tra thật cả hai NAS: health ở các vùng mạng, peer Tailscale, SMB và ACL của `SanXuat`. Khi thiếu cấu hình DSM Reverse Proxy, hiển thị thông số để nhập tay, không tự sửa nginx nội bộ của DSM.
*   G12. An toàn khi lỗi: khóa triển khai (lockfile) có hạn dùng, sao lưu SQLite (`sqlite3 .backup`) và cấu hình trước khi nâng cấp, tự chạy lại bản cũ khi lỗi trước P6, không tự quay lui khi kiểm tra sau khi chạy (health và canary đăng nhập) lỗi mà chờ chủ dự án đóng lượt, và nút quay lui thủ công cho lỗi phát hiện muộn hơn.
*   G13. Bảo mật kết nối: SSH bằng `SSH.NET`, ghim host key lần đầu (TOFU), SSH Jump `DS923+` tới `DS918+`, mật khẩu quản trị chỉ truyền qua stdin hoặc kênh riêng (không qua argv), giảm thời gian tồn tại trong RAM, không ghi vào tệp do Deployer tạo và không ghi log.
*   G14. Xuất `trusted-endpoints.json` mẫu cho máy trạm.
*   G15. Sao lưu database có nhãn phiên bản: mỗi bản ghi `app_version`, `schema_version` (`PRAGMA user_version`), `deployment_id`, `SHA-256` và kết quả `integrity_check`; có trên tab `Dữ liệu`, tự chạy trước Upgrade và trước xóa Mức 2 và 3. *(Theo yêu cầu của chủ dự án.)*
*   G16. Xóa 3 mức: **Mức 1** xóa bản sao lưu; **Mức 2** gỡ PrintWork khỏi NAS và giữ dữ liệu; **Mức 3** xóa luôn database đang chạy. Mức 3 chỉ mở khi có bản sao lưu vừa tạo và đã kiểm chứng trong cùng phiên, kèm xác nhận hai lớp. *(Theo yêu cầu của chủ dự án.)*
*   G17. Khôi phục (restore) database tối thiểu từ một bản sao lưu đã kiểm chứng (mục 5b). *(Do bản nháp đề xuất; chủ dự án duyệt giữ ngày 2026-11-28.)*

## Non-Goals (Ngoài phạm vi)

*   Không tự cài 3 gói nền DSM: `Container Manager`, `Synology Directory Server`, `Tailscale`. Công cụ yêu cầu chúng đã có và kiểm tra sự có mặt.
*   Không tự tạo AD Forest mới từ trắng và không tự đăng nhập OAuth của Tailscale.
*   Không cài hay sửa gì trên `DS918+`: không tự áp ACL, không đổi quyền chia sẻ, không cấu hình Shared Folder Sync; chỉ kiểm tra chỉ đọc kèm chỉ dẫn nhập tay.
*   Không đổi quyền chia sẻ SMB (`synoshare`), kể cả trên `DS923+`.
*   Không lưu mật khẩu SSH hoặc mật khẩu quản trị AD xuống tệp do Deployer tạo, và không lưu chúng trong `printwork-server`. Server tiếp tục chỉ dùng thông tin xác thực của chính người đăng nhập lúc đăng nhập.
*   Không có web UI chạy trên `DS923+` (tăng bề mặt tấn công quản trị Docker, không dùng được khi NAS vừa factory reset hoặc container lỗi).
*   Không chạy từ ngoài LAN văn phòng và không yêu cầu máy trạm văn phòng hay xưởng cài Tailscale.
*   Không sửa file cấu hình nginx nội bộ của DSM.
*   Không tải bản sao lưu về máy quản trị (xem Future Improvements).
*   Không đổi quy tắc nghiệp vụ trong `docs/domain.md` ngoài phần phân vai trò (OU thành `objectSid`) và phần sao lưu, khôi phục, xóa.

## Open Questions (Câu hỏi còn mở)

Các quyết định D1 đến D3 và các lựa chọn Q-A đến Q-E của vòng rà soát đã đóng (mục 7). Còn lại là điều chưa biết cần xác minh trên máy thật; mỗi mục có phương án dự phòng ghi ở mục Risks & Mitigations:

*   **O1:** đường dẫn tuyệt đối và quyền chạy của `samba-tool`, `ldbsearch`, `synoacltool`, `sqlite3`, `docker` (có cần `sudo`), `curl` với tài khoản SSH; `AllowTcpForwarding` của DSM sshd có bật không (xác minh ở Lát 0). **Kết quả Lát 0 (đã đóng, chi tiết ở `lat0.md`):** `docker`, `samba-tool`, `ldbsearch`, `synoacltool`, `synoshare` cần `sudo` có mật khẩu (nên `Elevate` bắt buộc) và nằm ngoài `PATH` của SSH (dùng đường dẫn tuyệt đối: `/usr/local/bin`, `/usr/syno/bin`, `/usr/syno/sbin`); `curl`, `sqlite3` chạy không cần `sudo`; `AllowTcpForwarding` là `no` với tài khoản không phải `root` hoặc `admin` trên cả hai NAS, nên đường chính là `SshCurlServerProbe` và `JumpTunnel` không dùng được; `DS918+` không có `docker`; `sam.ldb` ở `/var/packages/DirectoryServerForWindowsDomain/var/private/sam.ldb`; container server chạy `1026:100` và mount `/volume1`; phép thử `FICLONE` từ `XuatFile/.pw-probe` sang `SanXuat/.pw-probe` đạt và thư mục ẩn không được đồng bộ sang `DS918+`.
*   **O2:** Samba 4 của Synology Directory Server có trả `tokenGroups` (gồm nhóm lồng nhau) cho truy vấn phạm vi `base` của chính người dùng không. **Phải đóng ở Lát 0, trước khi viết mã Lát 1**, trên DC thật (tiêu chí đạt và phương án khi không đạt ở Lát 0). **Kết quả Lát 0 (2026-11-29):** về dữ liệu AD đạt (`ldbsearch` trả 9 `tokenGroups` so với 5 `memberOf` trực tiếp, đã gồm nhóm lồng nhau); đường GSSAPI thật của server chưa đo được vì `ldapsearch` trên NAS thiếu plugin SASL GSSAPI, nên phần này còn mở đến E2E-1.
*   **O5:** SID miền có giữ nguyên qua khôi phục AD của Synology Directory Server hay không (xác minh cùng O2 trên máy thật). Nếu đổi, `role-mapping.json` giữ lại vô hiệu hàng loạt; P1 liệt kê SID mồ côi và chỉ chặn khi không còn `manager` nào phân giải được.
*   **O4:** Shared Folder Sync có sao chép hoặc ghi đè ACL của `SanXuat` sang `DS918+` không (quyết định có mở rộng `Tự áp chuẩn quyền` sang `DS918+` hay không). **Kết quả Lát 0 (2026-11-29, đã đóng):** có cho thư mục con: một mục ACL thêm vào thư mục con của `SanXuat` trên `DS923+` xuất hiện trên `DS918+` sau dưới 45 giây; ACL gốc chia sẻ `SanXuat` trên `DS918+` khác `DS923+` và không được đồng bộ. Vì vậy `Tự áp chuẩn quyền` chỉ áp trên `DS923+` là đúng, và Deployer chỉ báo (không sửa) chênh lệch ACL gốc trên `DS918+`.
*   **O6 (việc làm sau, #207):** bản mới được khởi động lại khi tệp ánh xạ đang hỏng, rồi tệp được sửa mà không khởi động lại lần nữa, thì Deployer đề nghị quay về bản cũ thay vì khởi động lại; hiện chỉ lời hướng dẫn sửa tệp nhắc việc khởi động lại.

## Critical User Journeys (CUJs)

### CUJ 1: Cài mới sau khi NAS bị factory reset (Bootstrap)

*   **Given**: `DS923+` đã cài lại DSM và có sẵn `Container Manager`, `Synology Directory Server`, `Tailscale`; SSH đã bật trên `DS923+`; tài khoản quản trị có quyền chạy `docker`; domain AD đã có user và group; `DS918+` đã được dựng tay như hiện nay (chia sẻ `SanXuat`, Shared Folder Sync, Tailscale thấy nhau); chủ dự án đã có token Cloudflare Tunnel; máy quản trị ở LAN văn phòng và đã tải gói Deployer.
*   **When**: chủ dự án chạy `PrintWork.Deployer.exe`, nhập tài khoản quản trị của từng NAS (có thể khác nhau) và mật khẩu của tài khoản AD dùng cho canary, chọn nguồn gói (GitHub Release hoặc thư mục), ánh xạ Group/User vào 3 vai trò, rồi bấm Triển khai.
*   **Then**: công cụ thấy chưa có database nên vào chế độ Bootstrap và sinh `DEPLOYMENT_ID`; xác minh chữ ký gói; kiểm tra quyền thư mục và `FICLONE`; cài và chạy server; kiểm tra sau khi chạy (health ở các vùng mạng, canary đăng nhập) đạt; xuất `trusted-endpoints.json` mẫu; kiểm `DS918+` ở mức chỉ đọc; không có mật khẩu quản trị nào ghi vào tệp do Deployer tạo.

### CUJ 2a: Nâng cấp thành công (Upgrade)

*   **Given**: PrintWork đang chạy phiên bản cũ có dữ liệu thật.
*   **When**: chủ dự án chọn phiên bản mới và triển khai.
*   **Then**: Deployer sao lưu SQLite (`pre-upgrade`), chạy phiên bản mới, kiểm tra sau khi chạy đạt, ghi manifest mới giữ ngưỡng cũ, tải thử gói client Portable thành công rồi mới nâng `min_supported_version`. Nếu đây là lần nâng cấp đầu sau khi có cột `role_mapping_hash`, mọi phiên đang đăng nhập bị thu hồi một lần và người dùng đăng nhập lại.

### CUJ 2b: Nâng cấp thất bại sau khi chạy bản mới

*   **Given**: như CUJ 2a.
*   **When**: kiểm tra sau khi chạy (giai đoạn P7) thất bại.
*   **Then**: Deployer không tự quay lui và không dừng server; lượt để mở, cảnh báo hiện mỗi lần mở Deployer cho tới khi chủ dự án đóng lượt (mục 5). `release-manifest.json` và `min_supported_version` chưa bị đổi nên máy xưởng không bị `HTTP 426`. Lỗi ở các giai đoạn P8 đến P10 xử lý theo bảng ở mục 5.

### CUJ 3: Ánh xạ vai trò AD theo Group/User và chặn xung đột

*   **Given**: AD có nhóm lồng nhau; một nhân viên nằm trong hai nhóm được ánh xạ vào hai vai trò khác nhau.
*   **When**: chủ dự án lập bảng ánh xạ ở màn hình W3.
*   **Then**: giao diện chỉ rõ nhân viên đó và hai nhóm gây xung đột, không cho Triển khai. Nếu tệp vẫn bị sửa tay để bỏ qua, server trả `403 ad_role_conflict` khi người đó đăng nhập, và `403 ad_role_unmapped` với người không khớp mục nào. Khi mã băm của bảng đổi, mọi phiên đang đăng nhập bị thu hồi.

### CUJ 4: Sửa quyền thư mục sai và hoàn tác

*   **Given**: nhóm thiết kế (chủ thể SMB) chưa có quyền ghi trên `XuatFile` của `DS923+`; chủ dự án đã xác nhận dòng tương ứng của ma trận quyền ở W3.
*   **When**: kiểm tra báo thiếu (kết quả "tính toán", chưa phải thử thật); chủ dự án bấm `Tự áp chuẩn quyền`, xem bảng thay đổi, xác nhận.
*   **Then**: công cụ chụp ACL cũ, áp ACL ở thư mục gốc chia sẻ, đọc lại `synoacltool -get` để xác nhận ACL mới và chạy lại phép thử thật cho tài khoản chạy server (`PRINTWORK_UID`); liệt kê thư mục con còn sai ACL; nút `Hoàn tác` đưa ACL về đúng như bản chụp nếu ACL hiện tại vẫn là ACL vừa áp. Quyền của nhóm thiết kế vẫn là kết quả tính toán nên kèm lời nhắc nhờ một nhân viên thiết kế thử ghi một tệp. Trên `DS918+` công cụ chỉ báo kết quả và hướng dẫn thao tác tay.

### CUJ 5a: Xóa database để cài lại

*   **Given**: chủ dự án muốn đưa hệ thống về trống để cài lại; có phiên đang đăng nhập và lệnh chưa hoàn thành.
*   **When**: chọn xóa Mức 3.
*   **Then**: công cụ dừng container, tạo bản sao lưu `pre-delete`, kiểm chứng, hiện số phiên, số lệnh chưa hoàn thành và cảnh báo (máy xưởng có thể còn lệnh chưa gửi trong hàng đợi trên máy và sẽ bị từ chối vì `DEPLOYMENT_ID` đổi; bản sao lưu nằm cùng NAS). Chỉ khi chủ dự án gõ đúng tên NAS, cụm xác nhận Mức 3 và tick xác nhận mới xóa. Bootstrap sau đó sinh `DEPLOYMENT_ID` mới và Deployer xuất lại `trusted-endpoints.json` mẫu.

### CUJ 5b: Khôi phục database từ bản sao lưu

*   **Given**: có một bản sao lưu đã kiểm chứng (ví dụ `pre-delete` từ CUJ 5a).
*   **When**: chủ dự án chọn khôi phục trên tab `Dữ liệu` và xác nhận hai lớp.
*   **Then**: Deployer tạo bản `pre-restore`, dừng container, thay SQLite (xóa `-wal`, `-shm`), ghi lại `DEPLOYMENT_ID` trong bản sao lưu vào `.env`, thu hồi toàn bộ phiên, chạy lại và kiểm tra sau khi chạy. Máy trạm đã ghim `DEPLOYMENT_ID` cũ dùng được tiếp, người dùng đăng nhập lại.

--------------------------------------------------------------------------------

## Technical Plan (Kế hoạch kỹ thuật)

### 0. Hiện trạng đọc từ code (chưa chạy thử)

*   **Vai trò lấy từ DN, không có SID.** `server/src/auth.rs` (`authenticate_blocking`) bind LDAP GSSAPI bằng TGT của người đăng nhập, chỉ xin `displayName`, `cn`, `sAMAccountName`, rồi gọi `role_for_dn` (`server/src/domain.rs`) so tên OU `Administration Dept.`, `Office Dept.`, `Production Dept.`. Không khớp hoặc không tìm thấy mục thì trả `ad_ou_forbidden`, và `routes/system.rs` tính mã này vào bộ giới hạn đăng nhập.
*   **TGT chỉ dùng lúc đăng nhập.** `auth.rs` giải phóng bộ nhớ đệm thông tin xác thực (`MemoryCcacheGuard`) ngay khi `authenticate_blocking` kết thúc; server không giữ mật khẩu hay TGT để hỏi lại AD sau đó.
*   **Vai trò được ghi vào phiên lúc đăng nhập.** Bảng `sessions` có cột `role_code` (`db/sessions.rs`); middleware `AuthSession` (`routes/mod.rs`) lấy vai trò từ bản ghi phiên, không hỏi lại AD. Thời hạn phiên theo vai trò (`session_ttl_ms` trong `domain.rs`): quản lý và điều phối viên 8 giờ, nhân viên in 12 giờ. Hệ quả: đổi AD hoặc đổi bảng phân quyền mà không thu hồi phiên thì người đang đăng nhập giữ vai trò cũ tới hết hạn. `docs/domain.md` dòng 15 ("kiểm lại ở mỗi command") không khớp code và sẽ được sửa (O3).
*   **`map_session_row` hạ vai trò lạ về `Operator`** (`db/sessions.rs`), không fail-closed.
*   **`revoke_all_sessions(...)`** (`db/sessions.rs`) trả danh sách phiên mới bị thu hồi và ghi audit nhưng cần `actor_session_id` và `zone`; việc phát sự kiện `SessionRevoked` nằm ở lớp route (`routes/catalogs.rs`, `publish_session_revoked`), nên SSE/WebSocket đang mở không tự đóng.
*   **`DEPLOYMENT_ID` có hai nơi:** biến môi trường và bảng `deployment_identity` trong SQLite (migration `0004`); `db/mod.rs` từ chối khởi động nếu hai giá trị khác nhau. Nguồn sự thật là SQLite.
*   **Manifest cập nhật nằm trong `UPDATES_DIR`.** `read_release_manifest` (`config.rs`) đọc `release-manifest.json`; `min_supported_version` lấy từ manifest, chỉ rơi về biến `MIN_SUPPORTED_VERSION` khi manifest không đọc được (`routes/mod.rs`) và bị từ chối nếu lớn hơn `latest_version`. `download_update` (`routes/system.rs`) chỉ phục vụ tên tệp có trong manifest đang hoạt động. Chữ ký hiện ký chuỗi `<phiên bản>:<sha256 của zip>` (`release.yml`); `min_supported_version` không nằm trong phần được ký.
*   **Compose.** `deploy/docker-compose.yml` mount nguyên `/volume1` vào `/mnt/volume1` cùng các thư mục con `/volume1/Setup/PrintWork/...`; service `printwork-thumbs` ghi cứng `/volume1/XuatFile`, `/volume1/SanXuat`; `extra_hosts` ghi cứng `NAS.adver-tt.local:127.0.0.1`. `files.rs` trả lỗi khi `FICLONE` thất bại, không có đường dự phòng.
*   **Sao lưu sẵn có.** Script DSM chạy `sqlite3 .backup` hằng ngày vào `Setup/PrintWork/backup`, giữ 14 bản, Hyper Backup chép thư mục này lên Google Drive (`docs/domain.md`); `backup/archive/` chứa gói Đóng sổ.
*   **`GET /api/health`** hiện chỉ nhận `State` (`routes/system.rs`), chưa biết vùng mạng của yêu cầu.
*   **CI/CD.** `release.yml` có 3 job: `validate-and-server` (tạo tarball server và thumbs), `build-windows-installer` (dựng client, ký manifest client) và `publish-release`.
*   **Chưa có gì cho Deployer:** chưa có dự án `PrintWork.Deployer`, `deploy-manifest.json`, `role-mapping.json`.

### 1. Sơ đồ tổng thể

```text
Máy quản trị (LAN văn phòng, Windows, không Tailscale)
  PrintWork.Deployer.exe  (WPF; tab Cơ bản W1-W4, Nâng cao, Dữ liệu)
    |-- PrintWork.Deployer.Core: LanGuard, ManifestVerifier, VersionPolicy,
    |      RoleMappingValidator, PermissionEvaluator, ConfigGenerator,
    |      BackupCatalog, DeletePlanner, RestorePlanner, DeployPlanner/Rollback
    |-- PrintWork.Deployer.Remote: SSH.NET + adapter Synology
    |      (TOFU host key; bí mật không qua argv)
    |
    |  SSH/SFTP  --------------------------->  DS923+ (văn phòng): GHI
    |                                            samba-tool / ldbsearch    (dò AD)
    |                                            synoacltool               (ACL)
    |                                            sqlite3 .backup            (sao lưu)
    |                                            docker load / compose      (triển khai)
    |                                            data/role-mapping.json     (mới)
    |                                            updates/release-manifest.json
    |
    |  SSH Jump qua DS923+  ----------------->  DS918+ (xưởng): CHỈ KIỂM TRA
    |                                            SMB/ACL SanXuat, peer, health
    v
GitHub Release (hoặc thư mục cục bộ)
  server + thumbs + gói client Portable + win7-prereq + gói Deployer
  + deploy-manifest.json (ký RSA-SHA256) -> Deployer xác minh trước khi nạp
```

### 2. Lát 1: server và release

#### 2.1 Phân vai trò theo `objectSid`

*   Sau khi bind, server đọc thêm `objectSid` của người đăng nhập và `tokenGroups` (truy vấn thuộc tính của chính họ). `tokenGroups` gồm nhóm lồng nhau và nhóm chính **theo giả định cần xác minh ở O2**. Tập SID hiệu lực = `{objectSid} ∪ tokenGroups`. Nếu `tokenGroups` rỗng hoặc thiếu thì **từ chối đăng nhập** (tập thật luôn có ít nhất nhóm chính), không dùng riêng `objectSid`.
*   Server nạp `role-mapping.json` và đối chiếu: mỗi mục là một SID (nhóm hoặc người dùng) gắn với đúng một vai trò. Tập vai trò khác nhau mà tập SID hiệu lực khớp quyết định kết quả:
    *   0 vai trò: `403 ad_role_unmapped`.
    *   1 vai trò: cấp vai trò đó.
    *   2 vai trò khác nhau trở lên: `403 ad_role_conflict` (không chọn vai trò cao nhất).
    *   Nhiều mục cùng trỏ về một vai trò vẫn hợp lệ.
*   Lỗi đọc hoặc phân tích `role-mapping.json`, hoặc LDAP lỗi: từ chối đăng nhập (fail-closed). "Không tìm thấy mục AD" của người dùng trả `ad_role_unmapped`. Bộ giới hạn đăng nhập chỉ tính lỗi sai thông tin xác thực; hai mã vai trò không tính.
*   `RoleMappingValidator` của Deployer lấy `tokenGroups` thật của từng người dùng (LDAP với quyền quản trị) và dùng chung thuật toán `resolve_role` với server (thư viện hoặc bộ test vector dùng chung), để giao diện và server không cho kết quả khác nhau. Cảnh báo khi gán nhóm rộng (Domain Users, Authenticated Users).
*   Vai trò lạ trong bản ghi phiên bị coi là phiên không tồn tại (401, ghi `tracing::warn!`), không hạ về `Operator` (cơ chế ở DC-2).
*   Thêm 2 mã lỗi vào `server/src/error.rs`; client ánh xạ sang chuỗi tiếng Việt qua `LocalizationKeys.cs` và `Strings.resx`. Cập nhật `docs/domain.md` (mục xác thực, mục lỗi, dòng 15).

#### 2.2 Tệp `role-mapping.json`

*   Nằm trong thư mục dữ liệu của server (`${DATA_DIR}/role-mapping.json`, cạnh SQLite) (script DSM chỉ sao lưu SQLite, nên Deployer chép riêng bản của tệp này vào `deploy-state/`, mục 5); không đặt trong `/secrets` (mount chỉ đọc, dành cho bí mật). Deployer đặt chủ sở hữu và quyền cho `PRINTWORK_UID` (`0640`) ở giai đoạn P5.
*   Nội dung: `schema_version`, `updated_utc`, `entries[]` gồm `sid`, `kind` (`group` hoặc `user`), `role` (`manager`, `coordinator`, `operator`) và `display_name_snapshot` (chỉ để người đọc, server không dùng để quyết định). Mỗi `sid` xuất hiện một lần; phải có ít nhất một `manager`.
*   Deployer ghi bằng tệp tạm rồi đổi tên (rename nguyên tử).
*   Mã băm = SHA-256 của dạng chuẩn hóa: UTF-8 không BOM, JSON gọn, các khóa theo thứ tự cố định `schema_version`, `entries`, mỗi mục theo thứ tự `sid`, `kind`, `role`, sắp xếp theo `sid`; bỏ `updated_utc` và `display_name_snapshot`, nên đổi tên hiển thị không làm thu hồi phiên.
*   Quy ước byte đã chốt (server Rust và Deployer C# phải cho cùng kết quả): chuỗi JSON gọn dạng `{"schema_version":1,"entries":[{"sid":"...","kind":"...","role":"..."},...]}`, không khoảng trắng, không xuống dòng cuối, mã băm viết thường dạng hex; `sid` sắp xếp theo thứ tự byte (so sánh chuỗi thứ tự, không theo số), nên `...-1105` đứng trước `...-99`. Các vector kiểm chứng dùng chung nằm ở `server/tests/fixtures/role_mapping_vectors.json` (mỗi vector có bảng, danh sách SID, kết quả mong đợi và mã băm); test Rust đọc tệp này ở Lát 1a và test C# của Deployer phải đọc cùng tệp ở Lát 2.

#### 2.3 Thu hồi phiên khi bảng ánh xạ đổi (Q-A)

*   Migration `0006` chỉ **thêm** cột `role_mapping_hash TEXT` (NULL được) vào bảng `sessions`; không có bảng mới và không đổi ràng buộc nào. Cột này tương thích quay lui image (image cũ bỏ qua cột).
*   Server nạp `role-mapping.json` **một lần lúc khởi động** thành bản bất biến; không có tác vụ nền. Deployer luôn khởi động lại `printwork-server` khi bảng đổi (kể cả khi chỉ đổi bảng). Sửa tay tệp trên NAS không có hiệu lực cho tới khi khởi động lại container. Tệp mất hoặc hỏng lúc khởi động: không có bản nạp, mọi đăng nhập bị từ chối (D1).
*   Khi đăng nhập thành công, server ghi mã băm của bản đang nạp vào phiên mới; `resolve_role` và mã băm ghi vào phiên phải lấy từ cùng một bản nạp trong một lần đọc.
*   `AuthSession` so mã băm trong phiên với mã băm đang nạp ở mỗi request. Khác nhau, hoặc phiên có giá trị NULL, hoặc chưa nạp được tệp: trả `SessionRevoked` (401) và đánh dấu thu hồi. Sau khi container khởi động lại với bảng mới, mọi phiên cũ bị thu hồi ở request kế tiếp; kết nối SSE/WebSocket đang mở đóng do container khởi động lại.
*   Sau khôi phục database, Deployer thu hồi mọi phiên bằng `sqlite3 UPDATE` khi container còn dừng (tác nhân `system:restore`, ghi một dòng audit); không cần phát `SessionRevoked` vì mọi kết nối đã đóng khi container dừng. Bảng `admin_audit_log.network_zone` là `NOT NULL CHECK`, nên dòng audit của tác nhân hệ thống ghi `network_zone = office_lan` theo quy ước (không phản ánh nguồn thật) và `actor_username` bắt đầu bằng `system:`; `docs/domain.md` ghi chú quy ước này để quản lý không hiểu nhầm.
*   Ngoại lệ (chủ dự án duyệt ngày 2026-12-26): Quản lý lưu bảng qua `PUT /api/admin/role-mapping`, không khởi động lại container, thì server chỉ thu hồi phiên bị đổi vai trò hoặc không tính lại được vai trò; phiên khác nhận mã băm mới trong cùng giao dịch, và `AuthSession` đọc lại cả hai mã băm dưới khóa lưu trước khi kết luận là lệch. Quy tắc đầy đủ ở [Phân vai trò theo SID](../domain.md#phân-vai-trò-theo-sid). Deployer và sửa tay tệp không đổi: vẫn thu hồi mọi phiên.
*   Hệ quả lần nâng cấp đầu: mọi phiên cũ (cột NULL) bị thu hồi một lần; người dùng đăng nhập lại. Chủ dự án được báo trước ở giai đoạn P1 và trong CUJ 2a.
*   Máy xưởng giữ hàng đợi lệnh chưa gửi trên chính máy; sau khi phiên bị thu hồi, máy đăng nhập lại và gửi tiếp. Cần một test xác nhận hàng đợi không mất (xem Verification Plan).

#### 2.4 Tham số hóa `deploy/docker-compose.yml` và `.env.example`

*   Thay `/volume1` và `/volume1/Setup/PrintWork/...` bằng `${NAS_VOLUME_ROOT:-/volume1}` và `${PRINTWORK_HOME:-/volume1/Setup/PrintWork}`. Thêm biến thư mục `XUATFILE_HOST_DIR` và `SANXUAT_HOST_DIR` (đường dẫn host) cho `printwork-thumbs` (server không có mount riêng hai thư mục này, mục 13). Biến đường dẫn host đặt tên `*_HOST_DIR` để không trùng `DROPZONE_DIR` và `SANXUAT_DIR` đang dùng làm đường dẫn **trong container** (`/mnt/volume1/...`, nạp qua `env_file`); đường dẫn container = `/mnt/volume1/` + phần tương đối của đường dẫn host so với `NAS_VOLUME_ROOT`, do Deployer sinh. Thay `extra_hosts` ghi cứng bằng `${AD_DC_HOST:-NAS.adver-tt.local}:${AD_DC_IP:-127.0.0.1}`. Mặc định giữ hành vi hiện tại.
*   Suy luận từ compose hiện tại: server mount **một** gốc volume duy nhất và `XuatFile`, `SanXuat` nằm dưới gốc đó. Deployer bắt buộc hai thư mục nằm dưới cùng `NAS_VOLUME_ROOT` và cùng hệ thống tệp Btrfs; điều này được xác nhận bằng phép thử `FICLONE` (mục 4.3), không chỉ so sánh ID. `PRINTWORK_HOME` cũng bắt buộc nằm dưới `NAS_VOLUME_ROOT`, để phép thử và server dùng cùng một mount.

#### 2.5 Ký toàn bộ gói trong `release.yml`

*   Thêm job ký cô lập `sign-deploy-manifest`, chạy sau `validate-and-server` và `build-windows-installer` (cần `needs` cả hai) để có đủ tarball server và thumbs, gói client Portable, `win7-prereq` và gói Deployer. Mỗi lần ký là một bước riêng: khóa `PRINTWORK_SIGNING_PRIVATE_KEY` chỉ nạp ở bước ký, không lọt vào bước build, test hay đóng gói (đúng `AGENTS.md` mục 6). Sau thay đổi có hai bước ký dùng cùng khóa: bước ký client hiện có trong `build-windows-installer` (không đổi) và job mới này. `publish-release` thêm các tệp mới vào `expected_assets`.
*   `deploy-manifest.json` gồm `version`, `sequence`, `min_deployer_version`, và danh sách `{name, size, sha256}` cho từng gói, kể cả gói Deployer và `release-manifest.json` của client (đã ký ở bước ký client; Deployer chỉ viết lại `min_supported_version`, trường không nằm trong phần được ký). Mục gói server thêm `max_schema_version` để kiểm khi khôi phục. Nguồn giá trị: `sequence` = `github.run_number` của workflow release; `max_schema_version` = giá trị `PRAGMA user_version` lớn nhất do các tệp trong `server/migrations/` đặt, CI tự phân tích và có test đối chiếu với hằng `LATEST_SCHEMA_VERSION` mới ở `db/mod.rs` (mục 11). Gói Deployer nằm trong manifest để người dùng nguồn "thư mục cục bộ" và công cụ kiểm tra thủ công đối chiếu `SHA-256`; Deployer không tự xác minh chính nó.
*   Giữ nguyên `release-manifest.json` và cách ký hiện có để client cũ cập nhật bình thường. Định dạng chuỗi ký và quy tắc xoay khóa nằm ở D3.

#### 2.6 Hợp đồng `GET /api/health.role_mapping`

*   Thêm trường `role_mapping`. Mọi vùng mạng chỉ thấy `loaded` (true hoặc false). `entries` (số nguyên không âm: số mục trong bảng, không lộ SID) và `hash_prefix` (8 ký tự đầu của mã băm) chỉ có mặt khi yêu cầu đến từ `office_lan`; ở vùng khác hai khóa này vắng mặt (không trả `null`).
*   Handler `health` nhận thêm `NetworkZone` từ lớp middleware. Chỉ thêm trường nên không phá client cũ. Đây là thay đổi API công khai do tài liệu này đề xuất, chưa có trong tài liệu brainstorm.

### 3. Lát 2: `PrintWork.Deployer.Core` (thư viện thuần, không mạng)

*   **LanGuard:** kiểm tra khuyến cáo phía client rằng máy quản trị đang ở LAN văn phòng (kết nối được SSH tới `DS923+` bằng địa chỉ nội bộ; dải địa chỉ văn phòng cấu hình ở tab `Nâng cao`). Không phải biện pháp cưỡng chế; cưỡng chế thật là SSH tới `DS923+` chỉ nhận từ LAN văn phòng.
*   **ManifestVerifier:** kiểm `deploy-manifest.json` bằng khóa công khai ghim (dùng chung `TrustedUpdateKeys.cs`), kiểm `sequence` và `min_deployer_version`, rồi kiểm `SHA-256` từng gói trước khi dùng.
*   **VersionPolicy:** so sánh SemVer; nhận chế độ theo trạng thái database (bảng ở mục 5); chặn hạ phiên bản (cùng phiên bản được phép: chạy lại hoặc chỉ cập nhật bảng ánh xạ, mục 5); quyết định `min_supported_version` theo quy tắc ở mục 5.
*   **RoleMappingValidator:** mục 2.1. Dựng sẵn bảng từ từng người dùng trong 3 OU cũ (OU không có SID nên ghi từng người, `kind=user`), khuyến nghị tạo 3 nhóm AD tương ứng và đổi dần sang nhóm; nhân sự mới cần chạy Deployer hoặc được thêm vào nhóm đã ánh xạ. Ngữ nghĩa hiện tại của `role_for_dn` (OU đầu tiên trong DN) được ghi lại để đối chiếu khi chuyển đổi.
*   **PermissionEvaluator:** so quyền hiệu lực của từng chủ thể trên `XuatFile`, `SanXuat`, thư mục dữ liệu với **ma trận quyền chuẩn** (bảng dưới). Chỉ tài khoản chạy server (`PRINTWORK_UID`) có phép thử ghi và đọc thật (ở P4, mục 4.3); các chủ thể còn lại là kết quả tính toán (kế thừa, `DENY` thắng, nhóm lồng nhau) nên chỉ cho cảnh báo, bỏ qua được có xác nhận và ghi nhật ký. Mỗi ô của ma trận ghi rõ nguồn kết quả: "thử thật" hoặc "tính toán".
*   **ConfigGenerator:** sinh `.env`, `role-mapping.json`, `trusted-endpoints.json` mẫu. Bí mật sinh ra chỉ ghi lên NAS.
*   **BackupCatalog, DeletePlanner, RestorePlanner, DeployPlanner/Rollback:** mục 5 và 5b.

| Chủ thể | `XuatFile` | `SanXuat` | Thư mục dữ liệu và `backup` |
| --- | --- | --- | --- |
| Nhân viên thiết kế (chủ thể SMB, không phải vai trò PrintWork; nhóm AD chọn ở W3) | đọc và ghi | không ghi (*) | không có quyền (*) |
| Quản lý sản xuất, Điều phối viên (qua SMB) | đọc | đọc | không có quyền (*) |
| Nhân viên in (máy xưởng, qua SMB trên `DS918+`) | không có quyền (*) | đọc | không có quyền (*) |
| Tài khoản chạy `printwork-server` (`PRINTWORK_UID`) | đọc (`FICLONE` nguồn) | đọc và ghi | đọc và ghi |

Ma trận được lấy từ `docs/domain.md` (mục Tiếp nhận file thiết kế và Hạ tầng) và là điểm xuất phát. Ô đánh dấu (*) là suy luận, không có trong `docs/domain.md`, cần chủ dự án xác nhận. Nhóm AD của nhân viên thiết kế là đầu vào ở W3 (có thể để trống; khi trống thì dòng này bị bỏ qua khi chẩn đoán). Nút `Tự áp chuẩn quyền` chỉ bật sau khi chủ dự án xác nhận từng dòng ma trận (xác nhận lưu ở `deploy-state/permission-matrix-confirmed.json`, DC-6); chẩn đoán chỉ đọc vẫn chạy khi chưa xác nhận.

### 4. Lát 3: SSH/SFTP và adapter Synology (`PrintWork.Deployer.Remote`)

**4.1 Kết nối**

*   Dùng `SSH.NET` trên `.NET Framework 4.8`. Lần đầu kết nối, hiển thị dấu vân tay host key và yêu cầu xác nhận (TOFU, Trust On First Use); lưu vào `%LOCALAPPDATA%\PrintWork\Deployer\known_hosts.json`.
*   Khi dấu vân tay đổi (ví dụ sau factory reset, hoặc cài lại DSM) thì chặn và hiển thị dấu vân tay cũ và mới; chủ dự án đối chiếu với DSM và xác nhận tường minh để ghim lại.
*   Tới `DS918+`: SSH Jump bằng chuyển tiếp cổng từ phiên SSH của `DS923+` (phụ thuộc `AllowTcpForwarding` của DSM sshd, xem O1). Nếu bị tắt thì Deployer chỉ kiểm `DS918+` qua SMB và HTTP, không qua SSH, và báo rõ phạm vi kiểm tra bị giảm.
*   Mật khẩu quản trị (SSH, AD) không truyền qua tham số dòng lệnh (không `-U user%pass`, không `echo pw | sudo -S`); truyền qua stdin hoặc kênh riêng; truy vấn AD ưu tiên chạy cục bộ bằng quyền root trên `DS923+`. Giảm thời gian tồn tại trong RAM, không ghi vào tệp do Deployer tạo; chuỗi .NET bất biến nên không hứa xóa sạch bộ nhớ. Log không chứa giá trị biến môi trường hay bí mật.

**4.2 Adapter thao tác** (mỗi lệnh dựng bằng `CommandBuilder` thuần có test; không có bí mật trong chuỗi lệnh)

*   Dò AD trên `DS923+` (DC-4): `samba-tool` cho danh sách nhóm và người dùng, `ldbsearch` cho `objectSid` và `tokenGroups`.
*   Quyền: `synoacltool -get` / `-set` chỉ cho `DS923+`; đọc quyền chia sẻ (`synoshare --get`) chỉ để chẩn đoán, không bao giờ ghi.
*   Sao lưu: `sqlite3 .backup` bằng `docker exec printwork-server sqlite3 ...` khi container đang chạy (như `deploy/scripts/backup-sqlite.sh`, image có `sqlite3`); khi container đã dừng (`pre-delete`, `pre-restore`, khôi phục) thì `docker run --rm --entrypoint sqlite3` với đúng mount của compose. Không dựa vào `sqlite3` trên DSM.
*   Triển khai: `docker load`, `docker compose ... config --quiet`, `up -d` đúng như `release-checklist.md`.
*   Quyền thực thi `docker` trên DSM (có cần `sudo`) được xác minh ở O1.

**4.3 Kiểm tra (không đổi dữ liệu nghiệp vụ)**

*   **Ở P4 (sau `docker load`, trước khi chạy bản mới):** phép thử thật chạy trong **một container tạm từ image vừa nạp**, với `--user <UID>:<GID>`, `--network none` và đúng các `volumes:` của `printwork-server` đọc từ `docker compose config` (gốc volume mount vào `/mnt/volume1`). Các bước: (1) tệp nguồn `XuatFile/.pw-probe/src` (thư mục ẩn, mode `0755`, tệp `0644`) do tài khoản SSH quản trị tạo trước (có `sudo` nếu O1 yêu cầu); nếu tài khoản này không tạo được thì bước (2) dùng một tệp có sẵn trong `XuatFile` làm nguồn chỉ đọc và Deployer ghi chú "chưa thử được quyền tạo trong XuatFile" (cảnh báo, không chặn); (2) trong container: đọc tệp nguồn (thử quyền đọc `XuatFile`), tạo `SanXuat/.pw-probe/` và chạy `cp --reflink=always` nguồn sang `SanXuat/.pw-probe/dst` (thử quyền ghi `SanXuat` và `FICLONE` giữa hai thư mục thật; đạt khi `cp` thoát mã 0 và `cmp` hai tệp giống nhau), rồi tạo và xóa `data/.pw-probe-w` (thử quyền ghi thư mục dữ liệu); (3) dọn cả hai thư mục `.pw-probe` ngay (lệnh dọn đặt trong `trap` của cùng phiên `sh`). Thư mục ẩn tồn tại dưới một giây; Lát 0 xác nhận Dropzone, khay và đồng bộ sang `DS918+` bỏ qua tên bắt đầu bằng `.`, nếu không thì dùng phương án chỉ kiểm cùng `st_dev` và `statfs` fsid (chẩn đoán) và ghi nhận rằng `FICLONE` chưa được thử thật. Kết quả thử là bằng chứng chính; so sánh ID hệ thống tệp (`stat -f -c %i`, giống nhau giữa các chia sẻ cùng volume Btrfs) chỉ là chẩn đoán.
*   **Ở P9 và P10 (chỉ đọc), theo vùng mạng:** `office_lan` là vùng bắt buộc: health, canary và tải thử qua cổng `127.0.0.1:8080` của `DS923+` (DC-5); chỉ vùng này chặn triển khai. `workshop_lan`: health bằng `curl` chạy trên `DS918+` qua SSH (tới `TAILSCALE_LISTEN_ADDR` trong `.env`, vì listener xưởng chỉ nhận peer `DS918+`); không có SSH tới `DS918+` thì bỏ qua và ghi "chưa kiểm được". `external_internet`: health bằng GET từ máy quản trị tới URL công khai nhập ở tab `Nâng cao`; không cấu hình thì bỏ qua. Hai vùng sau chỉ cảnh báo, không chặn. Cùng lúc kiểm peer Tailscale, SMB và ACL `SanXuat` trên `DS918+` (chỉ đọc).
*   **Ở P1 và P10:** DSM Reverse Proxy: chỉ so sánh với thông số mong đợi và hiển thị chỉ dẫn nhập tay.

### 5. Quy trình Upgrade (giai đoạn P1 đến P10) và quay lui

**Nhận chế độ và nguồn `DEPLOYMENT_ID`** (theo trạng thái database, không theo `.env`):

| Trạng thái NAS | Chế độ | Nguồn `DEPLOYMENT_ID` |
| --- | --- | --- |
| Factory reset, không có SQLite | Bootstrap | sinh UUID v4 mới, ghi vào `.env`; server tạo `deployment_identity` |
| Có SQLite và có `.env` hợp lệ | Upgrade | giữ nguyên |
| Có SQLite nhưng mất `.env` (sau xóa Mức 2, hoặc `.env` hỏng) | Bootstrap giữ dữ liệu | đọc `deployment_identity` từ SQLite (chỉ đọc), ghi lại vào `.env` |
| Sau xóa Mức 3 (không có SQLite) | Bootstrap | sinh mới; cảnh báo máy trạm phải nhận `trusted-endpoints.json` mới |
| Sau khôi phục từ bản sao lưu | Upgrade | lấy từ tệp mô tả của bản sao lưu |

```text
P1  Kiểm tra (không đổi dữ liệu nghiệp vụ): LAN, SSH, host key, chữ ký deploy-manifest, VersionPolicy,
                          tính quyền thư mục (chẩn đoán), bảng ánh xạ vai trò (có manager), 3 gói nền DSM;
                          mỗi SID trong bảng phân giải được trong AD hiện tại (SID mồ côi bị liệt kê kèm
                          display_name_snapshot, chặn nếu không còn manager nào phân giải được);
                          báo trước nếu lần nâng cấp này thu hồi mọi phiên; gói server phải khai max_schema_version từ 8
                          đến 10 (đường nâng được nhận: 7 -> 8, 8 -> 8, 7 -> 9, 8 -> 9, 9 -> 9, 7 -> 10, 8 -> 10, 9 -> 10,
                          10 -> 10; lược đồ 9 và 10 chưa chạy trên NAS thật); tài khoản canary phải là manager
P2  Khóa triển khai    : tạo lockfile trên DS923+ (máy, người dùng, giờ, hạn dùng); còn hạn thì dừng
P3  Sao lưu            : sqlite3 .backup; .env + compose + release-manifest.json + role-mapping.json chép vào
                          ${PRINTWORK_HOME}/deploy-state/<mốc thời gian>/ (thư mục 0700, tệp 0600, của root, ngoài backup/);
                          ghi nhật ký lượt trước khi dừng server cũ
P4  Chuẩn bị           : tải gói về `${PRINTWORK_HOME}/tmp/<mốc thời gian>/` (ngoài /updates; xóa ở cuối hoặc khi lỗi), kiểm SHA-256, docker load; sau đó thử FICLONE và
                          ghi/đọc bằng PRINTWORK_UID trong container tạm từ image vừa nạp (mục 4.3); lỗi thì dừng
                          và gỡ image vừa nạp
P5  Cấu hình           : ghi role-mapping.json chỉ khi NAS chưa có tệp này (tệp đang có luôn được giữ, tệp lỗi thì dừng;
                          `install -m 0640 -o UID -g GID`, DC-5), .env, compose; phân giải lại vai trò của tài khoản canary trên
                          tệp sẽ chạy, không phải manager thì dừng; không đổi MIN_SUPPORTED_VERSION trong .env
P6  Chạy bản mới       : docker compose up -d --force-recreate với APP_VERSION mới (luôn tạo lại container, kể cả khi
                          chỉ đổi role-mapping.json hoặc cùng phiên bản, để server nạp lại bảng và mã băm mới)
P7  Kiểm tra sau chạy  : đánh giá theo từng trường của /api/health (không theo status): db_ok, manifest_ok,
                          role_mapping.loaded = true (và entries khớp ở office_lan); canary: đăng nhập thật ở
                          office_lan bằng tài khoản AD thuộc bảng ánh xạ với vai trò manager (cần để đọc lại bảng đang nạp
                          qua GET quản trị; chọn ở W3, mật khẩu nhập trong hộp thoại, giữ trong RAM;
                          header và cách kết nối theo DC-5), kỳ vọng nhận đúng vai trò trong bảng, rồi đăng xuất ngay.
                          Lỗi -> không quay lui, server giữ chạy, lượt để mở chờ chủ dự án (mục "Đóng lượt chưa kết thúc")
P8  Đưa gói client lên : chép gói client Portable vào /updates; ghi release-manifest.json mới (chép từ gói đã ký, kiểm chữ ký với khóa
                          ghim trước khi ghi; chỉ viết lại min_supported_version) GIỮ ngưỡng cũ; ghi nguyên tử
P9  Tải thử            : tải gói qua /api/updates ở office_lan (bắt buộc); kiểm SHA-256 và RSA-SHA256; workshop_lan và
                          external_internet chỉ kiểm health (mục 4.3), không chặn
P10 Kiểm DS918+, nâng ngưỡng, mở khóa: DS918+ chỉ đọc (SMB/ACL SanXuat, peer, health); chỉ khi P9 đạt và
                          kiểm DS918+ không có lỗi chặn mới nâng min_supported_version (trừ khi chọn giữ ngưỡng cũ); gỡ lockfile
```

*   `min_supported_version`: Deployer luôn **viết lại trường này trong manifest** (không chép nguyên từ Release). "Giữ ngưỡng cũ" nghĩa là giữ giá trị hiện có trong manifest đang chạy, và giá trị này không bao giờ vượt `latest_version`. **Giá trị khi nâng (P10)** là trường `min_supported_version` trong `release-manifest.json` của gói (do `vars.PRINTWORK_MIN_SUPPORTED_VERSION` của workflow đặt, như `release.yml` hiện nay). **Bootstrap** chưa có manifest cũ nên P8 ghi ngay giá trị của gói và `.env` đặt cùng giá trị; Bootstrap không có ô tick giữ ngưỡng cũ. `MIN_SUPPORTED_VERSION` trong `.env` chỉ là dự phòng khi manifest không đọc được; có test cho nhánh này.
*   Chỉ việc nâng `min_supported_version` gây `HTTP 426`; đổi `latest_version` và `filename` thì không. Vì vậy bước nâng ngưỡng đứng cuối cùng (P10).
*   Khi yêu cầu không có giá trị Tunnel mới, P5 giữ lại duy nhất dòng `CLOUDFLARE_TUNNEL_TOKEN` hợp lệ của cấu hình hiện tại bằng tệp tạm riêng trên NAS, rồi thay nguyên tử `.env` với quyền `0600`. Giá trị cũ không được trả về máy quản trị. Dòng sai định dạng hoặc lặp làm P5 dừng trước Docker Compose và giữ nguyên `.env` hiện tại. Nếu người vận hành cung cấp giá trị mới, P5 dùng giá trị đã xác thực đó.
*   Tiêu chí P7 của Bootstrap: `db_ok`, `deployment_id` khớp, `role_mapping.loaded` và canary; `manifest_ok` chỉ bắt buộc sau P8 vì manifest chưa tồn tại trước đó (`health` trả `degraded` khi manifest lỗi, nên Deployer không dựa vào `status`). Canary dùng tài khoản AD nhập mật khẩu một lần như các bí mật khác (G13); lỗi sai thông tin xác thực ở canary được hỏi lại tối đa 3 lần (mỗi lần sai tính vào bộ giới hạn đăng nhập của server và có thể khóa tài khoản AD thật), quá 3 lần thì dừng và báo, không tính là lỗi triển khai.
*   Chế độ Bootstrap bỏ P3 (không có dữ liệu cũ), thay bằng: tạo cây thư mục, sinh hoặc đọc `DEPLOYMENT_ID` theo bảng trên, ghi mật khẩu SMB lên `/secrets` với quyền chỉ chủ sở hữu đọc, ghi token Cloudflare vào `.env` (quyền `0600`, DC-6), ghi `krb5.conf`. Ngoại lệ: Bootstrap giữ dữ liệu (có SQLite nhưng mất `.env`) vẫn sao lưu SQLite như P3, vì image mới chạy migration trên dữ liệu thật; lỗi ở P6 đến P7 vẫn không quay lui, nhưng bản sao lưu cho phép khôi phục thủ công. `role-mapping.json` đang có trên NAS được giữ nguyên và P7 đối chiếu với chính tệp đó, không với bảng nhập ở W3.
*   Canary: sai thông tin xác thực (`ad_invalid_credentials`) được hỏi lại tối đa 3 lần, `ad_account_locked` dừng ngay không thử lại, người dùng bỏ qua hộp thoại cũng dừng; cả ba trường hợp này không quay lui, không sang P8, báo chủ dự án (kết quả `CanaryNeedsAttention`). Mọi mã lỗi đăng nhập khác (`ad_role_unmapped`, `ad_role_conflict`, vai trò khác kỳ vọng) là lỗi triển khai và cũng không quay lui. Gia hạn khóa trước mỗi lần thử vì hộp thoại mật khẩu có thể mở lâu hơn 30 phút.
*   Khi khóa bị người khác chiếm (`DeployLockLost`) thì dừng ngay, không quay lui, không gỡ khóa, báo `LockLost`; trạng thái cuối được ghi trước khi gỡ khóa, và gỡ khóa lỗi sau một lần chạy thành công chỉ là cảnh báo.
*   Cùng phiên bản (chạy lại) thì lỗi ở P3 đến P5 không bao giờ gỡ image, vì server đang chạy dùng chính image đó; image chỉ bị gỡ khi lần chạy này vừa nạp mới.

**Lỗi theo giai đoạn:**

| Giai đoạn lỗi | Trạng thái còn lại | Hành động |
| --- | --- | --- |
| P1 đến P2 | chưa đổi gì | dừng, báo lý do; lockfile mồ côi được gỡ khi quá hạn dùng (mã tiến trình chỉ có nghĩa trên máy ghi nó, nên không dùng để quyết định) |
| P3 đến P5 | chưa chạy bản mới | gia hạn khóa trước (mất khóa thì không đụng gì); xóa tệp tạm, gỡ image vừa nạp (P4), đặt lại `.env` và compose từ bản P3 sau khi kiểm lại mã băm, `DEPLOYMENT_ID`, lược đồ và không còn tác nhân ghi; chạy lại server cũ nếu lúc đầu server đang chạy và chờ health đạt. Chỉ khi đó lượt mới đóng là `Aborted`; bước nào lỗi thì lượt để mở là `NeedsManualRecovery`. Không đặt lại được cấu hình thì vẫn chạy lại server cũ để xưởng làm việc tiếp, vì container cũ giữ cấu hình lúc được tạo. Quyền bị sửa trong lúc dừng, kể cả trước khi chụp xong ở P3, thì server cũ vẫn chạy lại với quyền hiện tại, lượt để mở. Server cũ chỉ ở trạng thái dừng khi `DEPLOYMENT_ID` hoặc lược đồ đã đổi, hoặc khi `role-mapping.json` hỏng hay mất |
| P6 đến P7 | đã ghi `start_requested`, dữ liệu có thể đã đổi | không quay lui, không dừng server, không đổi manifest; lượt để mở là `NeedsManualRecovery` chờ chủ dự án |
| P8 | manifest đổi (ghi nguyên tử) hoặc chưa | khôi phục manifest từ bản sao lưu; bản mới giữ chạy, vẫn phục vụ client cũ vì ngưỡng cũ |
| P9 | tải thử lỗi | khôi phục manifest cũ, báo chủ dự án; không nâng ngưỡng |
| P10 | `DS918+` kiểm lỗi hoặc nâng ngưỡng lỗi | không nâng (hoặc hạ về ngưỡng cũ bằng ghi nguyên tử); báo chủ dự án; không quay lui server |

**Bootstrap (không có bản cũ để quay lui):**

| Giai đoạn lỗi | Hành động |
| --- | --- |
| P1 đến P5 | dừng, xóa tệp tạm, gỡ image vừa nạp (P4), xóa `role-mapping.json` nếu chính lượt này vừa tạo; chưa có gì chạy |
| P6 đến P7 | như Upgrade: giữ nguyên container và dữ liệu, lượt để mở chờ chủ dự án |
| P8 đến P9 | xóa manifest vừa ghi (không có bản cũ), server giữ chạy; báo chủ dự án |
| P10 | như Upgrade: không nâng ngưỡng, báo chủ dự án |

*   Mọi giai đoạn lỗi đều gỡ khóa triển khai sau khi lưu trạng thái cuối; khóa mồ côi chỉ do tiến trình bị chết và được gỡ theo bảng trên.
*   Không có quay lui tự động sau P6 (thay quy tắc cũ "quay lui tự động ở P7", theo mốc M0b của [Client v2](printwork-client-v2-webui.md)). Nút quay lui thủ công chỉ quay về phiên bản trước đã sao lưu, và bị chặn khi còn lượt chưa kết thúc hoặc khi lược đồ DB đã cao hơn lược đồ lúc sao lưu. Bản cũ không mở được DB đã lên lược đồ cao hơn (v9, v10): sửa tiến, hoặc khôi phục bản sao lưu đã kiểm chứng khi chủ dự án chấp thuận. Khôi phục SQLite do chủ dự án quyết định thủ công, khi nghi ngờ migration hoặc dữ liệu hỏng. Migration `0006` chỉ thêm cột nên quay lui image cũ không cần khôi phục SQLite; image cũ phải mở được SQLite có `user_version = 6` (kiểm ở E2E-4).

**Đóng lượt chưa kết thúc.** Khi `deploy-state/` còn một nhật ký lượt chưa đóng, Deployer chặn Upgrade, Rollback và Khôi phục, hiện cảnh báo mỗi lần mở. Server không trả lời thì cảnh báo nói trước hết là PrintWork đang dừng. Nút `Xử lý lượt triển khai dở` ở tab `Dữ liệu` lấy khóa triển khai, kiểm lại hiện trạng rồi mới hỏi. Mỗi hiện trạng có một cách đóng, nên không lượt nào bị kẹt. Không xác nhận thì không đổi gì. Mỗi câu hỏi chờ 2 phút. Xác nhận chỉ có hiệu lực với đúng hiện trạng đang hiện: tệp ánh xạ đổi sau đó thì phải xem lại; bản mới hoặc bản cũ đã chạy lại thì Deployer không dừng nó, vì nó có thể đã nhận lệnh mới. Khi đóng, nhật ký ghi người xử lý (tài khoản NAS, máy, người dùng Windows), cách xử lý và revision quyền đã chấp nhận.

| Hiện trạng | Cách đóng |
| --- | --- |
| Bản cũ và database của nó còn nguyên, chưa ghi `start_requested` | đặt lại cấu hình P3 nếu bản lưu còn tốt, chạy lại bản cũ nếu lúc đầu bản cũ đang chạy; quyền hiện tại được giữ |
| Bản mới đang chạy, health đạt | giữ bản mới chạy. Đăng nhập thử lại nếu P7 chưa đạt và có tài khoản thử, nếu không thì nói rõ là chưa thử lại. Chỉ riêng đăng nhập lỗi (ví dụ máy chủ miền AD không trả lời) không phải bản mới hỏng: giữ bản mới vẫn là lựa chọn đầu, quay về bản cũ được hỏi riêng khi chủ dự án bấm Hủy. Sau khi đóng, nhắc triển khai lại vì P8 đến P10 bị bỏ qua và máy trạm chưa nhận bản mới |
| Bản mới không hoạt động; bản sao lưu (đúng SHA-256 trong nhật ký lượt), cấu hình P3 và hai image cũ (server, thumbs) còn đủ | quay về bản cũ: sao lưu database hiện tại, đặt lại database và cấu hình P3, thu hồi mọi phiên, giữ `role-mapping.json` hiện tại, chạy bản cũ. Báo trước là lệnh tạo sau thời điểm sao lưu sẽ mất. Bị ngắt giữa chừng thì làm lại được |
| Bản mới không hoạt động và không còn đường về bản cũ, bản cũ đã được thử mà không khởi động được hoặc không trả lời, hoặc cài mới đã có database | dừng PrintWork, giữ dữ liệu, đóng lượt để triển khai một phiên bản đã sửa. Nếu lượt đã thử quay về thì database đang dùng là bản sao lưu trước khi nâng cấp: hộp xử lý nêu tên tệp giữ dữ liệu mới hơn, lấy từ nhật ký lượt |
| Cài mới chưa có database và lượt đó không có bản sao lưu | gỡ container và `role-mapping.json` do chính lượt đó tạo (tệp đã được sửa sau đó thì giữ), đóng lượt. Deployer cho kết nối tới NAS này khi lượt đó còn mở |

*   Quyền server đang nạp (`hash_prefix` của health) khác tệp trên NAS thì không cho đóng, dù server đang chạy là bản cũ hay bản mới, báo rõ cả trong cảnh báo và để server chạy tiếp. Khởi động lại `printwork-server` để nạp tệp rồi xử lý lại. Tệp bị hỏng hoặc mất thì không được khởi động lại trước khi sửa tệp, vì server sẽ không cho ai đăng nhập: Deployer nêu tên tệp và lệnh lấy lại bản lưu P3 trong `deploy-state/<stamp>/role-mapping.json` (thư mục của `root`, phải qua SSH). Lệnh đó nằm trong ô chỉ đọc riêng dưới thông báo, chọn và sao chép được bằng bàn phím. Upgrade cũng không dừng server khi tệp ánh xạ hỏng. Trước một Upgrade, tệp khác quyền server đang nạp thì Deployer chỉ báo là quyền trong tệp sẽ có hiệu lực sau khi nâng cấp, không chặn.
*   Bản cũ có từ trước khi health có `role_mapping` (v1.0.0 và các bản có lược đồ DB dưới 6) thì không báo quyền đang nạp. Deployer không nâng cấp được từ các bản đó (lược đồ gốc phải từ 7): P3 từ chối rồi chạy lại bản cũ. Với bản cũ, thiếu trường này không phải là không trả lời: vẫn chạy lại, quay về và đóng lượt trên bản đó được. Hộp xử lý (khi bản đó đang chạy), cảnh báo và lời báo đã đóng lượt nói một dòng rằng bản này không báo đang dùng quyền nào; nhật ký lượt và nhật ký thao tác ghi `rights-in-use=not-reported`. Trước một Upgrade từ bản đó thì không báo khác quyền, vì không có gì để so. Trường có mặt mà sai dạng vẫn là lỗi, và bản mới luôn phải có trường này.
*   Quyền bị sửa trong lúc server cũ dừng không giữ server lại (chủ dự án quyết ngày 2026-12-25): server cũ chạy ngay với quyền hiện tại, lượt để mở, cảnh báo và hộp xử lý nêu từng tên cùng vai trò trước và nay. Chỉ sửa nhãn thì không tính là đổi quyền. "Trước" là quyền lúc server được dừng: ảnh chụp P3 giữ đúng quyền đó, và tệp bị sửa từ lúc dừng đến khi chụp xong thì lượt lỗi ở P3. Đóng lượt không dừng server khi cấu hình cũ đã ở đúng chỗ. Quyền được lưu trong lúc đang đóng lượt cũng vậy: server cũ chạy lại với quyền đó, lượt chưa đóng, chủ dự án xem danh sách mới rồi xác nhận lại.
*   Nhật ký lượt không đọc được nội dung được xử lý như mất nhật ký: hộp xử lý nêu tên từng tệp, sau khi chủ dự án xác nhận thì đúng các tệp đó được đổi tên thành `<tên>.unreadable-<giờ UTC>`, tên tệp ghi vào nhật ký thao tác. Lỗi đọc qua SSH không bao giờ được coi là nhật ký hỏng. Nhật ký có `schema_version` cao hơn là của Deployer mới hơn, không phải nhật ký hỏng: Deployer cũ báo như vậy, không triển khai và không dời tệp nào.
*   Mất kết nối trong lúc kiểm không bao giờ được hiểu là bản mới hỏng.

### 5b. Sao lưu database có phiên bản, xóa và khôi phục

**Sao lưu.** *(Sao lưu và xóa theo yêu cầu của chủ dự án.)*

*   Có trên tab `Dữ liệu` (thủ công) và tự chạy ở P3 của Upgrade và trước xóa Mức 2 và 3 (`reason`: `manual`, `pre-upgrade`, `pre-delete`, `pre-restore`).
*   Tạo bằng `sqlite3 .backup` (nhất quán khi server đang chạy; riêng `pre-delete` và `pre-restore` dừng container trước để không mất ghi xen giữa), rồi `PRAGMA integrity_check` và `SHA-256`. Tệp nằm trong `${PRINTWORK_HOME}/backup` (đã mount sẵn vào `/backup`), tên `printwork-db-<app_version>-s<schema>-<yyyyMMddTHHmmssZ>.sqlite`.
*   Tệp mô tả đi kèm, tên là tên đầy đủ của bản sao lưu (kể cả `.sqlite`) cộng `.json`: `app_version`, `schema_version` (`PRAGMA user_version`), `deployment_id`, `created_utc`, `created_by`, `reason`, `sha256`, `size`, `integrity_check`, `role_mapping_sha256`. Tệp mô tả được ghi **sau cùng**; không có tệp mô tả hợp lệ thì bản sao lưu bị coi là hỏng.
*   Chỉ các tệp có tiền tố `printwork-db-` thuộc quyền Deployer; mọi thao tác dọn bỏ qua `archive/` (gói Đóng sổ), `acl/` (bản chụp ACL, D2) và các bản của script DSM. Script DSM chạy hằng ngày giữ 14 bản; Deployer bổ sung chứ không thay script, và script không được xóa bản có tiền tố của Deployer. Chính sách giữ mặc định của Deployer: 14 bản gần nhất (Q-E).

**Xóa 3 mức** *(theo yêu cầu của chủ dự án)*

| | Mức 1: xóa bản sao lưu | Mức 2: gỡ PrintWork, giữ dữ liệu | Mức 3: xóa cả database |
| --- | --- | --- | --- |
| Phạm vi | chọn từng bản hoặc chính sách giữ N bản | dừng và xóa container, image, `.env`, compose, `thumbs_cache`; giữ thư mục dữ liệu, `role-mapping.json`, `backup/`, `deploy-state/`, `/secrets`, `krb5.conf`, `updates/` | như Mức 2, thêm xóa SQLite (kèm `-wal`, `-shm`) và `DEPLOYMENT_ID` |
| Khóa triển khai | có | có | có |
| Tự tạo `pre-delete` | không | có | có |
| Hiển thị số liệu | số bản sẽ xóa | số phiên và lệnh chưa hoàn thành | như Mức 2 |
| Xác nhận | một lớp | gõ lại tên NAS | gõ lại tên NAS, gõ cụm xác nhận Mức 3, tick đã hiểu bản sao lưu nằm cùng NAS |
| Chặn | xóa bản đã kiểm chứng cuối cùng; xóa bản `pre-upgrade` của phiên bản đang chạy | thiếu `pre-delete` đã kiểm chứng | thiếu `pre-delete` đã kiểm chứng trong cùng phiên làm việc |

*   Số liệu "lệnh chưa hoàn thành" đọc chỉ đọc từ bản sao lưu vừa tạo. Hàng đợi lệnh chưa gửi của máy xưởng nằm trên máy xưởng và server không đếm được; Deployer hiển thị cảnh báo bắt buộc đọc rằng máy xưởng có thể còn lệnh chưa gửi và sẽ bị từ chối sau Mức 3 vì `DEPLOYMENT_ID` đổi.
*   Sau Mức 3, Bootstrap sinh `DEPLOYMENT_ID` mới; Deployer xuất lại `trusted-endpoints.json` mẫu và cảnh báo rõ. Cách giữ ID cũ là khôi phục từ bản sao lưu (bên dưới).

<a id="thay-danh-muc-dia-chi"></a>
**Thay danh mục địa chỉ trên máy trạm** *(#242, chủ dự án duyệt 2026-12-27)*

Nâng cấp và khôi phục từ bản sao lưu giữ nguyên `DEPLOYMENT_ID` nên không cần làm gì. Chỉ khi cài lại từ đầu (sau Mức 3) mã mới khác mã client đang tin cậy, và mọi máy trạm báo "Không đăng nhập được vì máy chủ không đúng. Hãy báo quản trị viên.". Quản trị viên chọn một trong hai cách:

1.  **Phát hành bản client mới.** Sửa `expected_deployment_id` trong `client/src/PrintWork.Desktop/trusted-endpoints.json`, đặt `catalog_version` thành ngày sửa dạng `YYYYMMDD` và lớn hơn số cũ, rồi phát hành. Máy trạm bị chặn đăng nhập vẫn nhận được bản cập nhật, vì với địa chỉ có trong danh mục kênh cập nhật không so `DEPLOYMENT_ID`.
2.  **Chép tệp xuống từng máy (tay hoặc GPO).** Lấy `%LOCALAPPDATA%\PrintWork\Deployer\export\trusted-endpoints.json` do Deployer xuất sau lần cài, chép vào `%ProgramData%\PrintWork\` trên máy trạm rồi mở lại PrintWork. Client chỉ nhận tệp khi đủ ba điều kiện:
    *   `catalog_version` lớn hơn số trong bản client đang chạy. Bằng nhau cũng bị bỏ qua, nên Deployer chạy đúng ngày phát hành client thì phải tăng số bằng tay.
    *   Thư mục `PrintWork` và tệp do `Administrators` hoặc `SYSTEM` sở hữu, không tài khoản nào khác có quyền ghi. Thư mục mới tạo trong `%ProgramData%` cho `Users` thêm tệp theo thừa kế, nên phải tắt thừa kế và chỉ để `Users` đọc.
    *   Tệp có đủ mọi địa chỉ đang dùng, vì nó thay toàn bộ danh mục nhúng. Địa chỉ thiếu trong tệp sẽ bị coi là địa chỉ tự thêm và hỏi xác nhận.

Kiểm tra: đăng nhập không còn hộp hỏi nào. Nếu vẫn bị chặn, mở "Chi tiết cho quản trị viên" và so "Mã đã tin cậy" với `DEPLOYMENT_ID` mới; còn mã cũ nghĩa là client chưa nhận tệp. Máy chủ LAN dùng chứng chỉ tự ký thì cách nên dùng là khai dấu trong `pins` của tệp này, vì địa chỉ có trong danh mục không còn hỏi xác nhận lần đầu và không dùng dấu người dùng từng tin cậy trên máy. Bản client phát hành sau có `catalog_version` lớn hơn sẽ thay tệp đã chép.

**Mức TLS của DSM cho reverse proxy PrintWork** *(#242, đo trên DS923+ ngày 2026-12-27)*

Reverse proxy của PrintWork trên cả NAS văn phòng và NAS xưởng phải dùng mức "Intermediate compatibility", đặt ở `Control Panel > Security > Advanced > Custom Settings`. Client cố định TLS 1.2 để chạy được trên Windows 7, còn mức "Modern compatibility" chỉ nhận TLS 1.3. Để mức "Modern" thì kết nối hỏng trước khi client thấy chứng chỉ: cửa sổ đăng nhập Web báo "Không phản hồi trên tuyến đã chọn.", cửa sổ WPF cũ báo "Chưa xác minh được tuyến máy chủ. Kiểm tra mạng rồi dò lại.", và nhật ký client không có dòng chứng chỉ bị từ chối.

**Khôi phục tối thiểu** *(do tài liệu này đề xuất; chủ dự án duyệt giữ ngày 2026-11-28)*

*   Chỉ khôi phục bản có tệp mô tả hợp lệ (`sha256` khớp, `integrity_check = ok`). `schema_version` của bản sao lưu không được lớn hơn `max_schema_version` của image sẽ chạy (lấy từ `deploy-manifest.json`); lớn hơn thì chặn.
*   Ghi lại `deployment_id` trong tệp mô tả vào `.env`.
*   Trình tự: lấy khóa triển khai, tạo bản `pre-restore` (dừng container), thay SQLite và xóa `-wal`, `-shm`, **thu hồi toàn bộ phiên** (bản sao lưu có thể chứa phiên đã bị thu hồi sau thời điểm sao lưu), khởi động, chạy kiểm tra như P7. Cùng xác nhận hai lớp như Mức 2.
*   Cơ chế này đã cần cho quay lui khi nghi ngờ migration, nên nút khôi phục chỉ đưa cơ chế đó ra giao diện.

**Bản sao cấu hình `deploy-state/`.** `.env` chứa `CLOUDFLARE_TUNNEL_TOKEN` và `backup/` được Hyper Backup chép lên Google Drive, nên bản sao cấu hình của P3 nằm ở `${PRINTWORK_HOME}/deploy-state/`, ngoài `backup/`. Deployer nhắc chủ dự án loại thư mục này khỏi Hyper Backup (không tự kiểm được). Mã băm `role-mapping.json` ghi trong tệp mô tả sao lưu (`role_mapping_sha256`). Chính sách giữ N bản và xóa Mức 1 áp dụng cả cho `deploy-state/`, chỉ tính các thư mục con có tên theo mốc thời gian (không tính `deploy.log` hay `permission-matrix-confirmed.json`). Đây là bản chép duy nhất của `role-mapping.json` và nằm cùng NAS.

*   `deploy-state/` thuộc `root:root 0700`, không chấp nhận liên kết. Server chạy bằng tài khoản sở hữu `${PRINTWORK_HOME}` và mount cả volume, nên compose che thư mục này trong container bằng một `tmpfs` rỗng (`PRINTWORK_HOME_IN_CONTAINER`).
*   Mọi tệp trong đó được kiểm SHA-256 khi nhận, đồng bộ rồi mới đổi tên. `snapshot.complete` chứa mã băm của từng tệp P3 và được ghi sau cùng; lệch một tệp thì không đặt lại gì.
*   Phân biệt lần nâng cấp M0b đầu tiên với việc mất `deploy-state/`: `.env` do M0b ghi có dòng `PRINTWORK_HOME_IN_CONTAINER`. Thiếu `deploy-state/` hoặc thư mục không thuộc root mà không có dòng này là NAS chưa từng qua M0b: Deployer tạo thư mục mới. Thư mục cũ không thuộc root không được đọc hay nhận lại, mà được dời sang `deploy-state.before-<giờ UTC>`, vì tài khoản chạy server có thể đã đặt nhật ký giả vào đó. Bản xác nhận ma trận quyền nằm trong thư mục cũ nên phải xác nhận lại. Có dòng này thì dừng ở P2 với mã lỗi `DeployStateLost`. Khi đó, ví dụ sau khi phục hồi NAS từ Hyper Backup, chủ dự án bấm `Xử lý lượt triển khai dở` và xác nhận không còn lượt dở để Deployer tạo lại thư mục.
*   Bản ký từ chối gói server có `max_schema_version` từ 8 khi `min_deployer_version` dưới `0.8.0`, phiên bản đầu tiên có Deployer M0b. So theo SemVer đầy đủ, vì các bản `0.8.0-rc` đầu được đóng gói trước M0b. Riêng khi ký một bản `0.8.0-rc.N`, `min_deployer_version` phải từ chính bản đó trở lên.

**Nhật ký.** Mọi thao tác sao lưu, xóa, khôi phục ghi nhật ký trên máy quản trị (không chứa bí mật) và trên NAS tại `deploy-state/deploy.log` (DC-6).

### 6. Lát 4: giao diện `PrintWork.Deployer` (WPF)

*   Tab `Cơ bản` (wizard 4 màn hình, tiếng Việt vận hành, tự điền sẵn từ dò tìm): **W1** kết nối NAS và domain; **W2** chọn phiên bản và nguồn gói; **W3** ánh xạ vai trò AD (bảng Group/User, cảnh báo xung đột), chọn nhóm thiết kế (có thể để trống) và chọn tài khoản AD dùng cho canary ở P7 và kiểm tra quyền thư mục (hiện từng chủ thể thiếu hoặc thừa; nút `Tự áp chuẩn quyền` và `Hoàn tác`); **W4** xem lại và Triển khai (tiến trình, nhật ký không chứa bí mật, nút quay lui).
*   Tab `Nâng cao`: `UID/GID`, Base DN, 3 listener, token Cloudflare, đường dẫn thư mục (`NAS_VOLUME_ROOT`, `PRINTWORK_HOME`, `XUATFILE_HOST_DIR`, `SANXUAT_HOST_DIR`), `AD_REALM`, `AD_DC_HOST`, `AD_DC_IP`, URL công khai từng vùng mạng, `DEPLOYMENT_ID` (chỉ đọc), dải địa chỉ LAN văn phòng, ô tick giữ `min_supported_version` (chỉ Upgrade).
*   Tab `Dữ liệu`: danh sách bản sao lưu (phiên bản, ngày, lý do, tình trạng kiểm chứng), `Sao lưu ngay`, `Kiểm chứng lại`, `Khôi phục`, `Xóa` (3 mức). Chế độ Bootstrap hay Upgrade hiển thị ở W2.
*   Chuỗi giao diện đặt trong `.resx`; nút là "Triển khai". Chạy `ui-smoke` (ảnh Light/Dark) và kiểm tương tác như các màn hình hiện có. Đóng gói gói Deployer trong `release.yml` và ghi vào `deploy-manifest.json`.

### 7. Quyết định của chủ dự án (D1 đến D3 và Q-A đến Q-E, đã đóng)

*   **D1: vai trò khi chưa có `role-mapping.json` hợp lệ. Đã chọn: phương án A.** Server vẫn khởi động; thiếu, hỏng hoặc không phân tích được tệp thì mọi đăng nhập mới nhận `403 ad_role_unmapped`. Không có đường dự phòng theo OU: `role_for_dn` và `ad_ou_forbidden` bị gỡ khỏi đường đăng nhập, câu "OU khác bị từ chối" trong `docs/domain.md` được thay bằng quy tắc SID. Hệ quả: `/api/health` mở rộng như mục 2.6, và P7 có canary đăng nhập.
*   **D2: phạm vi `Tự áp chuẩn quyền`. Đã chọn: phương án A.** Chỉ đổi SynoACL bằng `synoacltool`, không đổi quyền chia sẻ SMB (cùng nguyên tắc với DSM Reverse Proxy). Trước khi đổi, lưu `synoacltool -get` của từng thư mục vào `${PRINTWORK_HOME}/backup/acl/`. Ràng buộc: (1) chỉ tự áp trên `DS923+`; `DS918+` chỉ kiểm tra kèm chỉ dẫn (O4); (2) áp ở thư mục gốc chia sẻ kèm cờ kế thừa, không ghi đè đệ quy; thư mục con đã có ACL cũ không tự đổi theo kế thừa nên được liệt kê để chủ dự án xử lý; (3) `Hoàn tác` so ACL hiện tại với ACL sau khi áp; nút chỉ bật sau khi test áp rồi hoàn tác trên thư mục thử cho kết quả `synoacltool -get` giống nhau.
*   **D3: khóa ký `deploy-manifest.json`. Đã chọn: phương án A, dùng chung khóa `PRINTWORK_SIGNING_PRIVATE_KEY`.** Lý do kỹ thuật: khóa riêng vẫn nằm trong cùng kho bí mật GitHub và cùng job ký cô lập; khóa cập nhật client đã điều khiển mã chạy trên mọi máy trạm; thêm khóa là thêm một khóa ghim, một bước tự kiểm và gấp đôi việc xoay khóa. Ràng buộc: (1) **Tách miền ký** bằng thẻ `PRINTWORK-DEPLOY-MANIFEST/1`; định dạng chuỗi ký và vector kiểm theo DC-1 (không lặp lại ở đây). (2) **Chống phát lại:** quy tắc `sequence` ở DC-8, không có ngoại lệ xác nhận tay (muốn phát hành lại thì tạo bản phát hành mới có `sequence` cao hơn). (3) **Một khóa ghim:** dùng chính `TrustedUpdateKeys.cs` của `PrintWork.Core` qua tham chiếu dự án (DC-7). (4) **Xoay khóa:** phát hành Deployer mới ghim khóa mới trước, rồi mới ký bằng khóa mới; Deployer cũ phải được tải lại ngoài băng thông. (5) **Tin cậy Deployer:** gói Deployer nằm trong `deploy-manifest.json` nhưng Deployer không tự xác minh được chính nó; niềm tin vào tệp thực thi đến từ GitHub Release qua HTTPS.
*   **Q-A: thu hồi phiên** theo mục 2.3 (cột `role_mapping_hash`, nạp lúc khởi động; Deployer luôn khởi động lại server khi bảng đổi).
*   **O3 (đã đóng):** `docs/domain.md` dòng 15 nói vai trò được kiểm lại ở mỗi command, trong khi code đọc vai trò từ bản ghi phiên (xác minh trong code); `docs/domain.md` sẽ được sửa theo hành vi thực.
*   **Quyết định sau giai đoạn rà soát chi tiết triển khai (chủ dự án giao agent chọn theo khuyến nghị, duyệt ở kết quả cuối):** (1) giao diện Deployer dùng bộ màu chung nhưng có `DeployerStyles.xaml` và `DeployerThemeManager.cs` riêng, không sửa Desktop (DC-7); (2) chỉ `PRINTWORK_UID` có phép thử quyền thật, các chủ thể khác chỉ cảnh báo (G7); (3) cổng `Require Deployer before release` chặn phát hành từ Lát 1 đến khi Lát 4 đạt, và `docs/domain.md` có ví dụ `role-mapping.json` cùng cách lấy SID để tạo tay trong thời gian đó (DC-8, mục 19); (4) P1 chỉ kiểm không cần image, phép thử `FICLONE` và quyền chuyển sang P4 (mục 4.3); (5) thêm Lát 0 đóng O1, O2, O4, O5 và Lát 5 có thể hoãn; (6) hợp đồng ký, giao diện, hằng số ở DC-1 đến DC-9.
*   **Q-B: thời hạn phiên** giữ nguyên (8 giờ cho quản lý và điều phối, 12 giờ cho nhân viên in); ghi vào Risks và cách thu hồi tay trong màn quản trị phiên hiện có.
*   **Q-C: sao lưu cùng NAS trước Mức 3:** cảnh báo và tick xác nhận; chưa bắt buộc bản sao thứ hai.
*   **Q-D: chuyển từ OU sang SID** theo mục 3 (từng người dùng, khuyến nghị tạo nhóm).
*   **Q-E: giữ 14 bản sao lưu gần nhất** (khớp script DSM).

### 8. Danh sách thay đổi ngoài tài liệu brainstorm (phụ lục tạm, để đối chiếu khi chốt)

*   Trường `role_mapping` trong `GET /api/health` (mục 2.6).
*   Cột `role_mapping_hash` trong `sessions` (migration `0006`, chỉ thêm).
*   Gỡ `role_for_dn` và mã lỗi `ad_ou_forbidden` khỏi đường đăng nhập; thêm `ad_role_unmapped`, `ad_role_conflict`.
*   Thư mục `backup/acl/` lưu bản chụp ACL (D2).
*   Lát 0 (spike), Lát 5 (tính năng rủi ro cao có thể hoãn) và cổng `Require Deployer before release`.
*   Dự án và tệp ngoài tài liệu brainstorm: `HttpServerProbe`, `GitHubReleaseSource`, `LocalFolderSource`, `DeployerThemeManager.cs`, `sign-deploy-manifest.ps1`, `test-deploy-manifest.ps1`, `test-compose-config.ps1`, thay đổi `verify.ps1`, `ui-smoke.ps1`, `compute-fingerprints.ps1` và hai hook (DC-9).
*   Chức năng khôi phục database tối thiểu (G17).
*   Dùng chung khóa ký, thẻ tách miền, `sequence`, `max_schema_version` (D3).
*   Job ký `sign-deploy-manifest` mới trong `release.yml`.
*   Tab `Dữ liệu` và tách `PrintWork.Deployer.Remote` thành dự án riêng.

## Risks & Mitigations (Rủi ro và giảm thiểu)

| Rủi ro | Tác động | Giảm thiểu | Tham chiếu |
| --- | --- | --- | --- |
| Lỗi nửa chừng khi triển khai trên hai NAS | NAS ở trạng thái lẫn lộn | khóa triển khai có hạn dùng, sao lưu P3, nhật ký lượt, chạy lại bản cũ khi lỗi trước P6, bảng lỗi theo giai đoạn | mục 5 |
| Gỡ PrintWork Mức 2 rồi Bootstrap: `DEPLOYMENT_ID` lệch giữa `.env` và SQLite | server không khởi động | nhận chế độ theo database, đọc ID từ SQLite | bảng ở mục 5 |
| Nâng ngưỡng `min_supported_version` quá sớm | máy xưởng bị `HTTP 426` | nâng ở P10 sau khi tải thử, ghi manifest nguyên tử, có thể giữ ngưỡng cũ | mục 5 |
| Khóa ký dùng chung (D3) bị lộ | giả mạo cả gói client lẫn gói server | bước ký riêng (khóa chỉ nạp ở bước ký, không lọt vào build, test, đóng gói), thẻ tách miền, `sequence`, kế hoạch xoay khóa | D3 |
| Thu hồi phiên hàng loạt khi nâng cấp lần đầu và khi bảng đổi | người dùng phải đăng nhập lại | báo trước ở P1; máy xưởng giữ hàng đợi và đăng nhập lại | mục 2.3 |
| Đổi AD (khóa tài khoản, nghỉ việc, đổi nhóm) chỉ có hiệu lực khi phiên hết hạn | tài khoản vẫn dùng được tối đa 8 đến 12 giờ | chấp nhận (Q-B); thu hồi tay trong màn quản trị phiên | Q-B |
| Phiên sống lại sau khôi phục | người nghỉ việc dùng lại được phiên cũ | thu hồi mọi phiên sau khôi phục | mục 5b |
| `.env` trong bản sao cấu hình mang token Cloudflare | token lên Google Drive qua Hyper Backup | lưu ở `deploy-state/` (0700/0600) ngoài `backup/`; nhắc loại khỏi Hyper Backup | mục 5b |
| Sao lưu cùng NAS với dữ liệu sống | hỏng ổ NAS mất cả hai | script DSM và Hyper Backup chép thư mục lên Google Drive; cảnh báo và tick ở Mức 3; tải về máy quản trị ở Future Improvements | Q-C |
| `tokenGroups` không đầy đủ trên Samba 4 (O2) | vai trò sai hoặc `ad_role_conflict` bị bỏ lọt | đóng O2 trước Lát 1; nếu không đủ thì dùng tra cứu chuỗi nhóm ở cả server và Deployer | O2, 2.1 |
| Không có `sqlite3`, `sudo` bị chặn hoặc `AllowTcpForwarding` tắt (O1) | không sao lưu hoặc không kiểm `DS918+` | chạy `sqlite3` trong container tạm; chỉ kiểm `DS918+` qua SMB và HTTP | O1, 4.1 |
| Phép thử quyền sai (dương tính giả hoặc âm tính giả) | chặn nhầm hoặc cho qua nhầm | chỉ `PRINTWORK_UID` có phép thử thật và chỉ phép thử này chặn; các chủ thể khác chỉ cảnh báo, bỏ qua được có xác nhận | mục 3, G7 |
| `Tự áp chuẩn quyền` lan sang `DS918+` qua Shared Folder Sync (O4) | đổi ACL ngoài ý muốn ở xưởng | chỉ áp trên `DS923+`, nút chỉ bật sau test hoàn tác | D2 |
| AD bị dựng lại, SID miền đổi (O5) | mọi người dùng nhận `ad_role_unmapped` | P1 kiểm mỗi SID còn phân giải được, liệt kê SID mồ côi kèm tên hiển thị để ánh xạ lại | O5, P1 |
| Cổng chặn phát hành (DC-8, mục 22c) từ commit đầu tiên của Lát 1a đến khi Lát 4 đạt | không phát hành được từ `main`, kể cả bản vá khẩn cho bản đang chạy | bản vá khẩn tạo từ nhánh ngắn xuất phát từ tag `v1.0.x` đang chạy (không chứa `role_mapping.rs` nên không bị chặn); `AGENTS.md` mục 4 chỉ cho nhánh ngắn khi thử nghiệm rủi ro cao, nên cần chủ dự án đồng ý rõ cho trường hợp này | DC-8 |
| Mất `role-mapping.json` | mọi đăng nhập bị từ chối, mọi phiên bị thu hồi | health có `role_mapping.loaded`, canary ở P7, bản chép ở `deploy-state/` (cùng NAS; chưa có bản ngoài NAS) | D1, 2.3 |
| Bảng ánh xạ không có `manager` | không ai quản trị được | validator bắt buộc có ít nhất một `manager` | G4 |
| Nhân sự mới vào AD chưa có vai trò | không đăng nhập được | khuyến nghị dùng nhóm AD đã ánh xạ; nếu không thì chạy Deployer | mục 3 |
| Lệnh Mức 3 xóa nhầm | mất dữ liệu nghiệp vụ | bản `pre-delete` đã kiểm chứng, xác nhận hai lớp, cảnh báo về `DEPLOYMENT_ID` và hàng đợi máy xưởng | mục 5b |
| Lộ bí mật qua tham số dòng lệnh hoặc `sudo` | lộ mật khẩu quản trị | bí mật qua stdin, không qua argv, test dựng lệnh không chứa bí mật | 4.1 |

## Alternatives Considered (Phương án đã cân nhắc)

Nhóm 1 là các phương án bị loại vì ràng buộc dự án hoặc ngay từ giai đoạn đầu. Nhóm 2 là các lựa chọn D1 đến D3 (chủ dự án chọn ngày 2026-11-28, mục 7). Nhóm 3 là lựa chọn kỹ thuật của bản nháp, kèm người quyết định ghi rõ. Công nghệ nền (WPF `.NET Framework 4.8`, Rust `axum` với SQLite) đã chốt trong `AGENTS.md` mục 1 nên không xét lại ở đây.

### Nhóm 1: bị loại vì ràng buộc dự án hoặc ngay từ đầu

#### Alternative A: Web UI chạy trực tiếp trên DS923+

*   **Ưu:** không cần cài gì trên máy quản trị; mở bằng trình duyệt.
*   **Nhược:** tăng bề mặt tấn công quản trị Docker trên NAS; không dùng được khi container hoặc server lỗi, và không dùng được khi NAS vừa factory reset (lúc đó chưa có gì để chạy giao diện).
*   **Lý do loại:** Rejected by author: công cụ phải chạy được đúng lúc NAS chưa có PrintWork hoặc PrintWork đang hỏng.

#### Alternative B: Chỉ làm trình Upgrade trên DS923+ (bỏ Bootstrap và DS918+)

*   **Ưu:** phạm vi nhỏ hơn nhiều; không cần SSH Jump, không cần kiểm tra chéo hai NAS.
*   **Nhược:** không dựng lại được PrintWork sau khi NAS bị factory reset; phần xưởng vẫn phải làm tay.
*   **Lý do loại:** Rejected by author: chủ dự án cần dựng lại được toàn bộ phần PrintWork sau factory reset.

#### Alternative C: Khi một tài khoản khớp nhiều vai trò, ưu tiên User gán tay hơn Group, hoặc lấy vai trò cao nhất

*   **Ưu:** không bao giờ chặn đăng nhập vì xung đột; ít việc dọn dẹp ban đầu.
*   **Nhược:** vai trò hiệu lực khó đoán và khó kiểm tra; một nhóm AD đặt nhầm có thể âm thầm nâng quyền người dùng; bảng ánh xạ không còn là nguồn sự thật duy nhất.
*   **Lý do loại:** Rejected by author: cấm xung đột hoàn toàn, một tài khoản chỉ khớp tối đa một vai trò; chặn ở giao diện và fail-closed ở server (`ad_role_conflict`).

#### Alternative D: Script PowerShell WinForms đơn giản

*   **Ưu:** viết nhanh, không cần dự án .NET riêng, dễ sửa tại chỗ.
*   **Nhược:** khó dựng bảng ánh xạ Group/User/SID, cây kiểm tra quyền và tiến trình triển khai cho người không chuyên; khó kiểm thử bằng xUnit; khó chạy kiểm tra giao diện (`ui-smoke`, `InteractiveAudit`) như phần còn lại của repo.
*   **Lý do loại:** Rejected by author: giao diện có nhiều trạng thái và thao tác nguy hiểm (xóa, khôi phục) cần được kiểm thử tự động.

#### Alternative L: Kết nối `DS918+` trực tiếp thay vì SSH Jump qua `DS923+`

*   **Ưu:** ít bước hơn, không phụ thuộc `DS923+` để tới `DS918+`.
*   **Nhược:** máy quản trị ở LAN văn phòng không có đường tới LAN xưởng nếu không cài Tailscale.
*   **Lý do loại:** loại bởi ràng buộc dự án "0 máy trạm cài Tailscale" (`AGENTS.md` mục 1, `docs/domain.md`), không phải lựa chọn tự do.

### Nhóm 2: các quyết định D1 đến D3

#### Alternative E: Dùng OU cũ làm dự phòng khi chưa có `role-mapping.json` (D1, phương án B)

*   **Ưu:** nâng cấp không bao giờ làm mất đăng nhập; không cần bảng ánh xạ ngay.
*   **Nhược:** hai cơ chế phân vai trò cùng tồn tại; tệp bị xóa thì server âm thầm quay về luật cũ, đi ngược fail-closed và quy tắc cấm xung đột vai trò.
*   **Lý do loại:** Rejected by author: quyết định D1 (2026-11-28) chọn từ chối đăng nhập khi thiếu tệp (phương án A) để chỉ còn một cơ chế phân vai trò.

#### Alternative F: Server từ chối khởi động khi thiếu hoặc hỏng `role-mapping.json` (D1, phương án C)

*   **Ưu:** lỗi lộ ngay lúc triển khai, kiểm tra sau khi chạy bắt được và quay lui trước khi đổi manifest.
*   **Nhược:** tệp bị xóa hoặc hỏng khi server đang chạy thì lần khởi động lại sau đó mới sập, và server sập thay vì chỉ từ chối đăng nhập.
*   **Lý do loại:** Rejected by author: quyết định D1 chọn phương án A. Rủi ro bù lại bằng trường `role_mapping.loaded` trong `/api/health` (mục 2.6) và canary đăng nhập ở giai đoạn P7.

#### Alternative G: `Tự áp chuẩn quyền` đổi cả SynoACL lẫn quyền chia sẻ SMB (D2, phương án B)

*   **Ưu:** sửa được mọi nguyên nhân thiếu quyền, kể cả ở lớp chia sẻ.
*   **Nhược:** `synoshare` không có tài liệu công khai; sai cú pháp hoặc dò sai chủ thể có thể mở hay đóng nhầm chia sẻ dùng chung với việc khác của NAS; hoàn tác hai lớp khó kiểm chứng.
*   **Lý do loại:** Rejected by author: quyết định D2 chọn phương án A, cùng nguyên tắc với DSM Reverse Proxy (chỉ hiện chỉ dẫn nhập tay).

#### Alternative H: `Tự áp chuẩn quyền` chỉ có bảng xem trước, không lưu bản chụp để hoàn tác (D2, phương án C)

*   **Ưu:** đơn giản nhất; không cần thư mục `backup/acl/`.
*   **Nhược:** bảng xem trước dùng đúng phép tính quyền hiệu lực có thể sai (nhóm lồng nhau, ưu tiên `DENY`), nên không tự bắt được lỗi của chính nó; sai thì không có đường quay về.
*   **Lý do loại:** Rejected by author: quyết định D2 chọn phương án A (có bản chụp và hoàn tác).

#### Alternative I: Khóa ký riêng cho `deploy-manifest.json` (D3, phương án B)

*   **Ưu:** lộ một khóa không kéo theo khóa còn lại; có thể xoay khóa độc lập.
*   **Nhược:** khóa riêng vẫn nằm trong cùng kho bí mật GitHub và cùng cách nạp ở bước ký riêng nên giảm rủi ro rất ít; thêm một khóa ghim, một bước tự kiểm và gấp đôi việc xoay khóa cho chủ dự án không chuyên.
*   **Lý do loại:** Rejected by author: quyết định D3 chọn dùng chung khóa kèm thẻ tách miền `PRINTWORK-DEPLOY-MANIFEST/1`.

### Nhóm 3: lựa chọn kỹ thuật của bản nháp

Các mục J đến P do bản nháp đề xuất; chủ dự án duyệt toàn bộ tài liệu này nhưng chưa xác nhận riêng từng mục.

#### Alternative J: Lưu bảng ánh xạ vai trò trong SQLite thay vì tệp `role-mapping.json`

*   **Ưu:** một nơi lưu duy nhất; có giao dịch.
*   **Nhược:** Deployer sẽ phải ghi vào SQLite đang mở của server (nguy cơ khóa ghi, hỏng khi đồng thời); khi khôi phục database từ bản sao lưu, bảng ánh xạ bị quay lui theo ngoài ý muốn.
*   **Lý do loại:** tệp trong thư mục dữ liệu không được script DSM sao lưu (chỉ có bản chép ở `deploy-state/`), và khôi phục database và thay đổi bảng ánh xạ không phụ thuộc vào nhau.

#### Alternative K: Đọc lại vai trò từ AD ở mỗi request thay vì thu hồi phiên khi mã băm đổi

*   **Ưu:** đổi quyền trong AD có hiệu lực ngay, không cần mã băm.
*   **Nhược:** server giải phóng bộ nhớ đệm thông tin xác thực ngay sau đăng nhập (mục 0) và không lưu mật khẩu, nên không có thông tin xác thực để hỏi lại AD ở request sau; muốn làm phải giữ mật khẩu hoặc dựng tài khoản dịch vụ, trái mục Non-Goals; LDAP lỗi sẽ làm cả hệ thống ngừng.
*   **Lý do loại:** loại vì không khả thi nếu không thay đổi lõi xác thực và Non-Goals. Hệ quả được chấp nhận (Q-B): thay đổi trong AD có hiệu lực khi phiên hết hạn hoặc khi bị thu hồi tay; thay đổi bảng ánh xạ thì có hiệu lực ngay nhờ mã băm.

#### Alternative M: Thu hồi phiên bằng tác vụ nền đọc lại tệp mỗi 15 giây, nạp nóng không cần khởi động lại

*   **Ưu:** sửa tay `role-mapping.json` có hiệu lực không cần khởi động lại container; đóng SSE/WebSocket chủ động.
*   **Nhược:** có độ trễ tối đa 15 giây trong đó bản nạp cũ còn dùng được; cần `RwLock` quanh bản nạp và thêm một tác vụ nền; Deployer vốn luôn khởi động lại server khi bảng đổi nên lợi ích không còn.
*   **Lý do loại:** cột mã băm trong `sessions` cộng nạp lúc khởi động đã thu hồi đúng ở mỗi request, đơn giản hơn và không có độ trễ.

#### Alternative N: Dùng `ssh.exe` của Windows thay vì `SSH.NET`

*   **Ưu:** không thêm gói NuGet; dùng đúng thành phần hệ điều hành.
*   **Nhược:** `ssh.exe` không có trên Windows 7; khó truyền mật khẩu qua stdin có kiểm soát; khó kiểm thử bằng đối tượng giả; ghim host key phải tự dựng qua `known_hosts`.
*   **Lý do loại:** loại vì Windows 7 là môi trường bắt buộc (`AGENTS.md` mục 1) và vì cần kiểm thử tự động cho kênh kết nối.

#### Alternative O: Dùng DSM Web API hoặc Task Scheduler thay vì SSH

*   **Ưu:** không cần bật SSH cho tài khoản quản trị; có xác thực của DSM.
*   **Nhược:** không có API công khai cho `synoacltool`, `docker compose` và `sqlite3`; Task Scheduler chỉ chạy tác vụ lên lịch, khó lấy đầu ra tương tác và khó quay lui.
*   **Lý do loại:** loại vì không đủ năng lực cho các thao tác cần thiết; không có trong DSM 7.3 ở dạng công khai.

#### Alternative P: Sao lưu bằng chép tệp SQLite thay vì `sqlite3 .backup`, hoặc thay hẳn script DSM

*   **Ưu:** đơn giản hơn; một cơ chế sao lưu thay hai.
*   **Nhược:** chép tệp khi server đang ghi (WAL) có thể ra bản không nhất quán; thay script DSM làm mất chuỗi Hyper Backup lên Google Drive đang chạy.
*   **Lý do loại:** loại vì rủi ro mất dữ liệu; Deployer dùng `sqlite3 .backup` và bổ sung bên cạnh script DSM, không thay (mục 5b).

## Detailed Implementation Plan (Chi tiết triển khai)

Phạm vi theo `AGENTS.md` mục 4 là **kế hoạch Mức 1** (khác với ba mức xóa dữ liệu của G16) (chạm `auth` AD, schema/migration, cơ chế update/cấu hình deploy NAS và release). Trước khi sửa tệp nào: lưu checkpoint `working` (`task_source`, `design_spec` đã duyệt trong `SITEMAP.md`, `approval`), khảo sát Graphify + Serena trước khi sửa `.rs`/`.cs`, và đóng từng lát cắt bằng `verify.ps1` + review độc lập. Thứ tự thực hiện: **Bước 0** (đăng ký thiết kế đã duyệt vào `docs/designs/SITEMAP.md`, lưu checkpoint `working`), **Lát 0** (spike đóng O1, O2, O4, O5 trên máy thật, không có mã sản phẩm), rồi Lát 1 đến 5. Mỗi lát (và mỗi phần 1a đến 1d của Lát 1) là một đợt commit riêng vào `main`, tự build và qua `verify.ps1`. Thay đổi đầu tiên của Lát 1a là cổng `Require Deployer before release` (mục 22c, DC-8); từ đó cho tới khi Lát 4 đạt, cổng chặn tạo bản phát hành. Lát 5 không phải đợt mã riêng mà là cổng QA bật cờ (mục 37c).

Mã hóa nội dung tệp tuân theo `AGENTS.md` mục 7: mã, comment, tên test, log bằng tiếng Anh; chuỗi giao diện tiếng Việt trong `.resx`.

### Hợp đồng chi tiết (DC-1 đến DC-9)

Các mục này chốt những quyết định mà người triển khai không được tự chọn. Tham chiếu "DC-n" ở các tệp bên dưới trỏ về đây.

**DC-1. `deploy-manifest.json` và chuỗi ký.**
*   Tệp JSON, UTF-8 không BOM: `schema_version` (số, hiện là 1), `version` (SemVer của bản phát hành), `sequence` (số nguyên, `github.run_number`), `min_deployer_version` (`vars.PRINTWORK_MIN_DEPLOYER_VERSION` của workflow nếu có, không thì bằng `version`), `created_utc` (ISO 8601, không tham gia chữ ký), `packages` (mảng, mỗi phần tử có `name`, `size`, `sha256`, và `max_schema_version` chỉ ở gói server), `signature` (base64 chuẩn của chữ ký RSA-SHA256, PKCS#1 v1.5, cùng khóa và cùng cách ký với `release-manifest.json` hiện có: `openssl dgst -sha256 -sign`).
*   Tên gói khớp `[A-Za-z0-9._-]+` (không có `|`, khoảng trắng hay xuống dòng); `sha256` là 64 ký tự hex thường; `size` là số thập phân không có số 0 đứng đầu.
*   Chuỗi ký (ABNF): `payload = "PRINTWORK-DEPLOY-MANIFEST/1" LF "version=" ver LF "sequence=" 1*DIGIT LF "min_deployer_version=" ver LF *( "package=" name "|" size "|" sha256 "|" [maxschema] LF )`; các dòng `package=` sắp theo `name` so sánh ordinal (từng byte UTF-8), `LF` là 0x0A, chuỗi kết thúc bằng đúng một LF sau dòng `package=` cuối cùng. Định nghĩa: `ver` là SemVer có thể có hậu tố tiền phát hành (`1.0.0`, `1.1.0-rc.2`); `name`, `size`, `sha256` như dòng trên; `maxschema` là số thập phân không có số 0 đứng đầu, bỏ trống (giữ dấu `|` cuối dòng) với gói không phải server. Deployer dựng lại chuỗi từ các trường đã phân tích, không kiểm trên JSON thô.
*   Tệp mới: `scripts/release/sign-deploy-manifest.ps1` (tạo `deploy-manifest.json` và ký, chạy trong job `sign-deploy-manifest`), `scripts/release/fixtures/deploy-manifest-vectors.json` (vector dùng chung: đầu vào, chuỗi ký mong đợi, `SHA-256` của chuỗi ký, và `SHA-256` mong đợi; không commit khóa riêng nào để `gitleaks` không chặn), `scripts/tooling/test-deploy-manifest.ps1` (chạy trong `verify.ps1 -Scope Repo`: sinh cặp khóa RSA tạm bằng .NET trong thư mục tạm, chạy script ký với khóa đó, kiểm chữ ký bằng khóa công khai tạm, kiểm chuỗi ký khớp vector, kiểm `max_schema_version` khớp `LATEST_SCHEMA_VERSION`; không cần `openssl` ngoài cái mà script ký đã dùng). Phía C# (`ManifestVerifier`) đọc cùng tệp vector qua `<None Include>` trong `PrintWork.Deployer.Core.Tests.csproj`.

**DC-2. Phiên và cột `role_mapping_hash` (server).**
*   `SessionRecord` thêm trường `role_mapping_hash: Option<String>` với `#[serde(skip_serializing)]` để không lộ qua `GET /api/admin/sessions`. Hai câu SELECT trong `db/sessions.rs` (`get_session_by_token_hash`, `list_sessions`) thêm cột này ở cuối và `map_session_row` đọc theo chỉ số mới.
*   `create_session` nhận thêm tham số `role_mapping_hash: &str`; cập nhật mọi nơi gọi (`routes/system.rs` và các test trong `db/sessions.rs`, `integration_api.rs`).
*   `AuthSession` kiểm theo thứ tự: phiên tồn tại, chưa `revoked_at`, chưa hết hạn, thiết bị khớp (như hiện nay), rồi mới so `role_mapping_hash` với bản đang nạp. Lệch, NULL hoặc chưa nạp được tệp thì gọi `revoke_session_stale_mapping(session_id)` (hàm mới, trả `true` chỉ cho lần gọi thật sự thu hồi nên nhiều yêu cầu đồng thời chỉ ghi một dòng nhật ký, đặt `revoked_at = now`, `revoked_by = "system:role-mapping-change"`, ghi `admin_audit_log` với `actor_username = 'system:role-mapping-change'`, `action_type = 'revoke_session'`, `target_type = 'session'`, `target_id` = id phiên, `network_zone = 'office_lan'` theo quy ước ở mục 2.3, `affected_count = 1`, `created_at` cùng đơn vị thời gian với `revoked_at`), phát `publish_session_revoked` rồi trả `SessionRevoked` (401). Áp cho cả SSE (`/api/events`) vì cùng dùng `AuthSession`.
*   Vai trò không hợp lệ: cột `sessions.role_code` có `CHECK` nên không thể có vai trò lạ trong dữ liệu thật; `map_session_row` giữ `RoleCode::parse(..)` và nếu `None` thì trả lỗi `rusqlite::Error::InvalidColumnType`; `get_session_by_token_hash` đổi riêng lỗi này thành `Ok(None)` (phiên không tồn tại, 401, `tracing::warn!`) và `list_sessions` bỏ qua dòng hỏng kèm `tracing::warn!` (không làm hỏng cả danh sách). Nhánh này chỉ phòng thủ, có test đơn vị bằng `PRAGMA ignore_check_constraints = ON` trong kết nối thử.

**DC-3. Đăng nhập, audit và bộ giới hạn.**
*   Tập mã tính vào bộ giới hạn đăng nhập sau thay đổi: `AdInvalidCredentials | AdAccountLocked` (bỏ `AdOuForbidden`; `ad_role_unmapped` và `ad_role_conflict` không tính). Có test cho từng mã.
*   `resolve_role` chạy trước `ensure_role_allowed`; vai trò `operator` ở `office_lan` vẫn nhận `network_zone_forbidden` như hiện nay.
*   Đăng nhập bị từ chối vì `ad_role_unmapped` hoặc `ad_role_conflict` chỉ ghi nhật ký ứng dụng (`tracing::warn!` kèm `sAMAccountName`, mã lỗi, vùng mạng), không ghi `admin_audit_log` (bảng này dành cho thao tác quản trị và thao tác hệ thống làm đổi dữ liệu; từ chối đăng nhập không đổi dữ liệu nào). Không có hàm `Db` mới cho việc này.

**DC-4. Đọc SID.**
*   `auth.rs` đọc `objectSid` và `tokenGroups` từ cả `SearchEntry.bin_attrs` lẫn `SearchEntry.attrs` (`ldap3` đặt giá trị UTF-8 hợp lệ vào `attrs`; xác minh bằng test dùng SID byte < 0x80 như `S-1-5-32-545`). Hai hàm thuần nằm trong `role_mapping.rs` (không phụ thuộc `ldap3`, test được trên Windows): `sid_values_from_entry(attrs, bin_attrs, name)` hợp giá trị hai bản đồ và `resolve_sids(user_sid, token_groups) -> Result<Vec<Sid>, _>` (hợp `{objectSid} ∪ tokenGroups`; rỗng hoặc có phần tử không phân tích được thì lỗi). Một phần tử `tokenGroups` không phân tích được thì từ chối toàn bộ đăng nhập (`AdUnavailable`), không bỏ qua im lặng.
*   Deployer dò AD bằng `samba-tool` cho danh sách nhóm và người dùng (`samba-tool group list`, `user list`, `group listmembers`) và `ldbsearch -H /var/lib/samba/private/sam.ldb` cho `objectSid` và `tokenGroups`; nếu lệnh nào không có trên DSM thì Lát 0 chọn phương án thay (ví dụ `ldapsearch` từ máy khác hoặc container tạm) và ghi vào `lat0.md`; chưa có phương án thì dừng và sửa thiết kế trước Lát 3. Đầu ra phân tích dạng LDIF. Đường dẫn `sam.ldb` là tham số cấu hình (`sam_ldb_path` trong `settings.json`), mặc định `/var/packages/DirectoryServerForWindowsDomain/var/private/sam.ldb` (giá trị đo trên DS923+ thật ở Lát 0, DSM 7.3), không ghi cứng trong `CommandBuilder`.

**DC-5. Giao diện và lớp (Lát 2 và 3).**
*   `PrintWork.Deployer.Core` định nghĩa: `ISshSession { Task<CommandResult> RunAsync(RemoteCommand cmd, CancellationToken ct); Task UploadAsync(string localPath, string remotePath, CancellationToken ct); Task<string> ReadAllTextAsync(string remotePath, CancellationToken ct); }`; `IRemoteFileSystem { Task<bool> ExistsAsync(string path, CancellationToken ct); Task WriteAtomicAsync(string path, byte[] content, string mode, int ownerUid, int ownerGid, CancellationToken ct); Task<IReadOnlyList<RemoteFileInfo>> ListAsync(string dir, CancellationToken ct); }`; `IPackageSource { Task<IReadOnlyList<ReleaseInfo>> ListVersionsAsync(CancellationToken ct); Task<string> GetManifestJsonAsync(string version, CancellationToken ct); Task<Stream> OpenPackageAsync(string version, string name, CancellationToken ct); }` (`GetManifestJsonAsync` trả văn bản thô để mọi manifest phải đi qua `ManifestVerifier.Verify` trước khi tới bộ lập kế hoạch); `IServerProbe { Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct); Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct); Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct); }`. `RemoteCommand` gồm `Program`, `Args` (mảng, không ghép chuỗi), `Stdin` (bí mật chỉ đi qua đây) và `Elevate` (bool). Khi `Elevate = true`, `SshNetSession` chạy `sudo -S -p '' <Program> <Args>` và gửi mật khẩu quản trị làm dòng đầu của stdin, rồi mới đến `Stdin` của lệnh (`sudo -S` chỉ đọc một dòng); mật khẩu không bao giờ nằm trong tham số. `Elevate` chỉ bật cho lệnh mà Lát 0 xác nhận cần quyền cao (O1). `WriteAtomicAsync` tải lên thư mục tạm trong `${PRINTWORK_HOME}/tmp/` rồi chạy `install -m <mode> -o <uid> -g <gid> <tạm> <đích>` (có `Elevate` nếu cần) và đổi tên nguyên tử, vì SFTP không đặt được chủ sở hữu khác; `CommandResult` gồm `ExitCode`, `Stdout`, `Stderr`. Mọi lỗi trả qua ngoại lệ `DeployerException` có `Code` (enum) và `Phase` (P1 đến P10).
*   `PrintWork.Deployer.Remote` hiện thực: `SshNetSession`, `HostKeyStore`, `JumpTunnel`, adapter (mục 31) và `HttpServerProbe` (`HttpClient`; kết nối qua cổng chuyển tiếp là HTTP thuần tới `127.0.0.1`, nên TLS 1.2 chỉ áp cho `GitHubReleaseSource` và URL công khai, đặt `ServicePointManager.SecurityProtocol = Tls12` trong `App.OnStartup` của Deployer chứ không nhờ static constructor của `ApiClient`; gửi `X-PrintWork-Client-Version` = `version` đang triển khai, `X-PrintWork-Deployment-Id` = `DEPLOYMENT_ID`, `X-PrintWork-Device-Id` = `deployer-canary`). `GitHubReleaseSource` (REST `GET https://api.github.com/repos/<owner>/<repo>/releases`, repo mặc định `advertruongthinh-code/PrintWork` đặt trong `settings.json`, bỏ bản nháp và `-rc` trừ khi tick "hiện bản thử", xử lý `403` do giới hạn 60 lần mỗi giờ bằng thông báo chờ) và `LocalFolderSource` (hiện thực `IPackageSource`, kiểm `SHA-256` khi đọc) cũng nằm ở `Deployer.Remote`, vì `Deployer.Core` không có I/O mạng.
*   Truy cập server từ máy quản trị: ưu tiên chuyển tiếp cổng SSH cục bộ tới `127.0.0.1:8080` trên `DS923+`; vùng mạng gắn theo listener (`main.rs`: `PUBLIC_LISTEN_ADDR` là `office_lan`), không theo header, nên canary đi qua cổng này được tính là `office_lan`. Nếu `AllowTcpForwarding` tắt (O1) thì dùng `SshCurlServerProbe` (hiện thực `IServerProbe`): chạy `curl` (có `Elevate` nếu cần) trên `DS923+` qua phiên SSH tới `127.0.0.1:8080`, nội dung đăng nhập (kể cả mật khẩu) đưa qua stdin (`curl --data-binary @-`; nếu cùng lúc cần `sudo` thì `curl` không cần `Elevate` vì `curl` tới `127.0.0.1` không đòi quyền cao), không qua tham số dòng lệnh; nếu `curl` cũng không có trên DSM thì P7 canary và P9 chạy trong container tạm của image PrintWork (có `curl`): `docker run --rm -i --network host --entrypoint curl printwork-server:<ver> ...`. Phương án nào được dùng là kết quả của Lát 0. Canary chỉ dùng tài khoản vai trò `manager` hoặc `coordinator` (`operator` bị chặn ở `office_lan`).

**DC-6. Hằng số và lược đồ vận hành.**

| Mục | Giá trị |
| --- | --- |
| Khóa triển khai | `/var/lock/printwork-deployer.lock` dùng chung trên NAS vì tên container Docker không phụ thuộc `PRINTWORK_HOME`. Tệp JSON gồm `host`, `user`, `pid`, `started_utc`, `expires_utc`. Dùng thời gian NAS, TTL 30 phút, gia hạn giữa các giai đoạn và mỗi 5 phút trong P4. Mỗi lần ghi hoặc gỡ giữ `flock` trên tệp bảo vệ, đối chiếu SHA-256 của bản đã đọc rồi mới thay đổi nguyên tử. `pid` chỉ nhận diện lượt giữ khóa cùng host, user và thời điểm bắt đầu |
| Nhật ký trên NAS | `${PRINTWORK_HOME}/deploy-state/deploy.log` (không chứa bí mật) |
| Nhật ký trên máy quản trị | `%LOCALAPPDATA%\PrintWork\Deployer\logs\deployer-<yyyyMMdd>.log` |
| Host key đã ghim | `%LOCALAPPDATA%\PrintWork\Deployer\known_hosts.json`: mảng `{host, port, algorithm, sha256_fingerprint, pinned_utc}` |
| `sequence` đã thấy | `%LOCALAPPDATA%\PrintWork\Deployer\state.json`: `last_sequence` và `last_payload_sha256` (SHA-256 của chuỗi ký, DC-1) |
| Thư mục sao lưu cấu hình | `${PRINTWORK_HOME}/deploy-state/<yyyyMMddTHHmmssZ>/` |
| Bản chụp ACL | `${PRINTWORK_HOME}/backup/acl/<yyyyMMddTHHmmssZ>-<thư mục>.txt` |
| Tệp SQLite | `${PRINTWORK_HOME}/data/printwork.db` (cùng `-wal`, `-shm`) |
| Cờ ẩn nút Lát 5 | `enable_high_risk_features` (boolean, mặc định `false`) trong `%LOCALAPPDATA%\PrintWork\Deployer\settings.json`; do chủ dự án tự sửa tay (hoặc qua ô tick ở tab `Nâng cao`) sau khi E2E-3 và E2E-5 đạt; bản phát hành luôn mặc định `false` |
| Xác nhận ma trận quyền | `${PRINTWORK_HOME}/deploy-state/permission-matrix-confirmed.json` (hash ma trận và thời điểm xác nhận); không nằm trong `role-mapping.json` để không đổi lược đồ của nó |
| Token Cloudflare | giữ trong `.env` (`CLOUDFLARE_TUNNEL_TOKEN`, như compose hiện tại), `.env` quyền `0600`; không ghi vào `/secrets` |
| `trusted-endpoints.json` mẫu | Deployer chỉ xuất tệp (vào `%LOCALAPPDATA%\PrintWork\Deployer\export\trusted-endpoints.json`) để quản trị tự chép tới `%ProgramData%\PrintWork\` trên máy trạm. Mỗi vùng có URL: `id` = `office-lan`, `workshop-lan`, `external-internet`; `label` tiếng Việt; `origin` = URL HTTPS (đường dẫn `/`); `expected_dns_name` = host của URL, riêng URL là địa chỉ IP thì lấy tên chứng chỉ của đúng địa chỉ đó trong danh mục client đang phát hành (địa chỉ IP không có trong danh mục ấy thì không xuất tệp và báo quản trị viên nhập tên ghi trên chứng chỉ thay cho địa chỉ số); `expected_deployment_id` = `DEPLOYMENT_ID`; `pins` = dấu của đúng địa chỉ đó trong danh mục client đang phát hành, địa chỉ khác để mảng rỗng (`tofu-pins.json` trên máy trạm không còn tính cho địa chỉ trong danh mục, nên máy chủ LAN khác dùng chứng chỉ tự ký phải được quản trị viên khai dấu vào đây trước khi chép tệp); `catalog_version` = ngày phát hành dạng số `YYYYMMDD` (lớn hơn mọi bản nhúng, vì `RouteSelector.cs` chỉ nhận danh mục máy khi `catalog_version` lớn hơn bản nhúng). Test `ConfigGenerator` nạp tệp bằng chính `TrustedEndpointCatalog.Parse` |
| `krb5.conf` mẫu | `[libdefaults] default_realm = <AD_REALM>`, `[realms] <AD_REALM> = { kdc = <AD_DC_HOST> }`, `[domain_realm]` ánh xạ `.<domain>` và `<domain>`; sinh từ tab `Nâng cao` |

**DC-7. Giao diện chung bộ màu với Desktop.**
*   `Light.xaml` và `Dark.xaml` không có `clr-namespace` hay tham chiếu tới `PrintWork.Desktop`, nên liên kết (`<Page Include=... Link=...>`) được. `BaseStyles.xaml` thì không (phụ thuộc `PrintWork.Desktop.Controls`) nên không liên kết; Deployer có `Themes/DeployerStyles.xaml` riêng (Create) chỉ chứa kiểu cần dùng, dùng `DynamicResource` tới các khóa màu của `Light.xaml`/`Dark.xaml`.
*   `ThemeManager.cs` của Desktop ghi cứng URI `/PrintWork.Desktop;component/...` nên không liên kết; Deployer có `Themes/DeployerThemeManager.cs` (Create) dùng `ThemePolicy` và `ThemeMode` từ `PrintWork.Core` và URI `/PrintWork.Deployer;component/Themes/...`. Vì vậy `PrintWork.Deployer.Core` và `PrintWork.Deployer` tham chiếu **cả dự án** `PrintWork.Core` (bỏ liên kết lẻ `TrustedUpdateKeys.cs`). Không sửa tệp Desktop nào; `verify.ps1` vẫn kiểm tương phản `Light.xaml`/`Dark.xaml` cho cả hai ứng dụng.

**DC-8. Luồng artifact của `release.yml`.**
*   **Lát 1c (không có gói Deployer):** job `sign-deploy-manifest` (`windows-latest`, cùng `pwsh` và `openssl` như bước ký client) tải `server-artifact` và `client-artifact`, chạy `scripts/release/sign-deploy-manifest.ps1` (chỉ liệt kê các gói có trong `dist/`), tự kiểm với khóa công khai ghim, rồi upload `deploy-artifact` gồm `deploy-manifest.json`. `publish-release` thêm `needs`, bước `download-artifact` cho `deploy-artifact` và `deploy-manifest.json` vào `expected_assets`. Chưa có gói Deployer ở lát này nên `expected_assets` chưa chứa nó.
*   **Lát 4 (thêm gói Deployer):** `build-windows-installer` dựng `PrintWork.Deployer` từ `client/src/PrintWork.Deployer/bin/Release/net48`, đóng `dist/PrintWork-Deployer-<ver>-x64.zip` và `.sha256` **trước** bước ký client, thêm hai mẫu này vào `path:` của bước upload `client-artifact`, và thêm hai tệp này vào `expected_assets` (mục 37b). Từ đó `sign-deploy-manifest` tự đưa gói vào manifest.
*   **Quy tắc chạy lại:** `sequence` = `github.run_number` nên chạy lại cùng một run giữ nguyên `sequence`. Deployer từ chối `sequence` thấp hơn `last_sequence`; bằng nhau thì chấp nhận khi `last_payload_sha256` giống (chạy lại cùng nội dung), khác thì từ chối. Không có ngoại lệ xác nhận tay.
*   **Cổng bảo vệ** `Require Deployer before release` (bước đầu tiên của job `publish-release`, trước `gh release create`; là thay đổi đầu tiên của Lát 1a): thất bại khi tồn tại `server/src/role_mapping.rs` mà `dist/` không có `PrintWork-Deployer-<ver>-x64.zip`. Cổng tự mở khi bước đóng gói của Lát 4 chạy và sinh ra gói, không cần sửa cổng. Mục đích: không phát hành server khóa đăng nhập khi chưa có công cụ ghi `role-mapping.json` (D1).

**DC-9. Bộ công cụ kiểm tra của repo.**
*   `scripts/tooling/verify.ps1` (Modify): thêm bước chạy `PrintWork.Deployer.InteractiveAudit.exe` (đường dẫn `client/tests/PrintWork.Deployer.InteractiveAudit/bin/Release/net48/`) sau bước audit hiện có, và (ở Lát 4) thêm điều kiện cho Deployer vào nhánh `.sln` của `verify.ps1` để `dotnet test` chạy hai dự án test Deployer; các dòng chạy `test-compose-config.ps1` (`-Scope Server`, Lát 1b) và `test-deploy-manifest.ps1` (`-Scope Repo`, Lát 1c) được thêm cùng lát với script tương ứng, không đợi Lát 4.
*   `scripts/tooling/ui-smoke.ps1` (Modify): thêm lượt chạy `PrintWork.Deployer.exe --ui-smoke` với danh sách ảnh riêng (`deployer-w1` đến `deployer-w4`, `deployer-advanced`, `deployer-data`, `deployer-danger-dialog`, `deployer-hostkey-dialog`, mỗi ảnh Light và Dark) và ghi `.dev/runs/latest/deployer-ui-smoke-stamp.json` (trường `deployerFingerprint`), tệp riêng để không ghi đè `ui-smoke-stamp.json` của Desktop.
*   `scripts/tooling/compute-fingerprints.ps1` (Modify): thêm `Get-PrintWorkDeployerFingerprint` băm `client\src\PrintWork.Deployer`; `.agents/hooks/stop-quality-gate.ps1` (Modify) áp cổng "nạp skill UI và đọc PNG mới" cho đường dẫn Deployer bằng `deployer-ui-smoke-stamp.json`; `Get-PrintWorkSensitiveZone` (cũng ở `compute-fingerprints.ps1:219`) thêm `client/src/PrintWork.Deployer*` và `scripts/release/` vào vùng nhạy cảm; `.agents/hooks/pre-tool-guard.ps1` và các tệp `hooks.json`, `settings.json` không đổi; `verify.ps1` có test fixture cho nhánh mới.

### Danh sách tệp cần tạo hoặc sửa (Target Files)

#### Lát 0: spike trên máy thật (không có mã sản phẩm)

**0. Đóng O1, O2, O4, O5 (kết quả ghi vào `.dev/runs/<timestamp>/lat0.md`, không đưa dữ liệu thật lên GitHub)**
*   **Proposed Changes:** chủ dự án (hoặc người được chủ dự án giao) chạy trên `DS923+` thật, ghi kết quả vào `.dev/runs/<timestamp>/lat0.md`: (O2) hai phép đo: `ldbsearch` đọc `tokenGroups` của một tài khoản có nhóm lồng nhau trên `sam.ldb`, và **đường thật của server**: `kinit` bằng tài khoản đó rồi `ldapsearch -Y GSSAPI -s base -b <DN người dùng> tokenGroups` (hoặc chạy trực tiếp phần mã `auth.rs` khi đã có); đạt khi cả hai trả đủ SID nhóm lồng và nhóm chính; không đạt thì Lát 1 dùng tra cứu chuỗi nhóm: tìm trong miền với bộ lọc `(&(objectClass=group)(member:1.2.840.113556.1.4.1941:=<DN người dùng đã thoát ký tự>))`, thuộc tính `objectSid`, base DN của miền, và mục 2.1 được sửa trước khi viết mã; (O5) ghi SID miền, so sau một lần khôi phục AD thử nếu có; (O1) `which samba-tool ldbsearch ldapsearch synoacltool sqlite3 docker curl`, quyền `docker` và các lệnh khác (cần `sudo` không, để đặt cờ `Elevate`), đường dẫn `sam.ldb`, `AllowTcpForwarding` của sshd, thử chuyển tiếp cổng tới `127.0.0.1:8080` và gọi `/api/health` qua cổng đó (hoặc `curl` trên NAS nếu chuyển tiếp tắt); (O4) tạo thư mục thử trong `SanXuat`, đổi ACL, xem `DS918+` có đổi theo không; (phép thử P4) tạo `XuatFile/.pw-probe` và `SanXuat/.pw-probe`, xác nhận Dropzone, khay và đồng bộ bỏ qua tên bắt đầu bằng `.`, và `cp --reflink=always` giữa hai thư mục thành công bằng `PRINTWORK_UID`; (SSH.NET) chọn bản ổn định mới nhất hỗ trợ `net462`, chạy `dotnet list package --vulnerable --include-transitive` (như bước audit NuGet của `release.yml`) ra sạch, và chạy thử một phiên SSH trên Windows 7 SP1 x64; ghi phiên bản đã chọn. Thu mẫu đầu ra thật (đã xóa dữ liệu thật) làm `Fixtures/` cho Lát 2 và 3 (Lát 2 dựng mẫu tay trước, Lát 3 thay bằng mẫu thật). E2E-1 chạy lại bằng mã thật sau Lát 1 (kết quả Lát 0 chỉ chứng minh dữ liệu AD, không chứng minh mã server).

#### Lát 1: server, triển khai và phát hành (chia 1a đến 1d, mỗi phần tự build và qua `verify.ps1`)

*   **1a:** mục 1 đến 12 (server: xác thực, phiên, migration, test). **1b:** mục 13 đến 15 (compose, `.env.example`) và dòng chạy `test-compose-config.ps1` trong `verify.ps1 -Scope Server`. **1c:** mục 22a, 22b (ký manifest). **1d:** mục 16 đến 20 (chuỗi lỗi client, tài liệu). Mục 22c (cổng phát hành) là thay đổi đầu tiên của 1a; mục 21 (SITEMAP) là Bước 0; mục 38 và 39 thuộc cuối Lát 4.


**1. `server/src/role_mapping.rs` (Create)**
*   **Type / Scope:** module Rust thuần (không I/O ngoài đọc tệp).
*   **Proposed Changes:** newtype `Sid` (kiểm cú pháp `S-1-5-...`, chuyển từ `objectSid` nhị phân sang chuỗi); `RoleMapping` (phân tích `role-mapping.json`, từ chối `schema_version` lạ, SID trùng, vai trò lạ, bảng không có `manager`); hàm `resolve_role(&RoleMapping, &[Sid]) -> Result<RoleCode, RoleResolution>` với 3 kết quả `Unmapped`, `Conflict`, một vai trò; hàm `canonical_hash` theo quy tắc ở mục 2.2 (SHA-256 trên dạng chuẩn hóa, bỏ `updated_utc` và `display_name_snapshot`); `RoleMappingStore` giữ bản bất biến nạp một lần lúc khởi động (`Arc`, không thêm crate) và trả trạng thái `loaded`, `entries`, `hash`. Không dùng `unwrap()`/`expect()`. Test đơn vị ngay trong tệp, gồm bộ test vector dùng chung với `RoleMappingValidator` của Deployer (đặt trong `server/tests/fixtures/role_mapping_vectors.json`: mảng `{name, entries[], sids[], expected: "role"|"unmapped"|"conflict", canonical_hash}`; Deployer.Core.Tests đọc lại qua `<None Include>`). Sắp xếp theo `sid` là so sánh ordinal theo byte (C# dùng `StringComparer.Ordinal`) và vector có `canonical_hash` để bắt lệch giữa hai bên. Thêm hàm `RoleMapping::from_json_str` và `RoleMappingStore::from_mapping`/`empty` cho test. Lược đồ bắt đầu từ `schema_version = 1`, parser dùng `deny_unknown_fields`.

**2. `server/src/lib.rs` (Modify)**
*   **Proposed Changes:** khai báo `pub mod role_mapping;`.

**3. `server/src/auth.rs` (Modify)**
*   **Proposed Changes:** `AdUser` thay trường `role_code` bằng `sids: Vec<Sid>` (giữ `username`, `display_name`). Trong `authenticate_blocking`: yêu cầu thêm `objectSid`; sau khi tìm thấy mục, chạy truy vấn phạm vi `base` trên DN của chính người dùng đọc `tokenGroups`; đọc theo DC-4 (cả `attrs` lẫn `bin_attrs`); gộp `{objectSid} ∪ tokenGroups`. `tokenGroups` rỗng, thiếu, hoặc có phần tử không phân tích được thì trả `AdUnavailable` (fail-closed). Bỏ gọi `role_for_dn` và nhánh lỗi `AdOuForbidden`; "không tìm thấy mục AD" trả `AdRoleUnmapped`. Lỗi đọc thuộc tính hoặc LDAP lỗi giữ nguyên là `AdUnavailable`.

**4. `server/src/domain.rs` (Modify)**
*   **Proposed Changes:** gỡ `role_for_dn`, `split_dn_components`, `unescape_dn_value` (chỉ `role_for_dn` gọi chúng; để lại sẽ thành `dead_code` và `clippy -D warnings` chặn) và các test `first_ou_in_ad_dn_maps_roles` liên quan; giữ `RoleCode`. `auth.rs` bỏ `use crate::domain::RoleCode` nếu không còn dùng.

**5. `server/src/error.rs` (Modify)**
*   **Proposed Changes:** thêm `AdRoleUnmapped` (`ad_role_unmapped`) và `AdRoleConflict` (`ad_role_conflict`), cả hai trả `403`; gỡ `AdOuForbidden` (các nhánh ở `error.rs` cho mã, trạng thái HTTP và chuỗi); `ErrorCode::ALL` đổi từ `[Self; 35]` thành `[Self; 36]` (gỡ 1, thêm 2); cập nhật test liệt kê mã lỗi.

**6. `server/src/routes/system.rs` (Modify)**
*   **Proposed Changes:** ở handler đăng nhập, sau `authenticate`, gọi `resolve_role` (trước `ensure_role_allowed`) với bản `RoleMappingStore` đang nạp; ánh xạ kết quả sang hai mã lỗi mới; ghi `role_mapping_hash` đang nạp vào phiên mới (`resolve_role` và mã băm lấy từ cùng một bản nạp); tập mã tính vào bộ giới hạn đăng nhập và cách ghi nhật ký theo DC-3. `health` nhận thêm `NetworkZone` từ middleware và trả `role_mapping: { loaded: bool, entries: [số], hash_prefix }`: mọi vùng mạng thấy `loaded`; `entries` (số lượng mục, không lộ SID) và `hash_prefix` chỉ khi vùng là `OfficeLan` (mục 2.6 của Technical Plan).

**7. `server/src/routes/mod.rs` (Modify)**
*   **Proposed Changes:** `AppState` thêm `role_mapping: Arc<RoleMappingStore>`; `AuthSession` kiểm `role_mapping_hash` theo thứ tự và hành vi ở DC-2 (lệch, NULL, hoặc chưa nạp được tệp thì thu hồi, phát `SessionRevoked` và trả 401); `resolve_role` và mã băm ghi vào phiên lấy từ cùng một bản nạp (có test).

**8. `server/src/config.rs` (Modify)**
*   **Proposed Changes:** thêm `role_mapping_file` (đọc `ROLE_MAPPING_FILE`, mặc định `<DATA_DIR>/role-mapping.json`); cập nhật test cấu hình.

**9. `server/src/main.rs` (Modify)**
*   **Proposed Changes:** tạo `RoleMappingStore` một lần khi khởi động (thiếu hoặc hỏng tệp không làm server dừng, theo D1, phương án A; mọi đăng nhập bị từ chối và `/api/health` trả `role_mapping.loaded = false`). Không có tác vụ nền (mục 2.3 của Technical Plan); thu hồi khi khôi phục do Deployer chạy bằng `sqlite3` (mục 11a).

**10. `server/migrations/0006_sessions_role_mapping_hash.sql` (Create)**
*   **Proposed Changes:** nội dung `BEGIN; ALTER TABLE sessions ADD COLUMN role_mapping_hash TEXT; PRAGMA user_version = 6; COMMIT;` (theo mẫu `0005_network_zone.sql`), dùng LF (`verify.ps1` chặn CRLF). Chỉ thêm cột, nên image cũ vẫn mở được SQLite `user_version = 6`.

**11. `server/src/db/mod.rs` (Modify)**
*   **Proposed Changes:** thêm hằng `include_str!("../../migrations/0006_sessions_role_mapping_hash.sql")` và nhánh `if version < 6` chạy `execute_batch` (theo mẫu các migration cũ); sửa hai assert `assert_eq!(v_after, 5)` (các test migration v1 sang v2 và v2 sang v3) thành `6`; thêm test `v5_to_v6_migration`. Quy tắc CI tính `max_schema_version`: lấy số lớn nhất khớp `PRAGMA user_version = (\d+);` trong `server/migrations/*.sql`; thêm `pub const LATEST_SCHEMA_VERSION: i64 = 6;` ở `db/mod.rs` (dùng trong nhánh migration cuối và trong test `v5_to_v6_migration` kiểm `user_version` bằng hằng này); `scripts/tooling/test-deploy-manifest.ps1` so số lớn nhất ở trên với giá trị hằng, phân tích bằng regex `LATEST_SCHEMA_VERSION: i64 = (\d+)`.

**11a. `server/src/db/sessions.rs` (Modify)**
*   **Proposed Changes:** theo DC-2: `SessionRecord.role_mapping_hash` (`skip_serializing`), cập nhật hai câu SELECT và `map_session_row`, `create_session` nhận mã băm, hàm mới `revoke_session_stale_mapping`; `map_session_row` giữ `RoleCode::parse` và trả lỗi cột khi vai trò không hợp lệ (nhánh phòng thủ, có test bằng `PRAGMA ignore_check_constraints`). Thu hồi hàng loạt khi khôi phục **không** là hàm Rust: Deployer chạy `sqlite3 <db> "UPDATE sessions SET revoked_at = <now_ms>, revoked_by = 'system:restore' WHERE revoked_at IS NULL"` ngay sau khi thay SQLite và trước khi khởi động container, bằng `docker run --rm --entrypoint sqlite3` (container đã dừng, không dùng `sqlite3` của DSM). Một lần gọi `sqlite3` chạy script `BEGIN; INSERT INTO admin_audit_log (created_at, actor_username, action_type, target_type, target_id, network_zone, affected_count) SELECT <now_ms>, 'system:restore', 'restore', 'sessions', 'all', 'office_lan', COUNT(*) FROM sessions WHERE revoked_at IS NULL; UPDATE sessions SET revoked_at = <now_ms>, revoked_by = 'system:restore' WHERE revoked_at IS NULL; COMMIT;` (INSERT trước UPDATE để đếm đúng). Test nằm ở `RestorePlannerTests` (kiểm câu lệnh sinh ra và chạy nó trên một SQLite thử), không ở `db/sessions.rs`. Mục 9 và 2.3 sửa tương ứng.

**12. `server/tests/integration_api.rs` (Modify)**
*   **Proposed Changes:** `MockAdAuth` (khai báo kiểu và `default_users` ở dòng 48 đến 99, và `authenticate` ở dòng 101 đến 129) trả danh tính có SID thay cho `role_code`; hai chỗ dựng `AppState` (dòng 431 và 3029) nhận `RoleMappingStore` dựng bằng `from_mapping` hoặc `empty`; mô phỏng "khởi động lại với tệp khác" bằng cách dựng `AppState` mới trên cùng SQLite. Mỗi test sau là một hàm riêng, tên tiếng Anh:
    *   `login_succeeds_by_user_sid`, `login_succeeds_by_group_sid`; test hàm thuần ở `role_mapping.rs` (không qua mock): `resolve_sids_rejects_empty_token_groups`, `resolve_sids_rejects_unparsable_element`, `sid_values_read_from_attrs_and_bin_attrs` (kể cả SID có byte < 0x80 như `S-1-5-32-545`);
    *   `login_rejected_ad_role_unmapped`, `login_rejected_ad_role_conflict`; hai mã này không tính vào bộ giới hạn đăng nhập, còn `AdInvalidCredentials` và `AdAccountLocked` thì tính;
    *   `login_rejected_when_mapping_file_missing_but_health_ok` (`/api/health` vẫn 200 với `loaded = false`);
    *   `session_revoked_when_mapping_hash_changes` (request kế tiếp sau khi dựng lại `AppState` với tệp khác nhận 401 `SessionRevoked`), `session_kept_when_mapping_hash_same`, `session_with_null_hash_revoked_once`;
    *   `role_mapping_store_resolve_returns_role_and_hash_together` (một lần gọi trả cặp `(vai trò, mã băm)` nên không thể lệch bản nạp), `admin_sessions_list_hides_role_mapping_hash` (`skip_serializing`);
    *   `health_entries_hidden_outside_office_lan`;
    *   `operator_still_forbidden_on_office_lan_after_mapping`.
    Test vai trò không hợp lệ (DC-2) nằm ở `db/sessions.rs`; test thu hồi sau khôi phục nằm ở `RestorePlannerTests` (mục 28).

**13. `deploy/docker-compose.yml` (Modify)**
*   **Proposed Changes:** theo từng dòng hiện có: (a) `printwork-server`: `extra_hosts` thành `${AD_DC_HOST:-NAS.adver-tt.local}:${AD_DC_IP:-127.0.0.1}`; `/volume1:/mnt/volume1` thành `${NAS_VOLUME_ROOT:-/volume1}:/mnt/volume1`; mọi `/volume1/Setup/PrintWork/...` thành `${PRINTWORK_HOME:-/volume1/Setup/PrintWork}/...` (data, backup, updates, secrets, config, thumbs_cache). Server **không** có mount riêng `XuatFile`/`SanXuat`; nó đọc hai thư mục qua gốc volume và biến `DROPZONE_DIR`, `SANXUAT_DIR` (đường dẫn container) trong `.env`. (b) `printwork-thumbs`: `environment` `DROPZONE_DIR` và `SANXUAT_DIR` thành `${DROPZONE_DIR:-/mnt/volume1/XuatFile}` và `${SANXUAT_DIR:-/mnt/volume1/SanXuat}`; mount `/volume1/XuatFile:/mnt/volume1/XuatFile:ro` thành `${XUATFILE_HOST_DIR:-/volume1/XuatFile}:${DROPZONE_DIR:-/mnt/volume1/XuatFile}:ro`, tương tự `SanXuat` với `${SANXUAT_HOST_DIR:-/volume1/SanXuat}`. (c) Thêm `${PRINTWORK_HOME}/deploy-state` **không** mount vào container. Mặc định giữ hành vi hiện tại; Deployer sinh `DROPZONE_DIR` và `SANXUAT_DIR` theo công thức ở mục 2.4.

**14. `deploy/docker-compose.production.yml` (không đổi)**
*   **Proposed Changes:** không sửa (chỉ có biến môi trường của `printwork-server`, không có đường dẫn). Kiểm lại bằng `docker compose -f deploy/docker-compose.yml -f deploy/docker-compose.production.yml config --quiet` với giá trị mặc định và với giá trị tùy biến (`NAS_VOLUME_ROOT=/volume2`, `AD_DC_HOST` khác); hai lệnh này nằm trong `scripts/tooling/test-compose-config.ps1` (Create, chạy trong `verify.ps1 -Scope Server`, bỏ qua khi không có `docker`); script tạo thư mục tạm, chép `deploy/.env.example` thành `.env` ở đó, điền giá trị giả cho các biến bắt buộc (`APP_VERSION`, `PRINTWORK_UID`, `PRINTWORK_GID`, `DEPLOYMENT_ID` và hai biến Tailscale của overlay production), rồi chạy `docker compose` trong thư mục đó.

**15. `deploy/.env.example` (Modify)**
*   **Proposed Changes:** thêm `NAS_VOLUME_ROOT`, `PRINTWORK_HOME`, `XUATFILE_HOST_DIR`, `SANXUAT_HOST_DIR`, `AD_DC_HOST`, `AD_DC_IP`, `ROLE_MAPPING_FILE` (mặc định `/data/role-mapping.json`, có chú thích); đổi ví dụ `APP_VERSION` thành `1.1.0` (phiên bản MINOR kế tiếp dự kiến; `VERSION` thật do lần phát hành quyết định); chú thích `MIN_SUPPORTED_VERSION` chỉ là dự phòng khi manifest không đọc được.

**16. `client/src/PrintWork.Core/Contracts/ApiModels.cs` (Modify)**
*   **Proposed Changes:** thay `ad_ou_forbidden` bằng `ad_role_unmapped` và `ad_role_conflict` trong danh sách mã lỗi đã biết.

**17. `client/src/PrintWork.Core/Contracts/ApiModels.cs` (đã ở mục 16) và `client/src/PrintWork.Desktop/Resources/Strings.resx` (Modify)**
*   **Proposed Changes:** `LocalizationKeys.cs` không cần sửa (khóa lỗi dựng động `"Err_" + code`, `GetAllKeys` lặp `ServerCodes.ErrorCodes`). Trong `Strings.resx`: thêm `Err_ad_role_unmapped` ("Tài khoản chưa được gán vai trò trong PrintWork. Liên hệ quản trị.") và `Err_ad_role_conflict` ("Tài khoản bị gán nhiều vai trò. Liên hệ quản trị."), gỡ `Err_ad_ou_forbidden` (dòng 94).

**18. `client/tests/PrintWork.Core.Tests/LocalizationContractTests.cs` (Modify)**
*   **Proposed Changes:** đổi `Assert.Equal(35, ServerCodes.ErrorCodes.Count)` (dòng 72) thành 36; không có test nào chứa `ad_ou_forbidden` nên không gỡ gì ở test; vòng kiểm khóa mồ côi ở dòng 165 đến 168 sẽ thất bại nếu quên xóa khóa `Err_ad_ou_forbidden` trong `Strings.resx` (mục 17). Test "mọi mã lỗi có chuỗi" (`All_Closed_Server_Codes_Have_Translations`) đã có, không thêm.

**19. `docs/domain.md` (Modify)**
*   **Proposed Changes:** thay mục xác thực: vai trò theo `objectSid` từ `role-mapping.json`, cấm xung đột, hai mã lỗi mới, thu hồi phiên khi mã băm đổi; sửa dòng 15 cho khớp code (vai trò cố định theo phiên tới khi hết hạn hoặc bị thu hồi, O3) và dòng 87 (hàng đợi lệnh chưa gửi nằm trên máy xưởng, không phải phía server); ví dụ `role-mapping.json` cùng cách lấy SID bằng `samba-tool` để chủ dự án tạo tay khi chưa có Deployer; ghi chú quy ước audit `system:` ở vùng `office_lan`; thêm mô tả Deployer, sao lưu có nhãn phiên bản (tiền tố `printwork-db-`, phối hợp với script DSM giữ 14 bản), khôi phục, xóa 3 mức; cập nhật bảng "Hạ tầng" (thêm Deployer và dòng sao lưu cấu hình `deploy-state/`).

**20. `docs/designs/printwork-v1-rebuild.md` và các living spec khác (Modify)**
*   **Proposed Changes:** `printwork-v1-rebuild.md` dòng 493 (`ad_ou_forbidden`) và các đoạn mô tả phân vai trò theo OU (dòng 14 đến 16, 156, 774, 816); `AGENTS.md` dòng 7 ("3 vai trò phân theo OU đầu tiên" sang "phân theo SID trong `role-mapping.json`"; chỉ sau khi chủ dự án duyệt, cùng mục 39); `PRODUCT.md` dòng 11 đến 13; `docs/designs/printwork-v1x-ux-overhaul.md` dòng 580. Tệp `lenh-san-xuat-va-bao-cao.md` đã superseded nên bỏ qua.

**21. `docs/designs/SITEMAP.md` (Modify, Bước 0)**
*   **Proposed Changes:** tệp thiết kế này đã tồn tại ở `docs/designs/`; việc cần làm là đăng ký nó là `approved` trong `SITEMAP.md` sau khi chủ dự án duyệt. Đây là Bước 0, trước mọi lát, vì `pre-tool-guard.ps1` chặn sửa vùng nhạy cảm (ví dụ `server/src/auth.rs`) khi thiếu `design_spec` đã duyệt. Cùng lúc lưu checkpoint `working` (`task_source`, `design_spec`, `approval`).

**22. `.github/workflows/release.yml`, `scripts/release/sign-deploy-manifest.ps1`, `scripts/release/fixtures/deploy-manifest-vectors.json`, `scripts/tooling/test-deploy-manifest.ps1`, `scripts/tooling/verify.ps1` (Modify / Create)**
*   **Proposed Changes:** chia theo lát (DC-8). **22c (Lát 1a, thay đổi đầu tiên):** bước `Require Deployer before release` trong `publish-release`. **22a và 22b (Lát 1c):** job `sign-deploy-manifest` chạy `sign-deploy-manifest.ps1` (DC-1), tự kiểm chữ ký với khóa công khai ghim, upload `deploy-artifact`; khóa `PRINTWORK_SIGNING_PRIVATE_KEY` chỉ nạp ở bước ký; `publish-release` thêm `needs`, bước `download-artifact` và `deploy-manifest.json` vào `expected_assets`; `verify.ps1` thêm dòng chạy `test-deploy-manifest.ps1` trong `-Scope Repo`. Gói Deployer và hai tệp của nó trong `expected_assets` chỉ thêm ở Lát 4 (mục 37b). Không đổi `release-manifest.json` và bước ký client hiện có.

**23. `.github/release-checklist.md` (Modify, Lát 4)**
*   **Proposed Changes:** các bước triển khai DS923+/DS918+ chuyển sang dùng Deployer, giữ danh sách thủ công làm đường dự phòng khi Deployer lỗi; ở dòng 39 đổi "giữ SQLite v5" thành "giữ SQLite v6 (migration `0006` chỉ thêm cột, image Wave 7 mở được)" và giữ nguyên dòng 40 ("bản sao SQLite v4", là bản sao trước Wave 7); đọc lại cả hai dòng trong ngữ cảnh checklist trước khi sửa. Cho tới khi Lát 4 đạt, checklist thủ công vẫn là đường chính và không phát hành (DC-8).

#### Lát 2: `PrintWork.Deployer.Core` (thư viện thuần, không mạng)

**24. `client/src/PrintWork.Deployer.Core/PrintWork.Deployer.Core.csproj` (Create)**
*   **Proposed Changes:** `net48`; `Nullable` và `TreatWarningsAsErrors` đến từ `Directory.Build.props`; `ProjectReference` tới `PrintWork.Core` (lấy `TrustedUpdateKeys`, `ThemePolicy`; bỏ liên kết lẻ một tệp); `System.Text.Json` cùng phiên bản như `PrintWork.Core` (8.0.5); `CommunityToolkit.Mvvm` 8.4.2 cho ViewModel (cùng phiên bản `PrintWork.Core.csproj`).

**25. Thư mục `client/src/PrintWork.Deployer.Core/Contracts/` (Create: `DeployManifest.cs`, `RoleMappingFile.cs`, `BackupDescriptor.cs`, `DeployOptions.cs`, `PermissionStandard.cs`, `DeployerException.cs` (kèm enum `DeployerErrorCode` và `DeployPhase`), `RemoteCommand.cs`, `CommandResult.cs`, `NetworkZone.cs`, `HealthSnapshot.cs`, `CanaryResult.cs`, `CanaryAccount.cs`, `UpdateProbeResult.cs`, `RemoteFileInfo.cs`, `ReleaseInfo.cs`, `DeployerSettings.cs`, `DeployerState.cs`)**
*   **Proposed Changes:** `DeployManifest.cs` (kèm dựng lại chuỗi chuẩn từ các trường đã phân tích để kiểm chữ ký, `sequence`, `min_deployer_version`), `RoleMappingFile.cs` (khớp lược đồ phía server), `BackupDescriptor.cs` (các trường mục 5b), `DeployOptions.cs` (chế độ, đường dẫn, ô tick giữ ngưỡng), `PermissionStandard.cs` (ma trận quyền chuẩn lấy từ `docs/domain.md`, mục 3 của Technical Plan).

**26. Thư mục `client/src/PrintWork.Deployer.Core/Services/` (Create: `LanGuard.cs`, `ManifestVerifier.cs`, `VersionPolicy.cs`, `RoleMappingValidator.cs`, `PermissionEvaluator.cs`, `ConfigGenerator.cs`, `BackupCatalog.cs`, `DeletePlanner.cs`, `RestorePlanner.cs`, `DeployPlanner.cs`, `DeployLockService.cs`, `SettingsStore.cs` (`settings.json` và `state.json`), `PermissionMatrixStore.cs`, `AdminLog.cs` (`logs\deployer-<ngày>.log` trên máy quản trị); `Abstractions/ISshSession.cs`, `IRemoteFileSystem.cs`, `IPackageSource.cs`, `IServerProbe.cs` theo DC-5)**
*   **Proposed Changes:** `LanGuard.cs`, `ManifestVerifier.cs`, `VersionPolicy.cs`, `RoleMappingValidator.cs` (lấy `tokenGroups` thật, dùng chung thuật toán và test vector với server, phát hiện từng người dùng khớp từ 2 vai trò trở lên, bắt buộc có `manager`, dựng sẵn bảng từ từng người dùng trong 3 OU cũ), `PermissionEvaluator.cs` (chỉ tài khoản chạy server `PRINTWORK_UID` có phép thử ghi và đọc thật, ở P4; các chủ thể SMB khác được tính từ giao của SMB Share và SynoACL, `DENY` thắng, và chỉ cho cảnh báo), `ConfigGenerator.cs` (`.env`, `role-mapping.json`, `trusted-endpoints.json`), `BackupCatalog.cs`, `DeletePlanner.cs` (3 mức và điều kiện), `RestorePlanner.cs`, `DeployPlanner.cs` (máy trạng thái 10 giai đoạn P1 đến P10, mỗi giai đoạn có hành động quay lui theo bảng ở mục 5, kể cả lockfile có hạn dùng; chỉ nhận `ManifestVerification` và `ModeDecision`; các thao tác trên NAS đi qua giao diện `IDeployOperations` mà Lát 3 hiện thực, mỗi phương thức một bước; `HealthEvaluator.cs` đánh giá từng trường của `/api/health`). Các giao diện định nghĩa ở đây để kiểm thử bằng đối tượng giả.

**27. Thư mục `client/src/PrintWork.Deployer.Core/ViewModels/` (Create: `MainViewModel.cs`, `ConnectViewModel.cs` (W1), `PackageViewModel.cs` (W2), `RolesPermissionsViewModel.cs` (W3), `ReviewDeployViewModel.cs` (W4), `AdvancedViewModel.cs`, `DataViewModel.cs`, `DangerConfirmViewModel.cs`, `HostKeyViewModel.cs`)**
*   **Proposed Changes:** ViewModel cho các màn hình W1 đến W4, tab `Nâng cao`, tab `Dữ liệu` và hai hộp thoại. Theo quy ước repo, ViewModel nằm ngoài dự án WPF để kiểm thử bằng xUnit.

**28. `client/tests/PrintWork.Deployer.Core.Tests/` (Create: `PrintWork.Deployer.Core.Tests.csproj`, `ManifestVerifierTests.cs`, `VersionPolicyTests.cs`, `RoleMappingValidatorTests.cs`, `PermissionEvaluatorTests.cs`, `BackupCatalogTests.cs`, `DeletePlannerTests.cs`, `RestorePlannerTests.cs`, `DeployPlannerTests.cs`, `ConfigGeneratorTests.cs`, `LanGuardTests.cs`, `DeployLockTests.cs`, `NoSecretLoggingTests.cs`, thư mục `Fixtures/` gồm `samba-group-list.txt`, `ldbsearch-token-groups.ldif`, `synoacltool-get.txt`, `synoshare-get.txt`, `docker-compose-config.yaml`, `sqlite-integrity.txt`, `deploy-manifest-vectors.json` (liên kết tới `scripts/release/fixtures/`))**
*   **Proposed Changes:** xUnit, `net48`. Test cho: chữ ký manifest (hợp lệ, sai chữ ký, sai thẻ miền, sai `sha256`, `sequence` thấp hơn đã thấy, tên chứa ký tự cấm; test vector dùng chung với bên ký); `VersionPolicy` (chặn hạ phiên bản, Bootstrap/Upgrade theo bảng trạng thái, "giữ ngưỡng cũ" không vượt `latest_version`); `RoleMappingValidator` (xung đột vai trò qua nhóm lồng nhau, SID trùng, thiếu `manager`, nhóm rộng); `PermissionEvaluator` (DENY, kế thừa, SMB ∩ ACL); `BackupCatalog` (bản thiếu tệp mô tả, `integrity_check` lỗi, chặn xóa bản đã kiểm chứng cuối cùng, chỉ động vào tệp có tiền tố `printwork-db-`); `DeletePlanner` và `RestorePlanner` (từng điều kiện chặn, `max_schema_version`, câu lệnh thu hồi phiên sau khôi phục chạy được trên SQLite thử và ghi đúng một dòng audit); ViewModel (trạng thái nút, hộp thoại nguy hiểm); `SettingsStore` (cờ `enable_high_risk_features`, `last_payload_sha256`); máy trạng thái `DeployPlanner` cho Upgrade (P1 đến P10, lỗi và hành động tại từng giai đoạn) và cho Bootstrap (bảng lỗi riêng), lockfile quá hạn; `ConfigGenerator` (`DROPZONE_DIR` và `SANXUAT_DIR` suy ra đúng từ đường dẫn host); **test tĩnh quét mã nguồn Deployer** bảo đảm không có đường ghi mật khẩu ra log hay đĩa và không có bí mật trong chuỗi lệnh (`NoSecretLoggingTests.cs`, kể cả "không có bí mật trong `RemoteCommand.Args`"; biến lỗi lặp thành check tự động theo `AGENTS.md` mục 3). Dữ liệu thử có tên tiếng Việt đặt trong `.json` hoặc `.txt` (`verify.ps1` chặn dấu tiếng Việt trong `.cs`). Thư mục `Fixtures/` ban đầu dựng tay theo tài liệu lệnh (để Lát 2 đóng được độc lập), rồi được thay bằng mẫu đầu ra thật của `samba-tool`, `synoacltool`, `synoshare`, `sqlite3` thu được ở Lát 3 (đã xóa dữ liệu thật).

**29. `client/PrintWork.sln` (Modify, theo từng lát)**
*   **Proposed Changes:** thêm dự án vào `.sln` đúng lát tạo ra nó để mỗi lát tự build: Lát 2 thêm `Deployer.Core` và `Deployer.Core.Tests`; Lát 3 thêm `Deployer.Remote` và `Deployer.Remote.Tests`; Lát 4 thêm `PrintWork.Deployer` và `Deployer.InteractiveAudit` (tổng 6 dự án). `verify.ps1` build và test mọi dự án trong `.sln`.

#### Lát 3: `PrintWork.Deployer.Remote` (SSH/SFTP và adapter Synology)

**30. `client/src/PrintWork.Deployer.Remote/PrintWork.Deployer.Remote.csproj` (Create)**
*   **Proposed Changes:** `net48`; `ProjectReference` tới `Deployer.Core`; gói `SSH.NET` (`Renci.SshNet`) ghim chính xác phiên bản đã chọn ở Lát 0 (bản ổn định mới nhất hỗ trợ `net462`, đã chạy sạch `dotnet list package --vulnerable --include-transitive` như bước "Audit NuGet dependencies" của `release.yml`, và đã thử phiên SSH trên Windows 7 SP1 x64; ghi vào `lat0.md` và commit). Nếu không có bản nào sạch thì dừng và xin chủ dự án quyết định trước Lát 3. Quyết định thêm gói đã được chủ dự án duyệt trong tài liệu brainstorm (mục "Nguồn" ở đầu tài liệu này).

**31. Thư mục `client/src/PrintWork.Deployer.Remote/` (Create: `SshNetSession.cs`, `HostKeyStore.cs`, `JumpTunnel.cs`, `Adapters/SambaToolAdapter.cs`, `Adapters/SynoAclAdapter.cs`, `Adapters/DockerComposeAdapter.cs`, `Adapters/SqliteBackupAdapter.cs`, `Adapters/SmbShareReader.cs`, `HttpServerProbe.cs`, `SshCurlServerProbe.cs`, `GitHubReleaseSource.cs`, `LocalFolderSource.cs`)**
*   **Proposed Changes:** `SshNetSession` (kết nối; bí mật truyền qua stdin hoặc kênh riêng, không qua argv; giảm thời gian tồn tại trong RAM, không hứa xóa sạch vì chuỗi .NET bất biến); `HostKeyStore` (TOFU, ghi `%LOCALAPPDATA%\PrintWork\Deployer\known_hosts.json`, chặn khi dấu vân tay đổi và có luồng ghim lại sau khi chủ dự án đối chiếu với DSM); `JumpTunnel` (chuyển tiếp cổng từ `DS923+` tới `DS918+:22`, rơi về kiểm tra SMB/HTTP khi `AllowTcpForwarding` tắt); các adapter dựng lệnh và phân tích đầu ra, mỗi adapter có `CommandBuilder` thuần để kiểm thử; `SqliteBackupAdapter` dùng `docker exec` khi container chạy và `docker run --rm --entrypoint sqlite3` khi đã dừng; lệnh ghi chỉ chạy qua `SynoAclAdapter.Apply` sau khi đã chụp `synoacltool -get`; phép thử `FICLONE` chạy trong container tạm ở P4 (mục 4.3); `HttpServerProbe`, `GitHubReleaseSource`, `LocalFolderSource` theo DC-5 (header, chuyển tiếp cổng tới `127.0.0.1:8080` hoặc `curl` qua SSH, `GitHubReleaseSource` ép TLS 1.2, kiểm `SHA-256` khi đọc gói); `SshNetSession` thêm `Elevate`; ghi tệp qua `install` (DC-5).

**32. `client/tests/PrintWork.Deployer.Remote.Tests/` (Create)**
*   **Proposed Changes:** test dựng lệnh (không có ký tự chèn lệnh từ tên thư mục hay tên nhóm AD, dùng thoát chuỗi chặt), phân tích đầu ra từ `Fixtures/`, `HostKeyStore` (TOFU, đổi dấu vân tay), dựng lệnh `Elevate` (mật khẩu là dòng đầu của stdin, không nằm trong tham số), `HttpServerProbeTests` (đúng ba header, đúng vùng mạng), `SshCurlServerProbeTests` (nội dung đăng nhập qua stdin) và `PackageSourceTests` (`GitHubReleaseSource` và `LocalFolderSource` từ chối gói sai `SHA-256`). Test chạy thật trên NAS không thuộc `verify.ps1`, ghi ở Kế hoạch kiểm chứng.

#### Lát 4: giao diện WPF `PrintWork.Deployer`

**33. `client/src/PrintWork.Deployer/PrintWork.Deployer.csproj`, `app.manifest`, `App.xaml`, `App.xaml.cs`, `Resources/LocExtension.cs` (Create; bản riêng vì `LocExtension` của Desktop không dùng được ngoài Desktop)**
*   **Proposed Changes:** `WinExe`, `net48`, `UseWPF`, `NeutralLanguage=vi`; ép TLS 1.2 bằng `ServicePointManager.SecurityProtocol = Tls12` trong `App.OnStartup` (không nhờ `ApiClient`); hỗ trợ High-DPI (Win 10/11), chạy được Win 7 x64; `ProjectReference` tới `PrintWork.Core`, `Deployer.Core`, `Deployer.Remote`.

**34. `client/src/PrintWork.Deployer/Views/` (Create: `MainWindow.xaml(.cs)`, `WizardConnectView` (W1), `WizardPackageView` (W2), `WizardRolesPermissionsView` (W3), `WizardReviewDeployView` (W4), `AdvancedTabView`, `DataTabView`, `DangerConfirmDialog`, `HostKeyDialog`)**
*   **Proposed Changes:** theo bố cục mục 6 của Technical Plan. Giao diện dùng chung bộ màu với `PrintWork.Desktop` theo DC-7: liên kết `Themes/Light.xaml` và `Themes/Dark.xaml` (không có phụ thuộc Desktop), thêm `Themes/DeployerStyles.xaml` và `Themes/DeployerThemeManager.cs` (Create) thay cho `BaseStyles.xaml` và `ThemeManager.cs` của Desktop; dùng `HandyControl` `3.5.1` như Desktop. Mọi chuỗi qua `.resx`. Việc nạp skill UI (`impeccable` hoặc `ui-ux-pro-max`) và đọc trực tiếp ảnh PNG mới sau lần sửa UI cuối cùng theo `AGENTS.md` mục 5 (áp dụng tương tự cho Deployer nhờ DC-9) là bước của Lát 4, ghi ở Verification Plan.

**35. `client/src/PrintWork.Deployer/Resources/Strings.resx` (Create)**
*   **Proposed Changes:** toàn bộ chuỗi tiếng Việt vận hành (không thuật ngữ kỹ thuật ở tab `Cơ bản`).

**36. `client/src/PrintWork.Deployer/SmokeScreenshotRunner.cs` (Create)** và **`scripts/tooling/ui-smoke.ps1` (Modify)**
*   **Proposed Changes:** chế độ `--ui-smoke` chụp ảnh Light/Dark cho từng màn hình W1 đến W4, tab `Nâng cao`, tab `Dữ liệu` và hai hộp thoại với dữ liệu giả (danh sách ảnh ở DC-9); `ui-smoke.ps1` chạy thêm lượt cho Deployer, kiểm danh sách ảnh đủ và ghi stamp riêng vào `.dev/runs/latest/`.

**37. `client/tests/PrintWork.Deployer.InteractiveAudit/` (Create: `PrintWork.Deployer.InteractiveAudit.csproj`, `Program.cs`)**
*   **Proposed Changes:** `PrintWork.InteractiveAudit` hiện tham chiếu trực tiếp `PrintWork.Desktop` nên không dùng chung được; tạo dự án kiểm tương tác riêng cho cửa sổ Deployer (thứ tự Tab, tên truy cập, độ tương phản) theo cùng mẫu, thêm vào `PrintWork.sln` (mục 29). `verify.ps1` chạy tệp thực thi này theo DC-9 (không phải `ui-smoke.ps1`).

**37a. `scripts/tooling/verify.ps1`, `scripts/tooling/ui-smoke.ps1`, `scripts/tooling/compute-fingerprints.ps1`, `.agents/hooks/stop-quality-gate.ps1` (Modify, Lát 4)**
*   **Proposed Changes:** theo DC-9; mỗi thay đổi có test fixture trong `verify.ps1` (`-Scope Repo`).

**37b. `.github/workflows/release.yml` (Modify, Lát 4)**
*   **Proposed Changes:** theo DC-8: dựng và đóng gói `PrintWork-Deployer-<ver>-x64.zip` và `.sha256` trong `build-windows-installer` trước bước ký client, thêm hai mẫu vào `path:` upload, thêm vào `expected_assets`; `sign-deploy-manifest` (mục 22) đưa gói này vào `deploy-manifest.json` khi có.

#### Lát 5: tính năng rủi ro cao (có thể hoãn)

**37c. Phạm vi Lát 5**
*   **Proposed Changes:** Lát 5 là **cổng QA bật tính năng**, không có đợt mã riêng. Mã của `Tự áp chuẩn quyền` và `Hoàn tác` (`SynoAclAdapter.Apply`, phần ghi của `PermissionEvaluator`, nút ở W3), khôi phục database (`RestorePlanner`, nút ở tab `Dữ liệu`) và xóa Mức 3 (`DeletePlanner` mức 3) đã nằm trong các tệp ở mục 26, 28, 31, 34 (Lát 2 đến 4, có test), nhưng các nút và đường chạy bị ẩn bởi cờ `enable_high_risk_features` (DC-6, mặc định `false`; chủ dự án tự bật trong `settings.json` của máy quản trị). Lát 5 gồm: chạy E2E-3 và E2E-5 (Verification Plan) trên môi trường QA, sửa lỗi phát sinh, rồi ghi kết quả; chỉ khi đạt mới hướng dẫn bật cờ. Do đó Lát 4 giao được độc lập (cài mới, nâng cấp, ánh xạ vai trò, sao lưu, xóa Mức 1 và 2, chẩn đoán quyền chỉ đọc) và CUJ 4, 5a, 5b chỉ dùng được sau Lát 5.

#### Tài liệu và quy tắc

**38. `README.md` (Modify, cuối Lát 4)**
*   **Proposed Changes:** mục "Triển khai bằng Deployer" (tải gói Deployer, chạy từ LAN văn phòng, 4 màn hình).

**39. `AGENTS.md` (Modify, cuối Lát 4, chỉ sau khi chủ dự án duyệt, commit riêng)**
*   **Proposed Changes:** mục 1 bổ sung `PrintWork.Deployer` trong môi trường vận hành và sửa dòng 7 (phân vai trò theo SID); mục 6 bổ sung gói `PrintWork-Deployer-<ver>-x64.zip` và `deploy-manifest.json` trong CD. `AGENTS.md` đang có thay đổi chưa commit của chủ dự án: commit các thay đổi đó trước (hoặc xin chủ dự án làm), rồi mới commit phần này thành một commit riêng.

**Không đổi:** `ci.yml` (CI Linux chạy `verify.ps1 -Scope Repo`, server và Docker; client WPF kiểm cục bộ theo `AGENTS.md` mục 6; `release.yml` chạy `verify.ps1 -Scope Repo,Client` nên các dự án Deployer được build và test ở đó), `Cargo.toml` (không thêm crate), `VERSION` (nâng MINOR khi phát hành), `docker-compose.production.yml` (mục 14).

### Kế hoạch kiểm chứng (Verification Plan)

*   **Build (do `verify.ps1` chạy):** `cargo build --workspace`; `dotnet build client/PrintWork.sln --configuration Release` (`verify.ps1` tự đặt các tham số; không lặp lại ở đây để giữ một nguồn lệnh).
*   **Unit Test:** `cargo test --workspace`; `dotnet test client/PrintWork.sln --configuration Release` (xUnit; mọi dự án test mới nằm trong `.sln` nên được chạy tự động, theo DC-9 và mục 29).
*   **Phân tích tĩnh:** `cargo fmt --all -- --check`; `cargo clippy --workspace --all-targets -- -D warnings` (bắt mã chết của `role_for_dn`, mục 4); `cargo clippy --workspace --lib --bins -- -D warnings -D clippy::unwrap_used -D clippy::expect_used`; Roslyn analyzers; `dotnet list client/PrintWork.sln package --vulnerable --include-transitive` (`PrintWork.Deployer.Remote.csproj` ghim `Microsoft.Bcl.Cryptography >= 10.0.16` để vá `GHSA-jhxf-6qff-p2jg` kéo bắc cầu qua `SSH.NET 2026.0.1`).
*   **Kiểm tra mới trong `-Scope Repo`:** `scripts/tooling/test-deploy-manifest.ps1` (DC-1: chuỗi ký khớp vector, `max_schema_version` khớp `LATEST_SCHEMA_VERSION` của `db/mod.rs`); fixture của `verify.ps1` cho cổng UI của Deployer (DC-9); `scripts/tooling/test-compose-config.ps1` trong `-Scope Server` (mục 14).
*   **Yêu cầu bao phủ:** repo không có ngưỡng phần trăm; không đặt ngưỡng mới. Mỗi nhánh chặn có ít nhất một test: hạ phiên bản, `sequence` thấp hơn đã thấy, Mức 2 rồi Bootstrap, `ad_role_conflict`, `ad_role_unmapped`, `tokenGroups` rỗng, SID UTF-8 hợp lệ (DC-4), schema bản sao lưu cao hơn image, thiếu bản sao lưu cho Mức 3, dấu vân tay host key đổi, chữ ký sai, thẻ miền sai, canary dùng vai trò `operator`, bảng lỗi theo giai đoạn của Upgrade (P1 đến P10) và của Bootstrap.
*   **Cổng cục bộ:** `pwsh -File scripts/tooling/verify.ps1` đạt `exit 0` (đã gồm `PrintWork.InteractiveAudit.exe` và `PrintWork.Deployer.InteractiveAudit.exe`), `ui-smoke.ps1` đạt; nạp skill UI (`impeccable` hoặc `ui-ux-pro-max`) và đọc trực tiếp ảnh PNG Light/Dark mới của Deployer sau lần sửa UI cuối cùng.
*   **E2E/Integration (chạy tay trên môi trường QA cô lập, dữ liệu thử đã duyệt, trước khi tạo tag; mã E2E-n được tham chiếu ở nơi khác):**
    1.  **E2E-1:** đăng nhập AD thật bằng mã server (sau Lát 1) qua `tokenGroups` với nhóm lồng nhau; Lát 0 đã đo trước dữ liệu AD (đóng O2 về dữ liệu).
    2.  **E2E-2:** `DS923+` thật: dò AD, bảng ánh xạ, `ad_role_unmapped` và `ad_role_conflict`; mỗi SID trong bảng còn phân giải được (O5).
    3.  **E2E-3:** áp rồi hoàn tác ACL trên thư mục thử, so `synoacltool -get` trước và sau (điều kiện bật nút; Lát 5).
    4.  **E2E-4:** Upgrade có chủ ý làm lỗi trước P6 để kiểm bản cũ chạy lại, và làm hỏng health và canary để kiểm server không bị dừng, cảnh báo và cách đóng lượt; Bootstrap có chủ ý làm lỗi ở P7, P8 và P9 để kiểm bảng lỗi riêng; `HTTP 426` không xảy ra khi tải thử thất bại; image cũ mở được SQLite `user_version = 6` sau khi quay lui.
    5.  **E2E-5:** sao lưu, kiểm chứng, khôi phục (phiên đã thu hồi không sống lại); xóa Mức 1, 2, 3 trên dữ liệu thử; `DEPLOYMENT_ID` sau Mức 2 rồi Bootstrap, sau Mức 3 và sau khôi phục (Lát 5).
    6.  **E2E-6:** máy xưởng giữ hàng đợi offline vẫn gửi lại được sau khi phiên bị thu hồi; kèm test client tự động trong `client/tests/PrintWork.Core.Tests/OfflineWorkshopResilienceTests.cs` (thêm ca "phiên bị thu hồi rồi đăng nhập lại, hàng đợi còn nguyên").
    7.  **E2E-7:** `DS918+` chỉ được kiểm tra, không bị sửa (O4); host key sau factory reset đi qua luồng ghim lại.
    8.  **E2E-8:** nâng cấp lần đầu thu hồi mọi phiên một lần (CUJ 2a); bí mật không xuất hiện trong danh sách tiến trình của NAS khi Deployer chạy; hành vi của client cũ khi gặp `ad_role_unmapped` (dự kiến hiện chuỗi khóa thô, cần xác nhận bằng chạy thật).
*   **Bằng chứng cho chủ dự án:** gói `.dev/runs/<timestamp>/` gồm log tóm tắt `verify.ps1`, ảnh PNG Light/Dark của các màn hình Deployer, kết quả Lát 0 (`lat0.md`) và sơ đồ Mermaid luồng triển khai P1 đến P10 (dựng tay từ bảng giai đoạn ở mục 5 của Technical Plan, lưu cùng gói).

## Non-Functional Requirements (Yêu cầu phi chức năng)

*   **Bảo mật và riêng tư:** mật khẩu SSH và AD quản trị chỉ truyền qua stdin hoặc kênh riêng (không qua tham số dòng lệnh), giảm thời gian tồn tại trong RAM, không ghi đĩa hoặc log do Deployer tạo; bí mật dịch vụ (mật khẩu SMB, token Cloudflare) chỉ ghi lên NAS với quyền `0600`, không lưu trên máy quản trị; không in giá trị biến môi trường; Deployer không tải bản sao lưu về máy quản trị (xem Future Improvements); lưu ý Hyper Backup hiện chép `backup/` lên Google Drive, nên bản sao cấu hình chứa token nằm ở `deploy-state/` ngoài `backup/`. Niềm tin vào chính tệp `PrintWork.Deployer.exe` đến từ GitHub Release qua HTTPS, vì Deployer không tự xác minh được chính nó.
*   **Triển khai và quay lui:** mọi thay đổi trên NAS đi qua khóa triển khai (lockfile) có hạn dùng; có bản sao lưu trước khi đổi; migration `0006` chỉ thêm cột nên quay lui image không cần khôi phục SQLite; bảng lỗi theo giai đoạn ở mục 5.
*   **Tương thích client cũ:** hai mã lỗi mới `ad_role_unmapped` và `ad_role_conflict` có chuỗi tiếng Việt chỉ từ phiên bản client mới; client cũ chưa cập nhật có thể hiện chuỗi khóa thô (`Err_ad_role_unmapped`) vì `LocExtension.Get` trả chính khóa khi thiếu chuỗi (xác nhận ở E2E-8). Chấp nhận được vì đây là lỗi cấu hình quản trị, và client tự cập nhật qua `/api/version`.
*   **Hiệu năng:** `AuthSession` chỉ so một chuỗi mã băm đã nằm trong bộ nhớ với giá trị trong bản ghi phiên; `role-mapping.json` chỉ đọc một lần lúc khởi động; không thêm truy vấn LDAP vào đường request.
*   **Môi trường chạy:** `PrintWork.Deployer` chạy trên Windows 10/11 x64 và Windows 7 x64 ở LAN văn phòng; hỗ trợ High-DPI trên Win 10/11; không cần cài đặt.

### Additional Resources (Tài liệu đã tham chiếu)

*   `docs/domain.md`, `docs/designs/SITEMAP.md`, `.github/release-checklist.md`
*   `server/src/auth.rs`, `server/src/domain.rs`, `server/src/db/sessions.rs`, `server/src/config.rs`, `server/src/routes/system.rs`, `deploy/docker-compose.yml`, `.github/workflows/release.yml`
*   Tài liệu brainstorm cục bộ `.dev/egm/deployer/concepts_brief.md` (không có trên GitHub; nội dung cần thiết đã tóm tắt ở Overview và The Problem)

## Future Improvements (Cải tiến sau này)

*   **Tải bản sao lưu về máy quản trị.** Bản sao lưu hiện nằm cùng NAS với dữ liệu sống; hỏng ổ NAS thì mất cả hai. Thêm nút tải về thư mục do chủ dự án chọn là việc cộng thêm sau này; chưa làm để dữ liệu khách hàng thật không rời khỏi NAS. Trước đó, Mức 3 hiển thị cảnh báo và yêu cầu tick xác nhận (Q-C).
*   **Mở rộng `Tự áp chuẩn quyền` sang `DS918+`** sau khi xác minh hành vi Shared Folder Sync (O4).
*   **Rút ngắn thời hạn phiên hoặc kiểm lại vai trò định kỳ** nếu việc đổi nhóm AD có hiệu lực chậm trở thành vấn đề thực tế (Q-B).

## Glossary (Chú giải thuật ngữ)

| Thuật ngữ | Giải thích |
| --- | --- |
| AD (Active Directory), DC | Dịch vụ danh bạ tài khoản của công ty; DC là máy chủ chạy dịch vụ này (ở đây là Synology Directory Server trên `DS923+`). |
| DN, OU, Base DN | DN là "địa chỉ" đầy đủ của một mục trong AD; OU là thư mục tổ chức trong AD (ví dụ `Production Dept.`); Base DN là gốc để tìm kiếm. |
| `objectSid`, SID | Mã định danh duy nhất, không đổi của một tài khoản hoặc nhóm trong AD, không phụ thuộc tên hay vị trí OU. |
| `tokenGroups` | Thuộc tính AD liệt kê SID của mọi nhóm mà một người dùng thuộc về, kể cả nhóm lồng nhau và nhóm chính. |
| Kerberos, GSSAPI, TGT | Cách đăng nhập AD không gửi mật khẩu; TGT là "vé" lấy được lúc đăng nhập, server chỉ dùng nó đúng lúc đăng nhập rồi hủy. |
| LDAP | Giao thức truy vấn AD (cổng 389 trong dự án này). |
| Vùng mạng | Ba đường vào của server: `office_lan`, `workshop_lan`, `external_internet`, mỗi đường có listener riêng. |
| Bootstrap, Upgrade | Hai chế độ của Deployer: dựng mới sau factory reset, và nâng cấp bản đang chạy. |
| P1 đến P10, W1 đến W4 | P là 10 giai đoạn của quy trình Upgrade (mục 5); W là 4 màn hình của wizard. |
| Quay lui | Đưa phiên bản đang chạy về bản trước. |
| Hoàn tác | Đưa ACL về trạng thái đã chụp trước khi áp. |
| Khôi phục | Đưa database về nội dung của một bản sao lưu. |
| Khóa triển khai (lockfile) | Tệp trên NAS báo đang có một lượt triển khai, có hạn dùng để không bị treo vĩnh viễn. |
| TOFU (Trust On First Use) | Tin dấu vân tay SSH của NAS ở lần kết nối đầu, rồi từ chối nếu nó đổi cho tới khi chủ dự án xác nhận. |
| `FICLONE`, `EXDEV`, Btrfs | `FICLONE` là sao chép nhanh theo kiểu chia sẻ khối dữ liệu; chỉ chạy được trong cùng một hệ thống tệp Btrfs, nếu khác thì lỗi `EXDEV`. |
| SynoACL, `synoacltool`, `synoshare` | Quyền chi tiết trên thư mục của Synology và công cụ dòng lệnh tương ứng; `synoshare` quản lý quyền chia sẻ SMB. |
| DSM, Container Manager, Shared Folder Sync | Hệ điều hành của NAS Synology, trình chạy Docker của nó, và tính năng đồng bộ thư mục giữa hai NAS. |
| `HTTP 426` | Mã báo client quá cũ phải cập nhật; xảy ra khi `min_supported_version` lớn hơn phiên bản client. |
| SemVer | Cách đánh số phiên bản `MAJOR.MINOR.PATCH`. |
| `UID/GID` | Mã người dùng và nhóm của tiến trình Linux trong container. |
| Lát, DC-n, G/D/Q/O | Lát là một đợt công việc (0 đến 5); DC-n là hợp đồng chi tiết số n ở mục "Hợp đồng chi tiết"; G là mục tiêu, D là quyết định thiết kế, Q là câu hỏi đã chốt, O là câu hỏi mở cần đo trên máy thật. |
| ABNF, TTL, SSE | ABNF là cách viết chính xác định dạng chuỗi; TTL là thời gian sống tối đa của một khóa hay bản ghi; SSE là kênh server đẩy sự kiện về client. |
| Manifest | Tệp mô tả phiên bản và danh sách gói kèm mã băm, có chữ ký. |
| Checkpoint `working` | Bản ghi trạng thái công việc đang làm của agent, bắt buộc trước khi sửa vùng nhạy cảm. |
| Fail-closed | Khi không chắc chắn hoặc có lỗi thì từ chối (không đăng nhập, không cấp quyền) thay vì cho qua. |
| Canary | Phép thử nhỏ chạy thật sau khi triển khai (ở đây: đăng nhập thử một tài khoản AD) để biết hệ thống dùng được, không chỉ chạy được. |
| Test vector | Bộ đầu vào và kết quả mong đợi dùng chung cho hai hiện thực (Rust và C#, hoặc PowerShell và C#) để chắc chắn chúng cho cùng kết quả. |
| Newtype | Kiểu Rust bọc một kiểu cơ bản (ví dụ `Sid` bọc chuỗi) để tránh nhầm lẫn giá trị. |
| E2E, QA | E2E là kiểm thử từ đầu đến cuối trên hệ thống thật; QA là môi trường thử cô lập, dữ liệu thử đã duyệt. |
| SMB, ACL | SMB là giao thức chia sẻ tệp qua mạng của Windows; ACL là danh sách quyền chi tiết trên thư mục. |
| Hyper Backup | Công cụ sao lưu của Synology; ở đây chép thư mục `backup/` lên Google Drive. |
| Mermaid | Ngôn ngữ vẽ sơ đồ bằng văn bản, dùng cho sơ đồ luồng triển khai trong gói bằng chứng. |
| LanGuard | Kiểm tra phía Deployer rằng máy quản trị đang ở LAN văn phòng (khuyến cáo, không cưỡng chế). |

## Đồng bộ với Client v2 và PUT ánh xạ AD (ADR #128, 2026-12-25)

Chi tiết kỹ thuật và kiểm thử nằm tại [printwork-client-v2-webui.md](printwork-client-v2-webui.md) (mốc `M0b`, tách thành issue riêng có cổng duyệt trước khi thao tác NAS):

- **Bước đầu bắt buộc chống ghi đè ánh xạ cũ:** Trong `DeployerSession.Deployment.cs`, khi `DeployMode.Upgrade` luôn đặt `DeployOperationsOptions.RoleMappingJson = null` và bỏ phép so `CanonicalHash` (chỉ `Bootstrap` được gửi `candidateRoleJson`). `SnapshotService.RestoreConfigAsync` chỉ đặt lại `role-mapping.json` khi chính lượt đó đã ghi tệp. `DeployChecks` và `ConfigWriter.WriteAsync` từ chối giá trị khác `null` ở chế độ Upgrade.
- **Nhật ký pha P2–P7 (`DeploymentJournal`):** Ghi bền trạng thái từng pha để phát hiện dừng giữa chừng và đối chiếu khi khởi động lại hai lần, không khôi phục quyền hoặc phiên đã thu hồi.
- **Phép kiểm bản sao và quyền đang chạy (P3/P7):** Gắn thông tin P3 vào `DeploySnapshot`, đối chiếu `GET /api/admin/role-mapping` bằng `SshCurlServerProbe` / `HttpServerProbe` và `HealthEvaluator` (kiểm cả trường hợp số mục giữ nguyên nhưng quyền đổi), kiểm `max_schema_version` là từ 8 đến 10 qua `Get-MaxSchemaVersion` và manifest gói, và lược đồ DB sau khi chạy bằng đúng số đó.
- **Điều kiện đưa PUT vào vận hành (mốc M0b):** Không tách bản Server 0a/0b; chỉ đẩy bản Server có `PUT /api/admin/role-mapping` lên NAS thật sau khi issue Deployer đạt toàn bộ mục kiểm thử bản sao cô lập và chủ dự án duyệt cửa sổ bảo trì.
- **Điểm dừng tự hoàn tác và phục hồi có xác nhận:** Khi lỗi xảy ra sau P6 (đã cho phép ghi dữ liệu mới), không tự động hoàn tác DB để tránh mất lệnh; dừng an toàn và thực hiện quay lui có xác nhận, phục hồi DB riêng kèm đo thời gian dừng.
