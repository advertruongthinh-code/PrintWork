//! Issue #232: length limits of customer name and notes on single orders, and cells too long for XLSX.

use super::export_closed_month::{closed_month, column, export};
use super::monthly_closing::sql;
use super::printer_material::{accepted, change, draft, refused};
use super::*;

const MAX_CUSTOMER: usize = 200;
const MAX_NOTES: usize = 2000;
const MAX_CELL: usize = 32_767;

/// `count` characters of two bytes each: the limits count characters, not bytes.
fn chars(count: usize) -> String {
    "\u{00e9}".repeat(count)
}

/// Both fields at the limit, with spaces around them that do not count.
fn longest() -> Value {
    json!({ "customer_name": format!("  {}  ", chars(MAX_CUSTOMER)), "notes": format!("  {}  ", chars(MAX_NOTES)) })
}

fn too_long() -> [Value; 2] {
    [
        json!({ "customer_name": chars(MAX_CUSTOMER + 1) }),
        json!({ "notes": chars(MAX_NOTES + 1) }),
    ]
}

/// Text that was stored before the limits.
fn store(h: &TestHarness, id: i64, customer: &str, notes: &str) {
    must(
        raw_db(h).execute(
            "UPDATE orders SET customer_name = ?1, notes = ?2 WHERE id = ?3",
            (customer, notes, id),
        ),
        "store text",
    );
}

#[tokio::test]
async fn creating_an_order_limits_customer_and_notes() {
    let h = TestHarness::new(0);
    let pc = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let created = pc.ok("POST", "/api/orders", Some(longest())).await;
    assert_eq!(created["order"]["customer_name"], chars(MAX_CUSTOMER));
    assert_eq!(created["order"]["notes"], chars(MAX_NOTES));

    must(std::fs::write(h.dropzone_dir.join("a.tif"), b"tif"), "file");
    for body in too_long() {
        let from_tray = json!({ "dropzone_rel_paths": ["a.tif"], "common": body });
        for (uri, body) in [
            ("/api/orders", body),
            ("/api/orders/batch-draft", from_tray),
        ] {
            let (status, err) = pc.send("POST", uri, Some(body)).await;
            assert_eq!(status, StatusCode::BAD_REQUEST, "{uri}: {err}");
            assert_eq!(err["error_code"], "validation_failed", "{uri}");
        }
    }
    assert_eq!(count_rows(&h, "SELECT COUNT(*) FROM orders"), 1);
}

#[tokio::test]
async fn editing_an_order_limits_only_the_text_that_changes() {
    let h = TestHarness::new(0);
    let (printer, _, material, _) = h.seed_catalogs();
    let pc = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let id = draft(&pc, printer, material).await;
    accepted(&pc, id, "", longest()).await;
    for body in too_long() {
        refused(&pc, id, "", body, 400, "validation_failed").await;
    }

    let (customer, notes) = (chars(MAX_CUSTOMER + 50), chars(MAX_NOTES + 50));
    store(&h, id, &customer, &notes);
    // The WPF client sends every field back, also the ones nobody touched.
    for body in [
        json!({ "quantity": 2 }),
        json!({ "quantity": 3, "customer_name": customer, "notes": notes }),
    ] {
        let kept = accepted(&pc, id, "", body).await;
        assert_eq!(kept["order"]["customer_name"], customer);
        assert_eq!(kept["order"]["notes"], notes);
    }
    for body in too_long() {
        refused(&pc, id, "", body, 400, "validation_failed").await;
    }
    // One field can be shortened while the other is still too long.
    accepted(&pc, id, "", json!({ "notes": "short" })).await;
    accepted(&pc, id, "", json!({ "customer_name": "ACME" })).await;
}

#[tokio::test]
async fn an_order_with_text_over_the_limit_is_not_duplicated() {
    let h = TestHarness::new(0);
    let (printer, _, material, _) = h.seed_catalogs();
    let pc = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let id = draft(&pc, printer, material).await;
    for (customer, notes, fits) in [
        (MAX_CUSTOMER, MAX_NOTES, true),
        (MAX_CUSTOMER + 1, 1, false),
        (1, MAX_NOTES + 1, false),
    ] {
        store(&h, id, &chars(customer), &chars(notes));
        let before = count_rows(&h, "SELECT COUNT(*) FROM orders");
        let (status, answer) = change(&pc, id, "/duplicate", json!({})).await;
        assert_eq!(status.is_success(), fits, "{customer}/{notes}: {answer}");
        let revision = pc.detail(id).await["order"]["revision"].clone();
        let batch = json!({ "batch_op_id": uuid::Uuid::new_v4().to_string(), "items": [
            { "id": id, "expected_revision": revision, "client_op_id": uuid::Uuid::new_v4().to_string() }
        ]});
        let answer = pc
            .ok("POST", "/api/orders/batch/duplicate", Some(batch))
            .await;
        let added = count_rows(&h, "SELECT COUNT(*) FROM orders") - before;
        assert_eq!(added, if fits { 2 } else { 0 }, "{customer}/{notes}");
        if !fits {
            assert_eq!(answer["failed"][0]["error_code"], "validation_failed");
        }
    }
}

#[tokio::test]
async fn text_too_long_for_a_cell_is_cut_and_the_export_still_works() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let uri = closed_month(&h, &boss, 1).await;
    // The formula guard adds one unit; the emoji takes two and does not fit into the last one.
    let customer = format!("={}", "a".repeat(MAX_CELL));
    let notes = format!("{}\u{1f600}", "n".repeat(MAX_CELL - 1));
    let set = format!("customer_name = '{customer}'");
    sql(
        &h,
        &format!(
            "UPDATE monthly_report_items SET {set}; UPDATE orders SET {set}, notes = '{notes}';"
        ),
    );
    let live = json!({ "filters": {} });
    for (uri, body) in [(uri.as_str(), None), ("/api/exports/xlsx", Some(live))] {
        let file = export(&boss, uri, body).await;
        let cut = format!("'={}", "a".repeat(MAX_CELL - 2));
        assert!(column(&file, "Customer") == [cut], "{uri}: customer");
        assert!(
            column(&file, "Notes") == ["n".repeat(MAX_CELL - 1)],
            "{uri}: notes"
        );
    }
}
