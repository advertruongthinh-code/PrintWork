-- Client UI overhaul S1: expected delivery time on orders and post-process name snapshot on monthly report items.
BEGIN;

ALTER TABLE orders ADD COLUMN expected_delivery_at INTEGER NULL;

CREATE INDEX IF NOT EXISTS idx_orders_expected_delivery
    ON orders (expected_delivery_at)
    WHERE expected_delivery_at IS NOT NULL;

ALTER TABLE monthly_report_items ADD COLUMN post_process_names TEXT NOT NULL DEFAULT '';

-- Backfill legacy snapshots from the current catalog names (sorted, joined with ", ").
UPDATE monthly_report_items
SET post_process_names = COALESCE(
    (
        SELECT group_concat(names.name, ', ')
        FROM (
            SELECT pp.name AS name
            FROM order_post_processes opp
            JOIN post_processes pp ON pp.id = opp.post_process_id
            WHERE opp.order_id = monthly_report_items.order_id
            ORDER BY pp.name ASC
            LIMIT -1
        ) AS names
    ),
    ''
);

PRAGMA user_version = 7;

COMMIT;
