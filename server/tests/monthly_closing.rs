//! Issue #210: how a month was closed, how many orders changed after each closing, and the server's own closing.

use super::*;
use printwork_server::domain::vn_month_bounds_ms;

const MINUTE: i64 = 60_000;
const DAY: i64 = 24 * 60 * MINUTE;
/// 23:59 on day 1, counted from the start of the month.
const DUE: i64 = DAY - MINUTE;

/// `offset` milliseconds after 00:00 on day 1 of the month (UTC+7).
pub(super) fn at(month: &str, offset: i64) -> i64 {
    must(vn_month_bounds_ms(month), month).0 + offset
}

/// A published order of in01, completed at `done_at` or still waiting.
pub(super) fn seed_order(h: &TestHarness, done_at: Option<i64>) -> i64 {
    let conn = raw_db(h);
    must(
        conn.execute(
            "INSERT INTO orders (code, customer_name, assignee_username, assignee_display_name,
                                 performer_username, performer_display_name, received_date, printer_id, material_id,
                                 width_mm, height_mm, quantity, area_mm2, file_version, published_at, done_at, status,
                                 created_at, updated_at)
             SELECT 'SEED-' || COUNT(*), 'ACME', 'coord1', 'Coord One', 'in01', 'In 01', '2020-01-01',
                    (SELECT MIN(id) FROM printers), (SELECT MIN(id) FROM materials),
                    100, 100, 1, 10000, 1, 1, ?1, CASE WHEN ?1 IS NULL THEN 'pending' ELSE 'done' END, 1, 1
             FROM orders",
            [done_at],
        ),
        "seed order",
    );
    conn.last_insert_rowid()
}

pub(super) fn sql(h: &TestHarness, statements: &str) {
    must(raw_db(h).execute_batch(statements), statements);
}

async fn reports(pc: &Pc<'_>, month: &str) -> Vec<Value> {
    let uri = format!("/api/reports/monthly?year_month={month}");
    let view = pc.ok("GET", &uri, None).await;
    must_some(view["reports"].as_array(), "reports").clone()
}

/// `[revision_no, kind, has_post_finalize_changes, changed_orders]` of every closed version, newest first.
async fn closings(pc: &Pc<'_>, month: &str) -> Value {
    let rows = reports(pc, month).await;
    rows.iter()
        .map(|r| {
            json!([
                r["revision_no"],
                r["kind"],
                r["has_post_finalize_changes"],
                r["changed_orders"]
            ])
        })
        .collect()
}

pub(super) async fn close(pc: &Pc<'_>, month: &str) -> Value {
    let uri = format!("/api/reports/monthly/{month}/finalize");
    pc.ok("POST", &uri, None).await["report"].clone()
}

const SETTINGS: &str = "/api/admin/settings";

async fn switch_auto_close(manager: &Pc<'_>, on: bool) {
    let body = json!({ "monthly_auto_close": on });
    let answer = manager.ok("PUT", SETTINGS, Some(body)).await;
    assert_eq!(answer["monthly_auto_close"], on);
}

/// Changes one order through the API with its current revision; `batch/...` uses the batch endpoint.
async fn change(pc: &Pc<'_>, id: i64, action: &str, extra: Value) {
    let current = pc.ok("GET", &format!("/api/orders/{id}"), None).await;
    let mut item = extra;
    item["expected_revision"] = current["order"]["revision"].clone();
    if action.starts_with("batch/") {
        item["id"] = json!(id);
        let uri = format!("/api/orders/{action}");
        // `cancel_first` belongs to the request, not to its items.
        let body = json!({ "cancel_first": item["cancel_first"] == true, "items": [item] });
        let answer = pc.ok("POST", &uri, Some(body)).await;
        assert_eq!(answer["succeeded"][0]["id"], id, "{action}: {answer}");
    } else {
        let (method, uri) = match action {
            "edit" => ("PATCH", format!("/api/orders/{id}")),
            "done-at" => ("PATCH", format!("/api/orders/{id}/done-at")),
            _ => ("POST", format!("/api/orders/{id}/{action}")),
        };
        pc.ok(method, &uri, Some(item)).await;
    }
}

#[tokio::test]
async fn every_way_an_order_changes_after_a_closing_is_counted() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let feb = "2020-02";
    let this_month = vn_year_month_from_ms(now_ms());
    let op_id = uuid::Uuid::new_v4().to_string();
    let offline = json!({ "client_op_id": op_id, "expected_file_version": 1 });
    let batch_op =
        json!({ "client_op_id": uuid::Uuid::new_v4().to_string(), "expected_file_version": 1 });
    let (inside, outside) = (Some(at(feb, DAY)), Some(at("2020-03", DAY)));
    for (action, extra, done_at, month) in [
        ("reopen", json!({}), inside, feb),
        ("cancel", json!({}), inside, feb),
        ("batch/reopen", json!({}), inside, feb),
        ("batch/cancel", json!({}), inside, feb),
        ("soft-delete", json!({ "cancel_first": true }), inside, feb),
        (
            "batch/soft-delete",
            json!({ "cancel_first": true }),
            inside,
            feb,
        ),
        // Completion time moved within, out of and into the closed month.
        (
            "done-at",
            json!({ "done_at": at(feb, 2 * DAY) }),
            inside,
            feb,
        ),
        ("done-at", json!({ "done_at": outside }), inside, feb),
        ("done-at", json!({ "done_at": inside }), outside, feb),
        // A late completion joins a month that is already closed.
        ("complete", json!({}), None, this_month.as_str()),
        ("complete", offline, None, this_month.as_str()),
        (
            "batch/complete",
            json!({ "expected_file_version": 1 }),
            None,
            this_month.as_str(),
        ),
        ("batch/complete", batch_op, None, this_month.as_str()),
    ] {
        let id = seed_order(&h, done_at);
        let report = close(&boss, month).await;
        assert_eq!(report["kind"], "manual");
        assert_eq!(report["changed_orders"], 0);
        let rev = report["revision_no"].clone();
        let fresh = closings(&boss, month).await[0].clone();
        assert_eq!(fresh, json!([rev, "manual", false, 0]));
        change(&boss, id, action, extra).await;
        let changed = closings(&boss, month).await[0].clone();
        assert_eq!(changed, json!([rev, "manual", true, 1]), "{action} {month}");
    }

    // The delete paths alone: cancelling already counts, so the order is cancelled behind the server's back.
    for action in ["soft-delete", "batch/soft-delete"] {
        let id = seed_order(&h, inside);
        close(&boss, feb).await;
        sql(
            &h,
            &format!("UPDATE orders SET status = 'cancelled' WHERE id = {id}"),
        );
        assert_eq!(closings(&boss, feb).await[0][3], 0);
        change(&boss, id, action, json!({})).await;
        assert_eq!(closings(&boss, feb).await[0][3], 1, "{action}");
    }
}

#[tokio::test]
async fn an_order_counts_once_per_version_and_stays_counted_when_deleted() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let feb = "2020-02";
    let (a, b) = (
        seed_order(&h, Some(at(feb, DAY))),
        seed_order(&h, Some(at(feb, DAY))),
    );
    let late = seed_order(&h, Some(at("2020-03", DAY)));

    close(&boss, feb).await;
    // Edited, then changed back to where it was: still one changed order.
    change(&boss, a, "reopen", json!({})).await;
    change(&boss, a, "edit", json!({ "quantity": 2 })).await;
    change(&boss, a, "edit", json!({ "quantity": 1 })).await;
    change(&boss, a, "complete", json!({})).await;
    change(&boss, a, "done-at", json!({ "done_at": at(feb, DAY) })).await;
    assert_eq!(closings(&boss, feb).await, json!([[1, "manual", true, 1]]));
    change(&boss, b, "cancel", json!({})).await;
    assert_eq!(closings(&boss, feb).await, json!([[1, "manual", true, 2]]));

    // A new version starts at zero; later changes count in each version they concern.
    close(&boss, feb).await;
    assert_eq!(
        closings(&boss, feb).await,
        json!([[2, "manual", false, 0], [1, "manual", true, 2]])
    );
    change(&boss, late, "done-at", json!({ "done_at": at(feb, DAY) })).await;
    change(&boss, b, "soft-delete", json!({})).await;
    let both = json!([[2, "manual", true, 1], [1, "manual", true, 3]]);
    assert_eq!(closings(&boss, feb).await, both);

    // A counted order that no version holds can be deleted for good, and stays counted.
    sql(
        &h,
        &format!(
            "PRAGMA foreign_keys = ON;
             DELETE FROM order_events WHERE order_id = {late};
             DELETE FROM orders WHERE id = {late};"
        ),
    );
    assert_eq!(closings(&boss, feb).await, both);
}

#[tokio::test]
async fn cancelling_a_reopened_order_leaves_versions_that_never_held_it_alone() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let month = vn_year_month_from_ms(now_ms());
    let direct = json!({ "cancel_first": true });
    for (cancel, extra) in [
        ("cancel", json!({})),
        ("batch/cancel", json!({})),
        ("soft-delete", direct.clone()),
        ("batch/soft-delete", direct),
    ] {
        // Reopened before the closing: the order keeps its completion time, but the version does not hold it.
        let id = seed_order(&h, None);
        change(&boss, id, "complete", json!({})).await;
        change(&boss, id, "reopen", json!({})).await;
        let rev = close(&boss, &month).await["revision_no"].clone();
        change(&boss, id, cancel, extra.clone()).await;
        let newest = closings(&boss, &month).await[0].clone();
        assert_eq!(newest, json!([rev, "manual", false, 0]), "{cancel}");

        // Reopened between two closings: only the first version holds the order.
        let id = seed_order(&h, None);
        change(&boss, id, "complete", json!({})).await;
        close(&boss, &month).await;
        change(&boss, id, "reopen", json!({})).await;
        close(&boss, &month).await;
        change(&boss, id, cancel, extra.clone()).await;
        let versions = closings(&boss, &month).await;
        assert_eq!(versions[0][2], false, "{cancel}");
        assert_eq!(versions[0][3], 0, "{cancel}");
        assert_eq!(versions[1][3], 1, "{cancel}");
    }
}

#[tokio::test]
async fn changing_printer_and_material_of_a_closed_order_needs_a_reopen_which_already_counts_it() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let month = vn_year_month_from_ms(now_ms());
    let id = boss.publish("in01", 1, p1, m1).await[0];
    change(&boss, id, "complete", json!({})).await;
    close(&boss, &month).await;

    let both = json!({ "printer_id": p2, "material_id": m2 });
    let mut on_done = both.clone();
    on_done["expected_revision"] = boss.detail(id).await["order"]["revision"].clone();
    let uri = format!("/api/orders/{id}/change-printer");
    let (status, answer) = boss.send("POST", &uri, Some(on_done)).await;
    assert_eq!(status, StatusCode::UNPROCESSABLE_ENTITY, "{answer}");
    assert_eq!(answer["error_code"], "order_immutable_in_status");
    assert_eq!(
        closings(&boss, &month).await,
        json!([[1, "manual", false, 0]])
    );

    change(&boss, id, "reopen", json!({})).await;
    close(&boss, &month).await;
    change(&boss, id, "change-printer", both).await;
    // Counted once where the order is held; the version closed after the reopen never held it.
    let expected = json!([[2, "manual", false, 0], [1, "manual", true, 1]]);
    assert_eq!(closings(&boss, &month).await, expected);
}

#[tokio::test]
async fn versions_closed_before_the_upgrade_are_manual_and_never_show_a_guessed_number() {
    let mut h = TestHarness::new(0);
    let path = h._root.path().join("schema9.db");
    let old = must(rusqlite::Connection::open(&path), "old db");
    for migration in [
        include_str!("../migrations/0001_initial_schema.sql"),
        include_str!("../migrations/0002_dropzone_inbox.sql"),
        include_str!("../migrations/0003_deletion_audit_log.sql"),
        include_str!("../migrations/0004_duplicate_batch_receipts.sql"),
        include_str!("../migrations/0005_network_zone.sql"),
        include_str!("../migrations/0006_sessions_role_mapping_hash.sql"),
        include_str!("../migrations/0007_expected_delivery_and_catalog_lifecycle.sql"),
        include_str!("../migrations/0008_sessions_ad_sids.sql"),
        include_str!("../migrations/0009_order_deliveries.sql"),
    ] {
        must(old.execute_batch(migration), "old migration");
    }
    must(
        old.execute_batch(&format!(
            "INSERT INTO orders (id, code, assignee_username, assignee_display_name, performer_username, received_date,
                                 file_version, published_at, status, done_at, created_at, updated_at)
             VALUES (1, 'OLD-1', 'coord1', 'Coord One', 'in01', '2020-01-01', 1, 1, 'done', {done_at}, 1, 1);
             INSERT INTO monthly_reports (year_month, revision_no, created_by_username, created_by_display_name,
                                          total_orders, total_area_mm2, has_post_finalize_changes, created_at) VALUES
                 ('2020-02', 1, 'coord1', 'Coord One', 1, 10000, 1, 5),
                 ('2020-02', 2, 'coord1', 'Coord One', 1, 10000, 0, 6);
             ALTER TABLE monthly_reports ADD COLUMN changes_tracked INTEGER;",
            done_at = at("2020-02", DAY)
        )),
        "old data",
    );

    // A clashing column makes the second ALTER fail: nothing of the migration may stay.
    let version = |conn: &rusqlite::Connection| -> i64 {
        must(
            conn.query_row("PRAGMA user_version", [], |r| r.get(0)),
            "version",
        )
    };
    assert!(Db::open_with_deployment(&path, h.deployment_id).is_err());
    assert_eq!(version(&old), 9);
    assert!(old.prepare("SELECT kind FROM monthly_reports").is_err());
    must(
        old.execute_batch("ALTER TABLE monthly_reports DROP COLUMN changes_tracked"),
        "drop clash",
    );

    for _ in 0..2 {
        h.db = must(Db::open_with_deployment(&path, h.deployment_id), "upgrade");
    }
    assert_eq!(version(&old), 10);
    h.state.db = h.db.clone();
    h.router = build_router(h.state.clone(), NetworkZone::WorkshopLan, None);
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    assert_eq!(
        closings(&boss, "2020-02").await,
        json!([[2, "manual", false, 0], [1, "manual", true, null]])
    );
    let done_at = json!({ "done_at": at("2020-02", 2 * DAY) });
    change(&boss, 1, "done-at", done_at).await;
    let after = reports(&boss, "2020-02").await;
    assert_eq!(after[0]["changed_orders"], 1);
    assert_eq!(after[1]["has_post_finalize_changes"], true);
    assert!(after[1].get("changed_orders").is_none(), "{}", after[1]);

    // An empty database gets the same schema; a newer one is refused.
    let fresh = h._root.path().join("fresh.db");
    drop(must(Db::open(&fresh), "empty database"));
    let conn = must(rusqlite::Connection::open(&fresh), "fresh");
    assert_eq!(version(&conn), 10);
    let plan: String = must(
        conn.query_row(
            "EXPLAIN QUERY PLAN SELECT report_id FROM monthly_report_items WHERE order_id = 1",
            [],
            |r| r.get("detail"),
        ),
        "plan",
    );
    assert!(plan.contains("idx_monthly_report_items_order"), "{plan}");
    must(conn.execute_batch("PRAGMA user_version = 11"), "newer");
    assert!(Db::open(&fresh).is_err());
}

#[tokio::test]
async fn the_server_closes_december_at_2359_on_january_1_exactly_once() {
    let mut h = TestHarness::new(0);
    h.seed_catalogs();
    seed_order(&h, Some(at("2020-11", DAY)));
    seed_order(&h, Some(at("2020-12", 31 * DAY - 1)));
    let next = seed_order(&h, Some(at("2021-01", 0)));
    let total = |h: &TestHarness| count_rows(h, "SELECT COUNT(*) FROM monthly_reports");
    let due = at("2021-01", DUE);
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, true).await;

    h.db.run_monthly_auto_close_pass(due - MINUTE, &mut None);
    h.db.run_monthly_auto_close_pass(due - 1, &mut None);
    assert_eq!(total(&h), 0, "23:58");
    h.db.run_monthly_auto_close_pass(due, &mut None);
    assert_eq!(total(&h), 1, "23:59");
    // Repeated passes, a clock that jumps back and forth, and a restart.
    let passes = [due, due + 30_000, due - DAY / 2, due, due + 29 * DAY];
    for now in passes {
        h.db.run_monthly_auto_close_pass(now, &mut None);
    }
    let path = h._root.path().join("printwork.db");
    h.db = must(Db::open_with_deployment(&path, h.deployment_id), "restart");
    for now in passes {
        h.db.run_monthly_auto_close_pass(now, &mut None);
    }
    assert_eq!(total(&h), 1);

    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let report = reports(&boss, "2020-12").await[0].clone();
    assert_eq!(report["kind"], "auto");
    assert_eq!(report["revision_no"], 1);
    assert_eq!(report["created_by_username"], "system:auto");
    assert_eq!(report["created_by_display_name"], "H\u{1ec7} th\u{1ed1}ng");
    assert!(printwork_server::auth::validate_sam_account_name("system:auto").is_err());
    assert!(report.get("network_zone").is_none(), "{report}");
    assert_eq!(report["total_orders"], 1);
    assert_eq!(report["total_area_mm2"], 10_000);
    assert_eq!(report["created_at"], due);
    assert_eq!(report["changed_orders"], 0);
    let uri = format!("/api/reports/monthly/{}/xlsx", report["id"]);
    let (status, _) = boss.send("POST", &uri, Some(json!({}))).await;
    assert_eq!(status, StatusCode::OK);

    // Changes count on an automatic version too, and a person can close the month again.
    let moved = json!({ "done_at": at("2020-12", DAY) });
    change(&boss, next, "done-at", moved).await;
    assert_eq!(
        closings(&boss, "2020-12").await,
        json!([[1, "auto", true, 1]])
    );
    assert_eq!(close(&boss, "2020-12").await["kind"], "manual");
    h.db.run_monthly_auto_close_pass(due + DAY, &mut None);
    let versions = closings(&boss, "2020-12").await;
    assert_eq!(versions[0], json!([2, "manual", false, 0]));
    assert_eq!(versions[1][1], "auto");
    assert_eq!(total(&h), 2);

    // Workshop staff still cannot see or close a month.
    let worker = Pc::login(&h, "in01", "PC-01").await;
    for (method, uri) in [
        ("GET", "/api/reports/monthly?year_month=2020-12"),
        ("POST", "/api/reports/monthly/2020-12/finalize"),
    ] {
        assert_eq!(
            worker.send(method, uri, None).await.0,
            StatusCode::FORBIDDEN
        );
    }
}

#[tokio::test]
async fn a_server_that_was_down_closes_only_the_month_before_the_current_one() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, true).await;
    for month in ["2020-01", "2020-02", "2020-04"] {
        seed_order(&h, Some(at(month, DAY)));
    }
    let pass = |month: &str, offset: i64| {
        h.db.run_monthly_auto_close_pass(at(month, offset), &mut None);
    };
    // First start on 5 March: February only.
    pass("2020-03", 4 * DAY);
    assert_eq!(
        closings(&boss, "2020-02").await,
        json!([[1, "auto", false, 0]])
    );
    assert_eq!(closings(&boss, "2020-01").await, json!([]));

    // March has no completed order: a cancelled one keeps its completion time but does not count.
    let cancelled = seed_order(&h, Some(at("2020-03", DAY)));
    sql(
        &h,
        &format!("UPDATE orders SET status = 'cancelled' WHERE id = {cancelled}"),
    );
    pass("2020-04", 4 * DAY);
    assert_eq!(closings(&boss, "2020-03").await, json!([]));

    // April was closed by a person.
    close(&boss, "2020-04").await;
    pass("2020-05", DUE);
    assert_eq!(
        closings(&boss, "2020-04").await,
        json!([[1, "manual", false, 0]])
    );
}

#[tokio::test]
async fn a_failing_automatic_closing_leaves_nothing_behind_and_is_logged_once_until_it_recovers() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, true).await;
    seed_order(&h, Some(at("2020-02", DAY)));
    let total = "SELECT COUNT(*) FROM monthly_reports";
    let log_path = h._root.path().join("closing.log");
    let subscriber = tracing_subscriber::fmt()
        .with_ansi(false)
        .with_writer(must(std::fs::File::create(&log_path), "log"))
        .finish();
    let read_log = || must(std::fs::read_to_string(&log_path), "read log");
    let recovery = "had no error year_month=2020-02";
    tracing::subscriber::with_default(subscriber, || {
        let mut last_error = None;
        let mut pass = |month: &str, offset: i64| {
            h.db.run_monthly_auto_close_pass(at(month, offset), &mut last_error);
        };
        for failure in ["disk trouble", "other trouble"] {
            sql(
                &h,
                &format!(
                    "CREATE TRIGGER fail_items BEFORE INSERT ON monthly_report_items
                     BEGIN SELECT RAISE(ABORT, '{failure}'); END;"
                ),
            );
            (0..3).for_each(|_| pass("2020-03", DUE));
            assert_eq!(count_rows(&h, total), 0);
            // Nothing is due yet on the next day 1: that is no recovery, February is still open.
            pass("2020-04", 0);
            assert!(!read_log().contains("had no error"));
            sql(&h, "DROP TRIGGER fail_items;");
        }
        (0..3).for_each(|_| pass("2020-03", DUE));
    });
    assert_eq!(count_rows(&h, total), 1);
    let log = read_log();
    for message in ["disk trouble", "other trouble", recovery] {
        assert_eq!(log.matches(message).count(), 1, "{message}: {log}");
    }
    assert_eq!(log.matches("error=2020-02: ").count(), 2, "{log}");
}

#[tokio::test]
async fn automatic_closing_is_off_until_a_manager_switches_it_on() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    seed_order(&h, Some(at("2020-02", DAY)));
    let closed = || {
        h.db.run_monthly_auto_close_pass(at("2020-03", DUE), &mut None);
        count_rows(&h, "SELECT COUNT(*) FROM monthly_reports")
    };
    let state = async || {
        let settings = boss.ok("GET", SETTINGS, None).await;
        json!([
            settings["file_retention_days"],
            settings["monthly_auto_close"]
        ])
    };
    let audit = || {
        let rows = must(h.db.list_admin_audit_logs(), "audit");
        rows.into_iter()
            .filter(|row| row.target_type == "app_setting")
            .map(|row| {
                format!(
                    "{} {} {}",
                    row.actor_username, row.action_type, row.target_id
                )
            })
            .collect::<Vec<_>>()
    };
    assert_eq!(state().await, json!([14, false]));
    assert_eq!(closed(), 0);

    let switch_on = json!({ "monthly_auto_close": true });
    for (username, device) in [("coord1", "PC-COORD"), ("in01", "PC-01")] {
        let other = Pc::login(&h, username, device).await;
        for (method, body) in [("GET", None), ("PUT", Some(switch_on.clone()))] {
            let (status, answer) = other.send(method, SETTINGS, body).await;
            assert_eq!(status, StatusCode::FORBIDDEN, "{username} {method}");
            assert_eq!(answer["error_code"], "forbidden_role");
        }
    }
    // Refused as a whole: the valid field next to an invalid one is not saved either.
    for body in [
        json!({}),
        json!({ "file_retention_days": null, "monthly_auto_close": null }),
        json!({ "file_retention_days": 366, "monthly_auto_close": true }),
    ] {
        let (status, answer) = boss.send("PUT", SETTINGS, Some(body)).await;
        assert_eq!(status, StatusCode::BAD_REQUEST, "{answer}");
        assert_eq!(answer["error_code"], "validation_failed");
    }
    // An unchanged value writes nothing, and off is the value of a switch nobody has touched.
    let unchanged = json!({ "file_retention_days": 14, "monthly_auto_close": false });
    boss.ok("PUT", SETTINGS, Some(unchanged)).await;
    assert_eq!(state().await, json!([14, false]));
    assert!(audit().is_empty());
    assert_eq!(closed(), 0);

    boss.ok("PUT", SETTINGS, Some(switch_on.clone())).await;
    boss.ok("PUT", SETTINGS, Some(switch_on)).await;
    assert_eq!(state().await, json!([14, true]));
    // An installed client sends its whole model, which does not know the switch.
    let old_client = json!({ "file_retention_days": 30, "network_zone": null });
    let answer = boss.ok("PUT", SETTINGS, Some(old_client)).await;
    assert_eq!(answer["monthly_auto_close"], true);
    assert_eq!(state().await, json!([30, true]));
    assert_eq!(audit().len(), 2);

    let both = json!({ "file_retention_days": 7, "monthly_auto_close": false });
    boss.ok("PUT", SETTINGS, Some(both)).await;
    assert_eq!(state().await, json!([7, false]));
    assert_eq!(closed(), 0);
    let newest_first = [
        "boss disable_setting monthly_auto_close",
        "boss update_setting file_retention_days",
        "boss update_setting file_retention_days",
        "boss enable_setting monthly_auto_close",
    ];
    assert_eq!(audit(), newest_first);
}

#[tokio::test]
async fn a_switch_that_waited_for_another_write_is_logged_at_its_own_turn() {
    let h = TestHarness::new(0);
    let sid = h.seed_db_session_id();
    let other = raw_db(&h);
    must(other.execute_batch("BEGIN IMMEDIATE"), "other write");
    let (started, ready) = std::sync::mpsc::channel();
    let released = std::thread::scope(|threads| {
        threads.spawn(|| {
            must(started.send(()), "started");
            let saved =
                h.db.set_admin_settings(None, Some(true), "boss", sid, NetworkZone::OfficeLan);
            must(saved, "switch on");
        });
        must(ready.recv(), "ready");
        std::thread::sleep(std::time::Duration::from_millis(200));
        let released = now_ms();
        must(other.execute_batch("COMMIT"), "release");
        released
    });
    let logged = count_rows(&h, "SELECT MAX(created_at) FROM admin_audit_log");
    assert!(logged >= released, "{logged} < {released}");
}

#[tokio::test]
async fn the_switch_closes_the_previous_month_in_mid_month_and_survives_a_restart() {
    let mut h = TestHarness::new(0);
    h.seed_catalogs();
    for month in ["2020-01", "2020-02", "2020-03", "2020-04"] {
        seed_order(&h, Some(at(month, DAY)));
    }
    let closed = |h: &TestHarness, now: i64| {
        h.db.run_monthly_auto_close_pass(now, &mut None);
        count_rows(h, "SELECT COUNT(*) FROM monthly_reports")
    };
    assert_eq!(closed(&h, at("2020-03", 14 * DAY)), 0);
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, true).await;
    assert_eq!(closed(&h, at("2020-03", 14 * DAY + 30_000)), 1);
    let february = closings(&boss, "2020-02").await;
    assert_eq!(february, json!([[1, "auto", false, 0]]));

    let path = h._root.path().join("printwork.db");
    h.db = must(Db::open_with_deployment(&path, h.deployment_id), "restart");
    assert_eq!(closed(&h, at("2020-04", DUE)), 2);
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, false).await;
    assert_eq!(closed(&h, at("2020-05", DUE)), 2);
    assert_eq!(closings(&boss, "2020-03").await[0][1], "auto");
}

#[tokio::test]
async fn a_month_closed_before_its_end_gets_a_full_automatic_version() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, true).await;
    let month_after = |month: &str| {
        let (_, end) = must(vn_month_bounds_ms(month), month);
        vn_year_month_from_ms(end)
    };
    // The month still running, and one closed before it has even begun.
    let running = vn_year_month_from_ms(now_ms());
    let ahead = month_after(&running);
    for (month, early_orders) in [(&running, 1), (&ahead, 0)] {
        for _ in 0..early_orders {
            seed_order(&h, Some(at(month, 0)));
        }
        let early = close(&boss, month).await;
        assert_eq!(early["total_orders"], early_orders);
        seed_order(&h, Some(at(month, 27 * DAY)));
        let next = month_after(month);
        for offset in [DUE, DUE + 30_000, 9 * DAY] {
            h.db.run_monthly_auto_close_pass(at(&next, offset), &mut None);
        }
        let versions = reports(&boss, month).await;
        assert_eq!(versions.len(), 2, "{month}");
        assert_eq!(versions[0]["kind"], "auto");
        assert_eq!(versions[0]["revision_no"], 2);
        assert_eq!(versions[0]["total_orders"], early_orders + 1);
        let items = format!(
            "SELECT COUNT(*) FROM monthly_report_items WHERE report_id = {}",
            versions[0]["id"]
        );
        assert_eq!(count_rows(&h, &items), early_orders + 1);
        // The early version is exactly as the person left it.
        for field in ["id", "kind", "total_orders", "total_area_mm2", "created_at"] {
            assert_eq!(versions[1][field], early[field], "{month} {field}");
        }
    }
}

#[tokio::test]
async fn one_version_made_after_the_month_is_enough_and_early_ones_get_one_automatic_version() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, true).await;
    seed_order(&h, Some(at("2020-02", DAY)));
    let end = at("2020-03", 0);
    let mut automatic = Vec::new();
    // When each closing by hand was made, in milliseconds from the end of the month.
    for made in [
        &[-1][..],
        &[0],
        // The clock was set back between the two: the full version still counts.
        &[0, -1],
        &[-2, -1],
    ] {
        sql(
            &h,
            "DELETE FROM monthly_report_items; DELETE FROM monthly_reports;",
        );
        for offset in made {
            let id = close(&boss, "2020-02").await["id"].clone();
            let created = end + offset;
            sql(
                &h,
                &format!("UPDATE monthly_reports SET created_at = {created} WHERE id = {id}"),
            );
        }
        for offset in [DUE, DUE + 30_000, 9 * DAY] {
            h.db.run_monthly_auto_close_pass(at("2020-03", offset), &mut None);
        }
        automatic.push(count_rows(
            &h,
            "SELECT COUNT(*) FROM monthly_reports WHERE kind = 'auto'",
        ));
    }
    assert_eq!(automatic, [1, 0, 0, 1]);
}

#[tokio::test]
async fn a_person_and_the_server_closing_together_never_make_two_first_versions() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    switch_auto_close(&boss, true).await;
    let session = count_rows(&h, "SELECT MAX(id) FROM sessions WHERE username = 'boss'");
    // A second connection, so that only the database lock keeps the two apart.
    let path = h._root.path().join("printwork.db");
    let server = must(Db::open_with_deployment(&path, h.deployment_id), "server");
    for month in 1..=8 {
        let year_month = format!("2020-{month:02}");
        let now = at(&format!("2020-{:02}", month + 1), DUE);
        seed_order(&h, Some(at(&year_month, DAY)));
        let start = std::sync::Barrier::new(2);
        std::thread::scope(|threads| {
            threads.spawn(|| {
                start.wait();
                server.run_monthly_auto_close_pass(now, &mut None);
            });
            start.wait();
            let zone = NetworkZone::OfficeLan;
            let closed =
                h.db.finalize_monthly_report(&year_month, "boss", "Boss", session, zone);
            must(closed.map(|_| ()), "manual closing");
        });
        let versions = closings(&boss, &year_month).await;
        let manual_first = json!([[1, "manual", false, 0]]);
        let server_first = json!([[2, "manual", false, 0], [1, "auto", false, 0]]);
        assert!(
            versions == manual_first || versions == server_first,
            "{year_month}: {versions}"
        );
    }
}
