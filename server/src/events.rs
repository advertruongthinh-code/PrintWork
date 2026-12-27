//! Real-time event hub supporting SSE and RFC 6455 WebSocket fallback.

use std::convert::Infallible;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

use axum::extract::ws::{Message, WebSocket, WebSocketUpgrade};
use axum::http::{HeaderMap, HeaderValue};
use axum::response::sse::{Event, KeepAlive, Sse};
use axum::response::{IntoResponse, Response};
use futures_util::StreamExt;
use futures_util::stream;
use serde::{Deserialize, Serialize};
use tokio::sync::broadcast;
use uuid::Uuid;

use crate::domain::{ActorScope, NetworkZone, now_ms};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ServerEventType {
    OrdersChanged,
    OrderDeleted,
    OrderUrgentAlert,
    SessionRevoked,
    #[serde(rename = "catalog.updated")]
    CatalogUpdated,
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
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub order_ids: Option<Vec<i64>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub event_id: Option<i64>,
    pub target_username: Option<String>,
    pub old_performer_username: Option<String>,
    pub session_id: Option<i64>,
    pub file_version: Option<i32>,
    pub alert_kind: Option<AlertKind>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
}

#[derive(Clone)]
pub struct EventHub {
    tx: broadcast::Sender<ServerEvent>,
    sse_connections: Arc<AtomicUsize>,
    ws_connections: Arc<AtomicUsize>,
}

impl Default for EventHub {
    fn default() -> Self {
        Self::new()
    }
}

impl EventHub {
    pub fn new() -> Self {
        let (tx, _rx) = broadcast::channel(256);
        Self {
            tx,
            sse_connections: Arc::default(),
            ws_connections: Arc::default(),
        }
    }

    pub fn publish(&self, event: ServerEvent) {
        let _ = self.tx.send(event);
    }

    pub fn subscribe(&self) -> broadcast::Receiver<ServerEvent> {
        self.tx.subscribe()
    }

    pub fn active_connections(&self) -> (usize, usize) {
        (
            self.sse_connections.load(Ordering::Relaxed),
            self.ws_connections.load(Ordering::Relaxed),
        )
    }
}

struct ConnectionGuard(Arc<AtomicUsize>);

impl ConnectionGuard {
    fn track(counter: &Arc<AtomicUsize>) -> Self {
        counter.fetch_add(1, Ordering::Relaxed);
        Self(Arc::clone(counter))
    }
}

impl Drop for ConnectionGuard {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::Relaxed);
    }
}

pub fn should_deliver(event: &ServerEvent, session_id: i64, scope: &ActorScope) -> bool {
    match event.event_type {
        ServerEventType::SessionRevoked => event.session_id == Some(session_id),
        ServerEventType::OrderDeleted => {
            matches!(scope, ActorScope::Manager(_) | ActorScope::Coordinator(_))
        }
        ServerEventType::CatalogUpdated => true,
        ServerEventType::OrdersChanged | ServerEventType::OrderUrgentAlert => match scope {
            ActorScope::Manager(_) | ActorScope::Coordinator(_) => true,
            ActorScope::Operator(username) => {
                event.target_username.as_deref() == Some(username.as_str())
                    || event.old_performer_username.as_deref() == Some(username.as_str())
            }
        },
    }
}

pub fn serialize_for_scope(
    event: &ServerEvent,
    scope: &ActorScope,
) -> Result<String, serde_json::Error> {
    if matches!(scope, ActorScope::Operator(_))
        && event.event_type == ServerEventType::OrdersChanged
    {
        return serde_json::to_string(&ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: None,
            order_ids: None,
            event_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: None,
            file_version: None,
            alert_kind: None,
            network_zone: None,
        });
    }
    if !matches!(scope, ActorScope::Manager(_)) && event.network_zone.is_some() {
        let mut stripped = event.clone();
        stripped.network_zone = None;
        return serde_json::to_string(&stripped);
    }
    serde_json::to_string(event)
}

/// Per-connection first frame (like `stream_ready`), never broadcast, so it is not a `ServerEventType`.
pub fn server_hello_json(latest_version: &str, min_supported_version: &str) -> String {
    serde_json::json!({
        "type": "server.hello",
        "latest_version": latest_version,
        "min_supported_version": min_supported_version
    })
    .to_string()
}

#[allow(clippy::too_many_arguments)]
pub fn events_response(
    hub: &EventHub,
    session_id: i64,
    scope: ActorScope,
    expires_at: i64,
    ws: Option<WebSocketUpgrade>,
    deployment_id: Uuid,
    alert_through_event_id: i64,
    rx: broadcast::Receiver<ServerEvent>,
    hello: Option<String>,
) -> Response {
    let ready = serde_json::json!({
        "type": "stream_ready",
        "deployment_id": deployment_id.to_string(),
        "alert_through_event_id": alert_through_event_id
    })
    .to_string();
    let opening: Vec<String> = hello.into_iter().chain([ready]).collect();
    if let Some(upgrade) = ws {
        let ws_connections = Arc::clone(&hub.ws_connections);
        return upgrade.on_upgrade(move |socket| {
            run_ws_loop(
                socket,
                rx,
                ws_connections,
                session_id,
                scope,
                expires_at,
                opening,
            )
        });
    }

    let connection = ConnectionGuard::track(&hub.sse_connections);
    let event_stream = stream::unfold(
        (rx, scope, false, connection),
        move |(mut rx, scope, revoked, connection)| async move {
            if revoked {
                return None;
            }
            loop {
                let remaining_ms = expires_at - now_ms();
                if remaining_ms <= 0 {
                    return None;
                }
                let wait = Duration::from_millis(remaining_ms as u64);
                tokio::select! {
                    _ = tokio::time::sleep(wait) => return None,
                    recv = rx.recv() => {
                        match recv {
                            Ok(ev) => {
                                if should_deliver(&ev, session_id, &scope)
                                    && let Ok(json) = serialize_for_scope(&ev, &scope)
                                {
                                    let next_revoked = ev.event_type == ServerEventType::SessionRevoked;
                                    return Some((
                                        Ok::<Event, Infallible>(Event::default().data(json)),
                                        (rx, scope, next_revoked, connection),
                                    ));
                                }
                            }
                            Err(_) => return None,
                        }
                    }
                }
            }
        },
    );
    let event_stream = stream::iter(opening)
        .map(|data| Ok::<Event, Infallible>(Event::default().data(data)))
        .chain(event_stream);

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
    mut rx: broadcast::Receiver<ServerEvent>,
    ws_connections: Arc<AtomicUsize>,
    session_id: i64,
    scope: ActorScope,
    expires_at: i64,
    opening: Vec<String>,
) {
    let _connection = ConnectionGuard::track(&ws_connections);
    for frame in opening {
        if socket.send(Message::Text(frame.into())).await.is_err() {
            return;
        }
    }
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
                            && let Ok(json) = serialize_for_scope(&ev, &scope)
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
                    Err(_) => {
                        let _ = socket.send(Message::Close(None)).await;
                        break;
                    }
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
    use futures_util::StreamExt;

    #[tokio::test]
    async fn stream_ready_counts_connections_and_retires_lagged_streams() {
        let hub = EventHub::new();
        let deployment_id = uuid::Uuid::new_v4();
        let response = events_response(
            &hub,
            1,
            ActorScope::Manager("manager".into()),
            now_ms() + 60_000,
            None,
            deployment_id,
            0,
            hub.subscribe(),
            Some(server_hello_json("1.2.0", "1.1.0")),
        );
        assert_eq!(hub.active_connections(), (1, 0));
        let mut body = response.into_body().into_data_stream();
        let Some(Ok(hello)) = body.next().await else {
            panic!("missing server hello frame");
        };
        let hello_json = std::str::from_utf8(&hello)
            .ok()
            .and_then(|text| text.strip_prefix("data: "))
            .and_then(|data| serde_json::from_str::<serde_json::Value>(data.trim()).ok());
        assert_eq!(
            hello_json,
            Some(serde_json::json!({
                "type": "server.hello",
                "latest_version": "1.2.0",
                "min_supported_version": "1.1.0"
            }))
        );
        let Some(Ok(first)) = body.next().await else {
            panic!("missing stream ready frame");
        };
        let Ok(first_text) = std::str::from_utf8(&first) else {
            panic!("stream ready frame is not UTF-8");
        };
        assert!(first_text.contains("\"type\":\"stream_ready\""));
        assert!(first_text.contains(&deployment_id.to_string()));

        for _ in 0..257 {
            hub.publish(ServerEvent {
                event_type: ServerEventType::OrdersChanged,
                order_id: Some(10),
                order_ids: None,
                event_id: None,
                target_username: None,
                old_performer_username: None,
                session_id: None,
                file_version: None,
                alert_kind: None,
                network_zone: None,
            });
        }
        assert!(body.next().await.is_none());
        assert_eq!(hub.active_connections(), (0, 0));
    }

    #[test]
    fn event_filtering_isolates_operators_and_includes_old_performer() {
        let ev = ServerEvent {
            event_type: ServerEventType::OrdersChanged,
            order_id: Some(10),
            order_ids: None,
            event_id: None,
            target_username: Some("in02".to_string()),
            old_performer_username: Some("in01".to_string()),
            session_id: None,
            file_version: Some(1),
            alert_kind: None,
            network_zone: Some(NetworkZone::OfficeLan),
        };
        assert!(
            serialize_for_scope(&ev, &ActorScope::Manager("boss".to_string()))
                .unwrap_or_default()
                .contains("\"network_zone\":\"office_lan\"")
        );
        assert!(
            !serialize_for_scope(&ev, &ActorScope::Coordinator("coord1".to_string()))
                .unwrap_or_default()
                .contains("network_zone")
        );
        assert!(
            !serialize_for_scope(&ev, &ActorScope::Operator("in01".to_string()))
                .unwrap_or_default()
                .contains("network_zone")
        );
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
            order_ids: None,
            event_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: Some(42),
            file_version: None,
            alert_kind: None,
            network_zone: None,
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
        let unspecified_revoke = ServerEvent {
            session_id: None,
            ..single_revoke
        };
        assert!(!should_deliver(
            &unspecified_revoke,
            42,
            &ActorScope::Operator("in03".to_string())
        ));

        let deleted = ServerEvent {
            event_type: ServerEventType::OrderDeleted,
            order_id: Some(77),
            order_ids: None,
            event_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: None,
            file_version: None,
            alert_kind: None,
            network_zone: None,
        };
        assert!(should_deliver(
            &deleted,
            1,
            &ActorScope::Manager("boss".to_string())
        ));
        assert!(should_deliver(
            &deleted,
            2,
            &ActorScope::Coordinator("coord1".to_string())
        ));
        assert!(!should_deliver(
            &deleted,
            3,
            &ActorScope::Operator("in01".to_string())
        ));

        let catalog_ev = ServerEvent {
            event_type: ServerEventType::CatalogUpdated,
            order_id: None,
            order_ids: None,
            event_id: None,
            target_username: None,
            old_performer_username: None,
            session_id: None,
            file_version: None,
            alert_kind: None,
            network_zone: None,
        };
        let serialized = serde_json::to_string(&catalog_ev).unwrap_or_default();
        assert!(serialized.contains(r#""type":"catalog.updated""#));
        assert!(should_deliver(
            &catalog_ev,
            1,
            &ActorScope::Manager("boss".to_string())
        ));
        assert!(should_deliver(
            &catalog_ev,
            2,
            &ActorScope::Coordinator("coord1".to_string())
        ));
        assert!(should_deliver(
            &catalog_ev,
            3,
            &ActorScope::Operator("in01".to_string())
        ));
    }
}
