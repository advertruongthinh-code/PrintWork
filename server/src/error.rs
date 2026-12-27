//! Standardized HTTP error responses with closed ASCII error codes.

use axum::Json;
use axum::http::{HeaderValue, StatusCode, header};
use axum::response::{IntoResponse, Response};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ErrorCode {
    ValidationFailed,
    FileTooLongOrInvalid,
    DeviceKeyRequired,
    DeviceKeyInvalid,
    AdInvalidCredentials,
    SessionExpired,
    SessionRevoked,
    AdRoleUnmapped,
    AdRoleConflict,
    ForbiddenRole,
    NetworkZoneForbidden,
    DeliveryDeviceMismatch,
    OrderNotFound,
    CatalogItemNotFound,
    DeliveryNotFound,
    RevisionConflict,
    RoleMappingDrift,
    FileVersionConflict,
    OfflineCompleteConflict,
    BatchPayloadMismatch,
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
    ThumbnailKeyChanged,
    ThumbnailUnsupportedFormat,
    ThumbnailDecodeFailed,
    ThumbnailQueueFull,
    ThumbnailUnavailable,
}

impl ErrorCode {
    pub const ALL: [Self; 39] = [
        Self::ValidationFailed,
        Self::FileTooLongOrInvalid,
        Self::DeviceKeyRequired,
        Self::DeviceKeyInvalid,
        Self::AdInvalidCredentials,
        Self::SessionExpired,
        Self::SessionRevoked,
        Self::AdRoleUnmapped,
        Self::AdRoleConflict,
        Self::ForbiddenRole,
        Self::NetworkZoneForbidden,
        Self::DeliveryDeviceMismatch,
        Self::OrderNotFound,
        Self::CatalogItemNotFound,
        Self::DeliveryNotFound,
        Self::RevisionConflict,
        Self::RoleMappingDrift,
        Self::FileVersionConflict,
        Self::OfflineCompleteConflict,
        Self::BatchPayloadMismatch,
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
        Self::ThumbnailKeyChanged,
        Self::ThumbnailUnsupportedFormat,
        Self::ThumbnailDecodeFailed,
        Self::ThumbnailQueueFull,
        Self::ThumbnailUnavailable,
    ];

    pub const fn http_status(self) -> StatusCode {
        match self {
            Self::ValidationFailed | Self::FileTooLongOrInvalid => StatusCode::BAD_REQUEST,
            Self::DeviceKeyRequired
            | Self::DeviceKeyInvalid
            | Self::AdInvalidCredentials
            | Self::SessionExpired
            | Self::SessionRevoked => StatusCode::UNAUTHORIZED,
            Self::AdRoleUnmapped
            | Self::AdRoleConflict
            | Self::ForbiddenRole
            | Self::NetworkZoneForbidden
            | Self::DeliveryDeviceMismatch => StatusCode::FORBIDDEN,
            Self::OrderNotFound | Self::CatalogItemNotFound | Self::DeliveryNotFound => {
                StatusCode::NOT_FOUND
            }
            Self::RevisionConflict
            | Self::RoleMappingDrift
            | Self::FileVersionConflict
            | Self::OfflineCompleteConflict
            | Self::BatchPayloadMismatch
            | Self::DeploymentMismatch
            | Self::ThumbnailKeyChanged => StatusCode::CONFLICT,
            Self::RollWidthExceeded
            | Self::MaterialIncompatible
            | Self::PrinterChangeForbiddenAfterPublish
            | Self::OrderImmutableInStatus
            | Self::FileWritingInProgress
            | Self::FileAlreadyAttached
            | Self::FileMissingForOperation
            | Self::ThumbnailUnsupportedFormat
            | Self::ThumbnailDecodeFailed => StatusCode::UNPROCESSABLE_ENTITY,
            Self::AdAccountLocked => StatusCode::LOCKED,
            Self::ClientUpgradeRequired => StatusCode::UPGRADE_REQUIRED,
            Self::AuthRateLimited => StatusCode::TOO_MANY_REQUESTS,
            Self::InternalError => StatusCode::INTERNAL_SERVER_ERROR,
            Self::AdUnavailable
            | Self::ManifestUnavailable
            | Self::ThumbnailQueueFull
            | Self::ThumbnailUnavailable => StatusCode::SERVICE_UNAVAILABLE,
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
            Self::AdRoleUnmapped => "ad_role_unmapped",
            Self::AdRoleConflict => "ad_role_conflict",
            Self::ForbiddenRole => "forbidden_role",
            Self::NetworkZoneForbidden => "network_zone_forbidden",
            Self::DeliveryDeviceMismatch => "delivery_device_mismatch",
            Self::OrderNotFound => "order_not_found",
            Self::CatalogItemNotFound => "catalog_item_not_found",
            Self::DeliveryNotFound => "delivery_not_found",
            Self::RevisionConflict => "revision_conflict",
            Self::RoleMappingDrift => "role_mapping_drift",
            Self::FileVersionConflict => "file_version_conflict",
            Self::OfflineCompleteConflict => "offline_complete_conflict",
            Self::BatchPayloadMismatch => "batch_payload_mismatch",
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
            Self::ThumbnailKeyChanged => "thumbnail_key_changed",
            Self::ThumbnailUnsupportedFormat => "thumbnail_unsupported_format",
            Self::ThumbnailDecodeFailed => "thumbnail_decode_failed",
            Self::ThumbnailQueueFull => "thumbnail_queue_full",
            Self::ThumbnailUnavailable => "thumbnail_unavailable",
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

/// Thumbnail-specific HTTP error response mapping `FileMissingForOperation` to `404` and
/// optionally attaching `Retry-After` without changing write-route `422` behavior.
pub struct ThumbnailHttpResponse {
    pub error: AppError,
    pub retry_after_secs: Option<u64>,
}

impl ThumbnailHttpResponse {
    pub fn new(error: AppError, retry_after_secs: Option<u64>) -> Self {
        Self {
            error,
            retry_after_secs,
        }
    }
}

impl IntoResponse for ThumbnailHttpResponse {
    fn into_response(self) -> Response {
        let status = match self.error.code {
            ErrorCode::FileMissingForOperation => StatusCode::NOT_FOUND,
            other => other.http_status(),
        };
        let mut resp = (
            status,
            Json(ErrorBody {
                error_code: self.error.code,
                message: &self.error.message,
            }),
        )
            .into_response();
        if let Some(secs) = self.retry_after_secs
            && let Ok(val) = HeaderValue::from_str(&secs.max(1).to_string())
        {
            resp.headers_mut().insert(header::RETRY_AFTER, val);
        }
        resp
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
        assert_eq!(
            ErrorCode::RoleMappingDrift.http_status(),
            StatusCode::CONFLICT
        );
        assert_eq!(ErrorCode::AdAccountLocked.http_status(), StatusCode::LOCKED);
        assert_eq!(
            ErrorCode::DeliveryNotFound.http_status(),
            StatusCode::NOT_FOUND
        );
        assert_eq!(
            ErrorCode::DeliveryDeviceMismatch.http_status(),
            StatusCode::FORBIDDEN
        );
        assert_eq!(
            ErrorCode::AuthRateLimited.http_status(),
            StatusCode::TOO_MANY_REQUESTS
        );
        assert_eq!(
            ErrorCode::ThumbnailKeyChanged.http_status(),
            StatusCode::CONFLICT
        );
        assert_eq!(
            ErrorCode::ThumbnailUnsupportedFormat.http_status(),
            StatusCode::UNPROCESSABLE_ENTITY
        );
        assert_eq!(
            ErrorCode::ThumbnailDecodeFailed.http_status(),
            StatusCode::UNPROCESSABLE_ENTITY
        );
        assert_eq!(
            ErrorCode::ThumbnailQueueFull.http_status(),
            StatusCode::SERVICE_UNAVAILABLE
        );
        assert_eq!(
            ErrorCode::ThumbnailUnavailable.http_status(),
            StatusCode::SERVICE_UNAVAILABLE
        );
        let thumb_missing = ThumbnailHttpResponse::new(
            AppError::new(ErrorCode::FileMissingForOperation, "missing"),
            None,
        )
        .into_response();
        assert_eq!(thumb_missing.status(), StatusCode::NOT_FOUND);
        assert_eq!(
            ErrorCode::FileMissingForOperation.http_status(),
            StatusCode::UNPROCESSABLE_ENTITY
        );
    }
}
