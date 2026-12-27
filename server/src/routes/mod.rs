//! HTTP router, AppState, request-context/version-gate middleware, and bearer session extractor.

pub mod catalogs;
pub mod deliveries;
pub mod export_templates;
pub mod orders;
pub mod system;

use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::path::PathBuf;
use std::sync::Arc;

use axum::Router;
use axum::body::Body;
use axum::extract::{ConnectInfo, DefaultBodyLimit, FromRequestParts, State};
use axum::http::request::Parts;
use axum::http::{HeaderMap, Request, header};
use axum::middleware::{self, Next};
use axum::response::Response;
use axum::routing::{get, post, put};
use uuid::Uuid;

use crate::auth::{AdAuthenticator, LoginRateLimiter, extract_device_id, sha256_hex};
use crate::config::load_release_manifest;
use crate::db::{Db, SessionRecord};
use crate::domain::{ActorScope, NetworkZone, RoleCode, SemVer, now_ms};
use crate::error::{AppError, ErrorCode};
use crate::events::EventHub;
use crate::files::FileService;
use crate::nas_probe::NasProbeState;
use crate::role_mapping::{RoleMappingFs, SharedRoleMappingStore};
use crate::thumbs::ThumbnailService;

#[derive(Clone)]
pub struct AppState {
    pub db: Db,
    pub files: Arc<FileService>,
    pub nas_probe: Arc<NasProbeState>,
    pub events: EventHub,
    pub ad_auth: Arc<dyn AdAuthenticator>,
    pub rate_limiter: Arc<LoginRateLimiter>,
    pub updates_dir: PathBuf,
    pub tmp_dir: PathBuf,
    pub dropzone_dir: PathBuf,
    pub sanxuat_dir: PathBuf,
    pub thumbs: Arc<ThumbnailService>,
    pub fallback_min_supported_version: String,
    pub server_version: String,
    pub deployment_id: Uuid,
    pub ad_ldap_configured: bool,
    pub ad_realm: String,
    pub trusted_proxy_ips: Arc<Vec<IpAddr>>,
    pub role_mapping: SharedRoleMappingStore,
    pub role_mapping_path: PathBuf,
    pub role_mapping_fs: Arc<dyn RoleMappingFs>,
    pub role_mapping_write_lock: Arc<tokio::sync::Mutex<()>>,
    #[cfg(feature = "test-hooks")]
    pub test_hooks: Option<Arc<crate::role_mapping::test_hooks::TestHooks>>,
}

#[derive(Debug, Clone)]
pub struct VerifiedDeviceId(pub String);

#[derive(Debug, Clone, Copy)]
pub struct ClientPeerAddr(pub SocketAddr);

#[derive(Debug, Clone)]
pub struct AuthSession {
    pub id: i64,
    pub username: String,
    pub display_name: String,
    pub role_code: RoleCode,
    pub device_id: String,
    pub expires_at: i64,
    pub scope: ActorScope,
    pub network_zone: NetworkZone,
}

pub(super) fn ensure_role_allowed(role: RoleCode, zone: NetworkZone) -> Result<(), AppError> {
    if role == RoleCode::Operator && zone != NetworkZone::WorkshopLan {
        return Err(AppError::new(
            ErrorCode::NetworkZoneForbidden,
            "operator sessions require the workshop network",
        ));
    }
    Ok(())
}

impl AuthSession {
    pub fn require_office(&self) -> Result<(), AppError> {
        if !self.scope.is_office() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "office role required",
            ));
        }
        Ok(())
    }

    pub fn require_manager(&self) -> Result<(), AppError> {
        if !self.scope.is_manager() {
            return Err(AppError::new(
                ErrorCode::ForbiddenRole,
                "manager role required",
            ));
        }
        Ok(())
    }
}

/// The session of this token, if it is open and used on its own device.
fn open_session(
    state: &AppState,
    parts: &Parts,
    token_hash: &str,
) -> Result<SessionRecord, AppError> {
    let record = state
        .db
        .get_session_by_token_hash(token_hash)?
        .ok_or_else(|| AppError::new(ErrorCode::SessionExpired, "session not found"))?;

    if record.revoked_at.is_some() {
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "session has been revoked",
        ));
    }
    if now_ms() >= record.expires_at {
        return Err(AppError::new(
            ErrorCode::SessionExpired,
            "session has expired",
        ));
    }
    if let Some(VerifiedDeviceId(req_dev)) = parts.extensions.get::<VerifiedDeviceId>()
        && record.device_id != "unknown"
        && req_dev != "unknown"
        && record.device_id != *req_dev
    {
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "session token is bound to another device",
        ));
    }
    Ok(record)
}

/// Fail closed: both hashes must exist and match (an unloaded mapping or a NULL hash does not).
fn granted_by_current_mapping(state: &AppState, record: &SessionRecord) -> Result<bool, AppError> {
    let snapshot = state.role_mapping.current()?;
    Ok(matches!(
        (snapshot.hash(), record.role_mapping_hash.as_deref()),
        (Some(loaded), Some(stored)) if loaded == stored
    ))
}

impl FromRequestParts<AppState> for AuthSession {
    type Rejection = AppError;

    async fn from_request_parts(
        parts: &mut Parts,
        state: &AppState,
    ) -> Result<Self, Self::Rejection> {
        verify_deployment_header(&parts.headers, state.deployment_id)?;
        let auth_header = parts
            .headers
            .get(header::AUTHORIZATION)
            .and_then(|v| v.to_str().ok())
            .ok_or_else(|| AppError::new(ErrorCode::SessionExpired, "missing authorization"))?;

        let raw_token = auth_header
            .strip_prefix("Bearer ")
            .or_else(|| auth_header.strip_prefix("bearer "))
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .ok_or_else(|| AppError::new(ErrorCode::SessionExpired, "invalid bearer token"))?;

        let token_hash = sha256_hex(raw_token.as_bytes());
        let mut record = open_session(state, parts, &token_hash)?;
        // A save commits the new hash of kept sessions, then publishes the new mapping, under this lock:
        // only a mismatch seen while holding it is real. Await nothing in this block.
        if !granted_by_current_mapping(state, &record)? {
            let _rm_guard = state.role_mapping_write_lock.lock().await;
            record = open_session(state, parts, &token_hash)?;
            if !granted_by_current_mapping(state, &record)? {
                if state.db.revoke_session_stale_mapping(record.id)? {
                    catalogs::publish_session_revoked(state, record.id);
                }
                return Err(AppError::new(
                    ErrorCode::SessionRevoked,
                    "role mapping changed; sign in again",
                ));
            }
        }

        let network_zone = parts
            .extensions
            .get::<NetworkZone>()
            .copied()
            .ok_or_else(|| {
                AppError::new(
                    ErrorCode::NetworkZoneForbidden,
                    "missing listener network zone",
                )
            })?;
        ensure_role_allowed(record.role_code, network_zone)?;
        let scope = ActorScope::from_role_and_username(record.role_code, record.username.clone());
        #[cfg(feature = "test-hooks")]
        if let Some(ref hooks) = state.test_hooks
            && let Err((_kind, err)) = hooks
                .hit(crate::role_mapping::test_hooks::HookPoint::AfterAuthSession)
                .await
        {
            return Err(err);
        }
        Ok(Self {
            id: record.id,
            username: record.username,
            display_name: record.display_name,
            role_code: record.role_code,
            device_id: record.device_id,
            expires_at: record.expires_at,
            scope,
            network_zone,
        })
    }
}

pub(super) fn verify_deployment_header(
    headers: &HeaderMap,
    deployment_id: Uuid,
) -> Result<(), AppError> {
    let values = headers.get_all("X-PrintWork-Deployment-Id");
    let mut values = values.iter();
    let Some(value) = values.next() else {
        return Ok(());
    };
    let request_id = value
        .to_str()
        .ok()
        .and_then(|value| Uuid::parse_str(value).ok())
        .filter(|_| values.next().is_none())
        .ok_or_else(|| AppError::validation("invalid X-PrintWork-Deployment-Id"))?;
    if request_id != deployment_id {
        return Err(AppError::new(
            ErrorCode::DeploymentMismatch,
            "request is bound to another deployment",
        ));
    }
    Ok(())
}

pub(super) fn require_deployment_header(
    headers: &HeaderMap,
    deployment_id: Uuid,
) -> Result<(), AppError> {
    if headers.get("X-PrintWork-Deployment-Id").is_none() {
        return Err(AppError::validation(
            "Missing required X-PrintWork-Deployment-Id header",
        ));
    }
    verify_deployment_header(headers, deployment_id)
}

pub fn build_router(
    state: AppState,
    zone: NetworkZone,
    workshop_proxy_peer: Option<IpAddr>,
) -> Router {
    let api = Router::new()
        .route("/api/health", get(system::health))
        .route("/api/version", get(system::version))
        .route("/api/updates/{filename}", get(system::download_update))
        .route("/api/events", get(system::events))
        .route("/api/auth/login", post(system::login))
        .route("/api/auth/logout", post(system::logout))
        .route("/api/auth/me", get(system::me))
        .route(
            "/api/dropzone/files",
            get(orders::list_dropzone_files).post(orders::stage_dropzone_files),
        )
        .route(
            "/api/dropzone/files/thumbnail",
            get(orders::get_dropzone_thumbnail),
        )
        .route(
            "/api/dropzone/files/remove",
            post(orders::remove_dropzone_files),
        )
        .route(
            "/api/orders",
            get(orders::list_orders).post(orders::create_manual_order),
        )
        .route("/api/order-statistics", get(orders::list_order_statistics))
        .route("/api/orders/batch-draft", post(orders::create_batch_draft))
        .route(
            "/api/orders/batch/publish",
            post(orders::batch_publish_orders),
        )
        .route(
            "/api/orders/batch/complete",
            post(orders::batch_complete_orders),
        )
        .route(
            "/api/orders/batch/reopen",
            post(orders::batch_reopen_orders),
        )
        .route(
            "/api/orders/batch/cancel",
            post(orders::batch_cancel_orders),
        )
        .route(
            "/api/orders/batch/delete-drafts",
            post(orders::batch_delete_draft_orders),
        )
        .route(
            "/api/orders/batch/soft-delete",
            post(orders::batch_soft_delete_orders),
        )
        .route(
            "/api/orders/batch/duplicate",
            post(orders::batch_duplicate_orders),
        )
        .route(
            "/api/orders/batch/change-printer",
            post(orders::batch_change_printer_orders),
        )
        .route(
            "/api/orders/batch/patch-fields",
            post(orders::batch_patch_order_fields),
        )
        .route(
            "/api/orders/{id}",
            get(orders::get_order)
                .patch(orders::patch_order)
                .delete(orders::delete_draft_order),
        )
        .route(
            "/api/orders/{id}/thumbnail",
            get(orders::get_order_thumbnail),
        )
        .route("/api/orders/{id}/duplicate", post(orders::duplicate_order))
        .route("/api/orders/{id}/publish", post(orders::publish_order))
        .route("/api/orders/{id}/replace-file", post(orders::replace_file))
        .route(
            "/api/orders/{id}/change-printer",
            post(orders::change_printer),
        )
        .route("/api/orders/{id}/seen", post(orders::mark_seen))
        .route("/api/deliveries/ack", post(deliveries::ack_deliveries))
        .route("/api/orders/{id}/complete", post(orders::complete_order))
        .route(
            "/api/orders/{id}/done-at",
            axum::routing::patch(orders::edit_done_at),
        )
        .route("/api/orders/{id}/reopen", post(orders::reopen_order))
        .route("/api/orders/{id}/cancel", post(orders::cancel_order))
        .route("/api/orders/{id}/soft-delete", post(orders::soft_delete))
        .route("/api/reports/monthly", get(orders::get_monthly_reports))
        .route(
            "/api/reports/monthly/{year_month}/finalize",
            post(orders::finalize_monthly_report),
        )
        .route(
            "/api/reports/monthly/{id}/xlsx",
            post(orders::export_monthly_xlsx),
        )
        .route("/api/exports/xlsx", post(orders::export_filtered_xlsx))
        .route(
            "/api/export-templates",
            get(export_templates::list_export_templates),
        )
        .route(
            "/api/export-templates/{id}",
            put(export_templates::put_export_template)
                .delete(export_templates::delete_export_template)
                .layer(DefaultBodyLimit::max(export_templates::MAX_BODY_BYTES)),
        )
        .route(
            "/api/catalogs/printers/{id}/materials",
            get(catalogs::get_printer_materials).put(catalogs::put_printer_materials),
        )
        .route(
            "/api/catalogs/{kind}",
            get(catalogs::list_catalog).post(catalogs::create_catalog_item),
        )
        .route(
            "/api/catalogs/{kind}/{id}",
            axum::routing::patch(catalogs::update_catalog_item)
                .delete(catalogs::delete_catalog_item),
        )
        .route(
            "/api/admin/settings",
            get(catalogs::get_settings).put(catalogs::put_settings),
        )
        .route(
            "/api/admin/role-mapping",
            get(catalogs::get_role_mapping).put(catalogs::put_role_mapping),
        )
        .route("/api/admin/sessions", get(catalogs::list_sessions))
        .route("/api/admin/diagnostics", get(catalogs::get_diagnostics))
        .route(
            "/api/admin/sessions/revoke-all",
            post(catalogs::revoke_all_sessions),
        )
        .route(
            "/api/admin/sessions/{id}/revoke",
            post(catalogs::revoke_session),
        )
        .route(
            "/api/admin/sessions/batch-revoke",
            post(catalogs::batch_revoke_sessions),
        );

    api.layer(middleware::from_fn_with_state(
        state.clone(),
        version_gate_middleware,
    ))
    .layer(middleware::from_fn_with_state(
        (zone, workshop_proxy_peer),
        request_context_middleware,
    ))
    .with_state(state)
}

async fn request_context_middleware(
    State((zone, workshop_proxy_peer)): State<(NetworkZone, Option<IpAddr>)>,
    mut req: Request<Body>,
    next: Next,
) -> Result<Response, AppError> {
    let peer_addr = req
        .extensions()
        .get::<ConnectInfo<SocketAddr>>()
        .map(|c| c.0)
        .unwrap_or_else(|| SocketAddr::new(IpAddr::V4(Ipv4Addr::UNSPECIFIED), 0));
    if zone == NetworkZone::WorkshopLan
        && workshop_proxy_peer.is_some_and(|peer| peer != peer_addr.ip())
    {
        return Err(AppError::new(
            ErrorCode::NetworkZoneForbidden,
            "workshop listener requires its configured proxy",
        ));
    }
    req.extensions_mut().insert(zone);
    req.extensions_mut().insert(ClientPeerAddr(peer_addr));

    let device_id = extract_device_id(req.headers());
    req.extensions_mut().insert(VerifiedDeviceId(device_id));
    Ok(next.run(req).await)
}

async fn version_gate_middleware(
    State(state): State<AppState>,
    req: Request<Body>,
    next: Next,
) -> Result<Response, AppError> {
    let path = req.uri().path();
    if path == "/api/health" || path == "/api/version" || path.starts_with("/api/updates/") {
        return Ok(next.run(req).await);
    }

    let min_ver_opt = match load_release_manifest(state.updates_dir.clone()).await {
        Ok(manifest) => SemVer::parse(&manifest.min_supported_version)
            .ok()
            .map(|v| (v, manifest.min_supported_version)),
        Err(_) => SemVer::parse(&state.fallback_min_supported_version)
            .ok()
            .map(|v| (v, state.fallback_min_supported_version.clone())),
    };

    if let Some((min_ver, min_label)) = min_ver_opt {
        let client_raw = req
            .headers()
            .get("X-PrintWork-Client-Version")
            .and_then(|v| v.to_str().ok())
            .map(str::trim)
            .filter(|s| !s.is_empty());
        let ok = client_raw
            .and_then(|s| SemVer::parse(s).ok())
            .is_some_and(|v| v >= min_ver);
        if !ok {
            return Err(AppError::new(
                ErrorCode::ClientUpgradeRequired,
                format!("client version must be at least {min_label}"),
            ));
        }
    }
    Ok(next.run(req).await)
}
