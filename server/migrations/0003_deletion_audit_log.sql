-- PrintWork migration v2 -> v3: permanent audit log for hard-deleted v0 drafts.
PRAGMA user_version = 3;

CREATE TABLE IF NOT EXISTS deletion_audit_log (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL,
    order_code TEXT NOT NULL,
    deleted_by_username TEXT NOT NULL,
    deleted_by_display_name TEXT NOT NULL,
    reason TEXT,
    snapshot_json TEXT NOT NULL,
    deleted_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_deletion_audit_log_deleted_at ON deletion_audit_log(deleted_at DESC);
CREATE INDEX IF NOT EXISTS idx_deletion_audit_log_order_id ON deletion_audit_log(order_id);
