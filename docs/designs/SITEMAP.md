# SITEMAP

Index design artifact của PrintWork. Mỗi design đã duyệt thêm một dòng. EGM dùng file này để tìm tài liệu thay vì quét cả thư mục.

| Design | Trạng thái | Ngày | Nguồn | Ghi chú |
| --- | --- | --- | --- | --- |
| [lenh-san-xuat-va-bao-cao.md](lenh-san-xuat-va-bao-cao.md) | approved | 2026-10-29 | `.dev/egm/concepts_brief_order_number.md` | Addendum 29/10: mã `PW-YYYY-NNNNNN` cấp lúc tạo nháp, bảng đếm theo năm, `change_log`, bỏ polling, kênh office |
| [lenh-san-xuat-va-bao-cao-addendum-dashboard.md](lenh-san-xuat-va-bao-cao-addendum-dashboard.md) | draft | 2026-10-29 | `.dev/egm/concepts_brief_client_dashboard.md` | Dashboard thay bảng; bố cục dock `QDockWidget` kiểu dockview; tự cập nhật qua WebSocket; lọc ngày tạo; m² toàn xưởng cho văn phòng; hợp đồng test cho vòng lặp agent; chờ owner duyệt |

## Quy ước

- Tên tệp: `<feature>.md`, kebab-case.
- Trạng thái: `draft`, `reviewed`, `approved`, `implemented`, `superseded`.
- Design được ghi vào đây khi owner đồng ý lưu; cột Trạng thái ghi rõ `draft`, `reviewed`, `approved`.
- Nội dung mỗi dòng: link tệp, trạng thái, ngày duyệt, nguồn brainstorm.

## Chú giải thuật ngữ

- **design artifact**: tài liệu thiết kế đã duyệt, sống trong `docs/designs/`.
- **SITEMAP**: chỉ mục design của EGM.
- **superseded**: design đã bị design mới thay thế.




