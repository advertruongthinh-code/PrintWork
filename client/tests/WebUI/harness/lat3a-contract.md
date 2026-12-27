# Hợp đồng cầu nối Lát 3a (`/local/api`)

Nguồn: `docs/designs/printwork-client-v2-webui.md` mục 12, 14, 15. Mọi route giữ các lớp kiểm §1 như Lát 2: cookie phiên cục bộ, `Origin`, `X-PrintWork-Local-Token`, `X-PrintWork-Window`, `X-PrintWork-Document`. Ảnh gửi `window` và `document` trong query.

Lỗi luôn là `{error_code, message}`, `message = "Err_" + error_code`. Lỗi máy chủ giữ nguyên mã HTTP và `error_code`. Lỗi chung của mọi route:

| HTTP | `error_code` | Khi nào |
| --- | --- | --- |
| 400 | `validation_failed` | thiếu trường, sai kiểu, sai khoảng |
| 401 | `session_expired`, `session_revoked` | không còn phiên |
| 403 | `forbidden_role`, `network_zone_forbidden` | sai vai trò, sai vùng mạng |
| 404 | `not_found` | không có route hoặc đối tượng |
| 405 | `method_not_allowed` | sai phương thức |
| 409 | `stale_window`, `stale_view` | tài liệu cũ, bản nạp cũ |
| 413 | `payload_too_large` | thân vượt trần |
| 426 | `client_upgrade_required` | bản bắt buộc cập nhật |
| 502, 503 | `server_unreachable`, `server_unavailable` | mất kết nối |

Mục ghi (*) là đường do cầu nối đặt vì đặc tả không nêu tên đường.

## 1. Xưởng (chỉ `operator`)

### `GET /local/api/workshop/board` (*)

Tập tác nghiệp của chính nhân viên in: một lượt đọc `/api/orders` mặc định của máy chủ. Mất mạng thì trả bản đã lưu của đúng tài khoản và deployment.

```json
{
  "generation": 12, "complete": true, "truncated": false, "unsynced": false,
  "offline": false, "waiting_workshop_route": false, "watcher": "watching",
  "rows": [{
    "...": "đủ trường WebOrderRow của GET /local/api/orders, không có zone",
    "status": "sync | ready | done | cancelled",
    "printer_id": 1, "material_id": 2, "updated_at": 1797386400000,
    "file_state": "exists | missing | timed_out | invalid_path | unverified | null",
    "urgent": false, "can_complete": true,
    "outbox": null
  }],
  "outbox": { "pending": 0, "conflicts": 0, "locked": false, "suspended": false, "legacy": false },
  "hidden_alert_order_ids": [],
  "printers": ["Taimes T5"]
}
```

- `status` là cột Kanban. Khi đã kiểm tệp tại xưởng thì `exists` là `ready`, còn lại là `sync`; chưa kiểm (`file_state = null`) thì theo `ds918`.
- `outbox` của dòng: `{state, client_op_id, queued_at_ms, last_error}`, `state` là `pending_sync` hoặc `conflict`.
- `can_complete`: đang chờ, đã phát hành và chưa nằm trong hàng đợi.
- `hidden_alert_order_ids`: lệnh có cảnh báo nhưng không có trong `rows`.
- `watcher`: `idle`, `watching`, `faulted`. `printers`: tên máy in đang dùng, đúng thứ tự.

### `GET /local/api/orders`

Dữ liệu Lịch xưởng: cùng dạng Lát 2 (`load_id`, `generation`, `complete`, `truncated`, `unsynced`, `rows`), ba luồng trạng thái, `status` tính như bảng Kanban, không có nháp. Mất mạng thì trả dòng đã lưu với `load_id = null`, `complete = false`, `unsynced = true`.

### `GET /local/api/orders/{id}`

Như Lát 2 (chi tiết máy chủ kèm `row`), thêm `offline: true` khi lấy từ bản đã lưu.

### `POST /local/api/orders/{id}/seen`

Thân `{expected_file_version, delivery_id}`; `delivery_id` là đợt giao đang hiện (`my_delivery.delivery_id`), bỏ trường này khi chi tiết không có `my_delivery`. Chỉ gửi khi người dùng chủ động mở chi tiết. Trả `{order_id, file_version, seen_at, revision, ignored_stale}`; `ignored_stale = true` (phiên bản tệp hoặc đợt giao trên màn hình đã cũ) thì tải lại, host không ghi dấu và giữ cảnh báo. Lệnh có `my_delivery` thì host ghi dấu xuống đĩa rồi gửi `POST /api/deliveries/ack`; chưa gửi được (kể cả khi mất mạng) vẫn trả `200` với `seen_at = null` và gửi bù sau `15` giây hoặc khi nối lại. Lệnh không có `my_delivery` thì mất mạng trả `502 server_unreachable`. Chỉ xóa dấu cảnh báo của lệnh khi host vừa đọc được lệnh từ máy chủ và đúng đợt đang hiện; mở lúc mất mạng thì cảnh báo còn nguyên. Lệnh đã hoàn thành hoặc đã hủy mà còn `urgent` cũng gửi: host đọc lại lệnh, bỏ dấu trên máy này, không ghi gì lên máy chủ, trả `200` (mất mạng thì `502 server_unreachable`); cùng sự kiện đó không báo lại, sự kiện mới thì báo.

### `POST /local/api/orders/{id}/complete` và `POST /local/api/orders/batch/complete`

Thân một thẻ `{expected_revision}`; thân lô `{items: [{id, expected_revision}]}`, 1 đến 50 mục, không trùng ID. Luôn trả `200`, đúng thứ tự gửi:

```json
{ "results": [{ "id": 1, "client_op_id": "uuid", "status": "queued | completed | conflict | rejected",
  "error_code": null, "current_revision": 4, "current_file_version": 1 }] }
```

- Chỉ `completed` là máy chủ đã xác nhận. `queued` là đã lưu bền trên máy.
- `conflict`: `revision_conflict`, `file_version_conflict`, `offline_complete_conflict`, `batch_payload_mismatch`.
- `rejected`: `validation_failed`, `forbidden_role`, `order_not_found`, `order_immutable_in_status`, `file_missing_for_operation`, `deployment_mismatch`, `network_zone_forbidden`, `session_revoked`, `offline_outbox_locked`, `server_unreachable` (không có dữ liệu đã kiểm), `internal_error`.

### `GET /local/api/workshop/outbox` (*)

`{pending, conflicts, locked, suspended, legacy, items: [{order_id, order_code, state, client_op_id, queued_at_ms, client_completed_at_ms, retry_count, last_error}]}`.

### `POST /local/api/workshop/outbox/{order_id}/dismiss` (*)

Người dùng bỏ một mục xung đột sau khi đối chiếu. Trả như `GET`. `last_error` luôn là mã lỗi, trừ câu chữ còn lại trong tệp của bản cũ. Không có mục xung đột: `404 not_found`. Tệp hàng đợi bị khóa: `409 offline_outbox_locked`.

### Dùng chung với Văn phòng

`GET /local/api/orders/{id}/thumbnail`, `GET /local/api/catalogs`, `POST /local/api/smb/open`, `POST /local/api/smb/reveal` (chỉ `{order_id, file_version}`, gốc `SanXuat` của xưởng), `GET`, `PUT`, `DELETE /local/api/ui-layout`.

`GET /local/api/ui-layout` của nhân viên in có thêm `kanban: {group_by, sort_by, sort_direction, collapsed_columns, collapsed_groups, pinned_order_ids, card_mode, card_modes}`. `PUT` nhận `{patch: {kanban: {...}}}` với đủ tám trường. `group_by`: `none`, `printer`, `material`, `customer`; `sort_by`: `updated_at`, `delivery_at`, `area_m2`; `sort_direction`: `asc`, `desc`; `card_mode`: `full`, `compact`, `header`; `card_modes`: `[{order_id, mode}]` từ cũ tới mới, Core giữ 200 mục mới nhất. `table_id` nhận thêm `report-items`, `archive-orders`.

## 2. Báo cáo (`manager`, `coordinator`)

### `GET /local/api/reports/monthly?year_month=YYYY-MM`

```json
{ "load_id": "3", "year_month": "2026-12", "reconciliation": "not_finalized | matched | has_divergence",
  "live_total_orders": 2, "live_total_area_mm2": 100, "live_items": ["ReportSnapshotItem"],
  "reports": ["MonthlyReportRecord, revision_no giảm dần"],
  "performer_area": [{ "name": "-", "area_m2": 1.5, "orders": 1 }], "printer_area": [] }
```

`last_network_zone` và `network_zone` chỉ có với `manager`. Lượt nạp bị lượt mới thay: `409 stale_view`.

### `POST /local/api/reports/monthly/{year_month}/finalize`

Không thân. `201 {report, items}`. Không gửi lại khi mất phản hồi; đọc lại danh sách. `load_id` cũ hết hiệu lực.

Báo cáo đang mở khi mất kết nối đẩy không thấy thay đổi; kết nối lại thì có `local.refresh` với `scope = reports`.

### `POST /local/api/reports/monthly/{id}/xlsx`

Thân `{columns, sort}` tùy chọn, tối đa 1 KB. `columns`: khóa cột không trùng, theo thứ tự trong tệp, gồm đủ `code, customer, performer, area, doneAt`. `sort`: `[{key, dir: "asc" | "desc"}]`. Không thân thì đủ cột như trước. Mở hộp lưu của Windows, ghi toàn bộ dòng của bản chốt. `200 {saved: true | false}`. `id` phải thuộc danh sách `reports` đã đọc gần nhất, nếu không `404 not_found`. Lỗi ghi `500 export_write_failed`, hộp thoại khác đang mở `409 dialog_open`.

### `POST /local/api/reports/monthly/live/export`

`{format: "csv" | "xlsx", load_id, scope: "filtered" | "selection", order_ids, selected_ids, columns}`. `columns` tùy chọn, cùng luật và cùng năm cột bắt buộc như trên; `zone` chỉ có với `manager`. `order_ids` là toàn bộ dòng sau lọc theo thứ tự bảng, không trùng. `filtered` thì `selected_ids` rỗng; `selection` thì `selected_ids` khác rỗng và nằm trong `order_ids`. `200 {saved}`. Mã cũ: `409 stale_view`.

### `GET /local/api/export-templates`, `PUT`, `DELETE /local/api/export-templates/{uuid}`

Mẫu xuất của tài khoản đang đăng nhập (`manager`, `coordinator`). Cả ba trả `200 {supported, templates: [{id, name, screen: "orders" | "reports", filter, scope, sort: [{key, dir}], columns}]}`. `PUT` nhận một mẫu không có `id`; `scope` là `null` với `reports`. Tối đa 50 mẫu mỗi tài khoản, quá thì `400 validation_failed`. `supported: false` là máy chủ chưa có mẫu xuất.

### `GET /local/api/order-statistics?open=1`

Mọi lệnh chưa hoàn thành và chưa hủy, nhận từ bất kỳ ngày nào. Cùng dạng phản hồi với bảng theo kỳ.

## 3. Danh mục (`manager`, `coordinator`)

`{kind}` là `printers`, `materials`, `post-processes`.

| Route | Thân hoặc query | Trả |
| --- | --- | --- |
| `POST /local/api/catalogs/{kind}` | `{code, name, max_width_mm, sort_order}`; `code`, `max_width_mm` chỉ của máy in | `201` mục mới |
| `PATCH /local/api/catalogs/{kind}/{id}` | `{expected_token, name?, max_width_mm?, active?, sort_order?}`; khôi phục là `active: true` | `200` mục |
| `DELETE /local/api/catalogs/{kind}/{id}?expected_token=&expected_action=` | `expected_action` là `delete_action` đã xác nhận: `archived` hoặc `hard_deleted` | `200 {action, id}` |
| `PUT /local/api/catalogs/printers/{id}/materials` | `{material_ids, expected_token}`, mã của riêng ma trận | `200 {read_token, material_ids}` |

`409 revision_conflict` thì đọc lại `GET /local/api/catalogs` và xác nhận lại. `404 catalog_item_not_found`.

## 4. Quản trị (chỉ `manager`)

| Route | Thân | Trả |
| --- | --- | --- |
| `GET /local/api/admin/settings` | | `{file_retention_days, monthly_auto_close, network_zone}`; máy chủ cũ không gửi `monthly_auto_close` |
| `PUT /local/api/admin/settings` | `{file_retention_days}` hoặc `{monthly_auto_close}`, trường không gửi thì giữ nguyên | như trên |
| `GET /local/api/admin/sessions` | | `{items: [SessionRecord], current_session_id, active_by_zone: {office_lan, workshop_lan, external_internet}}` |
| `POST /local/api/admin/sessions/{id}/revoke` | không | `204` |
| `POST /local/api/admin/sessions/batch-revoke` | `{session_ids}`, 1 đến 100 | `{succeeded: [{session_id, outcome}], failed: [{session_id, status_code}]}` |
| `POST /local/api/admin/sessions/revoke-all` | không | `{revoked_count}` |
| `GET /local/api/admin/diagnostics` | | `AdminDiagnosticsResponse` |
| `GET /local/api/admin/role-mapping` | | `{schema_version, updated_utc, revision, hash, entries: [{sid, kind, role, display_name_snapshot}], revokes_changed_only}`; `revokes_changed_only` là `true` khi máy chủ chỉ đăng xuất người bị đổi quyền, máy chủ cũ không gửi |
| `PUT /local/api/admin/role-mapping` | `{schema_version: 1, expected_revision, entries}` | như `GET` (không có `revokes_changed_only`) thêm `reauth_required` (chính phiên đang lưu bị thu hồi), `sessions_revoked` (số phiên bị thu hồi) |

`PUT` ánh xạ: `409 revision_conflict` (giữ bản sửa để so), `409 role_mapping_drift`, `401 session_revoked`, `403 network_zone_forbidden`. Không tự gửi lại. Khi phiên kết thúc cùng một lần lưu, host chờ phản hồi của `PUT` rồi báo đúng một lần ở khay, đưa cửa sổ về Đăng nhập và gửi đúng một sự kiện `session_revoked` có `reason`; trang không tự báo thêm:

| `reason` | Khi nào |
| --- | --- |
| `role_mapping_changed` | `200` với `reauth_required = true`: đã lưu, chính phiên đang lưu bị thu hồi (máy chủ cũ thu hồi mọi phiên) |
| `role_mapping_not_saved` | `401`: máy chủ từ chối trước khi ghi, thường vì đăng nhập quá 15 phút |
| `role_mapping_unknown` | mất phản hồi hoặc lỗi 5xx: đăng nhập lại và kiểm tra bản đang áp dụng |
| không có | phiên kết thúc vì lý do khác |

Trước khi cho sửa, trang nên cảnh báo khi phiên hiện tại đã quá 15 phút: `created_at` của mục có `id = current_session_id` trong `GET /local/api/admin/sessions`.

## 5. Lưu trữ ZIP (`manager`, `coordinator`)

- Cả nhóm `/local/api/archives/`: thiếu phiên `401`, `operator` `403`, xét trước khi tìm route.
- `GET /local/api/archives/capabilities`: `{supported: false}` trên bản thật và khi chỉ có `--qa`; mọi đường khác của nhóm `404`.
- Chỉ `--qa --mock`: `{supported: true}` và `GET /local/api/archives/mock` trả `{archives: [{archive_id, rows: [WebOrderRow], details: {"<id>": OrderDetailResponse}}]}`; `details[id].events` là lịch sử.

## 6. Trợ giúp

`GET /local/api/help?screen=<id>&role=<role>` trả `{initial_chapter_id, chapters: [{id, title, screens, sections: [{heading, body, bullets}]}]}`, chỉ gồm chương của vai trò. `screen`: `login`, `settings`, `office-orders`, `office-reports`, `office-admin`, `office-system`, `workshop`, `help`. `role` khác vai trò của phiên: `403`. Màn hình của vai trò khác thì `initial_chapter_id` là chương đầu được đọc. Chưa đăng nhập chỉ đọc được `login` và `settings`, nếu không `401`.

## 7. Sự kiện trên `/local/api/lifecycle/stream`

| Sự kiện | Dữ liệu | Trang làm gì |
| --- | --- | --- |
| `local.refresh` | `{scope, generation}`; `scope` thêm `workshop`, `reports` | đọc lại `GET workshop/board` hoặc `GET reports/monthly` |
| `local.outbox` | `{pending, conflicts}` | cập nhật dải hàng đợi |
| `local.tray_added` | `{added, items}` | chọn sẵn tệp vừa thả vào cửa sổ này |
| `local.tray_drag` | `{over}` | tô xanh Khay và nút Khay khi rê tệp trên cửa sổ |
| `local.nas_status` | `{ds923, ds918, error}`: `online`, `offline`, `unknown`; `error` là `deployment_mismatch` hoặc null | `ds918` có giá trị ở phiên Xưởng |
| `order_urgent_alert` | tên trường máy chủ | thông báo; không ghi đã xem |
| `catalog.updated`, `orders_changed`, `order_deleted`, `session_revoked` | như Lát 2 | như Lát 2 |

## 8. Dữ liệu `--qa --mock`

`--qa-actor=mgr-1 | coord-1 | op-1`. Dữ liệu lấy từ `client/tests/fixtures/gh-filter-orders-fixture.json`, giống nhau ở mọi lượt chạy.

- `2026-12` chưa chốt; chốt trong lượt chạy rồi sửa một lệnh hoàn thành thì thành `has_divergence`. `2026-11` có hai bản chốt, chỉ bản cũ mang `has_post_finalize_changes`, nên là `matched`.
- `--qa-scenario=workshop-queue` vào thẳng `op-1` với một mục `pending_sync`, một mục `conflict` và một cảnh báo.
- `PUT` ánh xạ chỉ đổi nhãn thì giữ phiên; đổi `sid`, `kind` hoặc `role` thì thu hồi phiên của vai trò có dòng bị đổi hoặc gỡ, trừ phiên đang lưu; thêm dòng mới thì `sessions_revoked = 0`.
