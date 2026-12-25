-- Client v2 Lat 0: session AD SIDs, atomic role-mapping change intent/history, and publish_intent hold_reason.
BEGIN;

ALTER TABLE sessions ADD COLUMN ad_sids_json TEXT;

CREATE TABLE IF NOT EXISTS role_mapping_change (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    operation_id TEXT NOT NULL UNIQUE,
    old_revision TEXT NOT NULL,
    new_revision TEXT NOT NULL,
    phase TEXT NOT NULL CHECK (phase IN ('prepared', 'committed'))
);

CREATE TABLE IF NOT EXISTS role_mapping_history (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    operation_id TEXT NOT NULL UNIQUE,
    created_at INTEGER NOT NULL,
    actor_username TEXT NOT NULL,
    network_zone TEXT NOT NULL CHECK (network_zone IN ('office_lan', 'workshop_lan', 'external_internet')),
    old_revision TEXT NOT NULL,
    new_revision TEXT NOT NULL,
    old_hash TEXT NOT NULL,
    new_hash TEXT NOT NULL,
    old_json TEXT NOT NULL CHECK (length(CAST(old_json AS BLOB)) <= 1048576),
    new_json TEXT NOT NULL CHECK (length(CAST(new_json AS BLOB)) <= 1048576)
);

CREATE INDEX IF NOT EXISTS idx_role_mapping_history_created
    ON role_mapping_history (created_at DESC, id DESC);

ALTER TABLE pending_recycle_paths ADD COLUMN hold_reason TEXT NULL;

PRAGMA user_version = 8;

COMMIT;
