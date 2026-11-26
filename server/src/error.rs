//! Standardized HTTP error responses with closed ASCII error codes.

use axum::Json;
use axum::http::StatusCode;
use axum::response::{IntoResponse, Response};
use serde::Serialize;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum ErrorCode {
    ValidationFailed,
    FileTooLongOrInvalid,
    DeviceKeyRequired,
    DeviceKeyInvalid,
    AdInvalidCredentials,
    SessionExpired,
    SessionRevoked,
    AdOuForbidden,
    ForbiddenRole,
    OrderNotFound,
    CatalogItemNotFound,
    RevisionConflict,
    FileVersionConflict,
    OfflineCompleteConflict,
    DeploymentMismatch,
    RollWidthExceeded,
    MaterialIncompatible,
    PrinterChangeForbiddenAfterPublish,
    OrderImmutableInStatus,
    FileWritingInProgress,
    FileAlreadyAttached,
    FileMissingForOperation,
    AdAccountLocked,
    ClientUpgradeRequired,
    AuthRateLimited,
    InternalError,
    AdUnavailable,
    ManifestUnavailable,
}

impl ErrorCode {
    pub const ALL: [Self; 28] = [
        Self::ValidationFailed,
        Self::FileTooLongOrInvalid,
        Self::DeviceKeyRequired,
        Self::DeviceKeyInvalid,
        Self::AdInvalidCredentials,
        Self::SessionExpired,
        Self::SessionRevoked,
        Self::AdOuForbidden,
        Self::ForbiddenRole,
        Self::OrderNotFound,
        Self::CatalogItemNotFound,
        Self::RevisionConflict,
        Self::FileVersionConflict,
        Self::OfflineCompleteConflict,
        Self::DeploymentMismatch,
        Self::RollWidthExceeded,
        Self::MaterialIncompatible,
        Self::PrinterChangeForbiddenAfterPublish,
        Self::OrderImmutableInStatus,
        Self::FileWritingInProgress,
        Self::FileAlreadyAttached,
        Self::FileMissingForOperation,
        Self::AdAccountLocked,
        Self::ClientUpgradeRequired,
        Self::AuthRateLimited,
        Self::InternalError,
        Self::AdUnavailable,
        Self::ManifestUnavailable,
    ];

    pub const fn http_status(self) -> StatusCode {
        match self {
            Self::ValidationFailed | Self::FileTooLongOrInvalid => StatusCode::BAD_REQUEST,
            Self::DeviceKeyRequired
            | Self::DeviceKeyInvalid
            | Self::AdInvalidCredentials
            | Self::SessionExpired
            | Self::SessionRevoked => StatusCode::UNAUTHORIZED,
            Self::AdOuForbidden | Self::ForbiddenRole => StatusCode::FORBIDDEN,
            Self::OrderNotFound | Self::CatalogItemNotFound => StatusCode::NOT_FOUND,
            Self::RevisionConflict
            | Self::FileVersionConflict
            | Self::OfflineCompleteConflict
            | Self::DeploymentMismatch => StatusCode::CONFLICT,
            Self::RollWidthExceeded
            | Self::MaterialIncompatible
            | Self::PrinterChangeForbiddenAfterPublish
            | Self::OrderImmutableInStatus
            | Self::FileWritingInProgress
            | Self::FileAlreadyAttached
            | Self::FileMissingForOperation => StatusCode::UNPROCESSABLE_ENTITY,
            Self::AdAccountLocked => StatusCode::LOCKED,
            Self::ClientUpgradeRequired => StatusCode::UPGRADE_REQUIRED,
            Self::AuthRateLimited => StatusCode::TOO_MANY_REQUESTS,
            Self::InternalError => StatusCode::INTERNAL_SERVER_ERROR,
            Self::AdUnavailable | Self::ManifestUnavailable => StatusCode::SERVICE_UNAVAILABLE,
        }
    }

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::ValidationFailed => "validation_failed",
            Self::FileTooLongOrInvalid => "file_too_long_or_invalid",
            Self::DeviceKeyRequired => "device_key_required",
            Self::DeviceKeyInvalid => "device_key_invalid",
            Self::AdInvalidCredentials => "ad_invalid_credentials",
            Self::SessionExpired => "session_expired",
            Self::SessionRevoked => "session_revoked",
            Self::AdOuForbidden => "ad_ou_forbidden",
            Self::ForbiddenRole => "forbidden_role",
            Self::OrderNotFound => "order_not_found",
            Self::CatalogItemNotFound => "catalog_item_not_found",
            Self::RevisionConflict => "revision_conflict",
            Self::FileVersionConflict => "file_version_conflict",
            Self::OfflineCompleteConflict => "offline_complete_conflict",
            Self::DeploymentMismatch => "deployment_mismatch",
            Self::RollWidthExceeded => "roll_width_exceeded",
            Self::MaterialIncompatible => "material_incompatible",
            Self::PrinterChangeForbiddenAfterPublish => "printer_change_forbidden_after_publish",
            Self::OrderImmutableInStatus => "order_immutable_in_status",
            Self::FileWritingInProgress => "file_writing_in_progress",
            Self::FileAlreadyAttached => "file_already_attached",
            Self::FileMissingForOperation => "file_missing_for_operation",
            Self::AdAccountLocked => "ad_account_locked",
            Self::ClientUpgradeRequired => "client_upgrade_required",
            Self::AuthRateLimited => "auth_rate_limited",
            Self::InternalError => "internal_error",
            Self::AdUnavailable => "ad_unavailable",
            Self::ManifestUnavailable => "manifest_unavailable",
        }
    }
}

#[derive(Debug, Clone, thiserror::Error)]
#[error("{code:?}: {message}")]
pub struct AppError {
    pub code: ErrorCode,
    pub message: String,
}

#[derive(Debug, Serialize)]
struct ErrorBody<'a> {
    error_code: ErrorCode,
    message: &'a str,
}

impl AppError {
    pub fn new(code: ErrorCode, message: impl Into<String>) -> Self {
        let raw = message.into();
        let ascii_msg = if raw.is_ascii() {
            raw
        } else {
            raw.chars()
                .map(|c| if c.is_ascii() { c } else { '?' })
                .collect()
        };
        Self {
            code,
            message: ascii_msg,
        }
    }

    pub fn validation(message: impl Into<String>) -> Self {
        Self::new(ErrorCode::ValidationFailed, message)
    }

    pub fn internal(message: impl Into<String>) -> Self {
        Self::new(ErrorCode::InternalError, message)
    }
}

impl From<rusqlite::Error> for AppError {
    fn from(err: rusqlite::Error) -> Self {
        Self::internal(format!("database error: {err}"))
    }
}

impl IntoResponse for AppError {
    fn into_response(self) -> Response {
        let status = self.code.http_status();
        let body = Json(ErrorBody {
            error_code: self.code,
            message: &self.message,
        });
        (status, body).into_response()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn all_error_codes_serialize_as_pure_ascii() {
        for code in ErrorCode::ALL {
            let Ok(json) = serde_json::to_string(&code) else {
                panic!("failed to serialize {code:?}");
            };
            let trimmed = json.trim_matches('"');
            assert!(trimmed.is_ascii(), "non-ascii error_code: {trimmed}");
            assert_eq!(trimmed, code.as_str());
        }
    }

    #[test]
    fn error_codes_map_to_locked_http_statuses() {
        assert_eq!(
            ErrorCode::ClientUpgradeRequired.http_status(),
            StatusCode::UPGRADE_REQUIRED
        );
        assert_eq!(
            ErrorCode::PrinterChangeForbiddenAfterPublish.http_status(),
            StatusCode::UNPROCESSABLE_ENTITY
        );
        assert_eq!(
            ErrorCode::RevisionConflict.http_status(),
            StatusCode::CONFLICT
        );
        assert_eq!(ErrorCode::AdAccountLocked.http_status(), StatusCode::LOCKED);
        assert_eq!(
            ErrorCode::AuthRateLimited.http_status(),
            StatusCode::TOO_MANY_REQUESTS
        );
    }
}
