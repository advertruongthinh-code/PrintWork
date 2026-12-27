//! SQLite WAL persistence layer for PrintWork.

pub mod audit;
pub mod catalogs;
pub mod deliveries;
pub mod dropzone;
pub mod export_templates;
pub mod orders;
pub mod reports;
pub mod role_mapping_change;
pub mod sessions;

use std::collections::BTreeMap;
use std::path::Path;
use std::sync::{Arc, Mutex, MutexGuard};

use rusqlite::{Connection, params};

use crate::domain::is_valid_yyyy_mm_dd;
use crate::error::{AppError, ErrorCode};

pub use catalogs::{AdminSettings, PrinterRecord, SimpleCatalogRecord};
pub use deliveries::{
    DeliveryAckItem, DeliveryAckResult, DeliveryAckStatus, DeliveryMilestone, DeliveryRecord,
    is_unknown_device,
};
pub use dropzone::StagedDropzoneItem;
pub use orders::{
    AlertCatchupPage, BatchCompleteItem, BatchConflictInfo, BatchDuplicateItem, BatchOrderFailed,
    BatchOrderResponse, BatchOrderSucceeded, BatchPatchFieldsInput, BatchRevisionItem,
    CancelOrderResult, ChangePrinterInput, CompleteOrderOutcome, DraftInput, OfflineCompleteMeta,
    OldVersionCandidate, OrderAlertEventRecord, OrderDetailRecord, OrderEventRecord,
    OrderFileVersionRecord, OrderListPage, OrderListQuery, OrderPatchInput, OrderRecord,
    PatchOrderResult, ProbeOrderTarget, SeenResult,
};
pub use reports::{
    ExportRow, MonthlyReportDetail, MonthlyReportRecord, MonthlyReportsView, ReportSnapshotItem,
};
pub use role_mapping_change::{
    RoleMappingChangePhase, RoleMappingChangeRecord, RoleMappingCommitInput,
    RoleMappingHistoryRecord, RoleMappingRecoveryOutcome, recover_role_mapping_change,
};
pub use sessions::SessionRecord;

const INITIAL_SCHEMA_SQL: &str = include_str!("../../migrations/0001_initial_schema.sql");
const DROPZONE_INBOX_MIGRATION_SQL: &str = include_str!("../../migrations/0002_dropzone_inbox.sql");
const DELETION_AUDIT_LOG_MIGRATION_SQL: &str =
    include_str!("../../migrations/0003_deletion_audit_log.sql");
const DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL: &str =
    include_str!("../../migrations/0004_duplicate_batch_receipts.sql");
const NETWORK_ZONE_MIGRATION_SQL: &str = include_str!("../../migrations/0005_network_zone.sql");
const ROLE_MAPPING_HASH_MIGRATION_SQL: &str =
    include_str!("../../migrations/0006_sessions_role_mapping_hash.sql");
const EXPECTED_DELIVERY_MIGRATION_SQL: &str =
    include_str!("../../migrations/0007_expected_delivery_and_catalog_lifecycle.sql");
const SESSIONS_AD_SIDS_MIGRATION_SQL: &str =
    include_str!("../../migrations/0008_sessions_ad_sids.sql");
const ORDER_DELIVERIES_MIGRATION_SQL: &str =
    include_str!("../../migrations/0009_order_deliveries.sql");
const REPORT_CHANGES_MIGRATION_SQL: &str =
    include_str!("../../migrations/0010_report_kind_and_changes.sql");

/// Highest `PRAGMA user_version` set by the migrations in `server/migrations/`.
pub const LATEST_SCHEMA_VERSION: i64 = 10;

#[derive(Debug, Clone)]
pub struct PendingRecycleEntry {
    pub id: i64,
    pub order_id: i64,
    pub file_rel_path: String,
    pub kind: String,
    pub source_identity: Option<String>,
    pub attempts: i64,
    pub last_error: Option<String>,
    pub created_at: i64,
    pub hold_reason: Option<String>,
}

/// Temporarily switches the locked SQLite connection to `PRAGMA synchronous = FULL` and always
/// restores `NORMAL` on drop (both `Ok` and `Err` paths) before `Db::lock()` is released.
/// Must only be constructed when no SQLite transaction is open on `conn`.
pub(crate) struct SynchronousFullGuard<'a> {
    conn: &'a mut Connection,
}

impl<'a> SynchronousFullGuard<'a> {
    pub(crate) fn enter(conn: &'a mut Connection) -> Result<Self, AppError> {
        conn.execute_batch("PRAGMA synchronous = FULL;")?;
        Ok(Self { conn })
    }

    pub(crate) fn conn(&mut self) -> &mut Connection {
        self.conn
    }
}

impl Drop for SynchronousFullGuard<'_> {
    fn drop(&mut self) {
        if let Err(err) = self.conn.execute_batch("PRAGMA synchronous = NORMAL;") {
            tracing::error!(error = %err, "failed to restore PRAGMA synchronous = NORMAL");
        }
    }
}

#[derive(Clone)]
pub struct Db {
    pub(crate) conn: Arc<Mutex<Connection>>,
}

impl Db {
    pub fn open(path: &Path) -> Result<Self, AppError> {
        Self::open_with_deployment(path, uuid::Uuid::from_u128(1))
    }

    pub fn open_with_deployment(path: &Path, deployment_id: uuid::Uuid) -> Result<Self, AppError> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)
                .map_err(|e| AppError::internal(format!("failed to create db directory: {e}")))?;
        }
        let conn = Connection::open(path)?;
        Self::init_connection_with_deployment(conn, deployment_id)
    }

    pub fn open_in_memory() -> Result<Self, AppError> {
        Self::open_in_memory_with_deployment(uuid::Uuid::from_u128(1))
    }

    pub fn open_in_memory_with_deployment(deployment_id: uuid::Uuid) -> Result<Self, AppError> {
        let conn = Connection::open_in_memory()?;
        Self::init_connection_with_deployment(conn, deployment_id)
    }

    #[cfg(test)]
    pub(crate) fn init_connection(conn: Connection) -> Result<Self, AppError> {
        Self::init_connection_with_deployment(conn, uuid::Uuid::from_u128(1))
    }

    pub(crate) fn init_connection_with_deployment(
        conn: Connection,
        deployment_id: uuid::Uuid,
    ) -> Result<Self, AppError> {
        conn.execute_batch(
            "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;",
        )?;
        let version: i64 = conn.query_row("PRAGMA user_version;", [], |row| row.get(0))?;
        if version > LATEST_SCHEMA_VERSION {
            return Err(AppError::validation(format!(
                "database schema v{version} is newer than supported v{LATEST_SCHEMA_VERSION}"
            )));
        }
        if version < 1 {
            conn.execute_batch(INITIAL_SCHEMA_SQL)?;
        }
        if version < 2 {
            conn.execute_batch(DROPZONE_INBOX_MIGRATION_SQL)?;
        }
        if version < 3 {
            conn.execute_batch(DELETION_AUDIT_LOG_MIGRATION_SQL)?;
        }
        if version < 4 {
            conn.execute_batch(DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL)?;
        }
        if version < 5 {
            conn.execute_batch(NETWORK_ZONE_MIGRATION_SQL)?;
        }
        if version < 6 {
            conn.execute_batch(ROLE_MAPPING_HASH_MIGRATION_SQL)?;
        }
        if version < 7 {
            conn.execute_batch(EXPECTED_DELIVERY_MIGRATION_SQL)?;
        }
        if version < 8 {
            conn.execute_batch(SESSIONS_AD_SIDS_MIGRATION_SQL)?;
        }
        if version < 9 {
            conn.execute_batch(ORDER_DELIVERIES_MIGRATION_SQL)?;
        }
        if version < 10 {
            conn.execute_batch(REPORT_CHANGES_MIGRATION_SQL)?;
        }
        let dep_str = deployment_id.to_string();
        let existing: Option<String> = rusqlite::OptionalExtension::optional(conn.query_row(
            "SELECT deployment_id FROM deployment_identity WHERE id = 1",
            [],
            |row| row.get(0),
        ))?;
        match existing {
            Some(stored) if stored != dep_str => {
                return Err(AppError::validation(
                    "deployment_id does not match database deployment_identity",
                ));
            }
            None => {
                conn.execute(
                    "INSERT INTO deployment_identity (id, deployment_id, created_at) VALUES (1, ?1, ?2)",
                    params![dep_str, crate::domain::now_ms()],
                )?;
            }
            _ => {}
        }
        Ok(Self {
            conn: Arc::new(Mutex::new(conn)),
        })
    }

    pub fn latest_order_event_id(&self) -> Result<i64, AppError> {
        let conn = self.lock()?;
        let max_id: Option<i64> =
            conn.query_row("SELECT MAX(id) FROM order_events", [], |row| row.get(0))?;
        Ok(max_id.unwrap_or(0))
    }

    pub fn enqueue_pending_recycle(
        &self,
        order_id: i64,
        file_rel_path: &str,
        kind: &str,
        source_identity: Option<&str>,
    ) -> Result<i64, AppError> {
        let mut conn = self.lock()?;
        if kind == "publish_intent" {
            let mut sync_guard = SynchronousFullGuard::enter(&mut conn)?;
            sync_guard.conn().execute(
                "INSERT INTO pending_recycle_paths (order_id, file_rel_path, kind, source_identity, created_at)
                 VALUES (?1, ?2, ?3, ?4, ?5)",
                params![order_id, file_rel_path, kind, source_identity, crate::domain::now_ms()],
            )?;
            return Ok(sync_guard.conn().last_insert_rowid());
        }
        conn.execute(
            "INSERT INTO pending_recycle_paths (order_id, file_rel_path, kind, source_identity, created_at)
             VALUES (?1, ?2, ?3, ?4, ?5)",
            params![order_id, file_rel_path, kind, source_identity, crate::domain::now_ms()],
        )?;
        Ok(conn.last_insert_rowid())
    }

    pub fn set_pending_recycle_hold_reason(&self, id: i64, reason: &str) -> Result<(), AppError> {
        let conn = self.lock()?;
        conn.execute(
            "UPDATE pending_recycle_paths SET hold_reason = ?1 WHERE id = ?2",
            params![reason, id],
        )?;
        Ok(())
    }

    pub fn is_file_held_in_pending_recycle(&self, file_rel_path: &str) -> Result<bool, AppError> {
        let conn = self.lock()?;
        let count: i64 = conn.query_row(
            "SELECT COUNT(*) FROM pending_recycle_paths
             WHERE file_rel_path = ?1 AND hold_reason IS NOT NULL",
            params![file_rel_path],
            |row| row.get(0),
        )?;
        Ok(count > 0)
    }

    pub fn verify_deployment_id(&self, expected: uuid::Uuid) -> Result<(), AppError> {
        let conn = self.lock()?;
        let stored: Option<String> = rusqlite::OptionalExtension::optional(conn.query_row(
            "SELECT deployment_id FROM deployment_identity WHERE id = 1",
            [],
            |row| row.get(0),
        ))?;
        if stored.as_deref() != Some(expected.to_string().as_str()) {
            return Err(AppError::new(
                ErrorCode::DeploymentMismatch,
                "deployment_id does not match database deployment_identity",
            ));
        }
        Ok(())
    }

    pub fn list_pending_recycle_paths(&self) -> Result<Vec<PendingRecycleEntry>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, order_id, file_rel_path, kind, source_identity, attempts, last_error, created_at, hold_reason
             FROM pending_recycle_paths
             ORDER BY created_at ASC, id ASC",
        )?;
        let rows = stmt
            .query_map([], |row| {
                Ok(PendingRecycleEntry {
                    id: row.get(0)?,
                    order_id: row.get(1)?,
                    file_rel_path: row.get(2)?,
                    kind: row.get(3)?,
                    source_identity: row.get(4)?,
                    attempts: row.get(5)?,
                    last_error: row.get(6)?,
                    created_at: row.get(7)?,
                    hold_reason: row.get(8)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn delete_pending_recycle_path(&self, id: i64) -> Result<(), AppError> {
        let conn = self.lock()?;
        conn.execute(
            "DELETE FROM pending_recycle_paths WHERE id = ?1",
            params![id],
        )?;
        Ok(())
    }

    pub fn record_pending_recycle_failure(&self, id: i64, err: &str) -> Result<(), AppError> {
        let conn = self.lock()?;
        conn.execute(
            "UPDATE pending_recycle_paths SET attempts = attempts + 1, last_error = ?1 WHERE id = ?2",
            params![err, id],
        )?;
        Ok(())
    }

    pub fn is_file_referenced_active(&self, file_rel_path: &str) -> Result<bool, AppError> {
        let conn = self.lock()?;
        let count: i64 = conn.query_row(
            "SELECT COUNT(*) FROM orders
             WHERE deleted_at IS NULL AND status != 'cancelled' AND file_rel_path = ?1",
            params![file_rel_path],
            |row| row.get(0),
        )?;
        Ok(count > 0)
    }

    pub(crate) fn lock(&self) -> Result<MutexGuard<'_, Connection>, AppError> {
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
}

pub(crate) fn parse_order_code_prefix(filename: &str) -> Option<(i32, i64)> {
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

pub(crate) fn is_unique_violation(err: &rusqlite::Error) -> bool {
    matches!(
        err,
        rusqlite::Error::SqliteFailure(f, _) if f.code == rusqlite::ErrorCode::ConstraintViolation
    )
}

pub(crate) fn clean_opt_text(v: Option<String>) -> Option<String> {
    v.map(|s| s.trim().to_string()).filter(|s| !s.is_empty())
}

pub(crate) fn check_revision(actual: i64, expected: i64) -> Result<(), AppError> {
    if actual != expected {
        return Err(AppError::new(
            ErrorCode::RevisionConflict,
            format!("expected revision {expected}, actual {actual}"),
        ));
    }
    Ok(())
}

pub(crate) fn escape_like(raw: &str) -> String {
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
    use crate::domain::{
        ActorScope, MutationOrigin, NetworkZone, ReasonCode, RoleCode, now_ms, vn_year_from_ms,
        vn_year_month_from_ms,
    };

    pub(crate) fn seed_test_session(db: &Db) -> i64 {
        let tok = format!("test-tok-{}", uuid::Uuid::new_v4().simple());
        let Ok(s) = db.create_session(
            &tok,
            "admin",
            "Admin",
            RoleCode::Manager,
            "dev-test",
            NetworkZone::OfficeLan,
            "test-hash",
            Some(r#"["S-1-5-21-1-2-3-1105"]"#),
        ) else {
            panic!("failed to create test session");
        };
        s.id
    }

    pub(crate) fn seed_catalog(db: &Db) -> (i64, i64) {
        let sid = seed_test_session(db);
        let Ok(printer) = db.create_printer(
            "TAIMES",
            "Taimes C8",
            3200,
            1,
            "admin",
            sid,
            NetworkZone::OfficeLan,
        ) else {
            panic!("failed to create printer");
        };
        let Ok(material) =
            db.create_material("Hiflex 3.2m", 1, "admin", sid, NetworkZone::OfficeLan)
        else {
            panic!("failed to create material");
        };
        if let Err(e) = db.set_printer_materials(
            printer.id,
            &[material.id],
            "admin",
            sid,
            NetworkZone::OfficeLan,
        ) {
            panic!("failed to link printer material: {e}");
        }
        (printer.id, material.id)
    }

    #[test]
    fn schema_migration_sets_user_version_and_default_retention() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        let sid = seed_test_session(&db);
        let Ok(days) = db.get_file_retention_days() else {
            panic!("retention read failed");
        };
        assert_eq!(days, 14);
        assert!(
            db.set_admin_settings(Some(0), None, "admin", sid, NetworkZone::OfficeLan)
                .is_ok()
        );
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
            assert_eq!(v_after, LATEST_SCHEMA_VERSION);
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

        let sid = seed_test_session(&db);
        let Ok((added, dup)) = db.add_dropzone_items(
            &[
                "ThietKe01/banner.tif".to_string(),
                "ThietKe01/poster.tif".to_string(),
            ],
            "coord1",
            "Coord One",
            sid,
            NetworkZone::OfficeLan,
        ) else {
            panic!("add_dropzone_items failed");
        };
        assert_eq!(added, vec!["ThietKe01/poster.tif".to_string()]);
        assert_eq!(dup, vec!["ThietKe01/banner.tif".to_string()]);

        let Ok((removed, skipped)) = db.remove_dropzone_items(
            &[
                "ThietKe01/banner.tif".to_string(),
                "ThietKe01/poster.tif".to_string(),
            ],
            "coord1",
            sid,
            NetworkZone::OfficeLan,
        ) else {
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

        let sid = seed_test_session(&db);
        let Ok(created) = db.create_manual_draft(
            "coord1",
            "Coord One",
            &DraftInput::default(),
            Some("2026-11-22/manual.tif"),
            MutationOrigin::new(sid, NetworkZone::OfficeLan),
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
        let sid = seed_test_session(&db);
        let origin = MutationOrigin::new(sid, NetworkZone::OfficeLan);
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
            origin,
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
            origin,
        ) else {
            panic!("publish failed");
        };
        let rev_after_pub = pub_detail.order.revision;
        let op = ActorScope::Operator("in01".to_string());
        let ws_origin = MutationOrigin::new(sid, NetworkZone::WorkshopLan);
        let Ok(seen) = db.mark_seen(draft.order.id, &op, 1, ws_origin) else {
            panic!("seen failed");
        };
        assert!(!seen.ignored_stale);
        assert!(seen.newly_marked);
        assert!(seen.seen_at.is_some());
        assert_eq!(seen.revision, rev_after_pub);

        let Ok(repeat_seen) = db.mark_seen(draft.order.id, &op, 1, ws_origin) else {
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
            origin,
        ) else {
            panic!("replace failed");
        };
        let Ok(stale_seen) = db.mark_seen(draft.order.id, &op, 1, ws_origin) else {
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
        let sid = seed_test_session(&db);
        let origin = MutationOrigin::new(sid, NetworkZone::OfficeLan);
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
            origin,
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
            origin,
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
            MutationOrigin::new(sid, NetworkZone::WorkshopLan),
        ) else {
            panic!("complete failed");
        };
        let Some(done_at) = done_order.order.done_at else {
            panic!("missing done_at");
        };
        let ym = vn_year_month_from_ms(done_at);
        let Ok(snap) =
            db.finalize_monthly_report(&ym, "coord1", "Coord One", sid, NetworkZone::WorkshopLan)
        else {
            panic!("finalize failed");
        };
        assert_eq!(snap.report.revision_no, 1);
        assert_eq!(snap.report.total_orders, 1);
        assert_eq!(snap.report.network_zone, Some(NetworkZone::WorkshopLan));
        assert!(!snap.report.has_post_finalize_changes);

        let coord = ActorScope::Coordinator("coord1".to_string());
        if let Err(e) = db.reopen_order(
            done_order.order.id,
            &coord,
            "Coord One",
            done_order.order.revision,
            Some(ReasonCode::DataEntryCorrection),
            None,
            MutationOrigin::new(sid, NetworkZone::ExternalInternet),
        ) {
            panic!("reopen failed: {e}");
        }
        let Ok(view) = db.get_monthly_reports(&ym) else {
            panic!("get monthly reports failed");
        };
        assert!(view.reports[0].has_post_finalize_changes);
        // Post-finalize flag must preserve the report's original finalize zone.
        assert_eq!(view.reports[0].network_zone, Some(NetworkZone::WorkshopLan));
    }

    #[test]
    fn v2_to_v3_migration_and_delete_draft_rollback_work() {
        let Ok(raw) = Connection::open_in_memory() else {
            panic!("raw open failed");
        };
        assert!(raw.execute_batch(INITIAL_SCHEMA_SQL).is_ok());
        assert!(raw.execute_batch(DROPZONE_INBOX_MIGRATION_SQL).is_ok());
        let v_before: i64 = raw
            .query_row("PRAGMA user_version;", [], |row| row.get(0))
            .unwrap_or(-1);
        assert_eq!(v_before, 2);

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
            assert_eq!(v_after, LATEST_SCHEMA_VERSION);
        }

        let sid = seed_test_session(&db);
        let Ok(draft) = db.create_manual_draft(
            "coord1",
            "Coord One",
            &DraftInput {
                customer_name: Some("Rollback Test".to_string()),
                ..Default::default()
            },
            None,
            MutationOrigin::new(sid, NetworkZone::OfficeLan),
        ) else {
            panic!("create draft failed");
        };

        // Install a failing trigger on orders DELETE to verify the audit insert rolls back atomically.
        {
            let Ok(conn) = db.lock() else {
                panic!("lock failed");
            };
            assert!(
                conn.execute_batch(
                    "CREATE TRIGGER trg_fail_order_delete BEFORE DELETE ON orders
                     BEGIN
                         SELECT RAISE(ABORT, 'simulated delete failure');
                     END;",
                )
                .is_ok()
            );
        }

        let coord = ActorScope::Coordinator("coord1".to_string());
        let err = db.delete_draft_order(
            draft.order.id,
            &coord,
            "Coord One",
            draft.order.revision,
            MutationOrigin::new(sid, NetworkZone::OfficeLan),
        );
        assert!(err.is_err());
        assert!(db.list_deletion_audit_logs().unwrap_or_default().is_empty());
        assert!(db.get_order_detail(draft.order.id, &coord).is_ok());
    }

    #[test]
    fn v5_to_v6_migration_adds_nullable_role_mapping_hash_column() {
        let Ok(raw) = Connection::open_in_memory() else {
            panic!("raw open failed");
        };
        assert!(raw.execute_batch(INITIAL_SCHEMA_SQL).is_ok());
        assert!(raw.execute_batch(DROPZONE_INBOX_MIGRATION_SQL).is_ok());
        assert!(raw.execute_batch(DELETION_AUDIT_LOG_MIGRATION_SQL).is_ok());
        assert!(
            raw.execute_batch(DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL)
                .is_ok()
        );
        assert!(raw.execute_batch(NETWORK_ZONE_MIGRATION_SQL).is_ok());
        assert!(
            raw.execute(
                "INSERT INTO sessions (token_hash, username, display_name, role_code, device_id, created_at, expires_at)
                 VALUES ('legacy', 'u', 'U', 'manager', 'dev', 1000, 9999999999999)",
                [],
            )
            .is_ok()
        );
        let Ok(db) = Db::init_connection(raw) else {
            panic!("init_connection failed");
        };
        let Ok(session) = db.get_session_by_token_hash("legacy") else {
            panic!("legacy session unreadable");
        };
        let Some(session) = session else {
            panic!("legacy session missing");
        };
        assert_eq!(session.role_mapping_hash, None);
        let Ok(version) = db.lock().and_then(|conn| {
            conn.query_row("PRAGMA user_version;", [], |row| row.get::<_, i64>(0))
                .map_err(AppError::from)
        }) else {
            panic!("user_version unreadable");
        };
        assert_eq!(version, LATEST_SCHEMA_VERSION);
    }

    #[test]
    fn v6_to_v7_migration_backfills_sorted_post_process_names() {
        let Ok(raw) = Connection::open_in_memory() else {
            panic!("raw open failed");
        };
        assert!(raw.execute_batch(INITIAL_SCHEMA_SQL).is_ok());
        assert!(raw.execute_batch(DROPZONE_INBOX_MIGRATION_SQL).is_ok());
        assert!(raw.execute_batch(DELETION_AUDIT_LOG_MIGRATION_SQL).is_ok());
        assert!(
            raw.execute_batch(DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL)
                .is_ok()
        );
        assert!(raw.execute_batch(NETWORK_ZONE_MIGRATION_SQL).is_ok());
        assert!(raw.execute_batch(ROLE_MAPPING_HASH_MIGRATION_SQL).is_ok());
        assert!(
            raw.execute_batch(
                "INSERT INTO printers (id, code, name, max_width_mm, active, sort_order, created_at)
                 VALUES (1, 'P1', 'Printer 1', 3200, 1, 0, 1000);
                 INSERT INTO materials (id, name, active, sort_order, created_at)
                 VALUES (1, 'Mat 1', 1, 0, 1000);
                 INSERT INTO post_processes (id, name, active, sort_order, created_at)
                 VALUES (10, 'Zebra Cut', 1, 0, 1000), (11, 'Alpha Fold', 1, 1, 1000);
                 INSERT INTO orders (id, code, assignee_username, assignee_display_name, printer_id, material_id, width_mm, height_mm, quantity, area_mm2, status, done_at, created_at, updated_at)
                 VALUES (50, 'PW-2026-000050', 'coord', 'Coord', 1, 1, 1000, 1000, 1, 1000000, 'done', 2000, 1000, 2000);
                 INSERT INTO order_post_processes (order_id, post_process_id) VALUES (50, 10), (50, 11);
                 INSERT INTO monthly_reports (id, year_month, revision_no, created_by_username, created_by_display_name, total_orders, total_area_mm2, has_post_finalize_changes, created_at)
                 VALUES (7, '2026-11', 1, 'boss', 'Boss', 1, 1000000, 0, 3000);
                 INSERT INTO monthly_report_items (report_id, order_id, order_code, customer_name, assignee_username, assignee_display_name, performer_username, performer_display_name, printer_code, printer_name, material_name, width_mm, height_mm, quantity, area_mm2, done_at)
                 VALUES (7, 50, 'PW-2026-000050', 'Cust', 'coord', 'Coord', 'in01', 'In 01', 'P1', 'Printer 1', 'Mat 1', 1000, 1000, 1, 1000000, 2000);"
            )
            .is_ok()
        );

        let Ok(db) = Db::init_connection(raw) else {
            panic!("init_connection failed");
        };
        let Ok(names) = db.lock().and_then(|conn| {
            conn.query_row(
                "SELECT post_process_names FROM monthly_report_items WHERE report_id = 7 AND order_id = 50",
                [],
                |row| row.get::<_, String>(0),
            )
            .map_err(AppError::from)
        }) else {
            panic!("backfilled post_process_names unreadable");
        };
        assert_eq!(names, "Alpha Fold, Zebra Cut");
    }

    #[test]
    fn v4_to_v5_migration_preserves_legacy_null_and_audits_admin_noop_correctly() {
        let Ok(raw) = Connection::open_in_memory() else {
            panic!("raw open failed");
        };
        assert!(raw.execute_batch(INITIAL_SCHEMA_SQL).is_ok());
        assert!(raw.execute_batch(DROPZONE_INBOX_MIGRATION_SQL).is_ok());
        assert!(raw.execute_batch(DELETION_AUDIT_LOG_MIGRATION_SQL).is_ok());
        assert!(
            raw.execute_batch(DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL)
                .is_ok()
        );
        assert!(
            raw.execute(
                "INSERT INTO orders (code, assignee_username, assignee_display_name, status, created_at, updated_at)
                 VALUES ('PW-2026-000099', 'coord1', 'Coord One', 'pending', 1000, 1000)",
                [],
            )
            .is_ok()
        );
        let Ok(db) = Db::init_connection(raw) else {
            panic!("init_connection failed");
        };
        let Ok(legacy) = db.get_order_detail(1, &ActorScope::Manager("boss".to_string())) else {
            panic!("legacy order missing");
        };
        assert_eq!(legacy.order.last_network_zone, None);

        let (pid, mid) = seed_catalog(&db);
        let sid = seed_test_session(&db);
        let count_before = db.list_admin_audit_logs().unwrap_or_default().len();
        assert_eq!(count_before, 3); // create_printer, create_material, update_printer_materials

        // No-op updates must not add audit rows.
        assert!(
            db.set_printer_materials(pid, &[mid], "boss", sid, NetworkZone::ExternalInternet)
                .is_ok()
        );
        assert!(
            db.update_printer(
                pid,
                Some("Taimes C8"),
                Some(3200),
                Some(true),
                Some(1),
                "boss",
                sid,
                NetworkZone::ExternalInternet,
            )
            .is_ok()
        );
        assert!(
            db.set_admin_settings(Some(7), None, "boss", sid, NetworkZone::ExternalInternet)
                .is_ok()
        );
        assert!(
            db.set_admin_settings(Some(7), None, "boss", sid, NetworkZone::ExternalInternet)
                .is_ok()
        );
        // The first set_admin_settings(7) changes 14 -> 7, second is a no-op.
        let logs = db.list_admin_audit_logs().unwrap_or_default();
        assert_eq!(logs.len(), 4);
        assert_eq!(logs[0].action_type, "update_setting");
        assert_eq!(logs[0].network_zone, NetworkZone::ExternalInternet);
    }

    #[test]
    fn v7_to_v8_migration_adds_nullable_ad_sids_json_column() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        let db_path = dir.path().join("v7.db");
        let dep_id = uuid::Uuid::new_v4();

        // Build a v7 database on disk with one legacy session and one pending_recycle_paths row.
        {
            let Ok(raw) = Connection::open(&db_path) else {
                panic!("raw open failed");
            };
            for sql in [
                INITIAL_SCHEMA_SQL,
                DROPZONE_INBOX_MIGRATION_SQL,
                DELETION_AUDIT_LOG_MIGRATION_SQL,
                DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL,
                NETWORK_ZONE_MIGRATION_SQL,
                ROLE_MAPPING_HASH_MIGRATION_SQL,
                EXPECTED_DELIVERY_MIGRATION_SQL,
            ] {
                assert!(raw.execute_batch(sql).is_ok());
            }
            assert!(
                raw.execute(
                    "INSERT INTO deployment_identity (id, deployment_id, created_at) VALUES (1, ?1, 1000)",
                    params![dep_id.to_string()],
                )
                .is_ok()
            );
            assert!(
                raw.execute(
                    "INSERT INTO sessions (token_hash, username, display_name, role_code, device_id, created_at, expires_at, role_mapping_hash)
                     VALUES ('v7-sess', 'boss', 'Boss', 'manager', 'dev', 1000, 9999999999999, 'hash-v7')",
                    [],
                )
                .is_ok()
            );
            assert!(
                raw.execute(
                    "INSERT INTO pending_recycle_paths (order_id, file_rel_path, kind, created_at)
                     VALUES (1, '2026-12-25/PW-2026-000001_v1_a.tif', 'publish_intent', 1000)",
                    [],
                )
                .is_ok()
            );
            let v_before: i64 = raw
                .query_row("PRAGMA user_version;", [], |row| row.get(0))
                .unwrap_or(-1);
            assert_eq!(v_before, 7);
        }

        // Open once to migrate v7 -> latest, then reopen to confirm it is idempotent.
        for _ in 0..2 {
            let Ok(db) = Db::open_with_deployment(&db_path, dep_id) else {
                panic!("open_with_deployment latest failed");
            };
            let Ok(Some(sess)) = db.get_session_by_token_hash("v7-sess") else {
                panic!("legacy v7 session missing");
            };
            assert_eq!(sess.ad_sids_json, None);
            assert_eq!(sess.role_mapping_hash.as_deref(), Some("hash-v7"));

            let Ok(pending) = db.list_pending_recycle_paths() else {
                panic!("pending recycle unreadable");
            };
            assert_eq!(pending.len(), 1);
            assert_eq!(pending[0].hold_reason, None);

            let Ok(version) = db.lock().and_then(|conn| {
                conn.query_row("PRAGMA user_version;", [], |row| row.get::<_, i64>(0))
                    .map_err(AppError::from)
            }) else {
                panic!("user_version unreadable");
            };
            assert_eq!(version, LATEST_SCHEMA_VERSION);
        }

        // Verify schema constraints on role_mapping_change and rejection of a newer schema.
        {
            let Ok(db) = Db::open_with_deployment(&db_path, dep_id) else {
                panic!("reopen v8 failed");
            };
            let Ok(conn) = db.lock() else {
                panic!("lock failed");
            };
            // Single-slot id = 1 and closed phase CHECK constraints.
            assert!(
                conn.execute(
                    "INSERT INTO role_mapping_change (id, operation_id, old_revision, new_revision, phase)
                     VALUES (2, 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'r1', 'r2', 'prepared')",
                    [],
                )
                .is_err()
            );
            assert!(
                conn.execute(
                    "INSERT INTO role_mapping_change (id, operation_id, old_revision, new_revision, phase)
                     VALUES (1, 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', 'r1', 'r2', 'invalid')",
                    [],
                )
                .is_err()
            );
            assert!(
                conn.execute_batch(&format!(
                    "PRAGMA user_version = {};",
                    LATEST_SCHEMA_VERSION + 1
                ))
                .is_ok()
            );
        }
        assert!(Db::open_with_deployment(&db_path, dep_id).is_err());
    }

    #[test]
    fn failed_v7_to_v8_migration_rolls_back_atomically_and_retries_cleanly() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        let db_path = dir.path().join("v7-fail.db");
        let dep_id = uuid::Uuid::new_v4();
        {
            let Ok(raw) = Connection::open(&db_path) else {
                panic!("raw open failed");
            };
            for sql in [
                INITIAL_SCHEMA_SQL,
                DROPZONE_INBOX_MIGRATION_SQL,
                DELETION_AUDIT_LOG_MIGRATION_SQL,
                DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL,
                NETWORK_ZONE_MIGRATION_SQL,
                ROLE_MAPPING_HASH_MIGRATION_SQL,
                EXPECTED_DELIVERY_MIGRATION_SQL,
            ] {
                assert!(raw.execute_batch(sql).is_ok());
            }
            // Pre-add hold_reason so the final ALTER inside 0008 fails mid-transaction.
            assert!(
                raw.execute(
                    "ALTER TABLE pending_recycle_paths ADD COLUMN hold_reason TEXT NULL;",
                    [],
                )
                .is_ok()
            );
        }

        // The real open path must fail and leave no half-applied 0008 schema behind.
        assert!(Db::open_with_deployment(&db_path, dep_id).is_err());
        {
            let Ok(fresh) = Connection::open(&db_path) else {
                panic!("fresh open failed");
            };
            let version: i64 = fresh
                .query_row("PRAGMA user_version;", [], |row| row.get(0))
                .unwrap_or(-1);
            assert_eq!(version, 7);
            let change_table_count: i64 = fresh
                .query_row(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'role_mapping_change'",
                    [],
                    |row| row.get(0),
                )
                .unwrap_or(-1);
            assert_eq!(change_table_count, 0);
            assert!(fresh.prepare("SELECT ad_sids_json FROM sessions").is_err());

            // Recreate a clean v7 pending_recycle_paths so the retry can succeed.
            assert!(
                fresh
                    .execute_batch(
                        "DROP TABLE pending_recycle_paths;
                         CREATE TABLE pending_recycle_paths (
                             id INTEGER PRIMARY KEY AUTOINCREMENT,
                             order_id INTEGER NOT NULL,
                             file_rel_path TEXT NOT NULL,
                             kind TEXT NOT NULL CHECK (kind IN ('publish_intent', 'cancel_recycle')),
                             source_identity TEXT,
                             attempts INTEGER NOT NULL DEFAULT 0,
                             last_error TEXT,
                             created_at INTEGER NOT NULL
                         );"
                    )
                    .is_ok()
            );
        }

        let Ok(db) = Db::open_with_deployment(&db_path, dep_id) else {
            panic!("retry migration from v7 should succeed");
        };
        drop(db);
        let Ok(fresh) = Connection::open(&db_path) else {
            panic!("fresh open after retry failed");
        };
        let v_final: i64 = fresh
            .query_row("PRAGMA user_version;", [], |row| row.get(0))
            .unwrap_or(-1);
        assert_eq!(v_final, LATEST_SCHEMA_VERSION);
    }

    /// A database file at an older schema with one order per case that migration 0009 must tell apart.
    fn create_db_before_deliveries(path: &Path, version: usize) {
        let migrations = [
            INITIAL_SCHEMA_SQL,
            DROPZONE_INBOX_MIGRATION_SQL,
            DELETION_AUDIT_LOG_MIGRATION_SQL,
            DUPLICATE_BATCH_RECEIPTS_MIGRATION_SQL,
            NETWORK_ZONE_MIGRATION_SQL,
            ROLE_MAPPING_HASH_MIGRATION_SQL,
            EXPECTED_DELIVERY_MIGRATION_SQL,
            SESSIONS_AD_SIDS_MIGRATION_SQL,
        ];
        let Ok(raw) = Connection::open(path) else {
            panic!("raw open failed");
        };
        for sql in &migrations[..version] {
            assert!(raw.execute_batch(sql).is_ok());
        }
        assert!(
            raw.execute_batch(
                "INSERT INTO orders (code, assignee_username, assignee_display_name, performer_username, file_version,
                                     published_at, file_published_at, seen_at, status, revision, created_at, updated_at) VALUES
                 ('DRAFT',          'c', 'C', 'in01', 0, NULL, NULL, NULL, 'pending',   1, 1, 1),
                 ('PENDING-SEEN',   'c', 'C', 'in01', 2, 100,  200,  250,  'pending',   3, 1, 1),
                 ('PENDING-NO-FPA', 'c', 'C', 'in01', 1, 100,  NULL, NULL, 'pending',   2, 1, 1),
                 ('DONE-SEEN',      'c', 'C', 'in01', 1, 100,  100,  150,  'done',      3, 1, 1),
                 ('DONE-UNSEEN',    'c', 'C', 'in01', 1, 100,  100,  NULL, 'done',      3, 1, 1),
                 ('CANCELLED-SEEN', 'c', 'C', 'in01', 1, 100,  100,  150,  'cancelled', 3, 1, 1);",
            )
            .is_ok()
        );
    }

    #[test]
    fn v7_and_v8_databases_migrate_to_v9_with_one_wave_per_published_order() {
        for start in [7, 8] {
            let Ok(dir) = tempfile::tempdir() else {
                panic!("tempdir failed");
            };
            let db_path = dir.path().join("old.db");
            create_db_before_deliveries(&db_path, start);

            // The second open is v9 -> v9: it must not open another wave.
            for _ in 0..2 {
                let Ok(db) = Db::open(&db_path) else {
                    panic!("open v{start} failed");
                };
                let rows = db.lock().and_then(|conn| {
                    conn.prepare(
                        "SELECT code, delivery_seq, last_dispatched_at, last_dispatch_reason, seen_at, revision
                         FROM orders ORDER BY id",
                    )?
                    .query_map([], |r| {
                        Ok((
                            r.get::<_, String>(0)?,
                            r.get::<_, i64>(1)?,
                            r.get::<_, Option<i64>>(2)?,
                            r.get::<_, Option<String>>(3)?,
                            r.get::<_, Option<i64>>(4)?,
                            r.get::<_, i64>(5)?,
                        ))
                    })?
                    .collect::<Result<Vec<_>, _>>()
                    .map_err(AppError::from)
                });
                let expected: Vec<_> = [
                    ("DRAFT", 0, None, None, 1),
                    ("PENDING-SEEN", 1, Some(200), Some(250), 3),
                    ("PENDING-NO-FPA", 1, Some(100), None, 2),
                    ("DONE-SEEN", 1, Some(100), Some(150), 3),
                    ("DONE-UNSEEN", 1, Some(100), None, 3),
                    ("CANCELLED-SEEN", 1, Some(100), Some(150), 3),
                ]
                .into_iter()
                .map(|(code, seq, sent, seen, rev)| (code.to_string(), seq, sent, None, seen, rev))
                .collect();
                assert_eq!(rows.ok(), Some(expected), "from v{start}");
                let counts = db.lock().and_then(|conn| {
                    conn.query_row(
                        "SELECT (SELECT COUNT(*) FROM order_deliveries), (SELECT user_version FROM pragma_user_version)",
                        [],
                        |r| Ok((r.get::<_, i64>(0)?, r.get::<_, i64>(1)?)),
                    )
                    .map_err(AppError::from)
                });
                assert_eq!(counts.ok(), Some((0, LATEST_SCHEMA_VERSION)));
            }

            let Ok(conn) = Connection::open(&db_path) else {
                panic!("reopen failed");
            };
            for (device, allowed) in [("PC-01", true), ("PC-Unknown", false), ("unknown", false)] {
                let inserted = conn.execute(
                    "INSERT INTO order_deliveries (delivery_id, order_id, delivery_seq, file_version, performer_username, device_id, sent_at)
                     VALUES (?1, 2, 1, 2, 'in01', ?1, 300)",
                    params![device],
                );
                assert_eq!(inserted.is_ok(), allowed, "{device}");
            }
        }
    }

    #[test]
    fn failed_v8_to_v9_migration_rolls_back_atomically_and_retries_cleanly() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        let db_path = dir.path().join("v8-fail.db");
        create_db_before_deliveries(&db_path, 8);
        let Ok(raw) = Connection::open(&db_path) else {
            panic!("raw open failed");
        };
        // A clashing column makes the third ALTER fail after the first two went through.
        assert!(
            raw.execute_batch("ALTER TABLE orders ADD COLUMN last_dispatch_reason TEXT;")
                .is_ok()
        );
        assert!(Db::open(&db_path).is_err());
        let version = raw.query_row("PRAGMA user_version;", [], |r| r.get::<_, i64>(0));
        assert_eq!(version.ok(), Some(8));
        assert!(raw.prepare("SELECT delivery_seq FROM orders").is_err());

        assert!(
            raw.execute_batch("ALTER TABLE orders DROP COLUMN last_dispatch_reason;")
                .is_ok()
        );
        assert!(Db::open(&db_path).is_ok());
        let version = raw.query_row("PRAGMA user_version;", [], |r| r.get::<_, i64>(0));
        assert_eq!(version.ok(), Some(LATEST_SCHEMA_VERSION));
    }

    #[test]
    fn synchronous_full_guard_restores_normal_on_ok_and_err() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        // publish_intent insert uses FULL transiently and restores NORMAL (1).
        assert!(
            db.enqueue_pending_recycle(
                1,
                "2026-12-25/PW-2026-000001_v1_a.tif",
                "publish_intent",
                Some("id1")
            )
            .is_ok()
        );
        let Ok(sync_after_ok) = db.lock().and_then(|conn| {
            conn.query_row("PRAGMA synchronous;", [], |row| row.get::<_, i64>(0))
                .map_err(AppError::from)
        }) else {
            panic!("pragma read failed");
        };
        assert_eq!(sync_after_ok, 1); // NORMAL = 1

        // Invalid insert under SynchronousFullGuard also restores NORMAL.
        {
            let Ok(mut conn) = db.lock() else {
                panic!("lock failed");
            };
            let res: Result<(), AppError> = (|| {
                let mut g = SynchronousFullGuard::enter(&mut conn)?;
                let during: i64 = g
                    .conn()
                    .query_row("PRAGMA synchronous;", [], |row| row.get(0))?;
                assert_eq!(during, 2); // FULL = 2
                Err(AppError::internal("simulated error"))
            })();
            assert!(res.is_err());
            let after: i64 = conn
                .query_row("PRAGMA synchronous;", [], |row| row.get(0))
                .unwrap_or(-1);
            assert_eq!(after, 1);
        }
    }
}
