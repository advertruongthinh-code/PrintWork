-- Issue #210: who closed a month (a person or the server) and which orders changed after each closing.
BEGIN IMMEDIATE;

ALTER TABLE monthly_reports ADD COLUMN kind TEXT NOT NULL DEFAULT 'manual' CHECK (kind IN ('manual','auto'));
-- 0: orders changed before monthly_report_changes existed, so their number is unknown.
ALTER TABLE monthly_reports ADD COLUMN changes_tracked INTEGER NOT NULL DEFAULT 1 CHECK (changes_tracked IN (0, 1));
UPDATE monthly_reports SET changes_tracked = 0 WHERE has_post_finalize_changes = 1;

-- No foreign key on order_id: an order deleted later stays counted and this table never blocks the deletion.
CREATE TABLE IF NOT EXISTS monthly_report_changes (
    report_id INTEGER NOT NULL REFERENCES monthly_reports (id) ON DELETE CASCADE,
    order_id INTEGER NOT NULL,
    PRIMARY KEY (report_id, order_id)
) WITHOUT ROWID;

-- Every order change looks up the closed versions that hold the order.
CREATE INDEX IF NOT EXISTS idx_monthly_report_items_order
    ON monthly_report_items (order_id);

PRAGMA user_version = 10;

COMMIT;
