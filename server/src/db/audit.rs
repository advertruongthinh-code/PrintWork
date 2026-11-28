//! Order event audit logging helpers.

use rusqlite::{Connection, Transaction, params};

use serde::Serialize;

use crate::domain::{EventType, NetworkZone, ReasonCode};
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
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
    pub deleted_at: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct AdminAuditRecord {
    pub id: i64,
    pub created_at: i64,
    pub actor_username: String,
    pub action_type: String,
    pub target_type: String,
    pub target_id: String,
    pub network_zone: NetworkZone,
    pub affected_count: Option<i64>,
}

impl Db {
    pub fn list_deletion_audit_logs(&self) -> Result<Vec<DeletionAuditRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, order_id, order_code, deleted_by_username, deleted_by_display_name,
                    reason, snapshot_json, network_zone, deleted_at
             FROM deletion_audit_log
             ORDER BY deleted_at DESC, id DESC",
        )?;
        let rows = stmt
            .query_map([], |row| {
                let zone_str: Option<String> = row.get(7)?;
                Ok(DeletionAuditRecord {
                    id: row.get(0)?,
                    order_id: row.get(1)?,
                    order_code: row.get(2)?,
                    deleted_by_username: row.get(3)?,
                    deleted_by_display_name: row.get(4)?,
                    reason: row.get(5)?,
                    snapshot_json: row.get(6)?,
                    network_zone: zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
                    deleted_at: row.get(8)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }

    pub fn list_admin_audit_logs(&self) -> Result<Vec<AdminAuditRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, created_at, actor_username, action_type, target_type, target_id, network_zone, affected_count
             FROM admin_audit_log
             ORDER BY created_at DESC, id DESC",
        )?;
        let rows = stmt
            .query_map([], |row| {
                let zone_str: String = row.get(6)?;
                Ok(AdminAuditRecord {
                    id: row.get(0)?,
                    created_at: row.get(1)?,
                    actor_username: row.get(2)?,
                    action_type: row.get(3)?,
                    target_type: row.get(4)?,
                    target_id: row.get(5)?,
                    network_zone: NetworkZone::parse(&zone_str).unwrap_or(NetworkZone::OfficeLan),
                    affected_count: row.get(7)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn insert_admin_audit_log(
    tx: &Transaction<'_>,
    actor_username: &str,
    action_type: &str,
    target_type: &str,
    target_id: &str,
    network_zone: NetworkZone,
    affected_count: Option<i64>,
    created_at: i64,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT INTO admin_audit_log (
            created_at, actor_username, action_type, target_type, target_id, network_zone, affected_count
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)",
        params![
            created_at,
            actor_username,
            action_type,
            target_type,
            target_id,
            network_zone.as_str(),
            affected_count
        ],
    )?;
    Ok(())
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
    network_zone: Option<NetworkZone>,
    deleted_at: i64,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT INTO deletion_audit_log (
            order_id, order_code, deleted_by_username, deleted_by_display_name,
            reason, snapshot_json, network_zone, deleted_at
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)",
        params![
            order_id,
            order_code,
            deleted_by_username,
            deleted_by_display_name,
            reason,
            snapshot_json,
            network_zone.map(|z| z.as_str()),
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
    network_zone: Option<NetworkZone>,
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
        network_zone,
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
    network_zone: Option<NetworkZone>,
    created_at: i64,
    client_op_id: Option<&str>,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT INTO order_events (
            order_id, event_type, actor_username, actor_display_name,
            reason_code, reason_text, before_json, after_json, network_zone, client_op_id, created_at
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)",
        params![
            order_id,
            event_type.as_str(),
            actor_username,
            actor_display_name,
            reason_code.map(|r| r.as_str()),
            reason_text,
            before_json,
            after_json,
            network_zone.map(|z| z.as_str()),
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
                reason_code, reason_text, before_json, after_json, network_zone, created_at
         FROM order_events WHERE order_id = ?1 ORDER BY created_at ASC, id ASC",
    )?;
    let rows = stmt
        .query_map(params![order_id], |row| {
            let zone_str: Option<String> = row.get(9)?;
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
                network_zone: zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
                created_at: row.get(10)?,
            })
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}
