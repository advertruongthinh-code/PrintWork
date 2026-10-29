//! Monthly reports: a snapshot of done orders, with versions and a CSV export.

use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};

use crate::auth::CurrentUser;
use crate::config::Role;
use crate::numbering;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Report {
    pub id: i64,
    pub version: i64,
}

#[derive(Debug, thiserror::Error)]
pub enum ReportError {
    #[error("sqlite error: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("not allowed for this role")]
    Forbidden,
    #[error("{0}")]
    Invalid(&'static str),
    #[error("report not found")]
    NotFound,
}

/// Snapshot every order that became done inside the period. Running it again
/// for the same period creates the next version instead of overwriting.
pub fn finalize(
    conn: &mut Connection,
    user: &CurrentUser,
    period: &str,
    now_ms: i64,
) -> Result<Report, ReportError> {
    if user.role == Role::Operator {
        return Err(ReportError::Forbidden);
    }
    let (start, end) = numbering::vn_month_range(period).ok_or(ReportError::Invalid("bad period"))?;

    let tx = conn.transaction_with_behavior(TransactionBehavior::Immediate)?;
    let version: i64 = tx.query_row(
        "SELECT COALESCE(MAX(version), 0) + 1 FROM reports WHERE period = ?1",
        [period],
        |row| row.get(0),
    )?;
    let kind = if version == 1 { "auto" } else { "auto_revision" };

    let mut stmt = tx.prepare(
        "SELECT id, order_code, order_year, performer_username, performer_display_name,
                area_mm2, area_m2, quantity, done_at
         FROM orders
         WHERE status = 'done' AND done_at IS NOT NULL AND done_at >= ?1 AND done_at < ?2
         ORDER BY done_at, id",
    )?;
    let rows: Vec<(i64, String, i64, Option<String>, Option<String>, Option<i64>, Option<f64>, Option<i64>, i64)> =
        stmt.query_map([start, end], |row| {
            Ok((
                row.get(0)?,
                row.get(1)?,
                row.get(2)?,
                row.get(3)?,
                row.get(4)?,
                row.get(5)?,
                row.get(6)?,
                row.get(7)?,
                row.get(8)?,
            ))
        })?
        .collect::<Result<_, _>>()?;
    drop(stmt);

    let row_count = rows.len() as i64;
    let total_mm2: i64 = rows.iter().map(|row| row.5.unwrap_or(0)).sum();
    let total_m2 = round_m2(total_mm2);

    tx.execute(
        "INSERT INTO reports (type, period, version, range_from, range_to, created_at, created_by, anchor_at, row_count, total_m2)
         VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
        params![kind, period, version, start, end, now_ms, user.username, end - 1, row_count, total_m2],
    )?;
    let report_id = tx.last_insert_rowid();

    for row in &rows {
        tx.execute(
            "INSERT INTO report_lines (report_id, order_id, order_code, order_year,
                performer_username, performer_display_name, area_mm2, area_m2, quantity, done_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
            params![
                report_id,
                row.0,
                row.1,
                row.2,
                row.3,
                row.4,
                row.5.unwrap_or(0),
                row.6.unwrap_or(0.0),
                row.7.unwrap_or(0),
                row.8
            ],
        )?;
    }
    tx.commit()?;
    Ok(Report {
        id: report_id,
        version,
    })
}

/// CSV for payroll: UTF-8 with BOM, semicolon separator, decimal comma.
pub fn export_csv(conn: &Connection, report_id: i64) -> Result<String, ReportError> {
    let exists: Option<i64> = conn
        .query_row("SELECT id FROM reports WHERE id = ?1", [report_id], |row| {
            row.get(0)
        })
        .optional()?;
    if exists.is_none() {
        return Err(ReportError::NotFound);
    }

    let mut stmt = conn.prepare(
        "SELECT COALESCE(performer_display_name, performer_username, ''),
                COUNT(*), COALESCE(SUM(area_mm2), 0), COALESCE(SUM(quantity), 0)
         FROM report_lines WHERE report_id = ?1
         GROUP BY performer_username
         ORDER BY performer_display_name",
    )?;
    let rows = stmt.query_map([report_id], |row| {
        Ok((
            row.get::<_, String>(0)?,
            row.get::<_, i64>(1)?,
            row.get::<_, i64>(2)?,
            row.get::<_, i64>(3)?,
        ))
    })?;

    let mut csv = String::from("\u{feff}Nhân viên;Số lệnh;Tổng diện tích (m²);Tổng số lượng\r\n");
    for row in rows {
        let (name, count, mm2, quantity) = row?;
        csv.push_str(&format!(
            "{};{};{};{}\r\n",
            escape(&name),
            count,
            decimal(mm2),
            quantity
        ));
    }
    Ok(csv)
}

fn round_m2(mm2: i64) -> f64 {
    (mm2 as f64 / 1_000_000.0 * 1_000_000.0).round() / 1_000_000.0
}

fn decimal(mm2: i64) -> String {
    format!("{:.6}", round_m2(mm2)).replace('.', ",")
}

fn escape(value: &str) -> String {
    if value.contains(';') || value.contains('"') || value.contains('\n') {
        format!("\"{}\"", value.replace('"', "\"\""))
    } else {
        value.to_string()
    }
}
