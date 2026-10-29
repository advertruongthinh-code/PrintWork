-- PrintWork schema, first migration.
-- Timestamps are integer milliseconds since the Unix epoch, UTC.
-- Draft orders may be incomplete: publish-required columns stay nullable and
-- the publish gate is enforced by the server. The only required content column
-- is the assignee, filled from the session and never sent by the client.

CREATE TABLE printers (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    code TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    max_width_mm INTEGER NOT NULL CHECK (max_width_mm > 0),
    sort_order INTEGER NOT NULL DEFAULT 0,
    active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1))
);

CREATE TABLE materials (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    code TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0,
    active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1))
);

CREATE TABLE printer_materials (
    printer_id INTEGER NOT NULL REFERENCES printers (id) ON DELETE CASCADE,
    material_id INTEGER NOT NULL REFERENCES materials (id) ON DELETE CASCADE,
    PRIMARY KEY (printer_id, material_id)
);

CREATE TABLE post_process (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    code TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0,
    active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1))
);

-- order_code is a plain column written by the server at insert time, not a
-- generated column: changing the display format later must stay cheap.
CREATE TABLE orders (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    customer TEXT,
    assignee_username TEXT NOT NULL,
    assignee_display_name TEXT NOT NULL,
    performer_username TEXT,
    performer_display_name TEXT,
    received_at INTEGER,
    published_at INTEGER,
    done_at INTEGER,
    status TEXT NOT NULL DEFAULT 'not_started'
        CHECK (status IN ('not_started', 'done', 'cancelled')),
    length_mm INTEGER CHECK (length_mm IS NULL OR length_mm > 0),
    width_mm INTEGER CHECK (width_mm IS NULL OR width_mm > 0),
    quantity INTEGER CHECK (quantity IS NULL OR quantity > 0),
    area_mm2 INTEGER CHECK (area_mm2 IS NULL OR area_mm2 > 0),
    area_m2 REAL CHECK (area_m2 IS NULL OR (area_m2 > 0 AND area_m2 <= 100000)),
    printer_id INTEGER REFERENCES printers (id),
    material_id INTEGER REFERENCES materials (id),
    file_rel_path TEXT,
    path_created_at INTEGER,
    dim_unit TEXT NOT NULL DEFAULT 'mm'
        CHECK (dim_unit IN ('mm', 'cm', 'm')),
    area_unit TEXT NOT NULL DEFAULT 'm2'
        CHECK (area_unit IN ('mm2', 'cm2', 'm2')),
    order_year INTEGER NOT NULL,
    order_seq INTEGER NOT NULL CHECK (order_seq BETWEEN 1 AND 999999999),
    order_code TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    UNIQUE (order_year, order_seq)
);

CREATE UNIQUE INDEX idx_orders_code ON orders (order_code);
CREATE INDEX idx_orders_assignee ON orders (assignee_username, status);
CREATE INDEX idx_orders_performer ON orders (performer_username, status);
CREATE INDEX idx_orders_status_done ON orders (status, done_at);
CREATE INDEX idx_orders_created_at ON orders (created_at);

CREATE TABLE order_post_process (
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE CASCADE,
    post_process_id INTEGER NOT NULL REFERENCES post_process (id) ON DELETE CASCADE,
    PRIMARY KEY (order_id, post_process_id)
);

CREATE TABLE status_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE CASCADE,
    from_status TEXT NOT NULL CHECK (from_status IN ('not_started', 'done', 'cancelled')),
    to_status TEXT NOT NULL CHECK (to_status IN ('not_started', 'done', 'cancelled')),
    expected_status TEXT NOT NULL CHECK (expected_status IN ('not_started', 'done', 'cancelled')),
    reason_code TEXT,
    reason_label TEXT,
    reason_source TEXT NOT NULL DEFAULT 'CATALOG'
        CHECK (reason_source IN ('CATALOG', 'USER', 'MANAGER')),
    actor TEXT NOT NULL,
    occurred_at INTEGER NOT NULL,
    command_id TEXT NOT NULL,
    UNIQUE (order_id, command_id)
);

CREATE INDEX idx_status_events_order ON status_events (order_id, occurred_at);

CREATE TABLE order_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE CASCADE,
    before_json TEXT,
    after_json TEXT,
    reason_code TEXT,
    reason_label TEXT,
    actor TEXT NOT NULL,
    occurred_at INTEGER NOT NULL,
    command_id TEXT NOT NULL UNIQUE
);

CREATE INDEX idx_order_events_order ON order_events (order_id, occurred_at);

CREATE TABLE order_versions (
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE CASCADE,
    version INTEGER NOT NULL CHECK (version > 0),
    snapshot_json TEXT NOT NULL,
    reason_code TEXT,
    reason_label TEXT,
    actor TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    PRIMARY KEY (order_id, version)
);

CREATE TABLE devices (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    username TEXT NOT NULL,
    name TEXT NOT NULL,
    last_seen_at INTEGER,
    last_acked_seq INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX idx_devices_username ON devices (username);

CREATE TABLE delivery_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE CASCADE,
    device_id INTEGER NOT NULL REFERENCES devices (id) ON DELETE CASCADE,
    delivery_seq INTEGER NOT NULL,
    state TEXT NOT NULL CHECK (state IN ('queued', 'sent', 'delivered', 'seen', 'superseded')),
    occurred_at INTEGER NOT NULL,
    last_sent_at INTEGER,
    command_id TEXT,
    UNIQUE (order_id, device_id, delivery_seq)
);

CREATE INDEX idx_delivery_events_device ON delivery_events (device_id, state);

CREATE TABLE sessions (
    token_hash TEXT PRIMARY KEY,
    username TEXT NOT NULL,
    role TEXT NOT NULL CHECK (role IN ('manager', 'coordinator', 'operator')),
    role_checked_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL
);

CREATE INDEX idx_sessions_expires_at ON sessions (expires_at);

CREATE TABLE reason_catalog (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    kind TEXT NOT NULL CHECK (kind IN ('status', 'delete', 'revision')),
    code TEXT NOT NULL,
    label TEXT NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0,
    active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1)),
    UNIQUE (kind, code)
);

CREATE TABLE reports (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    type TEXT NOT NULL CHECK (type IN ('auto', 'auto_revision', 'manual')),
    period TEXT,
    version INTEGER NOT NULL CHECK (version > 0),
    range_from INTEGER,
    range_to INTEGER,
    created_at INTEGER NOT NULL,
    created_by TEXT NOT NULL,
    anchor_at INTEGER,
    row_count INTEGER NOT NULL DEFAULT 0,
    total_m2 REAL NOT NULL DEFAULT 0,
    UNIQUE (period, version)
);

-- report_lines snapshots the code and the year so a closed report can be
-- printed again after the order row is gone.
CREATE TABLE report_lines (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    report_id INTEGER NOT NULL REFERENCES reports (id) ON DELETE CASCADE,
    order_id INTEGER NOT NULL,
    order_code TEXT NOT NULL,
    order_year INTEGER NOT NULL,
    performer_username TEXT,
    performer_display_name TEXT,
    area_mm2 INTEGER NOT NULL CHECK (area_mm2 >= 0),
    area_m2 REAL NOT NULL,
    quantity INTEGER NOT NULL,
    done_at INTEGER NOT NULL
);

CREATE INDEX idx_report_lines_report ON report_lines (report_id);
CREATE INDEX idx_report_lines_order ON report_lines (order_id);

CREATE TABLE archive_packages (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    path TEXT NOT NULL,
    period_from TEXT NOT NULL,
    period_to TEXT NOT NULL,
    row_count INTEGER NOT NULL,
    checksum TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending'
        CHECK (status IN ('pending', 'done', 'cancelled')),
    created_by TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    UNIQUE (period_from, period_to)
);

CREATE TABLE commands (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    command_id TEXT NOT NULL UNIQUE,
    type TEXT NOT NULL,
    order_id INTEGER,
    payload_json TEXT NOT NULL,
    actor TEXT NOT NULL,
    applied_at INTEGER NOT NULL,
    result TEXT
);

CREATE TABLE settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL,
    updated_at INTEGER NOT NULL,
    updated_by TEXT NOT NULL
);

-- One row per year. The sequence is allocated inside BEGIN IMMEDIATE and is
-- never reused, so a deleted order leaves a permanent gap.
CREATE TABLE order_number_counters (
    order_year INTEGER PRIMARY KEY,
    last_seq INTEGER NOT NULL CHECK (last_seq BETWEEN 1 AND 999999999)
);

-- Append-only resume source. Rows survive order deletion so an offline client
-- learns that the order is gone.
CREATE TABLE change_log (
    seq INTEGER PRIMARY KEY AUTOINCREMENT,
    kind TEXT NOT NULL CHECK (kind IN
        ('draft_created', 'published', 'status_changed', 'edited', 'deleted', 'archived')),
    order_id INTEGER NOT NULL,
    order_code TEXT NOT NULL,
    assignee_username TEXT,
    performer_username TEXT,
    occurred_at INTEGER NOT NULL
);

CREATE INDEX idx_change_log_order ON change_log (order_id);

-- Factory defaults for the three reason catalogs. Managers can edit, hide or
-- reorder them later; events keep the label they were written with.
INSERT INTO reason_catalog (kind, code, label, sort_order) VALUES
    ('status', 'wrong_file', 'Sai file', 10),
    ('status', 'customer_change', 'Khách đổi yêu cầu', 20),
    ('status', 'machine_issue', 'Máy lỗi', 30),
    ('status', 'reprint', 'In lại', 40),
    ('status', 'other', 'Khác', 90),
    ('delete', 'duplicate', 'Trùng lệnh', 10),
    ('delete', 'created_by_mistake', 'Tạo nhầm', 20),
    ('delete', 'other', 'Khác', 90),
    ('revision', 'wrong_size', 'Sai kích thước', 10),
    ('revision', 'wrong_quantity', 'Sai số lượng', 20),
    ('revision', 'wrong_material', 'Sai vật liệu', 30),
    ('revision', 'other', 'Khác', 90);
