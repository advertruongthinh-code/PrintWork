//! Monthly report snapshots, post-finalize divergence tracking, and XLSX export queries.

use rusqlite::{
    Connection, OptionalExtension, Transaction, params, params_from_iter, types::Value,
};
use serde::Serialize;

use crate::domain::{ActorScope, NetworkZone, now_ms};
use crate::error::{AppError, ErrorCode};

use super::catalogs::read_admin_settings;
use super::orders::OrderListQuery;
use super::sessions::{require_active_session_tx, touch_session_network_zone_tx};
use super::{Db, escape_like};

/// `:` is not allowed in a sAMAccountName, so no AD account can have this name.
const SYSTEM_USERNAME: &str = "system:auto";
/// "He thong" with its Vietnamese marks.
const SYSTEM_DISPLAY_NAME: &str = "H\u{1ec7} th\u{1ed1}ng";

#[derive(Debug, Clone, Serialize)]
pub struct MonthlyReportRecord {
    pub id: i64,
    /// `manual`: closed by a person; `auto`: closed by the server.
    pub kind: String,
    pub year_month: String,
    pub revision_no: i64,
    pub created_by_username: String,
    pub created_by_display_name: String,
    pub total_orders: i64,
    pub total_area_mm2: i64,
    pub has_post_finalize_changes: bool,
    /// Orders that changed after this closing; absent when they changed before schema 10 started counting.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub changed_orders: Option<i64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub network_zone: Option<NetworkZone>,
    pub created_at: i64,
}

#[derive(Debug, Clone, Serialize)]
pub struct ReportSnapshotItem {
    pub order_id: i64,
    pub order_code: String,
    pub customer_name: String,
    pub assignee_username: String,
    pub assignee_display_name: String,
    pub performer_username: String,
    pub performer_display_name: String,
    pub printer_code: String,
    pub printer_name: String,
    pub material_name: String,
    #[serde(default)]
    pub post_process_names: String,
    pub width_mm: i64,
    pub height_mm: i64,
    pub quantity: i64,
    pub area_mm2: i64,
    pub done_at: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_network_zone: Option<NetworkZone>,
    /// Live rows only: a closed report does not store it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub file_version: Option<i32>,
    /// Live rows only: outer `None` leaves the field out, inner `None` sends null as the order payload does.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_delivery_at: Option<Option<i64>>,
}

#[derive(Debug, Clone, Serialize)]
pub struct MonthlyReportsView {
    pub year_month: String,
    pub reports: Vec<MonthlyReportRecord>,
    pub live_total_orders: i64,
    pub live_total_area_mm2: i64,
    pub live_items: Vec<ReportSnapshotItem>,
}

#[derive(Debug, Clone, Serialize)]
pub struct MonthlyReportDetail {
    pub report: MonthlyReportRecord,
    pub items: Vec<ReportSnapshotItem>,
}

#[derive(Debug, Clone)]
pub struct ExportRow {
    pub order_code: String,
    pub customer_name: String,
    pub assignee_display_name: String,
    pub performer_username: String,
    pub performer_display_name: String,
    pub printer_name: String,
    pub material_name: String,
    pub post_process_names: String,
    pub width_mm: i64,
    pub height_mm: i64,
    pub quantity: i64,
    pub area_mm2: i64,
    pub file_version: i32,
    pub received_date: String,
    pub expected_delivery_at: Option<i64>,
    pub done_at: i64,
    pub notes: String,
    pub last_network_zone: Option<NetworkZone>,
}

impl Db {
    pub fn get_monthly_reports(&self, year_month: &str) -> Result<MonthlyReportsView, AppError> {
        let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(year_month)?;
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, year_month, revision_no, created_by_username, created_by_display_name,
                    total_orders, total_area_mm2, has_post_finalize_changes, network_zone, created_at, kind,
                    CASE WHEN changes_tracked = 1 THEN
                        (SELECT COUNT(*) FROM monthly_report_changes c WHERE c.report_id = monthly_reports.id)
                    END
             FROM monthly_reports
             WHERE year_month = ?1
             ORDER BY revision_no DESC",
        )?;
        let reports = stmt
            .query_map(params![year_month], |row| {
                let zone_str: Option<String> = row.get(8)?;
                Ok(MonthlyReportRecord {
                    id: row.get(0)?,
                    year_month: row.get(1)?,
                    revision_no: row.get(2)?,
                    created_by_username: row.get(3)?,
                    created_by_display_name: row.get(4)?,
                    total_orders: row.get(5)?,
                    total_area_mm2: row.get(6)?,
                    has_post_finalize_changes: row.get::<_, i64>(7)? != 0,
                    network_zone: zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
                    created_at: row.get(9)?,
                    kind: row.get(10)?,
                    changed_orders: row.get(11)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;

        let live_rows = query_done_rows_in_range(&conn, start_ms, end_ms)?;
        let mut live_total_area_mm2 = 0_i64;
        for item in &live_rows {
            live_total_area_mm2 = live_total_area_mm2.saturating_add(item.area_mm2);
        }
        Ok(MonthlyReportsView {
            year_month: year_month.to_string(),
            reports,
            live_total_orders: live_rows.len() as i64,
            live_total_area_mm2,
            live_items: live_rows,
        })
    }

    pub fn finalize_monthly_report(
        &self,
        year_month: &str,
        actor_username: &str,
        actor_display_name: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<MonthlyReportDetail, AppError> {
        let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(year_month)?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let now = now_ms();
        require_active_session_tx(&tx, actor_session_id, now)?;
        let items = query_done_rows_in_range(&tx, start_ms, end_ms)?;
        let closed_by = Some((actor_username, actor_display_name, zone));
        let detail = insert_monthly_report_tx(&tx, year_month, closed_by, items, now)?;
        touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        tx.commit()?;
        Ok(detail)
    }

    /// One pass of the automatic closing. The next pass tries a failure again;
    /// `last_error` keeps a repeating one from being logged every time.
    pub fn run_monthly_auto_close_pass(&self, now: i64, last_error: &mut Option<String>) {
        // Nothing is due on day 1 before 23:59, so such a pass says nothing about an earlier failure.
        let Ok(Some(year_month)) = crate::domain::vn_auto_close_month(now) else {
            return;
        };
        let error = match self.auto_finalize_monthly_report(&year_month, now) {
            Ok(Some(report)) => {
                tracing::info!(
                    %year_month,
                    total_orders = report.total_orders,
                    "monthly report closed automatically"
                );
                None
            }
            Ok(None) => None,
            Err(err) => Some(format!("{year_month}: {err}")),
        };
        if error == *last_error {
            return;
        }
        match &error {
            Some(error) => {
                tracing::warn!(%error, "automatic monthly closing failed, will retry")
            }
            None => tracing::info!(
                %year_month,
                "the last check of the automatic monthly closing had no error"
            ),
        }
        *last_error = error;
    }

    fn auto_finalize_monthly_report(
        &self,
        year_month: &str,
        now: i64,
    ) -> Result<Option<MonthlyReportRecord>, AppError> {
        let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(year_month)?;
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        if !read_admin_settings(&tx)?.monthly_auto_close {
            return Ok(None);
        }
        // A version made before the month ended may miss orders, so it does not count.
        let closed: bool = tx.query_row(
            "SELECT EXISTS(SELECT 1 FROM monthly_reports WHERE year_month = ?1 AND created_at >= ?2)",
            params![year_month, end_ms],
            |row| row.get(0),
        )?;
        if closed {
            return Ok(None);
        }
        let items = query_done_rows_in_range(&tx, start_ms, end_ms)?;
        if items.is_empty() {
            return Ok(None);
        }
        let detail = insert_monthly_report_tx(&tx, year_month, None, items, now)?;
        tx.commit()?;
        Ok(Some(detail.report))
    }

    pub fn get_monthly_report_export_rows(
        &self,
        report_id: i64,
    ) -> Result<(Option<NetworkZone>, Vec<ExportRow>), AppError> {
        let conn = self.lock()?;
        let report_zone: Option<Option<String>> = conn
            .query_row(
                "SELECT network_zone FROM monthly_reports WHERE id = ?1",
                params![report_id],
                |row| row.get(0),
            )
            .optional()?;
        let Some(zone_str) = report_zone else {
            return Err(AppError::new(
                ErrorCode::OrderNotFound,
                "monthly report not found",
            ));
        };
        let finalize_zone = zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok());
        let mut stmt = conn.prepare(
            "SELECT m.order_code, m.customer_name, m.assignee_display_name,
                    m.performer_username, m.performer_display_name, m.printer_name,
                    m.material_name, m.width_mm, m.height_mm, m.quantity, m.area_mm2,
                    COALESCE(o.file_version, 1), COALESCE(o.received_date, ''),
                    m.done_at, COALESCE(o.notes, ''), NULL,
                    m.post_process_names, o.expected_delivery_at
             FROM monthly_report_items m
             LEFT JOIN orders o ON o.id = m.order_id
             WHERE m.report_id = ?1
             ORDER BY m.done_at ASC, m.order_id ASC",
        )?;
        let rows = stmt
            .query_map(params![report_id], map_export_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok((finalize_zone, rows))
    }

    pub fn query_export_rows(
        &self,
        actor: &ActorScope,
        query: &OrderListQuery,
    ) -> Result<Vec<ExportRow>, AppError> {
        let conn = self.lock()?;
        let mut clauses: Vec<&str> = vec![
            "o.deleted_at IS NULL",
            "o.status = 'done'",
            "o.done_at IS NOT NULL",
        ];
        let mut args: Vec<Value> = Vec::new();
        if let ActorScope::Operator(username) = actor {
            clauses.push("o.performer_username = ?");
            args.push(Value::Text(username.clone()));
        }
        if let Some(month) = query.month.as_deref().filter(|s| !s.is_empty()) {
            let (start_ms, end_ms) = crate::domain::vn_month_bounds_ms(month)?;
            clauses.push("o.done_at >= ? AND o.done_at < ?");
            args.push(Value::Integer(start_ms));
            args.push(Value::Integer(end_ms));
        }
        if let Some(printer_id) = query.printer_id {
            clauses.push("o.printer_id = ?");
            args.push(Value::Integer(printer_id));
        }
        if let Some(assignee) = query.assignee.as_deref().filter(|s| !s.is_empty()) {
            clauses.push("o.assignee_username = ?");
            args.push(Value::Text(assignee.to_string()));
        }
        if let Some(performer) = query.performer.as_deref().filter(|s| !s.is_empty()) {
            clauses.push("o.performer_username = ?");
            args.push(Value::Text(performer.to_string()));
        }
        if let Some(q) = query.q.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            let pattern = format!("%{}%", escape_like(q));
            clauses.push(
                "(o.code LIKE ? ESCAPE '\\' OR COALESCE(o.customer_name, '') LIKE ? ESCAPE '\\')",
            );
            args.push(Value::Text(pattern.clone()));
            args.push(Value::Text(pattern));
        }
        let sql = format!(
            "SELECT o.code, COALESCE(o.customer_name, ''), o.assignee_display_name,
                    COALESCE(o.performer_username, ''), COALESCE(o.performer_display_name, ''),
                    COALESCE(p.name, ''), COALESCE(m.name, ''),
                    COALESCE(o.width_mm, 0), COALESCE(o.height_mm, 0),
                    COALESCE(o.quantity, 0), COALESCE(o.area_mm2, 0),
                    o.file_version, COALESCE(o.received_date, ''),
                    o.done_at, COALESCE(o.notes, ''), o.last_network_zone,
                    COALESCE(
                        (
                            SELECT group_concat(names.name, ', ')
                            FROM (
                                SELECT pp.name AS name
                                FROM order_post_processes opp
                                JOIN post_processes pp ON pp.id = opp.post_process_id
                                WHERE opp.order_id = o.id
                                ORDER BY pp.name ASC
                                LIMIT -1
                            ) AS names
                        ),
                        ''
                    ),
                    o.expected_delivery_at
             FROM orders o
             LEFT JOIN printers p ON p.id = o.printer_id
             LEFT JOIN materials m ON m.id = o.material_id
             WHERE {}
             ORDER BY o.done_at ASC, o.id ASC
             LIMIT 50000",
            clauses.join(" AND ")
        );
        let mut stmt = conn.prepare(&sql)?;
        let rows = stmt
            .query_map(params_from_iter(args.iter()), map_export_row)?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }
}

/// `closed_by` is the person's `(username, display name, zone)`, or `None` when the server closes the month.
fn insert_monthly_report_tx(
    tx: &Transaction<'_>,
    year_month: &str,
    closed_by: Option<(&str, &str, NetworkZone)>,
    mut items: Vec<ReportSnapshotItem>,
    now: i64,
) -> Result<MonthlyReportDetail, AppError> {
    for item in &mut items {
        item.file_version = None;
        item.expected_delivery_at = None;
    }
    let (kind, username, display_name, zone) = match closed_by {
        Some((username, display_name, zone)) => ("manual", username, display_name, Some(zone)),
        None => ("auto", SYSTEM_USERNAME, SYSTEM_DISPLAY_NAME, None),
    };
    let prev_rev: Option<i64> = tx.query_row(
        "SELECT MAX(revision_no) FROM monthly_reports WHERE year_month = ?1",
        params![year_month],
        |row| row.get(0),
    )?;
    let next_rev = prev_rev.unwrap_or(0) + 1;
    let total_orders = items.len() as i64;
    let mut total_area_mm2 = 0_i64;
    for item in &items {
        total_area_mm2 = total_area_mm2.saturating_add(item.area_mm2);
    }
    tx.execute(
        "INSERT INTO monthly_reports (
            year_month, revision_no, created_by_username, created_by_display_name,
            total_orders, total_area_mm2, has_post_finalize_changes, network_zone, created_at, kind
         ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, 0, ?7, ?8, ?9)",
        params![
            year_month,
            next_rev,
            username,
            display_name,
            total_orders,
            total_area_mm2,
            zone.map(NetworkZone::as_str),
            now,
            kind
        ],
    )?;
    let report_id = tx.last_insert_rowid();
    for item in &items {
        tx.execute(
            "INSERT INTO monthly_report_items (
                report_id, order_id, order_code, customer_name,
                assignee_username, assignee_display_name,
                performer_username, performer_display_name,
                printer_code, printer_name, material_name, post_process_names,
                width_mm, height_mm, quantity, area_mm2, done_at
             ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17)",
            params![
                report_id,
                item.order_id,
                item.order_code,
                item.customer_name,
                item.assignee_username,
                item.assignee_display_name,
                item.performer_username,
                item.performer_display_name,
                item.printer_code,
                item.printer_name,
                item.material_name,
                item.post_process_names,
                item.width_mm,
                item.height_mm,
                item.quantity,
                item.area_mm2,
                item.done_at
            ],
        )?;
    }
    Ok(MonthlyReportDetail {
        report: MonthlyReportRecord {
            id: report_id,
            kind: kind.to_string(),
            year_month: year_month.to_string(),
            revision_no: next_rev,
            created_by_username: username.to_string(),
            created_by_display_name: display_name.to_string(),
            total_orders,
            total_area_mm2,
            has_post_finalize_changes: false,
            changed_orders: Some(0),
            network_zone: zone,
            created_at: now,
        },
        items,
    })
}

/// Flags every closed version of the month, plus the versions that hold the order, and counts the order there once.
pub(crate) fn flag_post_finalize_changes(
    tx: &Transaction<'_>,
    year_month: &str,
    order_id: i64,
) -> Result<(), AppError> {
    record_changed_order(tx, Some(year_month), order_id)
}

pub(crate) fn flag_post_finalize_changes_for_order(
    tx: &Transaction<'_>,
    order_id: i64,
) -> Result<(), AppError> {
    record_changed_order(tx, None, order_id)
}

fn record_changed_order(
    tx: &Transaction<'_>,
    year_month: Option<&str>,
    order_id: i64,
) -> Result<(), AppError> {
    tx.execute(
        "INSERT OR IGNORE INTO monthly_report_changes (report_id, order_id)
         SELECT id, ?2 FROM monthly_reports
         WHERE year_month = ?1
            OR id IN (SELECT report_id FROM monthly_report_items WHERE order_id = ?2)",
        params![year_month, order_id],
    )?;
    tx.execute(
        "UPDATE monthly_reports SET has_post_finalize_changes = 1
         WHERE EXISTS (SELECT 1 FROM monthly_report_changes c
                       WHERE c.report_id = monthly_reports.id AND c.order_id = ?1)",
        params![order_id],
    )?;
    Ok(())
}

fn query_done_rows_in_range(
    conn: &Connection,
    start_ms: i64,
    end_ms: i64,
) -> Result<Vec<ReportSnapshotItem>, AppError> {
    let mut stmt = conn.prepare(
        "SELECT o.id, o.code, COALESCE(o.customer_name, ''),
                o.assignee_username, o.assignee_display_name,
                COALESCE(o.performer_username, ''), COALESCE(o.performer_display_name, ''),
                COALESCE(p.code, ''), COALESCE(p.name, ''), COALESCE(m.name, ''),
                COALESCE((
                    SELECT group_concat(names.name, ', ')
                    FROM (
                        SELECT pp.name AS name
                        FROM order_post_processes opp
                        JOIN post_processes pp ON pp.id = opp.post_process_id
                        WHERE opp.order_id = o.id
                        ORDER BY pp.name ASC
                        LIMIT -1
                    ) AS names
                ), ''),
                COALESCE(o.width_mm, 0), COALESCE(o.height_mm, 0),
                COALESCE(o.quantity, 0), COALESCE(o.area_mm2, 0),
                o.done_at, o.last_network_zone,
                o.file_version, o.expected_delivery_at
         FROM orders o
         LEFT JOIN printers p ON p.id = o.printer_id
         LEFT JOIN materials m ON m.id = o.material_id
         WHERE o.deleted_at IS NULL
           AND o.status = 'done'
           AND o.done_at >= ?1
           AND o.done_at < ?2
         ORDER BY o.done_at ASC, o.id ASC",
    )?;
    let rows = stmt
        .query_map(params![start_ms, end_ms], |row| {
            let zone_str: Option<String> = row.get(16)?;
            Ok(ReportSnapshotItem {
                order_id: row.get(0)?,
                order_code: row.get(1)?,
                customer_name: row.get(2)?,
                assignee_username: row.get(3)?,
                assignee_display_name: row.get(4)?,
                performer_username: row.get(5)?,
                performer_display_name: row.get(6)?,
                printer_code: row.get(7)?,
                printer_name: row.get(8)?,
                material_name: row.get(9)?,
                post_process_names: row.get(10)?,
                width_mm: row.get(11)?,
                height_mm: row.get(12)?,
                quantity: row.get(13)?,
                area_mm2: row.get(14)?,
                done_at: row.get(15)?,
                last_network_zone: zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
                file_version: Some(row.get(17)?),
                expected_delivery_at: Some(row.get(18)?),
            })
        })?
        .collect::<Result<Vec<_>, _>>()?;
    Ok(rows)
}

fn map_export_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<ExportRow> {
    let zone_str: Option<String> = row.get(15)?;
    Ok(ExportRow {
        order_code: row.get(0)?,
        customer_name: row.get(1)?,
        assignee_display_name: row.get(2)?,
        performer_username: row.get(3)?,
        performer_display_name: row.get(4)?,
        printer_name: row.get(5)?,
        material_name: row.get(6)?,
        post_process_names: row.get(16)?,
        width_mm: row.get(7)?,
        height_mm: row.get(8)?,
        quantity: row.get(9)?,
        area_mm2: row.get(10)?,
        file_version: row.get(11)?,
        received_date: row.get(12)?,
        expected_delivery_at: row.get(17)?,
        done_at: row.get(13)?,
        notes: row.get(14)?,
        last_network_zone: zone_str.as_deref().and_then(|s| NetworkZone::parse(s).ok()),
    })
}
