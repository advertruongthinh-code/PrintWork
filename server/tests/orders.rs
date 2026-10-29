use std::path::PathBuf;

use printwork_server::auth::{self, CurrentUser};
use printwork_server::config::Role;
use printwork_server::db;
use printwork_server::orders::{self, DraftInput, ListQuery, OrderError};
use printwork_server::session;
use rusqlite::Connection;
use tempfile::TempDir;

const NOW: i64 = 1_767_200_400_000;
const TTL: i64 = 8 * 60 * 60 * 1000;

fn scratch_dir() -> TempDir {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../target/test-data");
    std::fs::create_dir_all(&base).expect("create scratch directory");
    tempfile::Builder::new()
        .prefix("orders-")
        .tempdir_in(base)
        .expect("temp dir")
}

fn database() -> (Connection, TempDir) {
    let dir = scratch_dir();
    let mut conn = db::open(&dir.path().join("printwork.db")).expect("open database");
    db::migrate(&mut conn).expect("migrate database");
    (conn, dir)
}

fn user(username: &str, role: Role) -> CurrentUser {
    CurrentUser {
        username: username.to_string(),
        role,
    }
}

fn draft(customer: &str, performer: &str) -> DraftInput {
    DraftInput {
        customer: Some(customer.to_string()),
        performer_username: Some(performer.to_string()),
        performer_display_name: Some(performer.to_string()),
        received_at: Some(NOW),
        length_mm: Some(1000),
        width_mm: Some(500),
        quantity: Some(2),
        printer_id: None,
        material_id: None,
        file_rel_path: Some("MayIn/29.10.2026/banve.pdf".to_string()),
        dim_unit: Some("mm".to_string()),
        area_unit: Some("m2".to_string()),
    }
}

fn extensions() -> Vec<String> {
    vec!["pdf".to_string(), "tif".to_string()]
}

#[test]
fn a_draft_gets_the_next_code_and_the_area() {
    let (mut conn, _dir) = database();
    let first = orders::create_draft(
        &mut conn,
        &user("Thao", Role::Coordinator),
        draft("Khach A", "In01"),
        &extensions(),
        NOW,
    )
    .expect("first");
    let second = orders::create_draft(
        &mut conn,
        &user("Thao", Role::Coordinator),
        draft("Khach B", "In01"),
        &extensions(),
        NOW,
    )
    .expect("second");

    assert_eq!(first.code, "PW-2026-000001");
    assert_eq!(second.code, "PW-2026-000002");
    assert_eq!(first.assignee_username, "Thao");
    assert_eq!(first.area_mm2, Some(1_000_000));
    assert_eq!(first.area_m2, Some(1.0));
}

#[test]
fn an_operator_cannot_create_an_order() {
    let (mut conn, _dir) = database();
    let error = orders::create_draft(
        &mut conn,
        &user("In01", Role::Operator),
        draft("Khach A", "In01"),
        &extensions(),
        NOW,
    )
    .expect_err("operator must be refused");
    assert!(matches!(error, OrderError::Forbidden));
}

#[test]
fn a_path_outside_the_three_segment_rule_is_rejected() {
    let (mut conn, _dir) = database();
    for path in ["/abs/x.pdf", "a/../b.pdf", "onlytwo.pdf", "a/b/c.exe"] {
        let mut input = draft("Khach A", "In01");
        input.file_rel_path = Some(path.to_string());
        let error = orders::create_draft(
            &mut conn,
            &user("Thao", Role::Coordinator),
            input,
            &extensions(),
            NOW,
        )
        .expect_err("bad path");
        assert!(matches!(error, OrderError::Invalid(_)), "path {path} slipped through");
    }
}

#[test]
fn visibility_follows_the_role() {
    let (mut conn, _dir) = database();
    orders::create_draft(
        &mut conn,
        &user("Thao", Role::Coordinator),
        draft("Khach A", "In01"),
        &extensions(),
        NOW,
    )
    .expect("thao");
    orders::create_draft(
        &mut conn,
        &user("Linh", Role::Coordinator),
        draft("Khach B", "In02"),
        &extensions(),
        NOW,
    )
    .expect("linh");

    let all = ListQuery::default();
    let thao = orders::list(&conn, &user("Thao", Role::Coordinator), &all).expect("list thao");
    assert_eq!(thao.len(), 1);
    assert_eq!(thao[0].customer.as_deref(), Some("Khach A"));

    let manager = orders::list(&conn, &user("Trinh", Role::Manager), &all).expect("list manager");
    assert_eq!(manager.len(), 2);

    let operator = orders::list(&conn, &user("In01", Role::Operator), &all).expect("list operator");
    assert_eq!(operator.len(), 1);
    assert_eq!(operator[0].customer.as_deref(), Some("Khach A"));
}

#[test]
fn prefix_search_matches_by_code_fragment() {
    let (mut conn, _dir) = database();
    for customer in ["A", "B", "C"] {
        orders::create_draft(
            &mut conn,
            &user("Thao", Role::Coordinator),
            draft(customer, "In01"),
            &extensions(),
            NOW,
        )
        .expect("draft");
    }

    let query = ListQuery {
        q: Some("pw-2026-0000".to_string()),
        limit: 50,
        offset: 0,
    };
    let found = orders::list(&conn, &user("Trinh", Role::Manager), &query).expect("search");
    assert_eq!(found.len(), 3);

    let none = ListQuery {
        q: Some("PW-2027".to_string()),
        limit: 50,
        offset: 0,
    };
    assert!(
        orders::list(&conn, &user("Trinh", Role::Manager), &none)
            .expect("search empty")
            .is_empty()
    );
}

#[test]
fn a_bearer_token_resolves_to_the_session_user() {
    let (conn, _dir) = database();
    let token = session::create(&conn, "Thao", Role::Coordinator, NOW, TTL).expect("session");
    let header = format!("Bearer {token}");
    let current = auth::current_user(&conn, Some(&header), NOW).expect("current user");
    assert_eq!(current.username, "Thao");
    assert_eq!(current.role, Role::Coordinator);

    assert!(auth::current_user(&conn, None, NOW).is_err());
    assert!(auth::current_user(&conn, Some("Bearer nope"), NOW).is_err());
}

fn add_catalog(conn: &Connection) {
    conn.execute(
        "INSERT INTO printers (code, name, max_width_mm) VALUES ('P1', 'May 1', 900)",
        [],
    )
    .expect("printer");
    conn.execute(
        "INSERT INTO materials (code, name) VALUES ('M1', 'Vat lieu 1')",
        [],
    )
    .expect("material");
    conn.execute(
        "INSERT INTO printer_materials (printer_id, material_id) VALUES (1, 1)",
        [],
    )
    .expect("relation");
}

fn printable_draft(customer: &str, performer: &str) -> DraftInput {
    let mut input = draft(customer, performer);
    input.printer_id = Some(1);
    input.material_id = Some(1);
    input
}

#[test]
fn publishing_needs_every_required_field_and_a_fitting_printer() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let incomplete = orders::create_draft(
        &mut conn,
        &user("Thao", Role::Coordinator),
        DraftInput {
            customer: Some("Khach A".to_string()),
            performer_username: Some("In01".to_string()),
            ..DraftInput::default()
        },
        &extensions(),
        NOW,
    )
    .expect("draft");

    let error = orders::publish(&mut conn, &user("Thao", Role::Coordinator), incomplete.id, "c1", NOW)
        .expect_err("missing fields");
    assert!(matches!(error, OrderError::Invalid(_)));

    let mut too_wide = printable_draft("Khach B", "In01");
    too_wide.length_mm = Some(1200);
    too_wide.width_mm = Some(1000);
    let wide = orders::create_draft(
        &mut conn,
        &user("Thao", Role::Coordinator),
        too_wide,
        &extensions(),
        NOW,
    )
    .expect("wide draft");
    let error = orders::publish(&mut conn, &user("Thao", Role::Coordinator), wide.id, "c2", NOW)
        .expect_err("too wide");
    assert!(matches!(error, OrderError::Invalid(_)));

    let good = orders::create_draft(
        &mut conn,
        &user("Thao", Role::Coordinator),
        printable_draft("Khach C", "In01"),
        &extensions(),
        NOW,
    )
    .expect("good draft");
    let published =
        orders::publish(&mut conn, &user("Thao", Role::Coordinator), good.id, "c3", NOW)
            .expect("publish");
    assert_eq!(published.published_at, Some(NOW));
}

#[test]
fn the_six_transitions_follow_the_matrix() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let thao = user("Thao", Role::Coordinator);
    let in01 = user("In01", Role::Operator);

    // Draft cancel without a reason.
    let draft_order =
        orders::create_draft(&mut conn, &thao, printable_draft("A", "In01"), &extensions(), NOW)
            .expect("draft");
    let cancelled = orders::change_status(
        &mut conn,
        &thao,
        draft_order.id,
        "cancelled",
        &orders::Reason::default(),
        "s1",
        NOW,
    )
    .expect("draft cancel");
    assert_eq!(cancelled.status, "cancelled");

    // Published order: operator can complete without a reason.
    let order =
        orders::create_draft(&mut conn, &thao, printable_draft("B", "In01"), &extensions(), NOW)
            .expect("draft");
    orders::publish(&mut conn, &thao, order.id, "p1", NOW).expect("publish");
    let done = orders::change_status(
        &mut conn,
        &in01,
        order.id,
        "done",
        &orders::Reason::default(),
        "s2",
        NOW,
    )
    .expect("operator done");
    assert_eq!(done.status, "done");
    assert_eq!(done.done_at, Some(NOW));

    // Office cannot send it back without a reason.
    let error = orders::change_status(
        &mut conn,
        &thao,
        order.id,
        "not_started",
        &orders::Reason::default(),
        "s3",
        NOW,
    )
    .expect_err("reason required");
    assert!(matches!(error, OrderError::Rule(_)));

    let reopened = orders::change_status(
        &mut conn,
        &thao,
        order.id,
        "not_started",
        &orders::Reason {
            code: Some("wrong_file".to_string()),
            label: Some("Sai file".to_string()),
        },
        "s4",
        NOW,
    )
    .expect("reopen");
    assert_eq!(reopened.status, "not_started");
    assert_eq!(reopened.done_at, None);

    // Cancelled is terminal.
    let error = orders::change_status(
        &mut conn,
        &thao,
        cancelled.id,
        "not_started",
        &orders::Reason {
            code: Some("wrong_file".to_string()),
            label: Some("Sai file".to_string()),
        },
        "s5",
        NOW,
    )
    .expect_err("cancelled is terminal");
    assert!(matches!(error, OrderError::Rule(_)));

    // Operator cannot cancel.
    let error = orders::change_status(
        &mut conn,
        &in01,
        order.id,
        "cancelled",
        &orders::Reason::default(),
        "s6",
        NOW,
    )
    .expect_err("operator cannot cancel");
    assert!(matches!(error, OrderError::Rule(_) | OrderError::Forbidden));
}

#[test]
fn the_manager_reason_is_written_by_the_system() {
    let (mut conn, _dir) = database();
    add_catalog(&conn);
    let trinh = user("Trinh", Role::Manager);
    let order =
        orders::create_draft(&mut conn, &trinh, printable_draft("C", "In01"), &extensions(), NOW)
            .expect("draft");
    orders::publish(&mut conn, &trinh, order.id, "p9", NOW).expect("publish");
    orders::change_status(
        &mut conn,
        &trinh,
        order.id,
        "cancelled",
        &orders::Reason::default(),
        "s9",
        NOW,
    )
    .expect("manager cancel");

    let (code, label): (String, String) = conn
        .query_row(
            "SELECT reason_code, reason_label FROM status_events WHERE order_id = ?1",
            [order.id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .expect("event");
    assert_eq!(code, "manager");
    assert_eq!(label, "Quản lý sản xuất - Trinh");
}

#[test]
fn deleting_requires_cancelled_state_a_catalog_reason_and_leaves_a_tombstone() {
    let (mut conn, dir) = database();
    add_catalog(&conn);
    let thao = user("Thao", Role::Coordinator);
    let order =
        orders::create_draft(&mut conn, &thao, printable_draft("D", "In01"), &extensions(), NOW)
            .expect("draft");
    let error = orders::delete(
        &mut conn,
        &thao,
        order.id,
        "duplicate",
        "Trùng lệnh",
        "d1",
        None,
        NOW,
    )
    .expect_err("not cancelled");
    assert!(matches!(error, OrderError::Rule(_)));

    orders::change_status(
        &mut conn,
        &thao,
        order.id,
        "cancelled",
        &orders::Reason::default(),
        "s10",
        NOW,
    )
    .expect("cancel");

    let audit = dir.path().join("audit.log");
    let error = orders::delete(
        &mut conn,
        &thao,
        order.id,
        "not_a_reason",
        "x",
        "d2",
        Some(&audit),
        NOW,
    )
    .expect_err("unknown reason");
    assert!(matches!(error, OrderError::Invalid(_)));

    orders::delete(
        &mut conn,
        &thao,
        order.id,
        "duplicate",
        "Trùng lệnh",
        "d3",
        Some(&audit),
        NOW,
    )
    .expect("delete");

    assert!(orders::get(&conn, order.id).expect("get").is_none());
    let tombstones: i64 = conn
        .query_row(
            "SELECT COUNT(*) FROM change_log WHERE order_id = ?1 AND kind = 'deleted'",
            [order.id],
            |row| row.get(0),
        )
        .expect("tombstone");
    assert_eq!(tombstones, 1);
    let logged = std::fs::read_to_string(&audit).expect("audit file");
    assert!(logged.contains("delete order="));
}
