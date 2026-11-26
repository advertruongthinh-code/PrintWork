//! Dropzone, order lifecycle, monthly reports, and XLSX export routes.

use std::collections::{BTreeMap, HashSet};

use axum::Json;
use axum::body::Body;
use axum::extract::{Path, Query, State};
use axum::http::{HeaderMap, HeaderValue, StatusCode, header};
use axum::response::{IntoResponse, Response};
use serde::{Deserialize, Serialize};
use unicode_normalization::UnicodeNormalization;

use crate::db::{
    ChangePrinterInput, CompleteOrderOutcome, DraftInput, MonthlyReportDetail, MonthlyReportsView,
    OfflineCompleteMeta, OrderDetailRecord, OrderListQuery, OrderPatchInput, OrderRecord,
    SeenResult,
};
use crate::domain::{
    PathSourceType, ReasonCode, RelativeSanXuatPath, build_safe_rel_path, now_ms, vn_date_from_ms,
    vn_year_month_from_ms,
};
use crate::error::{AppError, ErrorCode, ThumbnailHttpResponse};
use crate::events::{AlertKind, ServerEvent, ServerEventType};
use crate::files::{DropzoneFileItem, DropzoneFileState};
use crate::nas_probe::DualNasStatus;
use crate::reports::{ExportLabels, generate_xlsx_to_temp_file, stream_temp_xlsx_response};
use crate::routes::{AppState, AuthSession};
use crate::thumbs::{
    ThumbnailFetchOutcome, ThumbnailFetchRequest, ThumbnailSource, draft_manual_thumb_key,
    dropzone_thumb_key, inspect_source_generation, published_dropzone_thumb_key,
    published_manual_thumb_key, select_decode_lane,
};

const MAX_DROPZONE_BATCH: usize = 100;

#[derive(Debug, Serialize)]
pub struct DropzoneFilesResponse {
    pub items: Vec<DropzoneFileItem>,
}

#[derive(Debug, Deserialize)]
pub struct StageDropzoneFilesRequest {
    pub rel_paths: Vec<String>,
}

#[derive(Debug, Serialize)]
pub struct DropzoneRejectedItem {
    pub rel_path: String,
    pub reason: String,
}

#[derive(Debug, Serialize)]
pub struct StageDropzoneFilesResponse {
    pub added: Vec<String>,
    pub already_present: Vec<String>,
    pub rejected: Vec<DropzoneRejectedItem>,
    pub items: Vec<DropzoneFileItem>,
}

#[derive(Debug, Deserialize)]
pub struct RemoveDropzoneFilesRequest {
    pub rel_paths: Vec<String>,
}

#[derive(Debug, Serialize)]
pub struct RemoveDropzoneFilesResponse {
    pub removed: Vec<String>,
    pub skipped_attached: Vec<String>,
    pub items: Vec<DropzoneFileItem>,
}

fn inspect_current_dropzone(state: &AppState) -> Result<Vec<DropzoneFileItem>, AppError> {
    let staged = state.db.list_dropzone_items()?;
    if staged.is_empty() {
        return Ok(Vec::new());
    }
    let attached = state.db.list_attached_dropzone_map()?;
    let mut items = state.files.inspect_staged_dropzone(&staged, &attached)?;
    for item in &mut items {
        if !matches!(
            item.state,
            DropzoneFileState::Writing | DropzoneFileState::Missing
        ) && let Ok(Some(gen_str)) =
            inspect_source_generation(&state.dropzone_dir, &item.rel_path)
        {
            item.thumb_key = Some(dropzone_thumb_key(&item.rel_path, &gen_str));
        }
    }
    Ok(items)
}

fn publish_office_dropzone_changed(state: &AppState) {
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: None,
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
    });
}

pub async fn list_dropzone_files(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<Json<DropzoneFilesResponse>, AppError> {
    auth.require_office()?;
    let items = inspect_current_dropzone(&state)?;
    Ok(Json(DropzoneFilesResponse { items }))
}

pub async fn stage_dropzone_files(
    State(state): State<AppState>,
    auth: AuthSession,
    Json(body): Json<StageDropzoneFilesRequest>,
) -> Result<Json<StageDropzoneFilesResponse>, AppError> {
    auth.require_office()?;
    if body.rel_paths.is_empty() || body.rel_paths.len() > MAX_DROPZONE_BATCH {
        return Err(AppError::validation(format!(
            "rel_paths must contain 1..={MAX_DROPZONE_BATCH} entries"
        )));
    }

    let mut seen_valid = HashSet::new();
    let mut seen_invalid = HashSet::new();
    let mut valid_paths = Vec::new();
    let mut rejected = Vec::new();

    for raw in &body.rel_paths {
        let trimmed = raw.trim();
        let parsed = match RelativeSanXuatPath::parse_dropzone(trimmed) {
            Ok(p) => p,
            Err(_) => {
                if !trimmed.is_empty() && seen_invalid.insert(trimmed.to_string()) {
                    rejected.push(DropzoneRejectedItem {
                        rel_path: trimmed.to_string(),
                        reason: "invalid_path".to_string(),
                    });
                }
                continue;
            }
        };
        let norm = parsed.as_str().to_string();
        if !seen_valid.insert(norm.clone()) {
            continue;
        }
        match state.files.verify_dropzone_file_exists(&norm) {
            Ok(true) => valid_paths.push(norm),
            Ok(false) => rejected.push(DropzoneRejectedItem {
                rel_path: norm,
                reason: "not_found".to_string(),
            }),
            Err(_) => rejected.push(DropzoneRejectedItem {
                rel_path: norm,
                reason: "invalid_path".to_string(),
            }),
        }
    }

    let (added, already_present) = if valid_paths.is_empty() {
        (Vec::new(), Vec::new())
    } else {
        state
            .db
            .add_dropzone_items(&valid_paths, &auth.username, &auth.display_name)?
    };
    if !added.is_empty() {
        publish_office_dropzone_changed(&state);
    }
    let items = inspect_current_dropzone(&state)?;
    Ok(Json(StageDropzoneFilesResponse {
        added,
        already_present,
        rejected,
        items,
    }))
}

pub async fn remove_dropzone_files(
    State(state): State<AppState>,
    auth: AuthSession,
    Json(body): Json<RemoveDropzoneFilesRequest>,
) -> Result<Json<RemoveDropzoneFilesResponse>, AppError> {
    auth.require_office()?;
    if body.rel_paths.is_empty() || body.rel_paths.len() > MAX_DROPZONE_BATCH {
        return Err(AppError::validation(format!(
            "rel_paths must contain 1..={MAX_DROPZONE_BATCH} entries"
        )));
    }

    let mut seen = HashSet::new();
    let mut normalized = Vec::new();
    for raw in &body.rel_paths {
        let norm: String = raw
            .trim()
            .nfc()
            .collect::<String>()
            .replace('\\', "/")
            .trim_matches('/')
            .to_string();
        if !norm.is_empty() && seen.insert(norm.clone()) {
            normalized.push(norm);
        }
    }

    let (removed, skipped_attached) = if normalized.is_empty() {
        (Vec::new(), Vec::new())
    } else {
        state.db.remove_dropzone_items(&normalized)?
    };
    if !removed.is_empty() {
        publish_office_dropzone_changed(&state);
    }
    let items = inspect_current_dropzone(&state)?;
    Ok(Json(RemoveDropzoneFilesResponse {
        removed,
        skipped_attached,
        items,
    }))
}

#[derive(Debug, Serialize)]
pub struct OrderListItemResponse {
    #[serde(flatten)]
    pub order: OrderRecord,
    pub nas_status: DualNasStatus,
}

#[derive(Debug, Serialize)]
pub struct OrderListResponse {
    pub items: Vec<OrderListItemResponse>,
    pub next_cursor: Option<String>,
}

fn compute_order_thumb_key(state: &AppState, order: &OrderRecord) -> Option<String> {
    if order.deleted_at.is_some() {
        return None;
    }
    if order.file_version == 0 {
        return match order.path_source_type {
            Some(PathSourceType::Dropzone) => {
                let rel = order.dropzone_rel_path.as_deref()?;
                if state.files.ensure_dropzone_ready(rel).is_err() {
                    return None;
                }
                let gen_str = inspect_source_generation(&state.dropzone_dir, rel)
                    .ok()
                    .flatten()?;
                Some(dropzone_thumb_key(rel, &gen_str))
            }
            Some(PathSourceType::Manual) => {
                let rel = order.file_rel_path.as_deref()?;
                let gen_str = inspect_source_generation(&state.sanxuat_dir, rel)
                    .ok()
                    .flatten()?;
                Some(draft_manual_thumb_key(order.id, rel, &gen_str))
            }
            None => None,
        };
    }
    let rel = order.file_rel_path.as_deref()?;
    let gen_str = inspect_source_generation(&state.sanxuat_dir, rel)
        .ok()
        .flatten()?;
    Some(match order.path_source_type {
        Some(PathSourceType::Manual) => {
            published_manual_thumb_key(order.id, order.file_version, rel, &gen_str)
        }
        _ => published_dropzone_thumb_key(order.id, order.file_version, rel),
    })
}

pub async fn list_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    Query(query): Query<OrderListQuery>,
) -> Result<Json<OrderListResponse>, AppError> {
    let page = state.db.list_orders(&auth.scope, &query)?;
    let items = page
        .items
        .into_iter()
        .map(|mut order| {
            order.thumb_key = compute_order_thumb_key(&state, &order);
            let nas_status =
                state
                    .nas_probe
                    .get_for_order(order.id, order.published_at, order.path_source_type);
            OrderListItemResponse { order, nas_status }
        })
        .collect();
    Ok(Json(OrderListResponse {
        items,
        next_cursor: page.next_cursor,
    }))
}

#[derive(Debug, Serialize)]
pub struct OrderDetailResponse {
    #[serde(flatten)]
    pub detail: OrderDetailRecord,
    pub nas_status: DualNasStatus,
}

fn attach_nas_status(state: &AppState, mut detail: OrderDetailRecord) -> OrderDetailResponse {
    detail.order.thumb_key = compute_order_thumb_key(state, &detail.order);
    let order_id = detail.order.id;
    let deleted = detail.order.deleted_at.is_some();
    for fv in &mut detail.file_versions {
        if deleted {
            fv.thumb_key = None;
            continue;
        }
        fv.thumb_key = inspect_source_generation(&state.sanxuat_dir, &fv.file_rel_path)
            .ok()
            .flatten()
            .map(|gen_str| match fv.path_source_type {
                PathSourceType::Manual => {
                    published_manual_thumb_key(order_id, fv.version_no, &fv.file_rel_path, &gen_str)
                }
                PathSourceType::Dropzone => {
                    published_dropzone_thumb_key(order_id, fv.version_no, &fv.file_rel_path)
                }
            });
    }
    let nas_status = state.nas_probe.get_for_order(
        detail.order.id,
        detail.order.published_at,
        detail.order.path_source_type,
    );
    OrderDetailResponse { detail, nas_status }
}

pub async fn get_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    let detail = state.db.get_order_detail(id, &auth.scope)?;
    Ok(Json(attach_nas_status(&state, detail)))
}

#[derive(Debug, Deserialize)]
pub struct BatchDraftRequest {
    pub dropzone_rel_paths: Vec<String>,
    #[serde(default)]
    pub common: DraftInput,
}

#[derive(Debug, Serialize)]
pub struct BatchDraftResponse {
    pub items: Vec<OrderDetailResponse>,
}

pub async fn create_batch_draft(
    State(state): State<AppState>,
    auth: AuthSession,
    Json(body): Json<BatchDraftRequest>,
) -> Result<(StatusCode, Json<BatchDraftResponse>), AppError> {
    auth.require_office()?;
    if body.dropzone_rel_paths.is_empty() || body.dropzone_rel_paths.len() > MAX_DROPZONE_BATCH {
        return Err(AppError::validation(format!(
            "dropzone_rel_paths must contain 1..={MAX_DROPZONE_BATCH} entries"
        )));
    }
    for raw in &body.dropzone_rel_paths {
        let parsed = RelativeSanXuatPath::parse_dropzone(raw)?;
        state.files.ensure_dropzone_ready(parsed.as_str())?;
    }
    let created = state.db.create_batch_drafts(
        &auth.username,
        &auth.display_name,
        &body.dropzone_rel_paths,
        &body.common,
    )?;
    for item in &created {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(item.order.id),
            target_username: item.order.performer_username.clone(),
            old_performer_username: None,
            session_id: None,
            file_version: Some(item.order.file_version),
            alert_kind: None,
        });
    }
    let items = created
        .into_iter()
        .map(|d| attach_nas_status(&state, d))
        .collect();
    Ok((StatusCode::CREATED, Json(BatchDraftResponse { items })))
}

#[derive(Debug, Deserialize)]
pub struct CreateManualOrderRequest {
    #[serde(flatten)]
    pub input: DraftInput,
    pub file_rel_path: Option<String>,
}

pub async fn create_manual_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Json(body): Json<CreateManualOrderRequest>,
) -> Result<(StatusCode, Json<OrderDetailResponse>), AppError> {
    auth.require_office()?;
    let created = state.db.create_manual_draft(
        &auth.username,
        &auth.display_name,
        &body.input,
        body.file_rel_path.as_deref(),
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(created.order.id),
        target_username: created.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(created.order.file_version),
        alert_kind: None,
    });
    Ok((
        StatusCode::CREATED,
        Json(attach_nas_status(&state, created)),
    ))
}

pub async fn duplicate_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
) -> Result<(StatusCode, Json<OrderDetailResponse>), AppError> {
    auth.require_office()?;
    let created = state
        .db
        .duplicate_order(id, &auth.username, &auth.display_name)?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(created.order.id),
        target_username: created.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(created.order.file_version),
        alert_kind: None,
    });
    Ok((
        StatusCode::CREATED,
        Json(attach_nas_status(&state, created)),
    ))
}

pub async fn patch_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<OrderPatchInput>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let result = state
        .db
        .patch_order(id, &auth.scope, &auth.display_name, &body)?;
    if result.detail.order.published_at.is_some() && result.print_spec_changed {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(id),
            target_username: result.detail.order.performer_username.clone(),
            old_performer_username: result.old_performer_username,
            session_id: None,
            file_version: Some(result.detail.order.file_version),
            alert_kind: None,
        });
    }
    Ok(Json(attach_nas_status(&state, result.detail)))
}

#[derive(Debug, Deserialize)]
pub struct PublishRequest {
    pub expected_revision: i64,
}

pub async fn publish_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<PublishRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let pre = state
        .db
        .validate_ready_for_publish(id, body.expected_revision)?;

    let detail = match pre.path_source_type {
        Some(PathSourceType::Dropzone) => {
            let dz_rel = pre
                .dropzone_rel_path
                .clone()
                .ok_or_else(|| AppError::validation("missing dropzone_rel_path on draft order"))?;
            state.files.ensure_dropzone_ready(&dz_rel)?;

            let _guard = state.files.transfer_lock.lock().await;
            let date_vn = vn_date_from_ms(now_ms());
            let orig_name = dz_rel.rsplit('/').next().unwrap_or(&dz_rel);
            let target_rel = build_safe_rel_path(&date_vn, &pre.code, 1, orig_name)?;

            state
                .files
                .backend
                .transfer_dropzone_to_sanxuat(&dz_rel, &target_rel)
                .await?;

            match state.db.commit_publish(
                id,
                body.expected_revision,
                &auth.username,
                &auth.display_name,
                &target_rel,
                Some(&dz_rel),
            ) {
                Ok(d) => d,
                Err(err) => {
                    let _ = state
                        .files
                        .backend
                        .move_sanxuat_to_recycle(&target_rel)
                        .await;
                    return Err(err);
                }
            }
        }
        Some(PathSourceType::Manual) => {
            let manual_rel = pre
                .file_rel_path
                .clone()
                .ok_or_else(|| AppError::validation("missing manual file_rel_path"))?;
            state.db.commit_publish(
                id,
                body.expected_revision,
                &auth.username,
                &auth.display_name,
                &manual_rel,
                None,
            )?
        }
        None => {
            return Err(AppError::validation("order has no attached file"));
        }
    };

    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(detail.order.id),
        target_username: detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(detail.order.file_version),
        alert_kind: None,
    });
    Ok(Json(attach_nas_status(&state, detail)))
}

#[derive(Debug, Deserialize)]
pub struct ReplaceFileRequest {
    pub expected_revision: i64,
    pub dropzone_rel_path: String,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
}

pub async fn replace_file(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<ReplaceFileRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let (pre, parsed_dz, rc, rt) = state.db.validate_ready_for_replace_file(
        id,
        body.expected_revision,
        auth.role_code,
        &body.dropzone_rel_path,
        body.reason_code,
        body.reason_text,
    )?;
    state.files.ensure_dropzone_ready(parsed_dz.as_str())?;

    let _guard = state.files.transfer_lock.lock().await;
    let next_ver = pre.file_version + 1;
    let date_vn = vn_date_from_ms(now_ms());
    let target_rel = build_safe_rel_path(&date_vn, &pre.code, next_ver, parsed_dz.file_name())?;

    state
        .files
        .backend
        .transfer_dropzone_to_sanxuat(parsed_dz.as_str(), &target_rel)
        .await?;

    let detail = match state.db.commit_replace_file(
        id,
        body.expected_revision,
        &auth.username,
        &auth.display_name,
        rc,
        rt.as_deref(),
        &target_rel,
        parsed_dz.as_str(),
    ) {
        Ok(d) => d,
        Err(err) => {
            let _ = state
                .files
                .backend
                .move_sanxuat_to_recycle(&target_rel)
                .await;
            return Err(err);
        }
    };

    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrderUrgentAlert,
        order_id: Some(detail.order.id),
        target_username: detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(detail.order.file_version),
        alert_kind: Some(AlertKind::FileReplaced),
    });
    Ok(Json(attach_nas_status(&state, detail)))
}

pub async fn change_printer(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<ChangePrinterInput>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let detail = state
        .db
        .change_printer(id, &auth.scope, &auth.display_name, &body, |rel| {
            state.files.exists_on_sanxuat(rel)
        })?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrderUrgentAlert,
        order_id: Some(detail.order.id),
        target_username: detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(detail.order.file_version),
        alert_kind: Some(AlertKind::PrinterChanged),
    });
    Ok(Json(attach_nas_status(&state, detail)))
}

#[derive(Debug, Deserialize)]
pub struct SeenRequest {
    pub expected_file_version: i32,
}

pub async fn mark_seen(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<SeenRequest>,
) -> Result<Json<SeenResult>, AppError> {
    let result = state
        .db
        .mark_seen(id, &auth.scope, body.expected_file_version)?;
    if result.newly_marked {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(id),
            target_username: Some(auth.username),
            old_performer_username: None,
            session_id: None,
            file_version: Some(result.file_version),
            alert_kind: None,
        });
    }
    Ok(Json(result))
}

#[derive(Debug, Deserialize)]
pub struct RevisionReasonRequest {
    pub expected_revision: i64,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
    #[serde(default)]
    pub client_op_id: Option<String>,
    #[serde(default)]
    pub expected_file_version: Option<i32>,
    #[serde(default)]
    pub client_completed_at_ms: Option<i64>,
}

pub async fn complete_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<RevisionReasonRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    let offline = match body.client_op_id {
        Some(raw_op_id) => {
            let expected_file_version = body.expected_file_version.ok_or_else(|| {
                AppError::validation("expected_file_version is required when client_op_id is set")
            })?;
            Some(OfflineCompleteMeta {
                client_op_id: raw_op_id,
                expected_file_version,
                client_completed_at_ms: body.client_completed_at_ms,
            })
        }
        None => None,
    };

    match state.db.complete_order_with_offline(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.reason_code,
        body.reason_text,
        offline,
    )? {
        CompleteOrderOutcome::Completed(detail) => {
            state.events.publish(ServerEvent {
                event_type: ServerEventType::OrdersChanged,
                order_id: Some(id),
                target_username: detail.order.performer_username.clone(),
                old_performer_username: None,
                session_id: None,
                file_version: Some(detail.order.file_version),
                alert_kind: None,
            });
            Ok(Json(attach_nas_status(&state, *detail)))
        }
        CompleteOrderOutcome::OfflineConflict {
            order_id,
            current_performer,
            submitting_operator,
            current_file_version,
            message,
        } => {
            state.events.publish(ServerEvent {
                event_type: ServerEventType::OrderUrgentAlert,
                order_id: Some(order_id),
                target_username: current_performer,
                old_performer_username: Some(submitting_operator),
                session_id: None,
                file_version: Some(current_file_version),
                alert_kind: Some(AlertKind::OfflineConflict),
            });
            Err(AppError::new(ErrorCode::OfflineCompleteConflict, message))
        }
    }
}

pub async fn reopen_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<RevisionReasonRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let detail = state.db.reopen_order(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.reason_code,
        body.reason_text,
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrderUrgentAlert,
        order_id: Some(id),
        target_username: detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(detail.order.file_version),
        alert_kind: Some(AlertKind::OrderReopened),
    });
    Ok(Json(attach_nas_status(&state, detail)))
}

pub async fn cancel_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<RevisionReasonRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let res = state.db.cancel_order(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.reason_code,
        body.reason_text,
    )?;
    for rel_path in &res.recycle_candidates {
        if let Err(err) = state.files.backend.move_sanxuat_to_recycle(rel_path).await {
            tracing::warn!(order_id = id, path = %rel_path, error = %err, "failed to move cancelled file to recycle");
        }
    }
    state.events.publish(ServerEvent {
        event_type: if res.was_published {
            ServerEventType::OrderUrgentAlert
        } else {
            ServerEventType::OrdersChanged
        },
        order_id: Some(id),
        target_username: res.detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(res.detail.order.file_version),
        alert_kind: if res.was_published {
            Some(AlertKind::OrderCancelled)
        } else {
            None
        },
    });
    Ok(Json(attach_nas_status(&state, res.detail)))
}

pub async fn soft_delete(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<RevisionReasonRequest>,
) -> Result<StatusCode, AppError> {
    auth.require_office()?;
    state.db.soft_delete_order(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.reason_code,
        body.reason_text,
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(id),
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
    });
    Ok(StatusCode::OK)
}

pub async fn delete_draft_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Query(params): Query<BTreeMap<String, String>>,
) -> Result<StatusCode, AppError> {
    auth.require_office()?;
    let expected_revision = params
        .get("expected_revision")
        .and_then(|raw| raw.trim().parse::<i64>().ok())
        .filter(|&rev| rev > 0)
        .ok_or_else(|| {
            AppError::validation(
                "expected_revision query parameter is required and must be a positive integer",
            )
        })?;
    state
        .db
        .delete_draft_order(id, &auth.scope, &auth.display_name, expected_revision)?;
    state.thumbs.evict_order_thumbnails(id);
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrderDeleted,
        order_id: Some(id),
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
    });
    Ok(StatusCode::OK)
}

#[derive(Debug, Default, Deserialize)]
pub struct MonthlyReportsQuery {
    pub year_month: Option<String>,
}

pub async fn get_monthly_reports(
    State(state): State<AppState>,
    auth: AuthSession,
    Query(query): Query<MonthlyReportsQuery>,
) -> Result<Json<MonthlyReportsView>, AppError> {
    auth.require_office()?;
    let ym = query
        .year_month
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| vn_year_month_from_ms(now_ms()));
    let view = state.db.get_monthly_reports(&ym)?;
    Ok(Json(view))
}

pub async fn finalize_monthly_report(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(year_month): Path<String>,
) -> Result<(StatusCode, Json<MonthlyReportDetail>), AppError> {
    auth.require_office()?;
    let detail =
        state
            .db
            .finalize_monthly_report(&year_month, &auth.username, &auth.display_name)?;
    Ok((StatusCode::CREATED, Json(detail)))
}

#[derive(Debug, Default, Deserialize)]
pub struct ExportXlsxRequest {
    #[serde(default)]
    pub filters: OrderListQuery,
    #[serde(default)]
    pub labels: ExportLabels,
}

pub async fn export_monthly_xlsx(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    body: Option<Json<ExportXlsxRequest>>,
) -> Result<Response, AppError> {
    auth.require_office()?;
    let req = body.map(|j| j.0).unwrap_or_default();
    let rows = state.db.get_monthly_report_export_rows(id)?;
    let guard = generate_xlsx_to_temp_file(&state.tmp_dir, &rows, &req.labels)?;
    stream_temp_xlsx_response(guard, &format!("printwork-report-{id}.xlsx")).await
}

pub async fn export_filtered_xlsx(
    State(state): State<AppState>,
    auth: AuthSession,
    body: Option<Json<ExportXlsxRequest>>,
) -> Result<Response, AppError> {
    auth.require_office()?;
    let req = body.map(|j| j.0).unwrap_or_default();
    let rows = state.db.query_export_rows(&auth.scope, &req.filters)?;
    let guard = generate_xlsx_to_temp_file(&state.tmp_dir, &rows, &req.labels)?;
    stream_temp_xlsx_response(guard, "printwork-export.xlsx").await
}

#[derive(Debug, Deserialize)]
pub struct DropzoneThumbQuery {
    pub rel_path: String,
    pub v: String,
    #[serde(default)]
    pub view: Option<String>,
}

#[derive(Debug, Deserialize)]
pub struct OrderThumbQuery {
    pub version: Option<i32>,
    pub v: String,
    #[serde(default)]
    pub view: Option<String>,
}

fn etag_matches(headers: &HeaderMap, key: &str) -> bool {
    let Some(raw) = headers
        .get(header::IF_NONE_MATCH)
        .and_then(|v| v.to_str().ok())
    else {
        return false;
    };
    raw.split(',').any(|part| {
        let trimmed = part.trim().trim_start_matches("W/").trim_matches('"');
        trimmed == key
    })
}

fn thumbnail_outcome_to_response(outcome: ThumbnailFetchOutcome) -> Response {
    match outcome {
        ThumbnailFetchOutcome::Hit { key, bytes } => {
            let mut resp = (
                StatusCode::OK,
                [
                    (header::CONTENT_TYPE, "image/jpeg".to_string()),
                    (header::CACHE_CONTROL, "private, no-cache".to_string()),
                    (header::ETAG, format!("\"{key}\"")),
                ],
                Body::from(bytes),
            )
                .into_response();
            resp.headers_mut()
                .insert(header::CONTENT_LENGTH, HeaderValue::from(0usize));
            // Body::from(bytes) sets content-length automatically when header omitted, so remove placeholder.
            resp.headers_mut().remove(header::CONTENT_LENGTH);
            resp
        }
        ThumbnailFetchOutcome::Pending { retry_after_secs } => {
            let mut resp = (StatusCode::ACCEPTED, Body::empty()).into_response();
            if let Ok(val) = HeaderValue::from_str(&retry_after_secs.max(1).to_string()) {
                resp.headers_mut().insert(header::RETRY_AFTER, val);
            }
            resp
        }
        ThumbnailFetchOutcome::Error {
            error,
            retry_after_secs,
        } => ThumbnailHttpResponse::new(error, retry_after_secs).into_response(),
    }
}

pub async fn get_dropzone_thumbnail(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Query(query): Query<DropzoneThumbQuery>,
) -> Response {
    if let Err(err) = auth.require_office() {
        return ThumbnailHttpResponse::new(err, None).into_response();
    }
    let parsed = match RelativeSanXuatPath::parse_dropzone(query.rel_path.trim()) {
        Ok(p) => p,
        Err(err) => return ThumbnailHttpResponse::new(err, None).into_response(),
    };
    let rel_path = parsed.as_str();
    let requested_key = query.v.trim();
    if requested_key.is_empty() {
        return ThumbnailHttpResponse::new(
            AppError::validation("v thumbnail key is required"),
            None,
        )
        .into_response();
    }

    if let Err(err) = state.files.ensure_dropzone_ready(rel_path) {
        if err.code == ErrorCode::FileWritingInProgress {
            return thumbnail_outcome_to_response(ThumbnailFetchOutcome::Pending {
                retry_after_secs: 2,
            });
        }
        return ThumbnailHttpResponse::new(err, None).into_response();
    }

    let gen_str = match inspect_source_generation(&state.dropzone_dir, rel_path) {
        Ok(Some(g)) => g,
        Ok(None) => {
            return ThumbnailHttpResponse::new(
                AppError::new(ErrorCode::FileMissingForOperation, "dropzone file missing"),
                None,
            )
            .into_response();
        }
        Err(err) => return ThumbnailHttpResponse::new(err, None).into_response(),
    };

    let current_key = dropzone_thumb_key(rel_path, &gen_str);
    if requested_key != current_key {
        return ThumbnailHttpResponse::new(
            AppError::new(
                ErrorCode::ThumbnailKeyChanged,
                "dropzone file generation changed",
            ),
            None,
        )
        .into_response();
    }

    if etag_matches(&headers, &current_key) {
        return (
            StatusCode::NOT_MODIFIED,
            [
                (header::ETAG, format!("\"{current_key}\"")),
                (header::CACHE_CONTROL, "private, no-cache".to_string()),
            ],
        )
            .into_response();
    }

    let size_bytes = state
        .dropzone_dir
        .join(rel_path)
        .metadata()
        .ok()
        .map(|m| m.len());
    let lane = select_decode_lane(rel_path, size_bytes);
    let view_detail = query.view.as_deref() == Some("detail");
    let outcome = state
        .thumbs
        .fetch_or_enqueue(ThumbnailFetchRequest {
            key: current_key,
            source: ThumbnailSource::Xuatfile,
            rel_path: rel_path.to_string(),
            generation: gen_str,
            source_root: state.dropzone_dir.clone(),
            lane,
            view_detail,
        })
        .await;
    thumbnail_outcome_to_response(outcome)
}

pub async fn get_order_thumbnail(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Path(id): Path<i64>,
    Query(query): Query<OrderThumbQuery>,
) -> Response {
    let detail = match state.db.get_order_detail(id, &auth.scope) {
        Ok(d) => d,
        Err(err) => return ThumbnailHttpResponse::new(err, None).into_response(),
    };
    if detail.order.deleted_at.is_some() {
        return ThumbnailHttpResponse::new(
            AppError::new(ErrorCode::OrderNotFound, "order not found"),
            None,
        )
        .into_response();
    }

    let requested_key = query.v.trim();
    if requested_key.is_empty() {
        return ThumbnailHttpResponse::new(
            AppError::validation("v thumbnail key is required"),
            None,
        )
        .into_response();
    }

    let target_version = query.version.unwrap_or(detail.order.file_version);
    if !auth.scope.is_office() && (detail.order.file_version < 1 || target_version < 1) {
        return ThumbnailHttpResponse::new(
            AppError::new(
                ErrorCode::ForbiddenRole,
                "operator cannot view unpublished draft",
            ),
            None,
        )
        .into_response();
    }

    let (source, source_root, rel_path, path_source_type) = if target_version == 0 {
        if detail.order.file_version != 0 {
            return ThumbnailHttpResponse::new(
                AppError::new(
                    ErrorCode::FileMissingForOperation,
                    "requested draft version not available",
                ),
                None,
            )
            .into_response();
        }
        match detail.order.path_source_type {
            Some(PathSourceType::Dropzone) => {
                let Some(rel) = detail.order.dropzone_rel_path.as_deref() else {
                    return ThumbnailHttpResponse::new(
                        AppError::new(
                            ErrorCode::FileMissingForOperation,
                            "draft dropzone file not attached",
                        ),
                        None,
                    )
                    .into_response();
                };
                if let Err(err) = state.files.ensure_dropzone_ready(rel) {
                    if err.code == ErrorCode::FileWritingInProgress {
                        return thumbnail_outcome_to_response(ThumbnailFetchOutcome::Pending {
                            retry_after_secs: 2,
                        });
                    }
                    return ThumbnailHttpResponse::new(err, None).into_response();
                }
                (
                    ThumbnailSource::Xuatfile,
                    state.dropzone_dir.clone(),
                    rel.to_string(),
                    PathSourceType::Dropzone,
                )
            }
            Some(PathSourceType::Manual) => {
                let Some(rel) = detail.order.file_rel_path.as_deref() else {
                    return ThumbnailHttpResponse::new(
                        AppError::new(
                            ErrorCode::FileMissingForOperation,
                            "draft manual file not attached",
                        ),
                        None,
                    )
                    .into_response();
                };
                (
                    ThumbnailSource::Sanxuat,
                    state.sanxuat_dir.clone(),
                    rel.to_string(),
                    PathSourceType::Manual,
                )
            }
            None => {
                return ThumbnailHttpResponse::new(
                    AppError::new(
                        ErrorCode::FileMissingForOperation,
                        "order has no attached file",
                    ),
                    None,
                )
                .into_response();
            }
        }
    } else {
        let Some(fv) = detail
            .file_versions
            .iter()
            .find(|v| v.version_no == target_version)
        else {
            return ThumbnailHttpResponse::new(
                AppError::new(
                    ErrorCode::FileMissingForOperation,
                    "requested file version not found",
                ),
                None,
            )
            .into_response();
        };
        (
            ThumbnailSource::Sanxuat,
            state.sanxuat_dir.clone(),
            fv.file_rel_path.clone(),
            fv.path_source_type,
        )
    };

    let gen_str = match inspect_source_generation(&source_root, &rel_path) {
        Ok(Some(g)) => g,
        Ok(None) => {
            return ThumbnailHttpResponse::new(
                AppError::new(ErrorCode::FileMissingForOperation, "source file missing"),
                None,
            )
            .into_response();
        }
        Err(err) => return ThumbnailHttpResponse::new(err, None).into_response(),
    };

    let current_key = if target_version == 0 {
        match path_source_type {
            PathSourceType::Dropzone => dropzone_thumb_key(&rel_path, &gen_str),
            PathSourceType::Manual => draft_manual_thumb_key(id, &rel_path, &gen_str),
        }
    } else {
        match path_source_type {
            PathSourceType::Manual => {
                published_manual_thumb_key(id, target_version, &rel_path, &gen_str)
            }
            PathSourceType::Dropzone => published_dropzone_thumb_key(id, target_version, &rel_path),
        }
    };

    if requested_key != current_key {
        return ThumbnailHttpResponse::new(
            AppError::new(
                ErrorCode::ThumbnailKeyChanged,
                "order file generation changed",
            ),
            None,
        )
        .into_response();
    }

    if etag_matches(&headers, &current_key) {
        return (
            StatusCode::NOT_MODIFIED,
            [
                (header::ETAG, format!("\"{current_key}\"")),
                (header::CACHE_CONTROL, "private, no-cache".to_string()),
            ],
        )
            .into_response();
    }

    let size_bytes = source_root.join(&rel_path).metadata().ok().map(|m| m.len());
    let lane = select_decode_lane(&rel_path, size_bytes);
    let view_detail = query.view.as_deref() == Some("detail");
    let outcome = state
        .thumbs
        .fetch_or_enqueue(ThumbnailFetchRequest {
            key: current_key,
            source,
            rel_path,
            generation: gen_str,
            source_root,
            lane,
            view_detail,
        })
        .await;
    thumbnail_outcome_to_response(outcome)
}
