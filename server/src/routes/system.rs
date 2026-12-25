//! Health, version manifest, update streaming, authentication, and event stream routes.

use axum::Json;
use axum::body::Body;
use axum::extract::ws::WebSocketUpgrade;
use axum::extract::{Extension, FromRequestParts, Path, State};
use axum::http::{HeaderMap, Request, StatusCode, header};
use axum::response::{IntoResponse, Response};
use serde::{Deserialize, Serialize};
use tokio_util::io::ReaderStream;

use crate::auth::{
    extract_client_ip, generate_session_token, sha256_hex, validate_sam_account_name,
};
use crate::config::{is_safe_installer_filename, read_release_manifest};
use crate::domain::{NetworkZone, RoleCode};
use crate::error::{AppError, ErrorCode};
use crate::events::{events_response, server_hello_json};
use crate::routes::{
    AppState, AuthSession, ClientPeerAddr, VerifiedDeviceId, catalogs::publish_session_revoked,
    ensure_role_allowed, verify_deployment_header,
};

#[derive(Debug, Serialize)]
pub struct HealthResponse {
    pub status: &'static str,
    pub db_ok: bool,
    pub manifest_ok: bool,
    pub manifest_error: Option<String>,
    pub nas_probe_last_run_at: Option<i64>,
    pub server_version: String,
    pub deployment_id: String,
    pub role_mapping: RoleMappingHealth,
}

#[derive(Debug, Serialize)]
pub struct RoleMappingHealth {
    pub loaded: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub entries: Option<usize>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub hash_prefix: Option<String>,
}

pub async fn health(
    State(state): State<AppState>,
    Extension(network_zone): Extension<NetworkZone>,
) -> Json<HealthResponse> {
    let db_ok = state.db.health_check().is_ok();
    let (manifest_ok, manifest_error) = match read_release_manifest(&state.updates_dir) {
        Ok(_) => (true, None),
        Err(e) => (false, Some(e.message)),
    };
    let office = network_zone == NetworkZone::OfficeLan;
    let rm_snapshot = state.role_mapping.current().ok();
    let status = if db_ok && manifest_ok {
        "ok"
    } else {
        "degraded"
    };
    Json(HealthResponse {
        status,
        db_ok,
        manifest_ok,
        manifest_error,
        nas_probe_last_run_at: state.nas_probe.last_run_at(),
        server_version: state.server_version,
        deployment_id: state.deployment_id.to_string(),
        role_mapping: RoleMappingHealth {
            loaded: rm_snapshot.as_ref().is_some_and(|s| s.is_loaded()),
            entries: office.then(|| rm_snapshot.as_ref().map_or(0, |s| s.entry_count())),
            hash_prefix: if office {
                rm_snapshot
                    .as_ref()
                    .and_then(|s| s.hash_prefix())
                    .map(str::to_string)
            } else {
                None
            },
        },
    })
}

pub async fn version(State(state): State<AppState>) -> Result<Response, AppError> {
    let manifest = read_release_manifest(&state.updates_dir)?;
    Ok(Json(manifest).into_response())
}

pub async fn download_update(
    State(state): State<AppState>,
    Path(filename): Path<String>,
) -> Result<Response, AppError> {
    if !is_safe_installer_filename(&filename) {
        return Err(AppError::validation("invalid update filename"));
    }
    let manifest = read_release_manifest(&state.updates_dir)?;
    if manifest.filename != filename {
        return Err(AppError::new(
            ErrorCode::CatalogItemNotFound,
            "requested update package not found in active manifest",
        ));
    }
    let full_path = state.updates_dir.join(&filename);
    let meta = tokio::fs::symlink_metadata(&full_path).await.map_err(|_| {
        AppError::new(
            ErrorCode::CatalogItemNotFound,
            "requested update package not found",
        )
    })?;
    if meta.file_type().is_symlink() || !meta.is_file() {
        return Err(AppError::new(
            ErrorCode::CatalogItemNotFound,
            "requested update package not found",
        ));
    }
    let file = tokio::fs::File::open(&full_path)
        .await
        .map_err(|e| AppError::internal(format!("failed to open update file: {e}")))?;
    let stream = ReaderStream::new(file);
    Ok((
        [
            (header::CONTENT_TYPE, "application/octet-stream".to_string()),
            (header::CONTENT_LENGTH, meta.len().to_string()),
            (
                header::CONTENT_DISPOSITION,
                format!("attachment; filename=\"{filename}\""),
            ),
        ],
        Body::from_stream(stream),
    )
        .into_response())
}

#[derive(Debug, Deserialize)]
pub struct LoginRequest {
    pub username: String,
    pub password: String,
}

#[derive(Debug, Serialize)]
pub struct ActorInfo {
    pub username: String,
    pub display_name: String,
    pub role_code: RoleCode,
}

#[derive(Debug, Serialize)]
pub struct LoginResponse {
    pub token: String,
    pub expires_at: i64,
    pub session_id: i64,
    pub deployment_id: String,
    pub actor: ActorInfo,
}

pub async fn login(
    State(state): State<AppState>,
    Extension(VerifiedDeviceId(device_id)): Extension<VerifiedDeviceId>,
    Extension(ClientPeerAddr(peer_addr)): Extension<ClientPeerAddr>,
    Extension(network_zone): Extension<NetworkZone>,
    headers: HeaderMap,
    Json(body): Json<LoginRequest>,
) -> Result<Json<LoginResponse>, AppError> {
    verify_deployment_header(&headers, state.deployment_id)?;
    let username = validate_sam_account_name(&body.username)?;
    if body.password.is_empty() {
        return Err(AppError::validation("username and password are required"));
    }

    let client_ip = extract_client_ip(peer_addr, &headers, &state.trusted_proxy_ips, network_zone);
    state.rate_limiter.check_not_locked(&client_ip, &username)?;

    let ad_user = match state.ad_auth.authenticate(&username, &body.password).await {
        Ok(user) => user,
        Err(err) => {
            if matches!(
                err.code,
                ErrorCode::AdInvalidCredentials | ErrorCode::AdAccountLocked
            ) {
                let _ = state.rate_limiter.record_failure(&client_ip, &username);
            }
            return Err(err);
        }
    };

    state.rate_limiter.clear(&client_ip, &username);
    let _rm_guard = state.role_mapping_write_lock.lock().await;
    let rm_snapshot = state.role_mapping.current()?;
    let resolved = rm_snapshot.resolve(&ad_user.sids).inspect_err(|err| {
        tracing::warn!(code = err.code.as_str(), username = %username, zone = network_zone.as_str(), "role resolution failed");
    })?;
    ensure_role_allowed(resolved.role, network_zone)?;
    let raw_token = generate_session_token()?;
    let token_hash = sha256_hex(raw_token.as_bytes());
    let sid_strs: Vec<&str> = ad_user
        .sids
        .iter()
        .map(crate::role_mapping::Sid::as_str)
        .collect();
    let ad_sids_json = serde_json::to_string(&sid_strs)
        .map_err(|e| AppError::internal(format!("failed to serialize session SIDs: {e}")))?;
    let session = state.db.create_session(
        &token_hash,
        &ad_user.username,
        &ad_user.display_name,
        resolved.role,
        &device_id,
        network_zone,
        &resolved.hash,
        Some(&ad_sids_json),
    )?;
    drop(_rm_guard);

    Ok(Json(LoginResponse {
        token: raw_token,
        expires_at: session.expires_at,
        session_id: session.id,
        deployment_id: state.deployment_id.to_string(),
        actor: ActorInfo {
            username: session.username,
            display_name: session.display_name,
            role_code: session.role_code,
        },
    }))
}

pub async fn logout(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<StatusCode, AppError> {
    if state
        .db
        .self_logout_session(auth.id, &auth.username, auth.network_zone)?
    {
        publish_session_revoked(&state, auth.id);
    }
    Ok(StatusCode::OK)
}

#[derive(Debug, Serialize)]
pub struct MeResponse {
    pub session_id: i64,
    pub username: String,
    pub display_name: String,
    pub role_code: RoleCode,
    pub device_id: String,
    pub expires_at: i64,
}

pub async fn me(auth: AuthSession) -> Json<MeResponse> {
    Json(MeResponse {
        session_id: auth.id,
        username: auth.username,
        display_name: auth.display_name,
        role_code: auth.role_code,
        device_id: auth.device_id,
        expires_at: auth.expires_at,
    })
}

pub async fn events(
    State(state): State<AppState>,
    req: Request<Body>,
) -> Result<Response, AppError> {
    // Buffer revocation notifications before checking that the session is active.
    let receiver = state.events.subscribe();
    let alert_through_event_id = state.db.latest_order_event_id().unwrap_or(0);
    let (mut parts, _) = req.into_parts();
    let auth = AuthSession::from_request_parts(&mut parts, &state).await?;
    let ws = if parts.headers.contains_key(header::UPGRADE) {
        match WebSocketUpgrade::from_request_parts(&mut parts, &state).await {
            Ok(upgrade) => Some(upgrade),
            Err(rejection) => return Ok(rejection.into_response()),
        }
    } else {
        None
    };
    let _ = state
        .db
        .touch_session_network_zone(auth.id, auth.network_zone);
    // A missing manifest skips the hello; GET /api/version and the 426 gate still apply.
    let updates_dir = state.updates_dir.clone();
    let hello = tokio::task::spawn_blocking(move || read_release_manifest(&updates_dir))
        .await
        .ok()
        .and_then(Result::ok)
        .map(|m| server_hello_json(&m.latest_version, &m.min_supported_version));
    Ok(events_response(
        &state.events,
        auth.id,
        auth.scope,
        auth.expires_at,
        ws,
        state.deployment_id,
        alert_through_event_id,
        receiver,
        hello,
    ))
}
