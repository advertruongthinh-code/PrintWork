//! Admin catalogs, printer-material matrix, retention settings, and session revocation routes.

use axum::Json;
use axum::extract::{Path, Query, State};
use axum::http::StatusCode;
use axum::response::{IntoResponse, Response};
use serde::{Deserialize, Serialize};

use crate::db::SessionRecord;
use crate::db::catalogs::{CatalogDeleteAction, CatalogUpdate};
use crate::domain::{NasState, NetworkZone};
use crate::error::{AppError, ErrorCode};
use crate::events::{ServerEvent, ServerEventType};
use crate::routes::{AppState, AuthSession};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum CatalogKind {
    Printers,
    Materials,
    PostProcesses,
}

impl CatalogKind {
    fn parse(raw: &str) -> Result<Self, AppError> {
        match raw {
            "printers" => Ok(Self::Printers),
            "materials" => Ok(Self::Materials),
            "post-processes" => Ok(Self::PostProcesses),
            _ => Err(AppError::new(
                ErrorCode::CatalogItemNotFound,
                format!("unknown catalog kind: {raw}"),
            )),
        }
    }
}

pub async fn list_catalog(
    State(state): State<AppState>,
    _auth: AuthSession,
    Path(kind): Path<String>,
) -> Result<Response, AppError> {
    CatalogKind::parse(&kind)?;
    let items = state.db.catalog_items_snapshot(&kind)?;
    Ok(Json(serde_json::json!({ "items": items })).into_response())
}

#[derive(Debug, Deserialize)]
pub struct CreateCatalogPayload {
    pub code: Option<String>,
    pub name: String,
    pub max_width_mm: Option<u32>,
    #[serde(default)]
    pub sort_order: i64,
}

pub async fn create_catalog_item(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(kind): Path<String>,
    Json(body): Json<CreateCatalogPayload>,
) -> Result<Response, AppError> {
    auth.require_manager()?;
    match CatalogKind::parse(&kind)? {
        CatalogKind::Printers => {
            let code = body
                .code
                .as_deref()
                .ok_or_else(|| AppError::validation("printer code is required"))?;
            let max_w = body
                .max_width_mm
                .ok_or_else(|| AppError::validation("max_width_mm is required"))?;
            let item = state.db.create_printer(
                code,
                &body.name,
                max_w,
                body.sort_order,
                &auth.username,
                auth.id,
                auth.network_zone,
            )?;
            publish_catalog_updated(&state);
            Ok((
                StatusCode::CREATED,
                Json(state.db.catalog_item_snapshot(&kind, item.id)?),
            )
                .into_response())
        }
        CatalogKind::Materials => {
            let item = state.db.create_material(
                &body.name,
                body.sort_order,
                &auth.username,
                auth.id,
                auth.network_zone,
            )?;
            publish_catalog_updated(&state);
            Ok((
                StatusCode::CREATED,
                Json(state.db.catalog_item_snapshot(&kind, item.id)?),
            )
                .into_response())
        }
        CatalogKind::PostProcesses => {
            let item = state.db.create_post_process(
                &body.name,
                body.sort_order,
                &auth.username,
                auth.id,
                auth.network_zone,
            )?;
            publish_catalog_updated(&state);
            Ok((
                StatusCode::CREATED,
                Json(state.db.catalog_item_snapshot(&kind, item.id)?),
            )
                .into_response())
        }
    }
}

#[derive(Debug, Deserialize)]
pub struct UpdateCatalogPayload {
    #[serde(flatten)]
    pub update: CatalogUpdate,
    pub expected_token: Option<String>,
}

fn require_catalog_token(token: Option<&str>) -> Result<&str, AppError> {
    token.filter(|value| !value.is_empty()).ok_or_else(|| {
        AppError::new(
            ErrorCode::RevisionConflict,
            "catalog read token is required; reload before writing",
        )
    })
}

pub async fn update_catalog_item(
    State(state): State<AppState>,
    auth: AuthSession,
    Path((kind, id)): Path<(String, i64)>,
    Json(body): Json<UpdateCatalogPayload>,
) -> Result<Response, AppError> {
    auth.require_manager()?;
    CatalogKind::parse(&kind)?;
    let expected = require_catalog_token(body.expected_token.as_deref())?;
    let (item, changed) = state.db.update_catalog_checked(
        &kind,
        id,
        expected,
        &body.update,
        &auth.username,
        auth.id,
        auth.network_zone,
    )?;
    if changed {
        publish_catalog_updated(&state);
    }
    Ok(Json(item).into_response())
}

#[derive(Debug, Deserialize)]
pub struct DeleteCatalogQuery {
    pub expected_token: Option<String>,
    pub expected_action: Option<CatalogDeleteAction>,
}

pub async fn delete_catalog_item(
    State(state): State<AppState>,
    auth: AuthSession,
    Path((kind, id)): Path<(String, i64)>,
    Query(query): Query<DeleteCatalogQuery>,
) -> Result<Response, AppError> {
    auth.require_manager()?;
    CatalogKind::parse(&kind)?;
    let expected = require_catalog_token(query.expected_token.as_deref())?;
    let action = query.expected_action.ok_or_else(|| {
        AppError::new(
            ErrorCode::RevisionConflict,
            "confirmed delete action is required",
        )
    })?;
    let (result, changed) = state.db.delete_catalog_checked(
        &kind,
        id,
        expected,
        action,
        &auth.username,
        auth.id,
        auth.network_zone,
    )?;
    if changed {
        publish_catalog_updated(&state);
    }
    Ok(Json(result).into_response())
}

fn publish_catalog_updated(state: &AppState) {
    state.events.publish(ServerEvent {
        event_type: ServerEventType::CatalogUpdated,
        order_id: None,
        order_ids: None,
        event_id: None,
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
        network_zone: None,
    });
}

#[derive(Debug, Deserialize)]
pub struct PrinterMaterialsPayload {
    pub material_ids: Vec<i64>,
    pub expected_token: Option<String>,
}

pub async fn get_printer_materials(
    State(state): State<AppState>,
    _auth: AuthSession,
    Path(printer_id): Path<i64>,
) -> Result<Json<serde_json::Value>, AppError> {
    Ok(Json(state.db.printer_materials_snapshot(printer_id)?))
}

pub async fn put_printer_materials(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(printer_id): Path<i64>,
    Json(body): Json<PrinterMaterialsPayload>,
) -> Result<Json<serde_json::Value>, AppError> {
    auth.require_manager()?;
    let expected = require_catalog_token(body.expected_token.as_deref())?;
    let (snapshot, changed) = state.db.set_printer_materials_checked(
        printer_id,
        &body.material_ids,
        expected,
        &auth.username,
        auth.id,
        auth.network_zone,
    )?;
    if changed {
        publish_catalog_updated(&state);
    }
    Ok(Json(snapshot))
}

#[derive(Debug, Serialize, Deserialize)]
pub struct AdminSettingsPayload {
    pub file_retention_days: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
}

pub async fn get_settings(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<Json<AdminSettingsPayload>, AppError> {
    auth.require_manager()?;
    let (file_retention_days, network_zone) = state.db.get_file_retention_setting()?;
    Ok(Json(AdminSettingsPayload {
        file_retention_days,
        network_zone,
    }))
}

pub async fn put_settings(
    State(state): State<AppState>,
    auth: AuthSession,
    Json(body): Json<AdminSettingsPayload>,
) -> Result<Json<AdminSettingsPayload>, AppError> {
    auth.require_manager()?;
    let (file_retention_days, network_zone) = state.db.set_file_retention_days(
        body.file_retention_days,
        &auth.username,
        auth.id,
        auth.network_zone,
    )?;
    Ok(Json(AdminSettingsPayload {
        file_retention_days,
        network_zone,
    }))
}

#[derive(Debug, Serialize)]
pub struct SessionsListResponse {
    pub items: Vec<SessionRecord>,
}

pub async fn list_sessions(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<Json<SessionsListResponse>, AppError> {
    auth.require_manager()?;
    let items = state.db.list_sessions()?;
    Ok(Json(SessionsListResponse { items }))
}

pub async fn revoke_session(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(session_id): Path<i64>,
) -> Result<StatusCode, AppError> {
    auth.require_manager()?;
    if !state
        .db
        .revoke_session(session_id, &auth.username, auth.id, auth.network_zone)?
    {
        return Err(AppError::new(
            ErrorCode::CatalogItemNotFound,
            "session not found",
        ));
    }
    publish_session_revoked(&state, session_id);
    Ok(StatusCode::OK)
}

#[derive(Debug, Serialize)]
pub struct RevokeAllResponse {
    pub revoked_count: usize,
}

pub async fn revoke_all_sessions(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<Json<RevokeAllResponse>, AppError> {
    auth.require_manager()?;
    let sessions = state
        .db
        .revoke_all_sessions(&auth.username, auth.id, auth.network_zone)?;
    let revoked_count = sessions.len();
    for session_id in sessions {
        publish_session_revoked(&state, session_id);
    }
    Ok(Json(RevokeAllResponse { revoked_count }))
}

pub(super) fn publish_session_revoked(state: &AppState, session_id: i64) {
    state.events.publish(ServerEvent {
        event_type: ServerEventType::SessionRevoked,
        order_id: None,
        order_ids: None,
        event_id: None,
        target_username: None,
        old_performer_username: None,
        session_id: Some(session_id),
        file_version: None,
        alert_kind: None,
        network_zone: None,
    });
}

#[derive(Debug, serde::Deserialize)]
pub struct BatchRevokeSessionsRequest {
    pub session_ids: Vec<i64>,
}

#[derive(Debug, Serialize)]
pub struct BatchRevokeSessionsResponse {
    pub succeeded: Vec<crate::db::sessions::BatchRevokeSessionOutcome>,
    pub failed: Vec<crate::db::sessions::BatchRevokeSessionFailed>,
}

pub async fn batch_revoke_sessions(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: axum::http::HeaderMap,
    Json(body): Json<BatchRevokeSessionsRequest>,
) -> Result<Json<BatchRevokeSessionsResponse>, AppError> {
    auth.require_manager()?;
    crate::routes::require_deployment_header(&headers, state.deployment_id)?;
    if body.session_ids.is_empty() || body.session_ids.len() > 100 {
        return Err(AppError::validation(
            "session_ids must contain 1..=100 items",
        ));
    }
    let mut seen = std::collections::HashSet::new();
    for &id in &body.session_ids {
        if id <= 0 || !seen.insert(id) {
            return Err(AppError::validation(
                "session_ids must contain unique positive IDs",
            ));
        }
    }

    let (succeeded, failed, newly_revoked) = state.db.batch_revoke_sessions(
        &body.session_ids,
        &auth.username,
        auth.id,
        auth.network_zone,
    )?;
    for session_id in newly_revoked {
        publish_session_revoked(&state, session_id);
    }
    Ok(Json(BatchRevokeSessionsResponse { succeeded, failed }))
}

#[derive(Debug, Serialize)]
pub struct AdminDiagnosticsResponse {
    server_version: String,
    deployment_id: String,
    thumbs_status: &'static str,
    thumbs_cache_bytes: Option<u64>,
    active_sse_connections: usize,
    active_ws_connections: usize,
    ad_realm: String,
    ad_ldap_configured: bool,
    nas_state: NasState,
    nas_last_probe_ms: Option<i64>,
}

pub async fn get_diagnostics(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<Json<AdminDiagnosticsResponse>, AppError> {
    auth.require_manager()?;
    let (active_sse_connections, active_ws_connections) = state.events.active_connections();
    let (nas_state, nas_last_probe_ms) = state.nas_probe.diagnostic_status();
    let thumbs_status = state.thumbs.probe_status().await;
    let thumbs_cache_bytes = state.thumbs.cache_bytes();
    Ok(Json(AdminDiagnosticsResponse {
        server_version: state.server_version,
        deployment_id: state.deployment_id.to_string(),
        thumbs_status,
        thumbs_cache_bytes,
        active_sse_connections,
        active_ws_connections,
        ad_realm: state.ad_realm,
        ad_ldap_configured: state.ad_ldap_configured,
        nas_state,
        nas_last_probe_ms,
    }))
}

#[cfg(test)]
mod catalog_token_tests {
    use super::*;

    #[test]
    fn legacy_requests_cannot_bypass_read_tokens() {
        assert!(require_catalog_token(None).is_err());
        assert!(require_catalog_token(Some("")).is_err());
        assert_eq!(
            require_catalog_token(Some("read-token")).ok(),
            Some("read-token")
        );
    }
}
