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

#[test]
fn migration_creates_every_table_from_the_design() {
    let (conn, _dir) = migrated_database();
    let expected = [
        "archive_packages",
        "commands",
        "delivery_events",
        "devices",
        "materials",
        "order_events",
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
fn foreign_keys_reject_an_unknown_printer() {
    let (conn, _dir) = migrated_database();
    let result = conn.execute(
        "INSERT INTO orders (code, status, printer_id, updated_seq, created_at)
         VALUES ('PW-20261029-001', 'not_started', 999, 1, 1)",
        [],
    );
    assert!(result.is_err(), "unknown printer id should be rejected");
}

#[test]
fn status_check_rejects_an_unknown_value() {
    let (conn, _dir) = migrated_database();
    let result = conn.execute(
        "INSERT INTO orders (code, status, updated_seq, created_at)
         VALUES ('PW-20261029-002', 'draft', 1, 1)",
        [],
    );
    assert!(result.is_err(), "status outside the three values should fail");
}

#[test]
fn migrations_record_the_applied_version() {
    let (conn, _dir) = migrated_database();
    let version: String = conn
        .query_row("SELECT version FROM schema_migrations", [], |row| row.get(0))
        .expect("migration row");
    assert_eq!(version, "0001_init");
}
