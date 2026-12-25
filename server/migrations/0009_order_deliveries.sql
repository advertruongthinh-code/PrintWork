-- ADR #211: delivery waves on orders and the sent/received/seen milestones of each workshop PC.
BEGIN IMMEDIATE;

ALTER TABLE orders ADD COLUMN delivery_seq INTEGER NOT NULL DEFAULT 0 CHECK (delivery_seq >= 0);
ALTER TABLE orders ADD COLUMN last_dispatched_at INTEGER NULL;
ALTER TABLE orders ADD COLUMN last_dispatch_reason TEXT NULL CHECK (last_dispatch_reason IS NULL OR last_dispatch_reason IN (
    'file_replaced','printer_changed','reopened','spec_changed','reassigned'
));

UPDATE orders SET delivery_seq = 1, last_dispatched_at = COALESCE(file_published_at, published_at)
WHERE published_at IS NOT NULL AND delivery_seq = 0;

CREATE TABLE IF NOT EXISTS order_deliveries (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    delivery_id TEXT NOT NULL UNIQUE,
    order_id INTEGER NOT NULL REFERENCES orders (id) ON DELETE RESTRICT,
    delivery_seq INTEGER NOT NULL CHECK (delivery_seq >= 1),
    file_version INTEGER NOT NULL CHECK (file_version >= 1),
    performer_username TEXT NOT NULL,
    device_id TEXT NOT NULL CHECK (
        length(device_id) BETWEEN 1 AND 64 AND lower(device_id) NOT IN ('unknown', 'pc-unknown')
    ),
    sent_at INTEGER NOT NULL,
    received_at INTEGER NULL,
    seen_at INTEGER NULL,
    seen_queued_offline INTEGER NOT NULL DEFAULT 0 CHECK (seen_queued_offline IN (0, 1)),
    superseded_at INTEGER NULL,
    superseded_reason TEXT NULL CHECK (superseded_reason IS NULL OR superseded_reason IN (
        'file_replaced','printer_changed','reopened','spec_changed','reassigned','cancelled','soft_deleted'
    )),
    last_network_zone TEXT NULL CHECK (last_network_zone IS NULL OR last_network_zone IN (
        'office_lan','workshop_lan','external_internet'
    )),
    UNIQUE (order_id, delivery_seq, device_id)
);

CREATE INDEX IF NOT EXISTS idx_order_deliveries_order_wave ON order_deliveries (order_id, delivery_seq);
CREATE INDEX IF NOT EXISTS idx_order_deliveries_device_active
    ON order_deliveries (performer_username, device_id) WHERE superseded_at IS NULL;

PRAGMA user_version = 9;

COMMIT;
