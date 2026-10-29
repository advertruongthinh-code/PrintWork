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
