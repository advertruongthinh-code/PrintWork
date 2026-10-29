use std::path::PathBuf;

use printwork_server::auth::CurrentUser;
use printwork_server::commands::{self, Context, Envelope};
use printwork_server::config::Role;
use printwork_server::db;
use printwork_server::orders::{self, DraftInput};
use rusqlite::Connection;
use serde_json::json;
use tempfile::TempDir;

const NOW: i64 = 1_767_200_400_000;

fn scratch_dir() -> TempDir {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../target/test-data");
    std::fs::create_dir_all(&base).expect("create scratch directory");
    tempfile::Builder::new()
        .prefix("commands-")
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

fn extensions() -> Vec<String> {
    vec!["pdf".to_string()]
}

fn draft(conn: &mut Connection, customer: &str) -> i64 {
    orders::create_draft(
        conn,
        &user("Thao", Role::Coordinator),
        DraftInput {
            customer: Some(customer.to_string()),
            performer_username: Some("In01".to_string()),
            performer_display_name: Some("In 01".to_string()),
            received_at: Some(NOW),
            length_mm: Some(1000),
            width_mm: Some(500),
            quantity: Some(2),
            printer_id: Some(1),
            material_id: Some(1),
            file_rel_path: Some("MayIn/29.10.2026/banve.pdf".to_string()),
            dim_unit: Some("mm".to_string()),
            area_unit: Some("m2".to_string()),
        },
        &extensions(),
        NOW,
    )
    .expect("draft")
    .id
}

fn add_catalog(conn: &Connection) {
    conn.execute(
        "INSERT INTO printers (code, name, max_width_mm) VALUES ('P1', 'May 1', 900)",
        [],
    )
    .expect("printer");
    conn.execute(
        "INSERT INTO materials (code, name) VALUES ('M1', 'Vat lieu')",
        [],
    )
    .expect("material");
    conn.execute(
        "INSERT INTO printer_materials (printer_id, material_id) VALUES (1, 1)",
        [],
    )
    .expect("relation");
}

fn context<'a>(who: &'a CurrentUser, extensions: &'a [String]) -> Context<'a> {
    Context {
        user: who,
        allowed_extensions: extensions,
        audit_path: None,
        now_ms: NOW,
    }
}

#[test]
fn replaying_a_command_returns_the_stored_result_once() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let id = draft(&mut conn, "A");
    let thao = user("Thao", Role::Coordinator);
    let exts = extensions();
    let ctx = context(&thao, &exts);
    let envelope = Envelope {
        command_id: "cmd-1".to_string(),
        kind: "change_status".to_string(),
        expected_status: Some("not_started".to_string()),
        expected_published: Some(false),
        payload: json!({ "order_id": id, "to_status": "cancelled" }),
    };

    let first = commands::run(&mut conn, &ctx, &envelope).expect("first run");
    let second = commands::run(&mut conn, &ctx, &envelope).expect("replay");
    assert_eq!(first, second);

    let events: i64 = conn
        .query_row(
            "SELECT COUNT(*) FROM status_events WHERE command_id = 'cmd-1'",
            [],
            |row| row.get(0),
        )
        .expect("count");
    assert_eq!(events, 1, "a replay must not write a second event");
    let stored: i64 = conn
        .query_row("SELECT COUNT(*) FROM commands WHERE command_id = 'cmd-1'", [], |row| {
            row.get(0)
        })
        .expect("commands");
    assert_eq!(stored, 1);
}

#[test]
fn a_stale_expected_status_is_rejected() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let id = draft(&mut conn, "B");
    let thao = user("Thao", Role::Coordinator);
    let exts = extensions();
    let ctx = context(&thao, &exts);
    let envelope = Envelope {
        command_id: "cmd-2".to_string(),
        kind: "change_status".to_string(),
        expected_status: Some("done".to_string()),
        expected_published: None,
        payload: json!({ "order_id": id, "to_status": "cancelled" }),
    };
    assert!(commands::run(&mut conn, &ctx, &envelope).is_err());
}

#[test]
fn an_edit_after_publication_stores_a_version() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let id = draft(&mut conn, "C");
    let thao = user("Thao", Role::Coordinator);
    let exts = extensions();
    let ctx = context(&thao, &exts);
    orders::publish(&mut conn, &thao, id, "p1", NOW).expect("publish");

    let envelope = Envelope {
        command_id: "cmd-3".to_string(),
        kind: "update_order".to_string(),
        expected_status: None,
        expected_published: None,
        payload: json!({
            "order_id": id,
            "customer": "Khach C sua",
            "reason_code": "wrong_size",
            "reason_label": "Sai kích thước"
        }),
    };
    commands::run(&mut conn, &ctx, &envelope).expect("edit");

    let versions: i64 = conn
        .query_row(
            "SELECT COUNT(*) FROM order_versions WHERE order_id = ?1",
            [id],
            |row| row.get(0),
        )
        .expect("versions");
    assert_eq!(versions, 1);
    let snapshot: String = conn
        .query_row(
            "SELECT snapshot_json FROM order_versions WHERE order_id = ?1 AND version = 1",
            [id],
            |row| row.get(0),
        )
        .expect("snapshot");
    assert!(snapshot.contains("\"customer\":\"C\""), "snapshot was {snapshot}");
    assert!(!snapshot.contains("C sua"));

    let current = orders::get(&conn, id).expect("get").expect("exists");
    assert_eq!(current.customer.as_deref(), Some("Khach C sua"));
}

#[test]
fn a_draft_edit_creates_no_version() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let id = draft(&mut conn, "D");
    let thao = user("Thao", Role::Coordinator);
    let exts = extensions();
    let ctx = context(&thao, &exts);
    let envelope = Envelope {
        command_id: "cmd-4".to_string(),
        kind: "update_order".to_string(),
        expected_status: None,
        expected_published: None,
        payload: json!({ "order_id": id, "customer": "Khach D sua" }),
    };
    commands::run(&mut conn, &ctx, &envelope).expect("edit");
    let versions: i64 = conn
        .query_row(
            "SELECT COUNT(*) FROM order_versions WHERE order_id = ?1",
            [id],
            |row| row.get(0),
        )
        .expect("versions");
    assert_eq!(versions, 0);
}
