//! Delivery rows: one per device per order, with the three milestones
//! queued -> sent -> delivered -> seen. Resume reads the pending rows.

use rusqlite::{Connection, Transaction, params};

use crate::orders::{Order, OrderError};

#[derive(Debug, Clone, PartialEq)]
pub struct Pending {
    pub order_id: i64,
    pub delivery_seq: i64,
    pub state: String,
    pub order: Option<Order>,
}

pub fn register_device(
    conn: &Connection,
    username: &str,
    name: &str,
    now_ms: i64,
) -> Result<i64, OrderError> {
    conn.execute(
        "INSERT INTO devices (username, name, last_seen_at, last_acked_seq) VALUES (?1, ?2, ?3, 0)",
        params![username, name, now_ms],
    )?;
    Ok(conn.last_insert_rowid())
}

/// True when the device belongs to `username`. The socket only replays pending
/// rows and accepts acks for devices the authenticated user owns.
pub fn device_owned_by(
    conn: &Connection,
    device_id: i64,
    username: &str,
) -> Result<bool, OrderError> {
    let owned: i64 = conn.query_row(
        "SELECT EXISTS(SELECT 1 FROM devices WHERE id = ?1 AND username = ?2)",
        params![device_id, username],
        |row| row.get(0),
    )?;
    Ok(owned != 0)
}

/// Called inside the publish transaction: every device of the performer gets a
/// `queued` row, one sequence per device.
pub fn queue_on_publish(
    tx: &Transaction<'_>,
    order: &Order,
    now_ms: i64,
) -> Result<(), OrderError> {
    let Some(performer) = order.performer_username.as_deref() else {
        return Ok(());
    };
    let mut devices = tx.prepare("SELECT id FROM devices WHERE username = ?1")?;
    let ids: Vec<i64> = devices
        .query_map([performer], |row| row.get(0))?
        .collect::<Result<_, _>>()?;
    for device_id in ids {
        let next: i64 = tx.query_row(
            "SELECT COALESCE(MAX(delivery_seq), 0) + 1 FROM delivery_events WHERE device_id = ?1",
            [device_id],
            |row| row.get(0),
        )?;
        tx.execute(
            "INSERT INTO delivery_events (order_id, device_id, delivery_seq, state, occurred_at)
             VALUES (?1, ?2, ?3, 'queued', ?4)",
            params![order.id, device_id, next, now_ms],
        )?;
    }
    Ok(())
}

/// Rows a device still has to see. `sent` rows are included so a reconnect
/// after a crash does not lose an order that was pushed but never acknowledged.
pub fn pending_for_device(
    conn: &Connection,
    device_id: i64,
) -> Result<Vec<Pending>, OrderError> {
    let mut stmt = conn.prepare(
        "SELECT d.order_id, d.delivery_seq, d.state
         FROM delivery_events d
         WHERE d.device_id = ?1 AND d.state IN ('queued', 'sent')
         ORDER BY d.delivery_seq",
    )?;
    let rows = stmt.query_map([device_id], |row| {
        Ok(Pending {
            order_id: row.get(0)?,
            delivery_seq: row.get(1)?,
            state: row.get(2)?,
            order: None,
        })
    })?;
    let mut pending: Vec<Pending> = rows.collect::<Result<_, _>>()?;
    for item in &mut pending {
        item.order = crate::orders::get(conn, item.order_id)?;
    }
    Ok(pending)
}

pub fn mark_sent(
    conn: &Connection,
    order_id: i64,
    device_id: i64,
    delivery_seq: i64,
    now_ms: i64,
) -> Result<(), OrderError> {
    conn.execute(
        "UPDATE delivery_events SET state = 'sent', last_sent_at = ?1
         WHERE order_id = ?2 AND device_id = ?3 AND delivery_seq = ?4 AND state = 'queued'",
        params![now_ms, order_id, device_id, delivery_seq],
    )?;
    Ok(())
}

/// A client acknowledges one of the two later milestones. The device counter
/// only moves forward.
pub fn acknowledge(
    conn: &Connection,
    device_id: i64,
    order_id: i64,
    delivery_seq: i64,
    state: &str,
    now_ms: i64,
) -> Result<(), OrderError> {
    if !matches!(state, "delivered" | "seen") {
        return Err(OrderError::Invalid("ack state must be delivered or seen"));
    }
    conn.execute(
        "UPDATE delivery_events SET state = ?1, occurred_at = ?2
         WHERE order_id = ?3 AND device_id = ?4 AND delivery_seq = ?5",
        params![state, now_ms, order_id, device_id, delivery_seq],
    )?;
    conn.execute(
        "UPDATE devices SET last_acked_seq = MAX(last_acked_seq, ?1), last_seen_at = ?2 WHERE id = ?3",
        params![delivery_seq, now_ms, device_id],
    )?;
    Ok(())
}

/// Change rows after a sequence, filtered by the same visibility rule as the
/// list endpoint. Deleted orders appear as tombstones without an order body.
pub fn changes_since(
    conn: &Connection,
    after_seq: i64,
    username: &str,
    role: crate::config::Role,
) -> Result<Vec<serde_json::Value>, OrderError> {
    use crate::config::Role;
    use serde_json::json;

    let mut sql = String::from(
        "SELECT seq, kind, order_id, order_code FROM change_log WHERE seq > ?1",
    );
    let mut values: Vec<String> = vec![after_seq.to_string()];
    match role {
        Role::Manager => {}
        Role::Coordinator => {
            sql.push_str(" AND assignee_username = ?");
            values.push(username.to_string());
        }
        Role::Operator => {
            sql.push_str(" AND performer_username = ?");
            values.push(username.to_string());
        }
    }
    sql.push_str(" ORDER BY seq LIMIT 200");

    let mut stmt = conn.prepare(&sql)?;
    let rows = stmt.query_map(
        rusqlite::params_from_iter(values.iter().map(String::as_str)),
        |row| {
            Ok((
                row.get::<_, i64>(0)?,
                row.get::<_, String>(1)?,
                row.get::<_, i64>(2)?,
                row.get::<_, String>(3)?,
            ))
        },
    )?;
    let mut out = Vec::new();
    for row in rows {
        let (seq, kind, order_id, order_code) = row?;
        let order = crate::orders::get(conn, order_id)?;
        out.push(json!({
            "seq": seq,
            "kind": kind,
            "order_id": order_id,
            "order_code": order_code,
            "order": order,
        }));
    }
    Ok(out)
}
