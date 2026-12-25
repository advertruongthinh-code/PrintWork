//! Delivery waves of an order and the sent/received/seen milestones of each workshop PC (ADR #211).

use rusqlite::{Connection, OptionalExtension, Transaction, params};
use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::domain::{MutationOrigin, NetworkZone, OrderStatus, now_ms};
use crate::error::{AppError, ErrorCode};

use super::Db;
use super::orders::{OrderRecord, load_order_row_including_deleted};
use super::sessions::require_active_session_tx;

/// Device names are self-declared, so one account could otherwise add rows without end.
const MAX_WAVE_DEVICES: i64 = 8;

const DELIVERY_COLUMNS: &str =
    "id, delivery_id, order_id, delivery_seq, file_version, performer_username, device_id,
    sent_at, received_at, seen_at, seen_queued_offline, superseded_at, last_network_zone";

/// One workshop PC in one delivery wave. Internal: routes project it per role before serializing.
#[derive(Debug, Clone)]
pub struct DeliveryRecord {
    pub id: i64,
    pub delivery_id: String,
    pub order_id: i64,
    pub delivery_seq: i64,
    pub file_version: i32,
    pub performer_username: String,
    pub device_id: String,
    pub sent_at: i64,
    pub received_at: Option<i64>,
    pub seen_at: Option<i64>,
    pub seen_queued_offline: bool,
    pub superseded_at: Option<i64>,
    pub last_network_zone: Option<NetworkZone>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DeliveryMilestone {
    Received,
    Seen,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum DeliveryAckStatus {
    Applied,
    AlreadyApplied,
    IgnoredStale,
    Rejected,
}

#[derive(Debug, Clone, Deserialize)]
pub struct DeliveryAckItem {
    pub delivery_id: String,
    pub order_id: i64,
    pub delivery_seq: i64,
    pub file_version: i32,
    pub milestone: DeliveryMilestone,
    #[serde(default)]
    pub queued_offline: bool,
}

#[derive(Debug, Clone, Serialize)]
pub struct DeliveryAckResult {
    pub delivery_id: String,
    pub milestone: DeliveryMilestone,
    pub status: DeliveryAckStatus,
    pub ignored_stale: bool,
    pub revision: Option<i64>,
    pub current_file_version: Option<i32>,
    pub current_delivery_seq: Option<i64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub status_code: Option<u16>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_code: Option<ErrorCode>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
}

/// Device labels that name no real PC: the server default and the client default.
pub fn is_unknown_device(device_id: &str) -> bool {
    device_id.eq_ignore_ascii_case("unknown") || device_id.eq_ignore_ascii_case("pc-unknown")
}

/// Opens the next delivery wave of a published order (no-op on drafts): raises `delivery_seq`, closes the
/// previous wave and creates one row per PC on which the performer still has a live session, newest first
/// up to `MAX_WAVE_DEVICES`.
/// Call it after the caller's own `UPDATE orders`, so the wave carries the new performer and file version.
pub(super) fn start_delivery_wave_tx(
    tx: &Transaction<'_>,
    order_id: i64,
    reason: Option<&str>,
    now: i64,
) -> Result<(), AppError> {
    let wave: Option<(i64, i32, Option<String>)> = tx
        .query_row(
            "UPDATE orders SET delivery_seq = delivery_seq + 1, last_dispatched_at = ?2, last_dispatch_reason = ?3
             WHERE id = ?1 AND published_at IS NOT NULL
             RETURNING delivery_seq, file_version, performer_username",
            params![order_id, now, reason],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
        )
        .optional()?;
    let Some((delivery_seq, file_version, performer)) = wave else {
        return Ok(());
    };
    if let Some(reason) = reason {
        supersede_deliveries_tx(tx, order_id, reason, now)?;
    }
    let devices = tx
        .prepare(
            "SELECT device_id FROM sessions
             WHERE username = ?1 AND role_code = 'operator' AND revoked_at IS NULL AND expires_at > ?2
               AND lower(device_id) NOT IN ('unknown', 'pc-unknown')
             GROUP BY device_id ORDER BY MAX(created_at) DESC, device_id LIMIT ?3",
        )?
        .query_map(params![performer, now, MAX_WAVE_DEVICES], |row| row.get(0))?
        .collect::<Result<Vec<String>, _>>()?;
    for device_id in devices {
        insert_delivery_tx(tx, order_id, delivery_seq, file_version, &device_id, now)?;
    }
    Ok(())
}

/// Closes the open rows of an order. A soft delete always follows a cancel, so it relabels the rows
/// that the cancel closed and keeps their original `superseded_at`.
pub(super) fn supersede_deliveries_tx(
    tx: &Transaction<'_>,
    order_id: i64,
    reason: &str,
    now: i64,
) -> Result<(), AppError> {
    tx.execute(
        "UPDATE order_deliveries
         SET superseded_at = COALESCE(superseded_at, ?2), superseded_reason = ?3
         WHERE order_id = ?1 AND (superseded_at IS NULL OR superseded_reason = 'cancelled')",
        params![order_id, now, reason],
    )?;
    Ok(())
}

fn insert_delivery_tx(
    tx: &Transaction<'_>,
    order_id: i64,
    delivery_seq: i64,
    file_version: i32,
    device_id: &str,
    now: i64,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT INTO order_deliveries (delivery_id, order_id, delivery_seq, file_version, performer_username, device_id, sent_at)
         SELECT ?1, id, ?3, ?4, performer_username, ?5, ?6 FROM orders WHERE id = ?2
         ON CONFLICT(order_id, delivery_seq, device_id) DO NOTHING",
        params![
            Uuid::new_v4().to_string(),
            order_id,
            delivery_seq,
            file_version,
            device_id,
            now
        ],
    )?;
    Ok(())
}

/// Pending published orders of `username` whose current wave has no row for `device_id` and is not full.
fn missing_deliveries(
    conn: &Connection,
    username: &str,
    device_id: &str,
) -> Result<Vec<(i64, i64, i32)>, AppError> {
    let rows = conn
        .prepare(
            "SELECT o.id, o.delivery_seq, o.file_version FROM orders o
             WHERE o.performer_username = ?1 AND o.status = 'pending' AND o.deleted_at IS NULL
               AND o.published_at IS NOT NULL AND o.delivery_seq >= 1
               AND NOT EXISTS (
                   SELECT 1 FROM order_deliveries d
                   WHERE d.order_id = o.id AND d.delivery_seq = o.delivery_seq AND d.device_id = ?2
               )
               AND (
                   SELECT COUNT(*) FROM order_deliveries d
                   WHERE d.order_id = o.id AND d.delivery_seq = o.delivery_seq
               ) < ?3",
        )?
        .query_map(params![username, device_id, MAX_WAVE_DEVICES], |row| {
            Ok((row.get(0)?, row.get(1)?, row.get(2)?))
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}

/// Loads the rows of each order's current wave, sorted by device.
pub(super) fn attach_current_deliveries(
    conn: &Connection,
    orders: &mut [OrderRecord],
) -> Result<(), AppError> {
    let mut stmt = conn.prepare(&format!(
        "SELECT {DELIVERY_COLUMNS} FROM order_deliveries
         WHERE order_id = ?1 AND delivery_seq = ?2 ORDER BY device_id ASC"
    ))?;
    for order in orders {
        order.deliveries = stmt
            .query_map(params![order.id, order.delivery_seq], map_delivery_row)?
            .collect::<Result<Vec<_>, _>>()?;
    }
    Ok(())
}

/// The legacy `POST /api/orders/{id}/seen` on the caller's own PC; returns true when its row was just marked.
pub(super) fn mark_session_device_seen_tx(
    tx: &Transaction<'_>,
    order: &OrderRecord,
    origin: MutationOrigin,
    now: i64,
) -> Result<bool, AppError> {
    let changed = tx.execute(
        "UPDATE order_deliveries
         SET received_at = COALESCE(received_at, ?1), seen_at = ?1, last_network_zone = ?2
         WHERE order_id = ?3 AND delivery_seq = ?4
           AND device_id = (SELECT device_id FROM sessions WHERE id = ?5)
           AND superseded_at IS NULL AND seen_at IS NULL",
        params![
            now,
            origin.zone.as_str(),
            order.id,
            order.delivery_seq,
            origin.session_id
        ],
    )?;
    Ok(changed > 0)
}

impl Db {
    /// Creates the delivery rows that a PC signed in after the dispatch is missing.
    pub fn ensure_deliveries_for_device(
        &self,
        username: &str,
        device_id: &str,
        session_id: i64,
    ) -> Result<(), AppError> {
        if is_unknown_device(device_id) {
            return Ok(());
        }
        let mut conn = self.lock()?;
        if missing_deliveries(&conn, username, device_id)?.is_empty() {
            return Ok(());
        }
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let now = now_ms();
        require_active_session_tx(&tx, session_id, now)?;
        for (order_id, delivery_seq, file_version) in missing_deliveries(&tx, username, device_id)?
        {
            insert_delivery_tx(&tx, order_id, delivery_seq, file_version, device_id, now)?;
        }
        tx.commit()?;
        Ok(())
    }

    /// Records `received`/`seen` milestones, one result per item in request order.
    pub fn ack_deliveries(
        &self,
        username: &str,
        device_id: &str,
        items: &[DeliveryAckItem],
        origin: MutationOrigin,
    ) -> Result<Vec<DeliveryAckResult>, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let now = now_ms();
        require_active_session_tx(&tx, origin.session_id, now)?;
        let results = items
            .iter()
            .map(|item| ack_delivery_tx(&tx, username, device_id, item, origin.zone, now))
            .collect::<Result<Vec<_>, _>>()?;
        tx.commit()?;
        Ok(results)
    }
}

fn ack_delivery_tx(
    tx: &Transaction<'_>,
    username: &str,
    device_id: &str,
    item: &DeliveryAckItem,
    zone: NetworkZone,
    now: i64,
) -> Result<DeliveryAckResult, AppError> {
    let rejected = |code: ErrorCode, message: &str| DeliveryAckResult {
        delivery_id: item.delivery_id.clone(),
        milestone: item.milestone,
        status: DeliveryAckStatus::Rejected,
        ignored_stale: false,
        revision: None,
        current_file_version: None,
        current_delivery_seq: None,
        status_code: Some(code.http_status().as_u16()),
        error_code: Some(code),
        message: Some(message.to_string()),
    };
    let delivery = tx
        .query_row(
            &format!("SELECT {DELIVERY_COLUMNS} FROM order_deliveries WHERE delivery_id = ?1"),
            params![item.delivery_id],
            map_delivery_row,
        )
        .optional()?;
    let Some(delivery) = delivery else {
        return Ok(rejected(ErrorCode::DeliveryNotFound, "delivery not found"));
    };
    if delivery.performer_username != username {
        return Ok(rejected(
            ErrorCode::ForbiddenRole,
            "delivery belongs to another operator",
        ));
    }
    if delivery.device_id != device_id {
        return Ok(rejected(
            ErrorCode::DeliveryDeviceMismatch,
            "delivery belongs to another device",
        ));
    }
    if (
        delivery.order_id,
        delivery.delivery_seq,
        delivery.file_version,
    ) != (item.order_id, item.delivery_seq, item.file_version)
    {
        return Ok(rejected(
            ErrorCode::ValidationFailed,
            "order_id, delivery_seq or file_version does not match the delivery",
        ));
    }

    let order = load_order_row_including_deleted(tx, delivery.order_id)?;
    // A repeated ack keeps its first timestamps even after the wave went stale, so it is checked first.
    let already_applied = match item.milestone {
        DeliveryMilestone::Received => delivery.received_at.is_some(),
        DeliveryMilestone::Seen => delivery.seen_at.is_some(),
    };
    let stale = delivery.superseded_at.is_some()
        || order.deleted_at.is_some()
        || order.status == OrderStatus::Cancelled
        || order.delivery_seq > delivery.delivery_seq
        || order.file_version > delivery.file_version;
    let status = if already_applied {
        DeliveryAckStatus::AlreadyApplied
    } else if stale {
        DeliveryAckStatus::IgnoredStale
    } else {
        apply_milestone_tx(tx, &delivery, &order, item, zone, now)?;
        DeliveryAckStatus::Applied
    };
    let can_see =
        order.deleted_at.is_none() && order.performer_username.as_deref() == Some(username);
    Ok(DeliveryAckResult {
        delivery_id: item.delivery_id.clone(),
        milestone: item.milestone,
        status,
        ignored_stale: status == DeliveryAckStatus::IgnoredStale,
        revision: can_see.then_some(order.revision),
        current_file_version: can_see.then_some(order.file_version),
        current_delivery_seq: can_see.then_some(order.delivery_seq),
        status_code: None,
        error_code: None,
        message: None,
    })
}

fn apply_milestone_tx(
    tx: &Transaction<'_>,
    delivery: &DeliveryRecord,
    order: &OrderRecord,
    item: &DeliveryAckItem,
    zone: NetworkZone,
    now: i64,
) -> Result<(), AppError> {
    match item.milestone {
        DeliveryMilestone::Received => {
            tx.execute(
                "UPDATE order_deliveries SET received_at = ?1, last_network_zone = ?2 WHERE id = ?3",
                params![now, zone.as_str(), delivery.id],
            )?;
        }
        DeliveryMilestone::Seen => {
            tx.execute(
                "UPDATE order_deliveries
                 SET received_at = COALESCE(received_at, ?1), seen_at = ?1, seen_queued_offline = ?2, last_network_zone = ?3
                 WHERE id = ?4",
                params![now, item.queued_offline, zone.as_str(), delivery.id],
            )?;
            // A done order keeps its own `seen_at`: only the PC's milestone is recorded.
            if order.status == OrderStatus::Pending {
                tx.execute(
                    "UPDATE orders SET seen_at = ?1, last_network_zone = ?2 WHERE id = ?3 AND seen_at IS NULL",
                    params![now, zone.as_str(), delivery.order_id],
                )?;
            }
        }
    }
    Ok(())
}

fn map_delivery_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<DeliveryRecord> {
    let zone: Option<String> = row.get(12)?;
    Ok(DeliveryRecord {
        id: row.get(0)?,
        delivery_id: row.get(1)?,
        order_id: row.get(2)?,
        delivery_seq: row.get(3)?,
        file_version: row.get(4)?,
        performer_username: row.get(5)?,
        device_id: row.get(6)?,
        sent_at: row.get(7)?,
        received_at: row.get(8)?,
        seen_at: row.get(9)?,
        seen_queued_offline: row.get(10)?,
        superseded_at: row.get(11)?,
        last_network_zone: zone.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
    })
}
