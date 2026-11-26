//! SQLite WAL persistence layer for PrintWork v1.0.

use std::collections::{BTreeMap, HashSet};
use std::path::Path;
use std::sync::{Arc, Mutex, MutexGuard};

use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use rusqlite::{
    Connection, OptionalExtension, Transaction, params, params_from_iter, types::Value,
};
use serde::{Deserialize, Serialize};

use crate::domain::{
    ActorScope, AreaMm2, AreaUnit, DimUnit, EventType, Mm, OrderStatus, PathSourceType, Quantity,
    ReasonCode, RelativeSanXuatPath, RoleCode, check_roll_width, is_valid_yyyy_mm_dd, now_ms,
    validate_reason, vn_year_from_ms, vn_year_month_from_ms,
};
use crate::error::{AppError, ErrorCode};

const INITIAL_SCHEMA_SQL: &str = include_str!("../migrations/0001_initial_schema.sql");
const DROPZONE_INBOX_MIGRATION_SQL: &str = include_str!("../migrations/0002_dropzone_inbox.sql");
const DEFAULT_RETENTION_DAYS: i64 = 14;
const THIRTY_DAYS_MS: i64 = 30 * 24 * 3600 * 1000;
const MAX_CLIENT_OP_ID_LEN: usize = 64;

#[derive(Debug, Clone)]
pub struct StagedDropzoneItem {
    pub rel_path: String,
    pub added_by_username: String,
    pub added_by_display_name: String,
    pub added_at: i64,
}

#[derive(Debug, Clone)]
pub struct OfflineCompleteMeta {
    pub client_op_id: String,
    pub expected_file_version: i32,
    pub client_completed_at_ms: Option<i64>,
}

#[derive(Debug, Clone)]
pub enum CompleteOrderOutcome {
    Completed(Box<OrderDetailRecord>),
    OfflineConflict {
        order_id: i64,
        current_performer: Option<String>,
        submitting_operator: String,
        current_file_version: i32,
        message: String,
    },
}

#[derive(Clone)]
pub struct Db {
    conn: Arc<Mutex<Connection>>,
}

impl Db {
    pub fn open(path: &Path) -> Result<Self, AppError> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)
                .map_err(|e| AppError::internal(format!("failed to create db directory: {e}")))?;
        }
        let conn = Connection::open(path)?;
        Self::init_connection(conn)
    }

    pub fn open_in_memory() -> Result<Self, AppError> {
        let conn = Connection::open_in_memory()?;
        Self::init_connection(conn)
    }

    fn init_connection(conn: Connection) -> Result<Self, AppError> {
        conn.execute_batch(
            "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;",
        )?;
        let version: i64 = conn.query_row("PRAGMA user_version;", [], |row| row.get(0))?;
        if version < 1 {
            conn.execute_batch(INITIAL_SCHEMA_SQL)?;
        }
        if version < 2 {
            conn.execute_batch(DROPZONE_INBOX_MIGRATION_SQL)?;
        }
        Ok(Self {
            conn: Arc::new(Mutex::new(conn)),
        })
    }

    fn lock(&self) -> Result<MutexGuard<'_, Connection>, AppError> {
        self.conn
            .lock()
            .map_err(|_| AppError::internal("database mutex poisoned"))
    }

    pub fn health_check(&self) -> Result<(), AppError> {
        let conn = self.lock()?;
        let ok: i64 = conn.query_row("SELECT 1", [], |row| row.get(0))?;
        if ok != 1 {
            return Err(AppError::internal(
                "database health query returned unexpected value",
            ));
        }
        Ok(())
    }

    pub fn sync_order_sequences_from_disk(&self, sanxuat_dir: &Path) -> Result<usize, AppError> {
        let mut max_by_year: BTreeMap<i32, i64> = BTreeMap::new();
        if sanxuat_dir.is_dir()
            && let Ok(entries) = std::fs::read_dir(sanxuat_dir)
        {
            for entry in entries.flatten() {
                let path = entry.path();
                if !path.is_dir() {
                    continue;
                }
                let dir_name = entry.file_name();
                let dir_str = dir_name.to_string_lossy();
                if !is_valid_yyyy_mm_dd(&dir_str) {
                    continue;
                }
                if let Ok(files) = std::fs::read_dir(&path) {
                    for f in files.flatten() {
                        let name = f.file_name();
                        if let Some((year, seq)) = parse_order_code_prefix(&name.to_string_lossy())
                        {
                            max_by_year
                                .entry(year)
                                .and_modify(|cur| *cur = (*cur).max(seq))
                                .or_insert(seq);
                        }
                    }
                }
            }
        }
        if max_by_year.is_empty() {
            return Ok(0);
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction()?;
        let mut updated = 0;
        for (year, seq) in max_by_year {
            tx.execute(
                "INSERT INTO order_sequences (year, last_seq) VALUES (?1, ?2)
                 ON CONFLICT(year) DO UPDATE SET last_seq = MAX(last_seq, excluded.last_seq)",
                params![year, seq],
            )?;
            updated += 1;
        }
        tx.commit()?;
        Ok(updated)
    }

    pub fn create_session(
        &self,
        token_hash: &str,
        username: &str,
        display_name: &str,
        role_code: RoleCode,
        device_id: &str,
    ) -> Result<SessionRecord, AppError> {
        let now = now_ms();
        let expires_at = now + role_code.session_ttl_ms();
        let conn = self.lock()?;
        conn.execute(
            "INSERT INTO sessions (token_hash, username, display_name, role_code, device_id, created_at, expires_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
            params![
                token_hash,
                username,
                display_name,
                role_code.as_str(),
                device_id,
                now,
                expires_at
            ],
        )?;
        let id = conn.last_insert_rowid();
        Ok(SessionRecord {
            id,
            username: username.to_string(),
            display_name: display_name.to_string(),
            role_code,
            device_id: device_id.to_string(),
            created_at: now,
            expires_at,
            revoked_at: None,
            revoked_by: None,
        })
    }

    pub fn get_session_by_token_hash(
        &self,
        token_hash: &str,
    ) -> Result<Option<SessionRecord>, AppError> {
        let conn = self.lock()?;
        let row = conn
            .query_row(
                "SELECT id, username, display_name, role_code, device_id, created_at, expires_at, revoked_at, revoked_by
                 FROM sessions WHERE token_hash = ?1",
                params![token_hash],
                map_session_row,
            )
            .optional()?;
        Ok(row)
    }

    pub fn list_sessions(&self) -> Result<Vec<SessionRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, username, display_name, role_code, device_id, created_at, expires_at, revoked_at, revoked_by
             FROM sessions ORDER BY id DESC LIMIT 200",
        )?;
        let rows = stmt
            .query_map([], map_session_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn revoke_session(&self, session_id: i64, actor_username: &str) -> Result<bool, AppError> {
        let now = now_ms();
        let conn = self.lock()?;
        let changed = conn.execute(
            "UPDATE sessions SET revoked_at = COALESCE(revoked_at, ?1), revoked_by = COALESCE(revoked_by, ?2)
             WHERE id = ?3",
            params![now, actor_username, session_id],
        )?;
        Ok(changed > 0)
    }

    pub fn revoke_all_sessions(&self, actor_username: &str) -> Result<Vec<i64>, AppError> {
        let now = now_ms();
        let conn = self.lock()?;
        let mut statement = conn.prepare(
            "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2
             WHERE revoked_at IS NULL RETURNING id",
        )?;
        let revoked = statement
            .query_map(params![now, actor_username], |row| row.get(0))?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(revoked)
    }

    pub fn purge_expired_sessions(&self, cutoff_ms: i64) -> Result<usize, AppError> {
        let conn = self.lock()?;
        let changed = conn.execute(
            "DELETE FROM sessions WHERE expires_at < ?1 OR (revoked_at IS NOT NULL AND revoked_at < ?1)",
            params![cutoff_ms],
        )?;
        Ok(changed)
    }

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
    ) -> Result<(Vec<String>, Vec<String>), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let now = now_ms();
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
        tx.commit()?;
        Ok((added, already_present))
    }

    pub fn remove_dropzone_items(
        &self,
        rel_paths: &[String],
    ) -> Result<(Vec<String>, Vec<String>), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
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
        tx.commit()?;
        Ok((removed, skipped_attached))
    }

    pub fn create_batch_drafts(
        &self,
        actor_username: &str,
        actor_display_name: &str,
        dropzone_rel_paths: &[String],
        common: &DraftInput,
    ) -> Result<Vec<OrderDetailRecord>, AppError> {
        if dropzone_rel_paths.is_empty() {
            return Err(AppError::validation(
                "dropzone_rel_paths must contain at least one file",
            ));
        }
        let mut seen = HashSet::new();
        let mut normalized_paths = Vec::with_capacity(dropzone_rel_paths.len());
        for raw in dropzone_rel_paths {
            let parsed = RelativeSanXuatPath::parse_dropzone(raw)?;
            if !seen.insert(parsed.as_str().to_string()) {
                return Err(AppError::validation("duplicate dropzone_rel_path in batch"));
            }
            normalized_paths.push(parsed);
        }

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        validate_draft_specs(&tx, common)?;

        let now = now_ms();
        let mut created_ids = Vec::with_capacity(normalized_paths.len());
        for dz_path in normalized_paths {
            let attached: Option<i64> = tx
                .query_row(
                    "SELECT id FROM orders
                     WHERE dropzone_rel_path = ?1
                       AND published_at IS NULL
                       AND status = 'pending'
                       AND deleted_at IS NULL",
                    params![dz_path.as_str()],
                    |row| row.get(0),
                )
                .optional()?;
            if attached.is_some() {
                return Err(AppError::new(
                    ErrorCode::FileAlreadyAttached,
                    format!("dropzone file already attached: {}", dz_path.as_str()),
                ));
            }
            let code = allocate_order_code(&tx, now)?;
            let order_id = insert_draft_row(
                &tx,
                &code,
                actor_username,
                actor_display_name,
                common,
                Some(PathSourceType::Dropzone),
                Some(dz_path.as_str()),
                None,
                now,
            )?;
            tx.execute(
                "INSERT OR IGNORE INTO dropzone_items (rel_path, added_by_username, added_by_display_name, added_at)
                 VALUES (?1, ?2, ?3, ?4)",
                params![dz_path.as_str(), actor_username, actor_display_name, now],
            )?;
            let after_json = serde_json::json!({
                "code": code,
                "dropzone_rel_path": dz_path.as_str(),
            })
            .to_string();
            insert_event(
                &tx,
                order_id,
                EventType::DraftCreated,
                actor_username,
                actor_display_name,
                None,
                None,
                None,
                Some(&after_json),
                now,
            )?;
            created_ids.push(order_id);
        }
        tx.commit()?;
        drop(conn);

        let mut out = Vec::with_capacity(created_ids.len());
        for id in created_ids {
            out.push(self.get_order_detail(id, &ActorScope::Manager(actor_username.to_string()))?);
        }
        Ok(out)
    }

    pub fn create_manual_draft(
        &self,
        actor_username: &str,
        actor_display_name: &str,
        input: &DraftInput,
        manual_file_rel_path: Option<&str>,
    ) -> Result<OrderDetailRecord, AppError> {
        let parsed_manual = match manual_file_rel_path
            .map(str::trim)
            .filter(|s| !s.is_empty())
        {
            Some(raw) => Some(RelativeSanXuatPath::parse_manual(raw)?),
            None => None,
        };
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        validate_draft_specs(&tx, input)?;
        let now = now_ms();
        let code = allocate_order_code(&tx, now)?;
        let source_type = parsed_manual.as_ref().map(|_| PathSourceType::Manual);
        let rel_str = parsed_manual.as_ref().map(|p| p.as_str());
        let order_id = insert_draft_row(
            &tx,
            &code,
            actor_username,
            actor_display_name,
            input,
            source_type,
            None,
            rel_str,
            now,
        )?;
        let after_json = serde_json::json!({
            "code": code,
            "file_rel_path": rel_str,
        })
        .to_string();
        insert_event(
            &tx,
            order_id,
            EventType::DraftCreated,
            actor_username,
            actor_display_name,
            None,
            None,
            None,
            Some(&after_json),
            now,
        )?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, &ActorScope::Manager(actor_username.to_string()))
    }

    pub fn duplicate_order(
        &self,
        source_order_id: i64,
        actor_username: &str,
        actor_display_name: &str,
    ) -> Result<OrderDetailRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let src = load_order_row(&tx, source_order_id)?;
        let pp_ids = load_order_post_process_ids(&tx, source_order_id)?;
        let now = now_ms();
        let code = allocate_order_code(&tx, now)?;
        let area_mm2 = compute_optional_area(src.width_mm, src.height_mm, src.quantity)?;

        tx.execute(
            "INSERT INTO orders (
                code, customer_name, assignee_username, assignee_display_name,
                performer_username, performer_display_name, received_date,
                printer_id, material_id, width_mm, height_mm, quantity, area_mm2,
                dim_unit, area_unit, path_source_type, dropzone_rel_path, file_rel_path,
                file_version, status, notes, revision, created_at, updated_at
             ) VALUES (
                ?1, ?2, ?3, ?4, ?5, ?6, ?7,
                ?8, ?9, ?10, ?11, ?12, ?13,
                ?14, ?15, NULL, NULL, NULL,
                0, 'pending', ?16, 1, ?17, ?17
             )",
            params![
                code,
                src.customer_name,
                actor_username,
                actor_display_name,
                src.performer_username,
                src.performer_display_name,
                src.received_date,
                src.printer_id,
                src.material_id,
                src.width_mm,
                src.height_mm,
                src.quantity,
                area_mm2,
                src.dim_unit.as_str(),
                src.area_unit.as_str(),
                src.notes,
                now
            ],
        )?;
        let new_id = tx.last_insert_rowid();
        replace_order_post_processes(&tx, new_id, &pp_ids)?;
        let after_json = serde_json::json!({
            "source_order_id": source_order_id,
            "code": code,
        })
        .to_string();
        insert_event(
            &tx,
            new_id,
            EventType::DraftDuplicated,
            actor_username,
            actor_display_name,
            None,
            None,
            None,
            Some(&after_json),
            now,
        )?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(new_id, &ActorScope::Manager(actor_username.to_string()))
    }

    pub fn list_orders(
        &self,
        scope: &ActorScope,
        query: &OrderListQuery,
    ) -> Result<OrderListPage, AppError> {
        let limit = query.limit.unwrap_or(50).clamp(1, 200);
        let conn = self.lock()?;
        let mut clauses: Vec<&str> = vec!["o.deleted_at IS NULL"];
        let mut args: Vec<Value> = Vec::new();

        match scope {
            ActorScope::Operator(username) => {
                clauses.push("o.published_at IS NOT NULL");
                clauses.push("o.performer_username = ?");
                args.push(Value::Text(username.clone()));
            }
            ActorScope::Coordinator(username) | ActorScope::Manager(username) => {
                if query.scope.as_deref() == Some("mine") {
                    clauses.push("o.assignee_username = ?");
                    args.push(Value::Text(username.clone()));
                }
            }
        }

        if let Some(status) = query.status {
            clauses.push("o.status = ?");
            args.push(Value::Text(status.as_str().to_string()));
        }
        if let Some(printer_id) = query.printer_id {
            clauses.push("o.printer_id = ?");
            args.push(Value::Integer(printer_id));
        }
        if let Some(assignee) = query.assignee.as_deref().filter(|s| !s.is_empty()) {
            clauses.push("o.assignee_username = ?");
            args.push(Value::Text(assignee.to_string()));
        }
        if let Some(performer) = query.performer.as_deref().filter(|s| !s.is_empty()) {
            clauses.push("o.performer_username = ?");
            args.push(Value::Text(performer.to_string()));
        }
        if let Some(month) = query.month.as_deref().filter(|s| !s.is_empty()) {
            let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(month)?;
            clauses.push("((o.done_at IS NOT NULL AND o.done_at >= ? AND o.done_at < ?) OR (o.done_at IS NULL AND o.created_at >= ? AND o.created_at < ?))");
            args.push(Value::Integer(start_ms));
            args.push(Value::Integer(end_ms));
            args.push(Value::Integer(start_ms));
            args.push(Value::Integer(end_ms));
        }
        if let Some(q) = query.q.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            let pattern = format!("%{}%", escape_like(q));
            clauses.push("(o.code LIKE ? ESCAPE '\\' OR COALESCE(o.customer_name, '') LIKE ? ESCAPE '\\' OR COALESCE(o.file_rel_path, '') LIKE ? ESCAPE '\\')");
            args.push(Value::Text(pattern.clone()));
            args.push(Value::Text(pattern.clone()));
            args.push(Value::Text(pattern));
        }

        let has_override_window = query.month.as_deref().is_some_and(|s| !s.is_empty())
            || query.q.as_deref().is_some_and(|s| !s.trim().is_empty())
            || matches!(
                query.status,
                Some(OrderStatus::Done) | Some(OrderStatus::Cancelled)
            );
        if !has_override_window {
            let cutoff = now_ms() - THIRTY_DAYS_MS;
            clauses.push("(o.status = 'pending' OR o.updated_at >= ?)");
            args.push(Value::Integer(cutoff));
        }

        if let Some(cursor_raw) = query.cursor.as_deref().filter(|s| !s.is_empty()) {
            let (c_created_at, c_id) = decode_cursor(cursor_raw)?;
            clauses.push("(o.created_at < ? OR (o.created_at = ? AND o.id < ?))");
            args.push(Value::Integer(c_created_at));
            args.push(Value::Integer(c_created_at));
            args.push(Value::Integer(c_id));
        }

        let sql = format!(
            "SELECT
                o.id, o.code, o.customer_name, o.assignee_username, o.assignee_display_name,
                o.performer_username, o.performer_display_name, o.received_date,
                o.printer_id, p.code, p.name,
                o.material_id, m.name,
                o.width_mm, o.height_mm, o.quantity, o.area_mm2,
                o.dim_unit, o.area_unit, o.path_source_type, o.dropzone_rel_path,
                o.pending_dropzone_cleanup_path, o.file_rel_path, o.file_version,
                o.published_at, o.file_published_at, o.status, o.seen_at, o.done_at,
                o.deleted_at, o.notes, o.revision, o.created_at, o.updated_at
             FROM orders o
             LEFT JOIN printers p ON p.id = o.printer_id
             LEFT JOIN materials m ON m.id = o.material_id
             WHERE {}
             ORDER BY o.created_at DESC, o.id DESC
             LIMIT ?",
            clauses.join(" AND ")
        );
        args.push(Value::Integer(limit + 1));

        let mut stmt = conn.prepare(&sql)?;
        let mut items = stmt
            .query_map(params_from_iter(args.iter()), map_order_row)?
            .collect::<Result<Vec<_>, _>>()?;

        let next_cursor = if items.len() > limit as usize {
            items.pop();
            items.last().map(|o| encode_cursor(o.created_at, o.id))
        } else {
            None
        };
        Ok(OrderListPage { items, next_cursor })
    }

    pub fn get_order_detail(
        &self,
        order_id: i64,
        scope: &ActorScope,
    ) -> Result<OrderDetailRecord, AppError> {
        let conn = self.lock()?;
        let order = load_order_row(&conn, order_id)?;
        if let ActorScope::Operator(username) = scope
            && (order.published_at.is_none()
                || order.performer_username.as_deref() != Some(username.as_str()))
        {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "operator cannot access unassigned or draft order",
            ));
        }
        let post_process_ids = load_order_post_process_ids(&conn, order_id)?;
        let file_versions = load_order_file_versions(&conn, order_id)?;
        let events = load_order_events(&conn, order_id)?;
        Ok(OrderDetailRecord {
            order,
            post_process_ids,
            file_versions,
            events,
        })
    }

    pub fn get_order_for_scope(
        &self,
        order_id: i64,
        scope: &ActorScope,
    ) -> Result<OrderRecord, AppError> {
        let conn = self.lock()?;
        let order = load_order_row(&conn, order_id)?;
        if let ActorScope::Operator(username) = scope
            && (order.published_at.is_none()
                || order.performer_username.as_deref() != Some(username.as_str()))
        {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "operator cannot access unassigned or draft order",
            ));
        }
        Ok(order)
    }

    pub fn patch_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        patch: &OrderPatchInput,
    ) -> Result<PatchOrderResult, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can edit orders",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, patch.expected_revision)?;

        if cur.status != OrderStatus::Pending {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "cannot edit done or cancelled order",
            ));
        }
        let is_published = cur.published_at.is_some();
        if is_published && patch.printer_id.is_some() {
            return Err(AppError::new(
                ErrorCode::PrinterChangeForbiddenAfterPublish,
                "printer_id cannot be edited via PATCH after publish",
            ));
        }

        let (reason_code, reason_text) = validate_reason(
            actor.role_code(),
            is_published,
            patch.reason_code,
            patch.reason_text.clone(),
        )?;

        let next_customer = match &patch.customer_name {
            Some(v) => clean_opt_text(Some(v.clone())),
            None => cur.customer_name.clone(),
        };
        let next_performer_user = match &patch.performer_username {
            Some(v) => clean_opt_text(Some(v.clone())),
            None => cur.performer_username.clone(),
        };
        let next_performer_disp = match &patch.performer_display_name {
            Some(v) => clean_opt_text(Some(v.clone())),
            None => {
                if next_performer_user == cur.performer_username {
                    cur.performer_display_name.clone()
                } else {
                    next_performer_user.clone()
                }
            }
        };
        let next_received_date = match &patch.received_date {
            Some(v) => {
                let t = v.trim();
                if t.is_empty() {
                    None
                } else {
                    if !is_valid_yyyy_mm_dd(t) {
                        return Err(AppError::validation("received_date must be YYYY-MM-DD"));
                    }
                    Some(t.to_string())
                }
            }
            None => cur.received_date.clone(),
        };
        let next_printer_id = patch.printer_id.or(cur.printer_id);
        let next_material_id = patch.material_id.or(cur.material_id);
        let next_width = patch.width_mm.or(cur.width_mm);
        let next_height = patch.height_mm.or(cur.height_mm);
        let next_quantity = patch.quantity.or(cur.quantity);
        let next_dim_unit = patch.dim_unit.unwrap_or(cur.dim_unit);
        let next_area_unit = patch.area_unit.unwrap_or(cur.area_unit);
        let next_notes = match &patch.notes {
            Some(v) => clean_opt_text(Some(v.clone())),
            None => cur.notes.clone(),
        };

        let (next_path_source, next_file_rel) = match &patch.manual_file_rel_path {
            Some(raw) => {
                if is_published {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "cannot change file path via PATCH after publish",
                    ));
                }
                let t = raw.trim();
                if t.is_empty() {
                    (cur.path_source_type, cur.file_rel_path.clone())
                } else {
                    let parsed = RelativeSanXuatPath::parse_manual(t)?;
                    (
                        Some(PathSourceType::Manual),
                        Some(parsed.as_str().to_string()),
                    )
                }
            }
            None => (cur.path_source_type, cur.file_rel_path.clone()),
        };

        let spec_check = DraftInput {
            customer_name: next_customer.clone(),
            performer_username: next_performer_user.clone(),
            performer_display_name: next_performer_disp.clone(),
            received_date: next_received_date.clone(),
            printer_id: next_printer_id,
            material_id: next_material_id,
            width_mm: next_width,
            height_mm: next_height,
            quantity: next_quantity,
            dim_unit: Some(next_dim_unit),
            area_unit: Some(next_area_unit),
            notes: next_notes.clone(),
            post_process_ids: None,
        };
        let next_area_mm2 = validate_draft_specs(&tx, &spec_check)?;

        if is_published {
            let missing_required = next_customer.is_none()
                || next_performer_user.is_none()
                || next_received_date.is_none()
                || next_printer_id.is_none()
                || next_material_id.is_none()
                || next_width.is_none()
                || next_height.is_none()
                || next_quantity.is_none();
            if missing_required {
                return Err(AppError::validation(
                    "published order cannot clear required fields",
                ));
            }
        }

        let cur_pp = load_order_post_process_ids(&tx, order_id)?;
        let next_pp = match &patch.post_process_ids {
            Some(ids) => {
                validate_post_process_ids(&tx, ids)?;
                let mut sorted = ids.clone();
                sorted.sort_unstable();
                sorted.dedup();
                sorted
            }
            None => cur_pp.clone(),
        };

        let print_spec_changed = next_performer_user != cur.performer_username
            || next_material_id != cur.material_id
            || next_width != cur.width_mm
            || next_height != cur.height_mm
            || next_quantity != cur.quantity
            || next_pp != cur_pp;

        let next_seen_at = if is_published && print_spec_changed {
            None
        } else {
            cur.seen_at
        };

        let now = now_ms();
        let next_dropzone_rel = if next_path_source == Some(PathSourceType::Manual) {
            None
        } else {
            cur.dropzone_rel_path.clone()
        };

        tx.execute(
            "UPDATE orders SET
                customer_name = ?1, performer_username = ?2, performer_display_name = ?3,
                received_date = ?4, printer_id = ?5, material_id = ?6,
                width_mm = ?7, height_mm = ?8, quantity = ?9, area_mm2 = ?10,
                dim_unit = ?11, area_unit = ?12, path_source_type = ?13,
                dropzone_rel_path = ?14, file_rel_path = ?15, seen_at = ?16,
                notes = ?17, revision = revision + 1, updated_at = ?18
             WHERE id = ?19",
            params![
                next_customer,
                next_performer_user,
                next_performer_disp,
                next_received_date,
                next_printer_id,
                next_material_id,
                next_width,
                next_height,
                next_quantity,
                next_area_mm2,
                next_dim_unit.as_str(),
                next_area_unit.as_str(),
                next_path_source.map(|p| p.as_str()),
                next_dropzone_rel,
                next_file_rel,
                next_seen_at,
                next_notes,
                now,
                order_id
            ],
        )?;
        if patch.post_process_ids.is_some() {
            replace_order_post_processes(&tx, order_id, &next_pp)?;
        }

        let before_json = serde_json::json!({
            "performer_username": cur.performer_username,
            "material_id": cur.material_id,
            "width_mm": cur.width_mm,
            "height_mm": cur.height_mm,
            "quantity": cur.quantity,
            "post_process_ids": cur_pp,
            "notes": cur.notes,
        })
        .to_string();
        let after_json = serde_json::json!({
            "performer_username": next_performer_user,
            "material_id": next_material_id,
            "width_mm": next_width,
            "height_mm": next_height,
            "quantity": next_quantity,
            "post_process_ids": next_pp,
            "notes": next_notes,
        })
        .to_string();
        insert_event(
            &tx,
            order_id,
            EventType::Edited,
            actor.username(),
            actor_display_name,
            reason_code,
            reason_text.as_deref(),
            Some(&before_json),
            Some(&after_json),
            now,
        )?;
        tx.commit()?;
        drop(conn);

        let detail = self.get_order_detail(order_id, actor)?;
        Ok(PatchOrderResult {
            old_performer_username: cur.performer_username,
            print_spec_changed,
            detail,
        })
    }

    pub fn validate_ready_for_publish(
        &self,
        order_id: i64,
        expected_revision: i64,
    ) -> Result<OrderRecord, AppError> {
        let conn = self.lock()?;
        let cur = load_order_row(&conn, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status != OrderStatus::Pending || cur.published_at.is_some() {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "order is already published or not pending",
            ));
        }
        ensure_publish_fields_complete(&conn, &cur)?;
        Ok(cur)
    }

    pub fn commit_publish(
        &self,
        order_id: i64,
        expected_revision: i64,
        actor_username: &str,
        actor_display_name: &str,
        final_rel_path: &str,
        consumed_dropzone_rel_path: Option<&str>,
    ) -> Result<OrderDetailRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status != OrderStatus::Pending || cur.published_at.is_some() {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "order is already published or not pending",
            ));
        }
        let source_type = ensure_publish_fields_complete(&tx, &cur)?;
        let now = now_ms();
        let file_name = final_rel_path
            .rsplit('/')
            .next()
            .unwrap_or(final_rel_path)
            .to_string();

        tx.execute(
            "UPDATE orders SET
                file_rel_path = ?1,
                dropzone_rel_path = NULL,
                pending_dropzone_cleanup_path = NULL,
                file_version = 1,
                published_at = ?2,
                file_published_at = ?2,
                revision = revision + 1,
                updated_at = ?2
             WHERE id = ?3",
            params![final_rel_path, now, order_id],
        )?;
        if let Some(dz_rel) = consumed_dropzone_rel_path {
            tx.execute(
                "DELETE FROM dropzone_items WHERE rel_path = ?1",
                params![dz_rel],
            )?;
        }
        tx.execute(
            "INSERT INTO order_file_versions (
                order_id, version_no, path_source_type, file_name, file_rel_path, published_at, published_by_display_name
             ) VALUES (?1, 1, ?2, ?3, ?4, ?5, ?6)",
            params![
                order_id,
                source_type.as_str(),
                file_name,
                final_rel_path,
                now,
                actor_display_name
            ],
        )?;
        let after_json = serde_json::json!({
            "file_version": 1,
            "file_rel_path": final_rel_path,
        })
        .to_string();
        insert_event(
            &tx,
            order_id,
            EventType::Published,
            actor_username,
            actor_display_name,
            None,
            None,
            None,
            Some(&after_json),
            now,
        )?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, &ActorScope::Manager(actor_username.to_string()))
    }

    pub fn validate_ready_for_replace_file(
        &self,
        order_id: i64,
        expected_revision: i64,
        role: RoleCode,
        dropzone_rel_path: &str,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
    ) -> Result<
        (
            OrderRecord,
            RelativeSanXuatPath,
            Option<ReasonCode>,
            Option<String>,
        ),
        AppError,
    > {
        let parsed = RelativeSanXuatPath::parse_dropzone(dropzone_rel_path)?;
        let (rc, rt) = validate_reason(role, true, reason_code, reason_text)?;
        let conn = self.lock()?;
        let cur = load_order_row(&conn, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status != OrderStatus::Pending || cur.file_version < 1 {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "replace-file requires a published pending order",
            ));
        }
        let attached: Option<i64> = conn
            .query_row(
                "SELECT id FROM orders
                 WHERE dropzone_rel_path = ?1
                   AND published_at IS NULL
                   AND status = 'pending'
                   AND deleted_at IS NULL",
                params![parsed.as_str()],
                |row| row.get(0),
            )
            .optional()?;
        if attached.is_some() {
            return Err(AppError::new(
                ErrorCode::FileAlreadyAttached,
                "dropzone file is attached to an active draft",
            ));
        }
        Ok((cur, parsed, rc, rt))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn commit_replace_file(
        &self,
        order_id: i64,
        expected_revision: i64,
        actor_username: &str,
        actor_display_name: &str,
        reason_code: Option<ReasonCode>,
        reason_text: Option<&str>,
        new_rel_path: &str,
        consumed_dropzone_rel_path: &str,
    ) -> Result<OrderDetailRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status != OrderStatus::Pending || cur.file_version < 1 {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "replace-file requires a published pending order",
            ));
        }
        let next_ver = cur.file_version + 1;
        let now = now_ms();
        let file_name = new_rel_path
            .rsplit('/')
            .next()
            .unwrap_or(new_rel_path)
            .to_string();
        let before_json = serde_json::json!({
            "file_version": cur.file_version,
            "file_rel_path": cur.file_rel_path,
        })
        .to_string();

        tx.execute(
            "UPDATE orders SET
                path_source_type = 'dropzone',
                file_rel_path = ?1,
                pending_dropzone_cleanup_path = NULL,
                file_version = ?2,
                file_published_at = ?3,
                seen_at = NULL,
                revision = revision + 1,
                updated_at = ?3
             WHERE id = ?4",
            params![new_rel_path, next_ver, now, order_id],
        )?;
        tx.execute(
            "DELETE FROM dropzone_items WHERE rel_path = ?1",
            params![consumed_dropzone_rel_path],
        )?;
        tx.execute(
            "INSERT INTO order_file_versions (
                order_id, version_no, path_source_type, file_name, file_rel_path, published_at, published_by_display_name
             ) VALUES (?1, ?2, 'dropzone', ?3, ?4, ?5, ?6)",
            params![
                order_id,
                next_ver,
                file_name,
                new_rel_path,
                now,
                actor_display_name
            ],
        )?;
        let after_json = serde_json::json!({
            "file_version": next_ver,
            "file_rel_path": new_rel_path,
        })
        .to_string();
        insert_event(
            &tx,
            order_id,
            EventType::FileReplaced,
            actor_username,
            actor_display_name,
            reason_code,
            reason_text,
            Some(&before_json),
            Some(&after_json),
            now,
        )?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, &ActorScope::Manager(actor_username.to_string()))
    }

    pub fn change_printer(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        input: &ChangePrinterInput,
        file_exists_on_disk: impl FnOnce(&str) -> bool,
    ) -> Result<OrderDetailRecord, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can change printer",
            ));
        }
        let (rc, rt) = validate_reason(
            actor.role_code(),
            true,
            input.reason_code,
            input.reason_text.clone(),
        )?;

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, input.expected_revision)?;
        if cur.status != OrderStatus::Pending || cur.file_version < 1 {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "change-printer requires a published pending order",
            ));
        }

        let rel_path = cur.file_rel_path.as_deref().ok_or_else(|| {
            AppError::new(
                ErrorCode::FileMissingForOperation,
                "order has no active file path",
            )
        })?;
        if !file_exists_on_disk(rel_path) {
            return Err(AppError::new(
                ErrorCode::FileMissingForOperation,
                "current print file is missing on DS923+",
            ));
        }

        let spec = DraftInput {
            customer_name: cur.customer_name.clone(),
            performer_username: cur.performer_username.clone(),
            performer_display_name: cur.performer_display_name.clone(),
            received_date: cur.received_date.clone(),
            printer_id: Some(input.printer_id),
            material_id: cur.material_id,
            width_mm: cur.width_mm,
            height_mm: cur.height_mm,
            quantity: cur.quantity,
            dim_unit: Some(cur.dim_unit),
            area_unit: Some(cur.area_unit),
            notes: cur.notes.clone(),
            post_process_ids: None,
        };
        validate_draft_specs(&tx, &spec)?;

        let now = now_ms();
        let before_json = serde_json::json!({ "printer_id": cur.printer_id }).to_string();
        let after_json = serde_json::json!({ "printer_id": input.printer_id }).to_string();
        tx.execute(
            "UPDATE orders SET
                printer_id = ?1,
                seen_at = NULL,
                revision = revision + 1,
                updated_at = ?2
             WHERE id = ?3",
            params![input.printer_id, now, order_id],
        )?;
        insert_event(
            &tx,
            order_id,
            EventType::PrinterChanged,
            actor.username(),
            actor_display_name,
            rc,
            rt.as_deref(),
            Some(&before_json),
            Some(&after_json),
            now,
        )?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, actor)
    }

    pub fn mark_seen(
        &self,
        order_id: i64,
        actor: &ActorScope,
        expected_file_version: i32,
    ) -> Result<SeenResult, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        match actor {
            ActorScope::Operator(username) => {
                if cur.published_at.is_none()
                    || cur.performer_username.as_deref() != Some(username.as_str())
                {
                    return Err(AppError::new(
                        ErrorCode::ForbiddenRole,
                        "operator cannot mark unseen or unassigned order",
                    ));
                }
            }
            _ => {
                return Err(AppError::new(
                    ErrorCode::ForbiddenRole,
                    "only assigned operator can mark order seen",
                ));
            }
        }
        if cur.status != OrderStatus::Pending || cur.file_version < 1 {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "order must be pending and published",
            ));
        }
        if cur.file_version > expected_file_version {
            return Ok(SeenResult {
                order_id,
                file_version: cur.file_version,
                seen_at: cur.seen_at,
                revision: cur.revision,
                ignored_stale: true,
                newly_marked: false,
            });
        }
        if cur.file_version < expected_file_version {
            return Err(AppError::new(
                ErrorCode::FileVersionConflict,
                "expected_file_version exceeds current order file_version",
            ));
        }
        let now = now_ms();
        let newly_marked = cur.seen_at.is_none();
        let next_seen = cur.seen_at.unwrap_or(now);
        if newly_marked {
            tx.execute(
                "UPDATE orders SET seen_at = ?1 WHERE id = ?2",
                params![next_seen, order_id],
            )?;
        }
        tx.commit()?;
        Ok(SeenResult {
            order_id,
            file_version: cur.file_version,
            seen_at: Some(next_seen),
            revision: cur.revision,
            ignored_stale: false,
            newly_marked,
        })
    }

    #[allow(clippy::too_many_arguments)]
    pub fn complete_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
    ) -> Result<OrderDetailRecord, AppError> {
        match self.complete_order_with_offline(
            order_id,
            actor,
            actor_display_name,
            expected_revision,
            reason_code,
            reason_text,
            None,
        )? {
            CompleteOrderOutcome::Completed(detail) => Ok(*detail),
            CompleteOrderOutcome::OfflineConflict { message, .. } => {
                Err(AppError::new(ErrorCode::OfflineCompleteConflict, message))
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn complete_order_with_offline(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        offline: Option<OfflineCompleteMeta>,
    ) -> Result<CompleteOrderOutcome, AppError> {
        let validated_op = match offline {
            Some(meta) => Some((validate_client_op_id(&meta.client_op_id)?, meta)),
            None => None,
        };

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;

        if let Some((ref op_id, ref meta)) = validated_op {
            let existing: Option<(String, i64, String)> = tx
                .query_row(
                    "SELECT event_type, order_id, actor_username FROM order_events WHERE client_op_id = ?1 LIMIT 1",
                    params![op_id],
                    |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
                )
                .optional()?;
            if let Some((ev_type, ev_order_id, ev_actor)) = existing {
                if ev_order_id != order_id {
                    return Err(AppError::validation(
                        "client_op_id belongs to a different order",
                    ));
                }
                if !actor.is_office() && ev_actor != actor.username() {
                    return Err(AppError::new(
                        ErrorCode::ForbiddenRole,
                        "client_op_id belongs to another operator",
                    ));
                }
                if ev_type == EventType::Completed.as_str() {
                    tx.commit()?;
                    drop(conn);
                    return match self.get_order_detail(order_id, actor) {
                        Ok(detail) => Ok(CompleteOrderOutcome::Completed(Box::new(detail))),
                        Err(err)
                            if matches!(
                                err.code,
                                ErrorCode::ForbiddenRole | ErrorCode::OrderNotFound
                            ) =>
                        {
                            Ok(CompleteOrderOutcome::OfflineConflict {
                                order_id,
                                current_performer: None,
                                submitting_operator: actor.username().to_string(),
                                current_file_version: meta.expected_file_version,
                                message: "order is no longer accessible after offline completion"
                                    .to_string(),
                            })
                        }
                        Err(err) => Err(err),
                    };
                }
                if ev_type == EventType::OfflineCompleteConflict.as_str() {
                    return Err(AppError::new(
                        ErrorCode::OfflineCompleteConflict,
                        "offline completion already recorded as conflict",
                    ));
                }
            }
        }

        let Some((op_id, meta)) = validated_op else {
            let cur = load_order_row(&tx, order_id)?;
            if let ActorScope::Operator(username) = actor
                && (cur.published_at.is_none()
                    || cur.performer_username.as_deref() != Some(username.as_str()))
            {
                return Err(AppError::new(
                    ErrorCode::ForbiddenRole,
                    "operator cannot complete unassigned or draft order",
                ));
            }
            check_revision(cur.revision, expected_revision)?;
            if cur.status != OrderStatus::Pending || cur.published_at.is_none() {
                return Err(AppError::new(
                    ErrorCode::OrderImmutableInStatus,
                    "only published pending orders can be completed",
                ));
            }
            let required = matches!(actor, ActorScope::Coordinator(_));
            let (rc, rt) = validate_reason(actor.role_code(), required, reason_code, reason_text)?;
            let now = now_ms();
            tx.execute(
                "UPDATE orders SET status = 'done', done_at = ?1, revision = revision + 1, updated_at = ?1
                 WHERE id = ?2",
                params![now, order_id],
            )?;
            insert_event_with_op(
                &tx,
                order_id,
                EventType::Completed,
                actor.username(),
                actor_display_name,
                rc,
                rt.as_deref(),
                Some(r#"{"status":"pending"}"#),
                Some(&serde_json::json!({"status": "done", "done_at": now}).to_string()),
                now,
                None,
            )?;
            let ym = vn_year_month_from_ms(now);
            flag_post_finalize_changes(&tx, &ym, order_id)?;
            tx.commit()?;
            drop(conn);
            return Ok(CompleteOrderOutcome::Completed(Box::new(
                self.get_order_detail(order_id, actor)?,
            )));
        };

        let cur = load_order_row_including_deleted(&tx, order_id)?;
        if !actor.is_office() && cur.published_at.is_none() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "operator cannot complete unassigned or draft order",
            ));
        }

        let performer_matches = match actor {
            ActorScope::Operator(username) => {
                cur.performer_username.as_deref() == Some(username.as_str())
            }
            ActorScope::Manager(_) | ActorScope::Coordinator(_) => true,
        };

        if cur.deleted_at.is_none()
            && cur.published_at.is_some()
            && cur.status == OrderStatus::Done
            && cur.file_version == meta.expected_file_version
            && performer_matches
        {
            let now = now_ms();
            let idemp_after = serde_json::json!({
                "status": "done",
                "done_at": cur.done_at,
                "idempotent_already_done": true,
                "client_op_id": op_id,
                "client_completed_at_ms": meta.client_completed_at_ms,
            })
            .to_string();
            insert_event_with_op(
                &tx,
                order_id,
                EventType::Completed,
                actor.username(),
                actor_display_name,
                None,
                None,
                None,
                Some(&idemp_after),
                now,
                Some(&op_id),
            )?;
            tx.commit()?;
            drop(conn);
            return Ok(CompleteOrderOutcome::Completed(Box::new(
                self.get_order_detail(order_id, actor)?,
            )));
        }

        let clean = cur.deleted_at.is_none()
            && cur.published_at.is_some()
            && cur.status == OrderStatus::Pending
            && cur.file_version == meta.expected_file_version
            && cur.revision == expected_revision
            && performer_matches;

        let now = now_ms();
        if clean {
            let required = matches!(actor, ActorScope::Coordinator(_));
            let (rc, rt) = validate_reason(actor.role_code(), required, reason_code, reason_text)?;
            tx.execute(
                "UPDATE orders SET status = 'done', done_at = ?1, revision = revision + 1, updated_at = ?1
                 WHERE id = ?2",
                params![now, order_id],
            )?;
            let month_boundary_drift = meta
                .client_completed_at_ms
                .is_some_and(|c| vn_year_month_from_ms(c) != vn_year_month_from_ms(now));
            let after_payload = serde_json::json!({
                "status": "done",
                "done_at": now,
                "client_op_id": op_id,
                "client_completed_at_ms": meta.client_completed_at_ms,
                "month_boundary_drift": month_boundary_drift,
            })
            .to_string();
            insert_event_with_op(
                &tx,
                order_id,
                EventType::Completed,
                actor.username(),
                actor_display_name,
                rc,
                rt.as_deref(),
                Some(r#"{"status":"pending"}"#),
                Some(&after_payload),
                now,
                Some(&op_id),
            )?;
            let ym = vn_year_month_from_ms(now);
            flag_post_finalize_changes(&tx, &ym, order_id)?;
            tx.commit()?;
            drop(conn);
            return Ok(CompleteOrderOutcome::Completed(Box::new(
                self.get_order_detail(order_id, actor)?,
            )));
        }

        let conflict_after = serde_json::json!({
            "client_op_id": op_id,
            "expected_revision": expected_revision,
            "current_revision": cur.revision,
            "expected_file_version": meta.expected_file_version,
            "current_file_version": cur.file_version,
            "current_status": cur.status.as_str(),
            "deleted": cur.deleted_at.is_some(),
            "current_performer": cur.performer_username,
            "client_completed_at_ms": meta.client_completed_at_ms,
        })
        .to_string();
        insert_event_with_op(
            &tx,
            order_id,
            EventType::OfflineCompleteConflict,
            actor.username(),
            actor_display_name,
            None,
            None,
            None,
            Some(&conflict_after),
            now,
            Some(&op_id),
        )?;
        tx.commit()?;
        Ok(CompleteOrderOutcome::OfflineConflict {
            order_id,
            current_performer: cur.performer_username,
            submitting_operator: actor.username().to_string(),
            current_file_version: cur.file_version,
            message: "offline completion conflicted with newer office update".to_string(),
        })
    }

    pub fn reopen_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
    ) -> Result<OrderDetailRecord, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can reopen orders",
            ));
        }
        let (rc, rt) = validate_reason(actor.role_code(), true, reason_code, reason_text)?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status != OrderStatus::Done {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "only done orders can be reopened",
            ));
        }
        let now = now_ms();
        tx.execute(
            "UPDATE orders SET status = 'pending', done_at = NULL, seen_at = NULL, revision = revision + 1, updated_at = ?1
             WHERE id = ?2",
            params![now, order_id],
        )?;
        insert_event(
            &tx,
            order_id,
            EventType::Reopened,
            actor.username(),
            actor_display_name,
            rc,
            rt.as_deref(),
            Some(&serde_json::json!({"status": "done", "done_at": cur.done_at}).to_string()),
            Some(r#"{"status":"pending","done_at":null}"#),
            now,
        )?;
        if let Some(done_ms) = cur.done_at {
            flag_post_finalize_changes(&tx, &vn_year_month_from_ms(done_ms), order_id)?;
        } else {
            flag_post_finalize_changes_for_order(&tx, order_id)?;
        }
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, actor)
    }

    pub fn cancel_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
    ) -> Result<CancelOrderResult, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can cancel orders",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status == OrderStatus::Cancelled {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "order is already cancelled",
            ));
        }
        let is_published = cur.published_at.is_some();
        let (rc, rt) = validate_reason(actor.role_code(), is_published, reason_code, reason_text)?;
        let now = now_ms();
        tx.execute(
            "UPDATE orders SET status = 'cancelled', done_at = NULL, revision = revision + 1, updated_at = ?1
             WHERE id = ?2",
            params![now, order_id],
        )?;
        insert_event(
            &tx,
            order_id,
            EventType::Cancelled,
            actor.username(),
            actor_display_name,
            rc,
            rt.as_deref(),
            Some(&serde_json::json!({"status": cur.status.as_str()}).to_string()),
            Some(r#"{"status":"cancelled"}"#),
            now,
        )?;
        if let Some(done_ms) = cur.done_at {
            flag_post_finalize_changes(&tx, &vn_year_month_from_ms(done_ms), order_id)?;
        } else {
            flag_post_finalize_changes_for_order(&tx, order_id)?;
        }

        let mut recycle_candidates = Vec::new();
        if is_published {
            let versions = load_order_file_versions(&tx, order_id)?;
            for v in versions {
                if v.path_source_type == PathSourceType::Dropzone
                    && !is_file_shared_in_tx(&tx, order_id, &v.file_rel_path)?
                {
                    recycle_candidates.push(v.file_rel_path);
                }
            }
        }
        tx.commit()?;
        drop(conn);

        let detail = self.get_order_detail(order_id, actor)?;
        Ok(CancelOrderResult {
            was_published: is_published,
            recycle_candidates,
            detail,
        })
    }

    pub fn soft_delete_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
    ) -> Result<i64, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can soft-delete orders",
            ));
        }
        let (rc, rt) = validate_reason(actor.role_code(), true, reason_code, reason_text)?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status != OrderStatus::Cancelled {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "only cancelled orders can be soft-deleted",
            ));
        }
        let now = now_ms();
        tx.execute(
            "UPDATE orders SET deleted_at = ?1, revision = revision + 1, updated_at = ?1 WHERE id = ?2",
            params![now, order_id],
        )?;
        insert_event(
            &tx,
            order_id,
            EventType::SoftDeleted,
            actor.username(),
            actor_display_name,
            rc,
            rt.as_deref(),
            Some(r#"{"deleted_at":null}"#),
            Some(&serde_json::json!({"deleted_at": now}).to_string()),
            now,
        )?;
        flag_post_finalize_changes_for_order(&tx, order_id)?;
        tx.commit()?;
        Ok(now)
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

    pub fn list_probe_target_orders(
        &self,
        cutoff_ms: i64,
    ) -> Result<Vec<ProbeOrderTarget>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, published_at, status, path_source_type, dropzone_rel_path, file_rel_path, file_version
             FROM orders
             WHERE deleted_at IS NULL
               AND (status = 'pending' OR (status = 'done' AND done_at >= ?1))",
        )?;
        let rows = stmt
            .query_map(params![cutoff_ms], |row| {
                let status_str: String = row.get(2)?;
                let src_str: Option<String> = row.get(3)?;
                Ok(ProbeOrderTarget {
                    id: row.get(0)?,
                    published_at: row.get(1)?,
                    status: OrderStatus::parse(&status_str).unwrap_or(OrderStatus::Pending),
                    path_source_type: src_str.and_then(|s| PathSourceType::parse(&s).ok()),
                    dropzone_rel_path: row.get(4)?,
                    file_rel_path: row.get(5)?,
                    file_version: row.get(6)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn list_old_version_cleanup_candidates(
        &self,
    ) -> Result<Vec<OldVersionCandidate>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT v.order_id, o.file_version, v.version_no, v.file_rel_path
             FROM order_file_versions v
             JOIN orders o ON o.id = v.order_id
             WHERE o.deleted_at IS NULL
               AND o.status = 'pending'
               AND o.file_version > 1
               AND v.version_no < o.file_version
               AND v.path_source_type = 'dropzone'
               AND NOT EXISTS (
                   SELECT 1 FROM orders o2
                   WHERE o2.id <> o.id
                     AND o2.deleted_at IS NULL
                     AND o2.status <> 'cancelled'
                     AND o2.file_rel_path = v.file_rel_path
               )
               AND NOT EXISTS (
                   SELECT 1 FROM order_file_versions v2
                   JOIN orders o3 ON o3.id = v2.order_id
                   WHERE v2.order_id <> o.id
                     AND o3.deleted_at IS NULL
                     AND o3.status <> 'cancelled'
                     AND v2.file_rel_path = v.file_rel_path
               )",
        )?;
        let rows = stmt
            .query_map([], |row| {
                Ok(OldVersionCandidate {
                    order_id: row.get(0)?,
                    current_file_version: row.get(1)?,
                    old_version_no: row.get(2)?,
                    file_rel_path: row.get(3)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn list_retention_cleanup_candidates(
        &self,
        cutoff_ms: i64,
    ) -> Result<Vec<String>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT DISTINCT v.file_rel_path
             FROM order_file_versions v
             JOIN orders o ON o.id = v.order_id
             WHERE v.path_source_type = 'dropzone'
               AND o.status IN ('done', 'cancelled')
               AND COALESCE(o.done_at, o.updated_at) <= ?1
               AND NOT EXISTS (
                   SELECT 1 FROM order_file_versions v2
                   JOIN orders o2 ON o2.id = v2.order_id
                   WHERE v2.file_rel_path = v.file_rel_path
                     AND o2.deleted_at IS NULL
                     AND (o2.status = 'pending' OR COALESCE(o2.done_at, o2.updated_at) > ?1)
               )",
        )?;
        let rows = stmt
            .query_map(params![cutoff_ms], |row| row.get(0))?
            .collect::<Result<Vec<String>, _>>()?;
        Ok(rows)
    }

    pub fn get_monthly_reports(&self, year_month: &str) -> Result<MonthlyReportsView, AppError> {
        let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(year_month)?;
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, year_month, revision_no, created_by_username, created_by_display_name,
                    total_orders, total_area_mm2, has_post_finalize_changes, created_at
             FROM monthly_reports
             WHERE year_month = ?1
             ORDER BY revision_no DESC",
        )?;
        let reports = stmt
            .query_map(params![year_month], |row| {
                Ok(MonthlyReportRecord {
                    id: row.get(0)?,
                    year_month: row.get(1)?,
                    revision_no: row.get(2)?,
                    created_by_username: row.get(3)?,
                    created_by_display_name: row.get(4)?,
                    total_orders: row.get(5)?,
                    total_area_mm2: row.get(6)?,
                    has_post_finalize_changes: row.get::<_, i64>(7)? != 0,
                    created_at: row.get(8)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;

        let live_rows = query_done_rows_in_range(&conn, start_ms, end_ms)?;
        let mut live_total_area_mm2 = 0_i64;
        for item in &live_rows {
            live_total_area_mm2 = live_total_area_mm2.saturating_add(item.area_mm2);
        }
        Ok(MonthlyReportsView {
            year_month: year_month.to_string(),
            reports,
            live_total_orders: live_rows.len() as i64,
            live_total_area_mm2,
            live_items: live_rows,
        })
    }

    pub fn finalize_monthly_report(
        &self,
        year_month: &str,
        actor_username: &str,
        actor_display_name: &str,
    ) -> Result<MonthlyReportDetail, AppError> {
        let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(year_month)?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let items = query_done_rows_in_range(&tx, start_ms, end_ms)?;

        let prev_rev: Option<i64> = tx.query_row(
            "SELECT MAX(revision_no) FROM monthly_reports WHERE year_month = ?1",
            params![year_month],
            |row| row.get(0),
        )?;
        let next_rev = prev_rev.unwrap_or(0) + 1;
        let total_orders = items.len() as i64;
        let mut total_area_mm2 = 0_i64;
        for item in &items {
            total_area_mm2 = total_area_mm2.saturating_add(item.area_mm2);
        }
        let now = now_ms();
        tx.execute(
            "INSERT INTO monthly_reports (
                year_month, revision_no, created_by_username, created_by_display_name,
                total_orders, total_area_mm2, has_post_finalize_changes, created_at
             ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, 0, ?7)",
            params![
                year_month,
                next_rev,
                actor_username,
                actor_display_name,
                total_orders,
                total_area_mm2,
                now
            ],
        )?;
        let report_id = tx.last_insert_rowid();
        for item in &items {
            tx.execute(
                "INSERT INTO monthly_report_items (
                    report_id, order_id, order_code, customer_name,
                    assignee_username, assignee_display_name,
                    performer_username, performer_display_name,
                    printer_code, printer_name, material_name,
                    width_mm, height_mm, quantity, area_mm2, done_at
                 ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16)",
                params![
                    report_id,
                    item.order_id,
                    item.order_code,
                    item.customer_name,
                    item.assignee_username,
                    item.assignee_display_name,
                    item.performer_username,
                    item.performer_display_name,
                    item.printer_code,
                    item.printer_name,
                    item.material_name,
                    item.width_mm,
                    item.height_mm,
                    item.quantity,
                    item.area_mm2,
                    item.done_at
                ],
            )?;
        }
        tx.commit()?;
        Ok(MonthlyReportDetail {
            report: MonthlyReportRecord {
                id: report_id,
                year_month: year_month.to_string(),
                revision_no: next_rev,
                created_by_username: actor_username.to_string(),
                created_by_display_name: actor_display_name.to_string(),
                total_orders,
                total_area_mm2,
                has_post_finalize_changes: false,
                created_at: now,
            },
            items,
        })
    }

    pub fn get_monthly_report_export_rows(
        &self,
        report_id: i64,
    ) -> Result<Vec<ExportRow>, AppError> {
        let conn = self.lock()?;
        let exists: Option<i64> = conn
            .query_row(
                "SELECT id FROM monthly_reports WHERE id = ?1",
                params![report_id],
                |row| row.get(0),
            )
            .optional()?;
        if exists.is_none() {
            return Err(AppError::new(
                ErrorCode::OrderNotFound,
                "monthly report not found",
            ));
        }
        let mut stmt = conn.prepare(
            "SELECT m.order_code, m.customer_name, m.assignee_display_name,
                    m.performer_username, m.performer_display_name, m.printer_name,
                    m.material_name, m.width_mm, m.height_mm, m.quantity, m.area_mm2,
                    COALESCE(o.file_version, 1), COALESCE(o.received_date, ''),
                    m.done_at, COALESCE(o.notes, '')
             FROM monthly_report_items m
             LEFT JOIN orders o ON o.id = m.order_id
             WHERE m.report_id = ?1
             ORDER BY m.done_at ASC, m.order_id ASC",
        )?;
        let rows = stmt
            .query_map(params![report_id], map_export_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn query_export_rows(
        &self,
        actor: &ActorScope,
        query: &OrderListQuery,
    ) -> Result<Vec<ExportRow>, AppError> {
        let conn = self.lock()?;
        let mut clauses: Vec<&str> = vec!["o.deleted_at IS NULL", "o.status = 'done'"];
        let mut args: Vec<Value> = Vec::new();
        if let ActorScope::Operator(username) = actor {
            clauses.push("o.performer_username = ?");
            args.push(Value::Text(username.clone()));
        }
        if let Some(month) = query.month.as_deref().filter(|s| !s.is_empty()) {
            let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(month)?;
            clauses.push("o.done_at >= ? AND o.done_at < ?");
            args.push(Value::Integer(start_ms));
            args.push(Value::Integer(end_ms));
        }
        if let Some(printer_id) = query.printer_id {
            clauses.push("o.printer_id = ?");
            args.push(Value::Integer(printer_id));
        }
        if let Some(assignee) = query.assignee.as_deref().filter(|s| !s.is_empty()) {
            clauses.push("o.assignee_username = ?");
            args.push(Value::Text(assignee.to_string()));
        }
        if let Some(performer) = query.performer.as_deref().filter(|s| !s.is_empty()) {
            clauses.push("o.performer_username = ?");
            args.push(Value::Text(performer.to_string()));
        }
        if let Some(q) = query.q.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            let pattern = format!("%{}%", escape_like(q));
            clauses.push(
                "(o.code LIKE ? ESCAPE '\\' OR COALESCE(o.customer_name, '') LIKE ? ESCAPE '\\')",
            );
            args.push(Value::Text(pattern.clone()));
            args.push(Value::Text(pattern));
        }
        let sql = format!(
            "SELECT o.code, COALESCE(o.customer_name, ''), o.assignee_display_name,
                    COALESCE(o.performer_username, ''), COALESCE(o.performer_display_name, ''),
                    COALESCE(p.name, ''), COALESCE(m.name, ''),
                    COALESCE(o.width_mm, 0), COALESCE(o.height_mm, 0),
                    COALESCE(o.quantity, 0), COALESCE(o.area_mm2, 0),
                    o.file_version, COALESCE(o.received_date, ''),
                    COALESCE(o.done_at, o.updated_at), COALESCE(o.notes, '')
             FROM orders o
             LEFT JOIN printers p ON p.id = o.printer_id
             LEFT JOIN materials m ON m.id = o.material_id
             WHERE {}
             ORDER BY o.done_at ASC, o.id ASC",
            clauses.join(" AND ")
        );
        let mut stmt = conn.prepare(&sql)?;
        let rows = stmt
            .query_map(params_from_iter(args.iter()), map_export_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SessionRecord {
    pub id: i64,
    pub username: String,
    pub display_name: String,
    pub role_code: RoleCode,
    pub device_id: String,
    pub created_at: i64,
    pub expires_at: i64,
    pub revoked_at: Option<i64>,
    pub revoked_by: Option<String>,
}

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

#[derive(Debug, Clone, Default, Deserialize)]
pub struct DraftInput {
    pub customer_name: Option<String>,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_date: Option<String>,
    pub printer_id: Option<i64>,
    pub material_id: Option<i64>,
    pub width_mm: Option<i64>,
    pub height_mm: Option<i64>,
    pub quantity: Option<i64>,
    pub dim_unit: Option<DimUnit>,
    pub area_unit: Option<AreaUnit>,
    pub notes: Option<String>,
    pub post_process_ids: Option<Vec<i64>>,
}

#[derive(Debug, Clone, Default, Deserialize)]
pub struct OrderPatchInput {
    pub expected_revision: i64,
    pub customer_name: Option<String>,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_date: Option<String>,
    pub printer_id: Option<i64>,
    pub material_id: Option<i64>,
    pub width_mm: Option<i64>,
    pub height_mm: Option<i64>,
    pub quantity: Option<i64>,
    pub dim_unit: Option<DimUnit>,
    pub area_unit: Option<AreaUnit>,
    pub manual_file_rel_path: Option<String>,
    pub notes: Option<String>,
    pub post_process_ids: Option<Vec<i64>>,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct ChangePrinterInput {
    pub expected_revision: i64,
    pub printer_id: i64,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
}

#[derive(Debug, Clone, Default, Deserialize)]
pub struct OrderListQuery {
    pub limit: Option<i64>,
    pub cursor: Option<String>,
    pub scope: Option<String>,
    pub month: Option<String>,
    pub status: Option<OrderStatus>,
    pub printer_id: Option<i64>,
    pub assignee: Option<String>,
    pub performer: Option<String>,
    pub q: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct OrderRecord {
    pub id: i64,
    pub code: String,
    pub customer_name: Option<String>,
    pub assignee_username: String,
    pub assignee_display_name: String,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_date: Option<String>,
    pub printer_id: Option<i64>,
    pub printer_code: Option<String>,
    pub printer_name: Option<String>,
    pub material_id: Option<i64>,
    pub material_name: Option<String>,
    pub width_mm: Option<i64>,
    pub height_mm: Option<i64>,
    pub quantity: Option<i64>,
    pub area_mm2: Option<i64>,
    pub dim_unit: DimUnit,
    pub area_unit: AreaUnit,
    pub path_source_type: Option<PathSourceType>,
    pub dropzone_rel_path: Option<String>,
    pub pending_dropzone_cleanup_path: Option<String>,
    pub file_rel_path: Option<String>,
    pub file_version: i32,
    pub published_at: Option<i64>,
    pub file_published_at: Option<i64>,
    pub status: OrderStatus,
    pub seen_at: Option<i64>,
    pub done_at: Option<i64>,
    pub deleted_at: Option<i64>,
    pub notes: Option<String>,
    pub revision: i64,
    pub created_at: i64,
    pub updated_at: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct OrderFileVersionRecord {
    pub id: i64,
    pub order_id: i64,
    pub version_no: i32,
    pub path_source_type: PathSourceType,
    pub file_name: String,
    pub file_rel_path: String,
    pub published_at: i64,
    pub published_by_display_name: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct OrderEventRecord {
    pub id: i64,
    pub order_id: i64,
    pub event_type: String,
    pub actor_username: String,
    pub actor_display_name: String,
    pub reason_code: Option<String>,
    pub reason_text: Option<String>,
    pub before_json: Option<String>,
    pub after_json: Option<String>,
    pub created_at: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct OrderDetailRecord {
    pub order: OrderRecord,
    pub post_process_ids: Vec<i64>,
    pub file_versions: Vec<OrderFileVersionRecord>,
    pub events: Vec<OrderEventRecord>,
}

#[derive(Debug, Clone)]
pub struct OrderListPage {
    pub items: Vec<OrderRecord>,
    pub next_cursor: Option<String>,
}

#[derive(Debug, Clone)]
pub struct PatchOrderResult {
    pub old_performer_username: Option<String>,
    pub print_spec_changed: bool,
    pub detail: OrderDetailRecord,
}

#[derive(Debug, Clone, Serialize)]
pub struct SeenResult {
    pub order_id: i64,
    pub file_version: i32,
    pub seen_at: Option<i64>,
    pub revision: i64,
    pub ignored_stale: bool,
    pub newly_marked: bool,
}

#[derive(Debug, Clone)]
pub struct CancelOrderResult {
    pub was_published: bool,
    pub recycle_candidates: Vec<String>,
    pub detail: OrderDetailRecord,
}

#[derive(Debug, Clone)]
pub struct ProbeOrderTarget {
    pub id: i64,
    pub published_at: Option<i64>,
    pub status: OrderStatus,
    pub path_source_type: Option<PathSourceType>,
    pub dropzone_rel_path: Option<String>,
    pub file_rel_path: Option<String>,
    pub file_version: i32,
}

#[derive(Debug, Clone)]
pub struct OldVersionCandidate {
    pub order_id: i64,
    pub current_file_version: i32,
    pub old_version_no: i32,
    pub file_rel_path: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct MonthlyReportRecord {
    pub id: i64,
    pub year_month: String,
    pub revision_no: i64,
    pub created_by_username: String,
    pub created_by_display_name: String,
    pub total_orders: i64,
    pub total_area_mm2: i64,
    pub has_post_finalize_changes: bool,
    pub created_at: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct ReportSnapshotItem {
    pub order_id: i64,
    pub order_code: String,
    pub customer_name: String,
    pub assignee_username: String,
    pub assignee_display_name: String,
    pub performer_username: String,
    pub performer_display_name: String,
    pub printer_code: String,
    pub printer_name: String,
    pub material_name: String,
    pub width_mm: i64,
    pub height_mm: i64,
    pub quantity: i64,
    pub area_mm2: i64,
    pub done_at: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct MonthlyReportsView {
    pub year_month: String,
    pub reports: Vec<MonthlyReportRecord>,
    pub live_total_orders: i64,
    pub live_total_area_mm2: i64,
    pub live_items: Vec<ReportSnapshotItem>,
}

#[derive(Debug, Clone, Serialize)]
pub struct MonthlyReportDetail {
    pub report: MonthlyReportRecord,
    pub items: Vec<ReportSnapshotItem>,
}

#[derive(Debug, Clone)]
pub struct ExportRow {
    pub order_code: String,
    pub customer_name: String,
    pub assignee_display_name: String,
    pub performer_username: String,
    pub performer_display_name: String,
    pub printer_name: String,
    pub material_name: String,
    pub width_mm: i64,
    pub height_mm: i64,
    pub quantity: i64,
    pub area_mm2: i64,
    pub file_version: i32,
    pub received_date: String,
    pub done_at: i64,
    pub notes: String,
}

fn parse_order_code_prefix(filename: &str) -> Option<(i32, i64)> {
    let rest = filename.strip_prefix("PW-")?;
    let (year_s, after_year) = rest.split_once('-')?;
    if year_s.len() != 4 || after_year.len() < 6 {
        return None;
    }
    let year: i32 = year_s.parse().ok()?;
    let seq_part = after_year.split('_').next()?;
    if seq_part.len() != 6 || !seq_part.chars().all(|c| c.is_ascii_digit()) {
        return None;
    }
    let seq: i64 = seq_part.parse().ok()?;
    Some((year, seq))
}

fn is_unique_violation(err: &rusqlite::Error) -> bool {
    matches!(
        err,
        rusqlite::Error::SqliteFailure(f, _) if f.code == rusqlite::ErrorCode::ConstraintViolation
    )
}

fn clean_opt_text(v: Option<String>) -> Option<String> {
    v.map(|s| s.trim().to_string()).filter(|s| !s.is_empty())
}

fn check_revision(actual: i64, expected: i64) -> Result<(), AppError> {
    if actual != expected {
        return Err(AppError::new(
            ErrorCode::RevisionConflict,
            format!("expected revision {expected}, actual {actual}"),
        ));
    }
    Ok(())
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

fn validate_post_process_ids(conn: &Connection, ids: &[i64]) -> Result<(), AppError> {
    for id in ids {
        let exists: Option<i64> = conn
            .query_row(
                "SELECT id FROM post_processes WHERE id = ?1",
                params![id],
                |row| row.get(0),
            )
            .optional()?;
        if exists.is_none() {
            return Err(AppError::new(
                ErrorCode::CatalogItemNotFound,
                format!("post_process {id} not found"),
            ));
        }
    }
    Ok(())
}

fn replace_order_post_processes(
    tx: &Transaction<'_>,
    order_id: i64,
    ids: &[i64],
) -> Result<(), AppError> {
    tx.execute(
        "DELETE FROM order_post_processes WHERE order_id = ?1",
        params![order_id],
    )?;
    for id in ids {
        tx.execute(
            "INSERT OR IGNORE INTO order_post_processes (order_id, post_process_id) VALUES (?1, ?2)",
            params![order_id, id],
        )?;
    }
    Ok(())
}

fn allocate_order_code(tx: &Transaction<'_>, now: i64) -> Result<String, AppError> {
    let year = vn_year_from_ms(now);
    tx.execute(
        "INSERT INTO order_sequences (year, last_seq) VALUES (?1, 1)
         ON CONFLICT(year) DO UPDATE SET last_seq = last_seq + 1",
        params![year],
    )?;
    let seq: i64 = tx.query_row(
        "SELECT last_seq FROM order_sequences WHERE year = ?1",
        params![year],
        |row| row.get(0),
    )?;
    Ok(format!("PW-{year:04}-{seq:06}"))
}

fn validate_draft_specs(conn: &Connection, input: &DraftInput) -> Result<Option<i64>, AppError> {
    if let Some(d) = input
        .received_date
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        && !is_valid_yyyy_mm_dd(d)
    {
        return Err(AppError::validation("received_date must be YYYY-MM-DD"));
    }
    let width = match input.width_mm {
        Some(v) => {
            let u =
                u32::try_from(v).map_err(|_| AppError::validation("width_mm must be positive"))?;
            Some(Mm::width(u)?)
        }
        None => None,
    };
    let height = match input.height_mm {
        Some(v) => {
            let u =
                u32::try_from(v).map_err(|_| AppError::validation("height_mm must be positive"))?;
            Some(Mm::height(u)?)
        }
        None => None,
    };
    let qty = match input.quantity {
        Some(v) => {
            let u =
                u32::try_from(v).map_err(|_| AppError::validation("quantity must be positive"))?;
            Some(Quantity::new(u)?)
        }
        None => None,
    };
    let area = compute_optional_area(
        width.map(|m| m.get() as i64),
        height.map(|m| m.get() as i64),
        qty.map(|q| q.get() as i64),
    )?;

    let printer_max_w: Option<i64> = match input.printer_id {
        Some(pid) => {
            let row: Option<(i64, i64)> = conn
                .query_row(
                    "SELECT max_width_mm, active FROM printers WHERE id = ?1",
                    params![pid],
                    |r| Ok((r.get(0)?, r.get(1)?)),
                )
                .optional()?;
            let Some((max_w, _active)) = row else {
                return Err(AppError::new(
                    ErrorCode::CatalogItemNotFound,
                    "printer not found",
                ));
            };
            Some(max_w)
        }
        None => None,
    };

    if let Some(mid) = input.material_id {
        let exists: Option<i64> = conn
            .query_row(
                "SELECT id FROM materials WHERE id = ?1",
                params![mid],
                |r| r.get(0),
            )
            .optional()?;
        if exists.is_none() {
            return Err(AppError::new(
                ErrorCode::CatalogItemNotFound,
                "material not found",
            ));
        }
    }

    if let (Some(max_w), Some(w), Some(h)) = (printer_max_w, width, height) {
        let max_u32 = u32::try_from(max_w)
            .map_err(|_| AppError::validation("printer max_width_mm must be positive"))?;
        let max_mm = Mm::printer_max_width(max_u32)?;
        check_roll_width(w, h, max_mm)?;
    }

    if let (Some(pid), Some(mid)) = (input.printer_id, input.material_id) {
        let compat: Option<i64> = conn
            .query_row(
                "SELECT 1 FROM printer_materials WHERE printer_id = ?1 AND material_id = ?2",
                params![pid, mid],
                |r| r.get(0),
            )
            .optional()?;
        if compat.is_none() {
            return Err(AppError::new(
                ErrorCode::MaterialIncompatible,
                "selected material is not compatible with selected printer",
            ));
        }
    }
    if let Some(pp) = &input.post_process_ids {
        validate_post_process_ids(conn, pp)?;
    }
    Ok(area)
}

fn compute_optional_area(
    width_mm: Option<i64>,
    height_mm: Option<i64>,
    quantity: Option<i64>,
) -> Result<Option<i64>, AppError> {
    match (width_mm, height_mm, quantity) {
        (Some(w), Some(h), Some(q)) => {
            let w_mm =
                Mm::width(u32::try_from(w).map_err(|_| AppError::validation("invalid width"))?)?;
            let h_mm =
                Mm::height(u32::try_from(h).map_err(|_| AppError::validation("invalid height"))?)?;
            let q_val = Quantity::new(
                u32::try_from(q).map_err(|_| AppError::validation("invalid quantity"))?,
            )?;
            Ok(Some(AreaMm2::compute(w_mm, h_mm, q_val)?.get()))
        }
        _ => Ok(None),
    }
}

#[allow(clippy::too_many_arguments)]
fn insert_draft_row(
    tx: &Transaction<'_>,
    code: &str,
    assignee_username: &str,
    assignee_display_name: &str,
    input: &DraftInput,
    source_type: Option<PathSourceType>,
    dropzone_rel_path: Option<&str>,
    file_rel_path: Option<&str>,
    now: i64,
) -> Result<i64, AppError> {
    let customer = clean_opt_text(input.customer_name.clone());
    let perf_user = clean_opt_text(input.performer_username.clone());
    let perf_disp =
        clean_opt_text(input.performer_display_name.clone()).or_else(|| perf_user.clone());
    let recv_date = clean_opt_text(input.received_date.clone());
    let notes = clean_opt_text(input.notes.clone());
    let area = compute_optional_area(input.width_mm, input.height_mm, input.quantity)?;
    let dim_unit = input.dim_unit.unwrap_or(DimUnit::Mm);
    let area_unit = input.area_unit.unwrap_or(AreaUnit::M2);

    tx.execute(
        "INSERT INTO orders (
            code, customer_name, assignee_username, assignee_display_name,
            performer_username, performer_display_name, received_date,
            printer_id, material_id, width_mm, height_mm, quantity, area_mm2,
            dim_unit, area_unit, path_source_type, dropzone_rel_path, file_rel_path,
            file_version, status, notes, revision, created_at, updated_at
         ) VALUES (
            ?1, ?2, ?3, ?4, ?5, ?6, ?7,
            ?8, ?9, ?10, ?11, ?12, ?13,
            ?14, ?15, ?16, ?17, ?18,
            0, 'pending', ?19, 1, ?20, ?20
         )",
        params![
            code,
            customer,
            assignee_username,
            assignee_display_name,
            perf_user,
            perf_disp,
            recv_date,
            input.printer_id,
            input.material_id,
            input.width_mm,
            input.height_mm,
            input.quantity,
            area,
            dim_unit.as_str(),
            area_unit.as_str(),
            source_type.map(|s| s.as_str()),
            dropzone_rel_path,
            file_rel_path,
            notes,
            now
        ],
    )?;
    let order_id = tx.last_insert_rowid();
    if let Some(pp) = &input.post_process_ids {
        let mut sorted = pp.clone();
        sorted.sort_unstable();
        sorted.dedup();
        replace_order_post_processes(tx, order_id, &sorted)?;
    }
    Ok(order_id)
}

fn ensure_publish_fields_complete(
    conn: &Connection,
    order: &OrderRecord,
) -> Result<PathSourceType, AppError> {
    if order.customer_name.as_deref().is_none_or(str::is_empty)
        || order
            .performer_username
            .as_deref()
            .is_none_or(str::is_empty)
        || order.received_date.as_deref().is_none_or(str::is_empty)
        || order.printer_id.is_none()
        || order.material_id.is_none()
        || order.width_mm.is_none()
        || order.height_mm.is_none()
        || order.quantity.is_none()
    {
        return Err(AppError::validation(
            "all required order fields must be filled before publishing",
        ));
    }
    let spec = DraftInput {
        customer_name: order.customer_name.clone(),
        performer_username: order.performer_username.clone(),
        performer_display_name: order.performer_display_name.clone(),
        received_date: order.received_date.clone(),
        printer_id: order.printer_id,
        material_id: order.material_id,
        width_mm: order.width_mm,
        height_mm: order.height_mm,
        quantity: order.quantity,
        dim_unit: Some(order.dim_unit),
        area_unit: Some(order.area_unit),
        notes: order.notes.clone(),
        post_process_ids: None,
    };
    validate_draft_specs(conn, &spec)?;

    match order.path_source_type {
        Some(PathSourceType::Dropzone) => {
            if order.dropzone_rel_path.as_deref().is_none_or(str::is_empty) {
                return Err(AppError::validation(
                    "missing dropzone_rel_path for publish",
                ));
            }
            Ok(PathSourceType::Dropzone)
        }
        Some(PathSourceType::Manual) => {
            if order.file_rel_path.as_deref().is_none_or(str::is_empty) {
                return Err(AppError::validation(
                    "missing manual file_rel_path for publish",
                ));
            }
            Ok(PathSourceType::Manual)
        }
        None => Err(AppError::validation(
            "order must attach a file before publishing",
        )),
    }
}

fn validate_client_op_id(raw: &str) -> Result<String, AppError> {
    let trimmed = raw.trim();
    let valid = !trimmed.is_empty()
        && trimmed.len() <= MAX_CLIENT_OP_ID_LEN
        && trimmed
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_'));
    if !valid {
        return Err(AppError::validation("invalid client_op_id"));
    }
    Ok(trimmed.to_string())
}

#[allow(clippy::too_many_arguments)]
fn insert_event(
    tx: &Transaction<'_>,
    order_id: i64,
    event_type: EventType,
    actor_username: &str,
    actor_display_name: &str,
    reason_code: Option<ReasonCode>,
    reason_text: Option<&str>,
    before_json: Option<&str>,
    after_json: Option<&str>,
    created_at: i64,
) -> Result<(), AppError> {
    insert_event_with_op(
        tx,
        order_id,
        event_type,
        actor_username,
        actor_display_name,
        reason_code,
        reason_text,
        before_json,
        after_json,
        created_at,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
fn insert_event_with_op(
    tx: &Transaction<'_>,
    order_id: i64,
    event_type: EventType,
    actor_username: &str,
    actor_display_name: &str,
    reason_code: Option<ReasonCode>,
    reason_text: Option<&str>,
    before_json: Option<&str>,
    after_json: Option<&str>,
    created_at: i64,
    client_op_id: Option<&str>,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT INTO order_events (
            order_id, event_type, actor_username, actor_display_name,
            reason_code, reason_text, before_json, after_json, client_op_id, created_at
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
        params![
            order_id,
            event_type.as_str(),
            actor_username,
            actor_display_name,
            reason_code.map(|r| r.as_str()),
            reason_text,
            before_json,
            after_json,
            client_op_id,
            created_at
        ],
    )?;
    Ok(())
}

fn flag_post_finalize_changes(
    tx: &Transaction<'_>,
    year_month: &str,
    order_id: i64,
) -> Result<(), AppError> {
    tx.execute(
        "UPDATE monthly_reports SET has_post_finalize_changes = 1
         WHERE year_month = ?1
            OR id IN (SELECT report_id FROM monthly_report_items WHERE order_id = ?2)",
        params![year_month, order_id],
    )?;
    Ok(())
}

fn flag_post_finalize_changes_for_order(
    tx: &Transaction<'_>,
    order_id: i64,
) -> Result<(), AppError> {
    tx.execute(
        "UPDATE monthly_reports SET has_post_finalize_changes = 1
         WHERE id IN (SELECT report_id FROM monthly_report_items WHERE order_id = ?1)",
        params![order_id],
    )?;
    Ok(())
}

fn is_file_shared_in_tx(
    tx: &Transaction<'_>,
    excluding_order_id: i64,
    file_rel_path: &str,
) -> Result<bool, AppError> {
    let found: Option<i64> = tx
        .query_row(
            "SELECT 1 FROM order_file_versions v
             JOIN orders o ON o.id = v.order_id
             WHERE v.order_id <> ?1
               AND v.file_rel_path = ?2
               AND o.status <> 'cancelled'
               AND o.deleted_at IS NULL
             LIMIT 1",
            params![excluding_order_id, file_rel_path],
            |row| row.get(0),
        )
        .optional()?;
    Ok(found.is_some())
}

fn load_order_row(conn: &Connection, order_id: i64) -> Result<OrderRecord, AppError> {
    load_order_row_internal(conn, order_id, false)
}

fn load_order_row_including_deleted(
    conn: &Connection,
    order_id: i64,
) -> Result<OrderRecord, AppError> {
    load_order_row_internal(conn, order_id, true)
}

fn load_order_row_internal(
    conn: &Connection,
    order_id: i64,
    include_deleted: bool,
) -> Result<OrderRecord, AppError> {
    let deleted_filter = if include_deleted {
        ""
    } else {
        " AND o.deleted_at IS NULL"
    };
    let sql = format!(
        "SELECT
            o.id, o.code, o.customer_name, o.assignee_username, o.assignee_display_name,
            o.performer_username, o.performer_display_name, o.received_date,
            o.printer_id, p.code, p.name,
            o.material_id, m.name,
            o.width_mm, o.height_mm, o.quantity, o.area_mm2,
            o.dim_unit, o.area_unit, o.path_source_type, o.dropzone_rel_path,
            o.pending_dropzone_cleanup_path, o.file_rel_path, o.file_version,
            o.published_at, o.file_published_at, o.status, o.seen_at, o.done_at,
            o.deleted_at, o.notes, o.revision, o.created_at, o.updated_at
         FROM orders o
         LEFT JOIN printers p ON p.id = o.printer_id
         LEFT JOIN materials m ON m.id = o.material_id
         WHERE o.id = ?1{deleted_filter}"
    );
    let row: Option<OrderRecord> = conn
        .query_row(&sql, params![order_id], map_order_row)
        .optional()?;
    row.ok_or_else(|| AppError::new(ErrorCode::OrderNotFound, "order not found"))
}

fn load_order_post_process_ids(conn: &Connection, order_id: i64) -> Result<Vec<i64>, AppError> {
    let mut stmt = conn.prepare(
        "SELECT post_process_id FROM order_post_processes WHERE order_id = ?1 ORDER BY post_process_id ASC",
    )?;
    let rows = stmt
        .query_map(params![order_id], |row| row.get(0))?
        .collect::<Result<Vec<i64>, _>>()?;
    Ok(rows)
}

fn load_order_file_versions(
    conn: &Connection,
    order_id: i64,
) -> Result<Vec<OrderFileVersionRecord>, AppError> {
    let mut stmt = conn.prepare(
        "SELECT id, order_id, version_no, path_source_type, file_name, file_rel_path, published_at, published_by_display_name
         FROM order_file_versions WHERE order_id = ?1 ORDER BY version_no ASC",
    )?;
    let rows = stmt
        .query_map(params![order_id], |row| {
            let src: String = row.get(3)?;
            let path_source_type = PathSourceType::parse(&src).unwrap_or(PathSourceType::Dropzone);
            Ok(OrderFileVersionRecord {
                id: row.get(0)?,
                order_id: row.get(1)?,
                version_no: row.get(2)?,
                path_source_type,
                file_name: row.get(4)?,
                file_rel_path: row.get(5)?,
                published_at: row.get(6)?,
                published_by_display_name: row.get(7)?,
            })
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}

fn load_order_events(conn: &Connection, order_id: i64) -> Result<Vec<OrderEventRecord>, AppError> {
    let mut stmt = conn.prepare(
        "SELECT id, order_id, event_type, actor_username, actor_display_name,
                reason_code, reason_text, before_json, after_json, created_at
         FROM order_events WHERE order_id = ?1 ORDER BY created_at ASC, id ASC",
    )?;
    let rows = stmt
        .query_map(params![order_id], |row| {
            Ok(OrderEventRecord {
                id: row.get(0)?,
                order_id: row.get(1)?,
                event_type: row.get(2)?,
                actor_username: row.get(3)?,
                actor_display_name: row.get(4)?,
                reason_code: row.get(5)?,
                reason_text: row.get(6)?,
                before_json: row.get(7)?,
                after_json: row.get(8)?,
                created_at: row.get(9)?,
            })
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}

fn query_done_rows_in_range(
    conn: &Connection,
    start_ms: i64,
    end_ms: i64,
) -> Result<Vec<ReportSnapshotItem>, AppError> {
    let mut stmt = conn.prepare(
        "SELECT o.id, o.code, COALESCE(o.customer_name, ''),
                o.assignee_username, o.assignee_display_name,
                COALESCE(o.performer_username, ''), COALESCE(o.performer_display_name, ''),
                COALESCE(p.code, ''), COALESCE(p.name, ''), COALESCE(m.name, ''),
                COALESCE(o.width_mm, 0), COALESCE(o.height_mm, 0),
                COALESCE(o.quantity, 0), COALESCE(o.area_mm2, 0),
                o.done_at
         FROM orders o
         LEFT JOIN printers p ON p.id = o.printer_id
         LEFT JOIN materials m ON m.id = o.material_id
         WHERE o.deleted_at IS NULL
           AND o.status = 'done'
           AND o.done_at >= ?1
           AND o.done_at < ?2
         ORDER BY o.done_at ASC, o.id ASC",
    )?;
    let rows = stmt
        .query_map(params![start_ms, end_ms], |row| {
            Ok(ReportSnapshotItem {
                order_id: row.get(0)?,
                order_code: row.get(1)?,
                customer_name: row.get(2)?,
                assignee_username: row.get(3)?,
                assignee_display_name: row.get(4)?,
                performer_username: row.get(5)?,
                performer_display_name: row.get(6)?,
                printer_code: row.get(7)?,
                printer_name: row.get(8)?,
                material_name: row.get(9)?,
                width_mm: row.get(10)?,
                height_mm: row.get(11)?,
                quantity: row.get(12)?,
                area_mm2: row.get(13)?,
                done_at: row.get(14)?,
            })
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}

fn map_session_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<SessionRecord> {
    let role_str: String = row.get(3)?;
    let role_code = RoleCode::parse(&role_str).unwrap_or(RoleCode::Operator);
    Ok(SessionRecord {
        id: row.get(0)?,
        username: row.get(1)?,
        display_name: row.get(2)?,
        role_code,
        device_id: row.get(4)?,
        created_at: row.get(5)?,
        expires_at: row.get(6)?,
        revoked_at: row.get(7)?,
        revoked_by: row.get(8)?,
    })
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

fn map_order_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<OrderRecord> {
    let dim_s: String = row.get(17)?;
    let area_s: String = row.get(18)?;
    let src_s: Option<String> = row.get(19)?;
    let status_s: String = row.get(26)?;

    Ok(OrderRecord {
        id: row.get(0)?,
        code: row.get(1)?,
        customer_name: row.get(2)?,
        assignee_username: row.get(3)?,
        assignee_display_name: row.get(4)?,
        performer_username: row.get(5)?,
        performer_display_name: row.get(6)?,
        received_date: row.get(7)?,
        printer_id: row.get(8)?,
        printer_code: row.get(9)?,
        printer_name: row.get(10)?,
        material_id: row.get(11)?,
        material_name: row.get(12)?,
        width_mm: row.get(13)?,
        height_mm: row.get(14)?,
        quantity: row.get(15)?,
        area_mm2: row.get(16)?,
        dim_unit: DimUnit::parse(&dim_s).unwrap_or(DimUnit::Mm),
        area_unit: AreaUnit::parse(&area_s).unwrap_or(AreaUnit::M2),
        path_source_type: src_s.and_then(|s| PathSourceType::parse(&s).ok()),
        dropzone_rel_path: row.get(20)?,
        pending_dropzone_cleanup_path: row.get(21)?,
        file_rel_path: row.get(22)?,
        file_version: row.get(23)?,
        published_at: row.get(24)?,
        file_published_at: row.get(25)?,
        status: OrderStatus::parse(&status_s).unwrap_or(OrderStatus::Pending),
        seen_at: row.get(27)?,
        done_at: row.get(28)?,
        deleted_at: row.get(29)?,
        notes: row.get(30)?,
        revision: row.get(31)?,
        created_at: row.get(32)?,
        updated_at: row.get(33)?,
    })
}

fn map_export_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<ExportRow> {
    Ok(ExportRow {
        order_code: row.get(0)?,
        customer_name: row.get(1)?,
        assignee_display_name: row.get(2)?,
        performer_username: row.get(3)?,
        performer_display_name: row.get(4)?,
        printer_name: row.get(5)?,
        material_name: row.get(6)?,
        width_mm: row.get(7)?,
        height_mm: row.get(8)?,
        quantity: row.get(9)?,
        area_mm2: row.get(10)?,
        file_version: row.get(11)?,
        received_date: row.get(12)?,
        done_at: row.get(13)?,
        notes: row.get(14)?,
    })
}

fn encode_cursor(created_at: i64, id: i64) -> String {
    URL_SAFE_NO_PAD.encode(format!("{created_at}:{id}"))
}

fn decode_cursor(raw: &str) -> Result<(i64, i64), AppError> {
    let bytes = URL_SAFE_NO_PAD
        .decode(raw)
        .map_err(|_| AppError::validation("invalid pagination cursor"))?;
    let text = String::from_utf8(bytes)
        .map_err(|_| AppError::validation("invalid pagination cursor encoding"))?;
    let (ts_s, id_s) = text
        .split_once(':')
        .ok_or_else(|| AppError::validation("malformed pagination cursor"))?;
    let ts: i64 = ts_s
        .parse()
        .map_err(|_| AppError::validation("invalid cursor timestamp"))?;
    let id: i64 = id_s
        .parse()
        .map_err(|_| AppError::validation("invalid cursor id"))?;
    Ok((ts, id))
}

fn escape_like(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    for ch in raw.chars() {
        if matches!(ch, '\\' | '%' | '_') {
            out.push('\\');
        }
        out.push(ch);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn revoke_all_returns_only_newly_revoked_sessions() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("failed to open test database");
        };
        let Ok(prior) = db.create_session("a", "prior", "Prior", RoleCode::Operator, "device-a")
        else {
            panic!("failed to create prior session");
        };
        let Ok(active) = db.create_session("b", "active", "Active", RoleCode::Operator, "device-b")
        else {
            panic!("failed to create active session");
        };
        assert!(matches!(
            db.revoke_session(prior.id, "original-manager"),
            Ok(true)
        ));

        assert!(matches!(db.revoke_all_sessions("manager"), Ok(ids) if ids == vec![active.id]));
        assert!(matches!(db.revoke_all_sessions("manager"), Ok(ids) if ids.is_empty()));
        let Ok(Some(prior)) = db.get_session_by_token_hash("a") else {
            panic!("prior session not found");
        };
        let Ok(Some(active)) = db.get_session_by_token_hash("b") else {
            panic!("active session not found");
        };
        assert_eq!(prior.revoked_by.as_deref(), Some("original-manager"));
        assert_eq!(active.revoked_by.as_deref(), Some("manager"));
    }

    fn seed_catalog(db: &Db) -> (i64, i64) {
        let Ok(printer) = db.create_printer("TAIMES", "Taimes C8", 3200, 1) else {
            panic!("failed to create printer");
        };
        let Ok(material) = db.create_material("Hiflex 3.2m", 1) else {
            panic!("failed to create material");
        };
        if let Err(e) = db.set_printer_materials(printer.id, &[material.id]) {
            panic!("failed to link printer material: {e}");
        }
        (printer.id, material.id)
    }

    #[test]
    fn schema_migration_sets_user_version_and_default_retention() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        let Ok(days) = db.get_file_retention_days() else {
            panic!("retention read failed");
        };
        assert_eq!(days, 14);
        assert!(db.set_file_retention_days(0, "admin").is_ok());
        let Ok(updated) = db.get_file_retention_days() else {
            panic!("retention re-read failed");
        };
        assert_eq!(updated, 0);
    }

    #[test]
    fn v1_to_v2_migration_backfills_active_drafts_and_dropzone_inbox_works() {
        let Ok(raw) = Connection::open_in_memory() else {
            panic!("raw open failed");
        };
        assert!(raw.execute_batch(INITIAL_SCHEMA_SQL).is_ok());
        let v_before: i64 = raw
            .query_row("PRAGMA user_version;", [], |row| row.get(0))
            .unwrap_or(-1);
        assert_eq!(v_before, 1);

        assert!(
            raw.execute(
                "INSERT INTO orders (code, assignee_username, assignee_display_name, path_source_type, dropzone_rel_path, status, created_at, updated_at)
                 VALUES ('PW-2026-000001', 'coord1', 'Coord One', 'dropzone', 'ThietKe01/banner.tif', 'pending', 1000, 1000)",
                [],
            )
            .is_ok()
        );
        assert!(
            raw.execute(
                "INSERT INTO orders (code, assignee_username, assignee_display_name, path_source_type, pending_dropzone_cleanup_path, file_rel_path, file_version, published_at, status, created_at, updated_at)
                 VALUES ('PW-2026-000002', 'coord1', 'Coord One', 'dropzone', 'old.tif', '2026-11-22/PW-2026-000002_v1_old.tif', 1, 1000, 'pending', 1000, 1000)",
                [],
            )
            .is_ok()
        );

        let Ok(db) = Db::init_connection(raw) else {
            panic!("init_connection failed");
        };
        {
            let Ok(conn) = db.lock() else {
                panic!("lock failed");
            };
            let v_after: i64 = conn
                .query_row("PRAGMA user_version;", [], |row| row.get(0))
                .unwrap_or(-1);
            assert_eq!(v_after, 2);
        }
        assert_eq!(
            db.list_pending_dropzone_cleanups()
                .unwrap_or_default()
                .len(),
            0
        );

        let staged = db.list_dropzone_items().unwrap_or_default();
        assert_eq!(staged.len(), 1);
        assert_eq!(staged[0].rel_path, "ThietKe01/banner.tif");

        let Ok((added, dup)) = db.add_dropzone_items(
            &[
                "ThietKe01/banner.tif".to_string(),
                "ThietKe01/poster.tif".to_string(),
            ],
            "coord1",
            "Coord One",
        ) else {
            panic!("add_dropzone_items failed");
        };
        assert_eq!(added, vec!["ThietKe01/poster.tif".to_string()]);
        assert_eq!(dup, vec!["ThietKe01/banner.tif".to_string()]);

        let Ok((removed, skipped)) = db.remove_dropzone_items(&[
            "ThietKe01/banner.tif".to_string(),
            "ThietKe01/poster.tif".to_string(),
        ]) else {
            panic!("remove_dropzone_items failed");
        };
        assert_eq!(skipped, vec!["ThietKe01/banner.tif".to_string()]);
        assert_eq!(removed, vec!["ThietKe01/poster.tif".to_string()]);
    }

    #[test]
    fn sequence_sync_from_disk_advances_order_counter() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        let day_dir = dir.path().join("2026-11-22");
        if std::fs::create_dir_all(&day_dir).is_err() {
            panic!("mkdir failed");
        }
        if std::fs::write(day_dir.join("PW-2026-000042_v1_banner.tif"), b"x").is_err() {
            panic!("write failed");
        }
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        let Ok(synced) = db.sync_order_sequences_from_disk(dir.path()) else {
            panic!("sync failed");
        };
        assert_eq!(synced, 1);

        let Ok(created) = db.create_manual_draft(
            "coord1",
            "Coord One",
            &DraftInput::default(),
            Some("2026-11-22/manual.tif"),
        ) else {
            panic!("create manual draft failed");
        };
        let year = vn_year_from_ms(now_ms());
        if year == 2026 {
            assert_eq!(created.order.code, "PW-2026-000043");
        }
    }

    #[test]
    fn seen_does_not_bump_revision_and_stale_seen_returns_ok() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        let (pid, mid) = seed_catalog(&db);
        let Ok(draft) = db.create_manual_draft(
            "coord1",
            "Coord One",
            &DraftInput {
                customer_name: Some("ACME".to_string()),
                performer_username: Some("in01".to_string()),
                received_date: Some("2026-11-22".to_string()),
                printer_id: Some(pid),
                material_id: Some(mid),
                width_mm: Some(1000),
                height_mm: Some(2000),
                quantity: Some(2),
                ..Default::default()
            },
            Some("2026/11/test.tif"),
        ) else {
            panic!("draft failed");
        };
        let Ok(pub_detail) = db.commit_publish(
            draft.order.id,
            draft.order.revision,
            "coord1",
            "Coord One",
            "2026/11/test.tif",
            None,
        ) else {
            panic!("publish failed");
        };
        let rev_after_pub = pub_detail.order.revision;
        let op = ActorScope::Operator("in01".to_string());
        let Ok(seen) = db.mark_seen(draft.order.id, &op, 1) else {
            panic!("seen failed");
        };
        assert!(!seen.ignored_stale);
        assert!(seen.newly_marked);
        assert!(seen.seen_at.is_some());
        assert_eq!(seen.revision, rev_after_pub);

        let Ok(repeat_seen) = db.mark_seen(draft.order.id, &op, 1) else {
            panic!("repeat seen failed");
        };
        assert!(!repeat_seen.ignored_stale);
        assert!(!repeat_seen.newly_marked);

        let Ok(v2) = db.commit_replace_file(
            draft.order.id,
            rev_after_pub,
            "coord1",
            "Coord One",
            Some(ReasonCode::CustomerFileUpdated),
            None,
            "2026-11-22/PW-2026-000001_v2_new.tif",
            "new.tif",
        ) else {
            panic!("replace failed");
        };
        let Ok(stale_seen) = db.mark_seen(draft.order.id, &op, 1) else {
            panic!("stale seen should ignore silently");
        };
        assert!(stale_seen.ignored_stale);
        assert!(!stale_seen.newly_marked);
        assert_eq!(stale_seen.revision, v2.order.revision);
    }

    #[test]
    fn monthly_finalize_and_post_finalize_change_flag_work() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        let (pid, mid) = seed_catalog(&db);
        let Ok(draft) = db.create_manual_draft(
            "coord1",
            "Coord One",
            &DraftInput {
                customer_name: Some("ACME".to_string()),
                performer_username: Some("in01".to_string()),
                received_date: Some("2026-11-22".to_string()),
                printer_id: Some(pid),
                material_id: Some(mid),
                width_mm: Some(1000),
                height_mm: Some(2000),
                quantity: Some(1),
                ..Default::default()
            },
            Some("2026/11/test.tif"),
        ) else {
            panic!("draft failed");
        };
        let Ok(pub_order) = db.commit_publish(
            draft.order.id,
            draft.order.revision,
            "coord1",
            "Coord One",
            "2026/11/test.tif",
            None,
        ) else {
            panic!("publish failed");
        };
        let op = ActorScope::Operator("in01".to_string());
        let Ok(done_order) = db.complete_order(
            pub_order.order.id,
            &op,
            "In 01",
            pub_order.order.revision,
            None,
            None,
        ) else {
            panic!("complete failed");
        };
        let Some(done_at) = done_order.order.done_at else {
            panic!("missing done_at");
        };
        let ym = vn_year_month_from_ms(done_at);
        let Ok(snap) = db.finalize_monthly_report(&ym, "coord1", "Coord One") else {
            panic!("finalize failed");
        };
        assert_eq!(snap.report.revision_no, 1);
        assert_eq!(snap.report.total_orders, 1);
        assert!(!snap.report.has_post_finalize_changes);

        let coord = ActorScope::Coordinator("coord1".to_string());
        if let Err(e) = db.reopen_order(
            done_order.order.id,
            &coord,
            "Coord One",
            done_order.order.revision,
            Some(ReasonCode::DataEntryCorrection),
            None,
        ) {
            panic!("reopen failed: {e}");
        }
        let Ok(view) = db.get_monthly_reports(&ym) else {
            panic!("get monthly reports failed");
        };
        assert!(view.reports[0].has_post_finalize_changes);
    }

    #[test]
    fn cursor_pagination_returns_all_orders_without_duplicates() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        for i in 1..=5 {
            if let Err(e) = db.create_manual_draft(
                "coord1",
                "Coord One",
                &DraftInput {
                    customer_name: Some(format!("Cust {i}")),
                    ..Default::default()
                },
                Some("2026/11/file.tif"),
            ) {
                panic!("draft {i} failed: {e}");
            }
        }
        let scope = ActorScope::Coordinator("coord1".to_string());
        let Ok(p1) = db.list_orders(
            &scope,
            &OrderListQuery {
                limit: Some(2),
                ..Default::default()
            },
        ) else {
            panic!("page 1 failed");
        };
        assert_eq!(p1.items.len(), 2);
        let Some(c1) = p1.next_cursor else {
            panic!("missing cursor 1");
        };
        let Ok(p2) = db.list_orders(
            &scope,
            &OrderListQuery {
                limit: Some(2),
                cursor: Some(c1),
                ..Default::default()
            },
        ) else {
            panic!("page 2 failed");
        };
        assert_eq!(p2.items.len(), 2);
        let Some(c2) = p2.next_cursor else {
            panic!("missing cursor 2");
        };
        let Ok(p3) = db.list_orders(
            &scope,
            &OrderListQuery {
                limit: Some(2),
                cursor: Some(c2),
                ..Default::default()
            },
        ) else {
            panic!("page 3 failed");
        };
        assert_eq!(p3.items.len(), 1);
        assert!(p3.next_cursor.is_none());
    }
}
