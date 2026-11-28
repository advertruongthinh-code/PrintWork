-- Wave 7 migration: network zone tracking columns and admin_audit_log.
BEGIN;

ALTER TABLE sessions
    ADD COLUMN created_network_zone TEXT CHECK (created_network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));
ALTER TABLE sessions
    ADD COLUMN last_network_zone TEXT CHECK (last_network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));

ALTER TABLE orders
    ADD COLUMN last_network_zone TEXT CHECK (last_network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));

ALTER TABLE order_events
    ADD COLUMN network_zone TEXT CHECK (network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));

ALTER TABLE order_file_versions
    ADD COLUMN network_zone TEXT CHECK (network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));

ALTER TABLE deletion_audit_log
    ADD COLUMN network_zone TEXT CHECK (network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));

ALTER TABLE monthly_reports
    ADD COLUMN network_zone TEXT CHECK (network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));

ALTER TABLE app_settings
    ADD COLUMN network_zone TEXT CHECK (network_zone IN ('office_lan', 'workshop_lan', 'external_internet'));

CREATE TABLE IF NOT EXISTS admin_audit_log (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    created_at INTEGER NOT NULL,
    actor_username TEXT NOT NULL,
    action_type TEXT NOT NULL,
    target_type TEXT NOT NULL,
    target_id TEXT NOT NULL,
    network_zone TEXT NOT NULL CHECK (network_zone IN ('office_lan', 'workshop_lan', 'external_internet')),
    affected_count INTEGER
);

CREATE INDEX IF NOT EXISTS idx_admin_audit_created
    ON admin_audit_log (created_at DESC, id DESC);

PRAGMA user_version = 5;

COMMIT;
