-- Wave 5 migration: deployment identity guard, duplicate batch receipts, and pending recycle paths.
CREATE TABLE IF NOT EXISTS deployment_identity (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    deployment_id TEXT NOT NULL,
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS duplicate_batch_receipts (
    deployment_id TEXT NOT NULL,
    actor_username TEXT NOT NULL,
    batch_op_id TEXT NOT NULL,
    payload_sha256 TEXT NOT NULL,
    response_json TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    PRIMARY KEY (deployment_id, actor_username, batch_op_id)
);

CREATE TABLE IF NOT EXISTS pending_recycle_paths (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    order_id INTEGER NOT NULL,
    file_rel_path TEXT NOT NULL,
    kind TEXT NOT NULL CHECK (kind IN ('publish_intent', 'cancel_recycle')),
    source_identity TEXT,
    attempts INTEGER NOT NULL DEFAULT 0,
    last_error TEXT,
    created_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_pending_recycle_kind_created
    ON pending_recycle_paths (kind, created_at);

ALTER TABLE order_file_versions ADD COLUMN source_identity TEXT;

PRAGMA user_version = 4;
