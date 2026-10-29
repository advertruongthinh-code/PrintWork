//! WebSocket channel: hello, resume, ack and live push for both shells.

use std::sync::Arc;

use axum::{
    extract::{
        Query, State,
        ws::{Message, WebSocket, WebSocketUpgrade},
    },
    http::{HeaderMap, StatusCode, header::AUTHORIZATION},
    response::{IntoResponse, Response},
};
use futures_util::{SinkExt, StreamExt};
use serde::Deserialize;
use serde_json::json;
use tokio::sync::broadcast;

use crate::auth::{self, CurrentUser};
use crate::db;
use crate::delivery;
use crate::http::AppState;
use crate::orders;

#[derive(Clone, Debug)]
pub struct Event {
    pub order_id: i64,
    pub kind: String,
}

#[derive(Deserialize, Default)]
pub struct WsQuery {
    pub device_id: Option<i64>,
    pub last_change_seq: Option<i64>,
}

pub async fn handler(
    State(state): State<Arc<AppState>>,
    headers: HeaderMap,
    Query(query): Query<WsQuery>,
    ws: WebSocketUpgrade,
) -> Response {
    let token = headers
        .get(AUTHORIZATION)
        .and_then(|value| value.to_str().ok())
        .map(str::to_string);
    let user = {
        let conn = state.db.lock().expect("lock database");
        auth::current_user(&conn, token.as_deref(), db::now_ms())
    };
    match user {
        Ok(user) => ws
            .on_upgrade(move |socket| session(socket, state, user, query))
            .into_response(),
        Err(_) => (StatusCode::UNAUTHORIZED, "unauthorized").into_response(),
    }
}

async fn session(
    socket: WebSocket,
    state: Arc<AppState>,
    user: CurrentUser,
    query: WsQuery,
) {
    let (mut tx, mut rx) = socket.split();
    let mut events = state.hub.subscribe();

    // Only trust a device id that belongs to the authenticated user; otherwise
    // another account could ask for that device's pending orders or ack them.
    let device_id = match query.device_id {
        Some(id) => {
            let conn = state.db.lock().expect("lock database");
            match delivery::device_owned_by(&conn, id, &user.username) {
                Ok(true) => Some(id),
                _ => None,
            }
        }
        None => None,
    };

    let hello = json!({
        "type": "hello",
        "device_id": device_id,
        "change_epoch": 1,
    });
    if tx.send(Message::Text(hello.to_string().into())).await.is_err() {
        return;
    }

    if let Some(device_id) = device_id {
        send_pending(&state, &mut tx, device_id).await;
    }
    if let Some(seq) = query.last_change_seq {
        send_changes(&state, &mut tx, &user, seq).await;
    }

    loop {
        tokio::select! {
            incoming = rx.next() => {
                match incoming {
                    Some(Ok(Message::Text(text))) => handle_client(&state, &mut tx, &user, device_id, &text).await,
                    Some(Ok(Message::Ping(payload))) => { let _ = tx.send(Message::Pong(payload)).await; }
                    Some(Ok(Message::Close(_))) | None => break,
                    Some(Err(_)) => break,
                    _ => {}
                }
            }
            event = events.recv() => {
                if let Ok(event) = event {
                    send_event(&state, &mut tx, &user, device_id, &event).await;
                }
            }
        }
    }
}

async fn send_pending<S>(state: &Arc<AppState>, tx: &mut S, device_id: i64)
where
    S: futures_util::Sink<Message> + Unpin,
{
    let pending = {
        let conn = state.db.lock().expect("lock database");
        delivery::pending_for_device(&conn, device_id)
    };
    let Ok(pending) = pending else { return };
    for item in pending {
        let Some(order) = item.order else { continue };
        let message = json!({
            "type": "order",
            "order": order,
            "delivery_seq": item.delivery_seq,
        });
        if tx.send(Message::Text(message.to_string().into())).await.is_err() {
            return;
        }
        let conn = state.db.lock().expect("lock database");
        let _ = delivery::mark_sent(&conn, order.id, device_id, item.delivery_seq, db::now_ms());
    }
}

async fn send_changes<S>(state: &Arc<AppState>, tx: &mut S, user: &CurrentUser, after_seq: i64)
where
    S: futures_util::Sink<Message> + Unpin,
{
    let changes = {
        let conn = state.db.lock().expect("lock database");
        delivery::changes_since(&conn, after_seq, &user.username, user.role)
    };
    let Ok(changes) = changes else { return };
    for change in changes {
        let message = json!({ "type": "change", "change": change });
        if tx.send(Message::Text(message.to_string().into())).await.is_err() {
            return;
        }
    }
}

async fn handle_client<S>(
    state: &Arc<AppState>,
    tx: &mut S,
    user: &CurrentUser,
    device_id: Option<i64>,
    text: &str,
) where
    S: futures_util::Sink<Message> + Unpin,
{
    let Ok(value) = serde_json::from_str::<serde_json::Value>(text) else {
        return;
    };
    match value.get("type").and_then(|kind| kind.as_str()) {
        Some("resume") => {
            let after = value
                .get("last_change_seq")
                .and_then(|seq| seq.as_i64())
                .unwrap_or(0);
            if let Some(device_id) = device_id {
                send_pending(state, tx, device_id).await;
            }
            send_changes(state, tx, user, after).await;
        }
        Some("ack") => {
            let Some(device_id) = device_id else { return };
            let order_id = value.get("order_id").and_then(|id| id.as_i64());
            let delivery_seq = value.get("delivery_seq").and_then(|seq| seq.as_i64());
            let state_name = value.get("state").and_then(|state| state.as_str());
            if let (Some(order_id), Some(delivery_seq), Some(state_name)) =
                (order_id, delivery_seq, state_name)
            {
                let conn = state.db.lock().expect("lock database");
                let _ = delivery::acknowledge(
                    &conn,
                    device_id,
                    order_id,
                    delivery_seq,
                    state_name,
                    db::now_ms(),
                );
            }
        }
        Some("ping") => {
            let _ = tx
                .send(Message::Text(json!({ "type": "pong" }).to_string().into()))
                .await;
        }
        _ => {}
    }
}

async fn send_event<S>(
    state: &Arc<AppState>,
    tx: &mut S,
    user: &CurrentUser,
    device_id: Option<i64>,
    event: &Event,
) where
    S: futures_util::Sink<Message> + Unpin,
{
    let order = {
        let conn = state.db.lock().expect("lock database");
        orders::get(&conn, event.order_id)
    };
    let Ok(order) = order else { return };

    let Some(order) = order else {
        let message = json!({
            "type": "deleted",
            "order_id": event.order_id,
            "kind": event.kind,
        });
        let _ = tx.send(Message::Text(message.to_string().into())).await;
        return;
    };

    if orders::can_see(user, &order).is_err() {
        return;
    }

    let message = if event.kind == "status_changed" {
        json!({ "type": "status", "order": order })
    } else {
        json!({ "type": "order", "order": order })
    };
    if tx.send(Message::Text(message.to_string().into())).await.is_err() {
        return;
    }

    if event.kind == "published" {
        if let Some(device_id) = device_id {
            let conn = state.db.lock().expect("lock database");
            if let Ok(Some(pending)) = conn
                .query_row(
                    "SELECT delivery_seq FROM delivery_events
                     WHERE order_id = ?1 AND device_id = ?2 AND state = 'queued'
                     ORDER BY delivery_seq LIMIT 1",
                    [order.id, device_id],
                    |row| row.get::<_, i64>(0),
                )
                .map(Some)
            {
                let _ = delivery::mark_sent(&conn, order.id, device_id, pending, db::now_ms());
            }
        }
    }
}

pub type Hub = broadcast::Sender<Event>;
