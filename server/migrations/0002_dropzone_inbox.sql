-- Dropzone v2 explicit staging tray (shared across office clients; never deletes XuatFile on disk).

CREATE TABLE IF NOT EXISTS dropzone_items (
    rel_path TEXT PRIMARY KEY,
    added_by_username TEXT NOT NULL,
    added_by_display_name TEXT NOT NULL,
    added_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_dropzone_items_added_at ON dropzone_items(added_at DESC);

-- Preserve any active unpublished drafts from v1 in the staging tray and clear legacy XuatFile cleanup flags.
INSERT OR IGNORE INTO dropzone_items (rel_path, added_by_username, added_by_display_name, added_at)
SELECT dropzone_rel_path, assignee_username, assignee_display_name, created_at
FROM orders
WHERE dropzone_rel_path IS NOT NULL
  AND published_at IS NULL
  AND status = 'pending'
  AND deleted_at IS NULL;

UPDATE orders SET pending_dropzone_cleanup_path = NULL WHERE pending_dropzone_cleanup_path IS NOT NULL;

PRAGMA user_version = 2;
