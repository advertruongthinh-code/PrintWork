//! Order CRUD, lifecycle transitions, file versions, and probe/cleanup queries.

use std::collections::{HashMap, HashSet};

use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use rusqlite::{
    Connection, OptionalExtension, Transaction, params, params_from_iter, types::Value,
};
use serde::{Deserialize, Serialize};

use crate::domain::{
    ActorScope, AreaMm2, AreaUnit, DimUnit, EventType, Mm, MutationOrigin, NetworkZone,
    OrderStatus, PathSourceType, Quantity, ReasonCode, ReasonOperation, RelativeSanXuatPath,
    RoleCode, check_roll_width, deserialize_double_option, is_valid_yyyy_mm_dd, now_ms,
    validate_expected_delivery, validate_reason, vn_year_from_ms, vn_year_month_from_ms,
};
use crate::error::{AppError, ErrorCode};

use super::audit::{
    insert_deletion_audit_log, insert_event, insert_event_with_op, load_order_events,
};
use super::deliveries::{
    DeliveryRecord, attach_current_deliveries, mark_session_device_seen_tx, start_delivery_wave_tx,
    supersede_deliveries_tx,
};
use super::reports::{flag_post_finalize_changes, flag_post_finalize_changes_for_order};
use super::sessions::{require_active_session_tx, touch_session_network_zone_tx};
use super::{Db, check_revision, clean_opt_text, escape_like};

const THIRTY_DAYS_MS: i64 = 30 * 24 * 3600 * 1000;
const MAX_CLIENT_OP_ID_LEN: usize = 64;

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

#[derive(Debug, Clone, Default, Deserialize)]
pub struct DraftInput {
    pub customer_name: Option<String>,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_date: Option<String>,
    #[serde(default)]
    pub expected_delivery_at: Option<i64>,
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
    #[serde(default, deserialize_with = "deserialize_double_option")]
    pub expected_delivery_at: Option<Option<i64>>,
    pub printer_id: Option<i64>,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    pub material_id: Option<Option<i64>>,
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
    pub material_id: Option<i64>,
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
    pub alert_after_event_id: Option<i64>,
    pub alert_through_event_id: Option<i64>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct OrderRecord {
    pub id: i64,
    pub code: String,
    pub customer_name: Option<String>,
    pub assignee_username: String,
    pub assignee_display_name: String,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_date: Option<String>,
    pub expected_delivery_at: Option<i64>,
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
    #[serde(default)]
    pub delivery_seq: i64,
    #[serde(default)]
    pub last_dispatched_at: Option<i64>,
    #[serde(skip)]
    pub last_dispatch_reason: Option<String>,
    /// Rows of the current delivery wave; filled only by the list and detail reads.
    #[serde(skip)]
    pub deliveries: Vec<DeliveryRecord>,
    pub done_at: Option<i64>,
    pub deleted_at: Option<i64>,
    pub notes: Option<String>,
    pub post_process_ids: Vec<i64>,
    #[serde(default)]
    pub thumb_key: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_network_zone: Option<NetworkZone>,
    pub revision: i64,
    pub created_at: i64,
    pub updated_at: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct OrderFileVersionRecord {
    pub id: i64,
    pub order_id: i64,
    pub version_no: i32,
    pub path_source_type: PathSourceType,
    pub file_name: String,
    pub file_rel_path: String,
    pub published_at: i64,
    pub published_by_display_name: String,
    #[serde(default)]
    pub thumb_key: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
    #[serde(skip)]
    pub source_identity: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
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
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
    pub created_at: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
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
    pub published_data_changed: bool,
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
    #[serde(skip)]
    pub device_marked: bool,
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

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BatchConflictInfo {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub current_revision: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub current_file_version: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub current_status: Option<OrderStatus>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BatchOrderSucceeded {
    pub id: i64,
    pub code: String,
    pub revision: i64,
    pub status: OrderStatus,
    pub file_version: i32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_network_zone: Option<NetworkZone>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub source_id: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub client_op_id: Option<String>,
    #[serde(skip)]
    pub performer_username: Option<String>,
    #[serde(skip)]
    pub old_performer_username: Option<String>,
    #[serde(skip)]
    pub was_published: bool,
    #[serde(skip)]
    pub event_id: Option<i64>,
    #[serde(skip)]
    pub recycle_candidates: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BatchOrderFailed {
    pub id: i64,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub code: Option<String>,
    pub status_code: u16,
    pub error_code: ErrorCode,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub client_op_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub conflict: Option<BatchConflictInfo>,
    #[serde(skip)]
    pub event_id: Option<i64>,
    #[serde(skip)]
    pub emit_offline_conflict_alert: bool,
    #[serde(skip)]
    pub performer_username: Option<String>,
    #[serde(skip)]
    pub current_file_version: Option<i32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BatchOrderResponse {
    pub succeeded: Vec<BatchOrderSucceeded>,
    pub failed: Vec<BatchOrderFailed>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub unprocessed_ids: Option<Vec<i64>>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct BatchRevisionItem {
    pub id: i64,
    pub expected_revision: i64,
}

#[derive(Debug, Clone, Deserialize)]
pub struct BatchCompleteItem {
    pub id: i64,
    pub expected_revision: i64,
    pub expected_file_version: Option<i32>,
    pub expected_file_generation: Option<String>,
    pub client_op_id: Option<String>,
    pub client_completed_at_ms: Option<i64>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct BatchDuplicateItem {
    pub id: i64,
    pub expected_revision: i64,
    pub client_op_id: String,
}

#[derive(Debug, Clone, Default, Deserialize)]
pub struct BatchPatchFieldsInput {
    #[serde(default)]
    pub draft_only: bool,
    pub customer_name: Option<String>,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_date: Option<String>,
    #[serde(default, deserialize_with = "deserialize_double_option")]
    pub expected_delivery_at: Option<Option<i64>>,
    pub printer_id: Option<i64>,
    pub material_id: Option<i64>,
    pub post_process_ids: Option<Vec<i64>>,
    pub post_process_mode: Option<String>,
    pub notes: Option<String>,
    pub notes_mode: Option<String>,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
pub struct OrderAlertEventRecord {
    pub event_id: i64,
    pub order_id: i64,
    pub alert_kind: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub file_version: Option<i32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
}

#[derive(Debug, Clone)]
pub struct AlertCatchupPage {
    pub events: Vec<OrderAlertEventRecord>,
    pub alert_cursor: Option<i64>,
    pub has_more: bool,
}

impl Db {
    pub fn create_batch_drafts(
        &self,
        actor_username: &str,
        actor_display_name: &str,
        dropzone_rel_paths: &[String],
        common: &DraftInput,
        origin: MutationOrigin,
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
        let now = now_ms();
        require_active_session_tx(&tx, origin.session_id, now)?;
        validate_draft_specs(&tx, common, true)?;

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
                origin.zone,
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
                Some(origin.zone),
                now,
            )?;
            created_ids.push(order_id);
        }
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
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
        origin: MutationOrigin,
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
        let now = now_ms();
        require_active_session_tx(&tx, origin.session_id, now)?;
        validate_draft_specs(&tx, input, true)?;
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
            origin.zone,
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
            Some(origin.zone),
            now,
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, &ActorScope::Manager(actor_username.to_string()))
    }

    pub fn duplicate_order(
        &self,
        source_order_id: i64,
        actor_username: &str,
        actor_display_name: &str,
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let src = load_order_row(&tx, source_order_id)?;
        validate_catalog_pair(&tx, src.printer_id, src.material_id)?;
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
                file_version, status, notes, last_network_zone, revision, created_at, updated_at
             ) VALUES (
                ?1, ?2, ?3, ?4, ?5, ?6, ?7,
                ?8, ?9, ?10, ?11, ?12, ?13,
                ?14, ?15, NULL, NULL, NULL,
                0, 'pending', ?16, ?17, 1, ?18, ?18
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
                origin.zone.as_str(),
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
            Some(origin.zone),
            now,
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(new_id, &ActorScope::Manager(actor_username.to_string()))
    }

    pub fn list_orders(
        &self,
        scope: &ActorScope,
        query: &OrderListQuery,
    ) -> Result<OrderListPage, AppError> {
        self.list_orders_with_range(scope, query, None)
    }

    pub fn list_order_statistics(
        &self,
        scope: &ActorScope,
        from: &str,
        through: &str,
        limit: Option<i64>,
        cursor: Option<String>,
    ) -> Result<OrderListPage, AppError> {
        let start = statistics_day(from)?;
        let end = statistics_day(through)?;
        let end_exclusive = end
            .succ_opt()
            .filter(|_| start <= end)
            .ok_or_else(|| AppError::validation("invalid statistics date range"))?;
        self.list_orders_with_range(
            scope,
            &OrderListQuery {
                limit,
                cursor,
                ..OrderListQuery::default()
            },
            Some((start, end_exclusive, from, through)),
        )
    }

    fn list_orders_with_range(
        &self,
        scope: &ActorScope,
        query: &OrderListQuery,
        stats: Option<(chrono::NaiveDate, chrono::NaiveDate, &str, &str)>,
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
            clauses.push("((o.status = 'done' AND o.done_at IS NOT NULL AND o.done_at >= ? AND o.done_at < ?) OR ((o.status <> 'done' OR o.done_at IS NULL) AND o.created_at >= ? AND o.created_at < ?))");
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

        if let Some((start, end, from, through)) = stats {
            clauses.push("((o.status = 'done' AND o.done_at >= ? AND o.done_at < ?) OR (o.status <> 'done' AND o.received_date >= ? AND o.received_date <= ?))");
            let vn_midnight_ms = |day: chrono::NaiveDate| {
                day.and_time(chrono::NaiveTime::MIN)
                    .and_utc()
                    .timestamp_millis()
                    - crate::domain::VN_OFFSET_SECS * 1000
            };
            args.extend([
                Value::Integer(vn_midnight_ms(start)),
                Value::Integer(vn_midnight_ms(end)),
                Value::Text(from.to_owned()),
                Value::Text(through.to_owned()),
            ]);
        }
        let has_override_window = stats.is_some()
            || query.month.as_deref().is_some_and(|s| !s.is_empty())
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
                o.deleted_at, o.notes, o.revision, o.created_at, o.updated_at, o.last_network_zone,
                o.expected_delivery_at, o.delivery_seq, o.last_dispatched_at, o.last_dispatch_reason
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
        let order_ids: Vec<i64> = items.iter().map(|o| o.id).collect();
        let mut pp_map = load_post_process_ids_for_orders(&conn, &order_ids)?;
        for item in &mut items {
            item.post_process_ids = pp_map.remove(&item.id).unwrap_or_default();
        }
        attach_current_deliveries(&conn, &mut items)?;
        Ok(OrderListPage { items, next_cursor })
    }

    pub fn get_order_detail(
        &self,
        order_id: i64,
        scope: &ActorScope,
    ) -> Result<OrderDetailRecord, AppError> {
        let conn = self.lock()?;
        let mut order = load_order_row(&conn, order_id)?;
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
        order.post_process_ids = post_process_ids.clone();
        attach_current_deliveries(&conn, std::slice::from_mut(&mut order))?;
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
        let mut order = load_order_row(&conn, order_id)?;
        if let ActorScope::Operator(username) = scope
            && (order.published_at.is_none()
                || order.performer_username.as_deref() != Some(username.as_str()))
        {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "operator cannot access unassigned or draft order",
            ));
        }
        order.post_process_ids = load_order_post_process_ids(&conn, order_id)?;
        Ok(order)
    }

    pub fn patch_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        patch: &OrderPatchInput,
        origin: MutationOrigin,
    ) -> Result<PatchOrderResult, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can edit orders",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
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
            ReasonOperation::EditPublished,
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
        let next_expected_delivery = match patch.expected_delivery_at {
            Some(v) => v,
            None => cur.expected_delivery_at,
        };
        if let Some(d) = next_received_date.as_deref() {
            validate_expected_delivery(d, next_expected_delivery)?;
        } else if let Some(ts) = next_expected_delivery {
            let _ = crate::domain::vn_date_from_epoch_secs(ts)?;
        }
        let next_printer_id = patch.printer_id.or(cur.printer_id);
        let next_material_id = patch.material_id.unwrap_or(cur.material_id);
        // Emptying the material of a draft asks nothing of the printer it keeps, except that a new size
        // fits; publishing checks everything.
        let emptied =
            !is_published && patch.material_id == Some(None) && next_printer_id == cur.printer_id;
        let next_width = patch.width_mm.or(cur.width_mm);
        let next_height = patch.height_mm.or(cur.height_mm);
        let same_size = next_width == cur.width_mm && next_height == cur.height_mm;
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
            expected_delivery_at: next_expected_delivery,
            printer_id: next_printer_id.filter(|_| !(emptied && same_size)),
            material_id: next_material_id,
            width_mm: next_width,
            height_mm: next_height,
            quantity: next_quantity,
            dim_unit: Some(next_dim_unit),
            area_unit: Some(next_area_unit),
            notes: next_notes.clone(),
            post_process_ids: None,
        };
        // An unchanged pair stays valid when the catalog has moved on; publishing checks it again.
        let check_current_pair =
            !emptied && (next_printer_id != cur.printer_id || next_material_id != cur.material_id);
        let next_area_mm2 = validate_draft_specs(&tx, &spec_check, check_current_pair)?;

        if is_published && !has_required_order_fields(&spec_check) {
            return Err(AppError::validation(
                "published order cannot clear required fields",
            ));
        }

        let cur_pp = load_order_post_process_ids(&tx, order_id)?;
        let next_pp = match &patch.post_process_ids {
            Some(ids) => {
                validate_post_process_ids(&tx, ids, &cur_pp)?;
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
                received_date = ?4, expected_delivery_at = ?5, printer_id = ?6, material_id = ?7,
                width_mm = ?8, height_mm = ?9, quantity = ?10, area_mm2 = ?11,
                dim_unit = ?12, area_unit = ?13, path_source_type = ?14,
                dropzone_rel_path = ?15, file_rel_path = ?16, seen_at = ?17,
                notes = ?18, last_network_zone = ?19, revision = revision + 1, updated_at = ?20
             WHERE id = ?21",
            params![
                next_customer,
                next_performer_user,
                next_performer_disp,
                next_received_date,
                next_expected_delivery,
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
                origin.zone.as_str(),
                now,
                order_id
            ],
        )?;
        if print_spec_changed {
            let reason = if next_performer_user != cur.performer_username {
                "reassigned"
            } else {
                "spec_changed"
            };
            start_delivery_wave_tx(&tx, order_id, Some(reason), now)?;
        }
        if patch.post_process_ids.is_some() {
            replace_order_post_processes(&tx, order_id, &next_pp)?;
        }

        let before_json = serde_json::json!({
            "customer_name": cur.customer_name,
            "received_date": cur.received_date,
            "expected_delivery_at": cur.expected_delivery_at,
            "printer_id": cur.printer_id,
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
            "customer_name": next_customer,
            "received_date": next_received_date,
            "expected_delivery_at": next_expected_delivery,
            "printer_id": next_printer_id,
            "performer_username": next_performer_user,
            "material_id": next_material_id,
            "width_mm": next_width,
            "height_mm": next_height,
            "quantity": next_quantity,
            "post_process_ids": next_pp,
            "notes": next_notes,
        })
        .to_string();
        let published_data_changed = print_spec_changed
            || next_customer != cur.customer_name
            || next_received_date != cur.received_date
            || next_expected_delivery != cur.expected_delivery_at
            || next_notes != cur.notes;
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
            Some(origin.zone),
            now,
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        drop(conn);

        let detail = self.get_order_detail(order_id, actor)?;
        Ok(PatchOrderResult {
            old_performer_username: cur.performer_username,
            print_spec_changed,
            published_data_changed,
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

    #[allow(clippy::too_many_arguments)]
    pub fn commit_publish(
        &self,
        order_id: i64,
        expected_revision: i64,
        actor_username: &str,
        actor_display_name: &str,
        final_rel_path: &str,
        consumed_dropzone_rel_path: Option<&str>,
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        self.commit_publish_with_identity(
            order_id,
            expected_revision,
            actor_username,
            actor_display_name,
            final_rel_path,
            consumed_dropzone_rel_path,
            None,
            origin,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn commit_publish_with_identity(
        &self,
        order_id: i64,
        expected_revision: i64,
        actor_username: &str,
        actor_display_name: &str,
        final_rel_path: &str,
        consumed_dropzone_rel_path: Option<&str>,
        source_identity: Option<&str>,
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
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
                last_network_zone = ?3,
                revision = revision + 1,
                updated_at = ?2
             WHERE id = ?4",
            params![final_rel_path, now, origin.zone.as_str(), order_id],
        )?;
        start_delivery_wave_tx(&tx, order_id, None, now)?;
        if let Some(dz_rel) = consumed_dropzone_rel_path {
            tx.execute(
                "DELETE FROM dropzone_items WHERE rel_path = ?1",
                params![dz_rel],
            )?;
        }
        tx.execute(
            "INSERT INTO order_file_versions (
                order_id, version_no, path_source_type, file_name, file_rel_path, published_at, published_by_display_name, source_identity, network_zone
             ) VALUES (?1, 1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)",
            params![
                order_id,
                source_type.as_str(),
                file_name,
                final_rel_path,
                now,
                actor_display_name,
                source_identity,
                origin.zone.as_str()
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
            Some(origin.zone),
            now,
        )?;
        tx.execute(
            "DELETE FROM pending_recycle_paths
             WHERE order_id = ?1 AND file_rel_path = ?2 AND kind = 'publish_intent'",
            params![order_id, final_rel_path],
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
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
        let (rc, rt) = validate_reason(
            role,
            ReasonOperation::ReplaceFile,
            true,
            reason_code,
            reason_text,
        )?;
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
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        self.commit_replace_file_with_identity(
            order_id,
            expected_revision,
            actor_username,
            actor_display_name,
            reason_code,
            reason_text,
            new_rel_path,
            consumed_dropzone_rel_path,
            None,
            origin,
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub fn commit_replace_file_with_identity(
        &self,
        order_id: i64,
        expected_revision: i64,
        actor_username: &str,
        actor_display_name: &str,
        reason_code: Option<ReasonCode>,
        reason_text: Option<&str>,
        new_rel_path: &str,
        consumed_dropzone_rel_path: &str,
        source_identity: Option<&str>,
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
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
                last_network_zone = ?4,
                revision = revision + 1,
                updated_at = ?3
             WHERE id = ?5",
            params![new_rel_path, next_ver, now, origin.zone.as_str(), order_id],
        )?;
        start_delivery_wave_tx(&tx, order_id, Some("file_replaced"), now)?;
        tx.execute(
            "DELETE FROM dropzone_items WHERE rel_path = ?1",
            params![consumed_dropzone_rel_path],
        )?;
        tx.execute(
            "INSERT INTO order_file_versions (
                order_id, version_no, path_source_type, file_name, file_rel_path, published_at, published_by_display_name, source_identity, network_zone
             ) VALUES (?1, ?2, 'dropzone', ?3, ?4, ?5, ?6, ?7, ?8)",
            params![
                order_id,
                next_ver,
                file_name,
                new_rel_path,
                now,
                actor_display_name,
                source_identity,
                origin.zone.as_str()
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
            Some(origin.zone),
            now,
        )?;
        tx.execute(
            "DELETE FROM pending_recycle_paths
             WHERE order_id = ?1 AND file_rel_path = ?2 AND kind = 'publish_intent'",
            params![order_id, new_rel_path],
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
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
        origin: MutationOrigin,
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
            ReasonOperation::ChangePrinter,
            true,
            input.reason_code,
            input.reason_text.clone(),
        )?;

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, input.expected_revision)?;
        if cur.status != OrderStatus::Pending || cur.file_version < 1 {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "change-printer requires a published pending order",
            ));
        }

        let next_material_id = input.material_id.or(cur.material_id);
        if Some(input.printer_id) == cur.printer_id && next_material_id != cur.material_id {
            return Err(AppError::validation(
                "change-printer needs another printer; change only the material via PATCH",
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
            expected_delivery_at: cur.expected_delivery_at,
            printer_id: Some(input.printer_id),
            material_id: next_material_id,
            width_mm: cur.width_mm,
            height_mm: cur.height_mm,
            quantity: cur.quantity,
            dim_unit: Some(cur.dim_unit),
            area_unit: Some(cur.area_unit),
            notes: cur.notes.clone(),
            post_process_ids: None,
        };
        validate_draft_specs(&tx, &spec, true)?;

        let now = now_ms();
        let mut before = serde_json::json!({ "printer_id": cur.printer_id });
        let mut after = serde_json::json!({ "printer_id": input.printer_id });
        if next_material_id != cur.material_id {
            before["material_id"] = cur.material_id.into();
            after["material_id"] = next_material_id.into();
        }
        tx.execute(
            "UPDATE orders SET
                printer_id = ?1,
                material_id = ?2,
                seen_at = NULL,
                last_network_zone = ?3,
                revision = revision + 1,
                updated_at = ?4
             WHERE id = ?5",
            params![
                input.printer_id,
                next_material_id,
                origin.zone.as_str(),
                now,
                order_id
            ],
        )?;
        start_delivery_wave_tx(&tx, order_id, Some("printer_changed"), now)?;
        insert_event(
            &tx,
            order_id,
            EventType::PrinterChanged,
            actor.username(),
            actor_display_name,
            rc,
            rt.as_deref(),
            Some(&before.to_string()),
            Some(&after.to_string()),
            Some(origin.zone),
            now,
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, actor)
    }

    pub fn mark_seen(
        &self,
        order_id: i64,
        actor: &ActorScope,
        expected_file_version: i32,
        origin: MutationOrigin,
    ) -> Result<SeenResult, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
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
                device_marked: false,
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
                "UPDATE orders SET seen_at = ?1, last_network_zone = ?2 WHERE id = ?3",
                params![next_seen, origin.zone.as_str(), order_id],
            )?;
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        let device_marked = mark_session_device_seen_tx(&tx, &cur, origin, now)?;
        tx.commit()?;
        Ok(SeenResult {
            order_id,
            file_version: cur.file_version,
            seen_at: Some(next_seen),
            revision: cur.revision,
            ignored_stale: false,
            newly_marked,
            device_marked,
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
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        match self.complete_order_with_offline(
            order_id,
            actor,
            actor_display_name,
            expected_revision,
            reason_code,
            reason_text,
            None,
            origin,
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
        origin: MutationOrigin,
    ) -> Result<CompleteOrderOutcome, AppError> {
        let validated_op = match offline {
            Some(meta) => Some((validate_client_op_id(&meta.client_op_id)?, meta)),
            None => None,
        };

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;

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
            let required = actor.is_office();
            let (rc, rt) = validate_reason(
                actor.role_code(),
                ReasonOperation::Complete,
                required,
                reason_code,
                reason_text,
            )?;
            let now = now_ms();
            tx.execute(
                "UPDATE orders SET status = 'done', done_at = ?1, last_network_zone = ?2, revision = revision + 1, updated_at = ?1
                 WHERE id = ?3",
                params![now, origin.zone.as_str(), order_id],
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
                Some(origin.zone),
                now,
                None,
            )?;
            let ym = vn_year_month_from_ms(now);
            flag_post_finalize_changes(&tx, &ym, order_id)?;
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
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
                None,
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
            let required = actor.is_office();
            let (rc, rt) = validate_reason(
                actor.role_code(),
                ReasonOperation::Complete,
                required,
                reason_code,
                reason_text,
            )?;
            tx.execute(
                "UPDATE orders SET status = 'done', done_at = ?1, last_network_zone = ?2, revision = revision + 1, updated_at = ?1
                 WHERE id = ?3",
                params![now, origin.zone.as_str(), order_id],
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
                Some(origin.zone),
                now,
                Some(&op_id),
            )?;
            let ym = vn_year_month_from_ms(now);
            flag_post_finalize_changes(&tx, &ym, order_id)?;
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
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
            Some(origin.zone),
            now,
            Some(&op_id),
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        Ok(CompleteOrderOutcome::OfflineConflict {
            order_id,
            current_performer: cur.performer_username,
            submitting_operator: actor.username().to_string(),
            current_file_version: cur.file_version,
            message: "offline completion conflicted with newer office update".to_string(),
        })
    }

    #[allow(clippy::too_many_arguments)]
    pub fn edit_done_at(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        done_at: i64,
        reason_text: Option<String>,
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "office role required",
            ));
        }
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status != OrderStatus::Done {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "only done orders can edit completion time",
            ));
        }
        let now = now_ms();
        let received_date = cur.received_date.as_deref().ok_or_else(|| {
            AppError::validation("received_date is required to edit completion time")
        })?;
        if done_at > now
            || chrono::DateTime::from_timestamp_millis(done_at).is_none()
            || crate::domain::vn_date_from_ms(done_at).as_str() < received_date
        {
            return Err(AppError::validation(
                "done_at must be between received_date in UTC+7 and server time",
            ));
        }
        let old_month = cur.done_at.map(vn_year_month_from_ms);
        let new_month = vn_year_month_from_ms(done_at);
        let locked: bool = tx.query_row(
            "SELECT EXISTS(SELECT 1 FROM monthly_reports WHERE year_month = ?1 OR year_month = ?2)",
            params![old_month, new_month],
            |row| row.get(0),
        )?;
        if locked && !actor.is_manager() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "manager required to edit a finalized month",
            ));
        }
        let (reason_code, reason_text) = validate_reason(
            actor.role_code(),
            ReasonOperation::EditPublished,
            true,
            Some(if actor.is_manager() {
                ReasonCode::ManagerOverride
            } else {
                ReasonCode::Custom
            }),
            reason_text,
        )?;
        tx.execute(
            "UPDATE orders SET done_at = ?1, revision = revision + 1, updated_at = ?2,
                last_network_zone = ?3 WHERE id = ?4",
            params![done_at, now, origin.zone.as_str(), order_id],
        )?;
        insert_event(
            &tx,
            order_id,
            EventType::Edited,
            actor.username(),
            actor_display_name,
            reason_code,
            reason_text.as_deref(),
            Some(&serde_json::json!({"done_at": cur.done_at}).to_string()),
            Some(&serde_json::json!({"done_at": done_at}).to_string()),
            Some(origin.zone),
            now,
        )?;
        if let Some(month) = old_month {
            flag_post_finalize_changes(&tx, &month, order_id)?;
        }
        flag_post_finalize_changes(&tx, &new_month, order_id)?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, actor)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn reopen_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
    ) -> Result<OrderDetailRecord, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can reopen orders",
            ));
        }
        let (rc, rt) = validate_reason(
            actor.role_code(),
            ReasonOperation::Reopen,
            true,
            reason_code,
            reason_text,
        )?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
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
            "UPDATE orders SET status = 'pending', seen_at = NULL, last_network_zone = ?1, revision = revision + 1, updated_at = ?2
             WHERE id = ?3",
            params![origin.zone.as_str(), now, order_id],
        )?;
        start_delivery_wave_tx(&tx, order_id, Some("reopened"), now)?;
        insert_event(
            &tx,
            order_id,
            EventType::Reopened,
            actor.username(),
            actor_display_name,
            rc,
            rt.as_deref(),
            Some(&serde_json::json!({"status": "done", "done_at": cur.done_at}).to_string()),
            Some(&serde_json::json!({"status": "pending", "done_at": cur.done_at}).to_string()),
            Some(origin.zone),
            now,
        )?;
        if let Some(done_ms) = cur.done_at {
            flag_post_finalize_changes(&tx, &vn_year_month_from_ms(done_ms), order_id)?;
        } else {
            flag_post_finalize_changes_for_order(&tx, order_id)?;
        }
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        drop(conn);
        self.get_order_detail(order_id, actor)
    }

    #[allow(clippy::too_many_arguments)]
    pub fn cancel_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
    ) -> Result<CancelOrderResult, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can cancel orders",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;
        if cur.status == OrderStatus::Cancelled {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "order is already cancelled",
            ));
        }
        let is_published = cur.published_at.is_some();
        let (rc, rt) = validate_reason(
            actor.role_code(),
            ReasonOperation::Cancel,
            is_published,
            reason_code,
            reason_text,
        )?;
        let now = now_ms();
        tx.execute(
            "UPDATE orders SET status = 'cancelled', last_network_zone = ?1, revision = revision + 1, updated_at = ?2
             WHERE id = ?3",
            params![origin.zone.as_str(), now, order_id],
        )?;
        supersede_deliveries_tx(&tx, order_id, "cancelled", now)?;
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
            Some(origin.zone),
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
                    tx.execute(
                        "INSERT INTO pending_recycle_paths (order_id, file_rel_path, kind, source_identity, created_at)
                         VALUES (?1, ?2, 'cancel_recycle', ?3, ?4)",
                        params![order_id, v.file_rel_path, v.source_identity, now],
                    )?;
                    recycle_candidates.push(v.file_rel_path);
                }
            }
        }
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        drop(conn);

        let detail = self.get_order_detail(order_id, actor)?;
        Ok(CancelOrderResult {
            was_published: is_published,
            recycle_candidates,
            detail,
        })
    }

    #[allow(clippy::too_many_arguments)]
    pub fn soft_delete_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
    ) -> Result<i64, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can soft-delete orders",
            ));
        }
        let (rc, rt) = validate_reason(
            actor.role_code(),
            ReasonOperation::SoftDelete,
            true,
            reason_code,
            reason_text,
        )?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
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
            "UPDATE orders SET deleted_at = ?1, last_network_zone = ?2, revision = revision + 1, updated_at = ?1 WHERE id = ?3",
            params![now, origin.zone.as_str(), order_id],
        )?;
        supersede_deliveries_tx(&tx, order_id, "soft_deleted", now)?;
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
            Some(origin.zone),
            now,
        )?;
        flag_post_finalize_changes_for_order(&tx, order_id)?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        Ok(now)
    }

    pub fn delete_draft_order(
        &self,
        order_id: i64,
        actor: &ActorScope,
        actor_display_name: &str,
        expected_revision: i64,
        origin: MutationOrigin,
    ) -> Result<(), AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can hard-delete draft orders",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let mut cur = load_order_row(&tx, order_id)?;
        check_revision(cur.revision, expected_revision)?;

        let file_version_count: i64 = tx.query_row(
            "SELECT COUNT(*) FROM order_file_versions WHERE order_id = ?1",
            params![order_id],
            |row| row.get(0),
        )?;
        let report_item_count: i64 = tx.query_row(
            "SELECT COUNT(*) FROM monthly_report_items WHERE order_id = ?1",
            params![order_id],
            |row| row.get(0),
        )?;
        if cur.published_at.is_some()
            || cur.status != OrderStatus::Pending
            || cur.file_version != 0
            || file_version_count > 0
            || report_item_count > 0
        {
            return Err(AppError::new(
                ErrorCode::OrderImmutableInStatus,
                "only unpublished pending v0 drafts without version or report dependencies can be hard-deleted",
            ));
        }

        let post_process_ids = load_order_post_process_ids(&tx, order_id)?;
        cur.post_process_ids = post_process_ids.clone();
        let file_versions = load_order_file_versions(&tx, order_id)?;
        let events = load_order_events(&tx, order_id)?;
        let snapshot = OrderDetailRecord {
            order: cur.clone(),
            post_process_ids,
            file_versions,
            events,
        };
        let snapshot_json = serde_json::to_string(&snapshot)
            .map_err(|e| AppError::internal(format!("failed to serialize draft snapshot: {e}")))?;

        insert_deletion_audit_log(
            &tx,
            order_id,
            &cur.code,
            actor.username(),
            actor_display_name,
            None,
            &snapshot_json,
            Some(origin.zone),
            now_ms(),
        )?;

        tx.execute(
            "DELETE FROM order_post_processes WHERE order_id = ?1",
            params![order_id],
        )?;
        tx.execute(
            "DELETE FROM order_events WHERE order_id = ?1",
            params![order_id],
        )?;
        tx.execute("DELETE FROM orders WHERE id = ?1", params![order_id])?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        Ok(())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn batch_complete_orders(
        &self,
        actor: &ActorScope,
        actor_display_name: &str,
        items: &[BatchCompleteItem],
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
        inspect_manual_gen: impl Fn(&str) -> Result<Option<String>, AppError>,
    ) -> Result<BatchOrderResponse, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let mut succeeded = Vec::new();
        let mut failed = Vec::new();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_complete_{idx}");
            let Some(expected_file_version) = item.expected_file_version else {
                failed.push(build_batch_failed(
                    item.id,
                    None,
                    AppError::validation("expected_file_version is required"),
                    item.client_op_id.clone(),
                    conflict_info_for_actor(&tx, item.id, actor),
                ));
                continue;
            };
            let trimmed_expected_gen = item
                .expected_file_generation
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty());
            let validated_op = match item.client_op_id.as_deref() {
                Some(raw) => match validate_client_op_id(raw) {
                    Ok(op) => Some(op),
                    Err(err) => {
                        failed.push(build_batch_failed(
                            item.id,
                            None,
                            err,
                            item.client_op_id.clone(),
                            None,
                        ));
                        continue;
                    }
                },
                None => None,
            };

            if let Some(ref op_id) = validated_op {
                let existing: Option<(i64, String, i64, String, Option<String>)> = tx
                    .query_row(
                        "SELECT id, event_type, order_id, actor_username, after_json
                         FROM order_events WHERE client_op_id = ?1 LIMIT 1",
                        params![op_id],
                        |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
                    )
                    .optional()?;
                if let Some((_ev_id, ev_type, ev_order_id, ev_actor, after_json)) = existing {
                    let parsed_after: Option<serde_json::Value> = after_json
                        .as_deref()
                        .and_then(|s| serde_json::from_str(s).ok());
                    let stored_rev = parsed_after
                        .as_ref()
                        .and_then(|v| v.get("expected_revision").and_then(|x| x.as_i64()));
                    let stored_fv = parsed_after
                        .as_ref()
                        .and_then(|v| v.get("expected_file_version").and_then(|x| x.as_i64()));
                    let stored_gen = parsed_after
                        .as_ref()
                        .and_then(|v| v.get("expected_file_generation").and_then(|x| x.as_str()));

                    let is_v1_missing_pairs = stored_rev.is_none() || stored_fv.is_none();
                    let cur_opt = load_order_row_including_deleted(&tx, item.id).ok();
                    let is_manual = cur_opt.as_ref().and_then(|c| c.path_source_type)
                        == Some(PathSourceType::Manual);

                    let mismatch = ev_actor != actor.username()
                        || ev_order_id != item.id
                        || (!is_v1_missing_pairs
                            && (stored_rev != Some(item.expected_revision)
                                || stored_fv != Some(i64::from(expected_file_version))
                                || (is_manual && stored_gen != trimmed_expected_gen)));

                    if mismatch {
                        failed.push(build_batch_failed(
                            item.id,
                            cur_opt.as_ref().map(|c| c.code.clone()),
                            AppError::new(
                                ErrorCode::BatchPayloadMismatch,
                                "client_op_id reused with mismatched payload",
                            ),
                            Some(op_id.clone()),
                            conflict_info_for_actor(&tx, item.id, actor),
                        ));
                        continue;
                    }

                    if ev_type == EventType::Completed.as_str() {
                        match load_order_row(&tx, item.id) {
                            Ok(cur)
                                if actor.is_office()
                                    || (cur.published_at.is_some()
                                        && cur.performer_username.as_deref()
                                            == Some(actor.username())) =>
                            {
                                succeeded.push(BatchOrderSucceeded {
                                    id: cur.id,
                                    code: cur.code,
                                    revision: cur.revision,
                                    status: cur.status,
                                    file_version: cur.file_version,
                                    last_network_zone: cur.last_network_zone,
                                    source_id: None,
                                    client_op_id: Some(op_id.clone()),
                                    performer_username: cur.performer_username,
                                    old_performer_username: None,
                                    was_published: true,
                                    event_id: None,
                                    recycle_candidates: Vec::new(),
                                });
                            }
                            _ => {
                                failed.push(build_batch_failed(
                                    item.id,
                                    None,
                                    AppError::new(
                                        ErrorCode::OfflineCompleteConflict,
                                        "offline completion conflicted or access changed",
                                    ),
                                    Some(op_id.clone()),
                                    conflict_info_for_actor(&tx, item.id, actor),
                                ));
                            }
                        }
                        continue;
                    }

                    failed.push(build_batch_failed(
                        item.id,
                        cur_opt.as_ref().map(|c| c.code.clone()),
                        AppError::new(
                            ErrorCode::OfflineCompleteConflict,
                            "offline completion conflicted with newer office update",
                        ),
                        Some(op_id.clone()),
                        conflict_info_for_actor(&tx, item.id, actor),
                    ));
                    continue;
                }
            }

            let sp_res: Result<BatchOrderSucceeded, CompleteItemErr> = run_in_savepoint_ctx(
                &tx,
                &sp,
                |tx| {
                    let cur = load_order_row_including_deleted(tx, item.id)
                        .map_err(CompleteItemErr::from)?;
                    if cur.deleted_at.is_some() {
                        if validated_op.is_some()
                            && (actor.is_office() || cur.published_at.is_some())
                        {
                            return Err(CompleteItemErr::conflict(
                                cur,
                                AppError::new(
                                    ErrorCode::OfflineCompleteConflict,
                                    "order was deleted",
                                ),
                            ));
                        }
                        return Err(CompleteItemErr::from(AppError::new(
                            ErrorCode::OrderNotFound,
                            "order not found",
                        )));
                    }
                    if !actor.is_office() && cur.published_at.is_none() {
                        return Err(CompleteItemErr::from(AppError::new(
                            ErrorCode::ForbiddenRole,
                            "operator cannot complete unassigned or draft order",
                        )));
                    }
                    let performer_matches = match actor {
                        ActorScope::Operator(u) => {
                            cur.performer_username.as_deref() == Some(u.as_str())
                        }
                        ActorScope::Manager(_) | ActorScope::Coordinator(_) => true,
                    };
                    if !performer_matches {
                        if validated_op.is_some() {
                            return Err(CompleteItemErr::conflict(
                                cur,
                                AppError::new(
                                    ErrorCode::OfflineCompleteConflict,
                                    "offline completion conflicted with newer office update",
                                ),
                            ));
                        }
                        return Err(CompleteItemErr::from(AppError::new(
                            ErrorCode::ForbiddenRole,
                            "operator cannot complete another operator's order",
                        )));
                    }
                    if cur.published_at.is_none() {
                        return Err(CompleteItemErr::with_cur(
                            cur,
                            AppError::new(
                                ErrorCode::OrderImmutableInStatus,
                                "cannot complete unpublished draft order",
                            ),
                        ));
                    }

                    let manual_gen_ok = if cur.path_source_type == Some(PathSourceType::Manual) {
                        let Some(exp_gen) = trimmed_expected_gen else {
                            return Err(CompleteItemErr::with_cur(
                                cur,
                                AppError::validation(
                                    "expected_file_generation is required for Manual orders",
                                ),
                            ));
                        };
                        let rel = cur.file_rel_path.as_deref().ok_or_else(|| {
                            CompleteItemErr::with_cur(
                                cur.clone(),
                                AppError::new(
                                    ErrorCode::FileMissingForOperation,
                                    "manual order has no file_rel_path",
                                ),
                            )
                        })?;
                        let actual_gen = inspect_manual_gen(rel)
                            .map_err(|e| CompleteItemErr::with_cur(cur.clone(), e))?;
                        actual_gen.as_deref() == Some(exp_gen)
                    } else {
                        true
                    };

                    if cur.status == OrderStatus::Done
                        && cur.file_version == expected_file_version
                        && manual_gen_ok
                    {
                        if let Some(ref op_id) = validated_op {
                            let now = now_ms();
                            let idemp_after = serde_json::json!({
                                "status": "done",
                                "done_at": cur.done_at,
                                "idempotent_already_done": true,
                                "client_op_id": op_id,
                                "expected_revision": item.expected_revision,
                                "expected_file_version": expected_file_version,
                                "expected_file_generation": trimmed_expected_gen,
                                "client_completed_at_ms": item.client_completed_at_ms,
                            })
                            .to_string();
                            insert_event_with_op(
                                tx,
                                item.id,
                                EventType::Completed,
                                actor.username(),
                                actor_display_name,
                                None,
                                None,
                                None,
                                Some(&idemp_after),
                                None,
                                now,
                                Some(op_id),
                            )
                            .map_err(|e| CompleteItemErr::with_cur(cur.clone(), e))?;
                        }
                        return Ok(BatchOrderSucceeded {
                            id: cur.id,
                            code: cur.code,
                            revision: cur.revision,
                            status: cur.status,
                            file_version: cur.file_version,
                            last_network_zone: cur.last_network_zone,
                            source_id: None,
                            client_op_id: validated_op.clone(),
                            performer_username: cur.performer_username,
                            old_performer_username: None,
                            was_published: true,
                            event_id: None,
                            recycle_candidates: Vec::new(),
                        });
                    }

                    let clean = cur.status == OrderStatus::Pending
                        && cur.file_version == expected_file_version
                        && cur.revision == item.expected_revision
                        && manual_gen_ok;

                    if !clean {
                        if validated_op.is_some() {
                            return Err(CompleteItemErr::conflict(
                                cur,
                                AppError::new(
                                    ErrorCode::OfflineCompleteConflict,
                                    "offline completion conflicted with newer office update",
                                ),
                            ));
                        }
                        if !manual_gen_ok || cur.file_version != expected_file_version {
                            return Err(CompleteItemErr::with_cur(
                                cur,
                                AppError::new(
                                    ErrorCode::FileVersionConflict,
                                    "expected_file_version or file generation mismatch",
                                ),
                            ));
                        }
                        if cur.status != OrderStatus::Pending {
                            return Err(CompleteItemErr::with_cur(
                                cur,
                                AppError::new(
                                    ErrorCode::OrderImmutableInStatus,
                                    "only pending orders can be completed",
                                ),
                            ));
                        }
                        return Err(CompleteItemErr::with_cur(
                            cur.clone(),
                            AppError::new(
                                ErrorCode::RevisionConflict,
                                format!(
                                    "expected revision {}, actual {}",
                                    item.expected_revision, cur.revision
                                ),
                            ),
                        ));
                    }

                    let required = actor.is_office();
                    let (rc, rt) = validate_reason(
                        actor.role_code(),
                        ReasonOperation::Complete,
                        required,
                        reason_code,
                        reason_text.clone(),
                    )
                    .map_err(|e| CompleteItemErr::with_cur(cur.clone(), e))?;
                    let now = now_ms();
                    tx.execute(
                        "UPDATE orders SET status = 'done', done_at = ?1, last_network_zone = ?2, revision = revision + 1, updated_at = ?1
                         WHERE id = ?3",
                        params![now, origin.zone.as_str(), item.id],
                    )
                    .map_err(|e| CompleteItemErr::with_cur(cur.clone(), AppError::from(e)))?;

                    let month_boundary_drift = item
                        .client_completed_at_ms
                        .is_some_and(|c| vn_year_month_from_ms(c) != vn_year_month_from_ms(now));
                    let after_payload = if let Some(ref op_id) = validated_op {
                        serde_json::json!({
                            "status": "done",
                            "done_at": now,
                            "client_op_id": op_id,
                            "expected_revision": item.expected_revision,
                            "expected_file_version": expected_file_version,
                            "expected_file_generation": trimmed_expected_gen,
                            "client_completed_at_ms": item.client_completed_at_ms,
                            "month_boundary_drift": month_boundary_drift,
                        })
                    } else {
                        serde_json::json!({ "status": "done", "done_at": now })
                    }
                    .to_string();

                    insert_event_with_op(
                        tx,
                        item.id,
                        EventType::Completed,
                        actor.username(),
                        actor_display_name,
                        rc,
                        rt.as_deref(),
                        Some(r#"{"status":"pending"}"#),
                        Some(&after_payload),
                        Some(origin.zone),
                        now,
                        validated_op.as_deref(),
                    )
                    .map_err(|e| CompleteItemErr::with_cur(cur.clone(), e))?;
                    let ev_id = tx.last_insert_rowid();
                    flag_post_finalize_changes(tx, &vn_year_month_from_ms(now), item.id)
                        .map_err(|e| CompleteItemErr::with_cur(cur.clone(), e))?;

                    Ok(BatchOrderSucceeded {
                        id: cur.id,
                        code: cur.code,
                        revision: cur.revision + 1,
                        status: OrderStatus::Done,
                        file_version: cur.file_version,
                        last_network_zone: Some(origin.zone),
                        source_id: None,
                        client_op_id: validated_op.clone(),
                        performer_username: cur.performer_username,
                        old_performer_username: None,
                        was_published: true,
                        event_id: Some(ev_id),
                        recycle_candidates: Vec::new(),
                    })
                },
            );

            match sp_res {
                Ok(ok) => succeeded.push(ok),
                Err(CompleteItemErr {
                    cur: cur_opt,
                    err,
                    record_offline_conflict,
                }) => {
                    if record_offline_conflict
                        && let (Some(op_id), Some(cur)) = (&validated_op, &cur_opt)
                    {
                        let now = now_ms();
                        let conflict_after = serde_json::json!({
                            "client_op_id": op_id,
                            "expected_revision": item.expected_revision,
                            "current_revision": cur.revision,
                            "expected_file_version": expected_file_version,
                            "current_file_version": cur.file_version,
                            "expected_file_generation": trimmed_expected_gen,
                            "current_status": cur.status.as_str(),
                            "deleted": cur.deleted_at.is_some(),
                            "current_performer": cur.performer_username,
                            "client_completed_at_ms": item.client_completed_at_ms,
                        })
                        .to_string();
                        insert_event_with_op(
                            &tx,
                            item.id,
                            EventType::OfflineCompleteConflict,
                            actor.username(),
                            actor_display_name,
                            None,
                            None,
                            None,
                            Some(&conflict_after),
                            Some(origin.zone),
                            now,
                            Some(op_id),
                        )?;
                        let ev_id = tx.last_insert_rowid();
                        let mut fail = build_batch_failed(
                            item.id,
                            Some(cur.code.clone()),
                            err,
                            Some(op_id.clone()),
                            conflict_info_for_actor(&tx, item.id, actor),
                        );
                        fail.event_id = Some(ev_id);
                        fail.emit_offline_conflict_alert = true;
                        fail.performer_username = cur.performer_username.clone();
                        fail.current_file_version = Some(cur.file_version);
                        failed.push(fail);
                    } else {
                        failed.push(build_batch_failed(
                            item.id,
                            cur_opt.as_ref().map(|c| c.code.clone()),
                            err,
                            validated_op.clone(),
                            conflict_info_for_actor(&tx, item.id, actor),
                        ));
                    }
                }
            }
        }

        if !succeeded.is_empty() || failed.iter().any(|f| f.emit_offline_conflict_alert) {
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        tx.commit()?;
        Ok(BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        })
    }

    pub fn batch_reopen_orders(
        &self,
        actor: &ActorScope,
        actor_display_name: &str,
        items: &[BatchRevisionItem],
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
    ) -> Result<BatchOrderResponse, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can reopen orders",
            ));
        }
        let (rc, rt) = validate_reason(
            actor.role_code(),
            ReasonOperation::Reopen,
            true,
            reason_code,
            reason_text,
        )?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let mut succeeded = Vec::new();
        let mut failed = Vec::new();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_reopen_{idx}");
            match run_in_savepoint(&tx, &sp, |tx| {
                let cur = load_order_row(tx, item.id)?;
                check_revision(cur.revision, item.expected_revision)?;
                if cur.status != OrderStatus::Done {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "only done orders can be reopened",
                    ));
                }
                let now = now_ms();
                tx.execute(
                    "UPDATE orders SET status = 'pending', seen_at = NULL, last_network_zone = ?1, revision = revision + 1, updated_at = ?2
                     WHERE id = ?3",
                    params![origin.zone.as_str(), now, item.id],
                )?;
                start_delivery_wave_tx(tx, item.id, Some("reopened"), now)?;
                insert_event(
                    tx,
                    item.id,
                    EventType::Reopened,
                    actor.username(),
                    actor_display_name,
                    rc,
                    rt.as_deref(),
                    Some(
                        &serde_json::json!({"status": "done", "done_at": cur.done_at}).to_string(),
                    ),
                    Some(
                        &serde_json::json!({"status": "pending", "done_at": cur.done_at})
                            .to_string(),
                    ),
                    Some(origin.zone),
                    now,
                )?;
                let ev_id = tx.last_insert_rowid();
                if let Some(done_ms) = cur.done_at {
                    flag_post_finalize_changes(tx, &vn_year_month_from_ms(done_ms), item.id)?;
                } else {
                    flag_post_finalize_changes_for_order(tx, item.id)?;
                }
                Ok(BatchOrderSucceeded {
                    id: cur.id,
                    code: cur.code,
                    revision: cur.revision + 1,
                    status: OrderStatus::Pending,
                    file_version: cur.file_version,
                    last_network_zone: Some(origin.zone),
                    source_id: None,
                    client_op_id: None,
                    performer_username: cur.performer_username,
                    old_performer_username: None,
                    was_published: true,
                    event_id: Some(ev_id),
                    recycle_candidates: Vec::new(),
                })
            }) {
                Ok(ok) => succeeded.push(ok),
                Err(err) => failed.push(build_batch_failed(
                    item.id,
                    None,
                    err,
                    None,
                    conflict_info_for_actor(&tx, item.id, actor),
                )),
            }
        }

        if !succeeded.is_empty() {
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        tx.commit()?;
        Ok(BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        })
    }

    pub fn batch_cancel_orders(
        &self,
        actor: &ActorScope,
        actor_display_name: &str,
        items: &[BatchRevisionItem],
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
    ) -> Result<BatchOrderResponse, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can cancel orders",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let mut succeeded = Vec::new();
        let mut failed = Vec::new();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_cancel_{idx}");
            match run_in_savepoint(&tx, &sp, |tx| {
                let cur = load_order_row(tx, item.id)?;
                check_revision(cur.revision, item.expected_revision)?;
                if cur.status == OrderStatus::Cancelled {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "order is already cancelled",
                    ));
                }
                let is_published = cur.published_at.is_some();
                let (rc, rt) = validate_reason(
                    actor.role_code(),
                    ReasonOperation::Cancel,
                    is_published,
                    reason_code,
                    reason_text.clone(),
                )?;
                let now = now_ms();
                tx.execute(
                    "UPDATE orders SET status = 'cancelled', last_network_zone = ?1, revision = revision + 1, updated_at = ?2
                     WHERE id = ?3",
                    params![origin.zone.as_str(), now, item.id],
                )?;
                supersede_deliveries_tx(tx, item.id, "cancelled", now)?;
                insert_event(
                    tx,
                    item.id,
                    EventType::Cancelled,
                    actor.username(),
                    actor_display_name,
                    rc,
                    rt.as_deref(),
                    Some(&serde_json::json!({"status": cur.status.as_str()}).to_string()),
                    Some(r#"{"status":"cancelled"}"#),
                    Some(origin.zone),
                    now,
                )?;
                let ev_id = tx.last_insert_rowid();
                if let Some(done_ms) = cur.done_at {
                    flag_post_finalize_changes(tx, &vn_year_month_from_ms(done_ms), item.id)?;
                } else {
                    flag_post_finalize_changes_for_order(tx, item.id)?;
                }
                let mut recycle_candidates = Vec::new();
                if is_published {
                    let versions = load_order_file_versions(tx, item.id)?;
                    for v in versions {
                        if v.path_source_type == PathSourceType::Dropzone
                            && !is_file_shared_in_tx(tx, item.id, &v.file_rel_path)?
                        {
                            tx.execute(
                                "INSERT INTO pending_recycle_paths (order_id, file_rel_path, kind, source_identity, created_at)
                                 VALUES (?1, ?2, 'cancel_recycle', ?3, ?4)",
                                params![item.id, v.file_rel_path, v.source_identity, now],
                            )?;
                            recycle_candidates.push(v.file_rel_path);
                        }
                    }
                }
                Ok(BatchOrderSucceeded {
                    id: cur.id,
                    code: cur.code,
                    revision: cur.revision + 1,
                    status: OrderStatus::Cancelled,
                    file_version: cur.file_version,
                    last_network_zone: Some(origin.zone),
                    source_id: None,
                    client_op_id: None,
                    performer_username: cur.performer_username,
                    old_performer_username: None,
                    was_published: is_published,
                    event_id: Some(ev_id),
                    recycle_candidates,
                })
            }) {
                Ok(ok) => succeeded.push(ok),
                Err(err) => failed.push(build_batch_failed(
                    item.id,
                    None,
                    err,
                    None,
                    conflict_info_for_actor(&tx, item.id, actor),
                )),
            }
        }

        if !succeeded.is_empty() {
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        tx.commit()?;
        Ok(BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        })
    }

    pub fn batch_delete_draft_orders(
        &self,
        actor: &ActorScope,
        actor_display_name: &str,
        items: &[BatchRevisionItem],
        origin: MutationOrigin,
    ) -> Result<BatchOrderResponse, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can hard-delete draft orders",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let mut succeeded = Vec::new();
        let mut failed = Vec::new();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_del_{idx}");
            match run_in_savepoint(&tx, &sp, |tx| {
                let mut cur = load_order_row(tx, item.id)?;
                check_revision(cur.revision, item.expected_revision)?;
                let file_version_count: i64 = tx.query_row(
                    "SELECT COUNT(*) FROM order_file_versions WHERE order_id = ?1",
                    params![item.id],
                    |row| row.get(0),
                )?;
                let report_item_count: i64 = tx.query_row(
                    "SELECT COUNT(*) FROM monthly_report_items WHERE order_id = ?1",
                    params![item.id],
                    |row| row.get(0),
                )?;
                if cur.published_at.is_some()
                    || cur.status != OrderStatus::Pending
                    || cur.file_version != 0
                    || file_version_count > 0
                    || report_item_count > 0
                {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "only unpublished pending v0 drafts without version or report dependencies can be hard-deleted",
                    ));
                }

                let post_process_ids = load_order_post_process_ids(tx, item.id)?;
                cur.post_process_ids = post_process_ids.clone();
                let file_versions = load_order_file_versions(tx, item.id)?;
                let events = load_order_events(tx, item.id)?;
                let snapshot = OrderDetailRecord {
                    order: cur.clone(),
                    post_process_ids,
                    file_versions,
                    events,
                };
                let snapshot_json = serde_json::to_string(&snapshot).map_err(|e| {
                    AppError::internal(format!("failed to serialize draft snapshot: {e}"))
                })?;

                insert_deletion_audit_log(
                    tx,
                    item.id,
                    &cur.code,
                    actor.username(),
                    actor_display_name,
                    None,
                    &snapshot_json,
                    Some(origin.zone),
                    now_ms(),
                )?;
                tx.execute(
                    "DELETE FROM order_post_processes WHERE order_id = ?1",
                    params![item.id],
                )?;
                tx.execute(
                    "DELETE FROM order_events WHERE order_id = ?1",
                    params![item.id],
                )?;
                tx.execute("DELETE FROM orders WHERE id = ?1", params![item.id])?;

                Ok(BatchOrderSucceeded {
                    id: cur.id,
                    code: cur.code,
                    revision: cur.revision,
                    status: cur.status,
                    file_version: cur.file_version,
                    last_network_zone: cur.last_network_zone,
                    source_id: None,
                    client_op_id: None,
                    performer_username: None,
                    old_performer_username: None,
                    was_published: false,
                    event_id: None,
                    recycle_candidates: Vec::new(),
                })
            }) {
                Ok(ok) => succeeded.push(ok),
                Err(err) => failed.push(build_batch_failed(
                    item.id,
                    None,
                    err,
                    None,
                    conflict_info_for_actor(&tx, item.id, actor),
                )),
            }
        }

        if !succeeded.is_empty() {
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        tx.commit()?;
        Ok(BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        })
    }

    pub fn batch_soft_delete_orders(
        &self,
        actor: &ActorScope,
        actor_display_name: &str,
        items: &[BatchRevisionItem],
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
    ) -> Result<BatchOrderResponse, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can soft-delete orders",
            ));
        }
        let (rc, rt) = validate_reason(
            actor.role_code(),
            ReasonOperation::SoftDelete,
            true,
            reason_code,
            reason_text,
        )?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let mut succeeded = Vec::new();
        let mut failed = Vec::new();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_sdel_{idx}");
            match run_in_savepoint(&tx, &sp, |tx| {
                let cur = load_order_row(tx, item.id)?;
                check_revision(cur.revision, item.expected_revision)?;
                if cur.status != OrderStatus::Cancelled {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "only cancelled orders can be soft-deleted",
                    ));
                }
                let now = now_ms();
                tx.execute(
                    "UPDATE orders SET deleted_at = ?1, last_network_zone = ?2, revision = revision + 1, updated_at = ?1 WHERE id = ?3",
                    params![now, origin.zone.as_str(), item.id],
                )?;
                supersede_deliveries_tx(tx, item.id, "soft_deleted", now)?;
                insert_event(
                    tx,
                    item.id,
                    EventType::SoftDeleted,
                    actor.username(),
                    actor_display_name,
                    rc,
                    rt.as_deref(),
                    Some(r#"{"deleted_at":null}"#),
                    Some(&serde_json::json!({"deleted_at": now}).to_string()),
                    Some(origin.zone),
                    now,
                )?;
                flag_post_finalize_changes_for_order(tx, item.id)?;
                Ok(BatchOrderSucceeded {
                    id: cur.id,
                    code: cur.code,
                    revision: cur.revision + 1,
                    status: cur.status,
                    file_version: cur.file_version,
                    last_network_zone: Some(origin.zone),
                    source_id: None,
                    client_op_id: None,
                    performer_username: cur.performer_username,
                    old_performer_username: None,
                    was_published: cur.published_at.is_some(),
                    event_id: None,
                    recycle_candidates: Vec::new(),
                })
            }) {
                Ok(ok) => succeeded.push(ok),
                Err(err) => failed.push(build_batch_failed(
                    item.id,
                    None,
                    err,
                    None,
                    conflict_info_for_actor(&tx, item.id, actor),
                )),
            }
        }

        if !succeeded.is_empty() {
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        tx.commit()?;
        Ok(BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        })
    }

    #[allow(clippy::too_many_arguments)]
    pub fn batch_duplicate_orders(
        &self,
        deployment_id: &str,
        actor: &ActorScope,
        actor_display_name: &str,
        batch_op_id: &str,
        payload_sha256: &str,
        received_date: Option<&str>,
        items: &[BatchDuplicateItem],
        origin: MutationOrigin,
    ) -> Result<(BatchOrderResponse, bool), AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can duplicate orders",
            ));
        }
        let received_override = match received_date {
            Some(raw) => {
                let t = raw.trim();
                if t.is_empty() || !is_valid_yyyy_mm_dd(t) {
                    return Err(AppError::validation("received_date must be YYYY-MM-DD"));
                }
                Some(t.to_string())
            }
            None => None,
        };

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let existing: Option<(String, String)> = tx
            .query_row(
                "SELECT payload_sha256, response_json FROM duplicate_batch_receipts
                 WHERE deployment_id = ?1 AND actor_username = ?2 AND batch_op_id = ?3",
                params![deployment_id, actor.username(), batch_op_id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?;
        if let Some((stored_sha, resp_json)) = existing {
            if stored_sha != payload_sha256 {
                return Err(AppError::new(
                    ErrorCode::BatchPayloadMismatch,
                    "batch_op_id reused with different payload",
                ));
            }
            let parsed: BatchOrderResponse = serde_json::from_str(&resp_json).map_err(|e| {
                AppError::internal(format!("failed to parse duplicate batch receipt: {e}"))
            })?;
            return Ok((parsed, true));
        }

        let mut succeeded = Vec::new();
        let mut failed = Vec::new();
        let now = now_ms();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_dup_{idx}");
            match run_in_savepoint(&tx, &sp, |tx| {
                let src = load_order_row(tx, item.id)?;
                check_revision(src.revision, item.expected_revision)?;
                validate_catalog_pair(tx, src.printer_id, src.material_id)?;
                let pp_ids = load_order_post_process_ids(tx, item.id)?;
                let code = allocate_order_code(tx, now)?;
                let area_mm2 = compute_optional_area(src.width_mm, src.height_mm, src.quantity)?;
                let next_received = received_override
                    .clone()
                    .or_else(|| src.received_date.clone());

                tx.execute(
                    "INSERT INTO orders (
                        code, customer_name, assignee_username, assignee_display_name,
                        performer_username, performer_display_name, received_date,
                        printer_id, material_id, width_mm, height_mm, quantity, area_mm2,
                        dim_unit, area_unit, path_source_type, dropzone_rel_path, file_rel_path,
                        file_version, status, notes, last_network_zone, revision, created_at, updated_at
                     ) VALUES (
                        ?1, ?2, ?3, ?4, ?5, ?6, ?7,
                        ?8, ?9, ?10, ?11, ?12, ?13,
                        ?14, ?15, NULL, NULL, NULL,
                        0, 'pending', ?16, ?17, 1, ?18, ?18
                     )",
                    params![
                        code,
                        src.customer_name,
                        actor.username(),
                        actor_display_name,
                        src.performer_username,
                        src.performer_display_name,
                        next_received,
                        src.printer_id,
                        src.material_id,
                        src.width_mm,
                        src.height_mm,
                        src.quantity,
                        area_mm2,
                        src.dim_unit.as_str(),
                        src.area_unit.as_str(),
                        src.notes,
                        origin.zone.as_str(),
                        now
                    ],
                )?;
                let new_id = tx.last_insert_rowid();
                replace_order_post_processes(tx, new_id, &pp_ids)?;
                let after_json = serde_json::json!({
                    "source_order_id": item.id,
                    "code": code,
                    "client_op_id": item.client_op_id,
                })
                .to_string();
                insert_event_with_op(
                    tx,
                    new_id,
                    EventType::DraftDuplicated,
                    actor.username(),
                    actor_display_name,
                    None,
                    None,
                    None,
                    Some(&after_json),
                    Some(origin.zone),
                    now,
                    Some(&item.client_op_id),
                )
                .map_err(|e| {
                    if e.message.contains("UNIQUE") || e.message.contains("ConstraintViolation") {
                        AppError::new(ErrorCode::BatchPayloadMismatch, "client_op_id already used")
                    } else {
                        e
                    }
                })?;
                Ok(BatchOrderSucceeded {
                    id: new_id,
                    code,
                    revision: 1,
                    status: OrderStatus::Pending,
                    file_version: 0,
                    last_network_zone: Some(origin.zone),
                    source_id: Some(item.id),
                    client_op_id: Some(item.client_op_id.clone()),
                    performer_username: None,
                    old_performer_username: None,
                    was_published: false,
                    event_id: None,
                    recycle_candidates: Vec::new(),
                })
            }) {
                Ok(ok) => succeeded.push(ok),
                Err(err) => {
                    let mut fail = build_batch_failed(
                        item.id,
                        None,
                        err,
                        Some(item.client_op_id.clone()),
                        conflict_info_for_actor(&tx, item.id, actor),
                    );
                    fail.client_op_id = Some(item.client_op_id.clone());
                    failed.push(fail);
                }
            }
        }

        let response = BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        };
        let resp_json = serde_json::to_string(&response).map_err(|e| {
            AppError::internal(format!("failed to serialize duplicate batch receipt: {e}"))
        })?;
        tx.execute(
            "INSERT INTO duplicate_batch_receipts (
                deployment_id, actor_username, batch_op_id, payload_sha256, response_json, created_at
             ) VALUES (?1, ?2, ?3, ?4, ?5, ?6)",
            params![
                deployment_id,
                actor.username(),
                batch_op_id,
                payload_sha256,
                resp_json,
                now
            ],
        )?;
        touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        tx.commit()?;
        Ok((response, false))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn batch_change_printer_orders(
        &self,
        actor: &ActorScope,
        actor_display_name: &str,
        printer_id: i64,
        items: &[BatchRevisionItem],
        reason_code: Option<ReasonCode>,
        reason_text: Option<String>,
        origin: MutationOrigin,
        file_exists_on_disk: impl Fn(&str) -> bool,
    ) -> Result<BatchOrderResponse, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can change printer",
            ));
        }
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;
        let printer_row: Option<(i64, i64)> = tx
            .query_row(
                "SELECT max_width_mm, active FROM printers WHERE id = ?1",
                params![printer_id],
                |r| Ok((r.get(0)?, r.get(1)?)),
            )
            .optional()?;
        let Some((_max_w, active)) = printer_row else {
            return Err(AppError::new(
                ErrorCode::CatalogItemNotFound,
                "printer not found",
            ));
        };
        if active == 0 {
            return Err(AppError::validation("selected printer is inactive"));
        }

        let mut succeeded = Vec::new();
        let mut failed = Vec::new();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_chg_printer_{idx}");
            match run_in_savepoint(&tx, &sp, |tx| {
                let cur = load_order_row(tx, item.id)?;
                check_revision(cur.revision, item.expected_revision)?;
                if cur.status != OrderStatus::Pending {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "change-printer requires a pending order",
                    ));
                }
                let is_published = cur.published_at.is_some();
                let (rc, rt) = validate_reason(
                    actor.role_code(),
                    ReasonOperation::ChangePrinter,
                    is_published,
                    reason_code,
                    reason_text.clone(),
                )?;
                if is_published {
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
                }
                let spec = DraftInput {
                    customer_name: cur.customer_name.clone(),
                    performer_username: cur.performer_username.clone(),
                    performer_display_name: cur.performer_display_name.clone(),
                    received_date: cur.received_date.clone(),
                    expected_delivery_at: cur.expected_delivery_at,
                    printer_id: Some(printer_id),
                    material_id: cur.material_id,
                    width_mm: cur.width_mm,
                    height_mm: cur.height_mm,
                    quantity: cur.quantity,
                    dim_unit: Some(cur.dim_unit),
                    area_unit: Some(cur.area_unit),
                    notes: cur.notes.clone(),
                    post_process_ids: None,
                };
                validate_draft_specs(tx, &spec, true)?;

                let now = now_ms();
                let next_seen_at = if is_published { None } else { cur.seen_at };
                let before_json = serde_json::json!({ "printer_id": cur.printer_id }).to_string();
                let after_json = serde_json::json!({ "printer_id": printer_id }).to_string();
                tx.execute(
                    "UPDATE orders SET
                        printer_id = ?1,
                        seen_at = ?2,
                        last_network_zone = ?3,
                        revision = revision + 1,
                        updated_at = ?4
                     WHERE id = ?5",
                    params![printer_id, next_seen_at, origin.zone.as_str(), now, item.id],
                )?;
                start_delivery_wave_tx(tx, item.id, Some("printer_changed"), now)?;
                insert_event(
                    tx,
                    item.id,
                    EventType::PrinterChanged,
                    actor.username(),
                    actor_display_name,
                    rc,
                    rt.as_deref(),
                    Some(&before_json),
                    Some(&after_json),
                    Some(origin.zone),
                    now,
                )?;
                let ev_id = tx.last_insert_rowid();
                Ok(BatchOrderSucceeded {
                    id: cur.id,
                    code: cur.code,
                    revision: cur.revision + 1,
                    status: cur.status,
                    file_version: cur.file_version,
                    last_network_zone: Some(origin.zone),
                    source_id: None,
                    client_op_id: None,
                    performer_username: cur.performer_username,
                    old_performer_username: None,
                    was_published: is_published,
                    event_id: Some(ev_id),
                    recycle_candidates: Vec::new(),
                })
            }) {
                Ok(ok) => succeeded.push(ok),
                Err(err) => failed.push(build_batch_failed(
                    item.id,
                    None,
                    err,
                    None,
                    conflict_info_for_actor(&tx, item.id, actor),
                )),
            }
        }

        if !succeeded.is_empty() {
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        tx.commit()?;
        Ok(BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        })
    }

    pub fn batch_patch_order_fields(
        &self,
        actor: &ActorScope,
        actor_display_name: &str,
        items: &[BatchRevisionItem],
        input: &BatchPatchFieldsInput,
        origin: MutationOrigin,
    ) -> Result<BatchOrderResponse, AppError> {
        if !actor.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "only manager or coordinator can edit orders",
            ));
        }
        let has_any_field = input.customer_name.is_some()
            || input.performer_username.is_some()
            || input.performer_display_name.is_some()
            || input.received_date.is_some()
            || input.expected_delivery_at.is_some()
            || input.printer_id.is_some()
            || input.material_id.is_some()
            || input.post_process_ids.is_some()
            || input.notes.is_some();
        if !has_any_field {
            return Err(AppError::validation(
                "at least one field must be provided for batch patch-fields",
            ));
        }

        let pp_mode = match input.post_process_mode.as_deref() {
            Some("replace") | None => "replace",
            Some("add") => "add",
            Some("remove") => "remove",
            Some(_) => {
                return Err(AppError::validation(
                    "post_process_mode must be replace, add, or remove",
                ));
            }
        };
        if input.post_process_mode.is_some() && input.post_process_ids.is_none() {
            return Err(AppError::validation(
                "post_process_mode requires post_process_ids",
            ));
        }
        if let Some(ref pp_ids) = input.post_process_ids
            && matches!(pp_mode, "add" | "remove")
            && pp_ids.is_empty()
        {
            return Err(AppError::validation(
                "post_process_ids cannot be empty for add/remove mode",
            ));
        }

        let notes_mode = match input.notes_mode.as_deref() {
            Some("append") | None => "append",
            Some("replace") => "replace",
            Some(_) => {
                return Err(AppError::validation("notes_mode must be append or replace"));
            }
        };
        if input.notes_mode.is_some() && input.notes.is_none() {
            return Err(AppError::validation("notes_mode requires notes"));
        }
        if let Some(ref raw_notes) = input.notes
            && notes_mode == "append"
            && raw_notes.trim().is_empty()
        {
            return Err(AppError::validation("notes cannot be empty in append mode"));
        }

        let validated_customer = match &input.customer_name {
            Some(v) => {
                let t = v.trim();
                let len = t.chars().count();
                if len == 0 || len > 200 {
                    return Err(AppError::validation(
                        "customer_name must be 1..200 characters",
                    ));
                }
                Some(t.to_string())
            }
            None => None,
        };
        let validated_performer = match &input.performer_username {
            Some(v) => Some(crate::auth::validate_sam_account_name(v)?),
            None => None,
        };

        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, origin.session_id, now_ms())?;

        let mut succeeded = Vec::new();
        let mut failed = Vec::new();

        for (idx, item) in items.iter().enumerate() {
            let sp = format!("sp_patch_{idx}");
            match run_in_savepoint(&tx, &sp, |tx| {
                let cur = load_order_row(tx, item.id)?;
                check_revision(cur.revision, item.expected_revision)?;
                if cur.status != OrderStatus::Pending {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "cannot edit done or cancelled order",
                    ));
                }
                let is_published = cur.published_at.is_some();
                if input.draft_only && is_published {
                    return Err(AppError::new(
                        ErrorCode::OrderImmutableInStatus,
                        "draft_only operation cannot modify published order",
                    ));
                }
                if is_published && input.printer_id.is_some() {
                    return Err(AppError::new(
                        ErrorCode::PrinterChangeForbiddenAfterPublish,
                        "printer_id cannot be edited via patch-fields after publish",
                    ));
                }
                let (rc, rt) = validate_reason(
                    actor.role_code(),
                    ReasonOperation::EditPublished,
                    is_published,
                    input.reason_code,
                    input.reason_text.clone(),
                )?;

                let next_customer = match &validated_customer {
                    Some(c) => Some(c.clone()),
                    None => cur.customer_name.clone(),
                };
                let next_performer_user = match &validated_performer {
                    Some(u) => Some(u.clone()),
                    None => cur.performer_username.clone(),
                };
                let next_performer_disp = match &input.performer_display_name {
                    Some(v) => {
                        clean_opt_text(Some(v.clone())).or_else(|| next_performer_user.clone())
                    }
                    None => {
                        if next_performer_user == cur.performer_username {
                            cur.performer_display_name.clone()
                        } else {
                            next_performer_user.clone()
                        }
                    }
                };
                let next_received_date = match &input.received_date {
                    Some(raw) => {
                        let t = raw.trim();
                        if t.is_empty() {
                            if is_published {
                                return Err(AppError::validation(
                                    "cannot clear received_date on published order",
                                ));
                            }
                            None
                        } else {
                            if !is_valid_yyyy_mm_dd(t) {
                                return Err(AppError::validation(
                                    "received_date must be YYYY-MM-DD",
                                ));
                            }
                            Some(t.to_string())
                        }
                    }
                    None => cur.received_date.clone(),
                };

                let next_expected_delivery = match input.expected_delivery_at {
                    Some(v) => v,
                    None => cur.expected_delivery_at,
                };
                if let Some(d) = next_received_date.as_deref() {
                    validate_expected_delivery(d, next_expected_delivery)?;
                } else if let Some(ts) = next_expected_delivery {
                    let _ = crate::domain::vn_date_from_epoch_secs(ts)?;
                }

                let next_printer_id = input.printer_id.or(cur.printer_id);
                let next_material_id = input.material_id.or(cur.material_id);

                let spec = DraftInput {
                    customer_name: next_customer.clone(),
                    performer_username: next_performer_user.clone(),
                    performer_display_name: next_performer_disp.clone(),
                    received_date: next_received_date.clone(),
                    expected_delivery_at: next_expected_delivery,
                    printer_id: next_printer_id,
                    material_id: next_material_id,
                    width_mm: cur.width_mm,
                    height_mm: cur.height_mm,
                    quantity: cur.quantity,
                    dim_unit: Some(cur.dim_unit),
                    area_unit: Some(cur.area_unit),
                    notes: cur.notes.clone(),
                    post_process_ids: None,
                };
                let check_current_pair =
                    next_printer_id != cur.printer_id || next_material_id != cur.material_id;
                validate_draft_specs(tx, &spec, check_current_pair)?;
                if is_published && !has_required_order_fields(&spec) {
                    return Err(AppError::validation(
                        "published order cannot clear required fields",
                    ));
                }

                let cur_pp = load_order_post_process_ids(tx, item.id)?;
                let next_pp = match &input.post_process_ids {
                    Some(ids) => match pp_mode {
                        "replace" => {
                            let mut dedup = Vec::with_capacity(ids.len());
                            for &id in ids {
                                if !dedup.contains(&id) {
                                    dedup.push(id);
                                }
                            }
                            validate_post_process_ids(tx, &dedup, &cur_pp)?;
                            dedup
                        }
                        "add" => {
                            let mut merged = cur_pp.clone();
                            for &id in ids {
                                if !merged.contains(&id) {
                                    merged.push(id);
                                }
                            }
                            validate_post_process_ids(tx, &merged, &cur_pp)?;
                            merged
                        }
                        _ => cur_pp
                            .iter()
                            .copied()
                            .filter(|id| !ids.contains(id))
                            .collect(),
                    },
                    None => cur_pp.clone(),
                };

                let next_notes = match &input.notes {
                    Some(raw) => {
                        let trimmed = raw.trim();
                        if notes_mode == "replace" {
                            if trimmed.is_empty() {
                                if is_published {
                                    return Err(AppError::validation(
                                        "notes cannot be cleared on published order",
                                    ));
                                }
                                None
                            } else {
                                if trimmed.chars().count() > 2000 {
                                    return Err(AppError::validation(
                                        "notes must be 1..2000 characters",
                                    ));
                                }
                                Some(trimmed.to_string())
                            }
                        } else {
                            let combined = match cur.notes.as_deref() {
                                Some(existing) if !existing.trim().is_empty() => {
                                    format!("{existing}\n{trimmed}")
                                }
                                _ => trimmed.to_string(),
                            };
                            if combined.chars().count() > 2000 {
                                return Err(AppError::validation(
                                    "combined notes exceed 2000 characters",
                                ));
                            }
                            Some(combined)
                        }
                    }
                    None => cur.notes.clone(),
                };

                let print_spec_changed = next_performer_user != cur.performer_username
                    || next_material_id != cur.material_id
                    || next_pp != cur_pp;
                let next_seen_at = if is_published && print_spec_changed {
                    None
                } else {
                    cur.seen_at
                };
                let now = now_ms();

                tx.execute(
                    "UPDATE orders SET
                        customer_name = ?1, performer_username = ?2, performer_display_name = ?3,
                        received_date = ?4, expected_delivery_at = ?5, printer_id = ?6, material_id = ?7,
                        seen_at = ?8, notes = ?9, last_network_zone = ?10, revision = revision + 1, updated_at = ?11
                     WHERE id = ?12",
                    params![
                        next_customer,
                        next_performer_user,
                        next_performer_disp,
                        next_received_date,
                        next_expected_delivery,
                        next_printer_id,
                        next_material_id,
                        next_seen_at,
                        next_notes,
                        origin.zone.as_str(),
                        now,
                        item.id
                    ],
                )?;
                if print_spec_changed {
                    let reason = if next_performer_user != cur.performer_username {
                        "reassigned"
                    } else {
                        "spec_changed"
                    };
                    start_delivery_wave_tx(tx, item.id, Some(reason), now)?;
                }
                if input.post_process_ids.is_some() {
                    replace_order_post_processes(tx, item.id, &next_pp)?;
                }

                let before_json = serde_json::json!({
                    "customer_name": cur.customer_name,
                    "received_date": cur.received_date,
                    "expected_delivery_at": cur.expected_delivery_at,
                    "printer_id": cur.printer_id,
                    "performer_username": cur.performer_username,
                    "material_id": cur.material_id,
                    "post_process_ids": cur_pp,
                    "notes": cur.notes,
                })
                .to_string();
                let after_json = serde_json::json!({
                    "customer_name": next_customer,
                    "received_date": next_received_date,
                    "expected_delivery_at": next_expected_delivery,
                    "printer_id": next_printer_id,
                    "performer_username": next_performer_user,
                    "material_id": next_material_id,
                    "post_process_ids": next_pp,
                    "notes": next_notes,
                })
                .to_string();
                insert_event(
                    tx,
                    item.id,
                    EventType::Edited,
                    actor.username(),
                    actor_display_name,
                    rc,
                    rt.as_deref(),
                    Some(&before_json),
                    Some(&after_json),
                    Some(origin.zone),
                    now,
                )?;

                Ok(BatchOrderSucceeded {
                    id: cur.id,
                    code: cur.code,
                    revision: cur.revision + 1,
                    status: cur.status,
                    file_version: cur.file_version,
                    last_network_zone: Some(origin.zone),
                    source_id: None,
                    client_op_id: None,
                    performer_username: next_performer_user,
                    old_performer_username: cur.performer_username,
                    was_published: is_published,
                    event_id: None,
                    recycle_candidates: Vec::new(),
                })
            }) {
                Ok(ok) => succeeded.push(ok),
                Err(err) => failed.push(build_batch_failed(
                    item.id,
                    None,
                    err,
                    None,
                    conflict_info_for_actor(&tx, item.id, actor),
                )),
            }
        }

        if !succeeded.is_empty() {
            touch_session_network_zone_tx(&tx, origin.session_id, origin.zone)?;
        }
        tx.commit()?;
        Ok(BatchOrderResponse {
            succeeded,
            failed,
            unprocessed_ids: None,
        })
    }

    pub fn list_alert_catchup_events(
        &self,
        scope: &ActorScope,
        after_event_id: i64,
        through_event_id: i64,
        limit: i64,
    ) -> Result<AlertCatchupPage, AppError> {
        if after_event_id < 0 || through_event_id < 0 || through_event_id < after_event_id {
            return Err(AppError::validation(
                "invalid alert_after_event_id / alert_through_event_id range",
            ));
        }
        if after_event_id == through_event_id {
            return Ok(AlertCatchupPage {
                events: Vec::new(),
                alert_cursor: Some(through_event_id),
                has_more: false,
            });
        }
        let capped = limit.clamp(1, 100);
        let conn = self.lock()?;
        let (sql, args): (String, Vec<Value>) = match scope {
            ActorScope::Operator(username) => (
                "SELECT e.id, e.order_id, e.event_type, o.file_version, e.network_zone
                 FROM order_events e
                 JOIN orders o ON o.id = e.order_id
                 WHERE e.id > ?1 AND e.id <= ?2
                   AND o.deleted_at IS NULL
                   AND o.published_at IS NOT NULL
                   AND o.performer_username = ?3
                   AND e.event_type IN ('file_replaced', 'cancelled', 'reopened', 'printer_changed')
                 ORDER BY e.id ASC
                 LIMIT ?4"
                    .to_string(),
                vec![
                    Value::Integer(after_event_id),
                    Value::Integer(through_event_id),
                    Value::Text(username.clone()),
                    Value::Integer(capped + 1),
                ],
            ),
            ActorScope::Coordinator(_) | ActorScope::Manager(_) => (
                "SELECT e.id, e.order_id, e.event_type, o.file_version, e.network_zone
                 FROM order_events e
                 JOIN orders o ON o.id = e.order_id
                 WHERE e.id > ?1 AND e.id <= ?2
                   AND o.deleted_at IS NULL
                   AND (
                       e.event_type IN ('file_replaced', 'reopened', 'printer_changed', 'offline_complete_conflict')
                       OR (e.event_type = 'cancelled' AND o.published_at IS NOT NULL)
                   )
                 ORDER BY e.id ASC
                 LIMIT ?3"
                    .to_string(),
                vec![
                    Value::Integer(after_event_id),
                    Value::Integer(through_event_id),
                    Value::Integer(capped + 1),
                ],
            ),
        };
        let mut stmt = conn.prepare(&sql)?;
        let include_zone = matches!(scope, ActorScope::Manager(_));
        let mut rows = stmt
            .query_map(params_from_iter(args.iter()), |row| {
                let ev_type: String = row.get(2)?;
                let zone_str: Option<String> = row.get(4)?;
                let alert_kind = match ev_type.as_str() {
                    "file_replaced" => "file_replaced",
                    "cancelled" => "order_cancelled",
                    "reopened" => "order_reopened",
                    "printer_changed" => "printer_changed",
                    _ => "offline_conflict",
                }
                .to_string();
                Ok(OrderAlertEventRecord {
                    event_id: row.get(0)?,
                    order_id: row.get(1)?,
                    alert_kind,
                    file_version: row.get(3)?,
                    network_zone: if include_zone {
                        zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok())
                    } else {
                        None
                    },
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        let has_more = rows.len() > capped as usize;
        if has_more {
            rows.pop();
        }
        let alert_cursor = if has_more {
            rows.last().map(|e| e.event_id)
        } else {
            Some(through_event_id)
        };
        Ok(AlertCatchupPage {
            events: rows,
            alert_cursor,
            has_more,
        })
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
            // Only transition events are retention clocks; retry receipts have no before status.
            "WITH terminal_orders AS (
                 SELECT o.id, o.status, o.file_rel_path,
                     (SELECT e.created_at FROM order_events e
                      WHERE e.order_id = o.id
                        AND CASE WHEN json_valid(e.before_json) THEN
                            (o.status = 'done' AND e.event_type = 'completed'
                             AND json_extract(e.before_json, '$.status') = 'pending')
                            OR (o.status = 'cancelled' AND e.event_type = 'cancelled'
                                AND json_extract(e.before_json, '$.status') IN ('pending', 'done'))
                            ELSE 0 END
                      ORDER BY e.id DESC LIMIT 1) AS terminal_at
                 FROM orders o
             )
             SELECT DISTINCT v.file_rel_path
             FROM order_file_versions v
             JOIN terminal_orders o ON o.id = v.order_id
             WHERE v.path_source_type = 'dropzone'
               AND o.status IN ('done', 'cancelled')
               AND o.terminal_at <= ?1
               AND NOT EXISTS (
                   SELECT 1 FROM order_file_versions v2
                   JOIN terminal_orders o2 ON o2.id = v2.order_id
                   WHERE v2.file_rel_path = v.file_rel_path
                     AND (o2.status NOT IN ('done', 'cancelled')
                          OR o2.terminal_at IS NULL OR o2.terminal_at > ?1)
               )
               AND NOT EXISTS (
                   SELECT 1 FROM terminal_orders o2
                   WHERE o2.file_rel_path = v.file_rel_path
                     AND (o2.status NOT IN ('done', 'cancelled')
                          OR o2.terminal_at IS NULL OR o2.terminal_at > ?1)
               )",
        )?;
        let rows = stmt
            .query_map(params![cutoff_ms], |row| row.get(0))?
            .collect::<Result<Vec<String>, _>>()?;
        Ok(rows)
    }
}

fn statistics_day(value: &str) -> Result<chrono::NaiveDate, AppError> {
    if value.len() == 10
        && let Ok(day) = chrono::NaiveDate::parse_from_str(value, "%Y-%m-%d")
        && day.format("%Y-%m-%d").to_string() == value
        && !value.starts_with("0000")
    {
        return Ok(day);
    }
    Err(AppError::validation("statistics dates must use YYYY-MM-DD"))
}

fn validate_post_process_ids(
    conn: &Connection,
    ids: &[i64],
    allowed_existing_ids: &[i64],
) -> Result<(), AppError> {
    for id in ids {
        let active: Option<bool> = conn
            .query_row(
                "SELECT active FROM post_processes WHERE id = ?1",
                params![id],
                |row| row.get(0),
            )
            .optional()?;
        match active {
            None => {
                return Err(AppError::new(
                    ErrorCode::CatalogItemNotFound,
                    format!("post_process {id} not found"),
                ));
            }
            Some(false) if !allowed_existing_ids.contains(id) => {
                return Err(AppError::validation(format!(
                    "post_process {id} is inactive"
                )));
            }
            _ => {}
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

fn validate_draft_specs(
    conn: &Connection,
    input: &DraftInput,
    check_current_pair: bool,
) -> Result<Option<i64>, AppError> {
    if let Some(d) = input
        .received_date
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        if !is_valid_yyyy_mm_dd(d) {
            return Err(AppError::validation("received_date must be YYYY-MM-DD"));
        }
        validate_expected_delivery(d, input.expected_delivery_at)?;
    } else if let Some(ts) = input.expected_delivery_at {
        // Validate timestamp range even before received_date is set on draft.
        let _ = crate::domain::vn_date_from_epoch_secs(ts)?;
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
            let max_w: Option<i64> = conn
                .query_row(
                    "SELECT max_width_mm FROM printers WHERE id = ?1",
                    params![pid],
                    |r| r.get(0),
                )
                .optional()?;
            let Some(max_w) = max_w else {
                return Err(AppError::new(
                    ErrorCode::CatalogItemNotFound,
                    "printer not found",
                ));
            };
            Some(max_w)
        }
        None => None,
    };

    if check_current_pair {
        validate_catalog_pair(conn, input.printer_id, input.material_id)?;
    }

    if let (Some(max_w), Some(w), Some(h)) = (printer_max_w, width, height) {
        let max_u32 = u32::try_from(max_w)
            .map_err(|_| AppError::validation("printer max_width_mm must be positive"))?;
        let max_mm = Mm::printer_max_width(max_u32)?;
        check_roll_width(w, h, max_mm)?;
    }

    if let Some(pp) = &input.post_process_ids {
        validate_post_process_ids(conn, pp, &[])?;
    }
    Ok(area)
}

fn validate_catalog_pair(
    conn: &Connection,
    printer_id: Option<i64>,
    material_id: Option<i64>,
) -> Result<(), AppError> {
    for (id, sql, name) in [
        (
            printer_id,
            "SELECT active FROM printers WHERE id = ?1",
            "printer",
        ),
        (
            material_id,
            "SELECT active FROM materials WHERE id = ?1",
            "material",
        ),
    ] {
        if let Some(id) = id {
            let active: Option<bool> = conn.query_row(sql, [id], |row| row.get(0)).optional()?;
            match active {
                Some(true) => {}
                Some(false) => {
                    return Err(AppError::validation(format!("selected {name} is inactive")));
                }
                None => {
                    return Err(AppError::new(
                        ErrorCode::CatalogItemNotFound,
                        format!("{name} not found"),
                    ));
                }
            }
        }
    }
    if let (Some(pid), Some(mid)) = (printer_id, material_id) {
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
    Ok(())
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
    network_zone: NetworkZone,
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
            performer_username, performer_display_name, received_date, expected_delivery_at,
            printer_id, material_id, width_mm, height_mm, quantity, area_mm2,
            dim_unit, area_unit, path_source_type, dropzone_rel_path, file_rel_path,
            file_version, status, notes, last_network_zone, revision, created_at, updated_at
         ) VALUES (
            ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8,
            ?9, ?10, ?11, ?12, ?13, ?14,
            ?15, ?16, ?17, ?18, ?19,
            0, 'pending', ?20, ?21, 1, ?22, ?22
         )",
        params![
            code,
            customer,
            assignee_username,
            assignee_display_name,
            perf_user,
            perf_disp,
            recv_date,
            input.expected_delivery_at,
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
            network_zone.as_str(),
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

fn has_required_order_fields(order: &DraftInput) -> bool {
    order
        .customer_name
        .as_deref()
        .is_some_and(|s| !s.is_empty())
        && order
            .performer_username
            .as_deref()
            .is_some_and(|s| !s.is_empty())
        && order
            .received_date
            .as_deref()
            .is_some_and(|s| !s.is_empty())
        && order.printer_id.is_some()
        && order.material_id.is_some()
        && order.width_mm.is_some()
        && order.height_mm.is_some()
        && order.quantity.is_some()
}

fn ensure_publish_fields_complete(
    conn: &Connection,
    order: &OrderRecord,
) -> Result<PathSourceType, AppError> {
    let spec = DraftInput {
        customer_name: order.customer_name.clone(),
        performer_username: order.performer_username.clone(),
        performer_display_name: order.performer_display_name.clone(),
        received_date: order.received_date.clone(),
        expected_delivery_at: order.expected_delivery_at,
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
    if !has_required_order_fields(&spec) {
        return Err(AppError::validation(
            "all required order fields must be filled before publishing",
        ));
    }
    validate_draft_specs(conn, &spec, true)?;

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

pub(super) fn load_order_row_including_deleted(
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
            o.deleted_at, o.notes, o.revision, o.created_at, o.updated_at, o.last_network_zone,
            o.expected_delivery_at, o.delivery_seq, o.last_dispatched_at, o.last_dispatch_reason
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
        "SELECT opp.post_process_id
         FROM order_post_processes opp
         JOIN post_processes pp ON pp.id = opp.post_process_id
         WHERE opp.order_id = ?1
         ORDER BY pp.sort_order ASC, pp.id ASC",
    )?;
    let rows = stmt
        .query_map(params![order_id], |row| row.get(0))?
        .collect::<Result<Vec<i64>, _>>()?;
    Ok(rows)
}

fn load_post_process_ids_for_orders(
    conn: &Connection,
    order_ids: &[i64],
) -> Result<HashMap<i64, Vec<i64>>, AppError> {
    let mut map: HashMap<i64, Vec<i64>> = HashMap::new();
    if order_ids.is_empty() {
        return Ok(map);
    }
    let placeholders: Vec<String> = (1..=order_ids.len()).map(|i| format!("?{i}")).collect();
    let sql = format!(
        "SELECT opp.order_id, opp.post_process_id
         FROM order_post_processes opp
         JOIN post_processes pp ON pp.id = opp.post_process_id
         WHERE opp.order_id IN ({})
         ORDER BY pp.sort_order ASC, pp.id ASC",
        placeholders.join(", ")
    );
    let params: Vec<Value> = order_ids.iter().copied().map(Value::Integer).collect();
    let mut stmt = conn.prepare(&sql)?;
    let mut rows = stmt.query(params_from_iter(params.iter()))?;
    while let Some(row) = rows.next()? {
        let oid: i64 = row.get(0)?;
        let pp_id: i64 = row.get(1)?;
        map.entry(oid).or_default().push(pp_id);
    }
    Ok(map)
}

fn load_order_file_versions(
    conn: &Connection,
    order_id: i64,
) -> Result<Vec<OrderFileVersionRecord>, AppError> {
    let mut stmt = conn.prepare(
        "SELECT id, order_id, version_no, path_source_type, file_name, file_rel_path, published_at, published_by_display_name, source_identity, network_zone
         FROM order_file_versions WHERE order_id = ?1 ORDER BY version_no ASC",
    )?;
    let rows = stmt
        .query_map(params![order_id], |row| {
            let src: String = row.get(3)?;
            let path_source_type = PathSourceType::parse(&src).unwrap_or(PathSourceType::Dropzone);
            let zone_str: Option<String> = row.get(9)?;
            Ok(OrderFileVersionRecord {
                id: row.get(0)?,
                order_id: row.get(1)?,
                version_no: row.get(2)?,
                path_source_type,
                file_name: row.get(4)?,
                file_rel_path: row.get(5)?,
                published_at: row.get(6)?,
                published_by_display_name: row.get(7)?,
                thumb_key: None,
                network_zone: zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
                source_identity: row.get(8)?,
            })
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}

fn map_order_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<OrderRecord> {
    let dim_s: String = row.get(17)?;
    let area_s: String = row.get(18)?;
    let src_s: Option<String> = row.get(19)?;
    let status_s: String = row.get(26)?;
    let zone_s: Option<String> = row.get(34)?;

    Ok(OrderRecord {
        id: row.get(0)?,
        code: row.get(1)?,
        customer_name: row.get(2)?,
        assignee_username: row.get(3)?,
        assignee_display_name: row.get(4)?,
        performer_username: row.get(5)?,
        performer_display_name: row.get(6)?,
        received_date: row.get(7)?,
        expected_delivery_at: row.get(35)?,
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
        delivery_seq: row.get(36)?,
        last_dispatched_at: row.get(37)?,
        last_dispatch_reason: row.get(38)?,
        deliveries: Vec::new(),
        done_at: row.get(28)?,
        deleted_at: row.get(29)?,
        notes: row.get(30)?,
        post_process_ids: Vec::new(),
        thumb_key: None,
        last_network_zone: zone_s.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
        revision: row.get(31)?,
        created_at: row.get(32)?,
        updated_at: row.get(33)?,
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

fn run_in_savepoint<T>(
    tx: &Transaction<'_>,
    sp_name: &str,
    f: impl FnOnce(&Transaction<'_>) -> Result<T, AppError>,
) -> Result<T, AppError> {
    tx.execute_batch(&format!("SAVEPOINT {sp_name}"))?;
    match f(tx) {
        Ok(v) => {
            tx.execute_batch(&format!("RELEASE SAVEPOINT {sp_name}"))?;
            Ok(v)
        }
        Err(err) => {
            let _ = tx.execute_batch(&format!(
                "ROLLBACK TO SAVEPOINT {sp_name}; RELEASE SAVEPOINT {sp_name};"
            ));
            Err(err)
        }
    }
}

fn run_in_savepoint_ctx<T, E>(
    tx: &Transaction<'_>,
    sp_name: &str,
    f: impl FnOnce(&Transaction<'_>) -> Result<T, E>,
) -> Result<T, E>
where
    E: From<AppError>,
{
    tx.execute_batch(&format!("SAVEPOINT {sp_name}"))
        .map_err(|e| E::from(AppError::from(e)))?;
    match f(tx) {
        Ok(v) => {
            tx.execute_batch(&format!("RELEASE SAVEPOINT {sp_name}"))
                .map_err(|e| E::from(AppError::from(e)))?;
            Ok(v)
        }
        Err(err) => {
            let _ = tx.execute_batch(&format!(
                "ROLLBACK TO SAVEPOINT {sp_name}; RELEASE SAVEPOINT {sp_name};"
            ));
            Err(err)
        }
    }
}

struct CompleteItemErr {
    cur: Option<Box<OrderRecord>>,
    err: AppError,
    record_offline_conflict: bool,
}

impl CompleteItemErr {
    fn with_cur(cur: OrderRecord, err: AppError) -> Self {
        Self {
            cur: Some(Box::new(cur)),
            err,
            record_offline_conflict: false,
        }
    }

    fn conflict(cur: OrderRecord, err: AppError) -> Self {
        Self {
            cur: Some(Box::new(cur)),
            err,
            record_offline_conflict: true,
        }
    }
}

impl From<AppError> for CompleteItemErr {
    fn from(err: AppError) -> Self {
        Self {
            cur: None,
            err,
            record_offline_conflict: false,
        }
    }
}

fn conflict_info_for_actor(
    conn: &Connection,
    order_id: i64,
    actor: &ActorScope,
) -> Option<BatchConflictInfo> {
    let cur = load_order_row(conn, order_id).ok()?;
    if let ActorScope::Operator(u) = actor
        && (cur.published_at.is_none() || cur.performer_username.as_deref() != Some(u.as_str()))
    {
        return None;
    }
    Some(BatchConflictInfo {
        current_revision: Some(cur.revision),
        current_file_version: Some(cur.file_version),
        current_status: Some(cur.status),
    })
}

fn build_batch_failed(
    id: i64,
    code: Option<String>,
    err: AppError,
    client_op_id: Option<String>,
    conflict: Option<BatchConflictInfo>,
) -> BatchOrderFailed {
    BatchOrderFailed {
        id,
        code,
        status_code: err.code.http_status().as_u16(),
        error_code: err.code,
        message: err.message,
        client_op_id,
        conflict,
        event_id: None,
        emit_offline_conflict_alert: false,
        performer_username: None,
        current_file_version: None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cursor_pagination_returns_all_orders_without_duplicates() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("db open failed");
        };
        let Ok(sess) = db.create_session(
            "orders-cursor-tok",
            "coord1",
            "Coord One",
            RoleCode::Coordinator,
            "dev",
            NetworkZone::OfficeLan,
            "h",
            None,
        ) else {
            panic!("create_session failed");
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
                MutationOrigin::new(sess.id, NetworkZone::OfficeLan),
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
