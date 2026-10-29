//! Command envelope: every business change carries a `command_id` so a retry
//! returns the stored result instead of applying twice.

use std::path::Path;

use rusqlite::{Connection, OptionalExtension, params};
use serde::Deserialize;
use serde_json::{Value, json};

use crate::auth::CurrentUser;
use crate::orders::{self, DraftInput, OrderError, Reason};

#[derive(Debug, Deserialize)]
pub struct Envelope {
    pub command_id: String,
    #[serde(rename = "type")]
    pub kind: String,
    pub expected_status: Option<String>,
    pub expected_published: Option<bool>,
    #[serde(default)]
    pub payload: Value,
}

pub struct Context<'a> {
    pub user: &'a CurrentUser,
    pub allowed_extensions: &'a [String],
    pub audit_path: Option<&'a Path>,
    pub now_ms: i64,
}

pub fn run(
    conn: &mut Connection,
    context: &Context<'_>,
    envelope: &Envelope,
) -> Result<Value, OrderError> {
    if let Some(stored) = stored_result(conn, &envelope.command_id)? {
        return Ok(stored);
    }

    let order_id = envelope.payload.get("order_id").and_then(Value::as_i64);
    if let Some(id) = order_id {
        check_expected(conn, id, envelope)?;
    }

    let result = dispatch(conn, context, envelope, order_id)?;
    let payload = serde_json::to_string(&envelope.payload).unwrap_or_default();
    let stored = serde_json::to_string(&result).unwrap_or_default();
    conn.execute(
        "INSERT INTO commands (command_id, type, order_id, payload_json, actor, applied_at, result)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
        params![
            envelope.command_id,
            envelope.kind,
            order_id,
            payload,
            context.user.username,
            context.now_ms,
            stored
        ],
    )?;
    Ok(result)
}

fn stored_result(conn: &Connection, command_id: &str) -> Result<Option<Value>, OrderError> {
    let stored: Option<Option<String>> = conn
        .query_row(
            "SELECT result FROM commands WHERE command_id = ?1",
            [command_id],
            |row| row.get(0),
        )
        .optional()?;
    Ok(stored.map(|value| {
        value
            .and_then(|text| serde_json::from_str(&text).ok())
            .unwrap_or(Value::Null)
    }))
}

fn check_expected(conn: &Connection, order_id: i64, envelope: &Envelope) -> Result<(), OrderError> {
    let order = orders::get(conn, order_id)?.ok_or(OrderError::NotFound)?;
    if let Some(expected) = envelope.expected_status.as_deref() {
        if order.status != expected {
            return Err(OrderError::Rule("expected status does not match"));
        }
    }
    if let Some(expected) = envelope.expected_published {
        if order.published_at.is_some() != expected {
            return Err(OrderError::Rule("expected publication state does not match"));
        }
    }
    Ok(())
}

fn dispatch(
    conn: &mut Connection,
    context: &Context<'_>,
    envelope: &Envelope,
    order_id: Option<i64>,
) -> Result<Value, OrderError> {
    let payload = &envelope.payload;
    let order_id = order_id.ok_or(OrderError::Invalid("order_id is required"))?;

    match envelope.kind.as_str() {
        "publish_order" => {
            let order = orders::publish(conn, context.user, order_id, &envelope.command_id, context.now_ms)?;
            Ok(serde_json::to_value(order).unwrap_or(Value::Null))
        }
        "change_status" => {
            let to_status = payload
                .get("to_status")
                .and_then(Value::as_str)
                .ok_or(OrderError::Invalid("to_status is required"))?;
            let reason = reason_from(payload);
            let order = orders::change_status(
                conn,
                context.user,
                order_id,
                to_status,
                &reason,
                &envelope.command_id,
                context.now_ms,
            )?;
            Ok(serde_json::to_value(order).unwrap_or(Value::Null))
        }
        "update_order" => {
            let reason = reason_from(payload);
            let input = input_from(payload);
            let order = orders::update_fields(
                conn,
                context.user,
                order_id,
                input,
                &reason,
                &envelope.command_id,
                context.allowed_extensions,
                context.now_ms,
            )?;
            Ok(serde_json::to_value(order).unwrap_or(Value::Null))
        }
        "delete_order" => {
            let reason_code = payload
                .get("reason_code")
                .and_then(Value::as_str)
                .ok_or(OrderError::Invalid("reason_code is required"))?;
            let reason_label = payload
                .get("reason_label")
                .and_then(Value::as_str)
                .ok_or(OrderError::Invalid("reason_label is required"))?;
            orders::delete(
                conn,
                context.user,
                order_id,
                reason_code,
                reason_label,
                &envelope.command_id,
                context.audit_path,
                context.now_ms,
            )?;
            Ok(json!({ "deleted": true }))
        }
        _ => Err(OrderError::Invalid("unknown command type")),
    }
}

fn reason_from(payload: &Value) -> Reason {
    Reason {
        code: payload
            .get("reason_code")
            .and_then(Value::as_str)
            .map(str::to_string),
        label: payload
            .get("reason_label")
            .and_then(Value::as_str)
            .map(str::to_string),
    }
}

fn input_from(payload: &Value) -> DraftInput {
    let text = |key: &str| {
        payload
            .get(key)
            .and_then(Value::as_str)
            .map(str::to_string)
    };
    let number = |key: &str| payload.get(key).and_then(Value::as_i64);
    DraftInput {
        customer: text("customer"),
        performer_username: text("performer_username"),
        performer_display_name: text("performer_display_name"),
        received_at: number("received_at"),
        length_mm: number("length_mm"),
        width_mm: number("width_mm"),
        quantity: number("quantity"),
        printer_id: number("printer_id"),
        material_id: number("material_id"),
        file_rel_path: text("file_rel_path"),
        dim_unit: text("dim_unit"),
        area_unit: text("area_unit"),
    }
}
