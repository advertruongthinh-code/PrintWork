//! Real-time event hub supporting SSE and RFC 6455 WebSocket fallback.

use std::convert::Infallible;
use std::time::Duration;

use axum::extract::ws::{Message, WebSocket, WebSocketUpgrade};
use axum::http::{HeaderMap, HeaderValue};
use axum::response::sse::{Event, KeepAlive, Sse};
use axum::response::{IntoResponse, Response};
use futures_util::stream;
use serde::{Deserialize, Serialize};
use tokio::sync::broadcast;

use crate::domain::{ActorScope, now_ms};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ServerEventType {
    OrdersChanged,
    OrderUrgentAlert,
    SessionRevoked,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum AlertKind {
    FileReplaced,
    PrinterChanged,
    OrderCancelled,
    OrderReopened,
    OfflineConflict,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ServerEvent {
    #[serde(rename = "type")]
    pub event_type: ServerEventType,
    pub order_id: Option<i64>,
    pub target_username: Option<String>,
    pub old_performer_username: Option<String>,
    pub session_id: Option<i64>,
    pub file_version: Option<i32>,
    pub alert_kind: Option<AlertKind>,
}

#[derive(Clone)]
pub struct EventHub {
    tx: broadcast::Sender<ServerEvent>,
}

impl Default for EventHub {
    fn default() -> Self {
        Self::new()
    }
}

impl EventHub {
    pub fn new() -> Self {
        let (tx, _rx) = broadcast::channel(256);
        Self { tx }
    }

    pub fn publish(&self, event: ServerEvent) {
        let _ = self.tx.send(event);
    }

    pub fn subscribe(&self) -> broadcast::Receiver<ServerEvent> {
        self.tx.subscribe()
    }
}

pub fn should_deliver(event: &ServerEvent, session_id: i64, scope: &ActorScope) -> bool {
    match event.event_type {
        ServerEventType::SessionRevoked => {
            event.session_id.is_none() || event.session_id == Some(session_id)
        }
        ServerEventType::OrdersChanged | ServerEventType::OrderUrgentAlert => match scope {
            ActorScope::Manager(_) | ActorScope::Coordinator(_) => true,
            ActorScope::Operator(username) => {
                event.target_username.as_deref() == Some(username.as_str())
                    || event.old_performer_username.as_deref() == Some(username.as_str())
            }
        },
    }
}

pub fn events_response(
    hub: &EventHub,
    session_id: i64,
    scope: ActorScope,
    expires_at: i64,
    ws: Option<WebSocketUpgrade>,
) -> Response {
    if let Some(upgrade) = ws {
        let hub_owned = hub.clone();
        return upgrade.on_upgrade(move |socket| {
            run_ws_loop(socket, hub_owned, session_id, scope, expires_at)
        });
    }

    let rx = hub.subscribe();
    let event_stream = stream::unfold(
        (rx, session_id, scope, expires_at, false),
        |(mut rx, sid, sc, exp, revoked)| async move {
            if revoked {
                return None;
            }
            loop {
                let remaining_ms = exp - now_ms();
                if remaining_ms <= 0 {
                    return None;
                }
                let wait = Duration::from_millis(remaining_ms as u64);
                tokio::select! {
                    _ = tokio::time::sleep(wait) => return None,
                    recv = rx.recv() => {
                        match recv {
                            Ok(ev) => {
                                if should_deliver(&ev, sid, &sc)
                                    && let Ok(json) = serde_json::to_string(&ev)
                                {
                                    let next_revoked = ev.event_type == ServerEventType::SessionRevoked;
                                    return Some((
                                        Ok::<Event, Infallible>(Event::default().data(json)),
                                        (rx, sid, sc, exp, next_revoked),
                                    ));
                                }
                            }
                            Err(broadcast::error::RecvError::Lagged(_)) => continue,
                            Err(broadcast::error::RecvError::Closed) => return None,
                        }
                    }
                }
            }
        },
    );

    let sse = Sse::new(event_stream).keep_alive(
        KeepAlive::new()
            .interval(Duration::from_secs(25))
            .text("keepalive"),
    );
    let mut response = sse.into_response();
    let headers: &mut HeaderMap = response.headers_mut();
    headers.insert("Cache-Control", HeaderValue::from_static("no-cache"));
    headers.insert("X-Accel-Buffering", HeaderValue::from_static("no"));
    response
}

async fn run_ws_loop(
    mut socket: WebSocket,
    hub: EventHub,
    session_id: i64,
    scope: ActorScope,
    expires_at: i64,
) {
    let mut rx = hub.subscribe();
    let mut ping_tick = tokio::time::interval(Duration::from_secs(25));
    ping_tick.tick().await;
    let remaining_ms = (expires_at - now_ms()).max(0) as u64;
    let expiry_sleep = tokio::time::sleep(Duration::from_millis(remaining_ms));
    tokio::pin!(expiry_sleep);

    loop {
        tokio::select! {
            _ = &mut expiry_sleep => {
                let _ = socket.send(Message::Close(None)).await;
                break;
            }
            msg = rx.recv() => {
                match msg {
                    Ok(ev) => {
                        if should_deliver(&ev, session_id, &scope)
                            && let Ok(json) = serde_json::to_string(&ev)
                        {
                            if socket.send(Message::Text(json.into())).await.is_err() {
                                break;
                            }
                            if ev.event_type == ServerEventType::SessionRevoked {
                                let _ = socket.send(Message::Close(None)).await;
                                break;
                            }
                        }
                    }
                    Err(broadcast::error::RecvError::Lagged(_)) => continue,
                    Err(broadcast::error::RecvError::Closed) => break,
                }
            }
            _ = ping_tick.tick() => {
                if socket.send(Message::Ping(Vec::new().into())).await.is_err() {
                    break;
                }
            }
            incoming = socket.recv() => {
                match incoming {
                    Some(Ok(Message::Close(_))) | None | Some(Err(_)) => break,
                    Some(Ok(_)) => {}
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn event_filtering_isolates_operators_and_includes_old_performer() {
        let ev = ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(10),
            target_username: Some("in02".to_string()),
            old_performer_username: Some("in01".to_string()),
            session_id: None,
            file_version: Some(1),
            alert_kind: None,
        };
        assert!(should_deliver(
            &ev,
            1,
            &ActorScope::Coordinator("coord1".to_string())
        ));
        assert!(should_deliver(
            &ev,
            2,
            &ActorScope::Operator("in01".to_string())
        ));
        assert!(should_deliver(
            &ev,
            3,
            &ActorScope::Operator("in02".to_string())
        ));
        assert!(!should_deliver(
            &ev,
            4,
            &ActorScope::Operator("in03".to_string())
        ));

        let single_revoke = ServerEvent {
            event_type: ServerEventType::SessionRevoked,
            order_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: Some(42),
            file_version: None,
            alert_kind: None,
        };
        assert!(should_deliver(
            &single_revoke,
            42,
            &ActorScope::Operator("in03".to_string())
        ));
        assert!(!should_deliver(
            &single_revoke,
            99,
            &ActorScope::Manager("boss".to_string())
        ));
    }
}
