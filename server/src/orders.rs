//! Order drafts, listing and prefix search. Publishing, status transitions and
//! versions live in the next slice.

use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};
use serde::Serialize;

use crate::auth::CurrentUser;
use crate::config::Role;
use crate::numbering;

#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct Order {
    pub id: i64,
    pub code: String,
    pub customer: Option<String>,
    pub assignee_username: String,
    pub assignee_display_name: String,
    pub performer_username: Option<String>,
    pub performer_display_name: Option<String>,
    pub received_at: Option<i64>,
    pub published_at: Option<i64>,
    pub done_at: Option<i64>,
    pub status: String,
    pub length_mm: Option<i64>,
    pub width_mm: Option<i64>,
    pub quantity: Option<i64>,
    pub area_mm2: Option<i64>,
    pub area_m2: Option<f64>,
    pub printer_id: Option<i64>,
    pub material_id: Option<i64>,
    pub file_rel_path: Option<String>,
    pub dim_unit: String,
    pub area_unit: String,
    pub created_at: i64,
}

#[derive(Debug, thiserror::Error)]
pub enum OrderError {
    #[error("sqlite error: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("not allowed for this role")]
    Forbidden,
    #[error("{0}")]
    Invalid(&'static str),
    #[error("{0}")]
    Rule(&'static str),
    #[error("order not found")]
    NotFound,
    #[error("order number space exhausted")]
    Exhausted,
}

#[derive(Debug, Clone, Default)]
pub struct Reason {
    pub code: Option<String>,
    pub label: Option<String>,
}

#[derive(Debug, Default)]
pub struct DraftInput {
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

#[derive(Debug)]
pub struct ListQuery {
    pub q: Option<String>,
    pub limit: i64,
    pub offset: i64,
}

impl Default for ListQuery {
    fn default() -> Self {
        Self {
            q: None,
            limit: 50,
            offset: 0,
        }
    }
}

/// Drafts can be incomplete, but anything present must be valid.
pub fn create_draft(
    conn: &mut Connection,
    user: &CurrentUser,
    input: DraftInput,
    allowed_extensions: &[String],
    now_ms: i64,
) -> Result<Order, OrderError> {
    if user.role == Role::Operator {
        return Err(OrderError::Forbidden);
    }
    validate_draft(&input, allowed_extensions)?;

    let year = numbering::year_at(now_ms);
    let tx = conn.transaction_with_behavior(TransactionBehavior::Immediate)?;
    let seq = numbering::allocate(&tx, year).map_err(|error| match error {
        numbering::NumberingError::Exhausted => OrderError::Exhausted,
        numbering::NumberingError::Sqlite(error) => OrderError::Sqlite(error),
    })?;
    let code = numbering::format_code(year, seq);
    let (area_mm2, area_m2) = area_of(input.length_mm, input.width_mm, input.quantity);

    tx.execute(
        "INSERT INTO orders (
            customer, assignee_username, assignee_display_name,
            performer_username, performer_display_name, received_at,
            length_mm, width_mm, quantity, area_mm2, area_m2,
            printer_id, material_id, file_rel_path, dim_unit, area_unit,
            order_year, order_seq, order_code, created_at
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20)",
        params![
            input.customer,
            user.username,
            user.username,
            input.performer_username,
            input.performer_display_name,
            input.received_at,
            input.length_mm,
            input.width_mm,
            input.quantity,
            area_mm2,
            area_m2,
            input.printer_id,
            input.material_id,
            input.file_rel_path,
            input.dim_unit.unwrap_or_else(|| "mm".to_string()),
            input.area_unit.unwrap_or_else(|| "m2".to_string()),
            year,
            seq,
            code,
            now_ms,
        ],
    )?;
    let id = tx.last_insert_rowid();
    tx.execute(
        "INSERT INTO change_log (kind, order_id, order_code, assignee_username, performer_username, occurred_at)
         VALUES ('draft_created', ?1, ?2, ?3, ?4, ?5)",
        params![id, code, user.username, input.performer_username, now_ms],
    )?;
    tx.commit()?;

    get(conn, id)?.ok_or(OrderError::NotFound)
}

pub fn get(conn: &Connection, id: i64) -> Result<Option<Order>, OrderError> {
    let order = conn
        .query_row(
            "SELECT id, order_code, customer, assignee_username, assignee_display_name,
                    performer_username, performer_display_name, received_at, published_at,
                    done_at, status, length_mm, width_mm, quantity, area_mm2, area_m2,
                    printer_id, material_id, file_rel_path, dim_unit, area_unit, created_at
             FROM orders WHERE id = ?1",
            [id],
            row_to_order,
        )
        .optional()?;
    Ok(order)
}

pub fn list(
    conn: &Connection,
    user: &CurrentUser,
    query: &ListQuery,
) -> Result<Vec<Order>, OrderError> {
    let limit = query.limit.clamp(1, 200);
    let offset = query.offset.max(0);

    let mut sql = String::from(
        "SELECT id, order_code, customer, assignee_username, assignee_display_name,
                performer_username, performer_display_name, received_at, published_at,
                done_at, status, length_mm, width_mm, quantity, area_mm2, area_m2,
                printer_id, material_id, file_rel_path, dim_unit, area_unit, created_at
         FROM orders WHERE 1 = 1",
    );
    let mut values: Vec<String> = Vec::new();

    if let Some(prefix) = query.q.as_deref().and_then(numbering::normalize_query) {
        sql.push_str(" AND order_code >= ?");
        values.push(prefix.clone());
        if let Some(upper) = numbering::prefix_upper(&prefix) {
            sql.push_str(" AND order_code < ?");
            values.push(upper);
        }
    }

    match user.role {
        Role::Manager => {}
        Role::Coordinator => {
            sql.push_str(" AND assignee_username = ?");
            values.push(user.username.clone());
        }
        Role::Operator => {
            sql.push_str(" AND performer_username = ?");
            values.push(user.username.clone());
        }
    }

    sql.push_str(" ORDER BY order_year DESC, order_seq DESC LIMIT ? OFFSET ?");
    values.push(limit.to_string());
    values.push(offset.to_string());

    let mut stmt = conn.prepare(&sql)?;
    let rows = stmt.query_map(
        rusqlite::params_from_iter(values.iter().map(String::as_str)),
        row_to_order,
    )?;
    Ok(rows.collect::<Result<Vec<_>, _>>()?)
}

fn row_to_order(row: &rusqlite::Row<'_>) -> rusqlite::Result<Order> {
    Ok(Order {
        id: row.get(0)?,
        code: row.get(1)?,
        customer: row.get(2)?,
        assignee_username: row.get(3)?,
        assignee_display_name: row.get(4)?,
        performer_username: row.get(5)?,
        performer_display_name: row.get(6)?,
        received_at: row.get(7)?,
        published_at: row.get(8)?,
        done_at: row.get(9)?,
        status: row.get(10)?,
        length_mm: row.get(11)?,
        width_mm: row.get(12)?,
        quantity: row.get(13)?,
        area_mm2: row.get(14)?,
        area_m2: row.get(15)?,
        printer_id: row.get(16)?,
        material_id: row.get(17)?,
        file_rel_path: row.get(18)?,
        dim_unit: row.get(19)?,
        area_unit: row.get(20)?,
        created_at: row.get(21)?,
    })
}

/// `area_mm2 = length * width * quantity`; m² is derived once from the integer
/// total so the sum over a report never drifts.
pub fn area_of(
    length_mm: Option<i64>,
    width_mm: Option<i64>,
    quantity: Option<i64>,
) -> (Option<i64>, Option<f64>) {
    match (length_mm, width_mm, quantity) {
        (Some(length), Some(width), Some(quantity)) => {
            let mm2 = length.saturating_mul(width).saturating_mul(quantity);
            let m2 = (mm2 as f64 / 1_000_000.0 * 1_000_000.0).round() / 1_000_000.0;
            (Some(mm2), Some(m2))
        }
        _ => (None, None),
    }
}

fn validate_draft(input: &DraftInput, allowed_extensions: &[String]) -> Result<(), OrderError> {
    if input.length_mm.is_some_and(|value| value <= 0)
        || input.width_mm.is_some_and(|value| value <= 0)
    {
        return Err(OrderError::Invalid("length and width must be positive"));
    }
    if input.quantity.is_some_and(|value| value <= 0) {
        return Err(OrderError::Invalid("quantity must be positive"));
    }
    if let Some(unit) = input.dim_unit.as_deref() {
        if !matches!(unit, "mm" | "cm" | "m") {
            return Err(OrderError::Invalid("unknown dimension unit"));
        }
    }
    if let Some(unit) = input.area_unit.as_deref() {
        if !matches!(unit, "mm2" | "cm2" | "m2") {
            return Err(OrderError::Invalid("unknown area unit"));
        }
    }
    if let Some(path) = input.file_rel_path.as_deref() {
        validate_path(path, allowed_extensions)?;
    }
    Ok(())
}

/// Exactly three relative segments, no traversal, extension in the allowlist.
pub fn validate_path(path: &str, allowed_extensions: &[String]) -> Result<(), OrderError> {
    if path.starts_with('/') || path.contains('\\') || path.contains("..") {
        return Err(OrderError::Invalid("file path must stay inside SanXuat"));
    }
    let segments: Vec<&str> = path.split('/').collect();
    if segments.len() != 3 || segments.iter().any(|segment| segment.is_empty()) {
        return Err(OrderError::Invalid("file path needs exactly three segments"));
    }
    let extension = segments[2]
        .rsplit_once('.')
        .map(|(_, extension)| extension.to_lowercase())
        .unwrap_or_default();
    if extension.is_empty()
        || !allowed_extensions
            .iter()
            .any(|allowed| allowed.trim_start_matches('.').eq_ignore_ascii_case(&extension))
    {
        return Err(OrderError::Invalid("file extension is not allowed"));
    }
    Ok(())
}

pub fn can_see(user: &CurrentUser, order: &Order) -> Result<(), OrderError> {
    match user.role {
        Role::Manager => Ok(()),
        Role::Coordinator if order.assignee_username == user.username => Ok(()),
        Role::Operator if order.performer_username.as_deref() == Some(user.username.as_str()) => {
            Ok(())
        }
        _ => Err(OrderError::Forbidden),
    }
}

fn reason_fields(
    user: &CurrentUser,
    reason: &Reason,
    required: bool,
) -> Result<(Option<String>, Option<String>), OrderError> {
    if user.role == Role::Manager {
        return Ok((
            Some("manager".to_string()),
            Some(format!("Quản lý sản xuất - {}", user.username)),
        ));
    }
    match (&reason.code, &reason.label) {
        (Some(code), Some(label)) if !code.is_empty() && !label.is_empty() => {
            Ok((Some(code.clone()), Some(label.clone())))
        }
        _ if required => Err(OrderError::Rule("a reason is required")),
        _ => Ok((None, None)),
    }
}

/// Publishing is allowed only from an unpublished draft that carries every
/// field the design calls mandatory, fits the printer and matches the material.
pub fn publish(
    conn: &mut Connection,
    user: &CurrentUser,
    order_id: i64,
    command_id: &str,
    now_ms: i64,
) -> Result<Order, OrderError> {
    let order = get(conn, order_id)?.ok_or(OrderError::NotFound)?;
    if user.role == Role::Operator {
        return Err(OrderError::Forbidden);
    }
    can_see(user, &order)?;
    if order.published_at.is_some() {
        return Err(OrderError::Rule("order already published"));
    }
    if order.status != "not_started" {
        return Err(OrderError::Rule("only a draft can be published"));
    }

    let _customer = order.customer.as_deref().ok_or(OrderError::Invalid("customer is required"))?;
    let _performer = order
        .performer_username
        .as_deref()
        .ok_or(OrderError::Invalid("performer is required"))?;
    let _received = order
        .received_at
        .ok_or(OrderError::Invalid("received date is required"))?;
    let length = order.length_mm.ok_or(OrderError::Invalid("length is required"))?;
    let width = order.width_mm.ok_or(OrderError::Invalid("width is required"))?;
    let _quantity = order.quantity.ok_or(OrderError::Invalid("quantity is required"))?;
    let printer_id = order
        .printer_id
        .ok_or(OrderError::Invalid("printer is required"))?;
    let material_id = order
        .material_id
        .ok_or(OrderError::Invalid("material is required"))?;
    let _path = order
        .file_rel_path
        .as_deref()
        .ok_or(OrderError::Invalid("file path is required"))?;

    let max_width: Option<i64> = conn
        .query_row(
            "SELECT max_width_mm FROM printers WHERE id = ?1 AND active = 1",
            [printer_id],
            |row| row.get(0),
        )
        .optional()?;
    let max_width = max_width.ok_or(OrderError::Invalid("printer is not active"))?;
    if length.min(width) > max_width {
        return Err(OrderError::Invalid("order does not fit the printer"));
    }
    let compatible: bool = conn.query_row(
        "SELECT EXISTS(SELECT 1 FROM printer_materials WHERE printer_id = ?1 AND material_id = ?2)",
        [printer_id, material_id],
        |row| row.get(0),
    )?;
    if !compatible {
        return Err(OrderError::Invalid("material is not allowed for this printer"));
    }

    let tx = conn.transaction_with_behavior(TransactionBehavior::Immediate)?;
    tx.execute(
        "UPDATE orders SET published_at = ?1 WHERE id = ?2",
        params![now_ms, order_id],
    )?;
    tx.execute(
        "INSERT INTO change_log (kind, order_id, order_code, assignee_username, performer_username, occurred_at)
         VALUES ('published', ?1, ?2, ?3, ?4, ?5)",
        params![
            order_id,
            order.code,
            order.assignee_username,
            order.performer_username,
            now_ms
        ],
    )?;
    crate::delivery::queue_on_publish(&tx, &order, now_ms)?;
    let _ = command_id;
    tx.commit()?;
    get(conn, order_id)?.ok_or(OrderError::NotFound)
}

/// The six allowed transitions, with the reason rules from the design.
pub fn change_status(
    conn: &mut Connection,
    user: &CurrentUser,
    order_id: i64,
    to_status: &str,
    reason: &Reason,
    command_id: &str,
    now_ms: i64,
) -> Result<Order, OrderError> {
    let order = get(conn, order_id)?.ok_or(OrderError::NotFound)?;
    can_see(user, &order)?;
    let from = order.status.as_str();
    let published = order.published_at.is_some();
    let office = matches!(user.role, Role::Coordinator | Role::Manager);

    let (reason_code, reason_label) = match (from, published, to_status) {
        ("not_started", false, "cancelled") if office => reason_fields(user, reason, false)?,
        ("not_started", true, "done") => {
            if user.role == Role::Operator {
                reason_fields(user, reason, false)?
            } else if office {
                reason_fields(user, reason, true)?
            } else {
                return Err(OrderError::Forbidden);
            }
        }
        ("done", _, "not_started") if office => reason_fields(user, reason, true)?,
        ("not_started", true, "cancelled") if office => reason_fields(user, reason, true)?,
        ("done", _, "cancelled") if office => reason_fields(user, reason, true)?,
        _ => return Err(OrderError::Rule("transition not allowed")),
    };

    let done_at = if to_status == "done" { Some(now_ms) } else { None };
    let tx = conn.transaction_with_behavior(TransactionBehavior::Immediate)?;
    tx.execute(
        "UPDATE orders SET status = ?1, done_at = ?2 WHERE id = ?3",
        params![to_status, done_at, order_id],
    )?;
    tx.execute(
        "INSERT INTO status_events (order_id, from_status, to_status, expected_status,
            reason_code, reason_label, reason_source, actor, occurred_at, command_id)
         VALUES (?1, ?2, ?3, ?2, ?4, ?5, 'CATALOG', ?6, ?7, ?8)",
        params![
            order_id,
            from,
            to_status,
            reason_code,
            reason_label,
            user.username,
            now_ms,
            command_id
        ],
    )?;
    tx.execute(
        "INSERT INTO change_log (kind, order_id, order_code, assignee_username, performer_username, occurred_at)
         VALUES ('status_changed', ?1, ?2, ?3, ?4, ?5)",
        params![
            order_id,
            order.code,
            order.assignee_username,
            order.performer_username,
            now_ms
        ],
    )?;
    tx.commit()?;
    get(conn, order_id)?.ok_or(OrderError::NotFound)
}

/// Edits replace the fields that are present. A draft edit needs no reason and
/// creates no version; an edit after publication stores a snapshot first.
pub fn update_fields(
    conn: &mut Connection,
    user: &CurrentUser,
    order_id: i64,
    input: DraftInput,
    reason: &Reason,
    command_id: &str,
    allowed_extensions: &[String],
    now_ms: i64,
) -> Result<Order, OrderError> {
    let order = get(conn, order_id)?.ok_or(OrderError::NotFound)?;
    can_see(user, &order)?;
    if order.status == "cancelled" {
        return Err(OrderError::Rule("a cancelled order cannot be edited"));
    }
    validate_draft(&input, allowed_extensions)?;

    let published = order.published_at.is_some();
    let (reason_code, reason_label) = if published {
        reason_fields(user, reason, true)?
    } else {
        (None, None)
    };

    let customer = input.customer.or_else(|| order.customer.clone());
    let performer_username = input
        .performer_username
        .or_else(|| order.performer_username.clone());
    let performer_display_name = input
        .performer_display_name
        .or_else(|| order.performer_display_name.clone());
    let received_at = input.received_at.or(order.received_at);
    let length_mm = input.length_mm.or(order.length_mm);
    let width_mm = input.width_mm.or(order.width_mm);
    let quantity = input.quantity.or(order.quantity);
    let area = area_of(length_mm, width_mm, quantity);
    let printer_id = input.printer_id.or(order.printer_id);
    let material_id = input.material_id.or(order.material_id);
    let file_rel_path = input.file_rel_path.or_else(|| order.file_rel_path.clone());
    let dim_unit = input.dim_unit.unwrap_or_else(|| order.dim_unit.clone());
    let area_unit = input.area_unit.unwrap_or_else(|| order.area_unit.clone());

    let tx = conn.transaction_with_behavior(TransactionBehavior::Immediate)?;
    if published {
        let version: i64 = tx.query_row(
            "SELECT COALESCE(MAX(version), 0) + 1 FROM order_versions WHERE order_id = ?1",
            [order_id],
            |row| row.get(0),
        )?;
        let snapshot = serde_json::to_string(&order).unwrap_or_default();
        tx.execute(
            "INSERT INTO order_versions (order_id, version, snapshot_json, reason_code, reason_label, actor, created_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
            params![order_id, version, snapshot, reason_code, reason_label, user.username, now_ms],
        )?;
    }
    tx.execute(
        "UPDATE orders SET customer = ?1, performer_username = ?2, performer_display_name = ?3,
            received_at = ?4, length_mm = ?5, width_mm = ?6, quantity = ?7,
            area_mm2 = ?8, area_m2 = ?9, printer_id = ?10, material_id = ?11,
            file_rel_path = ?12, dim_unit = ?13, area_unit = ?14
         WHERE id = ?15",
        params![
            customer,
            performer_username,
            performer_display_name,
            received_at,
            length_mm,
            width_mm,
            quantity,
            area.0,
            area.1,
            printer_id,
            material_id,
            file_rel_path,
            dim_unit,
            area_unit,
            order_id
        ],
    )?;
    tx.execute(
        "INSERT INTO change_log (kind, order_id, order_code, assignee_username, performer_username, occurred_at)
         VALUES ('edited', ?1, ?2, ?3, ?4, ?5)",
        params![
            order_id,
            order.code,
            order.assignee_username,
            performer_username,
            now_ms
        ],
    )?;
    let _ = command_id;
    tx.commit()?;
    get(conn, order_id)?.ok_or(OrderError::NotFound)
}

/// Only a cancelled order can be deleted; the delete reason must exist in the
/// deletion catalog, and the change log keeps a tombstone for resume.
pub fn delete(
    conn: &mut Connection,
    user: &CurrentUser,
    order_id: i64,
    reason_code: &str,
    reason_label: &str,
    command_id: &str,
    audit_path: Option<&std::path::Path>,
    now_ms: i64,
) -> Result<(), OrderError> {
    let order = get(conn, order_id)?.ok_or(OrderError::NotFound)?;
    if user.role == Role::Operator {
        return Err(OrderError::Forbidden);
    }
    can_see(user, &order)?;
    if order.status != "cancelled" {
        return Err(OrderError::Rule("only a cancelled order can be deleted"));
    }
    let known: bool = conn.query_row(
        "SELECT EXISTS(SELECT 1 FROM reason_catalog WHERE kind = 'delete' AND code = ?1 AND active = 1)",
        [reason_code],
        |row| row.get(0),
    )?;
    if !known {
        return Err(OrderError::Invalid("delete reason is not in the catalog"));
    }

    let tx = conn.transaction_with_behavior(TransactionBehavior::Immediate)?;
    tx.execute(
        "INSERT INTO change_log (kind, order_id, order_code, assignee_username, performer_username, occurred_at)
         VALUES ('deleted', ?1, ?2, ?3, ?4, ?5)",
        params![
            order_id,
            order.code,
            order.assignee_username,
            order.performer_username,
            now_ms
        ],
    )?;
    tx.execute("DELETE FROM orders WHERE id = ?1", [order_id])?;
    tx.commit()?;

    if let Some(path) = audit_path {
        use std::io::Write;
        if let Ok(mut file) = std::fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(path)
        {
            let _ = writeln!(
                file,
                "{} delete order={} code={} actor={} reason={} command={}",
                now_ms, order_id, order.code, user.username, reason_label, command_id
            );
        }
    }
    Ok(())
}
