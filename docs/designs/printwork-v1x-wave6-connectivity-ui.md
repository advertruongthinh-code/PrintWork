---
source:
  - client/src/PrintWork.Core/Services/RouteSelector.cs
  - client/src/PrintWork.Core/Services/LocalSmbProbe.cs
  - client/src/PrintWork.Core/Services/CertificatePinValidator.cs
  - client/src/PrintWork.Core/Services/LocalConfigStore.cs
  - client/src/PrintWork.Core/Services/SseEventListener.cs
  - client/src/PrintWork.Core/Services/HelpContentService.cs
---
# Đặc tả Wave 6: Kết nối `pw.truongthinhads.vn`, Chủ đề VS Code 2026, GridSplitter và Tài liệu trợ giúp ngoại tuyến

- **Trạng thái:** approved
- **Ngày duyệt:** 2026-11-27
- **Tác giả:** advertruongthinh-code
- **Mốc nền:** `printwork-v1x-ux-overhaul.md`
- **Tài liệu liên quan:** [printwork-v1x-ux-overhaul.md](printwork-v1x-ux-overhaul.md), [SITEMAP.md](SITEMAP.md)

---

## 1. Tổng quan

Wave 6 nâng cấp khả năng kết nối từ xa, quản trị danh sách máy chủ và trải nghiệm giao diện/trợ giúp của PrintWork Desktop trên Windows 11, Windows 10 và Windows 7 (x64):

- **Kết nối từ xa qua Cloudflare Tunnel (`pw.truongthinhads.vn`):** Triển khai container `cloudflared` riêng trên NAS DS923+ (`network_mode: host`, `--protocol http2`) để điều phối viên và quản lý truy cập từ bên ngoài mà không cần Tailscale trên máy client.
- **Chuẩn hóa URL tự động & dò máy chủ song song ưu tiên LAN:** Bổ sung logic ưu tiên LAN cố định `300ms` trong `RouteSelector.cs` trước tuyến `pw.truongthinhads.vn`, kết hợp chuẩn hóa URL tự thêm `https://` khi nhập host/IP trần.
- **Quản lý endpoint trong Cài đặt & tách kho pin TLS:** Cho phép Thêm/Sửa/Xóa/Khôi phục mặc định trong `SettingsDialog` trên tệp `endpoints.json` (khởi tạo từ `trusted-endpoints.json`), tách riêng `tofu-pins.json`, vẫn giữ bắt buộc tiền kiểm `deployment_id` trước khi gửi mật khẩu AD.
- **Giao diện VS Code Dark 2026 & Light 2026 + GridSplitter:** Cập nhật bảng màu `Dark.xaml` và `Light.xaml` (giữ nguyên toàn bộ **76 khóa tài nguyên**: `37 Color` + `39 SolidColorBrush`), bổ sung pill 3 nút icon cho `LoginWindow.xaml`, và chuẩn hóa `ControlTemplate` cho thanh kéo `GridSplitter` trên 4 view hiện hành.
- **Tài liệu hướng dẫn ngoại tuyến tích hợp (`?` / `F1`):** Trình đọc Pure WPF `FlowDocument` 5 chương nạp từ `help-docs.json` (`<EmbeddedResource>`), đổi màu theo `DynamicResource`, tìm kiếm tiếng Việt bỏ dấu (kể cả `đ`/`Đ`) và mở đúng ngữ cảnh màn hình/vai trò.

---

## 2. Vấn đề cần giải quyết

1. **Phụ thuộc Tailscale & thiếu ưu tiên tuyến LAN trong `RouteSelector`:** Người dùng ngoài văn phòng hiện phải cài Tailscale; `RouteSelector.RefreshAsync` hiện sắp xếp thuần theo RTT mà chưa có cửa sổ ưu tiên tuyến LAN nội bộ trước tuyến public qua Tunnel, đồng thời `LocalConfigStore.TryNormalizeBaseUrl` chưa tự gắn `:8443` cho host/IP nội bộ khi thiếu cổng.
2. **Thiếu giao diện quản trị danh sách máy chủ & tách kho pin TLS:** `trusted-endpoints.json` khi viết đặc tả này còn rỗng và chỉ đọc (đã điền ở #242); cần cho phép người dùng sửa danh sách endpoint hoặc khôi phục 3 địa chỉ công ty mặc định trong `SettingsDialog` mà không làm mất `tofu-pins.json`.
3. **Bảng màu và thanh kéo `GridSplitter` chưa đồng nhất theo chuẩn 2026:** `Dark.xaml` và `Light.xaml` chưa theo bảng màu VS Code 2026; `LoginWindow` chưa có pill đổi theme; 2 trong 4 view có `GridSplitter` chưa lưu chiều rộng và cả 4 view chưa hỗ trợ nhấp đúp đặt lại kích thước mặc định.
4. **Thiếu hướng dẫn sử dụng ngay tại chỗ khi mất mạng:** Máy trạm xưởng cần tra cứu quy trình vận hành ngoại tuyến ngay trong ứng dụng và đồng bộ màu sắc theo theme đang bật.

---

## 3. Mục tiêu

- Thiết lập đường truyền HTTPS `pw.truongthinhads.vn` qua Cloudflare Tunnel (`--protocol http2`) chạy `network_mode: host` trên DS923+, kiểm chứng đủ cả `GET /api/health` (`200 OK`) và luồng đẩy SSE/WebSocket (heartbeat `< 30s`).
- Giữ bắt buộc tiền kiểm `deployment_id` (qua `GET /api/health`) trước khi gửi thông tin đăng nhập AD, tách biệt `endpoints.json` khỏi `tofu-pins.json`, và chỉ đọc `CF-Connecting-IP` tại `server/src/auth.rs` khi kết nối đến từ `TRUSTED_PROXY_IPS`.
- Cập nhật bảng màu VS Code `Dark 2026` / `Light 2026` trên 76 khóa tài nguyên (đạt tương phản WCAG `>= 4.5:1` cho chữ, `>= 3:1` cho viền/thanh kéo), bổ sung pill theme trên `LoginWindow` và nâng cấp `GridSplitter` trên 4 view hiện hành.
- Cung cấp trình đọc trợ giúp ngoại tuyến 5 chương (`?` / `F1`) từ `help-docs.json`, lọc tìm kiếm tiếng Việt không dấu (kể cả `đ`/`Đ`) và mở đúng chương theo màn hình/vai trò.

---

## 4. Ngoài phạm vi

- Không cho phép thêm/sửa/xóa danh sách máy chủ trực tiếp trên `LoginWindow` (chỉ giữ ComboBox chọn/nhập và nút `Dò máy chủ`).
- Không thay đổi cấu hình Cloudflare Zone-level của `truongthinhads.vn`, DNS/CMS của `www.truongthinhads.vn`, đồng bộ Tailscale `DS923+ <-> DS918+` hay tác vụ dọn `#recycle` trên NAS.
- Không thêm/xóa tên khóa trong bộ **76 khóa tài nguyên** (`37 Color` + `39 SolidColorBrush`) của `Dark.xaml` / `Light.xaml` và không thay đổi bố cục vận hành trên màn hình `1366x768`.
- Không dùng WebView2 hay trình duyệt ngoài cho tài liệu hướng dẫn (giữ Pure WPF để chạy trên Windows 7).

---

## 5. Điều chỉnh hợp đồng tài liệu sống (so với `printwork-v1x-ux-overhaul.md`)

1. **Từ `trusted-endpoints.json` chỉ đọc sang `endpoints.json` có CRUD trong `SettingsDialog`:**
   - `client/src/PrintWork.Desktop/trusted-endpoints.json` (và GPO `%ProgramData%\PrintWork\trusted-endpoints.json` nếu có) giữ vai trò **nguồn hạt giống mặc định** của công ty (gồm `10.0.0.10:8443` và `pw.truongthinhads.vn` kèm `expected_deployment_id`; `192.168.1.10:8443` nằm trong danh sách mặc định nhưng chưa có trong danh mục, xem #242).
   - Khi khởi chạy lần đầu, `LocalConfigStore` sao chép danh sách mặc định sang `%LOCALAPPDATA%\PrintWork\endpoints.json`. Nút `Khôi phục mặc định` thay danh sách đang sửa và chỉ ghi khi bấm `Lưu`. Người dùng chỉ thực hiện CRUD danh sách máy chủ trong `SettingsDialog` (hoặc sửa trực tiếp `endpoints.json`), không sửa trên `LoginWindow`.
2. **Bảo toàn ràng buộc an toàn đăng nhập (`deployment_id`):**
   - Khác với suy diễn bỏ qua tiền kiểm, Wave 6 **giữ nguyên bắt buộc** kiểm tra `deployment_id` trả về từ `GET /api/health` trước khi gửi mật khẩu AD.
   - Địa chỉ có sẵn trong danh mục không hỏi xác nhận. Với endpoint do người dùng tự thêm không trùng `expected_deployment_id` mặc định, `LoginWindow` hiển thị hộp thoại xác nhận tường minh (nêu rõ `deployment_id` và địa chỉ đích) trước khi cho phép đăng nhập.
   - Tuyến đang chọn không trả lời mà một địa chỉ có sẵn trả lời đúng mã thì `LoginWindow` tự chuyển sang địa chỉ có sẵn đó. Đang chọn địa chỉ có sẵn thì không bao giờ tự chuyển sang địa chỉ tự thêm, dù địa chỉ đó trả lời nhanh hơn: `LoginWindow` dò riêng các địa chỉ có sẵn, không địa chỉ nào trả lời thì báo "Chưa xác minh được tuyến máy chủ. Kiểm tra mạng rồi dò lại." và tắt nút Đăng nhập. Người dùng chọn một tuyến chưa đo thì `LoginWindow` dò ngay và giữ nguyên lựa chọn, không cần bấm `Dò máy chủ` (#242).
3. **Tách `tofu-pins.json` & mở khóa Split TLS cho domain Cloudflare:**
   - Pin chứng chỉ tự ký LAN được lưu riêng tại `%LOCALAPPDATA%\PrintWork\tofu-pins.json`, độc lập với `endpoints.json`.
   - Với `pw.truongthinhads.vn` (tuyến public), bỏ khóa cứng Let's Encrypt `ISRG Root X1/X2`, dùng xác thực chuỗi Root CA của hệ điều hành.

---

## 6. Hành trình người dùng cốt lõi (CUJs)

### CUJ 1: Đăng nhập ưu tiên LAN hoặc từ xa qua `pw.truongthinhads.vn`
- **Bối cảnh:** Người dùng mở `PrintWork.Desktop` tại xưởng (LAN) hoặc ngoài văn phòng (Internet), `endpoints.json` đã có 3 địa chỉ công ty mặc định.
- **Thao tác:** Người dùng bấm `Dò máy chủ` hoặc gõ host/IP trần (ví dụ `pw.truongthinhads.vn` hoặc `10.0.0.10`) vào ComboBox trên `LoginWindow` rồi đăng nhập.
- **Kết quả:** Client chuẩn hóa URL thành `https://` (tự gắn `:8443` cho host/IP nội bộ, `:443` cho domain public), dò `/api/health` song song với cửa sổ ưu tiên LAN `300ms`, tiền kiểm `deployment_id`, chọn LAN nếu khả dụng hoặc chuyển sang `pw.truongthinhads.vn`.
- **Trường hợp lỗi/biên:**
  - Nếu cả LAN lẫn `pw.truongthinhads.vn` đều không phản hồi trong `1200ms`: hiển thị thông báo mất kết nối kèm gợi ý kiểm tra mạng và nút thử lại.
  - Nếu máy Windows 7 thiếu Root CA cho Cloudflare (`UntrustedRoot`): hiển thị thông báo hướng dẫn chạy script nạp Root CA quyền Admin cho IT, không tự động bỏ qua lỗi TLS.

### CUJ 2: Quản lý danh sách máy chủ và khôi phục mặc định trong Cài đặt
- **Bối cảnh:** Người dùng mở `SettingsDialog` từ `LoginWindow` hoặc cửa sổ chính.
- **Thao tác:** Người dùng thêm, sửa, xóa địa chỉ trong danh sách, sửa trực tiếp `endpoints.json`, hoặc bấm `Khôi phục mặc định`.
- **Kết quả:** Khi bấm `Lưu`, danh sách hợp lệ được ghi an toàn vào `endpoints.json` và ComboBox trên `LoginWindow` cập nhật. Hủy hoặc đóng cửa sổ bỏ các thay đổi danh sách chưa lưu. Bấm `Khôi phục mặc định` nạp lại các địa chỉ công ty vào danh sách đang sửa và giữ nguyên `tofu-pins.json`. Nếu sửa trực tiếp tệp, mở lại PrintWork để nạp danh sách mới.
- **Trường hợp lỗi/biên:**
  - Nhập URL trùng hoặc sai cú pháp: chặn lưu và báo lỗi ngay tại dòng nhập.
  - Xóa toàn bộ danh sách hoặc tệp `endpoints.json` bị hỏng/rỗng: không cho lưu danh sách rỗng; khi đọc file hỏng, tự phục hồi về danh sách hạt giống mặc định và ghi log cảnh báo.

### CUJ 3: Đổi theme VS Code 2026 và kéo giãn panel
- **Bối cảnh:** Người dùng đang mở `LoginWindow`, cửa sổ chính, `SettingsDialog` hoặc `HelpWindow`.
- **Thao tác:** Người dùng bấm pill 3 nút icon (`Light 2026` / `Dark 2026` / `Theo hệ thống`) hoặc kéo / nhấp đúp thanh `GridSplitter`.
- **Kết quả:** Tất cả cửa sổ đang mở (kể cả `FlowDocument` trong `HelpWindow`) cập nhật `ResourceDictionary` trong một chu kỳ render; trên Windows 7, chọn `Theo hệ thống` quy đổi về `Light 2026` theo `ThemePolicy.NormalizeThemeMode`.
- **Trường hợp lỗi/biên:** Khi kéo `GridSplitter` vượt ngưỡng min/max trên màn hình `1366x768`, giá trị `ActualWidth` bị kẹp trong biên an toàn trước khi lưu vào `ClientConfig`; nhấp đúp khôi phục kích thước mặc định.

### CUJ 4: Tra cứu hướng dẫn vận hành ngoại tuyến theo ngữ cảnh
- **Bối cảnh:** Máy trạm mất kết nối Internet hoặc người dùng cần tra cứu thao tác.
- **Thao tác:** Người dùng bấm nút `?` hoặc nhấn `F1` và nhập từ khóa tiếng Việt (có dấu hoặc không dấu, kể cả `đ`/`Đ`).
- **Kết quả:** `HelpWindow` mở đúng chương tương ứng với màn hình và vai trò hiện tại, giữ đúng bảng màu VS Code 2026 đang chọn.
- **Trường hợp lỗi/biên:** Nếu tìm kiếm không khớp kết quả nào, hiển thị thông báo rỗng rõ ràng và nút xóa bộ lọc; nếu nhấn `F1` khi đang mở hộp thoại modal (`SettingsDialog`), vẫn mở `HelpWindow` ở chương Cài đặt / Kết nối.

---

## 7. Kế hoạch kỹ thuật

### 7.1. Kiến trúc kết nối, Auto-HTTPS, Split TLS & `CF-Connecting-IP`

```mermaid
flowchart LR
    UI["LoginWindow ComboBox / Auto-HTTPS"] --> RS["RouteSelector (Song song, Timeout 1200ms)"]
    RS -->|"LAN head-start 300ms"| LAN["10.0.0.10:8443 / 192.168.1.10:8443"]
    RS -->|"Fallback Internet"| CF["pw.truongthinhads.vn (HTTPS :443)"]
    LAN -->|"TOFU trong tofu-pins.json + check deployment_id"| API["axum Server (DS923+, host)"]
    CF -->|"OS Root CA + check deployment_id"| CFD["cloudflared (host -> 127.0.0.1:8080)"]
    CFD -->|"CF-Connecting-IP (TRUSTED_PROXY_IPS)"| API
```

- **Quy tắc chuẩn hóa Auto-HTTPS (`LocalConfigStore.TryNormalizeBaseUrl`):**
  1. Cắt khoảng trắng, chuyển `http://` -> `https://` hoặc thêm `https://` nếu thiếu scheme, cắt phần path/query/trailing slash dư.
  2. Nếu người dùng chưa chỉ định cổng: gắn `:8443` khi host là IPv4 RFC1918 (`10.x`, `172.16-31.x`, `192.168.x`), `127.0.0.1`, `localhost`, hostname đơn không có dấu chấm, hoặc tên miền hậu tố `.local` / `.internal`; giữ `:443` cho tên miền public có dấu chấm (như `pw.truongthinhads.vn`).
- **Dò máy chủ song song ưu tiên LAN (`RouteSelector.cs`):**
  - Bắn `GET /api/health` song song tại `t=0` với timeout mỗi probe là **`1200ms`** (kế thừa `ServicePointManager.DefaultConnectionLimit = 16` đã đặt sẵn trong `ApiClient.cs`).
  - Phân loại tuyến nội bộ (`IsLanRoute`) theo IP RFC1918 / `.local` / hostname đơn.
  - Nếu tuyến LAN phản hồi trước: chọn ngay. Nếu `pw.truongthinhads.vn` phản hồi trước: chỉ chờ thêm tối đa **`300ms`** (`LAN head-start`) để đợi tuyến LAN; bỏ qua thời gian chờ này nếu tất cả tuyến LAN đã lỗi nhanh trước khi hết `300ms` hoặc danh sách không có tuyến LAN nào.
  - **Tie-breaker:** Khi nhiều tuyến LAN cùng đạt, ưu tiên tuyến có `RoundtripMs` nhỏ nhất, sau đó theo thứ tự cấu hình trong `endpoints.json`.
  - **Telemetry tuyến:** Bổ sung thuộc tính `ActiveTransportKind` (`LAN` | `Tunnel` | `Offline`) và sự kiện thay đổi tuyến để hiển thị badge trạng thái trên Shell và `LoginWindow`.
- **Phân tách TLS (Split TLS) & Root CA Windows 7 (`CertificatePinValidator.cs`):**
  - **Nhánh LAN:** Địa chỉ tự thêm đọc/ghi dấu vân tay vào `%LOCALAPPDATA%\PrintWork\tofu-pins.json`. Địa chỉ có sẵn trong danh mục không dùng tệp này, chỉ xét tên và chuỗi chứng chỉ (#242).
  - **Nhánh Public (domain public như `pw.truongthinhads.vn`):** Dùng `X509Chain` theo chuỗi Root CA hệ điều hành (`RevocationMode.Online` trên mạng khả dụng, fallback `NoCheck` không làm gãy mạng nội bộ bị chặn CRL), bỏ khóa cứng `ISRG Root X1/X2`.
  - **Windows 7 Root CA:** Vì bộ cài Inno Setup chạy với `PrivilegesRequired=lowest`, việc nạp bộ Root CA Cloudflare Universal SSL (`ISRG Root X1`, `ISRG Root X2`, `GTS Root R1`, `GTS Root R4`) vào `LocalMachine\Root` được thực hiện qua script chuẩn bị máy trạm quyền Admin (tách khỏi bộ cài thường). Nếu máy Win 7 cập nhật auto-update chưa nạp CA bị lỗi `UntrustedRoot`, client hiển thị cảnh báo rõ nguyên nhân cho IT.
- **Tin cậy `CF-Connecting-IP` phía Server (`server/src/auth.rs`):**
  - Trong `extract_client_ip(peer_addr, headers, trusted_proxies)`: chỉ sau khi xác thực `trusted_proxies.contains(&peer_ip)` (mặc định `127.0.0.1,::1` tại `server/src/config.rs`, cấu hình qua `TRUSTED_PROXY_IPS`), mới đọc lần lượt `CF-Connecting-IP` -> `X-Forwarded-For` -> `X-Real-IP` (bỏ qua nếu IP rỗng, sai cú pháp hoặc nằm trong `trusted_proxies`). Kết nối trực tiếp từ LAN không thuộc `trusted_proxies` bị bỏ qua hoàn toàn header `CF-Connecting-IP`.

### 7.2. Tách biệt kho dữ liệu (`endpoints.json` và `tofu-pins.json`)

- **`%LOCALAPPDATA%\PrintWork\endpoints.json`** (ghi nguyên tử qua file tạm + `File.Replace`; hỏng/rỗng tự phục hồi từ `trusted-endpoints.json`):
```json
{
  "schema_version": 1,
  "endpoints": [
    {
      "id": "lan-office",
      "label": "NAS Van Phong (10.0.0.10)",
      "base_url": "https://10.0.0.10:8443",
      "kind": "lan",
      "expected_deployment_id": null,
      "is_default": true
    },
    {
      "id": "lan-workshop",
      "label": "NAS Xuong (192.168.1.10)",
      "base_url": "https://192.168.1.10:8443",
      "kind": "lan",
      "expected_deployment_id": null,
      "is_default": true
    },
    {
      "id": "public-tunnel",
      "label": "Tu xa (pw.truongthinhads.vn)",
      "base_url": "https://pw.truongthinhads.vn",
      "kind": "tunnel",
      "expected_deployment_id": null,
      "is_default": true
    }
  ]
}
```
Giá trị `null` trong ví dụ biểu thị chưa có UUID triển khai do quản trị cấp. Danh mục nhúng hoặc GPO cung cấp UUID v4, tên TLS và pin được dùng để tự động xác minh các địa chỉ trùng origin. UUID ghi tay trong `endpoints.json` không cấp quyền đăng nhập. Xác nhận máy chủ tự thêm chỉ có hiệu lực trong phiên chạy ứng dụng. Nếu người dùng chọn ghi nhớ đăng nhập, origin đã xác nhận được lưu cùng UUID và phiên trong gói DPAPI hiện có. Khi mở lại ứng dụng, chỉ khôi phục origin còn trong danh sách và tiền kiểm lại trước khi dùng thông tin phiên.

- **`%LOCALAPPDATA%\PrintWork\tofu-pins.json`** (chỉ lưu pin LAN; `Khôi phục mặc định` không xóa file này):
```json
{
  "schema_version": 1,
  "pins": {
    "10.0.0.10:8443": { "cert_sha256": "<hex>", "first_seen_utc": "...", "last_seen_utc": "..." }
  }
}
```
- **Validate CRUD trong `SettingsDialog`:** Không cho thêm trùng `base_url` sau chuẩn hóa; không cho xóa mục cuối cùng (hiển thị nút `Khôi phục mặc định`); đồng bộ danh sách sang `LoginViewModel` sau khi bấm `Lưu`; hiển thị chuỗi SHA-256 chỉ đọc trong `Expander` nâng cao sẵn có của `SettingsDialog.xaml`.

### 7.3. Giao diện VS Code 2026 (`Dark.xaml`, `Light.xaml`) & `GridSplitter`

- **Bảng màu 76 khóa (`37 Color` + `39 SolidColorBrush`):** Giữ nguyên toàn bộ 76 tên khóa hiện có, cập nhật giá trị hex theo bảng màu VS Code 2026:
  - `Dark 2026` lõi: nền chính `#181818` (`PaperBg`), bề mặt panel `#1F1F1F` (`ReceiptSurface` / `ActivityBarBg`), bề mặt phụ `#252526` (`StubSurface`), viền `#2B2B2B` (`BorderHairline`), chữ chính `#CCCCCC` (`InkPrimary`), chữ phụ `#9D9D9D` (`InkMuted`), nhấn `#0078D4` (`StampAccent`), cảnh báo `#F14C4C` (`StampAlert`), đạt `#2EA043` (`StampOk`).
  - `Light 2026` lõi: nền chính `#F8F8F8` (`PaperBg`), bề mặt panel `#FFFFFF` (`ReceiptSurface`), bề mặt phụ `#F3F3F3` (`StubSurface` / `ActivityBarBg`), viền `#CECECE` (`BorderHairline`), chữ chính `#1F1F1F` (`InkPrimary`), chữ phụ `#595959` (`InkMuted`), nhấn `#005FB8` (`StampAccent`), cảnh báo `#C72E2E` (`StampAlert`), đạt `#1F7A45` (`StampOk`).
  - Cập nhật 9 màu khóa trong `ThemePolicyTests.cs` (`Light_Theme_Contains_All_Nine_Locked_Cool_Palette_Colors`) theo bảng `Light 2026`, và bổ sung kiểm tra tương phản `>= 3:1` cho viền và `GridSplitter` trên nền kề.
- **Pill 3 nút icon:** Giữ nguyên trên `SettingsDialog`, `OfficeShellWindow`, `WorkshopShellWindow`, bổ sung vào `LoginWindow.xaml`; `ThemePolicy.NormalizeThemeMode` giữ quy tắc `Auto -> Light` trên Windows 7.
- **`GridSplitter`:** Chuẩn hóa `ControlTemplate` trong `BaseStyles.xaml` (vùng chạm `6px`, vạch chia `1px` dùng `BorderHairline`, khi rê/kéo đổi thành `3px` dùng `StampAccent`, `UseLayoutRounding="True"`). Áp dụng nhấp đúp trả về kích thước mặc định và lưu `ActualWidth` đã kẹp biên (`min`/`max` theo từng view trên `1366x768`) vào `ClientConfig` (`LocalConfigStore.cs`).

### 7.4. Trình đọc trợ giúp ngoại tuyến Pure WPF (`?` / `F1`)

- **Định dạng cố định:** Sử dụng thuần **`client/src/PrintWork.Desktop/Resources/help-docs.json`** (khai báo `<EmbeddedResource>` trong `PrintWork.Desktop.csproj`), gồm 5 chương (`id`, `title`, `roles`, `screens`, `sections[]`).
- **Chuẩn hóa tìm kiếm tiếng Việt:** Thay `đ -> d`, `Đ -> D` trước khi tách dấu tổ hợp bằng `NormalizationForm.FormD` và loại bỏ `NonSpacingMark`.
- **Bảng ánh xạ ngữ cảnh `F1` / `?`:**
  - `LoginWindow` / `SettingsDialog` -> Chương 1 (`Đăng nhập & Kết nối`)
  - `OfficeShellWindow` (Tab Tạo/Điều phối lệnh) -> Chương 2 (`Tiếp nhận & Điều phối lệnh`)
  - `WorkshopShellWindow` -> Chương 3 (`Vận hành in tại xưởng`)
  - `OfficeShellWindow` (Tab Báo cáo/Tra cứu m2) -> Chương 4 (`Tra cứu & Thống kê m2`)
  - Mặc định / phím tắt -> Chương 5 (`Phím tắt & Xử lý sự cố`)

### 7.5. Hạ tầng NAS DS923+ & Cloudflare (`deploy/docker-compose.yml`)

- Thêm dịch vụ `printwork-cloudflared` dưới `profiles: ["tunnel"]` sử dụng image ghim phiên bản `cloudflare/cloudflared:${CLOUDFLARED_VERSION:?CLOUDFLARED_VERSION must be pinned}` (cấm `:latest`), chạy `network_mode: host`, `restart: unless-stopped`, `mem_limit: 128m`, `pids_limit: 64`, `read_only: true`, `cap_drop: [ALL]`, `security_opt: [no-new-privileges:true]`, truyền `CLOUDFLARE_TUNNEL_TOKEN` từ `deploy/.env`, chạy lệnh `tunnel --no-autoupdate --protocol http2 run`.
- Trên Cloudflare Tunnel trỏ ingress `pw.truongthinhads.vn` về `http://127.0.0.1:8080` (`PUBLIC_LISTEN_ADDR` trên DS923+; từ Wave 7 tách riêng sang `http://127.0.0.1:8081` theo `TUNNEL_LISTEN_ADDR`), tạo duy nhất 1 CNAME `pw.truongthinhads.vn`; `server/src/events.rs` đã gửi SSE heartbeat `25s` (`< 30s`, `Cache-Control: no-cache`, `X-Accel-Buffering: no`) để tránh Cloudflare idle timeout `100s`.

---

## 8. Các phương án đã cân nhắc

| Hạng mục | Phương án đã chọn | Phương án loại bỏ | Lý do chọn |
| --- | --- | --- | --- |
| Truy cập từ xa | Cloudflare Tunnel (`pw.truongthinhads.vn`, `--protocol http2`) | Đổi tên Tailscale / Port Forwarding router | Không cần cài Tailscale ở client ngoài xưởng; không mở cổng WAN; tách biệt với `www.truongthinhads.vn`. |
| Quản lý máy chủ | `endpoints.json` CRUD trong `SettingsDialog` + giữ tiền kiểm `deployment_id` | CRUD trên `LoginWindow` hoặc bỏ kiểm tra `deployment_id` | Gọn màn hình đăng nhập hằng ngày, tách pin `tofu-pins.json` và chặn gửi nhầm mật khẩu AD. |
| Xác thực TLS | Split TLS (LAN dùng TOFU, public dùng OS Root CA) | Giữ pin Let's Encrypt cứng cho cả domain public | Cloudflare Universal SSL tự xoay CA; khóa cứng Let's Encrypt sẽ gãy kết nối khi xoay sang GTS. |
| Dò máy chủ | Probe `/api/health` song song tại `t=0` + `head-start` LAN `300ms` | Chờ tuần tự hoặc trì hoãn cố định mọi trường hợp | Không cộng trễ thừa khi người dùng ở ngoài văn phòng hoặc LAN lỗi nhanh. |
| Trợ giúp ngoại tuyến | Pure WPF `FlowDocument` + tệp `.json` nhúng | WebView2 hoặc parser Markdown tự viết | Chạy nhẹ trên Windows 7, đổi màu động theo theme 2026 và không phát sinh lỗi parser bảng. |

---

## 9. Rủi ro và biện pháp giảm thiểu

1. **Giả mạo header `CF-Connecting-IP` từ máy LAN:** Ràng buộc `extract_client_ip` chỉ đọc `CF-Connecting-IP` khi `peer_ip` thuộc `TRUSTED_PROXY_IPS` (`127.0.0.1,::1`).
2. **Cloudflare Tunnel ngắt kênh đẩy SSE/WS sau `100s` hoặc chặn upload `> 100 MiB`:** Gửi heartbeat SSE định kỳ `< 30s` và kiểm chứng thực tế trong Slice 6C; giữ luồng đẩy tệp thiết kế nặng qua SMB/LAN hoặc cảnh báo giới hạn kích thước khi đi qua Tunnel.
3. **Máy Windows 7 thiếu Root CA khi Cloudflare xoay chứng chỉ:** Cung cấp script quyền Admin nạp đủ bộ Root CA (`ISRG Root X1/X2`, `GTS Root R1/R4`) và báo lỗi `UntrustedRoot` rõ ràng trên client.
4. **Người dùng sửa hỏng `endpoints.json` hoặc xóa rỗng danh sách:** Dùng ghi nguyên tử (`temp` + `File.Replace`), chặn xóa mục cuối trên UI, và tự phục hồi từ `trusted-endpoints.json` nếu file JSON hỏng/rỗng.
5. **Thay đổi bảng màu phá unit test hoặc tụt tương phản trên Win 7:** Cập nhật đồng bộ `ThemePolicyTests.cs`, thêm check `>= 3:1` cho viền/`GridSplitter` và kiểm tra ảnh chụp `ui-smoke.ps1` ở `1366x768`.

---

## 10. Yêu cầu phi chức năng (NFRs)

- **Tương thích nền tảng:** Chạy bằng 1 bộ cài trên Windows 11, Windows 10 và Windows 7 (x64); ép TLS 1.2 (Schannel); thao tác đầy đủ ở độ phân giải `1366x768` và High-DPI trên Win 10/11.
- **Tiếp cận (WCAG 2.2 AA):** Văn bản đạt tương phản `>= 4.5:1`, viền và `GridSplitter` đạt `>= 3:1` trên cả `Dark 2026` và `Light 2026`, kiểm chứng tự động qua `ThemePolicyTests.cs` và `ui-smoke.ps1`.
- **Hiệu năng & bất đồng bộ:** Dò máy chủ chạy bất đồng bộ ngoài UI thread với timeout `1200ms`/probe và `head-start` LAN `300ms`; đổi theme cập nhật mọi cửa sổ đang mở trong cùng chu kỳ render.
- **An toàn hạ tầng:** Cô lập hoàn toàn khỏi `www.truongthinhads.vn`, Zone-level Cloudflare, đồng bộ `DS923+ <-> DS918+` và tác vụ dọn `#recycle`.

---

## 11. Kế hoạch triển khai chi tiết

### Slice 6A — Chủ đề VS Code 2026 & chuẩn hóa `GridSplitter`
- `client/src/PrintWork.Desktop/Themes/Dark.xaml` & `Light.xaml`: Cập nhật bảng màu VS Code `Dark 2026` / `Light 2026`, giữ nguyên 76 khóa tài nguyên (`37 Color` + `39 SolidColorBrush`).
- `client/src/PrintWork.Desktop/Themes/ThemeManager.cs` & `client/src/PrintWork.Desktop/Views/LoginWindow.xaml` / `.xaml.cs`: Bổ sung pill 3 nút icon cho `LoginWindow` và đồng bộ cập nhật trên mọi cửa sổ đang mở.
- `client/src/PrintWork.Desktop/Themes/BaseStyles.xaml`: Chuẩn hóa `ControlTemplate` cho `GridSplitter` (vùng chạm `6px`, vạch `1px` -> `3px` `StampAccent` khi rê/kéo, `UseLayoutRounding="True"`).
- 4 view có `GridSplitter`: `Views/Tabs/OrdersWorkspaceView.xaml`, `Views/WorkshopShellWindow.xaml`, `Views/Admin/AdminPrintersView.xaml`, `Views/Tabs/ReportsWorkspaceView.xaml` (cùng `.xaml.cs` và `LocalConfigStore.cs` để lưu độ rộng `ActualWidth` kẹp biên vào `ClientConfig` + xử lý nhấp đúp đặt lại mặc định).
- `client/tests/PrintWork.Core.Tests/ThemePolicyTests.cs`: Cập nhật 9 màu khóa của `Light.xaml` sang `Light 2026` và bổ sung test tương phản `>= 3:1` cho viền/thanh kéo.
- **Kiểm chứng:** `pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client`, `ui-smoke.ps1` và đọc ảnh PNG Light/Dark 2026 trên `1366x768`.

### Slice 6B — Trình đọc trợ giúp ngoại tuyến Pure WPF (`?` / `F1`)
- `client/src/PrintWork.Desktop/Resources/help-docs.json` & `client/src/PrintWork.Desktop/PrintWork.Desktop.csproj`: Tạo nội dung 5 chương tiếng Việt và khai báo `<EmbeddedResource>`.
- `client/src/PrintWork.Desktop/Services/HelpContentService.cs` & `client/src/PrintWork.Desktop/Views/HelpWindow.xaml` / `.xaml.cs`: Nạp JSON, hiển thị `FlowDocument` theo `DynamicResource`, lọc tìm kiếm bỏ dấu tiếng Việt (kể cả `đ`/`Đ`) và ánh xạ chương theo ngữ cảnh.
- `OfficeShellWindow.xaml`/`.cs`, `WorkshopShellWindow.xaml`/`.cs`, `LoginWindow.xaml`/`.cs`, `SettingsDialog.xaml`/`.cs`: Gắn nút `?` và phím tắt `F1`.
- `scripts/tooling/ui-smoke.ps1`: Thêm ảnh chụp `HelpWindow` Light/Dark vào `$expectedFiles`.
- **Kiểm chứng:** `verify.ps1 -Scope Repo,Client`, unit test tìm kiếm bỏ dấu (`đ`/`Đ`, rỗng, không kết quả) & ánh xạ `F1`, đọc ảnh PNG `HelpWindow`.

### Slice 6C — Cloudflare Tunnel `pw.truongthinhads.vn` trên DS923+
- `deploy/docker-compose.yml` & `deploy/.env.example`: Thêm dịch vụ `printwork-cloudflared` (`profiles: ["tunnel"]`, `network_mode: host`, ghim mặc định `CLOUDFLARED_VERSION`, yêu cầu token khi chạy cấu hình Tunnel, `--protocol http2`, `read_only: true`, `cap_drop: [ALL]`, `security_opt`, `mem_limit: 128m`).
- Cloudflare Tunnel / DNS: Tạo duy nhất 1 CNAME `pw.truongthinhads.vn` trỏ về `http://127.0.0.1:8080` (từ Wave 7 chuyển sang `http://127.0.0.1:8081` — `TUNNEL_LISTEN_ADDR`; **bắt buộc thông báo cho owner trước khi lưu cấu hình Cloudflare**).
- **Kiểm chứng:** `docker compose config`, `GET https://pw.truongthinhads.vn/api/health` (`200 OK`), kiểm chứng luồng SSE/WebSocket giữ kết nối qua Tunnel `> 120s`, và xác nhận `https://www.truongthinhads.vn` trả `200 OK`.

### Slice 6D — `endpoints.json`, `tofu-pins.json`, CRUD Cài đặt, Auto-HTTPS, Split TLS & `CF-Connecting-IP`
- `client/src/PrintWork.Desktop/trusted-endpoints.json`: Điền endpoint mặc định công ty kèm `expected_deployment_id` (hai tuyến DS923+ ở #242, tuyến xưởng còn chờ tên chứng chỉ).
- `client/src/PrintWork.Core/Services/LocalConfigStore.cs`: Mở rộng `TryNormalizeBaseUrl` (quy tắc gắn `:8443` vs `:443`), thêm đọc/ghi nguyên tử `endpoints.json` và phục hồi mặc định.
- `client/src/PrintWork.Core/Services/CertificatePinValidator.cs`: Tách `tofu-pins.json`, rẽ nhánh Split TLS (LAN TOFU vs public OS Root CA), bỏ khóa cứng Let's Encrypt.
- `client/src/PrintWork.Core/Services/RouteSelector.cs`, `ApiClient.cs`, `App.xaml.cs`, `LoginViewModel.cs`: Nạp danh mục từ `endpoints.json` kết hợp bắt buộc tiền kiểm `deployment_id`.
- `client/src/PrintWork.Desktop/Views/SettingsDialog.xaml`/`.cs` & `LoginWindow.xaml`/`.cs`: CRUD + `Khôi phục mặc định` và hiển thị SHA-256 chỉ đọc trong `Expander` của `SettingsDialog`; đồng bộ ComboBox + hộp thoại xác nhận `deployment_id` lạ trên `LoginWindow`.
- `server/src/auth.rs`: Cập nhật `extract_client_ip` ưu tiên đọc `CF-Connecting-IP` khi `peer_ip` thuộc `state.trusted_proxy_ips`.
- `client/tests/PrintWork.Core.Tests/TrustedRouteTests.cs` & Rust tests trong `server/src/auth.rs`: Test auto-HTTPS, CRUD + phục hồi mặc định giữ `tofu-pins.json`, tiền kiểm `deployment_id`, Split TLS và chống giả mạo `CF-Connecting-IP` từ LAN.
- **Kiểm chứng:** `pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Server,Client`.

### Slice 6E — Dò máy chủ song song ưu tiên LAN & Telemetry tuyến
- `client/src/PrintWork.Core/Services/RouteSelector.cs`: Cài đặt `head-start` LAN `300ms`, timeout `1200ms`/probe, tie-breaker theo RTT/thứ tự, và phát sự kiện/thuộc tính `ActiveTransportKind` (`LAN` | `Tunnel` | `Offline`).
- `OfficeShellWindow.xaml`/`.cs`, `WorkshopShellWindow.xaml`/`.cs`, `LoginWindow.xaml`/`.cs`: Hiển thị badge trạng thái tuyến kết nối hiện tại.
- `client/tests/PrintWork.Core.Tests/TrustedRouteTests.cs`: Test các ca biên (LAN phản hồi sau `200ms` vs Tunnel `50ms`, LAN lỗi nhanh trước `300ms`, tất cả tuyến timeout).
- **Kiểm chứng:** `pwsh -File scripts/tooling/verify.ps1 -Scope Repo,Client` và đọc ảnh PNG cập nhật.

---

## Chú giải thuật ngữ

- **DS923+ / DS918+:** Hai thiết bị NAS Synology trong hạ tầng PrintWork (DS923+ đặt tại văn phòng chạy server chính, DS918+ đặt tại xưởng đồng bộ một chiều qua Tailscale).
- **`#recycle`:** Thư mục thùng rác trên NAS Synology có tác vụ dọn định kỳ riêng, không được tác động.
- **Tailscale:** Mạng VPN nội bộ kết nối giữa hai NAS văn phòng và xưởng.
- **TOFU (Trust On First Use):** Cơ chế tin cậy chứng chỉ tự ký ở lần kết nối đầu tiên và lưu dấu vân tay để đối chiếu ở các lần sau.
- **Split TLS:** Tách chiến lược xác thực TLS giữa mạng LAN nội bộ (`tofu-pins.json`) và tên miền công cộng qua Cloudflare (Root CA của hệ điều hành).
- **CRUD:** Nhóm 4 thao tác Tạo, Đọc, Cập nhật, Xóa trên danh sách cấu hình máy chủ.
- **GridSplitter:** Thanh kéo giữa các vùng giao diện trong WPF cho phép người dùng điều chỉnh độ rộng/cao các panel.
- **`verify.ps1` / `ui-smoke.ps1`:** Các script kiểm tra tự động trong `scripts/tooling/` dùng để chạy lint, build, unit test và chụp ảnh màn hình UI Light/Dark.
