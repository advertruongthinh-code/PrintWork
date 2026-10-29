use std::path::PathBuf;

use printwork_server::db;
use rusqlite::Connection;
use tempfile::TempDir;

/// Cargo gives integration tests a writable scratch directory; the system temp
/// folder on the build machine is not writable, so use this one.
fn scratch_dir() -> TempDir {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../target/test-data");
    std::fs::create_dir_all(&base).expect("create scratch directory");
    tempfile::Builder::new()
        .prefix("printwork-")
        .tempdir_in(base)
        .expect("temp dir")
}

/// Migration tests work on a real file so WAL is exercised the same way as in
/// production; an in-memory database reports "memory" for journal_mode.
fn migrated_database() -> (Connection, TempDir) {
    let dir = scratch_dir();
    let path = dir.path().join("printwork.db");
    let mut conn = db::open(&path).expect("open database");
    db::migrate(&mut conn).expect("migrate database");
    (conn, dir)
}

fn table_names(conn: &Connection) -> Vec<String> {
    let mut stmt = conn
        .prepare("SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name")
        .expect("prepare table query");
    let rows = stmt
        .query_map([], |row| row.get::<_, String>(0))
        .expect("query tables");
    rows.map(|row| row.expect("table name")).collect()
}

fn insert_draft(conn: &Connection, year: i64, seq: i64) -> rusqlite::Result<usize> {
    conn.execute(
        "INSERT INTO orders (assignee_username, assignee_display_name, status,
            order_year, order_seq, order_code, created_at)
         VALUES ('In01', 'In 01', 'not_started', ?1, ?2, ?3, 1)",
        rusqlite::params![
            year,
            seq,
            printwork_server::numbering::format_code(year, seq)
        ],
    )
}

#[test]
fn migration_creates_every_table_from_the_design() {
    let (conn, _dir) = migrated_database();
    let expected = [
        "archive_packages",
        "change_log",
        "commands",
        "delivery_events",
        "devices",
        "materials",
        "order_events",
        "order_number_counters",
        "order_post_process",
        "order_versions",
        "orders",
        "post_process",
        "printer_materials",
        "printers",
        "reason_catalog",
        "report_lines",
        "reports",
        "schema_migrations",
        "sessions",
        "settings",
        "status_events",
    ];
    let actual = table_names(&conn);
    for table in expected {
        assert!(
            actual.iter().any(|name| name == table),
            "missing table {table}; found {actual:?}"
        );
    }
}

#[test]
fn connection_uses_wal_foreign_keys_and_busy_timeout() {
    let (conn, _dir) = migrated_database();

    let journal: String = conn
        .query_row("PRAGMA journal_mode", [], |row| row.get(0))
        .expect("journal mode");
    assert_eq!(journal.to_lowercase(), "wal");

    let foreign_keys: i64 = conn
        .query_row("PRAGMA foreign_keys", [], |row| row.get(0))
        .expect("foreign keys pragma");
    assert_eq!(foreign_keys, 1);

    let busy_timeout: i64 = conn
        .query_row("PRAGMA busy_timeout", [], |row| row.get(0))
        .expect("busy timeout pragma");
    assert_eq!(busy_timeout, 5000);
}

#[test]
fn seed_fills_the_three_reason_catalogs() {
    let (conn, _dir) = migrated_database();

    let total: i64 = conn
        .query_row("SELECT COUNT(*) FROM reason_catalog", [], |row| row.get(0))
        .expect("count reasons");
    assert_eq!(total, 12);

    for kind in ["status", "delete", "revision"] {
        let count: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM reason_catalog WHERE kind = ?1",
                [kind],
                |row| row.get(0),
            )
            .expect("count reasons by kind");
        assert!(count > 0, "no seeded reasons for kind {kind}");

        let other: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM reason_catalog WHERE kind = ?1 AND code = 'other'",
                [kind],
                |row| row.get(0),
            )
            .expect("count other reason");
        assert_eq!(other, 1, "kind {kind} needs exactly one 'other' entry");
    }
}

#[test]
fn migrating_twice_is_a_no_op() {
    let (mut conn, _dir) = migrated_database();
    db::migrate(&mut conn).expect("second migrate");

    let migrations: i64 = conn
        .query_row("SELECT COUNT(*) FROM schema_migrations", [], |row| row.get(0))
        .expect("count migrations");
    assert_eq!(migrations, 1);

    let reasons: i64 = conn
        .query_row("SELECT COUNT(*) FROM reason_catalog", [], |row| row.get(0))
        .expect("count reasons");
    assert_eq!(reasons, 12);
}

#[test]
fn migrations_record_the_version_and_a_sha256_checksum() {
    let (conn, _dir) = migrated_database();
    let (version, checksum): (String, String) = conn
        .query_row(
            "SELECT version, checksum FROM schema_migrations",
            [],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .expect("migration row");
    assert_eq!(version, "0001_init");
    assert_eq!(checksum.len(), 64, "sha256 hex must be 64 characters");
}

#[test]
fn an_edited_migration_is_refused() {
    let (mut conn, _dir) = migrated_database();
    conn.execute("UPDATE schema_migrations SET checksum = 'tampered'", [])
        .expect("tamper checksum");
    let error = db::migrate(&mut conn).expect_err("checksum mismatch must fail");
    assert!(error.to_string().contains("edited"));
}

#[test]
fn foreign_keys_reject_an_unknown_printer() {
    let (conn, _dir) = migrated_database();
    let result = conn.execute(
        "INSERT INTO orders (assignee_username, assignee_display_name, status,
            printer_id, order_year, order_seq, order_code, created_at)
         VALUES ('In01', 'In 01', 'not_started', 999, 2026, 1, 'PW-2026-000001', 1)",
        [],
    );
    assert!(result.is_err(), "unknown printer id should be rejected");
}

#[test]
fn status_check_rejects_an_unknown_value() {
    let (conn, _dir) = migrated_database();
    let result = conn.execute(
        "INSERT INTO orders (assignee_username, assignee_display_name, status,
            order_year, order_seq, order_code, created_at)
         VALUES ('In01', 'In 01', 'draft', 2026, 1, 'PW-2026-000001', 1)",
        [],
    );
    assert!(result.is_err(), "status outside the three values should fail");
}

#[test]
fn a_draft_requires_the_creator_but_not_the_content() {
    let (conn, _dir) = migrated_database();

    let missing_creator = conn.execute(
        "INSERT INTO orders (status, order_year, order_seq, order_code, created_at)
         VALUES ('not_started', 2026, 1, 'PW-2026-000001', 1)",
        [],
    );
    assert!(missing_creator.is_err(), "an order without a creator is invalid");

    insert_draft(&conn, 2026, 2).expect("a draft with only the creator should be valid");
}

#[test]
fn order_codes_are_unique() {
    let (conn, _dir) = migrated_database();
    insert_draft(&conn, 2026, 1).expect("first order");
    let duplicate = insert_draft(&conn, 2026, 1);
    assert!(duplicate.is_err(), "the same code must not be stored twice");
}

#[test]
fn order_ids_are_never_reused() {
    let (conn, _dir) = migrated_database();
    insert_draft(&conn, 2026, 1).expect("first order");
    insert_draft(&conn, 2026, 2).expect("second order");
    conn.execute("DELETE FROM orders WHERE id = 2", [])
        .expect("delete the second order");
    insert_draft(&conn, 2026, 3).expect("third order");

    let ids: Vec<i64> = {
        let mut stmt = conn
            .prepare("SELECT id FROM orders ORDER BY id")
            .expect("prepare id query");
        let rows = stmt.query_map([], |row| row.get(0)).expect("query ids");
        rows.map(|row| row.expect("id")).collect()
    };
    assert_eq!(ids, vec![1, 3], "a deleted order number must not come back");
}
