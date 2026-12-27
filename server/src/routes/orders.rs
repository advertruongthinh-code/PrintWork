//! Dropzone, order lifecycle, monthly reports, and XLSX export routes.

use std::collections::{BTreeMap, HashSet};
use std::time::{Duration, Instant};

use axum::Json;
use axum::body::{Body, Bytes};
use axum::extract::{Path, Query, State};
use axum::http::{HeaderMap, HeaderValue, StatusCode, header};
use axum::response::{IntoResponse, Response};
use serde::{Deserialize, Serialize};
use unicode_normalization::UnicodeNormalization;
use uuid::Uuid;

use crate::auth::sha256_hex;
use crate::db::{
    BatchCompleteItem, BatchDuplicateItem, BatchOrderFailed, BatchOrderResponse,
    BatchOrderSucceeded, BatchPatchFieldsInput, BatchRevisionItem, ChangePrinterInput,
    CompleteOrderOutcome, DraftInput, MonthlyReportDetail, MonthlyReportsView, OfflineCompleteMeta,
    OrderAlertEventRecord, OrderDetailRecord, OrderListQuery, OrderPatchInput, OrderRecord,
    SeenResult,
};
use crate::domain::{
    ActorScope, MutationOrigin, NetworkZone, PathSourceType, ReasonCode, RelativeSanXuatPath,
    build_safe_rel_path, now_ms, vn_date_from_ms, vn_year_month_from_ms,
};
use crate::error::{AppError, ErrorCode, ThumbnailHttpResponse};
use crate::events::{AlertKind, ServerEvent, ServerEventType};
use crate::files::{DropzoneFileItem, DropzoneFileState, inspect_file_identity};
use crate::nas_probe::DualNasStatus;
use crate::reports::{
    ExportLabels, ExportLayout, ExportMode, SortLevel, generate_xlsx_to_temp_file,
    stream_temp_xlsx_response,
};
use crate::routes::deliveries::{
    DeliveryView, DeviceDelivery, catch_up_deliveries, device_deliveries,
    publish_office_delivery_changed,
};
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

fn is_manager_scope(scope: &ActorScope) -> bool {
    matches!(scope, ActorScope::Manager(_))
}

fn strip_order_for_scope(order: &mut OrderRecord, scope: &ActorScope) {
    if !is_manager_scope(scope) {
        order.last_network_zone = None;
    }
}

fn strip_detail_for_scope(detail: &mut OrderDetailRecord, scope: &ActorScope) {
    if !is_manager_scope(scope) {
        detail.order.last_network_zone = None;
        for fv in &mut detail.file_versions {
            fv.network_zone = None;
        }
        for ev in &mut detail.events {
            ev.network_zone = None;
        }
    }
}

fn strip_batch_for_scope(resp: &mut BatchOrderResponse, scope: &ActorScope) {
    if !is_manager_scope(scope) {
        for s in &mut resp.succeeded {
            s.last_network_zone = None;
        }
    }
}

fn strip_monthly_reports_for_scope(view: &mut MonthlyReportsView, scope: &ActorScope) {
    if !is_manager_scope(scope) {
        for r in &mut view.reports {
            r.network_zone = None;
        }
        for item in &mut view.live_items {
            item.last_network_zone = None;
        }
    }
}

fn strip_monthly_report_detail_for_scope(detail: &mut MonthlyReportDetail, scope: &ActorScope) {
    if !is_manager_scope(scope) {
        detail.report.network_zone = None;
        for item in &mut detail.items {
            item.last_network_zone = None;
        }
    }
}

fn publish_office_dropzone_changed(state: &AppState, zone: NetworkZone) {
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: None,
        order_ids: None,
        event_id: None,
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
        network_zone: Some(zone),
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
        state.db.add_dropzone_items(
            &valid_paths,
            &auth.username,
            &auth.display_name,
            auth.id,
            auth.network_zone,
        )?
    };
    if !added.is_empty() {
        publish_office_dropzone_changed(&state, auth.network_zone);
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
        state
            .db
            .remove_dropzone_items(&normalized, &auth.username, auth.id, auth.network_zone)?
    };
    if !removed.is_empty() {
        publish_office_dropzone_changed(&state, auth.network_zone);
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
    #[serde(flatten)]
    pub delivery: DeliveryView,
    pub nas_status: DualNasStatus,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub file_generation: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct OrderListResponse {
    pub items: Vec<OrderListItemResponse>,
    pub next_cursor: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub alert_events: Option<Vec<OrderAlertEventRecord>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub alert_cursor: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub alert_has_more: Option<bool>,
}

fn attach_order_file_metadata(state: &AppState, order: &mut OrderRecord) -> Option<String> {
    if order.deleted_at.is_none()
        && order.file_version > 0
        && order.path_source_type == Some(PathSourceType::Manual)
    {
        let rel = order.file_rel_path.as_deref()?;
        let generation = inspect_source_generation(&state.sanxuat_dir, rel)
            .ok()
            .flatten();
        order.thumb_key = generation
            .as_ref()
            .map(|source| published_manual_thumb_key(order.id, order.file_version, rel, source));
        return generation;
    }
    order.thumb_key = compute_order_thumb_key(state, order);
    None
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
    inspect_source_generation(&state.sanxuat_dir, rel)
        .ok()
        .flatten()?;
    Some(published_dropzone_thumb_key(
        order.id,
        order.file_version,
        rel,
    ))
}

pub async fn list_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    Query(query): Query<OrderListQuery>,
) -> Result<Json<OrderListResponse>, AppError> {
    let catchup = match (query.alert_after_event_id, query.alert_through_event_id) {
        (Some(after_id), Some(through_id)) => Some(state.db.list_alert_catchup_events(
            &auth.scope,
            after_id,
            through_id,
            100,
        )?),
        (None, None) => None,
        _ => {
            return Err(AppError::validation(
                "alert_after_event_id and alert_through_event_id must be provided together",
            ));
        }
    };
    catch_up_deliveries(&state, &auth)?;
    let page = state.db.list_orders(&auth.scope, &query)?;
    Ok(Json(OrderListResponse {
        items: order_list_items(&state, &auth, page.items),
        next_cursor: page.next_cursor,
        alert_events: catchup.as_ref().map(|c| c.events.clone()),
        alert_cursor: catchup.as_ref().and_then(|c| c.alert_cursor),
        alert_has_more: catchup.as_ref().map(|c| c.has_more),
    }))
}

#[derive(Debug, Deserialize)]
pub struct OrderStatisticsQuery {
    from: String,
    through: String,
    limit: Option<i64>,
    cursor: Option<String>,
}

pub async fn list_order_statistics(
    State(state): State<AppState>,
    auth: AuthSession,
    Query(query): Query<OrderStatisticsQuery>,
) -> Result<Json<OrderListResponse>, AppError> {
    auth.require_office()?;
    let page = state.db.list_order_statistics(
        &auth.scope,
        &query.from,
        &query.through,
        query.limit,
        query.cursor,
    )?;
    Ok(Json(OrderListResponse {
        items: order_list_items(&state, &auth, page.items),
        next_cursor: page.next_cursor,
        alert_events: None,
        alert_cursor: None,
        alert_has_more: None,
    }))
}

fn order_list_items(
    state: &AppState,
    auth: &AuthSession,
    orders: Vec<OrderRecord>,
) -> Vec<OrderListItemResponse> {
    orders
        .into_iter()
        .map(|mut order| {
            let file_generation = attach_order_file_metadata(state, &mut order);
            strip_order_for_scope(&mut order, &auth.scope);
            let nas_status =
                state
                    .nas_probe
                    .get_for_order(order.id, order.published_at, order.path_source_type);
            OrderListItemResponse {
                delivery: DeliveryView::new(&order, auth),
                order,
                nas_status,
                file_generation,
            }
        })
        .collect()
}

#[derive(Debug, Serialize)]
pub struct OrderDetailResponse {
    #[serde(flatten)]
    pub detail: OrderDetailRecord,
    #[serde(flatten)]
    pub delivery: DeliveryView,
    pub deliveries: Vec<DeviceDelivery>,
    pub nas_status: DualNasStatus,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub file_generation: Option<String>,
}

fn attach_nas_status(
    state: &AppState,
    auth: &AuthSession,
    mut detail: OrderDetailRecord,
) -> OrderDetailResponse {
    let file_generation = attach_order_file_metadata(state, &mut detail.order);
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
    OrderDetailResponse {
        delivery: DeliveryView::new(&detail.order, auth),
        deliveries: device_deliveries(&detail.order, &auth.scope),
        detail,
        nas_status,
        file_generation,
    }
}

pub async fn get_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    catch_up_deliveries(&state, &auth)?;
    let mut detail = state.db.get_order_detail(id, &auth.scope)?;
    strip_detail_for_scope(&mut detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, detail)))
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
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    for item in &created {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(item.order.id),
            order_ids: None,
            event_id: None,
            target_username: item.order.performer_username.clone(),
            old_performer_username: None,
            session_id: None,
            file_version: Some(item.order.file_version),
            alert_kind: None,
            network_zone: Some(auth.network_zone),
        });
    }
    let items = created
        .into_iter()
        .map(|mut d| {
            strip_detail_for_scope(&mut d, &auth.scope);
            attach_nas_status(&state, &auth, d)
        })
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
    let mut created = state.db.create_manual_draft(
        &auth.username,
        &auth.display_name,
        &body.input,
        body.file_rel_path.as_deref(),
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(created.order.id),
        order_ids: None,
        event_id: None,
        target_username: created.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(created.order.file_version),
        alert_kind: None,
        network_zone: Some(auth.network_zone),
    });
    strip_detail_for_scope(&mut created, &auth.scope);
    Ok((
        StatusCode::CREATED,
        Json(attach_nas_status(&state, &auth, created)),
    ))
}

pub async fn duplicate_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
) -> Result<(StatusCode, Json<OrderDetailResponse>), AppError> {
    auth.require_office()?;
    let mut created = state.db.duplicate_order(
        id,
        &auth.username,
        &auth.display_name,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(created.order.id),
        order_ids: None,
        event_id: None,
        target_username: created.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(created.order.file_version),
        alert_kind: None,
        network_zone: Some(auth.network_zone),
    });
    strip_detail_for_scope(&mut created, &auth.scope);
    Ok((
        StatusCode::CREATED,
        Json(attach_nas_status(&state, &auth, created)),
    ))
}

pub async fn patch_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<OrderPatchInput>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let mut result = state.db.patch_order(
        id,
        &auth.scope,
        &auth.display_name,
        &body,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    if result.detail.order.published_at.is_some() && result.published_data_changed {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(id),
            order_ids: None,
            event_id: None,
            target_username: result.detail.order.performer_username.clone(),
            old_performer_username: result.old_performer_username,
            session_id: None,
            file_version: Some(result.detail.order.file_version),
            alert_kind: None,
            network_zone: Some(auth.network_zone),
        });
    }
    strip_detail_for_scope(&mut result.detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, result.detail)))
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
    let state_cl = state.clone();
    let auth_cl = auth.clone();
    let expected_revision = body.expected_revision;
    let mut detail = tokio::spawn(async move {
        let _guard = state_cl.files.transfer_lock.lock().await;
        let pre = state_cl
            .db
            .validate_ready_for_publish(id, expected_revision)?;
        let origin = MutationOrigin::new(auth_cl.id, auth_cl.network_zone);

        let detail = match pre.path_source_type {
            Some(PathSourceType::Dropzone) => {
                let dz_rel = pre.dropzone_rel_path.clone().ok_or_else(|| {
                    AppError::validation("missing dropzone_rel_path on draft order")
                })?;
                state_cl.files.ensure_dropzone_ready(&dz_rel)?;

                let date_vn = vn_date_from_ms(now_ms());
                let orig_name = dz_rel.rsplit('/').next().unwrap_or(&dz_rel);
                let target_rel = build_safe_rel_path(&date_vn, &pre.code, 1, orig_name)?;

                let intent_id_slot = std::sync::Arc::new(std::sync::Mutex::new(None::<i64>));
                let intent_id_capture = std::sync::Arc::clone(&intent_id_slot);
                let db_for_intent = state_cl.db.clone();
                let target_rel_for_intent = target_rel.clone();
                if let Err(err) = state_cl
                    .files
                    .backend
                    .transfer_dropzone_with_intent(
                        &dz_rel,
                        &target_rel,
                        Box::new(move |staging_ident| {
                            let row_id = db_for_intent.enqueue_pending_recycle(
                                id,
                                &target_rel_for_intent,
                                "publish_intent",
                                staging_ident.as_deref(),
                            )?;
                            if let Ok(mut slot) = intent_id_capture.lock() {
                                *slot = Some(row_id);
                            }
                            Ok(())
                        }),
                    )
                    .await
                {
                    let recorded_intent = intent_id_slot.lock().ok().and_then(|g| *g);
                    handle_transfer_error(&state_cl, recorded_intent, &target_rel, &err);
                    return Err(err);
                }

                let recorded_intent = intent_id_slot.lock().ok().and_then(|g| *g);
                let source_identity = inspect_file_identity(&state_cl.sanxuat_dir, &target_rel)
                    .ok()
                    .flatten();

                #[cfg(feature = "test-hooks")]
                if let Some(ref hooks) = state_cl.test_hooks
                    && let Err((kind, err)) = hooks
                        .hit(crate::role_mapping::test_hooks::HookPoint::BeforeCommit)
                        .await
                {
                    if kind == crate::role_mapping::test_hooks::HookFaultKind::Fail {
                        rollback_uncommitted_publish(
                            &state_cl,
                            id,
                            recorded_intent,
                            &target_rel,
                            source_identity.as_deref(),
                        )
                        .await;
                    }
                    return Err(err);
                }

                match state_cl.db.commit_publish_with_identity(
                    id,
                    expected_revision,
                    &auth_cl.username,
                    &auth_cl.display_name,
                    &target_rel,
                    Some(&dz_rel),
                    source_identity.as_deref(),
                    origin,
                ) {
                    Ok(d) => d,
                    Err(err) => {
                        rollback_uncommitted_publish(
                            &state_cl,
                            id,
                            recorded_intent,
                            &target_rel,
                            source_identity.as_deref(),
                        )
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
                state_cl.db.commit_publish_with_identity(
                    id,
                    expected_revision,
                    &auth_cl.username,
                    &auth_cl.display_name,
                    &manual_rel,
                    None,
                    None,
                    origin,
                )?
            }
            None => {
                return Err(AppError::validation("order has no attached file"));
            }
        };

        state_cl.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(detail.order.id),
            order_ids: None,
            event_id: None,
            target_username: detail.order.performer_username.clone(),
            old_performer_username: None,
            session_id: None,
            file_version: Some(detail.order.file_version),
            alert_kind: None,
            network_zone: Some(auth_cl.network_zone),
        });
        Ok::<_, AppError>(detail)
    })
    .await
    .map_err(|e| AppError::internal(format!("publish task failed: {e}")))??;

    strip_detail_for_scope(&mut detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, detail)))
}

fn handle_transfer_error(
    state: &AppState,
    intent_id: Option<i64>,
    target_rel: &str,
    err: &AppError,
) {
    let Some(iid) = intent_id else {
        return;
    };
    let ambiguous = crate::files::is_ambiguous_rename(err)
        || inspect_file_identity(&state.sanxuat_dir, target_rel)
            .map_or(true, |ident| ident.is_some());
    if ambiguous {
        let reason = format!("ambiguous_rename: {}", err.message);
        let _ = state.db.set_pending_recycle_hold_reason(iid, &reason);
        tracing::warn!(
            pending_id = iid,
            path = %target_rel,
            error = %err,
            "ambiguous SMB rename outcome; holding publish_intent for manager review"
        );
    } else {
        let _ = state.db.delete_pending_recycle_path(iid);
    }
}

async fn rollback_uncommitted_publish(
    state: &AppState,
    order_id: i64,
    intent_id: Option<i64>,
    target_rel: &str,
    source_identity: Option<&str>,
) {
    if state
        .files
        .backend
        .move_sanxuat_to_recycle(target_rel)
        .await
        .is_ok()
    {
        if let Some(iid) = intent_id {
            let _ = state.db.delete_pending_recycle_path(iid);
        }
    } else if intent_id.is_none() {
        let _ = state.db.enqueue_pending_recycle(
            order_id,
            target_rel,
            "publish_intent",
            source_identity,
        );
    }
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
    let state_cl = state.clone();
    let auth_cl = auth.clone();
    let mut detail = tokio::spawn(async move {
        let _guard = state_cl.files.transfer_lock.lock().await;
        let (pre, parsed_dz, rc, rt) = state_cl.db.validate_ready_for_replace_file(
            id,
            body.expected_revision,
            auth_cl.role_code,
            &body.dropzone_rel_path,
            body.reason_code,
            body.reason_text,
        )?;
        state_cl.files.ensure_dropzone_ready(parsed_dz.as_str())?;

        let next_ver = pre.file_version + 1;
        let date_vn = vn_date_from_ms(now_ms());
        let target_rel = build_safe_rel_path(&date_vn, &pre.code, next_ver, parsed_dz.file_name())?;

        let intent_id_slot = std::sync::Arc::new(std::sync::Mutex::new(None::<i64>));
        let intent_id_capture = std::sync::Arc::clone(&intent_id_slot);
        let db_for_intent = state_cl.db.clone();
        let target_rel_for_intent = target_rel.clone();
        if let Err(err) = state_cl
            .files
            .backend
            .transfer_dropzone_with_intent(
                parsed_dz.as_str(),
                &target_rel,
                Box::new(move |staging_ident| {
                    let row_id = db_for_intent.enqueue_pending_recycle(
                        id,
                        &target_rel_for_intent,
                        "publish_intent",
                        staging_ident.as_deref(),
                    )?;
                    if let Ok(mut slot) = intent_id_capture.lock() {
                        *slot = Some(row_id);
                    }
                    Ok(())
                }),
            )
            .await
        {
            let recorded_intent = intent_id_slot.lock().ok().and_then(|g| *g);
            handle_transfer_error(&state_cl, recorded_intent, &target_rel, &err);
            return Err(err);
        }

        let recorded_intent = intent_id_slot.lock().ok().and_then(|g| *g);
        let source_identity = inspect_file_identity(&state_cl.sanxuat_dir, &target_rel)
            .ok()
            .flatten();

        #[cfg(feature = "test-hooks")]
        if let Some(ref hooks) = state_cl.test_hooks
            && let Err((kind, err)) = hooks
                .hit(crate::role_mapping::test_hooks::HookPoint::BeforeCommit)
                .await
        {
            if kind == crate::role_mapping::test_hooks::HookFaultKind::Fail {
                rollback_uncommitted_publish(
                    &state_cl,
                    id,
                    recorded_intent,
                    &target_rel,
                    source_identity.as_deref(),
                )
                .await;
            }
            return Err(err);
        }

        let detail = match state_cl.db.commit_replace_file_with_identity(
            id,
            body.expected_revision,
            &auth_cl.username,
            &auth_cl.display_name,
            rc,
            rt.as_deref(),
            &target_rel,
            parsed_dz.as_str(),
            source_identity.as_deref(),
            MutationOrigin::new(auth_cl.id, auth_cl.network_zone),
        ) {
            Ok(d) => d,
            Err(err) => {
                rollback_uncommitted_publish(
                    &state_cl,
                    id,
                    recorded_intent,
                    &target_rel,
                    source_identity.as_deref(),
                )
                .await;
                return Err(err);
            }
        };

        state_cl.events.publish(ServerEvent {
            event_type: ServerEventType::OrderUrgentAlert,
            order_id: Some(detail.order.id),
            order_ids: None,
            event_id: detail.events.last().map(|e| e.id),
            target_username: detail.order.performer_username.clone(),
            old_performer_username: None,
            session_id: None,
            file_version: Some(detail.order.file_version),
            alert_kind: Some(AlertKind::FileReplaced),
            network_zone: Some(auth_cl.network_zone),
        });
        Ok::<_, AppError>(detail)
    })
    .await
    .map_err(|e| AppError::internal(format!("replace-file task failed: {e}")))??;

    strip_detail_for_scope(&mut detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, detail)))
}

pub async fn change_printer(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<ChangePrinterInput>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let mut detail = state.db.change_printer(
        id,
        &auth.scope,
        &auth.display_name,
        &body,
        MutationOrigin::new(auth.id, auth.network_zone),
        |rel| state.files.exists_on_sanxuat(rel),
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrderUrgentAlert,
        order_id: Some(detail.order.id),
        order_ids: None,
        event_id: detail.events.last().map(|e| e.id),
        target_username: detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(detail.order.file_version),
        alert_kind: Some(AlertKind::PrinterChanged),
        network_zone: Some(auth.network_zone),
    });
    strip_detail_for_scope(&mut detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, detail)))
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
    let result = state.db.mark_seen(
        id,
        &auth.scope,
        body.expected_file_version,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    if result.newly_marked {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(id),
            order_ids: None,
            event_id: None,
            target_username: Some(auth.username),
            old_performer_username: None,
            session_id: None,
            file_version: Some(result.file_version),
            alert_kind: None,
            network_zone: Some(auth.network_zone),
        });
    } else if result.device_marked {
        publish_office_delivery_changed(&state, vec![id], auth.network_zone);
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
    /// Soft delete only: also take a published order that is not cancelled, and cancel it first.
    #[serde(default)]
    pub cancel_first: bool,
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
        MutationOrigin::new(auth.id, auth.network_zone),
    )? {
        CompleteOrderOutcome::Completed(mut detail) => {
            state.events.publish(ServerEvent {
                event_type: ServerEventType::OrdersChanged,
                order_id: Some(id),
                order_ids: None,
                event_id: None,
                target_username: detail.order.performer_username.clone(),
                old_performer_username: None,
                session_id: None,
                file_version: Some(detail.order.file_version),
                alert_kind: None,
                network_zone: Some(auth.network_zone),
            });
            strip_detail_for_scope(&mut detail, &auth.scope);
            Ok(Json(attach_nas_status(&state, &auth, *detail)))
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
                order_ids: None,
                event_id: state.db.latest_order_event_id().ok(),
                target_username: current_performer,
                old_performer_username: Some(submitting_operator),
                session_id: None,
                file_version: Some(current_file_version),
                alert_kind: Some(AlertKind::OfflineConflict),
                network_zone: Some(auth.network_zone),
            });
            Err(AppError::new(ErrorCode::OfflineCompleteConflict, message))
        }
    }
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct EditDoneAtRequest {
    pub expected_revision: i64,
    pub done_at: i64,
    pub reason_text: Option<String>,
}

pub async fn edit_done_at(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<EditDoneAtRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let mut detail = state.db.edit_done_at(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.done_at,
        body.reason_text,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(id),
        order_ids: None,
        event_id: detail.events.last().map(|event| event.id),
        target_username: detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(detail.order.file_version),
        alert_kind: None,
        network_zone: Some(auth.network_zone),
    });
    strip_detail_for_scope(&mut detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, detail)))
}

pub async fn reopen_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<RevisionReasonRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let mut detail = state.db.reopen_order(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.reason_code,
        body.reason_text,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrderUrgentAlert,
        order_id: Some(id),
        order_ids: None,
        event_id: detail.events.last().map(|e| e.id),
        target_username: detail.order.performer_username.clone(),
        old_performer_username: None,
        session_id: None,
        file_version: Some(detail.order.file_version),
        alert_kind: Some(AlertKind::OrderReopened),
        network_zone: Some(auth.network_zone),
    });
    strip_detail_for_scope(&mut detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, detail)))
}

pub async fn cancel_order(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<RevisionReasonRequest>,
) -> Result<Json<OrderDetailResponse>, AppError> {
    auth.require_office()?;
    let mut res = state.db.cancel_order(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.reason_code,
        body.reason_text,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    let cancelled = std::slice::from_ref(&res.cancelled);
    publish_cancelled_alerts(&state, cancelled, auth.network_zone);
    if !res.cancelled.was_published {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(id),
            order_ids: None,
            event_id: None,
            target_username: res.cancelled.performer_username.clone(),
            old_performer_username: None,
            session_id: None,
            file_version: Some(res.cancelled.file_version),
            alert_kind: None,
            network_zone: Some(auth.network_zone),
        });
    }
    recycle_released_files(&state, cancelled).await;
    strip_detail_for_scope(&mut res.detail, &auth.scope);
    Ok(Json(attach_nas_status(&state, &auth, res.detail)))
}

pub async fn soft_delete(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    Json(body): Json<RevisionReasonRequest>,
) -> Result<StatusCode, AppError> {
    auth.require_office()?;
    let deleted = state.db.soft_delete_order(
        id,
        &auth.scope,
        &auth.display_name,
        body.expected_revision,
        body.reason_code,
        body.reason_text,
        body.cancel_first,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    let deleted = std::slice::from_ref(&deleted);
    warn_soft_deleted(&auth, deleted);
    publish_cancelled_alerts(&state, deleted, auth.network_zone);
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: Some(id),
        order_ids: None,
        event_id: None,
        // As in a batch, the performer reloads too, except for a draft they never saw.
        target_username: deleted
            .iter()
            .find(|s| s.was_published)
            .and_then(|s| s.performer_username.clone()),
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
        network_zone: Some(auth.network_zone),
    });
    recycle_released_files(&state, deleted).await;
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
    state.db.delete_draft_order(
        id,
        &auth.scope,
        &auth.display_name,
        expected_revision,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    state.thumbs.evict_order_thumbnails(id);
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrderDeleted,
        order_id: Some(id),
        order_ids: None,
        event_id: None,
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
        network_zone: Some(auth.network_zone),
    });
    Ok(StatusCode::OK)
}

const MAX_ORDER_BATCH_ITEMS: usize = 50;
const PUBLISH_BATCH_WINDOW: Duration = Duration::from_secs(90);

fn validate_batch_ids<T>(items: &[T], get_id: impl Fn(&T) -> i64) -> Result<(), AppError> {
    if items.is_empty() || items.len() > MAX_ORDER_BATCH_ITEMS {
        return Err(AppError::validation(format!(
            "items must contain 1..={MAX_ORDER_BATCH_ITEMS} entries"
        )));
    }
    let mut seen = HashSet::with_capacity(items.len());
    for item in items {
        if !seen.insert(get_id(item)) {
            return Err(AppError::validation("duplicate order id in batch"));
        }
    }
    Ok(())
}

/// Makes a mass deletion by a stolen session visible in the server log.
fn warn_soft_deleted(auth: &AuthSession, orders: &[BatchOrderSucceeded]) {
    tracing::warn!(
        actor = %auth.username,
        session_id = auth.id,
        order_count = orders.len(),
        network_zone = auth.network_zone.as_str(),
        "orders soft-deleted"
    );
}

/// Recycles the files that a cancel released. It can wait long for a running transfer, and a caller
/// that hangs up drops the handler here, so publish every event first. The hourly pass makes up for it.
async fn recycle_released_files(state: &AppState, orders: &[BatchOrderSucceeded]) {
    if orders.iter().any(|s| !s.recycle_candidates.is_empty()) {
        let _ = crate::files::run_pending_recycle_pass(&state.db, &state.files, &state.sanxuat_dir)
            .await;
    }
}

/// After a cancel, or a delete that cancelled first: alerts the performer of each published order.
/// Orders cancelled earlier carry no `event_id` and stay silent.
fn publish_cancelled_alerts(state: &AppState, orders: &[BatchOrderSucceeded], zone: NetworkZone) {
    for s in orders {
        if !s.was_published || s.event_id.is_none() {
            continue;
        }
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrderUrgentAlert,
            order_id: Some(s.id),
            order_ids: None,
            event_id: s.event_id,
            target_username: s.performer_username.clone(),
            old_performer_username: None,
            session_id: None,
            file_version: Some(s.file_version),
            alert_kind: Some(AlertKind::OrderCancelled),
            network_zone: Some(zone),
        });
    }
}

fn publish_batch_orders_changed(
    state: &AppState,
    succeeded: &[BatchOrderSucceeded],
    zone: NetworkZone,
) {
    if succeeded.is_empty() {
        return;
    }
    let office_ids: Vec<i64> = succeeded.iter().map(|s| s.id).collect();
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: None,
        order_ids: Some(office_ids),
        event_id: None,
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
        network_zone: Some(zone),
    });
    let mut notified_performers = HashSet::new();
    for s in succeeded {
        if !s.was_published {
            continue;
        }
        if let Some(ref p) = s.performer_username
            && notified_performers.insert(p.clone())
        {
            state.events.publish(ServerEvent {
                event_type: ServerEventType::OrdersChanged,
                order_id: None,
                order_ids: None,
                event_id: None,
                target_username: Some(p.clone()),
                old_performer_username: None,
                session_id: None,
                file_version: None,
                alert_kind: None,
                network_zone: Some(zone),
            });
        }
        if let Some(ref old_p) = s.old_performer_username
            && Some(old_p) != s.performer_username.as_ref()
            && notified_performers.insert(old_p.clone())
        {
            state.events.publish(ServerEvent {
                event_type: ServerEventType::OrdersChanged,
                order_id: None,
                order_ids: None,
                event_id: None,
                target_username: Some(old_p.clone()),
                old_performer_username: None,
                session_id: None,
                file_version: None,
                alert_kind: None,
                network_zone: Some(zone),
            });
        }
    }
}

fn build_route_batch_failed(
    state: &AppState,
    actor: &crate::domain::ActorScope,
    id: i64,
    err: AppError,
) -> BatchOrderFailed {
    let conflict =
        state
            .db
            .get_order_for_scope(id, actor)
            .ok()
            .map(|cur| crate::db::BatchConflictInfo {
                current_revision: Some(cur.revision),
                current_file_version: Some(cur.file_version),
                current_status: Some(cur.status),
            });
    BatchOrderFailed {
        id,
        code: None,
        status_code: err.code.http_status().as_u16(),
        error_code: err.code,
        message: err.message,
        client_op_id: None,
        conflict,
        event_id: None,
        emit_offline_conflict_alert: false,
        performer_username: None,
        current_file_version: None,
    }
}

#[derive(Debug, Deserialize)]
pub struct BatchRevisionItemsRequest {
    pub items: Vec<BatchRevisionItem>,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
    /// Soft delete only, see `RevisionReasonRequest::cancel_first`.
    #[serde(default)]
    pub cancel_first: bool,
}

#[derive(Debug, Deserialize)]
pub struct BatchCompleteItemsRequest {
    pub items: Vec<BatchCompleteItem>,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
}

#[derive(Debug, Deserialize)]
pub struct BatchDuplicateItemsRequest {
    pub batch_op_id: String,
    pub received_date: Option<String>,
    pub items: Vec<BatchDuplicateItem>,
}

#[derive(Debug, Deserialize)]
pub struct BatchChangePrinterRequest {
    pub printer_id: i64,
    pub items: Vec<BatchRevisionItem>,
    pub reason_code: Option<ReasonCode>,
    pub reason_text: Option<String>,
}

#[derive(Debug, Deserialize)]
pub struct BatchPatchFieldsRequest {
    pub items: Vec<BatchRevisionItem>,
    #[serde(flatten)]
    pub fields: BatchPatchFieldsInput,
}

pub async fn batch_publish_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchRevisionItemsRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;

    let started = Instant::now();
    let mut succeeded = Vec::new();
    let mut failed = Vec::new();
    let mut unprocessed = Vec::new();

    let origin = MutationOrigin::new(auth.id, auth.network_zone);
    for (idx, item) in body.items.iter().enumerate() {
        if started.elapsed() >= PUBLISH_BATCH_WINDOW {
            unprocessed.extend(body.items[idx..].iter().map(|i| i.id));
            break;
        }
        let state_cl = state.clone();
        let actor_username = auth.username.clone();
        let actor_display = auth.display_name.clone();
        let item_id = item.id;
        let expected_rev = item.expected_revision;
        let spawn_res = tokio::spawn(async move {
            let _guard = state_cl.files.transfer_lock.lock().await;
            if started.elapsed() >= PUBLISH_BATCH_WINDOW {
                return Ok(None);
            }
            let pre = state_cl
                .db
                .validate_ready_for_publish(item_id, expected_rev)?;
            match pre.path_source_type {
                Some(PathSourceType::Dropzone) => {
                    let dz_rel = pre.dropzone_rel_path.clone().ok_or_else(|| {
                        AppError::validation("missing dropzone_rel_path on draft order")
                    })?;
                    state_cl.files.ensure_dropzone_ready(&dz_rel)?;
                    let date_vn = vn_date_from_ms(now_ms());
                    let orig_name = dz_rel.rsplit('/').next().unwrap_or(&dz_rel);
                    let target_rel = build_safe_rel_path(&date_vn, &pre.code, 1, orig_name)?;
                    let intent_id_slot = std::sync::Arc::new(std::sync::Mutex::new(None::<i64>));
                    let intent_id_capture = std::sync::Arc::clone(&intent_id_slot);
                    let db_for_intent = state_cl.db.clone();
                    let target_rel_for_intent = target_rel.clone();
                    if let Err(err) = state_cl
                        .files
                        .backend
                        .transfer_dropzone_with_intent(
                            &dz_rel,
                            &target_rel,
                            Box::new(move |staging_ident| {
                                let row_id = db_for_intent.enqueue_pending_recycle(
                                    item_id,
                                    &target_rel_for_intent,
                                    "publish_intent",
                                    staging_ident.as_deref(),
                                )?;
                                if let Ok(mut slot) = intent_id_capture.lock() {
                                    *slot = Some(row_id);
                                }
                                Ok(())
                            }),
                        )
                        .await
                    {
                        let recorded_intent = intent_id_slot.lock().ok().and_then(|g| *g);
                        handle_transfer_error(&state_cl, recorded_intent, &target_rel, &err);
                        return Err(err);
                    }
                    let recorded_intent = intent_id_slot.lock().ok().and_then(|g| *g);
                    let source_identity = inspect_file_identity(&state_cl.sanxuat_dir, &target_rel)
                        .ok()
                        .flatten();
                    #[cfg(feature = "test-hooks")]
                    if let Some(ref hooks) = state_cl.test_hooks
                        && let Err((kind, err)) = hooks
                            .hit(crate::role_mapping::test_hooks::HookPoint::BeforeCommit)
                            .await
                    {
                        if kind == crate::role_mapping::test_hooks::HookFaultKind::Fail {
                            rollback_uncommitted_publish(
                                &state_cl,
                                item_id,
                                recorded_intent,
                                &target_rel,
                                source_identity.as_deref(),
                            )
                            .await;
                        }
                        return Err(err);
                    }
                    match state_cl.db.commit_publish_with_identity(
                        item_id,
                        expected_rev,
                        &actor_username,
                        &actor_display,
                        &target_rel,
                        Some(&dz_rel),
                        source_identity.as_deref(),
                        origin,
                    ) {
                        Ok(d) => Ok(Some(d)),
                        Err(err) => {
                            rollback_uncommitted_publish(
                                &state_cl,
                                item_id,
                                recorded_intent,
                                &target_rel,
                                source_identity.as_deref(),
                            )
                            .await;
                            Err(err)
                        }
                    }
                }
                Some(PathSourceType::Manual) => {
                    let manual_rel = pre
                        .file_rel_path
                        .clone()
                        .ok_or_else(|| AppError::validation("missing manual file_rel_path"))?;
                    state_cl
                        .db
                        .commit_publish_with_identity(
                            item_id,
                            expected_rev,
                            &actor_username,
                            &actor_display,
                            &manual_rel,
                            None,
                            None,
                            origin,
                        )
                        .map(Some)
                }
                None => Err(AppError::validation("order has no attached file")),
            }
        })
        .await
        .map_err(|e| AppError::internal(format!("batch publish task failed: {e}")))?;

        match spawn_res {
            Ok(Some(detail)) => succeeded.push(BatchOrderSucceeded {
                id: detail.order.id,
                code: detail.order.code,
                revision: detail.order.revision,
                status: detail.order.status,
                file_version: detail.order.file_version,
                last_network_zone: detail.order.last_network_zone,
                source_id: None,
                client_op_id: None,
                performer_username: detail.order.performer_username,
                old_performer_username: None,
                was_published: true,
                event_id: None,
                recycle_candidates: Vec::new(),
            }),
            Ok(None) => {
                unprocessed.extend(body.items[idx..].iter().map(|i| i.id));
                break;
            }
            Err(err) => failed.push(build_route_batch_failed(&state, &auth.scope, item_id, err)),
        }
    }

    publish_batch_orders_changed(&state, &succeeded, auth.network_zone);
    let mut resp = BatchOrderResponse {
        succeeded,
        failed,
        unprocessed_ids: if unprocessed.is_empty() {
            None
        } else {
            Some(unprocessed)
        },
    };
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_complete_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchCompleteItemsRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;
    let mut resp = state.db.batch_complete_orders(
        &auth.scope,
        &auth.display_name,
        &body.items,
        body.reason_code,
        body.reason_text,
        MutationOrigin::new(auth.id, auth.network_zone),
        |rel| inspect_source_generation(&state.sanxuat_dir, rel),
    )?;
    publish_batch_orders_changed(&state, &resp.succeeded, auth.network_zone);
    for fail in &resp.failed {
        if fail.emit_offline_conflict_alert {
            state.events.publish(ServerEvent {
                event_type: ServerEventType::OrderUrgentAlert,
                order_id: Some(fail.id),
                order_ids: None,
                event_id: fail.event_id,
                target_username: fail.performer_username.clone(),
                old_performer_username: Some(auth.username.clone()),
                session_id: None,
                file_version: fail.current_file_version,
                alert_kind: Some(AlertKind::OfflineConflict),
                network_zone: Some(auth.network_zone),
            });
        }
    }
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_reopen_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchRevisionItemsRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;
    let mut resp = state.db.batch_reopen_orders(
        &auth.scope,
        &auth.display_name,
        &body.items,
        body.reason_code,
        body.reason_text,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    for s in &resp.succeeded {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrderUrgentAlert,
            order_id: Some(s.id),
            order_ids: None,
            event_id: s.event_id,
            target_username: s.performer_username.clone(),
            old_performer_username: None,
            session_id: None,
            file_version: Some(s.file_version),
            alert_kind: Some(AlertKind::OrderReopened),
            network_zone: Some(auth.network_zone),
        });
    }
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_cancel_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchRevisionItemsRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;
    let mut resp = state.db.batch_cancel_orders(
        &auth.scope,
        &auth.display_name,
        &body.items,
        body.reason_code,
        body.reason_text,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    publish_cancelled_alerts(&state, &resp.succeeded, auth.network_zone);
    let draft_cancelled: Vec<_> = resp
        .succeeded
        .iter()
        .filter(|s| !s.was_published)
        .cloned()
        .collect();
    publish_batch_orders_changed(&state, &draft_cancelled, auth.network_zone);
    recycle_released_files(&state, &resp.succeeded).await;
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_delete_draft_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchRevisionItemsRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;
    let mut resp = state.db.batch_delete_draft_orders(
        &auth.scope,
        &auth.display_name,
        &body.items,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    let mut deleted_ids = Vec::with_capacity(resp.succeeded.len());
    for s in &resp.succeeded {
        state.thumbs.evict_order_thumbnails(s.id);
        deleted_ids.push(s.id);
    }
    if !deleted_ids.is_empty() {
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrderDeleted,
            order_id: None,
            order_ids: Some(deleted_ids),
            event_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: None,
            file_version: None,
            alert_kind: None,
            network_zone: Some(auth.network_zone),
        });
    }
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_soft_delete_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchRevisionItemsRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;
    let mut resp = state.db.batch_soft_delete_orders(
        &auth.scope,
        &auth.display_name,
        &body.items,
        body.reason_code,
        body.reason_text,
        body.cancel_first,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    if !resp.succeeded.is_empty() {
        warn_soft_deleted(&auth, &resp.succeeded);
        publish_cancelled_alerts(&state, &resp.succeeded, auth.network_zone);
        let deleted_ids: Vec<i64> = resp.succeeded.iter().map(|s| s.id).collect();
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrderDeleted,
            order_id: None,
            order_ids: Some(deleted_ids),
            event_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: None,
            file_version: None,
            alert_kind: None,
            network_zone: Some(auth.network_zone),
        });
        publish_batch_orders_changed(&state, &resp.succeeded, auth.network_zone);
        recycle_released_files(&state, &resp.succeeded).await;
    }
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_duplicate_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    body_bytes: Bytes,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    let payload_sha = sha256_hex(&body_bytes);
    let req: BatchDuplicateItemsRequest = serde_json::from_slice(&body_bytes)
        .map_err(|e| AppError::validation(format!("invalid JSON body: {e}")))?;
    if Uuid::parse_str(req.batch_op_id.trim()).is_err() {
        return Err(AppError::validation("batch_op_id must be a valid UUID"));
    }
    validate_batch_ids(&req.items, |i| i.id)?;
    let mut op_ids = HashSet::with_capacity(req.items.len());
    for item in &req.items {
        let trimmed = item.client_op_id.trim();
        if Uuid::parse_str(trimmed).is_err() || !op_ids.insert(trimmed.to_string()) {
            return Err(AppError::validation(
                "each item client_op_id must be a unique valid UUID",
            ));
        }
    }
    let (mut resp, replayed) = state.db.batch_duplicate_orders(
        &state.deployment_id.to_string(),
        &auth.scope,
        &auth.display_name,
        req.batch_op_id.trim(),
        &payload_sha,
        req.received_date.as_deref(),
        &req.items,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    if !replayed && !resp.succeeded.is_empty() {
        let new_ids: Vec<i64> = resp.succeeded.iter().map(|s| s.id).collect();
        state.events.publish(ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: None,
            order_ids: Some(new_ids),
            event_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: None,
            file_version: None,
            alert_kind: None,
            network_zone: Some(auth.network_zone),
        });
    }
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_change_printer_orders(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchChangePrinterRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;
    let mut resp = state.db.batch_change_printer_orders(
        &auth.scope,
        &auth.display_name,
        body.printer_id,
        &body.items,
        body.reason_code,
        body.reason_text,
        MutationOrigin::new(auth.id, auth.network_zone),
        |rel| state.files.exists_on_sanxuat(rel),
    )?;
    let mut draft_changed = Vec::new();
    for s in &resp.succeeded {
        if s.was_published {
            state.events.publish(ServerEvent {
                event_type: ServerEventType::OrderUrgentAlert,
                order_id: Some(s.id),
                order_ids: None,
                event_id: s.event_id,
                target_username: s.performer_username.clone(),
                old_performer_username: None,
                session_id: None,
                file_version: Some(s.file_version),
                alert_kind: Some(AlertKind::PrinterChanged),
                network_zone: Some(auth.network_zone),
            });
        } else {
            draft_changed.push(s.clone());
        }
    }
    publish_batch_orders_changed(&state, &draft_changed, auth.network_zone);
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
}

pub async fn batch_patch_order_fields(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<BatchPatchFieldsRequest>,
) -> Result<Json<BatchOrderResponse>, AppError> {
    auth.require_office()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    validate_batch_ids(&body.items, |i| i.id)?;
    let mut resp = state.db.batch_patch_order_fields(
        &auth.scope,
        &auth.display_name,
        &body.items,
        &body.fields,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    publish_batch_orders_changed(&state, &resp.succeeded, auth.network_zone);
    strip_batch_for_scope(&mut resp, &auth.scope);
    Ok(Json(resp))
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
    let mut view = state.db.get_monthly_reports(&ym)?;
    strip_monthly_reports_for_scope(&mut view, &auth.scope);
    Ok(Json(view))
}

pub async fn finalize_monthly_report(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(year_month): Path<String>,
) -> Result<(StatusCode, Json<MonthlyReportDetail>), AppError> {
    auth.require_office()?;
    let mut detail = state.db.finalize_monthly_report(
        &year_month,
        &auth.username,
        &auth.display_name,
        auth.id,
        auth.network_zone,
    )?;
    strip_monthly_report_detail_for_scope(&mut detail, &auth.scope);
    Ok((StatusCode::CREATED, Json(detail)))
}

#[derive(Debug, Default, Deserialize)]
pub struct ExportXlsxRequest {
    #[serde(default)]
    pub filters: OrderListQuery,
    #[serde(default)]
    pub labels: ExportLabels,
}

/// Fields not named here are ignored, `filters` of released clients too: a closed month is always exported whole.
#[derive(Debug, Default, Deserialize)]
#[serde(default)]
pub struct MonthlyXlsxRequest {
    pub labels: ExportLabels,
    pub columns: Option<Vec<String>>,
    pub sort: Option<Vec<SortLevel>>,
}

pub async fn export_monthly_xlsx(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<i64>,
    body: Option<Json<MonthlyXlsxRequest>>,
) -> Result<Response, AppError> {
    auth.require_office()?;
    let req = body.map(|j| j.0).unwrap_or_default();
    let (finalize_zone, rows) = state.db.get_monthly_report_export_rows(id)?;
    let guard = generate_xlsx_to_temp_file(
        &state.tmp_dir,
        &rows,
        &req.labels,
        &ExportLayout {
            columns: req.columns,
            sort: req.sort,
        },
        ExportMode::FinalizedMonthly { finalize_zone },
        is_manager_scope(&auth.scope),
    )?;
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
    let guard = generate_xlsx_to_temp_file(
        &state.tmp_dir,
        &rows,
        &req.labels,
        &ExportLayout::default(),
        ExportMode::FilteredOrders,
        is_manager_scope(&auth.scope),
    )?;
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
