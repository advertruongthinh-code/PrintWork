use std::path::PathBuf;

use printwork_server::db;
use printwork_server::numbering::{self, NumberingError};
use rusqlite::{Connection, TransactionBehavior};
use tempfile::TempDir;

fn scratch_dir() -> TempDir {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../target/test-data");
    std::fs::create_dir_all(&base).expect("create scratch directory");
    tempfile::Builder::new()
        .prefix("numbering-")
        .tempdir_in(base)
        .expect("temp dir")
}

fn database() -> (Connection, TempDir) {
    let dir = scratch_dir();
    let mut conn = db::open(&dir.path().join("printwork.db")).expect("open database");
    db::migrate(&mut conn).expect("migrate database");
    (conn, dir)
}

fn insert_order(conn: &Connection, year: i64, seq: i64) {
    conn.execute(
        "INSERT INTO orders (assignee_username, assignee_display_name, status,
            order_year, order_seq, order_code, created_at)
         VALUES ('In01', 'In 01', 'not_started', ?1, ?2, ?3, 1)",
        rusqlite::params![year, seq, numbering::format_code(year, seq)],
    )
    .expect("insert order");
}

#[test]
fn allocation_starts_at_one_and_builds_the_code() {
    let (mut conn, _dir) = database();
    let tx = conn
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .expect("begin immediate");
    let seq = numbering::allocate(&tx, 2026).expect("allocate");
    tx.commit().expect("commit");

    assert_eq!(seq, 1);
    assert_eq!(numbering::format_code(2026, seq), "PW-2026-000001");
}

#[test]
fn each_year_has_its_own_sequence() {
    let (mut conn, _dir) = database();
    let allocate = |conn: &mut Connection, year: i64| {
        let tx = conn
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .expect("begin immediate");
        let seq = numbering::allocate(&tx, year).expect("allocate");
        tx.commit().expect("commit");
        seq
    };

    assert_eq!(allocate(&mut conn, 2026), 1);
    assert_eq!(allocate(&mut conn, 2026), 2);
    assert_eq!(allocate(&mut conn, 2027), 1);
    assert_eq!(allocate(&mut conn, 2026), 3);
}

#[test]
fn a_rolled_back_allocation_does_not_consume_a_number() {
    let (mut conn, _dir) = database();
    {
        let tx = conn
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .expect("begin immediate");
        let seq = numbering::allocate(&tx, 2026).expect("allocate");
        assert_eq!(seq, 1);
        tx.rollback().expect("rollback");
    }
    let tx = conn
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .expect("begin immediate");
    let seq = numbering::allocate(&tx, 2026).expect("allocate after rollback");
    tx.commit().expect("commit");
    assert_eq!(seq, 1, "a number from a rolled back transaction is free again");
}

#[test]
fn deleting_the_highest_order_does_not_return_its_number() {
    let (mut conn, _dir) = database();
    let allocate = |conn: &mut Connection, year: i64| {
        let tx = conn
            .transaction_with_behavior(TransactionBehavior::Immediate)
            .expect("begin immediate");
        let seq = numbering::allocate(&tx, year).expect("allocate");
        tx.commit().expect("commit");
        seq
    };

    let first = allocate(&mut conn, 2026);
    let second = allocate(&mut conn, 2026);
    insert_order(&conn, 2026, first);
    insert_order(&conn, 2026, second);
    conn.execute("DELETE FROM orders WHERE order_seq = ?1", [second])
        .expect("delete the highest order");

    assert_eq!(allocate(&mut conn, 2026), 3);
}

#[test]
fn the_sequence_stops_at_nine_digits() {
    let (mut conn, _dir) = database();
    conn.execute(
        "INSERT INTO order_number_counters (order_year, last_seq) VALUES (2026, 999999998)",
        [],
    )
    .expect("seed near the ceiling");

    let tx = conn
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .expect("begin immediate");
    assert_eq!(numbering::allocate(&tx, 2026).expect("last number"), 999999999);
    tx.commit().expect("commit");

    let tx = conn
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .expect("begin immediate");
    let error = numbering::allocate(&tx, 2026).expect_err("the ceiling must stop allocation");
    assert!(matches!(error, NumberingError::Exhausted));
}

#[test]
fn prefix_search_matches_several_years() {
    let (conn, _dir) = database();
    insert_order(&conn, 2025, 577);
    insert_order(&conn, 2026, 577);
    insert_order(&conn, 2026, 846);
    insert_order(&conn, 2027, 1);

    let prefix = numbering::normalize_query("pw-202").expect("normalize");
    assert_eq!(prefix, "PW-202");
    let upper = numbering::prefix_upper(&prefix).expect("upper bound");

    let mut stmt = conn
        .prepare(
            "SELECT order_code FROM orders
             WHERE order_code >= ?1 AND order_code < ?2
             ORDER BY order_year, order_seq",
        )
        .expect("prepare search");
    let codes: Vec<String> = stmt
        .query_map([&prefix, &upper], |row| row.get(0))
        .expect("query search")
        .map(|row| row.expect("code"))
        .collect();

    assert_eq!(
        codes,
        vec![
            "PW-2025-000577",
            "PW-2026-000577",
            "PW-2026-000846",
            "PW-2027-000001",
        ]
    );
}
