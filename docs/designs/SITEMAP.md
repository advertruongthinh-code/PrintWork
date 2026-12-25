# SITEMAP

Chỉ mục các tài liệu thiết kế đã duyệt (living specs) của PrintWork trên GitHub. Các bản nháp chưa duyệt được lưu cục bộ trong `.dev/`, chỉ đưa vào đây sau khi owner duyệt.

| Design | Trạng thái | Ngày duyệt | Ghi chú |
| --- | --- | --- | --- |
| [lenh-san-xuat-va-bao-cao.md](lenh-san-xuat-va-bao-cao.md) | superseded | 2026-10-29 | Bản v0 lưu trữ tại tag `v0-legacy-2026-11-21`; thay thế bởi `printwork-v1-rebuild.md` |
| [printwork-v1-rebuild.md](printwork-v1-rebuild.md) | approved | 2026-11-22 | Đặc tả PrintWork v1.0: lệnh 1-1, `Dropzone` -> `SanXuat/<YYYY-MM-DD>/` + `#recycle`, Dual-NAS trên RAM, Rust `axum` + WPF `.NET 4.8`; đã duyệt phụ lục 2 NAS + Tailscale Funnel + Chịu đứt WAN + tuyến LAN văn phòng DS923+ :8443 + Dropzone v2 kéo thả/chọn nhiều tệp (không xóa XuatFile) ngày 2026-11-23 |
| [client-ux-upgrade.md](client-ux-upgrade.md) | approved | 2026-11-24 | Tác giả: `advertruongthinh-code` — Nâng cấp thuần client (`PrintWork.Core`, `PrintWork.Desktop`, `PrintWork.Core.Tests`): lọc kiểu Access, xuất `.xlsx` 2 sheet, Tab 3 6 mục con + Thống kê chéo 2 chặng, dòng `New Record` đồng nhất và sắp xếp cột v2 (đã duyệt sau Chặng 9 Vòng 2) |
| [printwork-v1x-ux-overhaul.md](printwork-v1x-ux-overhaul.md) | approved | 2026-11-26 | Tác giả: `advertruongthinh-code` — Đặc tả v1.x về ghi nhớ phiên, dò tuyến tin cậy và kênh đẩy tự chuyển, ảnh xem trước, Bảng/Dropzone Văn phòng, Thẻ Xưởng, xóa cứng Nháp và thao tác hàng loạt. |
| [printwork-v1x-wave6-connectivity-ui.md](printwork-v1x-wave6-connectivity-ui.md) | approved | 2026-11-27 | Đặc tả Wave 6 (Slices 6A-6E): Cloudflare Tunnel `pw.truongthinhads.vn`, `endpoints.json` tách `tofu-pins.json`, CRUD & Khôi phục mặc định trong `SettingsDialog`, dò LAN song song, theme VS Code Dark/Light 2026, chuẩn hóa `GridSplitter` và trợ giúp ngoại tuyến Pure WPF (`?` / `F1`). |
| [printwork-v1x-wave7-network-zone-and-columns.md](printwork-v1x-wave7-network-zone-and-columns.md) | approved | 2026-11-28 | Tác giả `advertruongthinh-code`. Slices 7A–7D gồm listener tunnel riêng, chỉ cho nhân viên in vào qua DS918+, lưu nguồn thao tác theo yêu cầu và ẩn/hiện cột DataGrid. |
| [printwork-v1x-deployer-and-ad-role-mapping.md](printwork-v1x-deployer-and-ad-role-mapping.md) | approved | 2026-11-29 | Tác giả `advertruongthinh-code`. `PrintWork.Deployer` (Bootstrap/Upgrade, ký `deploy-manifest.json`, sao lưu có phiên bản, xóa 3 mức, khôi phục) và phân vai trò AD theo `objectSid` (`role-mapping.json`). Lát 0 đến 5; chủ dự án duyệt ngày 2026-11-29, các bản sửa sau rà soát lại giai đoạn 9 vẫn nằm trong phạm vi đã duyệt. |
| [printwork-v1x-client-ui-overhaul.md](printwork-v1x-client-ui-overhaul.md) | approved | 2026-12-02 | Tác giả `advertruongthinh-code`. Giai đoạn 1 (Slices S1–S8): Hệ thống thiết kế Claude Code 1:1 pha Brand Cam & Navy (wordmark `PrintWork`, Float `0px` sát mép `Ctrl+B`, nút 3 chế độ, xác nhận tại chỗ), chọn kiểu Explorer + Marquee + `ColumnFilterPopup`, `Dropzone` xóa nhanh, Lịch giao tối giản + `Thống kê ngày`, Xưởng Kanban 4 cột liền khít + nhóm thu gọn + thẻ thích ứng, Danh mục Access, `expected_delivery_at` (12h AM/PM), vá `validate_reason` và hấp thụ `#25`. |
| [printwork-v1x-catalog-and-order-statistics.md](printwork-v1x-catalog-and-order-statistics.md) | approved | 2026-12-05 | Phụ lục S7–S8: danh mục theo Máy in, thời điểm hoàn thành, thống kê và Excel, Lịch Tuần và QA chung (#35, #43, #44, #42, #36). |
| [agent-model-routing.md](agent-model-routing.md) | approved | 2026-12-06 | Routing model/effort theo vai cho Claude, Gemini, Codex; hook chặn lệch bảng, Fable phải được duyệt. |
| [agent-intake-tiers.md](agent-intake-tiers.md) | approved | 2026-12-07 | ADR #83: cửa tiếp nhận (làm rõ, khảo sát, báo mức) và mức Nhẹ/Vừa/Nặng theo hậu quả, máy chấm sàn theo tệp thật. |
| [printwork-client-v2-webui.md](printwork-client-v2-webui.md) | approved | 2026-12-25 | Tác giả: `advertruongthinh-code` — Client v2 (lõi `.NET 4.8` + Embedded Web UI `127.0.0.1`, WebView2 Win10/11 & Chrome 109 Win7), mở rộng RBAC Danh mục cho Điều phối viên, `GET/PUT /api/admin/role-mapping` (`office_lan`), Migration `0008`, bộ lọc nâng cao kiểu GitHub & cổng CI (ADR #128, Lát 0–3b). |
| [printwork-v1x-delivery-milestones.md](printwork-v1x-delivery-milestones.md) | approved | 2026-12-25 | Tác giả: `advertruongthinh-code` — Giao lệnh ba mốc theo từng máy xưởng (đã gửi, đã nhận, đã xem): Migration `0009`, `POST /api/deliveries/ack`, quy tắc gửi bù của Client v2, [mẫu Lệnh tới xưởng](mockups/printwork-client-v2-delivery-mockup.html) và ma trận `T01`–`T13` cho mốc M3a (ADR #211). |

## Quy ước

- Tên tệp: `<feature>.md`, dạng kebab-case.
- Chỉ lưu tài liệu ở trạng thái `approved`, `implemented` hoặc `superseded` trên GitHub.
- Khi code thay đổi hành vi hoặc hợp đồng, cập nhật đồng bộ tài liệu thiết kế tương ứng.

## Chú giải thuật ngữ

- **living specs**: tài liệu thiết kế đã duyệt, luôn cập nhật khớp với code thật.
- **SITEMAP**: bảng chỉ mục các tài liệu thiết kế trong `docs/designs/`.
- **superseded**: tài liệu thiết kế đã bị bản mới hơn thay thế.

## Quy chuẩn giao diện và mockup tham chiếu

| Tài liệu | Vai trò | Ghi chú |
| --- | --- | --- |
| [DESIGN.md](../../DESIGN.md) | Quy chuẩn hệ thống thiết kế PrintWork v2 | Token Sáng/Tối, chữ, bố cục và thành phần chuẩn trích từ mẫu Office |
| [docs/designs/mockups/README.md](mockups/README.md) | Chỉ mục bộ mockup tham chiếu đã duyệt | Bản đồ màn hình Office, Xưởng, Đăng nhập và Deployer v2 |
