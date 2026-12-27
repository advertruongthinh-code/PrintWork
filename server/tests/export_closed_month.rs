//! Issue #223: the XLSX file of a closed month with chosen columns and a chosen order.

use super::monthly_closing::{at, close, seed_order, sql};
use super::*;

const MONTH: &str = "2020-02";
const DAY: i64 = 86_400_000;
const REQUIRED: [&str; 5] = ["code", "customer", "performer", "area", "doneAt"];

/// Closes a month with `orders` completed orders, one a day, and returns the URI of its file.
pub(super) async fn closed_month(h: &TestHarness, boss: &Pc<'_>, orders: i64) -> String {
    for day in 1..=orders {
        seed_order(h, Some(at(MONTH, day * DAY)));
    }
    let report = close(boss, MONTH).await;
    format!("/api/reports/monthly/{}/xlsx", report["id"])
}

/// Without a body there is no content type either, as in the client.
pub(super) async fn export(pc: &Pc<'_>, uri: &str, body: impl Into<Option<Value>>) -> Vec<u8> {
    let body = body.into();
    let bare = body.is_none();
    let mut req = pc.request("POST", uri, body);
    if bare {
        req.headers_mut().remove(header::CONTENT_TYPE);
    }
    let resp = must(pc.h.router.clone().oneshot(req).await, "oneshot");
    let status = resp.status();
    let bytes = must(resp.into_body().collect().await, "collect").to_bytes();
    assert_eq!(
        status,
        StatusCode::OK,
        "{}",
        String::from_utf8_lossy(&bytes)
    );
    bytes.to_vec()
}

/// The text between each `open` and the next `close`.
fn between<'a>(xml: &'a str, open: &'a str, close: &'a str) -> impl Iterator<Item = &'a str> {
    xml.split(open)
        .skip(1)
        .filter_map(move |rest| rest.split(close).next())
}

/// The cells of sheet 1 or 2 as the file stores them: text as it is, a number with `#` in front.
fn sheet(file: &[u8], number: u8) -> Vec<Vec<String>> {
    let mut zip = must(
        zip::ZipArchive::new(std::io::Cursor::new(file)),
        "open xlsx",
    );
    let mut part = |name: &str| {
        let mut xml = String::new();
        must(
            must(zip.by_name(name), name).read_to_string(&mut xml),
            "read xml",
        );
        xml
    };
    let strings = part("xl/sharedStrings.xml");
    let strings: Vec<&str> = between(&strings, "<si>", "</si>")
        .map(|si| must_some(between(si, "<t", "</t>").next(), "text"))
        .map(|t| must_some(t.split_once('>'), "text start").1)
        .collect();
    let xml = part(&format!("xl/worksheets/sheet{number}.xml"));
    let mut rows: Vec<Vec<String>> = Vec::new();
    for row in between(&xml, "<row ", "</row>") {
        let mut cells = Vec::new();
        for cell in between(row, "<c r=\"", "</c>") {
            // An empty cell is left out of the file. No sheet here goes past column Z.
            let col = usize::from(cell.as_bytes()[0] - b'A');
            cells.resize(col, String::new());
            let value = must_some(between(cell, "<v>", "</v>").next(), "value");
            cells.push(if cell.contains("t=\"s\"") {
                strings[must(value.parse::<usize>(), "string index")].to_string()
            } else {
                format!("#{value}")
            });
        }
        let width = rows.first().map_or(0, Vec::len);
        cells.resize(cells.len().max(width), String::new());
        rows.push(cells);
    }
    rows
}

/// The column with this header, without the header.
pub(super) fn column(file: &[u8], header: &str) -> Vec<String> {
    let rows = sheet(file, 2);
    let col = must_some(rows[0].iter().position(|h| h == header), header);
    rows[1..].iter().map(|r| r[col].clone()).collect()
}

#[tokio::test]
async fn a_closed_month_file_has_the_chosen_columns_in_the_chosen_order() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let uri = closed_month(&h, &boss, 2).await;
    let due = at(MONTH, DAY) / 1000;
    sql(
        &h,
        &format!(
            "UPDATE monthly_report_items SET customer_name = '=1+1', post_process_names = 'Cut',
                    width_mm = 2000, height_mm = 3000, quantity = 2, area_mm2 = 12005000
             WHERE order_code = 'SEED-0';
             UPDATE orders SET notes = '@x', expected_delivery_at = {due} WHERE code = 'SEED-0';"
        ),
    );

    // Without the new fields: the file of every client so far.
    let usual = export(&boss, &uri, None).await;
    #[rustfmt::skip]
    let all = [
        ["OrderCode", "Customer", "Coordinator", "Operator", "Printer", "Material", "PostProcesses", "WidthMm", "HeightMm",
         "Quantity", "AreaM2", "FileVersion", "ReceivedDate", "ExpectedDeliveryAt", "CompletedAt", "Notes"],
        ["SEED-0", "'=1+1", "Coord One", "In 01", "Taimes C8", "Hiflex 3.2m", "Cut", "#2000", "#3000",
         "#2", "#12.005", "V1", "2020-01-01", "02/02/2020 12:00 AM", "02/02/2020 12:00 AM", "'@x"],
        ["SEED-1", "ACME", "Coord One", "In 01", "Taimes C8", "Hiflex 3.2m", "", "#100", "#100",
         "#1", "#0.01", "V1", "2020-01-01", "", "03/02/2020 12:00 AM", ""],
    ];
    assert_eq!(sheet(&usual, 2), all);
    let summary = sheet(&usual, 1);
    assert_eq!(summary[1], ["In 01", "#2", "#12.015"]);
    assert_eq!(summary[2][0], "FinalizeNetworkZone");

    for body in [
        json!({}),
        json!({ "columns": null, "sort": null }),
        json!({ "filters": "whatever an old client sends", "later": [1] }),
    ] {
        let file = export(&boss, &uri, body.clone()).await;
        assert_eq!(sheet(&file, 2), all, "{body}");
        assert_eq!(sheet(&file, 1), summary, "{body}");
    }

    let every_key = json!([
        "code",
        "customer",
        "assignee",
        "performer",
        "printer",
        "material",
        "finishes",
        "dims",
        "qty",
        "area",
        "version",
        "received",
        "due",
        "doneAt",
        "note"
    ]);
    let file = export(&boss, &uri, json!({ "columns": every_key })).await;
    assert_eq!(sheet(&file, 2), all);

    let chosen = json!({
        "filters": {},
        "labels": { "col_customer": "=evil" },
        "columns": ["area", "dims", "code", "doneAt", "customer", "performer", "note"],
        "sort": [{ "key": "area", "dir": "asc" }]
    });
    #[rustfmt::skip]
    let expected = [
        ["AreaM2", "WidthMm", "HeightMm", "OrderCode", "CompletedAt", "'=evil", "Operator", "Notes"],
        ["#0.01", "#100", "#100", "SEED-1", "03/02/2020 12:00 AM", "ACME", "In 01", ""],
        ["#12.005", "#2000", "#3000", "SEED-0", "02/02/2020 12:00 AM", "'=1+1", "In 01", "'@x"],
    ];
    let file = export(&boss, &uri, chosen.clone()).await;
    assert_eq!(sheet(&file, 2), expected);
    assert_eq!(
        sheet(&file, 1),
        summary,
        "the summary does not follow the columns"
    );

    // A coordinator gets the same rows, still without the network zone.
    let coord = Pc::login(&h, "coord1", "PC-COORD").await;
    let file = export(&coord, &uri, chosen.clone()).await;
    assert_eq!(sheet(&file, 2), expected);
    assert_eq!(sheet(&file, 1), summary[..2]);

    // The other export route does not know the new fields, and gives managers the zone as the last column.
    let other = "/api/exports/xlsx";
    sql(
        &h,
        "UPDATE orders SET last_network_zone = 'workshop_lan' WHERE code = 'SEED-1'",
    );
    let live = json!({
        "filters": { "month": MONTH }, "columns": ["zone"], "sort": chosen["sort"]
    });
    let file = export(&boss, other, live.clone()).await;
    let rows = sheet(&file, 2);
    let zone = NetworkZone::WorkshopLan.display_vi();
    assert_eq!(rows[0], [&all[0][..], &["LastNetworkZone"]].concat());
    let row = must_some(rows.iter().find(|r| r[0] == "SEED-1"), "SEED-1");
    assert_eq!(*row, [&all[2][..], &[zone]].concat());
    let file = export(&coord, other, live).await;
    assert_eq!(sheet(&file, 2)[0], all[0]);
}

#[tokio::test]
async fn a_closed_month_file_refuses_bad_columns_and_sorts_before_making_a_file() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let uri = closed_month(&h, &boss, 1).await;
    // With a file in place of the folder, any attempt to make an export file is a 500.
    must(std::fs::remove_dir(&h.tmp_dir), "remove tmp");
    must(std::fs::write(&h.tmp_dir, b""), "block tmp");
    let good = json!({ "columns": REQUIRED });
    let (status, _) = boss.send("POST", &uri, Some(good.clone())).await;
    assert_eq!(status, StatusCode::INTERNAL_SERVER_ERROR);

    let with = |extra: &str| {
        let columns = [&REQUIRED[..], &[extra]].concat();
        json!({ "columns": columns })
    };
    let mut bad = vec![
        with("status"),
        with("zone"),
        with("Note"),
        with(""),
        with("code"),
        json!({ "columns": [] }),
        json!({ "sort": [{ "key": "zone", "dir": "asc" }] }),
        json!({ "sort": [{ "key": "qty", "dir": "asc" }, { "key": "qty", "dir": "desc" }] }),
        json!({ "sort": [{ "key": "qty", "dir": "ASC" }] }),
        json!({ "sort": [{ "key": "qty" }] }),
        json!({ "sort": vec![json!({ "key": "qty", "dir": "asc" }); 1000] }),
    ];
    for missing in REQUIRED {
        bad.push(json!({ "columns": REQUIRED.into_iter().filter(|k| *k != missing).collect::<Vec<_>>() }));
    }
    for body in bad {
        let (status, answer) = boss.send("POST", &uri, Some(body.clone())).await;
        assert_eq!(status, StatusCode::BAD_REQUEST, "{body}: {answer}");
        assert_eq!(answer["error_code"], "validation_failed", "{body}");
    }

    // The wrong JSON type stops at the parser, whose answer is plain text.
    for columns in [json!("code"), json!([1]), json!({ "code": 1 })] {
        let body = json!({ "columns": columns });
        let (status, _) = boss.send("POST", &uri, Some(body.clone())).await;
        assert_eq!(status, StatusCode::UNPROCESSABLE_ENTITY, "{body}");
    }

    let worker = Pc::login(&h, "in01", "PC-01").await;
    for body in [good, with("zone")] {
        let (status, answer) = worker.send("POST", &uri, Some(body)).await;
        assert_eq!(status, StatusCode::FORBIDDEN);
        assert_eq!(answer["error_code"], "forbidden_role");
    }
}

/// Exports sorted by `sort` and returns which of the seeded orders, from 1, each row is.
async fn order_of(pc: &Pc<'_>, uri: &str, sort: Value) -> Vec<usize> {
    let file = export(pc, uri, json!({ "sort": sort })).await;
    column(&file, "CompletedAt")
        .iter()
        .map(|done| must(done[..2].parse::<usize>(), "day") - 1)
        .collect()
}

/// Runs one `SET` clause for each order, counted from 1.
fn set_each(h: &TestHarness, table: &str, id: &str, sets: &[&str]) {
    for (row, set) in (1..).zip(sets) {
        sql(h, &format!("UPDATE {table} SET {set} WHERE {id} = {row}"));
    }
}

const ITEMS: (&str, &str) = ("monthly_report_items", "order_id");
const ORDERS: (&str, &str) = ("orders", "id");

#[tokio::test]
async fn a_closed_month_file_sorts_every_text_column_and_leaves_blanks_last() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let uri = closed_month(&h, &boss, 6).await;
    for ((table, id), field, key) in [
        (ITEMS, "order_code", "code"),
        (ITEMS, "customer_name", "customer"),
        (ITEMS, "assignee_display_name", "assignee"),
        (ITEMS, "performer_display_name", "performer"),
        (ITEMS, "printer_name", "printer"),
        (ITEMS, "material_name", "material"),
        (ITEMS, "post_process_names", "finishes"),
        (ORDERS, "notes", "note"),
    ] {
        let names = ["\u{110}\u{f4}ng", "dz", "", "\u{c1}nh", "\u{e2}n", "E"];
        let sets = names.map(|name| format!("{field} = '{name}'"));
        set_each(&h, table, id, &sets.each_ref().map(String::as_str));
        for (dir, expected) in [("asc", [4, 5, 2, 1, 6, 3]), ("desc", [6, 1, 2, 5, 4, 3])] {
            let sort = json!([{ "key": key, "dir": dir }]);
            assert_eq!(order_of(&boss, &uri, sort).await, expected, "{key} {dir}");
        }
    }

    // People with one name are told apart by username.
    let people = [
        ("in02", "L\u{e2}n"),
        ("in01", "Lan"),
        ("in03", "Lan"),
        ("in02", "L\u{e2}n"),
        ("in01", "Lan"),
        ("in03", "Lan"),
    ];
    let sets = people.map(|(user, name)| {
        format!("performer_username = '{user}', performer_display_name = '{name}'")
    });
    set_each(&h, ITEMS.0, ITEMS.1, &sets.each_ref().map(String::as_str));
    let performer = json!({ "key": "performer", "dir": "asc" });
    assert_eq!(
        order_of(&boss, &uri, json!([performer])).await,
        [2, 5, 3, 6, 1, 4]
    );
    let newest_first = json!([performer, { "key": "doneAt", "dir": "desc" }]);
    assert_eq!(
        order_of(&boss, &uri, newest_first).await,
        [5, 2, 6, 3, 4, 1]
    );
}

#[tokio::test]
async fn a_closed_month_file_sorts_numbers_and_dates_by_value_and_keeps_ties_in_order() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let uri = closed_month(&h, &boss, 4).await;
    for ((table, id), key, sets, asc, desc) in [
        (
            ITEMS,
            "qty",
            [
                "quantity = 10",
                "quantity = 9",
                "quantity = 100",
                "quantity = 9",
            ],
            [2, 4, 1, 3],
            [3, 1, 2, 4],
        ),
        (
            ITEMS,
            "area",
            [
                "area_mm2 = 10",
                "area_mm2 = 9",
                "area_mm2 = 100",
                "area_mm2 = 9",
            ],
            [2, 4, 1, 3],
            [3, 1, 2, 4],
        ),
        // By width times height, as in the tables of the client.
        (
            ITEMS,
            "dims",
            [
                "width_mm = 10, height_mm = 10",
                "width_mm = 3, height_mm = 40",
                "width_mm = 50, height_mm = 1",
                "width_mm = 100, height_mm = 1",
            ],
            [3, 1, 4, 2],
            [2, 1, 4, 3],
        ),
        (
            ORDERS,
            "version",
            [
                "file_version = 10",
                "file_version = 9",
                "file_version = 100",
                "file_version = 9",
            ],
            [2, 4, 1, 3],
            [3, 1, 2, 4],
        ),
        (
            ORDERS,
            "due",
            [
                "expected_delivery_at = 1700000000",
                "expected_delivery_at = NULL",
                "expected_delivery_at = 1800000000",
                "expected_delivery_at = 1600000000",
            ],
            [4, 1, 3, 2],
            [3, 1, 4, 2],
        ),
        (
            ORDERS,
            "received",
            [
                "received_date = '2020-01-10'",
                "received_date = NULL",
                "received_date = '2020-02-01'",
                "received_date = '2019-12-31'",
            ],
            [4, 1, 3, 2],
            [3, 1, 4, 2],
        ),
        (
            ITEMS,
            "doneAt",
            ["done_at = done_at"; 4],
            [1, 2, 3, 4],
            [4, 3, 2, 1],
        ),
    ] {
        set_each(&h, table, id, &sets);
        for (dir, expected) in [("asc", asc), ("desc", desc)] {
            let sort = json!([{ "key": key, "dir": dir }]);
            assert_eq!(order_of(&boss, &uri, sort).await, expected, "{key} {dir}");
        }
    }
}

/// In the order of `new Intl.Collator("vi")`, the collator of the client's `table-controller.js` (node, ICU 78.3).
/// It puts a decomposed name level with its composed twin; there the bytes decide.
#[rustfmt::skip]
const COLLATED: [&str; 71] = [
    "_x", "(x)", "10", "9", "an", "An", "AN", "\u{e0}n", "\u{1ea3}n", "\u{e3}n", "\u{e1}n", "\u{c1}n", "\u{1ea1}n",
    "anh", "\u{c1}nh", "ao", "az", "\u{103}n", "\u{e2}n", "\u{1ea5}n", "b", "Bar \"B\"", "Bar \u{201c}B\u{201d}", "Bar \"C\"", "B\u{ec}nh", "B\u{ed}nh", "d", "dz",
    "\u{111}a", "\u{110}a", "\u{111}\u{f4}ng", "\u{110}\u{f4}ng", "\u{110}o\u{302}ng Ha\u{300}",
    "\u{110}\u{f4}ng H\u{e0}", "e", "\u{ea}", "\u{ea} a", "In 02", "In 10", "In 2", "In-02", "In02", "Lan", "Lan Anh",
    "Lan-Anh", "LanAnh", "L\u{e2}n", "Nguyen Binh", "Nguy\u{1ec5}n", "Nguy\u{1ec5}n An",
    "Nguye\u{302}\u{303}n Bo\u{323}\u{302}", "Nguy\u{1ec5}n B\u{1ed9}", "Nguy\u{ea}n Chi", "o", "oz", "\u{f4}",
    "\u{1ed9}", "\u{1a1}", "\u{1edb}", "\u{1a1}a", "O\u{31b}\u{301}t", "\u{1eda}t", "p", "Tr\u{e2}n",
    "Tr\u{1ea7}n D\u{169}ng", "Tr\u{1ea7}n \u{110}\u{1ee9}c", "u", "uz", "\u{1b0}", "\u{1b0}a", "v",
];

#[tokio::test]
async fn a_closed_month_file_sorts_names_as_the_client_tables_do() {
    let h = TestHarness::new(0);
    h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    for second in 0..COLLATED.len() as i64 {
        seed_order(&h, Some(at(MONTH, second * 1000)));
    }
    let report = close(&boss, MONTH).await;
    let uri = format!("/api/reports/monthly/{}/xlsx", report["id"]);
    // Far from the expected order: 25 and 71 have no common factor.
    let mixed: Vec<&str> = (0..COLLATED.len())
        .map(|i| COLLATED[(i * 25 + 11) % COLLATED.len()])
        .collect();
    let sets: Vec<String> = mixed
        .iter()
        .map(|name| format!("customer_name = '{name}'"))
        .collect();
    let sets: Vec<&str> = sets.iter().map(String::as_str).collect();
    set_each(&h, ITEMS.0, ITEMS.1, &sets);

    let mut expected = COLLATED.to_vec();
    for dir in ["asc", "desc"] {
        let sort = json!([{ "key": "customer", "dir": dir }]);
        let file = export(&boss, &uri, json!({ "sort": sort })).await;
        assert_eq!(column(&file, "Customer"), expected, "{dir}");
        expected.reverse();
    }
}
