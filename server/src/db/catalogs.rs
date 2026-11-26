//! Printer, material, post-process catalog, compatibility matrix, and app settings persistence.

use std::collections::HashSet;

use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};

use crate::domain::{Mm, now_ms};
use crate::error::{AppError, ErrorCode};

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

impl Db {
    pub fn get_file_retention_days(&self) -> Result<i64, AppError> {
        let conn = self.lock()?;
        let raw: Option<String> = conn
            .query_row(
                "SELECT value FROM app_settings WHERE key = 'file_retention_days'",
                [],
                |row| row.get(0),
            )
            .optional()?;
        let days = raw
            .and_then(|s| s.parse::<i64>().ok())
            .unwrap_or(DEFAULT_RETENTION_DAYS);
        Ok(days.clamp(0, 365))
    }

    pub fn set_file_retention_days(
        &self,
        days: i64,
        actor_username: &str,
    ) -> Result<i64, AppError> {
        if !(0..=365).contains(&days) {
            return Err(AppError::validation(
                "file_retention_days must be within 0..=365",
            ));
        }
        let now = now_ms();
        let conn = self.lock()?;
        conn.execute(
            "INSERT INTO app_settings (key, value, updated_at, updated_by_username)
             VALUES ('file_retention_days', ?1, ?2, ?3)
             ON CONFLICT(key) DO UPDATE SET
               value = excluded.value,
               updated_at = excluded.updated_at,
               updated_by_username = excluded.updated_by_username",
            params![days.to_string(), now, actor_username],
        )?;
        Ok(days)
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

    pub fn create_printer(
        &self,
        code: &str,
        name: &str,
        max_width_mm: u32,
        sort_order: i64,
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
        let conn = self.lock()?;
        if let Err(e) = conn.execute(
            "INSERT INTO printers (code, name, max_width_mm, active, sort_order, created_at)
             VALUES (?1, ?2, ?3, 1, ?4, ?5)",
            params![code, name, max_w.get() as i64, sort_order, now],
        ) {
            if is_unique_violation(&e) {
                return Err(AppError::validation("printer code already exists"));
            }
            return Err(e.into());
        }
        let id = conn.last_insert_rowid();
        conn.query_row(
            "SELECT id, code, name, max_width_mm, active, sort_order, created_at FROM printers WHERE id = ?1",
            params![id],
            map_printer_row,
        )
        .map_err(Into::into)
    }

    pub fn update_printer(
        &self,
        id: i64,
        name: Option<&str>,
        max_width_mm: Option<u32>,
        active: Option<bool>,
        sort_order: Option<i64>,
    ) -> Result<PrinterRecord, AppError> {
        let conn = self.lock()?;
        let existing: Option<PrinterRecord> = conn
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
            None => cur.name,
        };
        let next_w = match max_width_mm {
            Some(w) => Mm::printer_max_width(w)?.get() as i64,
            None => cur.max_width_mm,
        };
        let next_active = active.unwrap_or(cur.active);
        let next_sort = sort_order.unwrap_or(cur.sort_order);
        conn.execute(
            "UPDATE printers SET name = ?1, max_width_mm = ?2, active = ?3, sort_order = ?4 WHERE id = ?5",
            params![next_name, next_w, i64::from(next_active), next_sort, id],
        )?;
        conn.query_row(
            "SELECT id, code, name, max_width_mm, active, sort_order, created_at FROM printers WHERE id = ?1",
            params![id],
            map_printer_row,
        )
        .map_err(Into::into)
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
    ) -> Result<SimpleCatalogRecord, AppError> {
        let conn = self.lock()?;
        create_simple_catalog(&conn, "materials", name, sort_order)
    }

    pub fn update_material(
        &self,
        id: i64,
        name: Option<&str>,
        active: Option<bool>,
        sort_order: Option<i64>,
    ) -> Result<SimpleCatalogRecord, AppError> {
        let conn = self.lock()?;
        update_simple_catalog(&conn, "materials", id, name, active, sort_order)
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
    ) -> Result<SimpleCatalogRecord, AppError> {
        let conn = self.lock()?;
        create_simple_catalog(&conn, "post_processes", name, sort_order)
    }

    pub fn update_post_process(
        &self,
        id: i64,
        name: Option<&str>,
        active: Option<bool>,
        sort_order: Option<i64>,
    ) -> Result<SimpleCatalogRecord, AppError> {
        let conn = self.lock()?;
        update_simple_catalog(&conn, "post_processes", id, name, active, sort_order)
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
    ) -> Result<Vec<i64>, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction()?;
        ensure_printer_exists(&tx, printer_id)?;
        tx.execute(
            "DELETE FROM printer_materials WHERE printer_id = ?1",
            params![printer_id],
        )?;
        let unique: HashSet<i64> = material_ids.iter().copied().collect();
        let mut sorted: Vec<i64> = unique.into_iter().collect();
        sorted.sort_unstable();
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
            tx.execute(
                "INSERT INTO printer_materials (printer_id, material_id) VALUES (?1, ?2)",
                params![printer_id, mat_id],
            )?;
        }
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

fn create_simple_catalog(
    conn: &Connection,
    table: &str,
    name: &str,
    sort_order: i64,
) -> Result<SimpleCatalogRecord, AppError> {
    let name = name.trim();
    if name.is_empty() {
        return Err(AppError::validation("catalog item name is required"));
    }
    let now = now_ms();
    let sql = format!(
        "INSERT INTO {table} (name, active, sort_order, created_at) VALUES (?1, 1, ?2, ?3)"
    );
    if let Err(e) = conn.execute(&sql, params![name, sort_order, now]) {
        if is_unique_violation(&e) {
            return Err(AppError::validation("catalog item name already exists"));
        }
        return Err(e.into());
    }
    let id = conn.last_insert_rowid();
    let select_sql =
        format!("SELECT id, name, active, sort_order, created_at FROM {table} WHERE id = ?1");
    conn.query_row(&select_sql, params![id], map_simple_catalog_row)
        .map_err(Into::into)
}

fn update_simple_catalog(
    conn: &Connection,
    table: &str,
    id: i64,
    name: Option<&str>,
    active: Option<bool>,
    sort_order: Option<i64>,
) -> Result<SimpleCatalogRecord, AppError> {
    let select_sql =
        format!("SELECT id, name, active, sort_order, created_at FROM {table} WHERE id = ?1");
    let existing: Option<SimpleCatalogRecord> = conn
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
        None => cur.name,
    };
    let next_active = active.unwrap_or(cur.active);
    let next_sort = sort_order.unwrap_or(cur.sort_order);
    let update_sql =
        format!("UPDATE {table} SET name = ?1, active = ?2, sort_order = ?3 WHERE id = ?4");
    if let Err(e) = conn.execute(
        &update_sql,
        params![next_name, i64::from(next_active), next_sort, id],
    ) {
        if is_unique_violation(&e) {
            return Err(AppError::validation("catalog item name already exists"));
        }
        return Err(e.into());
    }
    conn.query_row(&select_sql, params![id], map_simple_catalog_row)
        .map_err(Into::into)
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
