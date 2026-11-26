//! Order event audit logging helpers.

use rusqlite::{Connection, Transaction, params};

use serde::Serialize;

use crate::domain::{EventType, ReasonCode};
use crate::error::AppError;

use super::Db;
use super::orders::OrderEventRecord;

#[derive(Debug, Clone, Serialize)]
pub struct DeletionAuditRecord {
    pub id: i64,
    pub order_id: i64,
    pub order_code: String,
    pub deleted_by_username: String,
    pub deleted_by_display_name: String,
    pub reason: Option<String>,
    pub snapshot_json: String,
    pub deleted_at: i64,
}

impl Db {
    pub fn list_deletion_audit_logs(&self) -> Result<Vec<DeletionAuditRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, order_id, order_code, deleted_by_username, deleted_by_display_name,
                    reason, snapshot_json, deleted_at
             FROM deletion_audit_log
             ORDER BY deleted_at DESC, id DESC",
        )?;
        let rows = stmt
            .query_map([], |row| {
                Ok(DeletionAuditRecord {
                    id: row.get(0)?,
                    order_id: row.get(1)?,
                    order_code: row.get(2)?,
                    deleted_by_username: row.get(3)?,
                    deleted_by_display_name: row.get(4)?,
                    reason: row.get(5)?,
                    snapshot_json: row.get(6)?,
                    deleted_at: row.get(7)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn insert_deletion_audit_log(
    tx: &Transaction<'_>,
    order_id: i64,
    order_code: &str,
    deleted_by_username: &str,
    deleted_by_display_name: &str,
    reason: Option<&str>,
    snapshot_json: &str,
    deleted_at: i64,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT INTO deletion_audit_log (
            order_id, order_code, deleted_by_username, deleted_by_display_name,
            reason, snapshot_json, deleted_at
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
        params![
            order_id,
            order_code,
            deleted_by_username,
            deleted_by_display_name,
            reason,
            snapshot_json,
            deleted_at
        ],
    )?;
    Ok(())
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn insert_event(
    tx: &Transaction<'_>,
    order_id: i64,
    event_type: EventType,
    actor_username: &str,
    actor_display_name: &str,
    reason_code: Option<ReasonCode>,
    reason_text: Option<&str>,
    before_json: Option<&str>,
    after_json: Option<&str>,
    created_at: i64,
) -> Result<(), AppError> {
    insert_event_with_op(
        tx,
        order_id,
        event_type,
        actor_username,
        actor_display_name,
        reason_code,
        reason_text,
        before_json,
        after_json,
        created_at,
        None,
    )
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn insert_event_with_op(
    tx: &Transaction<'_>,
    order_id: i64,
    event_type: EventType,
    actor_username: &str,
    actor_display_name: &str,
    reason_code: Option<ReasonCode>,
    reason_text: Option<&str>,
    before_json: Option<&str>,
    after_json: Option<&str>,
    created_at: i64,
    client_op_id: Option<&str>,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT INTO order_events (
            order_id, event_type, actor_username, actor_display_name,
            reason_code, reason_text, before_json, after_json, client_op_id, created_at
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
        params![
            order_id,
            event_type.as_str(),
            actor_username,
            actor_display_name,
            reason_code.map(|r| r.as_str()),
            reason_text,
            before_json,
            after_json,
            client_op_id,
            created_at
        ],
    )?;
    Ok(())
}

pub(crate) fn load_order_events(
    conn: &Connection,
    order_id: i64,
) -> Result<Vec<OrderEventRecord>, AppError> {
    let mut stmt = conn.prepare(
        "SELECT id, order_id, event_type, actor_username, actor_display_name,
                reason_code, reason_text, before_json, after_json, created_at
         FROM order_events WHERE order_id = ?1 ORDER BY created_at ASC, id ASC",
    )?;
    let rows = stmt
        .query_map(params![order_id], |row| {
            Ok(OrderEventRecord {
                id: row.get(0)?,
                order_id: row.get(1)?,
                event_type: row.get(2)?,
                actor_username: row.get(3)?,
                actor_display_name: row.get(4)?,
                reason_code: row.get(5)?,
                reason_text: row.get(6)?,
                before_json: row.get(7)?,
                after_json: row.get(8)?,
                created_at: row.get(9)?,
            })
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}
