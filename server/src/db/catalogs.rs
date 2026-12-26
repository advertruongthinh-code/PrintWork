//! Printer, material, post-process catalog, compatibility matrix, and app settings persistence.

use std::collections::HashSet;

use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};

use crate::domain::{Mm, NetworkZone, now_ms};
use crate::error::{AppError, ErrorCode};

use super::audit::insert_admin_audit_log;
use super::sessions::{require_active_session_tx, touch_session_network_zone_tx};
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

#[derive(Debug, Clone, Serialize)]
pub struct AdminSettings {
    pub file_retention_days: i64,
    /// Zone of the last `file_retention_days` change.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
    /// Off until a manager switches it on.
    pub monthly_auto_close: bool,
}

pub(super) fn read_admin_settings(conn: &Connection) -> Result<AdminSettings, AppError> {
    let read = |key: &str| -> Result<Option<(String, Option<String>)>, rusqlite::Error> {
        conn.query_row(
            "SELECT value, network_zone FROM app_settings WHERE key = ?1",
            params![key],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()
    };
    let (days, zone) = read("file_retention_days")?.unzip();
    Ok(AdminSettings {
        file_retention_days: days
            .and_then(|raw| raw.parse::<i64>().ok())
            .unwrap_or(DEFAULT_RETENTION_DAYS)
            .clamp(0, 365),
        network_zone: zone.flatten().and_then(|s| NetworkZone::parse(&s).ok()),
        monthly_auto_close: read("monthly_auto_close")?.is_some_and(|(value, _)| value == "true"),
    })
}

impl Db {
    pub fn get_file_retention_days(&self) -> Result<i64, AppError> {
        Ok(self.get_admin_settings()?.file_retention_days)
    }

    pub fn get_admin_settings(&self) -> Result<AdminSettings, AppError> {
        read_admin_settings(&*self.lock()?)
    }

    /// Changes only the settings given, all of them or none.
    pub fn set_admin_settings(
        &self,
        file_retention_days: Option<i64>,
        monthly_auto_close: Option<bool>,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<AdminSettings, AppError> {
        if file_retention_days.is_none() && monthly_auto_close.is_none() {
            return Err(AppError::validation(
                "file_retention_days or monthly_auto_close is required",
            ));
        }
        if file_retention_days.is_some_and(|days| !(0..=365).contains(&days)) {
            return Err(AppError::validation(
                "file_retention_days must be within 0..=365",
            ));
        }
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now)?;
        let before = read_admin_settings(&tx)?;
        let mut changes = Vec::new();
        if let Some(days) = file_retention_days
            && days != before.file_retention_days
        {
            changes.push(("update_setting", "file_retention_days", days.to_string()));
        }
        if let Some(enabled) = monthly_auto_close
            && enabled != before.monthly_auto_close
        {
            // The audit row has no value column, so the action says which way it was switched.
            let action = if enabled {
                "enable_setting"
            } else {
                "disable_setting"
            };
            changes.push((action, "monthly_auto_close", enabled.to_string()));
        }
        if changes.is_empty() {
            return Ok(before);
        }
        for (action, key, value) in &changes {
            tx.execute(
                "INSERT INTO app_settings (key, value, updated_at, updated_by_username, network_zone)
                 VALUES (?1, ?2, ?3, ?4, ?5)
                 ON CONFLICT(key) DO UPDATE SET
                   value = excluded.value,
                   updated_at = excluded.updated_at,
                   updated_by_username = excluded.updated_by_username,
                   network_zone = excluded.network_zone",
                params![key, value, now, actor_username, zone.as_str()],
            )?;
            insert_admin_audit_log(
                &tx,
                actor_username,
                action,
                "app_setting",
                key,
                zone,
                None,
                now,
            )?;
        }
        touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        let after = read_admin_settings(&tx)?;
        tx.commit()?;
        for (_, key, value) in &changes {
            tracing::info!(key, value, username = actor_username, "setting changed");
        }
        Ok(after)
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
        require_active_session_tx(&tx, actor_session_id, now)?;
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
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
        let record = update_printer_tx(
            &tx,
            id,
            name,
            max_width_mm,
            active,
            sort_order,
            actor_username,
            actor_session_id,
            zone,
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
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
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
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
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
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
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
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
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
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
        let result = set_printer_materials_tx(
            &tx,
            printer_id,
            material_ids,
            actor_username,
            actor_session_id,
            zone,
        )?;
        tx.commit()?;
        Ok(result)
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
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
        let result = delete_catalog_item_tx(&tx, kind, id, actor_username, actor_session_id, zone)?;
        tx.commit()?;
        Ok(result)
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

#[allow(clippy::too_many_arguments)]
fn update_printer_tx(
    tx: &rusqlite::Transaction<'_>,
    id: i64,
    name: Option<&str>,
    max_width_mm: Option<u32>,
    active: Option<bool>,
    sort_order: Option<i64>,
    actor_username: &str,
    actor_session_id: i64,
    zone: NetworkZone,
) -> Result<PrinterRecord, AppError> {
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
        tx,
        actor_username,
        "update_catalog",
        "printer",
        &id.to_string(),
        zone,
        None,
        now_ms(),
    )?;
    touch_session_network_zone_tx(tx, actor_session_id, zone)?;
    let record = tx.query_row(
            "SELECT id, code, name, max_width_mm, active, sort_order, created_at FROM printers WHERE id = ?1",
            params![id],
            map_printer_row,
        )?;
    Ok(record)
}

fn set_printer_materials_tx(
    tx: &rusqlite::Transaction<'_>,
    printer_id: i64,
    material_ids: &[i64],
    actor_username: &str,
    actor_session_id: i64,
    zone: NetworkZone,
) -> Result<Vec<i64>, AppError> {
    ensure_printer_exists(tx, printer_id)?;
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

    let printer_active: bool = tx.query_row(
        "SELECT active FROM printers WHERE id = ?1",
        params![printer_id],
        |row| row.get(0),
    )?;
    for mat_id in sorted.iter().filter(|id| !existing.contains(id)) {
        if !printer_active {
            return Err(AppError::validation(
                "cannot add links to an archived printer",
            ));
        }
        let exists: Option<bool> = tx
            .query_row(
                "SELECT active FROM materials WHERE id = ?1",
                params![mat_id],
                |row| row.get(0),
            )
            .optional()?;
        if exists == Some(false) {
            return Err(AppError::validation("cannot add an archived material"));
        }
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
        tx,
        actor_username,
        "update_printer_materials",
        "printer",
        &printer_id.to_string(),
        zone,
        Some(sorted.len() as i64),
        now_ms(),
    )?;
    touch_session_network_zone_tx(tx, actor_session_id, zone)?;
    Ok(sorted)
}

fn delete_catalog_item_tx(
    tx: &rusqlite::Transaction<'_>,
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
        tx,
        actor_username,
        audit_action,
        target_type,
        &id.to_string(),
        zone,
        None,
        now_ms(),
    )?;
    touch_session_network_zone_tx(tx, actor_session_id, zone)?;
    Ok(CatalogDeleteResult { action, id })
}

#[derive(Debug, Default, Deserialize)]
pub struct CatalogUpdate {
    pub name: Option<String>,
    pub max_width_mm: Option<u32>,
    pub active: Option<bool>,
    pub sort_order: Option<i64>,
}

fn catalog_table(kind: &str) -> Result<(&'static str, &'static str, &'static str), AppError> {
    match kind {
        "printers" => Ok((
            "printers",
            "printer",
            "SELECT (SELECT COUNT(*) FROM orders WHERE printer_id = ?1) + (SELECT COUNT(*) FROM printer_materials WHERE printer_id = ?1)",
        )),
        "materials" => Ok((
            "materials",
            "material",
            "SELECT (SELECT COUNT(*) FROM orders WHERE material_id = ?1) + (SELECT COUNT(*) FROM printer_materials WHERE material_id = ?1)",
        )),
        "post-processes" => Ok((
            "post_processes",
            "post_process",
            "SELECT COUNT(*) FROM order_post_processes WHERE post_process_id = ?1",
        )),
        _ => Err(AppError::new(
            ErrorCode::CatalogItemNotFound,
            "unknown catalog kind",
        )),
    }
}

fn catalog_generation(conn: &Connection, target_type: &str, id: i64) -> Result<i64, AppError> {
    Ok(conn.query_row(
        "SELECT COALESCE(MAX(id), 0) FROM admin_audit_log WHERE target_type = ?1 AND target_id = ?2",
        params![target_type, id.to_string()], |row| row.get(0),
    )?)
}

fn token(value: &Value) -> String {
    hex::encode(Sha256::digest(value.to_string().as_bytes()))
}

fn catalog_item_snapshot(conn: &Connection, kind: &str, id: i64) -> Result<Value, AppError> {
    let (table, target_type, refs_sql) = catalog_table(kind)?;
    let mut item = if kind == "printers" {
        conn.query_row(
            "SELECT id, code, name, max_width_mm, active, sort_order, created_at FROM printers WHERE id = ?1",
            params![id], map_printer_row,
        ).optional()?.map(|record| json!(record))
    } else {
        conn.query_row(
            &format!("SELECT id, name, active, sort_order, created_at FROM {table} WHERE id = ?1"),
            params![id], map_simple_catalog_row,
        ).optional()?.map(|record| json!(record))
    }.ok_or_else(|| AppError::new(ErrorCode::CatalogItemNotFound, "catalog item not found"))?;
    let refs: i64 = conn.query_row(refs_sql, params![id], |row| row.get(0))?;
    let links: Vec<i64> = match kind {
        "printers" => {
            let mut stmt = conn.prepare("SELECT material_id FROM printer_materials WHERE printer_id = ?1 ORDER BY material_id")?;
            stmt.query_map(params![id], |row| row.get(0))?
                .collect::<Result<_, _>>()?
        }
        "materials" => {
            let mut stmt = conn.prepare("SELECT printer_id FROM printer_materials WHERE material_id = ?1 ORDER BY printer_id")?;
            stmt.query_map(params![id], |row| row.get(0))?
                .collect::<Result<_, _>>()?
        }
        _ => Vec::new(),
    };
    // The audit generation prevents a change-and-revert from accepting an older read.
    item["read_token"] = json!(token(&json!([
        kind,
        item,
        refs,
        links,
        catalog_generation(conn, target_type, id)?
    ])));
    item["delete_action"] = json!(if refs == 0 {
        CatalogDeleteAction::HardDeleted
    } else {
        CatalogDeleteAction::Archived
    });
    Ok(item)
}

fn printer_materials_snapshot(conn: &Connection, printer_id: i64) -> Result<Value, AppError> {
    let printer = catalog_item_snapshot(conn, "printers", printer_id)?;
    let mut stmt = conn.prepare(
        "SELECT material_id FROM printer_materials WHERE printer_id = ?1 ORDER BY material_id",
    )?;
    let ids = stmt
        .query_map(params![printer_id], |row| row.get::<_, i64>(0))?
        .collect::<Result<Vec<_>, _>>()?;
    let mut stmt =
        conn.prepare("SELECT id, name, active, sort_order, created_at FROM materials ORDER BY id")?;
    let materials = stmt
        .query_map([], map_simple_catalog_row)?
        .collect::<Result<Vec<_>, _>>()?;
    let generation: i64 = conn.query_row(
        "SELECT COALESCE(MAX(id), 0) FROM admin_audit_log WHERE target_type = 'material'",
        [],
        |row| row.get(0),
    )?;
    Ok(
        json!({ "material_ids": ids, "read_token": token(&json!([printer, materials, generation])) }),
    )
}

fn check_catalog_token(snapshot: &Value, expected: &str) -> Result<(), AppError> {
    if expected.is_empty() || snapshot["read_token"].as_str() != Some(expected) {
        return Err(AppError::new(
            ErrorCode::RevisionConflict,
            "catalog changed; reload and compare before retrying",
        ));
    }
    Ok(())
}

impl Db {
    pub fn catalog_items_snapshot(&self, kind: &str) -> Result<Vec<Value>, AppError> {
        let (table, _, _) = catalog_table(kind)?;
        let mut conn = self.lock()?;
        let tx = conn.transaction()?;
        let mut stmt = tx.prepare(&format!("SELECT id FROM {table} ORDER BY sort_order, id"))?;
        let ids = stmt
            .query_map([], |row| row.get::<_, i64>(0))?
            .collect::<Result<Vec<_>, _>>()?;
        ids.into_iter()
            .map(|id| catalog_item_snapshot(&tx, kind, id))
            .collect()
    }

    pub fn catalog_item_snapshot(&self, kind: &str, id: i64) -> Result<Value, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction()?;
        catalog_item_snapshot(&tx, kind, id)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn update_catalog_checked(
        &self,
        kind: &str,
        id: i64,
        expected: &str,
        update: &CatalogUpdate,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<(Value, bool), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
        let before = catalog_item_snapshot(&tx, kind, id)?;
        check_catalog_token(&before, expected)?;
        let (table, target, _) = catalog_table(kind)?;
        if kind == "printers" {
            update_printer_tx(
                &tx,
                id,
                update.name.as_deref(),
                update.max_width_mm,
                update.active,
                update.sort_order,
                actor_username,
                actor_session_id,
                zone,
            )?;
        } else {
            update_simple_catalog(
                &tx,
                table,
                target,
                id,
                update.name.as_deref(),
                update.active,
                update.sort_order,
                actor_username,
                actor_session_id,
                zone,
            )?;
        }
        let after = catalog_item_snapshot(&tx, kind, id)?;
        let changed = before != after;
        tx.commit()?;
        Ok((after, changed))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn delete_catalog_checked(
        &self,
        kind: &str,
        id: i64,
        expected: &str,
        expected_action: CatalogDeleteAction,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<(CatalogDeleteResult, bool), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
        let before = catalog_item_snapshot(&tx, kind, id)?;
        check_catalog_token(&before, expected)?;
        if before["delete_action"] != json!(expected_action) {
            return Err(AppError::new(
                ErrorCode::RevisionConflict,
                "delete action changed; confirm again",
            ));
        }
        let result = delete_catalog_item_tx(&tx, kind, id, actor_username, actor_session_id, zone)?;
        let changed = result.action == CatalogDeleteAction::HardDeleted || before["active"] == true;
        tx.commit()?;
        Ok((result, changed))
    }

    pub fn printer_materials_snapshot(&self, printer_id: i64) -> Result<Value, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction()?;
        printer_materials_snapshot(&tx, printer_id)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn set_printer_materials_checked(
        &self,
        printer_id: i64,
        material_ids: &[i64],
        expected: &str,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<(Value, bool), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now_ms())?;
        let before = printer_materials_snapshot(&tx, printer_id)?;
        check_catalog_token(&before, expected)?;
        set_printer_materials_tx(
            &tx,
            printer_id,
            material_ids,
            actor_username,
            actor_session_id,
            zone,
        )?;
        let after = printer_materials_snapshot(&tx, printer_id)?;
        let changed = before != after;
        tx.commit()?;
        Ok((after, changed))
    }
}

#[cfg(test)]
mod concurrency_tests {
    use super::*;
    use crate::domain::RoleCode;

    const ZONE: NetworkZone = NetworkZone::OfficeLan;

    fn setup() -> Result<(Db, i64, i64, i64), AppError> {
        let db = Db::open_in_memory()?;
        let sess = db.create_session(
            "cat-test-tok",
            "boss",
            "Boss",
            RoleCode::Manager,
            "dev",
            ZONE,
            "h",
            None,
        )?;
        let printer = db.create_printer("P1", "Printer", 3200, 0, "boss", sess.id, ZONE)?;
        let material = db.create_material("Material", 0, "boss", sess.id, ZONE)?;
        Ok((db, printer.id, material.id, sess.id))
    }

    fn read_token(value: &Value) -> Result<&str, AppError> {
        value["read_token"]
            .as_str()
            .ok_or_else(|| AppError::internal("missing test token"))
    }

    fn assert_conflict<T>(result: Result<T, AppError>) {
        assert!(matches!(
            result,
            Err(AppError {
                code: ErrorCode::RevisionConflict,
                ..
            })
        ));
    }

    #[test]
    fn stale_updates_and_change_then_revert_are_rejected() -> Result<(), AppError> {
        let (db, printer, _, sid) = setup()?;
        let original = db.catalog_item_snapshot("printers", printer)?;
        let unchanged = db.update_catalog_checked(
            "printers",
            printer,
            read_token(&original)?,
            &CatalogUpdate::default(),
            "boss",
            sid,
            ZONE,
        )?;
        assert!(!unchanged.1);
        let changed = db.update_catalog_checked(
            "printers",
            printer,
            read_token(&original)?,
            &CatalogUpdate {
                name: Some("Renamed".into()),
                ..Default::default()
            },
            "boss",
            sid,
            ZONE,
        )?;
        assert!(changed.1);
        assert_conflict(db.update_catalog_checked(
            "printers",
            printer,
            read_token(&original)?,
            &CatalogUpdate::default(),
            "boss",
            sid,
            ZONE,
        ));
        let reverted = db.update_catalog_checked(
            "printers",
            printer,
            read_token(&changed.0)?,
            &CatalogUpdate {
                name: Some("Printer".into()),
                ..Default::default()
            },
            "boss",
            sid,
            ZONE,
        )?;
        assert_ne!(original["read_token"], reverted.0["read_token"]);
        assert_conflict(db.update_catalog_checked(
            "printers",
            printer,
            read_token(&original)?,
            &CatalogUpdate {
                active: Some(false),
                ..Default::default()
            },
            "boss",
            sid,
            ZONE,
        ));
        Ok(())
    }

    #[test]
    fn delete_reconfirms_action_and_restore_keeps_identity_and_links() -> Result<(), AppError> {
        let (db, printer, material, sid) = setup()?;
        db.set_printer_materials(printer, &[material], "boss", sid, ZONE)?;
        let linked = db.catalog_item_snapshot("materials", material)?;
        assert_eq!(linked["delete_action"], "archived");
        assert_conflict(db.delete_catalog_checked(
            "materials",
            material,
            read_token(&linked)?,
            CatalogDeleteAction::HardDeleted,
            "boss",
            sid,
            ZONE,
        ));
        let archived = db.delete_catalog_checked(
            "materials",
            material,
            read_token(&linked)?,
            CatalogDeleteAction::Archived,
            "boss",
            sid,
            ZONE,
        )?;
        assert!(archived.1);
        assert_eq!(db.get_printer_materials(printer)?, vec![material]);
        let snapshot = db.catalog_item_snapshot("materials", material)?;
        let noop = db.delete_catalog_checked(
            "materials",
            material,
            read_token(&snapshot)?,
            CatalogDeleteAction::Archived,
            "boss",
            sid,
            ZONE,
        )?;
        assert!(!noop.1);
        assert_conflict(db.update_catalog_checked(
            "materials",
            material,
            read_token(&linked)?,
            &CatalogUpdate {
                active: Some(true),
                ..Default::default()
            },
            "boss",
            sid,
            ZONE,
        ));
        let restored = db.update_catalog_checked(
            "materials",
            material,
            read_token(&snapshot)?,
            &CatalogUpdate {
                active: Some(true),
                ..Default::default()
            },
            "boss",
            sid,
            ZONE,
        )?;
        assert_eq!(restored.0["id"], material);
        assert_eq!(restored.0["active"], true);
        db.set_printer_materials(printer, &[], "boss", sid, ZONE)?;
        assert_conflict(db.delete_catalog_checked(
            "materials",
            material,
            read_token(&restored.0)?,
            CatalogDeleteAction::Archived,
            "boss",
            sid,
            ZONE,
        ));
        let unlinked = db.catalog_item_snapshot("materials", material)?;
        assert_eq!(unlinked["delete_action"], "hard_deleted");
        let deleted = db.delete_catalog_checked(
            "materials",
            material,
            read_token(&unlinked)?,
            CatalogDeleteAction::HardDeleted,
            "boss",
            sid,
            ZONE,
        )?;
        assert_eq!(deleted.0.action, CatalogDeleteAction::HardDeleted);
        Ok(())
    }

    #[test]
    fn compatibility_preserves_archived_links_and_rejects_new_inactive_links()
    -> Result<(), AppError> {
        let (db, printer, material, sid) = setup()?;
        let initial = db.printer_materials_snapshot(printer)?;
        let linked = db.set_printer_materials_checked(
            printer,
            &[material],
            read_token(&initial)?,
            "boss",
            sid,
            ZONE,
        )?;
        assert!(linked.1);
        assert_conflict(db.set_printer_materials_checked(
            printer,
            &[],
            read_token(&initial)?,
            "boss",
            sid,
            ZONE,
        ));
        let material_snapshot = db.catalog_item_snapshot("materials", material)?;
        db.delete_catalog_checked(
            "materials",
            material,
            read_token(&material_snapshot)?,
            CatalogDeleteAction::Archived,
            "boss",
            sid,
            ZONE,
        )?;
        assert_conflict(db.set_printer_materials_checked(
            printer,
            &[material],
            read_token(&linked.0)?,
            "boss",
            sid,
            ZONE,
        ));
        let archived_link = db.printer_materials_snapshot(printer)?;
        let noop = db.set_printer_materials_checked(
            printer,
            &[material],
            read_token(&archived_link)?,
            "boss",
            sid,
            ZONE,
        )?;
        assert!(!noop.1);
        let removed = db.set_printer_materials_checked(
            printer,
            &[],
            read_token(&archived_link)?,
            "boss",
            sid,
            ZONE,
        )?;
        let rejected = db.set_printer_materials_checked(
            printer,
            &[material],
            read_token(&removed.0)?,
            "boss",
            sid,
            ZONE,
        );
        assert!(matches!(
            rejected,
            Err(AppError {
                code: ErrorCode::ValidationFailed,
                ..
            })
        ));
        let active = db.create_material("Active", 0, "boss", sid, ZONE)?;
        let printer_snapshot = db.catalog_item_snapshot("printers", printer)?;
        db.update_catalog_checked(
            "printers",
            printer,
            read_token(&printer_snapshot)?,
            &CatalogUpdate {
                active: Some(false),
                ..Default::default()
            },
            "boss",
            sid,
            ZONE,
        )?;
        let snapshot = db.printer_materials_snapshot(printer)?;
        assert!(
            db.set_printer_materials_checked(
                printer,
                &[active.id],
                read_token(&snapshot)?,
                "boss",
                sid,
                ZONE
            )
            .is_err()
        );
        assert!(db.get_printer_materials(printer)?.is_empty());
        Ok(())
    }

    #[test]
    fn competing_writes_accept_only_one_read_token() -> Result<(), AppError> {
        let (db, printer, _, sid) = setup()?;
        let initial = db.catalog_item_snapshot("printers", printer)?;
        let expected = read_token(&initial)?.to_string();
        let barrier = std::sync::Arc::new(std::sync::Barrier::new(2));
        let workers: Vec<_> = ["One", "Two"]
            .into_iter()
            .map(|name| {
                let db = db.clone();
                let expected = expected.clone();
                let barrier = barrier.clone();
                std::thread::spawn(move || {
                    barrier.wait();
                    db.update_catalog_checked(
                        "printers",
                        printer,
                        &expected,
                        &CatalogUpdate {
                            name: Some(name.into()),
                            ..Default::default()
                        },
                        "boss",
                        sid,
                        ZONE,
                    )
                })
            })
            .collect();
        let mut accepted = 0;
        for worker in workers {
            match worker.join() {
                Ok(Ok(_)) => accepted += 1,
                Ok(Err(error)) => assert_eq!(error.code, ErrorCode::RevisionConflict),
                Err(_) => panic!("catalog test worker panicked"),
            }
        }
        assert_eq!(accepted, 1);
        Ok(())
    }
}
