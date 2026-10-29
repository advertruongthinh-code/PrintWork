use std::path::PathBuf;

use printwork_server::auth::CurrentUser;
use printwork_server::config::Role;
use printwork_server::db;
use printwork_server::numbering;
use printwork_server::reports;
use rusqlite::{Connection, params};
use tempfile::TempDir;

const NOW: i64 = 1_790_800_000_000;

fn scratch_dir() -> TempDir {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../target/test-data");
    std::fs::create_dir_all(&base).expect("create scratch directory");
    tempfile::Builder::new()
        .prefix("reports-")
        .tempdir_in(base)
        .expect("temp dir")
}

fn database() -> (Connection, TempDir) {
    let dir = scratch_dir();
    let mut conn = db::open(&dir.path().join("printwork.db")).expect("open");
    db::migrate(&mut conn).expect("migrate");
    (conn, dir)
}

fn user(username: &str, role: Role) -> CurrentUser {
    CurrentUser {
        username: username.to_string(),
        role,
    }
}

fn done_order(conn: &Connection, seq: i64, done_at: i64, area_mm2: i64, quantity: i64) {
    let code = numbering::format_code(2026, seq);
    conn.execute(
        "INSERT INTO orders (assignee_username, assignee_display_name, performer_username,
            performer_display_name, status, done_at, area_mm2, area_m2, quantity,
            order_year, order_seq, order_code, created_at)
         VALUES ('Thao', 'Thao', 'In01', 'In 01', 'done', ?1, ?2, ?3, ?4, 2026, ?5, ?6, ?1)",
        params![done_at, area_mm2, area_mm2 as f64 / 1_000_000.0, quantity, seq, code],
    )
    .expect("order");
}

#[test]
fn the_snapshot_uses_vietnam_month_boundaries() {
    let (mut conn, _dir) = database();
    let (start, end) = numbering::vn_month_range("2026-10").expect("range");
    done_order(&conn, 1, start, 1_000_000, 2);
    done_order(&conn, 2, end - 1, 2_000_000, 3);
    done_order(&conn, 3, start - 1, 9_000_000, 9);

    let report = reports::finalize(&mut conn, &user("Trinh", Role::Manager), "2026-10", NOW)
        .expect("finalize");
    assert_eq!(report.version, 1);

    let (rows, total): (i64, f64) = conn
        .query_row(
            "SELECT row_count, total_m2 FROM reports WHERE id = ?1",
            [report.id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .expect("report");
    assert_eq!(rows, 2);
    assert_eq!(total, 3.0);
}

#[test]
fn a_second_run_creates_the_next_version() {
    let (mut conn, _dir) = database();
    let (start, _end) = numbering::vn_month_range("2026-10").expect("range");
    done_order(&conn, 1, start, 1_000_000, 2);

    let first = reports::finalize(&mut conn, &user("Trinh", Role::Manager), "2026-10", NOW)
        .expect("first");
    let second = reports::finalize(&mut conn, &user("Trinh", Role::Manager), "2026-10", NOW)
        .expect("second");
    assert_eq!(first.version, 1);
    assert_eq!(second.version, 2);

    let kind: String = conn
        .query_row(
            "SELECT type FROM reports WHERE id = ?1",
            [second.id],
            |row| row.get(0),
        )
        .expect("type");
    assert_eq!(kind, "auto_revision");
}

#[test]
fn the_csv_has_a_bom_semicolons_and_decimal_commas() {
    let (mut conn, _dir) = database();
    let (start, _end) = numbering::vn_month_range("2026-10").expect("range");
    done_order(&conn, 1, start, 1_000_000, 2);
    done_order(&conn, 2, start + 1, 2_000_000, 3);
    let report = reports::finalize(&mut conn, &user("Trinh", Role::Manager), "2026-10", NOW)
        .expect("finalize");

    let csv = reports::export_csv(&conn, report.id).expect("csv");
    assert!(csv.starts_with('\u{feff}'));
    assert!(csv.contains("Nhân viên;Số lệnh;Tổng diện tích (m²);Tổng số lượng"));
    assert!(csv.contains("In 01;2;3,000000;5"));
}

#[test]
fn an_operator_cannot_finalize_and_a_bad_period_is_rejected() {
    let (mut conn, _dir) = database();
    assert!(matches!(
        reports::finalize(&mut conn, &user("In01", Role::Operator), "2026-10", NOW),
        Err(reports::ReportError::Forbidden)
    ));
    assert!(matches!(
        reports::finalize(&mut conn, &user("Trinh", Role::Manager), "2026-13", NOW),
        Err(reports::ReportError::Invalid(_))
    ));
}
