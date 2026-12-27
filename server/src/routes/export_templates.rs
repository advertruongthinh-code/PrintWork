//! Export templates of the signed-in account. No request can name another account.

use axum::Json;
use axum::extract::rejection::JsonRejection;
use axum::extract::{Path, State};
use serde::Serialize;
use uuid::Uuid;

use crate::db::export_templates::ExportTemplate;
use crate::error::AppError;
use crate::routes::{AppState, AuthSession};

/// Holds the largest legal template (28 KB) with every character escaped as `\uXXXX\uXXXX`.
pub const MAX_BODY_BYTES: usize = 32 * 1024;

#[derive(Debug, Serialize)]
pub struct ExportTemplatesResponse {
    templates: Vec<ExportTemplate>,
}

fn parse_id(raw: &str) -> Result<Uuid, AppError> {
    Uuid::parse_str(raw).map_err(|_| AppError::validation("template id must be a UUID"))
}

pub async fn list_export_templates(
    State(state): State<AppState>,
    auth: AuthSession,
) -> Result<Json<ExportTemplatesResponse>, AppError> {
    auth.require_office()?;
    let templates = state.db.export_templates(&auth.username)?;
    Ok(Json(ExportTemplatesResponse { templates }))
}

pub async fn put_export_template(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<String>,
    body: Result<Json<ExportTemplate>, JsonRejection>,
) -> Result<Json<ExportTemplatesResponse>, AppError> {
    auth.require_office()?;
    let id = parse_id(&id)?;
    let Json(template) =
        body.map_err(|_| AppError::validation("body must be a JSON object of at most 32 KiB"))?;
    let templates =
        state
            .db
            .put_export_template(id, template, &auth.username, auth.id, auth.network_zone)?;
    Ok(Json(ExportTemplatesResponse { templates }))
}

pub async fn delete_export_template(
    State(state): State<AppState>,
    auth: AuthSession,
    Path(id): Path<String>,
) -> Result<Json<ExportTemplatesResponse>, AppError> {
    auth.require_office()?;
    let id = parse_id(&id)?;
    let templates =
        state
            .db
            .delete_export_template(id, &auth.username, auth.id, auth.network_zone)?;
    Ok(Json(ExportTemplatesResponse { templates }))
}
