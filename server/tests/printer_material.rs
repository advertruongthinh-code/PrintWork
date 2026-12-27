//! Issue #210: emptying the material of a draft, changing printer and material in one request, and drafts whose
//! saved printer or material was retired.

use super::*;

/// The Taimes takes only the first material and the WitColor only the second, so neither can change alone.
fn exclusive_catalogs(h: &TestHarness) -> (i64, i64, i64, i64) {
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let sid = h.seed_db_session_id();
    let links =
        h.db.set_printer_materials(p1, &[m1], "boss", sid, NetworkZone::OfficeLan);
    must(links, "p1 takes m1 only");
    (p1, p2, m1, m2)
}

fn set_active(h: &TestHarness, table: &str, id: i64, active: bool) {
    let sql = format!("UPDATE {table} SET active = {active} WHERE id = {id}");
    must(raw_db(h).execute_batch(&sql), &sql);
}

/// A complete draft of in01 with its file attached.
pub(super) async fn draft(pc: &Pc<'_>, printer: i64, material: i64) -> i64 {
    let file = format!("{}.tif", uuid::Uuid::new_v4().simple());
    must(
        std::fs::write(pc.h.dropzone_dir.join(&file), b"tif"),
        "write file",
    );
    let body = json!({ "dropzone_rel_paths": [file], "common": {
        "customer_name": "ACME", "performer_username": "in01", "received_date": "2026-12-01",
        "printer_id": printer, "material_id": material, "width_mm": 100, "height_mm": 100, "quantity": 1
    }});
    let drafts = pc.ok("POST", "/api/orders/batch-draft", Some(body)).await;
    must_some(drafts["items"][0]["order"]["id"].as_i64(), "draft id")
}

/// Sends `body` with the current revision and a reason; `action` is empty for PATCH.
pub(super) async fn change(
    pc: &Pc<'_>,
    id: i64,
    action: &str,
    mut body: Value,
) -> (StatusCode, Value) {
    let conn = raw_db(pc.h);
    let revision: i64 = must(
        conn.query_row("SELECT revision FROM orders WHERE id = ?1", [id], |r| {
            r.get(0)
        }),
        "revision",
    );
    for (key, value) in [
        ("expected_revision", json!(revision)),
        ("reason_code", json!("data_entry_correction")),
    ] {
        if body.get(key).is_none() {
            body[key] = value;
        }
    }
    let method = if action.is_empty() { "PATCH" } else { "POST" };
    pc.send(method, &format!("/api/orders/{id}{action}"), Some(body))
        .await
}

pub(super) async fn accepted(pc: &Pc<'_>, id: i64, action: &str, body: Value) -> Value {
    let step = format!("{action} {body}");
    let (status, detail) = change(pc, id, action, body).await;
    assert_eq!(status, StatusCode::OK, "{step}: {detail}");
    detail
}

/// The request fails with this status and code, and leaves the order and its history alone.
pub(super) async fn refused(
    pc: &Pc<'_>,
    id: i64,
    action: &str,
    body: Value,
    status: u16,
    code: &str,
) {
    let step = format!("{action} {body}");
    let state = || {
        let sql = "SELECT revision || '/' || printer_id || '/' || COALESCE(material_id, '-') || '/' ||
                          delivery_seq || '/' || (SELECT COUNT(*) FROM order_events e WHERE e.order_id = o.id)
                   FROM orders o WHERE id = ?1";
        must(
            raw_db(pc.h).query_row(sql, [id], |r| r.get::<_, String>(0)),
            sql,
        )
    };
    let before = state();
    let (got, err) = change(pc, id, action, body).await;
    assert_eq!(got.as_u16(), status, "{step}: {err}");
    assert_eq!(err["error_code"], code, "{step}");
    assert_eq!(state(), before, "{step}");
}

/// The JSON kept in the newest history entry: type, before, after.
fn last_event(detail: &Value) -> (String, Value, Value) {
    let event = must_some(detail["events"].as_array().and_then(|e| e.last()), "event");
    let parsed = |key: &str| {
        must(
            serde_json::from_str(must_some(event[key].as_str(), key)),
            key,
        )
    };
    let kind = must_some(event["event_type"].as_str(), "type").to_string();
    (kind, parsed("before_json"), parsed("after_json"))
}

#[tokio::test]
async fn explicit_null_empties_the_material_of_a_draft_only() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = exclusive_catalogs(&h);
    let operator = Pc::login(&h, "in01", "PC-01").await;
    for user in ["coord1", "boss"] {
        let pc = Pc::login(&h, user, "PC-OFFICE").await;
        let id = draft(&pc, p1, m1).await;

        // An old body leaves the field out, so the old material still blocks the new printer.
        let printer_only = json!({ "printer_id": p2 });
        refused(&pc, id, "", printer_only, 422, "material_incompatible").await;
        let kept = accepted(&pc, id, "", json!({ "notes": "call first" })).await;
        assert_eq!(kept["order"]["material_id"], m1);
        let empty = json!({ "printer_id": p2, "material_id": null });
        refused(&operator, id, "", empty.clone(), 403, "forbidden_role").await;

        let emptied = accepted(&pc, id, "", empty).await;
        assert_eq!(emptied["order"]["printer_id"], p2);
        assert_eq!(emptied["order"]["material_id"], Value::Null);
        assert_eq!(emptied["order"]["material_name"], Value::Null);
        let (kind, before, after) = last_event(&emptied);
        assert_eq!(kind, "edited");
        assert_eq!(
            (&before["printer_id"], &after["printer_id"]),
            (&json!(p1), &json!(p2))
        );
        assert_eq!(before["material_id"], m1);
        assert_eq!(after["material_id"], Value::Null);
        refused(&pc, id, "/publish", json!({}), 400, "validation_failed").await;

        accepted(&pc, id, "", json!({ "material_id": m2 })).await;
        accepted(&pc, id, "/publish", json!({})).await;
        for body in [
            json!({ "material_id": null }),
            json!({ "material_id": null, "quantity": 2 }),
        ] {
            refused(&pc, id, "", body, 400, "validation_failed").await;
        }
        let kept = accepted(&pc, id, "", json!({ "quantity": 2 })).await;
        assert_eq!(kept["order"]["material_id"], m2);
    }
}

#[tokio::test]
async fn one_request_changes_printer_and_material_together() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = exclusive_catalogs(&h);
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let operator = Pc::login(&h, "in01", "PC-01").await;
    let uri = "/change-printer";
    let both = json!({ "printer_id": p2, "material_id": m2 });

    for pc in [&coord, &boss] {
        let id = boss.publish("in01", 1, p1, m1).await[0];
        let mine = operator.detail(id).await["my_delivery"].clone();
        operator.ack(vec![ack_item(id, &mine, "seen")]).await;

        // One at a time neither works: the server checks the pair after each request.
        for (action, body) in [
            ("", json!({ "material_id": m2 })),
            (uri, json!({ "printer_id": p2 })),
            (uri, json!({ "printer_id": p2, "material_id": null })),
            (uri, json!({ "printer_id": p2, "material_id": m1 })),
        ] {
            refused(pc, id, action, body, 422, "material_incompatible").await;
        }
        let unknown = json!({ "printer_id": p2, "material_id": 9999 });
        refused(pc, id, uri, unknown, 404, "catalog_item_not_found").await;
        for (table, row) in [("materials", m2), ("printers", p2)] {
            set_active(&h, table, row, false);
            refused(pc, id, uri, both.clone(), 400, "validation_failed").await;
            set_active(&h, table, row, true);
        }
        refused(&operator, id, uri, both.clone(), 403, "forbidden_role").await;
        let mut stale = both.clone();
        stale["expected_revision"] = json!(1);
        refused(pc, id, uri, stale, 409, "revision_conflict").await;

        let mut rx = h.events.subscribe();
        let detail = accepted(pc, id, uri, both.clone()).await;
        assert_eq!(detail["order"]["printer_id"], p2);
        assert_eq!(detail["order"]["material_id"], m2);
        assert_eq!(detail["order"]["seen_at"], Value::Null);
        assert_eq!(detail["order"]["delivery_seq"], 2);
        assert_eq!(detail["delivery_summary"]["wave_reason"], "printer_changed");
        assert_eq!(
            last_event(&detail),
            (
                "printer_changed".to_string(),
                json!({ "printer_id": p1, "material_id": m1 }),
                json!({ "printer_id": p2, "material_id": m2 }),
            )
        );
        let sent = drain(&mut rx);
        assert_eq!(sent.len(), 1, "{sent:?}");
        assert_eq!(sent[0].event_type, ServerEventType::OrderUrgentAlert);
        assert_eq!(sent[0].alert_kind, Some(AlertKind::PrinterChanged));
        assert_eq!(sent[0].target_username.as_deref(), Some("in01"));
    }

    // The new printer is too narrow, a coordinator owes a reason, and a draft is changed by PATCH.
    let id = boss.publish("in01", 1, p1, m1).await[0];
    let no_reason = json!({ "printer_id": p2, "material_id": m2, "reason_code": null });
    refused(&coord, id, uri, no_reason, 400, "validation_failed").await;
    let wide = json!({ "width_mm": 2000, "height_mm": 2000 });
    accepted(&coord, id, "", wide).await;
    refused(&coord, id, uri, both.clone(), 422, "roll_width_exceeded").await;
    let id = draft(&coord, p1, m1).await;
    refused(&coord, id, uri, both, 422, "order_immutable_in_status").await;
}

#[tokio::test]
async fn joint_change_leaves_the_same_marks_as_the_two_single_changes() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let operator = Pc::login(&h, "in01", "PC-01").await;
    let month = vn_year_month_from_ms(now_ms());
    let mut marks = Vec::new();
    let single = vec![
        ("", json!({ "material_id": m2 })),
        ("/change-printer", json!({ "printer_id": p2 })),
    ];
    let joint = vec![(
        "/change-printer",
        json!({ "printer_id": p2, "material_id": m2 }),
    )];
    for steps in [single, joint] {
        // The order is in a closed month and was reopened, with its mark cleared to see who sets it again.
        let id = boss.publish("in01", 1, p1, m1).await[0];
        accepted(&boss, id, "/complete", json!({})).await;
        let finalize = format!("/api/reports/monthly/{month}/finalize");
        boss.ok("POST", &finalize, None).await;
        accepted(&boss, id, "/reopen", json!({})).await;
        let clear = "UPDATE monthly_reports SET has_post_finalize_changes = 0";
        must(raw_db(&h).execute_batch(clear), clear);
        let mine = operator.detail(id).await["my_delivery"].clone();
        operator.ack(vec![ack_item(id, &mine, "seen")]).await;

        let waves = steps.len() as i64;
        let start = boss.detail(id).await["order"]["delivery_seq"].as_i64();
        let mut last = Value::Null;
        for (action, body) in steps {
            last = accepted(&boss, id, action, body).await;
        }
        let opened = last["order"]["delivery_seq"].as_i64().zip(start);
        assert_eq!(opened.map(|(end, start)| end - start), Some(waves));
        let mine = operator.detail(id).await["my_delivery"].clone();
        marks.push(json!({
            "printer": last["order"]["printer_id"], "material": last["order"]["material_id"],
            "seen_at": last["order"]["seen_at"], "wave_reason": last["delivery_summary"]["wave_reason"],
            "event": last_event(&last).0, "workshop": mine["state"],
            "month": count_rows(&h, "SELECT SUM(has_post_finalize_changes) FROM monthly_reports"),
        }));
    }
    assert_eq!(marks[0], marks[1]);
    assert_eq!(marks[1]["seen_at"], Value::Null);
    assert_eq!(marks[1]["month"], 0);
}

#[tokio::test]
async fn change_printer_without_material_works_as_before() {
    let h = TestHarness::new(0);
    let (p1, p2, _, m2) = h.seed_catalogs();
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let id = coord.publish("in01", 1, p1, m2).await[0];
    // Left out, null and the saved material all mean the same; the history names the printer only.
    for (from, to, extra) in [
        (p1, p2, json!({})),
        (p2, p1, json!({ "material_id": null })),
        (p1, p2, json!({ "material_id": m2 })),
    ] {
        let mut body = extra;
        body["printer_id"] = json!(to);
        let detail = accepted(&coord, id, "/change-printer", body).await;
        assert_eq!(detail["order"]["material_id"], m2);
        assert_eq!(
            last_event(&detail),
            (
                "printer_changed".to_string(),
                json!({ "printer_id": from }),
                json!({ "printer_id": to })
            )
        );
    }
}

#[tokio::test]
async fn draft_with_a_retired_pair_saves_other_fields_but_does_not_publish() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    for (table, row) in [("materials", m1), ("printers", p1)] {
        let id = draft(&coord, p1, m1).await;
        let other = draft(&coord, p2, m2).await;
        set_active(&h, table, row, false);

        accepted(&coord, id, "", json!({ "customer_name": "New" })).await;
        // The released client sends every field of the form, also the unchanged ones.
        let form = json!({ "printer_id": p1, "material_id": m1, "width_mm": 200, "notes": "x" });
        let saved = accepted(&coord, id, "", form).await;
        assert_eq!(saved["order"]["width_mm"], 200);
        assert_eq!(saved["order"]["material_id"], m1);
        let batch = json!({
            "items": [{ "id": id, "expected_revision": saved["order"]["revision"] }], "notes": "y"
        });
        let uri = "/api/orders/batch/patch-fields";
        let answer = coord.ok("POST", uri, Some(batch)).await;
        assert_eq!(answer["succeeded"][0]["id"], id, "{answer}");

        // Choosing the retired one is still refused, and so is publishing with it.
        let choose = json!({ "printer_id": p1, "material_id": m1 });
        refused(&coord, other, "", choose, 400, "validation_failed").await;
        refused(&coord, id, "/publish", json!({}), 400, "validation_failed").await;
        set_active(&h, table, row, true);
        accepted(&coord, id, "/publish", json!({})).await;
    }
}

#[tokio::test]
async fn two_changes_on_one_revision_let_only_the_first_through() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let coord = Pc::login(&h, "coord1", "PC-01").await;
    let boss = Pc::login(&h, "boss", "PC-02").await;
    let both = json!({ "printer_id": p2, "material_id": m2 });
    let empty = json!({ "material_id": null });
    for swapped in [false, true] {
        let published = boss.publish("in01", 1, p1, m1).await[0];
        let unpublished = draft(&boss, p1, m1).await;
        for (id, mut first, mut second) in [
            (
                published,
                ("/change-printer", both.clone()),
                ("", json!({ "quantity": 5 })),
            ),
            (unpublished, ("", empty.clone()), ("/publish", json!({}))),
        ] {
            // On one thread the request polled first tends to win, so each pair also runs swapped.
            if swapped {
                std::mem::swap(&mut first, &mut second);
            }
            let revision = boss.detail(id).await["order"]["revision"].clone();
            let with_revision = |mut body: Value| {
                body["expected_revision"] = revision.clone();
                body
            };
            let (a, b) = tokio::join!(
                change(&coord, id, first.0, with_revision(first.1)),
                change(&boss, id, second.0, with_revision(second.1)),
            );
            let (won, lost) = if a.0 == StatusCode::OK {
                (a, b)
            } else {
                (b, a)
            };
            assert_eq!(won.0, StatusCode::OK, "{won:?}");
            assert_eq!(lost.0, StatusCode::CONFLICT, "{lost:?}");
            assert_eq!(lost.1["error_code"], "revision_conflict");
            let order = boss.detail(id).await["order"].clone();
            assert!(order["published_at"].is_null() || order["material_id"].is_number());
            // Both parts of the joint change, or none.
            assert_eq!(order["printer_id"] == p2, order["material_id"] == m2);
        }
    }
}

/// Sends one batch request for these orders with their current revisions and returns the answer.
async fn batch(pc: &Pc<'_>, action: &str, ids: &[i64], mut body: Value) -> Value {
    let mut items = Vec::new();
    for id in ids {
        let revision = pc.detail(*id).await["order"]["revision"].clone();
        items.push(json!({ "id": id, "expected_revision": revision }));
    }
    body["items"] = json!(items);
    pc.ok("POST", &format!("/api/orders/batch/{action}"), Some(body))
        .await
}

/// `[id, status_code, error_code]` of every refused order of a batch.
fn failures(answer: &Value) -> Value {
    let failed = must_some(answer["failed"].as_array(), "failed");
    failed
        .iter()
        .map(|f| json!([f["id"], f["status_code"], f["error_code"]]))
        .collect()
}

#[tokio::test]
async fn a_draft_on_a_retired_printer_can_empty_its_material() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let id = draft(&coord, p1, m1).await;
    let same_printer = draft(&coord, p1, m1).await;
    let other = draft(&coord, p2, m2).await;
    let published = coord.publish("in01", 1, p1, m1).await[0];
    // A new size still has to fit the 1600 mm printer.
    let too_wide = json!({ "material_id": null, "width_mm": 3000, "height_mm": 3000 });
    refused(&coord, other, "", too_wide, 422, "roll_width_exceeded").await;
    assert_eq!(coord.detail(other).await["order"]["width_mm"], 100);
    let retire = format!("UPDATE printers SET active = 0, max_width_mm = 50 WHERE id = {p1}");
    must(raw_db(&h).execute_batch(&retire), &retire);

    let empty = json!({ "material_id": null });
    let emptied = accepted(&coord, id, "", empty.clone()).await;
    assert_eq!(emptied["order"]["material_id"], Value::Null);
    assert_eq!(emptied["order"]["printer_id"], p1);
    let form = json!({ "printer_id": p1, "material_id": null });
    accepted(&coord, same_printer, "", form.clone()).await;
    let fits = json!({ "material_id": null, "width_mm": 40, "height_mm": 40 });
    accepted(&coord, same_printer, "", fits).await;

    // Moving to the retired printer, publishing with it, and a published order stay refused.
    refused(&coord, other, "", form, 400, "validation_failed").await;
    refused(&coord, id, "/publish", json!({}), 400, "validation_failed").await;
    refused(&coord, published, "", empty, 400, "validation_failed").await;
}

#[tokio::test]
async fn change_printer_refuses_to_change_only_the_material() {
    let h = TestHarness::new(0);
    let (p1, _, m1, m2) = h.seed_catalogs();
    let uri = "/change-printer";
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let id = coord.publish("in01", 1, p1, m1).await[0];
    let mut rx = h.events.subscribe();
    let only_material = json!({ "printer_id": p1, "material_id": m2 });
    refused(&coord, id, uri, only_material, 400, "validation_failed").await;
    assert!(drain(&mut rx).is_empty());
    // As before: the same printer again, with or without the saved material.
    for body in [
        json!({ "printer_id": p1 }),
        json!({ "printer_id": p1, "material_id": m1 }),
    ] {
        let detail = accepted(&coord, id, uri, body).await;
        assert_eq!(last_event(&detail).0, "printer_changed");
        assert_eq!(drain(&mut rx).len(), 1);
    }
}

#[tokio::test]
async fn batch_edit_and_batch_publish_check_the_material_of_each_draft() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let wide = draft(&coord, p1, m2).await;
    let narrow = draft(&coord, p2, m2).await;
    let choose = json!({ "material_id": m1 });
    let edit = "patch-fields";

    let answer = batch(&coord, edit, &[narrow], choose.clone()).await;
    assert_eq!(
        failures(&answer),
        json!([[narrow, 422, "material_incompatible"]])
    );
    set_active(&h, "materials", m1, false);
    let answer = batch(&coord, edit, &[wide], choose).await;
    assert_eq!(failures(&answer), json!([[wide, 400, "validation_failed"]]));
    for id in [wide, narrow] {
        assert_eq!(coord.detail(id).await["order"]["material_id"], m2);
    }

    accepted(&coord, wide, "", json!({ "material_id": null })).await;
    let answer = batch(&coord, "publish", &[wide, narrow], json!({})).await;
    assert_eq!(failures(&answer), json!([[wide, 400, "validation_failed"]]));
    assert_eq!(answer["succeeded"][0]["id"], narrow, "{answer}");
}

#[tokio::test]
async fn unchanged_pair_outlives_its_compatibility_link() {
    let h = TestHarness::new(0);
    let (p1, _, m1, m2) = h.seed_catalogs();
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let id = draft(&coord, p1, m1).await;
    let other = draft(&coord, p1, m2).await;
    let sid = h.seed_db_session_id();
    let links =
        h.db.set_printer_materials(p1, &[m2], "boss", sid, NetworkZone::OfficeLan);
    must(links, "p1 no longer takes m1");

    accepted(&coord, id, "", json!({ "notes": "x" })).await;
    let answer = batch(&coord, "patch-fields", &[id], json!({ "notes": "y" })).await;
    assert_eq!(failures(&answer), json!([]));
    let choose = json!({ "material_id": m1 });
    refused(&coord, other, "", choose, 422, "material_incompatible").await;
    refused(
        &coord,
        id,
        "/publish",
        json!({}),
        422,
        "material_incompatible",
    )
    .await;
}
