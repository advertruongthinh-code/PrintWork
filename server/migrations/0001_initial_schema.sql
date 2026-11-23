PRAGMA journal_mode = WAL;

BEGIN IMMEDIATE;

CREATE TABLE IF NOT EXISTS printers (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    code TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    max_width_mm INTEGER NOT NULL CHECK (max_width_mm > 0 AND max_width_mm <= 100000),
    active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1)),
    sort_order INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS materials (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL UNIQUE,
    active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1)),
    sort_order INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS printer_materials (
    printer_id INTEGER NOT NULL REFERENCES printers (id) ON DELETE RESTRICT,
    material_id INTEGER NOT NULL REFERENCES materials (id) ON DELETE RESTRICT,
    PRIMARY KEY (printer_id, material_id)
);

CREATE TABLE IF NOT EXISTS post_processes (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    name TEXT NOT NULL UNIQUE,
    active INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1)),
    sort_order INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS sessions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    token_hash TEXT NOT NULL UNIQUE,
    username TEXT NOT NULL,
    display_name TEXT NOT NULL,
    role_code TEXT NOT NULL CHECK (role_code IN ('manager', 'coordinator', 'operator')),
    device_id TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL,
    revoked_at INTEGER NULL,
    revoked_by TEXT NULL
);

CREATE TABLE IF NOT EXISTS app_settings (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL,
    updated_at INTEGER NOT NULL,
    updated_by_username TEXT NOT NULL
);

INSERT OR IGNORE INTO app_settings (key, value, updated_at, updated_by_username)
VALUES ('file_retention_days', '14', 0, 'system');

CREATE TABLE IF NOT EXISTS order_sequences (
    year INTEGER PRIMARY KEY,
    last_seq INTEGER NOT NULL CHECK (last_seq >= 0)
);

CREATE TABLE IF NOT EXISTS orders (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    code TEXT NOT NULL UNIQUE,
    customer_name TEXT NULL,
    assignee_username TEXT NOT NULL,
    assignee_display_name TEXT NOT NULL,
    performer_username TEXT NULL,
    performer_display_name TEXT NULL,
    received_date TEXT NULL,
    printer_id INTEGER NULL REFERENCES printers (id) ON DELETE RESTRICT,
    material_id INTEGER NULL REFERENCES materials (id) ON DELETE RESTRICT,
    width_mm INTEGER NULL CHECK (width_mm IS NULL OR (width_mm > 0 AND width_mm <= 100000)),
    height_mm INTEGER NULL CHECK (height_mm IS NULL OR (height_mm > 0 AND height_mm <= 1000000)),
    quantity INTEGER NULL CHECK (quantity IS NULL OR quantity > 0),
    area_mm2 INTEGER NULL CHECK (area_mm2 IS NULL OR area_mm2 > 0),
    dim_unit TEXT NOT NULL DEFAULT 'mm' CHECK (dim_unit IN ('mm', 'cm', 'm')),
    area_unit TEXT NOT NULL DEFAULT 'm2' CHECK (area_unit IN ('mm2', 'cm2', 'm2')),
    path_source_type TEXT NULL CHECK (path_source_type IS NULL OR path_source_type IN ('dropzone', 'manual')),
    dropzone_rel_path TEXT NULL,
    pending_dropzone_cleanup_path TEXT NULL,
    file_rel_path TEXT NULL,
    file_version INTEGER NOT NULL DEFAULT 0 CHECK (file_version >= 0),
    published_at INTEGER NULL,
    file_published_at INTEGER NULL,
    status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'done', 'cancelled')),
    seen_at INTEGER NULL,
    done_at INTEGER NULL,
    deleted_at INTEGER NULL,
    notes TEXT NULL,
    revision INTEGER NOT NULL DEFAULT 1 CHECK (revision >= 1),
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS order_file_versions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE RESTRICT,
    version_no INTEGER NOT NULL CHECK (version_no >= 1),
    path_source_type TEXT NOT NULL CHECK (path_source_type IN ('dropzone', 'manual')),
    file_name TEXT NOT NULL,
    file_rel_path TEXT NOT NULL,
    published_at INTEGER NOT NULL,
    published_by_display_name TEXT NOT NULL,
    UNIQUE (order_id, version_no)
);

CREATE TABLE IF NOT EXISTS order_post_processes (
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE RESTRICT,
    post_process_id INTEGER NOT NULL REFERENCES post_processes (id) ON DELETE RESTRICT,
    PRIMARY KEY (order_id, post_process_id)
);

CREATE TABLE IF NOT EXISTS order_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE RESTRICT,
    event_type TEXT NOT NULL CHECK (
        event_type IN (
            'draft_created',
            'draft_duplicated',
            'published',
            'file_replaced',
            'printer_changed',
            'edited',
            'completed',
            'reopened',
            'cancelled',
            'soft_deleted',
            'offline_complete_conflict'
        )
    ),
    actor_username TEXT NOT NULL,
    actor_display_name TEXT NOT NULL,
    reason_code TEXT NULL,
    reason_text TEXT NULL,
    before_json TEXT NULL,
    after_json TEXT NULL,
    client_op_id TEXT NULL,
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS monthly_reports (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    year_month TEXT NOT NULL,
    revision_no INTEGER NOT NULL CHECK (revision_no >= 1),
    created_by_username TEXT NOT NULL,
    created_by_display_name TEXT NOT NULL,
    total_orders INTEGER NOT NULL CHECK (total_orders >= 0),
    total_area_mm2 INTEGER NOT NULL CHECK (total_area_mm2 >= 0),
    has_post_finalize_changes INTEGER NOT NULL DEFAULT 0 CHECK (has_post_finalize_changes IN (0, 1)),
    created_at INTEGER NOT NULL,
    UNIQUE (year_month, revision_no)
);

CREATE TABLE IF NOT EXISTS monthly_report_items (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    report_id INTEGER NOT NULL REFERENCES monthly_reports (id) ON DELETE RESTRICT,
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE RESTRICT,
    order_code TEXT NOT NULL,
    customer_name TEXT NOT NULL,
    assignee_username TEXT NOT NULL,
    assignee_display_name TEXT NOT NULL,
    performer_username TEXT NOT NULL,
    performer_display_name TEXT NOT NULL,
    printer_code TEXT NOT NULL,
    printer_name TEXT NOT NULL,
    material_name TEXT NOT NULL,
    width_mm INTEGER NOT NULL CHECK (width_mm > 0),
    height_mm INTEGER NOT NULL CHECK (height_mm > 0),
    quantity INTEGER NOT NULL CHECK (quantity > 0),
    area_mm2 INTEGER NOT NULL CHECK (area_mm2 > 0),
    done_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_orders_queue
    ON orders (status, deleted_at, done_at);
CREATE INDEX IF NOT EXISTS idx_orders_performer
    ON orders (performer_username, status, deleted_at);
CREATE INDEX IF NOT EXISTS idx_orders_file_rel_path
    ON orders (file_rel_path);
CREATE INDEX IF NOT EXISTS idx_order_events_order
    ON order_events (order_id, created_at);
CREATE UNIQUE INDEX IF NOT EXISTS idx_order_events_client_op
    ON order_events (client_op_id)
    WHERE client_op_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_sessions_username
    ON sessions (username, revoked_at);
CREATE INDEX IF NOT EXISTS idx_sessions_device
    ON sessions (device_id, revoked_at);
CREATE INDEX IF NOT EXISTS idx_monthly_report_items_report
    ON monthly_report_items (report_id);

PRAGMA user_version = 1;

COMMIT;
