//! Dropzone inbox and pending cleanup persistence.

use std::collections::BTreeMap;

use rusqlite::{OptionalExtension, params};

use crate::domain::{NetworkZone, now_ms};
use crate::error::AppError;

use super::Db;
use super::audit::insert_admin_audit_log;
use super::sessions::{require_active_session_tx, touch_session_network_zone_tx};

#[derive(Debug, Clone)]
pub struct StagedDropzoneItem {
    pub rel_path: String,
    pub added_by_username: String,
    pub added_by_display_name: String,
    pub added_at: i64,
}

impl Db {
    pub fn list_attached_dropzone_map(&self) -> Result<BTreeMap<String, String>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT dropzone_rel_path, code FROM orders
             WHERE dropzone_rel_path IS NOT NULL
               AND published_at IS NULL
               AND status = 'pending'
               AND deleted_at IS NULL",
        )?;
        let mut map = BTreeMap::new();
        let mut rows = stmt.query([])?;
        while let Some(row) = rows.next()? {
            let path: String = row.get(0)?;
            let code: String = row.get(1)?;
            map.insert(path, code);
        }
        Ok(map)
    }

    pub fn list_dropzone_items(&self) -> Result<Vec<StagedDropzoneItem>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT rel_path, added_by_username, added_by_display_name, added_at
             FROM dropzone_items
             ORDER BY added_at DESC, rel_path ASC",
        )?;
        let rows = stmt
            .query_map([], |row| {
                Ok(StagedDropzoneItem {
                    rel_path: row.get(0)?,
                    added_by_username: row.get(1)?,
                    added_by_display_name: row.get(2)?,
                    added_at: row.get(3)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn add_dropzone_items(
        &self,
        rel_paths: &[String],
        actor_username: &str,
        actor_display_name: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<(Vec<String>, Vec<String>), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let now = now_ms();
        require_active_session_tx(&tx, actor_session_id, now)?;
        let mut added = Vec::new();
        let mut already_present = Vec::new();
        for rel in rel_paths {
            let changes = tx.execute(
                "INSERT OR IGNORE INTO dropzone_items (rel_path, added_by_username, added_by_display_name, added_at)
                 VALUES (?1, ?2, ?3, ?4)",
                params![rel, actor_username, actor_display_name, now],
            )?;
            if changes == 1 {
                added.push(rel.clone());
            } else {
                already_present.push(rel.clone());
            }
        }
        if !added.is_empty() {
            insert_admin_audit_log(
                &tx,
                actor_username,
                "dropzone_stage",
                "dropzone",
                "dropzone",
                zone,
                Some(added.len() as i64),
                now,
            )?;
            touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        }
        tx.commit()?;
        Ok((added, already_present))
    }

    pub fn remove_dropzone_items(
        &self,
        rel_paths: &[String],
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<(Vec<String>, Vec<String>), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let now = now_ms();
        require_active_session_tx(&tx, actor_session_id, now)?;
        let mut removed = Vec::new();
        let mut skipped_attached = Vec::new();
        for rel in rel_paths {
            let attached: Option<i64> = tx
                .query_row(
                    "SELECT id FROM orders
                     WHERE dropzone_rel_path = ?1
                       AND published_at IS NULL
                       AND status = 'pending'
                       AND deleted_at IS NULL
                     LIMIT 1",
                    params![rel],
                    |row| row.get(0),
                )
                .optional()?;
            if attached.is_some() {
                skipped_attached.push(rel.clone());
                continue;
            }
            let changes = tx.execute(
                "DELETE FROM dropzone_items WHERE rel_path = ?1",
                params![rel],
            )?;
            if changes > 0 {
                removed.push(rel.clone());
            }
        }
        if !removed.is_empty() {
            insert_admin_audit_log(
                &tx,
                actor_username,
                "dropzone_remove",
                "dropzone",
                "dropzone",
                zone,
                Some(removed.len() as i64),
                now,
            )?;
            touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        }
        tx.commit()?;
        Ok((removed, skipped_attached))
    }

    pub fn clear_pending_dropzone_cleanup(&self, order_id: i64) -> Result<(), AppError> {
        let conn = self.lock()?;
        conn.execute(
            "UPDATE orders SET pending_dropzone_cleanup_path = NULL WHERE id = ?1",
            params![order_id],
        )?;
        Ok(())
    }

    pub fn list_pending_dropzone_cleanups(&self) -> Result<Vec<(i64, String)>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, pending_dropzone_cleanup_path FROM orders
             WHERE pending_dropzone_cleanup_path IS NOT NULL",
        )?;
        let rows = stmt
            .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))?
            .collect::<Result<Vec<(i64, String)>, _>>()?;
        Ok(rows)
    }
}
