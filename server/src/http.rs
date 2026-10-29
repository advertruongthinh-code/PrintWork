//! HTTP surface: health, login and the first order routes.

use std::sync::{Arc, Mutex};

use axum::{
    Json, Router,
    extract::State,
    http::{HeaderMap, StatusCode, header::AUTHORIZATION},
    response::IntoResponse,
    routing::{get, post},
};
use rusqlite::Connection;
use serde::{Deserialize, Serialize};

use crate::auth::{self, AuthError};
use crate::commands::{self, Envelope};
use crate::db;
use crate::login::LoginService;
use crate::orders::{self, DraftInput, ListQuery, Order, OrderError};

pub struct AppState {
    pub db: Mutex<Connection>,
    pub login: Arc<dyn LoginService>,
    pub ttl_ms: i64,
    pub allowed_extensions: Vec<String>,
    pub audit_path: std::path::PathBuf,
    pub hub: crate::ws::Hub,
}

#[derive(Deserialize)]
pub struct LoginRequest {
    pub username: String,
    pub password: String,
}

#[derive(Serialize)]
pub struct LoginResponse {
    pub token: String,
    pub username: String,
    pub display_name: String,
    pub role: &'static str,
    pub expires_in_seconds: i64,
}

#[derive(Serialize)]
pub struct ErrorResponse {
    pub error: &'static str,
}

#[derive(Deserialize, Default)]
pub struct CreateOrderRequest {
    pub customer: Option<String>,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_at: Option<i64>,
    pub length_mm: Option<i64>,
    pub width_mm: Option<i64>,
    pub quantity: Option<i64>,
    pub printer_id: Option<i64>,
    pub material_id: Option<i64>,
    pub file_rel_path: Option<String>,
    pub dim_unit: Option<String>,
    pub area_unit: Option<String>,
}

#[derive(Deserialize, Default)]
pub struct ListParams {
    pub q: Option<String>,
    pub limit: Option<i64>,
    pub offset: Option<i64>,
}

#[derive(Deserialize)]
pub struct DeviceRequest {
    pub name: String,
}

#[derive(Serialize)]
pub struct DeviceResponse {
    pub device_id: i64,
}

enum ApiError {
    Auth(AuthError),
    Order(OrderError),
}

impl From<AuthError> for ApiError {
    fn from(error: AuthError) -> Self {
        Self::Auth(error)
    }
}

impl From<OrderError> for ApiError {
    fn from(error: OrderError) -> Self {
        Self::Order(error)
    }
}

pub fn router(state: Arc<AppState>) -> Router {
    Router::new()
        .route("/healthz", get(healthz))
        .route("/api/login", post(login))
        .route("/api/orders", get(list_orders).post(create_order))
        .route("/api/devices", post(register_device))
        .route("/api/commands", post(run_command))
        .route("/api/reports/finalize", post(finalize_report))
        .route("/api/reports/{id}/export.csv", get(export_report))
        .route("/ws", get(crate::ws::handler))
        .with_state(state)
}

async fn healthz() -> &'static str {
    "ok"
}

pub fn status_for(error: &AuthError) -> (StatusCode, &'static str) {
    match error {
        AuthError::InvalidCredentials => (StatusCode::UNAUTHORIZED, "invalid_credentials"),
        AuthError::UnknownUser => (StatusCode::UNAUTHORIZED, "invalid_credentials"),
        AuthError::UnmappedOu => (StatusCode::UNAUTHORIZED, "invalid_credentials"),
        AuthError::Locked => (StatusCode::LOCKED, "account_locked"),
        AuthError::DirectoryUnavailable(_) => {
            (StatusCode::SERVICE_UNAVAILABLE, "directory_unavailable")
        }
        AuthError::Session(_) => (StatusCode::INTERNAL_SERVER_ERROR, "internal_error"),
    }
}

fn status_for_order(error: &OrderError) -> (StatusCode, &'static str) {
    match error {
        OrderError::Forbidden => (StatusCode::FORBIDDEN, "forbidden"),
        OrderError::Invalid(message) => (StatusCode::UNPROCESSABLE_ENTITY, message),
        OrderError::Rule(message) => (StatusCode::UNPROCESSABLE_ENTITY, message),
        OrderError::NotFound => (StatusCode::NOT_FOUND, "order_not_found"),
        OrderError::Exhausted => (StatusCode::UNPROCESSABLE_ENTITY, "order_number_exhausted"),
        OrderError::Sqlite(_) => (StatusCode::INTERNAL_SERVER_ERROR, "internal_error"),
    }
}

fn bearer(headers: &HeaderMap) -> Option<String> {
    headers
        .get(AUTHORIZATION)
        .and_then(|value| value.to_str().ok())
        .map(str::to_string)
}

async fn login(
    State(state): State<Arc<AppState>>,
    Json(request): Json<LoginRequest>,
) -> impl IntoResponse {
    let worker = state.clone();
    let result = tokio::task::spawn_blocking(move || {
        let conn = worker
            .db
            .lock()
            .map_err(|_| AuthError::DirectoryUnavailable("database lock poisoned".to_string()))?;
        worker.login.login(
            &conn,
            &request.username,
            &request.password,
            db::now_ms(),
            worker.ttl_ms,
        )
    })
    .await;

    match result {
        Ok(Ok(login)) => (
            StatusCode::OK,
            Json(LoginResponse {
                token: login.token,
                username: login.username,
                display_name: login.display_name,
                role: login.role.as_str(),
                expires_in_seconds: state.ttl_ms / 1000,
            }),
        )
            .into_response(),
        Ok(Err(error)) => {
            let (status, code) = status_for(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Err(_) => (
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(ErrorResponse {
                error: "internal_error",
            }),
        )
            .into_response(),
    }
}

async fn create_order(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(request): Json<CreateOrderRequest>,
) -> impl IntoResponse {
    let worker = state.clone();
    let authorization = bearer(&headers);
    let result = tokio::task::spawn_blocking(move || -> Result<Order, ApiError> {
        let mut conn = worker
            .db
            .lock()
            .map_err(|_| ApiError::Auth(AuthError::DirectoryUnavailable("lock".to_string())))?;
        let now = db::now_ms();
        let user = auth::current_user(&conn, authorization.as_deref(), now)?;
        let input = DraftInput {
            customer: request.customer,
            performer_username: request.performer_username,
            performer_display_name: request.performer_display_name,
            received_at: request.received_at,
            length_mm: request.length_mm,
            width_mm: request.width_mm,
            quantity: request.quantity,
            printer_id: request.printer_id,
            material_id: request.material_id,
            file_rel_path: request.file_rel_path,
            dim_unit: request.dim_unit,
            area_unit: request.area_unit,
        };
        let order = orders::create_draft(&mut conn, &user, input, &worker.allowed_extensions, now)?;
        Ok(order)
    })
    .await;

    match result {
        Ok(Ok(order)) => (StatusCode::CREATED, Json(order)).into_response(),
        Ok(Err(ApiError::Auth(error))) => {
            let (status, code) = status_for(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Ok(Err(ApiError::Order(error))) => {
            let (status, code) = status_for_order(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Err(_) => (
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(ErrorResponse {
                error: "internal_error",
            }),
        )
            .into_response(),
    }
}

#[derive(Deserialize)]
pub struct FinalizeRequest {
    pub period: String,
}

#[derive(Serialize)]
pub struct FinalizeResponse {
    pub id: i64,
    pub version: i64,
}

async fn finalize_report(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(request): Json<FinalizeRequest>,
) -> impl IntoResponse {
    let worker = state.clone();
    let authorization = bearer(&headers);
    let result = tokio::task::spawn_blocking(move || -> Result<crate::reports::Report, AuthOrReport> {
        let mut conn = worker
            .db
            .lock()
            .map_err(|_| AuthOrReport::Auth(AuthError::DirectoryUnavailable("lock".to_string())))?;
        let now = db::now_ms();
        let user = auth::current_user(&conn, authorization.as_deref(), now)?;
        let report = crate::reports::finalize(&mut conn, &user, &request.period, now)?;
        Ok(report)
    })
    .await;

    match result {
        Ok(Ok(report)) => (
            StatusCode::CREATED,
            Json(FinalizeResponse {
                id: report.id,
                version: report.version,
            }),
        )
            .into_response(),
        Ok(Err(AuthOrReport::Auth(error))) => {
            let (status, code) = status_for(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Ok(Err(AuthOrReport::Report(error))) => {
            let (status, code) = status_for_report(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Err(_) => internal_error(),
    }
}

async fn export_report(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    axum::extract::Path(id): axum::extract::Path<i64>,
) -> impl IntoResponse {
    let worker = state.clone();
    let authorization = bearer(&headers);
    let result = tokio::task::spawn_blocking(move || -> Result<String, AuthOrReport> {
        let conn = worker
            .db
            .lock()
            .map_err(|_| AuthOrReport::Auth(AuthError::DirectoryUnavailable("lock".to_string())))?;
        let now = db::now_ms();
        let _user = auth::current_user(&conn, authorization.as_deref(), now)?;
        Ok(crate::reports::export_csv(&conn, id)?)
    })
    .await;

    match result {
        Ok(Ok(csv)) => (
            StatusCode::OK,
            [(axum::http::header::CONTENT_TYPE, "text/csv; charset=utf-8")],
            csv,
        )
            .into_response(),
        Ok(Err(AuthOrReport::Auth(error))) => {
            let (status, code) = status_for(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Ok(Err(AuthOrReport::Report(error))) => {
            let (status, code) = status_for_report(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Err(_) => internal_error(),
    }
}

enum AuthOrReport {
    Auth(AuthError),
    Report(crate::reports::ReportError),
}

impl From<AuthError> for AuthOrReport {
    fn from(error: AuthError) -> Self {
        Self::Auth(error)
    }
}

impl From<crate::reports::ReportError> for AuthOrReport {
    fn from(error: crate::reports::ReportError) -> Self {
        Self::Report(error)
    }
}

fn status_for_report(error: &crate::reports::ReportError) -> (StatusCode, &'static str) {
    use crate::reports::ReportError;
    match error {
        ReportError::Forbidden => (StatusCode::FORBIDDEN, "forbidden"),
        ReportError::Invalid(message) => (StatusCode::UNPROCESSABLE_ENTITY, message),
        ReportError::NotFound => (StatusCode::NOT_FOUND, "report_not_found"),
        ReportError::Sqlite(_) => (StatusCode::INTERNAL_SERVER_ERROR, "internal_error"),
    }
}

fn internal_error() -> axum::response::Response {
    (
        StatusCode::INTERNAL_SERVER_ERROR,
        Json(ErrorResponse {
            error: "internal_error",
        }),
    )
        .into_response()
}

async fn register_device(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(request): Json<DeviceRequest>,
) -> impl IntoResponse {
    let worker = state.clone();
    let authorization = bearer(&headers);
    let result = tokio::task::spawn_blocking(move || -> Result<i64, ApiError> {
        let conn = worker
            .db
            .lock()
            .map_err(|_| ApiError::Auth(AuthError::DirectoryUnavailable("lock".to_string())))?;
        let now = db::now_ms();
        let user = auth::current_user(&conn, authorization.as_deref(), now)?;
        let device_id = crate::delivery::register_device(&conn, &user.username, &request.name, now)?;
        Ok(device_id)
    })
    .await;

    match result {
        Ok(Ok(device_id)) => (StatusCode::CREATED, Json(DeviceResponse { device_id })).into_response(),
        Ok(Err(ApiError::Auth(error))) => {
            let (status, code) = status_for(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Ok(Err(ApiError::Order(error))) => {
            let (status, code) = status_for_order(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Err(_) => (
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(ErrorResponse {
                error: "internal_error",
            }),
        )
            .into_response(),
    }
}

async fn run_command(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Json(envelope): Json<Envelope>,
) -> impl IntoResponse {
    let worker = state.clone();
    let authorization = bearer(&headers);
    let event_kind = envelope.kind.clone();
    let event_order = envelope.payload.get("order_id").and_then(|value| value.as_i64());
    let result = tokio::task::spawn_blocking(move || -> Result<serde_json::Value, ApiError> {
        let mut conn = worker
            .db
            .lock()
            .map_err(|_| ApiError::Auth(AuthError::DirectoryUnavailable("lock".to_string())))?;
        let now = db::now_ms();
        let user = auth::current_user(&conn, authorization.as_deref(), now)?;
        let context = commands::Context {
            user: &user,
            allowed_extensions: &worker.allowed_extensions,
            audit_path: Some(worker.audit_path.as_path()),
            now_ms: now,
        };
        Ok(commands::run(&mut conn, &context, &envelope)?)
    })
    .await;

    match result {
        Ok(Ok(value)) => {
            if let Some(order_id) = event_order {
                let _ = state.hub.send(crate::ws::Event {
                    order_id,
                    kind: event_kind,
                });
            }
            (StatusCode::OK, Json(value)).into_response()
        }
        Ok(Err(ApiError::Auth(error))) => {
            let (status, code) = status_for(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Ok(Err(ApiError::Order(error))) => {
            let (status, code) = status_for_order(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Err(_) => (
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(ErrorResponse {
                error: "internal_error",
            }),
        )
            .into_response(),
    }
}

async fn list_orders(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    axum::extract::Query(params): axum::extract::Query<ListParams>,
) -> impl IntoResponse {
    let worker = state.clone();
    let authorization = bearer(&headers);
    let result = tokio::task::spawn_blocking(move || -> Result<Vec<Order>, ApiError> {
        let conn = worker
            .db
            .lock()
            .map_err(|_| ApiError::Auth(AuthError::DirectoryUnavailable("lock".to_string())))?;
        let now = db::now_ms();
        let user = auth::current_user(&conn, authorization.as_deref(), now)?;
        let query = ListQuery {
            q: params.q,
            limit: params.limit.unwrap_or(50),
            offset: params.offset.unwrap_or(0),
        };
        Ok(orders::list(&conn, &user, &query)?)
    })
    .await;

    match result {
        Ok(Ok(orders)) => (StatusCode::OK, Json(orders)).into_response(),
        Ok(Err(ApiError::Auth(error))) => {
            let (status, code) = status_for(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Ok(Err(ApiError::Order(error))) => {
            let (status, code) = status_for_order(&error);
            (status, Json(ErrorResponse { error: code })).into_response()
        }
        Err(_) => (
            StatusCode::INTERNAL_SERVER_ERROR,
            Json(ErrorResponse {
                error: "internal_error",
            }),
        )
            .into_response(),
    }
}

#[cfg(test)]
mod tests {
    use super::{status_for, status_for_order};
    use crate::auth::AuthError;
    use crate::orders::OrderError;
    use axum::http::StatusCode;

    #[test]
    fn credential_problems_are_401_and_hide_the_reason() {
        for error in [
            AuthError::InvalidCredentials,
            AuthError::UnknownUser,
            AuthError::UnmappedOu,
        ] {
            assert_eq!(status_for(&error).0, StatusCode::UNAUTHORIZED);
        }
    }

    #[test]
    fn a_locked_account_and_a_directory_outage_are_distinct() {
        assert_eq!(status_for(&AuthError::Locked).0, StatusCode::LOCKED);
        assert_eq!(
            status_for(&AuthError::DirectoryUnavailable("down".to_string())).0,
            StatusCode::SERVICE_UNAVAILABLE
        );
    }

    #[test]
    fn order_errors_map_to_specific_statuses() {
        assert_eq!(status_for_order(&OrderError::Forbidden).0, StatusCode::FORBIDDEN);
        assert_eq!(
            status_for_order(&OrderError::Invalid("bad path")).0,
            StatusCode::UNPROCESSABLE_ENTITY
        );
        assert_eq!(status_for_order(&OrderError::NotFound).0, StatusCode::NOT_FOUND);
    }
}
