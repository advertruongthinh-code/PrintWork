//! Printer, material, post-process catalog, compatibility matrix, and app settings persistence.

use std::collections::HashSet;

use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};

use crate::domain::{Mm, NetworkZone, now_ms};
use crate::error::{AppError, ErrorCode};

use super::audit::insert_admin_audit_log;
use super::sessions::touch_session_network_zone_tx;
use super::{Db, is_unique_violation};

const DEFAULT_RETENTION_DAYS: i64 = 14;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PrinterRecord {
    pub id: i64,
    pub code: String,
    pub name: String,
    pub max_width_mm: i64,
    pub active: bool,
    pub sort_order: i64,
    pub created_at: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SimpleCatalogRecord {
    pub id: i64,
    pub name: String,
    pub active: bool,
    pub sort_order: i64,
    pub created_at: i64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CatalogDeleteAction {
    HardDeleted,
    Archived,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct CatalogDeleteResult {
    pub action: CatalogDeleteAction,
    pub id: i64,
}

impl Db {
    pub fn get_file_retention_days(&self) -> Result<i64, AppError> {
        Ok(self.get_file_retention_setting()?.0)
    }

    pub fn get_file_retention_setting(&self) -> Result<(i64, Option<NetworkZone>), AppError> {
        let conn = self.lock()?;
        let row: Option<(String, Option<String>)> = conn
            .query_row(
                "SELECT value, network_zone FROM app_settings WHERE key = 'file_retention_days'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()?;
        let (days, zone) = match row {
            Some((raw, zone_str)) => (
                raw.parse::<i64>().unwrap_or(DEFAULT_RETENTION_DAYS),
                zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
            ),
            None => (DEFAULT_RETENTION_DAYS, None),
        };
        Ok((days.clamp(0, 365), zone))
    }

    pub fn set_file_retention_days(
        &self,
        days: i64,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<(i64, Option<NetworkZone>), AppError> {
        if !(0..=365).contains(&days) {
            return Err(AppError::validation(
                "file_retention_days must be within 0..=365",
            ));
        }
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let existing: Option<(String, Option<String>)> = tx
            .query_row(
                "SELECT value, network_zone FROM app_settings WHERE key = 'file_retention_days'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()?;
        let val_str = days.to_string();
        if let Some((cur_val, cur_zone)) = existing
            && cur_val == val_str
        {
            return Ok((
                days,
                cur_zone.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
            ));
        }
        tx.execute(
            "INSERT INTO app_settings (key, value, updated_at, updated_by_username, network_zone)
             VALUES ('file_retention_days', ?1, ?2, ?3, ?4)
             ON CONFLICT(key) DO UPDATE SET
               value = excluded.value,
               updated_at = excluded.updated_at,
               updated_by_username = excluded.updated_by_username,
               network_zone = excluded.network_zone",
            params![val_str, now, actor_username, zone.as_str()],
        )?;
        insert_admin_audit_log(
            &tx,
            actor_username,
            "update_setting",
            "app_setting",
            "file_retention_days",
            zone,
            None,
            now,
        )?;
        touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        tx.commit()?;
        Ok((days, Some(zone)))
    }

    pub fn list_printers(&self) -> Result<Vec<PrinterRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, code, name, max_width_mm, active, sort_order, created_at
             FROM printers ORDER BY sort_order ASC, id ASC",
        )?;
        let rows = stmt
            .query_map([], map_printer_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn create_printer(
        &self,
        code: &str,
        name: &str,
        max_width_mm: u32,
        sort_order: i64,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<PrinterRecord, AppError> {
        let code = code.trim();
        let name = name.trim();
        if code.is_empty() || !code.is_ascii() {
            return Err(AppError::validation("printer code must be non-empty ASCII"));
        }
        if name.is_empty() {
            return Err(AppError::validation("printer name is required"));
        }
        let max_w = Mm::printer_max_width(max_width_mm)?;
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        if let Err(e) = tx.execute(
            "INSERT INTO printers (code, name, max_width_mm, active, sort_order, created_at)
             VALUES (?1, ?2, ?3, 1, ?4, ?5)",
            params![code, name, max_w.get() as i64, sort_order, now],
        ) {
            if is_unique_violation(&e) {
                return Err(AppError::validation("printer code already exists"));
            }
            return Err(e.into());
        }
        let id = tx.last_insert_rowid();
        insert_admin_audit_log(
            &tx,
            actor_username,
            "create_catalog",
            "printer",
            &id.to_string(),
            zone,
            None,
            now,
        )?;
        touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        let record = tx.query_row(
            "SELECT id, code, name, max_width_mm, active, sort_order, created_at FROM printers WHERE id = ?1",
            params![id],
            map_printer_row,
        )?;
        tx.commit()?;
        Ok(record)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn update_printer(
        &self,
        id: i64,
        name: Option<&str>,
        max_width_mm: Option<u32>,
        active: Option<bool>,
        sort_order: Option<i64>,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<PrinterRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let existing: Option<PrinterRecord> = tx
            .query_row(
                "SELECT id, code, name, max_width_mm, active, sort_order, created_at FROM printers WHERE id = ?1",
                params![id],
                map_printer_row,
            )
            .optional()?;
        let Some(cur) = existing else {
            return Err(AppError::new(
                ErrorCode::CatalogItemNotFound,
                "printer not found",
            ));
        };
        let next_name = match name {
            Some(n) => {
                let t = n.trim();
                if t.is_empty() {
                    return Err(AppError::validation("printer name cannot be empty"));
                }
                t.to_string()
            }
            None => cur.name.clone(),
        };
        let next_w = match max_width_mm {
            Some(w) => Mm::printer_max_width(w)?.get() as i64,
            None => cur.max_width_mm,
        };
        let next_active = active.unwrap_or(cur.active);
        let next_sort = sort_order.unwrap_or(cur.sort_order);
        if next_name == cur.name
            && next_w == cur.max_width_mm
            && next_active == cur.active
            && next_sort == cur.sort_order
        {
            return Ok(cur);
        }
        tx.execute(
            "UPDATE printers SET name = ?1, max_width_mm = ?2, active = ?3, sort_order = ?4 WHERE id = ?5",
            params![next_name, next_w, i64::from(next_active), next_sort, id],
        )?;
        insert_admin_audit_log(
            &tx,
            actor_username,
            "update_catalog",
            "printer",
            &id.to_string(),
            zone,
            None,
            now_ms(),
        )?;
        touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        let record = tx.query_row(
            "SELECT id, code, name, max_width_mm, active, sort_order, created_at FROM printers WHERE id = ?1",
            params![id],
            map_printer_row,
        )?;
        tx.commit()?;
        Ok(record)
    }

    pub fn list_materials(&self) -> Result<Vec<SimpleCatalogRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, name, active, sort_order, created_at FROM materials ORDER BY sort_order ASC, id ASC",
        )?;
        let rows = stmt
            .query_map([], map_simple_catalog_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn create_material(
        &self,
        name: &str,
        sort_order: i64,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<SimpleCatalogRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let rec = create_simple_catalog(
            &tx,
            "materials",
            "material",
            name,
            sort_order,
            actor_username,
            actor_session_id,
            zone,
        )?;
        tx.commit()?;
        Ok(rec)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn update_material(
        &self,
        id: i64,
        name: Option<&str>,
        active: Option<bool>,
        sort_order: Option<i64>,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<SimpleCatalogRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let rec = update_simple_catalog(
            &tx,
            "materials",
            "material",
            id,
            name,
            active,
            sort_order,
            actor_username,
            actor_session_id,
            zone,
        )?;
        tx.commit()?;
        Ok(rec)
    }

    pub fn list_post_processes(&self) -> Result<Vec<SimpleCatalogRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, name, active, sort_order, created_at FROM post_processes ORDER BY sort_order ASC, id ASC",
        )?;
        let rows = stmt
            .query_map([], map_simple_catalog_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn create_post_process(
        &self,
        name: &str,
        sort_order: i64,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<SimpleCatalogRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let rec = create_simple_catalog(
            &tx,
            "post_processes",
            "post_process",
            name,
            sort_order,
            actor_username,
            actor_session_id,
            zone,
        )?;
        tx.commit()?;
        Ok(rec)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn update_post_process(
        &self,
        id: i64,
        name: Option<&str>,
        active: Option<bool>,
        sort_order: Option<i64>,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<SimpleCatalogRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let rec = update_simple_catalog(
            &tx,
            "post_processes",
            "post_process",
            id,
            name,
            active,
            sort_order,
            actor_username,
            actor_session_id,
            zone,
        )?;
        tx.commit()?;
        Ok(rec)
    }

    pub fn get_printer_materials(&self, printer_id: i64) -> Result<Vec<i64>, AppError> {
        let conn = self.lock()?;
        ensure_printer_exists(&conn, printer_id)?;
        let mut stmt = conn.prepare(
            "SELECT material_id FROM printer_materials WHERE printer_id = ?1 ORDER BY material_id ASC",
        )?;
        let rows = stmt
            .query_map(params![printer_id], |row| row.get(0))?
            .collect::<Result<Vec<i64>, _>>()?;
        Ok(rows)
    }

    pub fn set_printer_materials(
        &self,
        printer_id: i64,
        material_ids: &[i64],
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<Vec<i64>, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        ensure_printer_exists(&tx, printer_id)?;
        let unique: HashSet<i64> = material_ids.iter().copied().collect();
        let mut sorted: Vec<i64> = unique.into_iter().collect();
        sorted.sort_unstable();

        let existing: Vec<i64> = {
            let mut stmt = tx.prepare(
                "SELECT material_id FROM printer_materials WHERE printer_id = ?1 ORDER BY material_id ASC",
            )?;
            stmt.query_map(params![printer_id], |row| row.get(0))?
                .collect::<Result<Vec<i64>, _>>()?
        };
        if existing == sorted {
            return Ok(sorted);
        }

        for mat_id in &sorted {
            let exists: Option<i64> = tx
                .query_row(
                    "SELECT id FROM materials WHERE id = ?1",
                    params![mat_id],
                    |row| row.get(0),
                )
                .optional()?;
            if exists.is_none() {
                return Err(AppError::new(
                    ErrorCode::CatalogItemNotFound,
                    format!("material {mat_id} not found"),
                ));
            }
        }
        tx.execute(
            "DELETE FROM printer_materials WHERE printer_id = ?1",
            params![printer_id],
        )?;
        for mat_id in &sorted {
            tx.execute(
                "INSERT INTO printer_materials (printer_id, material_id) VALUES (?1, ?2)",
                params![printer_id, mat_id],
            )?;
        }
        insert_admin_audit_log(
            &tx,
            actor_username,
            "update_printer_materials",
            "printer",
            &printer_id.to_string(),
            zone,
            Some(sorted.len() as i64),
            now_ms(),
        )?;
        touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        tx.commit()?;
        Ok(sorted)
    }
}

fn ensure_printer_exists(conn: &Connection, printer_id: i64) -> Result<(), AppError> {
    let exists: Option<i64> = conn
        .query_row(
            "SELECT id FROM printers WHERE id = ?1",
            params![printer_id],
            |row| row.get(0),
        )
        .optional()?;
    if exists.is_none() {
        return Err(AppError::new(
            ErrorCode::CatalogItemNotFound,
            "printer not found",
        ));
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)]
fn create_simple_catalog(
    tx: &rusqlite::Transaction<'_>,
    table: &str,
    target_type: &str,
    name: &str,
    sort_order: i64,
    actor_username: &str,
    actor_session_id: i64,
    zone: NetworkZone,
) -> Result<SimpleCatalogRecord, AppError> {
    let name = name.trim();
    if name.is_empty() {
        return Err(AppError::validation("catalog item name is required"));
    }
    let now = now_ms();
    let sql = format!(
        "INSERT INTO {table} (name, active, sort_order, created_at) VALUES (?1, 1, ?2, ?3)"
    );
    if let Err(e) = tx.execute(&sql, params![name, sort_order, now]) {
        if is_unique_violation(&e) {
            return Err(AppError::validation("catalog item name already exists"));
        }
        return Err(e.into());
    }
    let id = tx.last_insert_rowid();
    insert_admin_audit_log(
        tx,
        actor_username,
        "create_catalog",
        target_type,
        &id.to_string(),
        zone,
        None,
        now,
    )?;
    touch_session_network_zone_tx(tx, actor_session_id, zone)?;
    let select_sql =
        format!("SELECT id, name, active, sort_order, created_at FROM {table} WHERE id = ?1");
    tx.query_row(&select_sql, params![id], map_simple_catalog_row)
        .map_err(Into::into)
}

#[allow(clippy::too_many_arguments)]
fn update_simple_catalog(
    tx: &rusqlite::Transaction<'_>,
    table: &str,
    target_type: &str,
    id: i64,
    name: Option<&str>,
    active: Option<bool>,
    sort_order: Option<i64>,
    actor_username: &str,
    actor_session_id: i64,
    zone: NetworkZone,
) -> Result<SimpleCatalogRecord, AppError> {
    let select_sql =
        format!("SELECT id, name, active, sort_order, created_at FROM {table} WHERE id = ?1");
    let existing: Option<SimpleCatalogRecord> = tx
        .query_row(&select_sql, params![id], map_simple_catalog_row)
        .optional()?;
    let Some(cur) = existing else {
        return Err(AppError::new(
            ErrorCode::CatalogItemNotFound,
            "catalog item not found",
        ));
    };
    let next_name = match name {
        Some(n) => {
            let t = n.trim();
            if t.is_empty() {
                return Err(AppError::validation("catalog item name cannot be empty"));
            }
            t.to_string()
        }
        None => cur.name.clone(),
    };
    let next_active = active.unwrap_or(cur.active);
    let next_sort = sort_order.unwrap_or(cur.sort_order);
    if next_name == cur.name && next_active == cur.active && next_sort == cur.sort_order {
        return Ok(cur);
    }
    let update_sql =
        format!("UPDATE {table} SET name = ?1, active = ?2, sort_order = ?3 WHERE id = ?4");
    if let Err(e) = tx.execute(
        &update_sql,
        params![next_name, i64::from(next_active), next_sort, id],
    ) {
        if is_unique_violation(&e) {
            return Err(AppError::validation("catalog item name already exists"));
        }
        return Err(e.into());
    }
    insert_admin_audit_log(
        tx,
        actor_username,
        "update_catalog",
        target_type,
        &id.to_string(),
        zone,
        None,
        now_ms(),
    )?;
    touch_session_network_zone_tx(tx, actor_session_id, zone)?;
    tx.query_row(&select_sql, params![id], map_simple_catalog_row)
        .map_err(Into::into)
}

impl Db {
    pub fn delete_catalog_item(
        &self,
        kind: &str,
        id: i64,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<CatalogDeleteResult, AppError> {
        let (table, target_type, ref_sql) = match kind {
            "printers" => (
                "printers",
                "printer",
                "SELECT (SELECT COUNT(*) FROM orders WHERE printer_id = ?1)
                      + (SELECT COUNT(*) FROM printer_materials WHERE printer_id = ?1)",
            ),
            "materials" => (
                "materials",
                "material",
                "SELECT (SELECT COUNT(*) FROM orders WHERE material_id = ?1)
                      + (SELECT COUNT(*) FROM printer_materials WHERE material_id = ?1)",
            ),
            "post-processes" => (
                "post_processes",
                "post_process",
                "SELECT COUNT(*) FROM order_post_processes WHERE post_process_id = ?1",
            ),
            _ => {
                return Err(AppError::new(
                    ErrorCode::CatalogItemNotFound,
                    format!("unknown catalog kind: {kind}"),
                ));
            }
        };

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let exists_sql = format!("SELECT active FROM {table} WHERE id = ?1");
        let existing_active: Option<i64> = tx
            .query_row(&exists_sql, params![id], |row| row.get(0))
            .optional()?;
        let Some(active_flag) = existing_active else {
            return Err(AppError::new(
                ErrorCode::CatalogItemNotFound,
                "catalog item not found",
            ));
        };

        let ref_count: i64 = tx.query_row(ref_sql, params![id], |row| row.get(0))?;
        let action = if ref_count == 0 {
            let del_sql = format!("DELETE FROM {table} WHERE id = ?1");
            tx.execute(&del_sql, params![id])?;
            CatalogDeleteAction::HardDeleted
        } else if active_flag == 0 {
            return Ok(CatalogDeleteResult {
                action: CatalogDeleteAction::Archived,
                id,
            });
        } else {
            let arch_sql = format!("UPDATE {table} SET active = 0 WHERE id = ?1");
            tx.execute(&arch_sql, params![id])?;
            CatalogDeleteAction::Archived
        };

        let audit_action = match action {
            CatalogDeleteAction::HardDeleted => "hard_delete_catalog",
            CatalogDeleteAction::Archived => "archive_catalog",
        };
        insert_admin_audit_log(
            &tx,
            actor_username,
            audit_action,
            target_type,
            &id.to_string(),
            zone,
            None,
            now_ms(),
        )?;
        touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        tx.commit()?;
        Ok(CatalogDeleteResult { action, id })
    }
}

fn map_printer_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<PrinterRecord> {
    Ok(PrinterRecord {
        id: row.get(0)?,
        code: row.get(1)?,
        name: row.get(2)?,
        max_width_mm: row.get(3)?,
        active: row.get::<_, i64>(4)? != 0,
        sort_order: row.get(5)?,
        created_at: row.get(6)?,
    })
}

fn map_simple_catalog_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<SimpleCatalogRecord> {
    Ok(SimpleCatalogRecord {
        id: row.get(0)?,
        name: row.get(1)?,
        active: row.get::<_, i64>(2)? != 0,
        sort_order: row.get(3)?,
        created_at: row.get(4)?,
    })
}
