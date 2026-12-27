//! Delivery milestones (ADR #211): the ack endpoint, catch-up on read and the per-role projections.

use std::collections::HashSet;

use axum::Json;
use axum::extract::State;
use axum::http::HeaderMap;
use serde::{Deserialize, Serialize};

use crate::auth::extract_device_id;
use crate::db::{
    DeliveryAckItem, DeliveryAckResult, DeliveryAckStatus, DeliveryRecord, OrderRecord,
    is_unknown_device,
};
use crate::domain::{ActorScope, MutationOrigin, NetworkZone, OrderStatus, RoleCode};
use crate::error::{AppError, ErrorCode};
use crate::events::{ServerEvent, ServerEventType};
use crate::routes::{AppState, AuthSession, require_deployment_header};

const MAX_ACK_ITEMS: usize = 50;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum DeliveryState {
    WaitingDevice,
    Sent,
    Received,
    Seen,
    Superseded,
}

impl DeliveryState {
    fn of(row: &DeliveryRecord) -> Self {
        if row.superseded_at.is_some() {
            Self::Superseded
        } else if row.seen_at.is_some() {
            Self::Seen
        } else if row.received_at.is_some() {
            Self::Received
        } else {
            Self::Sent
        }
    }
}

/// Office view of the current wave over all PCs.
#[derive(Debug, Serialize)]
pub struct DeliverySummary {
    pub delivery_seq: i64,
    pub sent_at: Option<i64>,
    pub target_device_count: usize,
    pub received_device_count: usize,
    pub seen_device_count: usize,
    pub first_received_at: Option<i64>,
    pub first_seen_at: Option<i64>,
    pub seen_queued_offline: bool,
    pub aggregate_state: DeliveryState,
    pub wave_reason: Option<String>,
}

/// Workshop view: the caller's own PC only.
#[derive(Debug, Serialize)]
pub struct MyDelivery {
    pub delivery_id: String,
    pub delivery_seq: i64,
    pub file_version: i32,
    pub state: DeliveryState,
    pub sent_at: i64,
    pub received_at: Option<i64>,
    pub seen_at: Option<i64>,
    pub seen_queued_offline: bool,
}

/// Office view of one PC in the current wave.
#[derive(Debug, Serialize)]
pub struct DeviceDelivery {
    pub device_id: String,
    pub state: DeliveryState,
    pub sent_at: i64,
    pub received_at: Option<i64>,
    pub seen_at: Option<i64>,
    pub seen_queued_offline: bool,
    pub performer_username: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub last_network_zone: Option<NetworkZone>,
}

/// Fields flattened into every list item and order detail; exactly one side is filled per role.
#[derive(Debug, Serialize)]
pub struct DeliveryView {
    pub delivery_summary: Option<DeliverySummary>,
    pub my_delivery: Option<MyDelivery>,
}

impl DeliveryView {
    pub(super) fn new(order: &OrderRecord, auth: &AuthSession) -> Self {
        if auth.scope.is_office() {
            return Self {
                delivery_summary: delivery_summary(order),
                my_delivery: None,
            };
        }
        Self {
            delivery_summary: None,
            my_delivery: order
                .deliveries
                .iter()
                .find(|row| row.device_id == auth.device_id)
                .map(|row| MyDelivery {
                    delivery_id: row.delivery_id.clone(),
                    delivery_seq: row.delivery_seq,
                    file_version: row.file_version,
                    state: DeliveryState::of(row),
                    sent_at: row.sent_at,
                    received_at: row.received_at,
                    seen_at: row.seen_at,
                    seen_queued_offline: row.seen_queued_offline,
                }),
        }
    }
}

fn delivery_summary(order: &OrderRecord) -> Option<DeliverySummary> {
    let rows = &order.deliveries;
    let never_reached =
        order.status == OrderStatus::Done && rows.is_empty() && order.seen_at.is_none();
    if order.status == OrderStatus::Cancelled || order.delivery_seq == 0 || never_reached {
        return None;
    }
    let received_device_count = rows.iter().filter(|r| r.received_at.is_some()).count();
    let seen_device_count = rows.iter().filter(|r| r.seen_at.is_some()).count();
    let first_seen = rows
        .iter()
        .filter(|r| r.seen_at.is_some())
        .min_by_key(|r| (r.seen_at, r.id));
    let aggregate_state = if seen_device_count > 0 || order.seen_at.is_some() {
        DeliveryState::Seen
    } else if rows.is_empty() {
        DeliveryState::WaitingDevice
    } else if received_device_count > 0 {
        DeliveryState::Received
    } else {
        DeliveryState::Sent
    };
    Some(DeliverySummary {
        delivery_seq: order.delivery_seq,
        sent_at: order.last_dispatched_at,
        target_device_count: rows.len(),
        received_device_count,
        seen_device_count,
        first_received_at: rows.iter().filter_map(|r| r.received_at).min(),
        first_seen_at: first_seen.and_then(|r| r.seen_at),
        seen_queued_offline: first_seen.is_some_and(|r| r.seen_queued_offline),
        aggregate_state,
        wave_reason: order.last_dispatch_reason.clone(),
    })
}

/// `deliveries[]` of the order detail: empty for the workshop and for cancelled orders.
pub(super) fn device_deliveries(order: &OrderRecord, scope: &ActorScope) -> Vec<DeviceDelivery> {
    if !scope.is_office() || order.status == OrderStatus::Cancelled {
        return Vec::new();
    }
    order
        .deliveries
        .iter()
        .map(|row| DeviceDelivery {
            device_id: row.device_id.clone(),
            state: DeliveryState::of(row),
            sent_at: row.sent_at,
            received_at: row.received_at,
            seen_at: row.seen_at,
            seen_queued_offline: row.seen_queued_offline,
            performer_username: row.performer_username.clone(),
            last_network_zone: row.last_network_zone.filter(|_| scope.is_manager()),
        })
        .collect()
}

/// Gives the calling workshop PC its missing delivery rows. Only a dead session fails the read.
pub(super) fn catch_up_deliveries(state: &AppState, auth: &AuthSession) -> Result<(), AppError> {
    if auth.scope.is_office() {
        return Ok(());
    }
    match state
        .db
        .ensure_deliveries_for_device(&auth.username, &auth.device_id, auth.id)
    {
        Err(err)
            if !matches!(
                err.code,
                ErrorCode::SessionRevoked | ErrorCode::SessionExpired
            ) =>
        {
            tracing::warn!(error = %err, "delivery catch-up failed; serving the read without it");
            Ok(())
        }
        other => other,
    }
}

#[derive(Debug, Deserialize)]
pub struct DeliveryAckRequest {
    pub items: Vec<DeliveryAckItem>,
}

#[derive(Debug, Serialize)]
pub struct DeliveryAckResponse {
    pub results: Vec<DeliveryAckResult>,
}

pub async fn ack_deliveries(
    State(state): State<AppState>,
    auth: AuthSession,
    headers: HeaderMap,
    Json(body): Json<DeliveryAckRequest>,
) -> Result<Json<DeliveryAckResponse>, AppError> {
    if auth.role_code != RoleCode::Operator {
        return Err(AppError::new(
            ErrorCode::ForbiddenRole,
            "operator role required",
        ));
    }
    require_deployment_header(&headers, state.deployment_id)?;
    if is_unknown_device(&auth.device_id) || is_unknown_device(&extract_device_id(&headers)) {
        return Err(AppError::validation(
            "a valid X-PrintWork-Device-Id is required",
        ));
    }
    if body.items.is_empty() || body.items.len() > MAX_ACK_ITEMS {
        return Err(AppError::validation(format!(
            "items must contain 1..={MAX_ACK_ITEMS} entries"
        )));
    }
    let mut seen = HashSet::with_capacity(body.items.len());
    if !body
        .items
        .iter()
        .all(|item| seen.insert((item.delivery_id.as_str(), item.milestone)))
    {
        return Err(AppError::validation(
            "duplicate delivery_id and milestone in request",
        ));
    }

    let results = state.db.ack_deliveries(
        &auth.username,
        &auth.device_id,
        &body.items,
        MutationOrigin::new(auth.id, auth.network_zone),
    )?;
    let mut applied_ids: Vec<i64> = body
        .items
        .iter()
        .zip(&results)
        .filter(|(_, result)| result.status == DeliveryAckStatus::Applied)
        .map(|(item, _)| item.order_id)
        .collect();
    applied_ids.sort_unstable();
    applied_ids.dedup();
    if !applied_ids.is_empty() {
        publish_office_delivery_changed(&state, applied_ids, auth.network_zone);
    }
    Ok(Json(DeliveryAckResponse { results }))
}

/// Tells only the office to re-read these orders; no target user, so no operator stream gets it.
pub(super) fn publish_office_delivery_changed(
    state: &AppState,
    order_ids: Vec<i64>,
    zone: NetworkZone,
) {
    state.events.publish(ServerEvent {
        event_type: ServerEventType::OrdersChanged,
        order_id: None,
        order_ids: Some(order_ids),
        event_id: None,
        target_username: None,
        old_performer_username: None,
        session_id: None,
        file_version: None,
        alert_kind: None,
        network_zone: Some(zone),
    });
}
