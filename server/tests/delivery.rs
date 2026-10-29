use std::path::PathBuf;

use printwork_server::auth::CurrentUser;
use printwork_server::config::Role;
use printwork_server::db;
use printwork_server::delivery;
use printwork_server::orders::{self, DraftInput};
use rusqlite::Connection;
use tempfile::TempDir;

const NOW: i64 = 1_767_200_400_000;

fn scratch_dir() -> TempDir {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../target/test-data");
    std::fs::create_dir_all(&base).expect("create scratch directory");
    tempfile::Builder::new()
        .prefix("delivery-")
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

fn publish_one(conn: &mut Connection) -> i64 {
    let thao = user("Thao", Role::Coordinator);
    let order = orders::create_draft(
        conn,
        &thao,
        DraftInput {
            customer: Some("Khach".to_string()),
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
        &["pdf".to_string()],
        NOW,
    )
    .expect("draft");
    orders::publish(conn, &thao, order.id, "command-publish", NOW).expect("publish");
    order.id
}

#[test]
fn publishing_queues_one_row_per_device() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let first = delivery::register_device(&conn, "In01", "May xưởng 1", NOW).expect("device 1");
    let second = delivery::register_device(&conn, "In01", "May xưởng 2", NOW).expect("device 2");
    let order_id = publish_one(&mut conn);

    for device in [first, second] {
        let rows: i64 = conn
            .query_row(
                "SELECT COUNT(*) FROM delivery_events WHERE order_id = ?1 AND device_id = ?2 AND state = 'queued'",
                [order_id, device],
                |row| row.get(0),
            )
            .expect("count");
        assert_eq!(rows, 1, "device {device} needs one queued row");
    }

    let pending = delivery::pending_for_device(&conn, first).expect("pending");
    assert_eq!(pending.len(), 1);
    assert_eq!(pending[0].delivery_seq, 1);
    assert_eq!(pending[0].order.as_ref().map(|order| order.id), Some(order_id));
}

#[test]
fn three_milestones_move_forward_and_update_the_device_counter() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let device = delivery::register_device(&conn, "In01", "May 1", NOW).expect("device");
    let order_id = publish_one(&mut conn);

    delivery::mark_sent(&conn, order_id, device, 1, NOW + 1).expect("sent");
    let state: String = conn
        .query_row(
            "SELECT state FROM delivery_events WHERE order_id = ?1 AND device_id = ?2",
            [order_id, device],
            |row| row.get(0),
        )
        .expect("state");
    assert_eq!(state, "sent");

    delivery::acknowledge(&conn, device, order_id, 1, "delivered", NOW + 2).expect("delivered");
    delivery::acknowledge(&conn, device, order_id, 1, "seen", NOW + 3).expect("seen");
    let state: String = conn
        .query_row(
            "SELECT state FROM delivery_events WHERE order_id = ?1 AND device_id = ?2",
            [order_id, device],
            |row| row.get(0),
        )
        .expect("state");
    assert_eq!(state, "seen");

    let acked: i64 = conn
        .query_row("SELECT last_acked_seq FROM devices WHERE id = ?1", [device], |row| {
            row.get(0)
        })
        .expect("acked");
    assert_eq!(acked, 1);

    let error = delivery::acknowledge(&conn, device, order_id, 1, "sent", NOW + 4)
        .expect_err("only delivered or seen are valid acks");
    assert!(matches!(error, orders::OrderError::Invalid(_)));
}

#[test]
fn a_device_belongs_only_to_its_owner() {
    let (conn, _dir) = database();
    let mine = delivery::register_device(&conn, "In01", "May 1", NOW).expect("mine");
    let other = delivery::register_device(&conn, "In02", "May 2", NOW).expect("other");

    assert!(delivery::device_owned_by(&conn, mine, "In01").expect("owned"));
    assert!(!delivery::device_owned_by(&conn, mine, "In02").expect("not owned"));
    assert!(!delivery::device_owned_by(&conn, other, "In01").expect("not owned"));
    assert!(!delivery::device_owned_by(&conn, 999, "In01").expect("missing device"));
}

#[test]
fn change_log_resume_filters_by_role() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let order_id = publish_one(&mut conn);

    let manager = delivery::changes_since(&conn, 0, "Trinh", Role::Manager).expect("manager");
    assert!(!manager.is_empty());
    assert!(manager.iter().any(|entry| entry["order_id"] == order_id));

    let other = delivery::changes_since(&conn, 0, "Linh", Role::Coordinator).expect("other");
    assert!(other.is_empty(), "another coordinator must not see the order");

    let filtered = delivery::changes_since(&conn, 0, "Thao", Role::Coordinator).expect("thao");
    assert!(filtered.iter().any(|entry| entry["kind"] == "published"));
}
