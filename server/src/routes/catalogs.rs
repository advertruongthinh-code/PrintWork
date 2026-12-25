//! Admin catalogs, printer-material matrix, retention settings, and session revocation routes.

use std::collections::HashMap;

use axum::Json;
use axum::extract::{Path, Query, State};
use axum::http::{HeaderMap, StatusCode};
use axum::response::{IntoResponse, Response};
use serde::{Deserialize, Serialize};

use crate::auth::sha256_hex;
use crate::db::catalogs::{CatalogDeleteAction, CatalogUpdate};
use crate::db::{RoleMappingCommitInput, SessionRecord, recover_role_mapping_change};
use crate::domain::{NasState, NetworkZone, RoleCode, now_ms};
use crate::error::{AppError, ErrorCode};
use crate::events::{ServerEvent, ServerEventType};
use crate::role_mapping::{
    EntryKind, MAPPING_SCHEMA_VERSION, MappingEntry, RoleMapping, RoleMappingStore, Sid,
    temp_new_path, temp_old_path, validate_display_name_for_put,
};
use crate::routes::{AppState, AuthSession, require_deployment_header};

/// Role-mapping PUT needs a login this recent, so the session SIDs reflect current AD groups.
const ROLE_MAPPING_PUT_MAX_SESSION_AGE_MS: i64 = 15 * 60 * 1000;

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
    auth.require_office()?;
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
    auth.require_office()?;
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
    auth.require_office()?;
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
    auth.require_office()?;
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

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RoleMappingEntryDto {
    pub sid: String,
    pub kind: String,
    pub role: String,
    pub display_name_snapshot: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct RoleMappingResponse {
    pub schema_version: u32,
    pub updated_utc: Option<String>,
    pub revision: String,
    pub hash: String,
    pub entries: Vec<RoleMappingEntryDto>,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct PutRoleMappingRequest {
    pub schema_version: u32,
    pub expected_revision: String,
    pub entries: Vec<RoleMappingEntryDto>,
}

#[derive(Debug, Serialize)]
pub struct PutRoleMappingResponse {
    pub schema_version: u32,
    pub updated_utc: Option<String>,
    pub revision: String,
    pub hash: String,
    pub entries: Vec<RoleMappingEntryDto>,
    pub reauth_required: bool,
    pub sessions_revoked: usize,
}

fn require_office_lan_manager(auth: &AuthSession) -> Result<(), AppError> {
    auth.require_manager()?;
    if auth.network_zone != NetworkZone::OfficeLan {
        return Err(AppError::new(
            ErrorCode::NetworkZoneForbidden,
            "role mapping administration requires office_lan",
        ));
    }
    Ok(())
}

fn entries_to_dto(entries: &[MappingEntry]) -> Vec<RoleMappingEntryDto> {
    entries
        .iter()
        .map(|e| RoleMappingEntryDto {
            sid: e.sid.as_str().to_string(),
            kind: e.kind.as_str().to_string(),
            role: e.role.as_str().to_string(),
            display_name_snapshot: e.display_name_snapshot.clone(),
        })
        .collect()
}

fn parse_stored_session_sids(raw: Option<&str>) -> Option<Vec<Sid>> {
    let text = raw?;
    let items: Vec<String> = serde_json::from_str(text).ok()?;
    if items.is_empty() {
        return None;
    }
    let mut sids = Vec::with_capacity(items.len());
    for item in items {
        sids.push(Sid::parse(&item).ok()?);
    }
    Some(sids)
}

pub async fn get_role_mapping(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<Json<RoleMappingResponse>, AppError> {
    require_office_lan_manager(&auth)?;
    let snapshot = state.role_mapping.current()?;
    let (Some(mapping), Some(revision), Some(hash)) =
        (snapshot.mapping(), snapshot.revision(), snapshot.hash())
    else {
        return Err(AppError::new(
            ErrorCode::AdUnavailable,
            "role mapping is not loaded",
        ));
    };
    Ok(Json(RoleMappingResponse {
        schema_version: MAPPING_SCHEMA_VERSION,
        updated_utc: snapshot.updated_utc().map(str::to_string),
        revision: revision.to_string(),
        hash: hash.to_string(),
        entries: entries_to_dto(mapping.entries()),
    }))
}

pub async fn put_role_mapping(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<PutRoleMappingRequest>,
) -> Result<Json<PutRoleMappingResponse>, AppError> {
    require_office_lan_manager(&auth)?;
    require_deployment_header(&headers, state.deployment_id)?;

    // Run the locked two-phase save inside tokio::spawn so an HTTP disconnect after intent
    // creation cannot cancel the task mid-flight before reaching a recoverable state.
    let state_cl = state.clone();
    let result = tokio::spawn(async move { put_role_mapping_locked(state_cl, auth, body).await })
        .await
        .map_err(|e| AppError::internal(format!("role mapping save task failed: {e}")))??;
    Ok(Json(result))
}

#[cfg(feature = "test-hooks")]
async fn hit_hook(
    state: &AppState,
    point: crate::role_mapping::test_hooks::HookPoint,
) -> Result<(), (crate::role_mapping::test_hooks::HookFaultKind, AppError)> {
    if let Some(ref hooks) = state.test_hooks {
        hooks.hit(point).await?;
    }
    Ok(())
}

fn role_mapping_drift(state: &AppState) -> AppError {
    tracing::warn!(
        path = %state.role_mapping_path.display(),
        "role-mapping.json on disk differs from in-memory snapshot; keeping RAM snapshot"
    );
    AppError::new(
        ErrorCode::RoleMappingDrift,
        "role mapping file on disk changed outside PrintWork; restart container to reload",
    )
}

async fn put_role_mapping_locked(
    state: AppState,
    auth: AuthSession,
    body: PutRoleMappingRequest,
) -> Result<PutRoleMappingResponse, AppError> {
    // Strict lock order: FileService.transfer_lock -> role_mapping_write_lock -> Db::lock().
    let _transfer_guard = state.files.transfer_lock.lock().await;
    let _rm_guard = state.role_mapping_write_lock.lock().await;

    // Re-verify actor session, role, zone, deployment, and active mapping hash after acquiring locks.
    let Some(session) = state.db.get_session_by_id(auth.id)? else {
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "session not found or revoked",
        ));
    };
    if session.revoked_at.is_some() {
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "session has been revoked",
        ));
    }
    if now_ms() >= session.expires_at {
        return Err(AppError::new(
            ErrorCode::SessionExpired,
            "session has expired",
        ));
    }
    if session.role_code != RoleCode::Manager {
        return Err(AppError::new(
            ErrorCode::ForbiddenRole,
            "manager role required",
        ));
    }
    if auth.network_zone != NetworkZone::OfficeLan {
        return Err(AppError::new(
            ErrorCode::NetworkZoneForbidden,
            "role mapping administration requires office_lan",
        ));
    }
    state.db.verify_deployment_id(state.deployment_id)?;

    // A leftover intent (e.g. committed but its delete failed) would block every PUT until restart.
    if state.db.get_role_mapping_change()?.is_some() {
        recover_role_mapping_change(
            &state.db,
            &state.role_mapping_path,
            state.role_mapping_fs.as_ref(),
            &state.role_mapping,
        )?;
    }
    let current_store = state.role_mapping.current()?;

    let hash_matches = matches!(
        (current_store.hash(), session.role_mapping_hash.as_deref()),
        (Some(loaded), Some(stored)) if loaded == stored
    );
    if !hash_matches {
        if state.db.revoke_session_stale_mapping(session.id)? {
            publish_session_revoked(&state, session.id);
        }
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "role mapping changed; sign in again",
        ));
    }

    let (Some(current_mapping), Some(current_revision), Some(current_hash)) = (
        current_store.mapping(),
        current_store.revision(),
        current_store.hash(),
    ) else {
        return Err(AppError::new(
            ErrorCode::AdUnavailable,
            "role mapping is not loaded",
        ));
    };

    // Precedence 1: disk vs RAM drift -> 409 role_mapping_drift (keep serving RAM snapshot).
    let disk_bytes = match state.role_mapping_fs.read(&state.role_mapping_path) {
        Ok(bytes) if sha256_hex(&bytes) == current_revision => bytes,
        Ok(_) | Err(_) => {
            return Err(role_mapping_drift(&state));
        }
    };

    // Precedence 2: optimistic concurrency check -> 409 revision_conflict (before SID check).
    if body.expected_revision != current_revision {
        return Err(AppError::new(
            ErrorCode::RevisionConflict,
            "role mapping revision changed; reload before saving",
        ));
    }

    // Precedence 3: login older than 15 minutes -> 401 session_revoked; re-login re-reads AD groups.
    if now_ms() - session.created_at > ROLE_MAPPING_PUT_MAX_SESSION_AGE_MS {
        if state.db.revoke_session_stale_mapping(session.id)? {
            publish_session_revoked(&state, session.id);
        }
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "role mapping changes need a fresh sign-in",
        ));
    }

    // Precedence 4: stored session AD SIDs check -> 401 session_revoked (even for label-only PUT).
    let Some(actor_sids) = parse_stored_session_sids(session.ad_sids_json.as_deref()) else {
        tracing::warn!(
            session_id = session.id,
            "revoking session with missing or invalid stored AD SIDs during role-mapping PUT"
        );
        if state.db.revoke_session_stale_mapping(session.id)? {
            publish_session_revoked(&state, session.id);
        }
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "session lacks valid AD SIDs; sign in again",
        ));
    };

    // Precedence 5: payload validation -> 400 validation_failed (all rejections before disk/DB intent).
    if body.schema_version != MAPPING_SCHEMA_VERSION {
        return Err(AppError::validation(format!(
            "unsupported schema_version {}",
            body.schema_version
        )));
    }
    let existing_roles: HashMap<&Sid, RoleCode> = current_mapping
        .entries()
        .iter()
        .map(|e| (&e.sid, e.role))
        .collect();
    let mut validated_entries = Vec::with_capacity(body.entries.len());
    for item in &body.entries {
        let label = validate_display_name_for_put(item.display_name_snapshot.as_deref())
            .map_err(|e| AppError::validation(e.0))?;
        let sid = Sid::parse(&item.sid).map_err(|e| AppError::validation(e.0))?;
        let kind = EntryKind::parse(&item.kind).map_err(|e| AppError::validation(e.0))?;
        let role = RoleCode::parse(&item.role)?;
        if sid.is_broad() {
            match existing_roles.get(&sid) {
                Some(&existing_role) if existing_role == role => {}
                Some(_) => {
                    return Err(AppError::validation(
                        "changing the role of a broad SID is not allowed",
                    ));
                }
                None => {
                    return Err(AppError::validation(
                        "adding a broad SID to role mapping is not allowed",
                    ));
                }
            }
        }
        validated_entries.push(MappingEntry {
            sid,
            kind,
            role,
            display_name_snapshot: label,
        });
    }

    let updated_utc = RoleMapping::format_updated_utc_now();
    let (new_mapping, new_bytes, new_revision) =
        RoleMapping::from_put_entries(updated_utc, validated_entries)
            .map_err(|e| AppError::validation(e.0))?;
    let new_hash = new_mapping.canonical_hash();
    // Built before any write so nothing after the DB commit can fail outside recovery.
    let new_store = RoleMappingStore::from_bytes(&new_bytes)
        .map_err(|e| AppError::internal(format!("validated role mapping failed reload: {e}")))?;

    // Self-lockout guard: actor's effective SIDs must still resolve to Manager.
    if new_mapping.resolve_role(&actor_sids) != Ok(RoleCode::Manager) {
        return Err(AppError::validation(
            "cannot remove or demote your own manager access",
        ));
    }

    let old_json = String::from_utf8(disk_bytes.clone()).map_err(|e| {
        AppError::internal(format!("existing role mapping is not valid UTF-8: {e}"))
    })?;
    let new_json = String::from_utf8(new_bytes.clone()).map_err(|e| {
        AppError::internal(format!("generated role mapping is not valid UTF-8: {e}"))
    })?;

    let operation_id = uuid::Uuid::new_v4().simple().to_string();
    let old_path = temp_old_path(&state.role_mapping_path, &operation_id)
        .map_err(|e| AppError::internal(e.0))?;
    let new_path = temp_new_path(&state.role_mapping_path, &operation_id)
        .map_err(|e| AppError::internal(e.0))?;
    let Some(parent_dir) = state.role_mapping_path.parent() else {
        return Err(AppError::internal(
            "role mapping path has no parent directory",
        ));
    };

    let cleanup_pre_intent = |fs_ops: &dyn crate::role_mapping::RoleMappingFs| {
        let _ = fs_ops.remove(&old_path);
        let _ = fs_ops.remove(&new_path);
    };

    // Phase A: stage old backup (from the bytes checked against RAM) and new file in the same
    // directory, synced before DB intent.
    if let Err(err) = state
        .role_mapping_fs
        .write_new(&old_path, &disk_bytes, &state.role_mapping_path)
        .and_then(|()| state.role_mapping_fs.fsync_file(&old_path))
        .and_then(|()| {
            state
                .role_mapping_fs
                .write_new(&new_path, &new_bytes, &state.role_mapping_path)
        })
        .and_then(|()| state.role_mapping_fs.fsync_file(&new_path))
        .and_then(|()| state.role_mapping_fs.sync_dir(parent_dir))
    {
        cleanup_pre_intent(state.role_mapping_fs.as_ref());
        return Err(AppError::internal(format!(
            "failed to stage role mapping temp files: {err}"
        )));
    }

    #[cfg(feature = "test-hooks")]
    if let Err((_kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::BeforeIntentWrite,
    )
    .await
    {
        cleanup_pre_intent(state.role_mapping_fs.as_ref());
        return Err(err);
    }

    // Phase B: durably record prepared intent in SQLite (synchronous = FULL).
    if let Err(err) = state.db.insert_role_mapping_change_prepared(
        &operation_id,
        current_revision,
        &new_revision,
        auth.id,
    ) {
        cleanup_pre_intent(state.role_mapping_fs.as_ref());
        return Err(err);
    }

    let recover_on_err = |err: AppError, revoked: &[i64]| -> AppError {
        let _ = recover_role_mapping_change(
            &state.db,
            &state.role_mapping_path,
            state.role_mapping_fs.as_ref(),
            &state.role_mapping,
        );
        for &sid in revoked {
            publish_session_revoked(&state, sid);
        }
        err
    };

    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::AfterIntentWrite,
    )
    .await
    {
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => recover_on_err(err, &[]),
        });
    }

    // Phase C: atomic rename + parent directory sync.
    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::BeforeRename,
    )
    .await
    {
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => recover_on_err(err, &[]),
        });
    }

    // Nothing is committed yet: on drift drop the intent and temps, leave disk and RAM untouched.
    let still_old = state
        .role_mapping_fs
        .read(&state.role_mapping_path)
        .is_ok_and(|bytes| sha256_hex(&bytes) == current_revision);
    if !still_old {
        state.db.delete_role_mapping_change(&operation_id)?;
        cleanup_pre_intent(state.role_mapping_fs.as_ref());
        return Err(role_mapping_drift(&state));
    }

    if let Err(err) = state
        .role_mapping_fs
        .rename(&new_path, &state.role_mapping_path)
    {
        return Err(recover_on_err(
            AppError::internal(format!("failed to rename role mapping file: {err}")),
            &[],
        ));
    }

    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::AfterRename,
    )
    .await
    {
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => recover_on_err(err, &[]),
        });
    }

    if let Err(err) = state.role_mapping_fs.sync_dir(parent_dir) {
        return Err(recover_on_err(
            AppError::internal(format!("failed to sync role mapping directory: {err}")),
            &[],
        ));
    }

    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::AfterDirSync,
    )
    .await
    {
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => recover_on_err(err, &[]),
        });
    }

    // Phase D: single BEGIN IMMEDIATE commit (audit + history + optional revoke_all + committed phase).
    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::BeforeCommit,
    )
    .await
    {
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => recover_on_err(err, &[]),
        });
    }

    let hash_changed = new_hash != current_hash;
    let commit_input = RoleMappingCommitInput {
        operation_id: &operation_id,
        actor_username: &auth.username,
        actor_session_id: auth.id,
        network_zone: auth.network_zone,
        old_revision: current_revision,
        new_revision: &new_revision,
        old_hash: current_hash,
        new_hash: &new_hash,
        old_json: &old_json,
        new_json: &new_json,
        entry_count: new_mapping.entries().len(),
        hash_changed,
    };

    let revoked_ids = match state.db.commit_role_mapping_change(&commit_input) {
        Ok(ids) => ids,
        Err(err) => return Err(recover_on_err(err, &[])),
    };

    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::AfterCommit,
    )
    .await
    {
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => {
                recover_on_err(err, &revoked_ids)
            }
        });
    }

    // Phase E: publish immutable RAM snapshot, broadcast session revocations, clear intent, remove temps.
    if let Err(err) = state.role_mapping.replace(new_store) {
        return Err(recover_on_err(err, &revoked_ids));
    }

    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::AfterRamPublish,
    )
    .await
    {
        for &sid in &revoked_ids {
            publish_session_revoked(&state, sid);
        }
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => {
                recover_on_err(err, &revoked_ids)
            }
        });
    }

    for &sid in &revoked_ids {
        publish_session_revoked(&state, sid);
    }

    #[cfg(feature = "test-hooks")]
    if let Err((kind, err)) = hit_hook(
        &state,
        crate::role_mapping::test_hooks::HookPoint::BeforeCleanup,
    )
    .await
    {
        return Err(match kind {
            crate::role_mapping::test_hooks::HookFaultKind::Crash => err,
            crate::role_mapping::test_hooks::HookFaultKind::Fail => {
                recover_on_err(err, &revoked_ids)
            }
        });
    }

    // Remove the intent marker BEFORE cleaning up temp files.
    if let Err(err) = state.db.delete_role_mapping_change(&operation_id) {
        tracing::warn!(
            operation_id = %operation_id,
            error = %err,
            "failed to clear committed role_mapping_change intent; next startup will clean up"
        );
    } else {
        let _ = state.role_mapping_fs.remove(&old_path);
        let _ = state.role_mapping_fs.remove(&new_path);
        let _ = state.role_mapping_fs.sync_dir(parent_dir);
    }

    Ok(PutRoleMappingResponse {
        schema_version: MAPPING_SCHEMA_VERSION,
        updated_utc: new_mapping.updated_utc().map(str::to_string),
        revision: new_revision,
        hash: new_hash,
        entries: entries_to_dto(new_mapping.entries()),
        reauth_required: hash_changed,
        sessions_revoked: revoked_ids.len(),
    })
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
