# SITEMAP

Chỉ mục các tài liệu thiết kế đã duyệt (living specs) của PrintWork trên GitHub. Các bản nháp chưa duyệt được lưu trên Notion hoặc cục bộ trong `.dev/`, chỉ đưa vào đây sau khi owner duyệt.

| Design | Trạng thái | Ngày duyệt | Ghi chú |
| --- | --- | --- | --- |
| [lenh-san-xuat-va-bao-cao.md](lenh-san-xuat-va-bao-cao.md) | approved | 2026-10-29 | Đặc tả lõi: mã lệnh `PW-YYYY-NNNNNN`, SQLite, AD/Kerberos, WebSocket `change_log`, báo cáo tháng |

## Quy ước

- Tên tệp: `<feature>.md`, dạng kebab-case.
- Chỉ lưu tài liệu ở trạng thái `approved`, `implemented` hoặc `superseded` trên GitHub.
- Khi code thay đổi hành vi hoặc hợp đồng, cập nhật đồng bộ tài liệu thiết kế tương ứng.

## Chú giải thuật ngữ

- **living specs**: tài liệu thiết kế đã duyệt, luôn cập nhật khớp với code thật.
- **SITEMAP**: bảng chỉ mục các tài liệu thiết kế trong `docs/designs/`.
- **superseded**: tài liệu thiết kế đã bị bản mới hơn thay thế.
