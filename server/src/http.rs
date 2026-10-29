//! HTTP surface. Only login and health exist until the order routes land.

use std::sync::{Arc, Mutex};

use axum::{
    Json, Router,
    extract::State,
    http::StatusCode,
    response::IntoResponse,
    routing::{get, post},
};
use rusqlite::Connection;
use serde::{Deserialize, Serialize};

use crate::auth::AuthError;
use crate::db;
use crate::login::LoginService;

pub struct AppState {
    pub db: Mutex<Connection>,
    pub login: Arc<dyn LoginService>,
    pub ttl_ms: i64,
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

pub fn router(state: Arc<AppState>) -> Router {
    Router::new()
        .route("/healthz", get(healthz))
        .route("/api/login", post(login))
        .with_state(state)
}

async fn healthz() -> &'static str {
    "ok"
}

/// Wrong credentials, an unknown user and an unmapped OU all answer the same
/// way; only a locked account and a directory outage are distinguishable.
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

#[cfg(test)]
mod tests {
    use super::status_for;
    use crate::auth::AuthError;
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
}
