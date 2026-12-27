//! Issue #223: export templates are kept per account on the server and never seen by another account.

use super::*;
use std::time::Duration;
use uuid::Uuid;

const TEMPLATES: &str = "/api/export-templates";

fn uri(id: Uuid) -> String {
    format!("{TEMPLATES}/{id}")
}

fn template(name: &str) -> Value {
    json!({
        "name": name, "screen": "orders", "filter": "trang_thai:done", "scope": "current_month",
        "sort": [{ "key": "due", "dir": "asc" }], "columns": ["code", "customer", "status"]
    })
}

fn with(mut base: Value, field: &str, value: Value) -> Value {
    base[field] = value;
    base
}

fn names(body: &Value) -> Vec<&str> {
    let list = must_some(body["templates"].as_array(), "templates");
    list.iter()
        .map(|t| must_some(t["name"].as_str(), "name"))
        .collect()
}

/// The stored text of one account's row.
fn row(h: &TestHarness, username: &str) -> Option<String> {
    let sql = "SELECT CAST(value AS TEXT) FROM app_settings WHERE key = 'export_templates:' || ?1";
    raw_db(h).query_row(sql, [username], |r| r.get(0)).ok()
}

fn set_row(h: &TestHarness, username: &str, value: impl rusqlite::ToSql) {
    let sql = "INSERT OR REPLACE INTO app_settings (key, value, updated_at, updated_by_username)
               VALUES ('export_templates:' || ?1, ?2, 0, ?1)";
    must(
        raw_db(h).execute(sql, rusqlite::params![username, value]),
        sql,
    );
}

/// Sends a PUT whose body is exactly `text`.
async fn put_text(pc: &Pc<'_>, id: Uuid, text: String) -> (StatusCode, Value) {
    let mut request = pc.request("PUT", &uri(id), None);
    *request.body_mut() = Body::from(text);
    let response = must(pc.h.router.clone().oneshot(request).await, "oneshot");
    let status = response.status();
    let bytes = must(response.into_body().collect().await, "collect").to_bytes();
    (status, serde_json::from_slice(&bytes).unwrap_or_default())
}

async fn refused(pc: &Pc<'_>, id: Uuid, body: Value, what: &str) {
    let (status, error) = pc.send("PUT", &uri(id), Some(body)).await;
    assert_eq!(status, StatusCode::BAD_REQUEST, "{what}: {error}");
    assert_eq!(error["error_code"], "validation_failed", "{what}");
}

#[tokio::test]
async fn an_account_reads_and_changes_only_its_own_templates() {
    let h = TestHarness::new(0);
    let boss = Pc::login(&h, "boss", "PC-01").await;
    let coord = Pc::login(&h, "coord1", "PC-02").await;
    let shared = Uuid::new_v4();
    let mut events = h.events.subscribe();
    let audited = "SELECT COUNT(*) FROM admin_audit_log";
    let audit_rows = count_rows(&h, audited);

    let first = pc_put(&coord, shared, template("Coordinator")).await;
    assert_eq!(names(&first), ["Coordinator"]);
    let coord_row = row(&h, "coord1");
    assert_eq!(
        boss.ok("GET", TEMPLATES, None).await,
        json!({ "templates": [] })
    );

    // The same id in another account is another template.
    let own = pc_put(&boss, shared, template("Boss")).await;
    assert_eq!(names(&own), ["Boss"]);
    assert_eq!(row(&h, "coord1"), coord_row);
    let left = boss.ok("DELETE", &uri(shared), None).await;
    assert_eq!(left, json!({ "templates": [] }));
    assert_eq!(row(&h, "coord1"), coord_row);
    assert_eq!(coord.ok("GET", TEMPLATES, None).await, first);

    // The directory may spell the account in another case.
    let hash = must(h.state.role_mapping.current(), "mapping");
    let created = h.db.create_session(
        &printwork_server::auth::sha256_hex(b"other-case"),
        "Coord1",
        "Coord One",
        RoleCode::Coordinator,
        "PC-03",
        NetworkZone::OfficeLan,
        must_some(hash.hash(), "mapping hash"),
        None,
    );
    must(created, "session");
    let other_case = Pc {
        h: &h,
        device: "PC-03",
        token: "other-case".to_string(),
    };
    assert_eq!(other_case.ok("GET", TEMPLATES, None).await, first);
    pc_put(&other_case, Uuid::new_v4(), template("Second")).await;
    let both = coord.ok("GET", TEMPLATES, None).await;
    assert_eq!(names(&both), ["Coordinator", "Second"]);

    let sql = "SELECT updated_by_username || '/' || network_zone FROM app_settings
               WHERE key = 'export_templates:coord1' AND updated_at > 0";
    let written: String = must(raw_db(&h).query_row(sql, [], |r| r.get(0)), sql);
    assert_eq!(written, "Coord1/workshop_lan");
    assert_eq!(count_rows(&h, audited), audit_rows);
    assert!(drain(&mut events).is_empty());
}

async fn pc_put(pc: &Pc<'_>, id: Uuid, body: Value) -> Value {
    pc.ok("PUT", &uri(id), Some(body)).await
}

#[tokio::test]
async fn a_template_keeps_its_place_and_a_repeated_request_changes_nothing_more() {
    let h = TestHarness::new(0);
    let boss = Pc::login(&h, "boss", "PC-01").await;
    let ids = [Uuid::new_v4(), Uuid::new_v4(), Uuid::new_v4()];
    for (id, name) in ids.iter().zip(["C", "A", "B"]) {
        pc_put(&boss, *id, template(name)).await;
    }

    // Any spelling of the UUID, and an id in the body, mean the template of the path.
    let edited = with(template("A2"), "id", json!("another"));
    let spelled = format!("{TEMPLATES}/{}", ids[1].simple().to_string().to_uppercase());
    let once = boss.ok("PUT", &spelled, Some(edited.clone())).await;
    assert_eq!(names(&once), ["C", "A2", "B"]);
    let expected: Vec<Value> = ids.iter().map(|id| json!(id.to_string())).collect();
    for (template, id) in must_some(once["templates"].as_array(), "templates")
        .iter()
        .zip(expected)
    {
        assert_eq!(template["id"], id);
    }
    assert_eq!(boss.ok("PUT", &spelled, Some(edited)).await, once);
    assert_eq!(boss.ok("GET", TEMPLATES, None).await, once);

    let left = boss.ok("DELETE", &uri(ids[0]), None).await;
    assert_eq!(names(&left), ["A2", "B"]);
    for unknown in [ids[0], Uuid::new_v4()] {
        assert_eq!(boss.ok("DELETE", &uri(unknown), None).await, left);
    }
    for method in ["PUT", "DELETE"] {
        let bad = format!("{TEMPLATES}/not-a-uuid");
        let (status, error) = boss.send(method, &bad, Some(template("X"))).await;
        assert_eq!(status, StatusCode::BAD_REQUEST, "{method}");
        assert_eq!(error["error_code"], "validation_failed", "{method}");
    }
    assert_eq!(boss.ok("GET", TEMPLATES, None).await, left);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn two_sessions_saving_at_the_same_time_keep_every_template() {
    let h = TestHarness::new(0);
    let tokens = [h.login("boss").await, h.login("boss").await];
    let start = Arc::new(tokio::sync::Barrier::new(20));
    let mut tasks = Vec::new();
    for n in 0..20 {
        let (router, token, start) = (h.router.clone(), tokens[n % 2].clone(), Arc::clone(&start));
        tasks.push(tokio::spawn(async move {
            let (uri, body) = (uri(Uuid::new_v4()), template(&format!("T{n:02}")));
            start.wait().await;
            send(&router, "PUT", &uri, Some(&token), Some(body)).await
        }));
    }
    for task in tasks {
        let (status, body) = must(task.await, "save");
        assert_eq!(status, StatusCode::OK, "{body}");
    }
    let (_, saved) = h.call_json("GET", TEMPLATES, Some(&tokens[0]), None).await;
    let mut saved = names(&saved);
    saved.sort_unstable();
    let expected: Vec<String> = (0..20).map(|n| format!("T{n:02}")).collect();
    assert_eq!(saved, expected);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn a_save_waits_for_a_write_from_another_connection_and_keeps_it() {
    let h = TestHarness::new(0);
    let token = h.login("boss").await;
    let conn = raw_db(&h);
    must(conn.execute_batch("BEGIN IMMEDIATE"), "begin");
    let router = h.router.clone();
    let mut save = tokio::spawn(async move {
        let body = Some(template("Second"));
        send(&router, "PUT", &uri(Uuid::new_v4()), Some(&token), body).await
    });
    let early = tokio::time::timeout(Duration::from_millis(300), &mut save).await;
    assert!(early.is_err(), "the save did not wait: {early:?}");

    let first = with(template("First"), "id", json!(Uuid::new_v4().to_string()));
    let sql = "INSERT INTO app_settings (key, value, updated_at, updated_by_username)
               VALUES ('export_templates:boss', ?1, 1, 'boss')";
    must(conn.execute(sql, [json!([first]).to_string()]), sql);
    must(conn.execute_batch("COMMIT"), "commit");
    let (status, saved) = must(save.await, "save");
    assert_eq!(status, StatusCode::OK, "{saved}");
    assert_eq!(names(&saved), ["First", "Second"]);
}

#[tokio::test]
async fn an_operator_has_no_export_templates() {
    let h = TestHarness::new(0);
    let operator = Pc::login(&h, "in01", "PC-01").await;
    set_row(&h, "in01", "[]");
    let one = uri(Uuid::new_v4());
    for (method, uri, body) in [
        ("GET", TEMPLATES, None),
        ("PUT", one.as_str(), Some(template("X"))),
        ("DELETE", one.as_str(), None),
    ] {
        let (status, error) = operator.send(method, uri, body).await;
        assert_eq!(status, StatusCode::FORBIDDEN, "{method}: {error}");
        assert_eq!(error["error_code"], "forbidden_role", "{method}");
    }
    assert_eq!(row(&h, "in01").as_deref(), Some("[]"));
}

#[tokio::test]
async fn a_session_revoked_while_its_request_runs_writes_nothing() {
    for (method, revoke) in [
        ("PUT", false),
        ("PUT", true),
        ("DELETE", false),
        ("DELETE", true),
    ] {
        let what = format!("{method}, revoked: {revoke}");
        let mut h = TestHarness::new(0);
        let hooks = TestHooks::new();
        h.state.test_hooks = Some(Arc::clone(&hooks));
        h.router = build_router(h.state.clone(), NetworkZone::OfficeLan, None);
        let boss = Pc::login(&h, "boss", "PC-01").await;
        let coord = Pc::login(&h, "coord1", "PC-02").await;
        let id = Uuid::new_v4();
        let saved = with(template("Before"), "id", json!(id.to_string()));
        set_row(&h, "coord1", json!([saved]).to_string());
        let before = row(&h, "coord1");
        let session = count_rows(&h, "SELECT id FROM sessions WHERE username = 'coord1'");

        let gate = hooks.pause_at(HookPoint::AfterAuthSession);
        let one = uri(id);
        let body = (method == "PUT").then(|| template("After"));
        let request = coord.send(method, &one, body);
        let meanwhile = async {
            gate.wait_reached().await;
            if revoke {
                let uri = format!("/api/admin/sessions/{session}/revoke");
                let (status, reply) = boss.send("POST", &uri, None).await;
                assert_eq!(status, StatusCode::OK, "{reply}");
            }
            gate.release();
        };
        let both = async { tokio::join!(request, meanwhile) };
        let ((status, reply), ()) = must(
            tokio::time::timeout(Duration::from_secs(10), both).await,
            &what,
        );
        if revoke {
            assert_eq!(status, StatusCode::UNAUTHORIZED, "{what}: {reply}");
            assert_eq!(reply["error_code"], "session_revoked", "{what}");
            assert_eq!(row(&h, "coord1"), before, "{what}");
        } else {
            assert_eq!(status, StatusCode::OK, "{what}: {reply}");
            assert_ne!(row(&h, "coord1"), before, "{what}");
        }
    }
}

#[tokio::test]
async fn every_limit_accepts_its_last_value_and_refuses_the_next() {
    let h = TestHarness::new(0);
    let boss = Pc::login(&h, "boss", "PC-01").await;
    let id = Uuid::new_v4();
    let keys = |n: usize| -> Vec<String> { (0..n).map(|i| format!("{i:0>32}")).collect() };
    let sort = |n: usize| -> Vec<Value> {
        let levels = keys(n).into_iter();
        levels
            .map(|key| json!({ "key": key, "dir": "desc" }))
            .collect()
    };
    // Four UTF-8 bytes and two UTF-16 units a character, so neither bytes nor units are counted.
    let wide = |n: usize| "\u{20000}".repeat(n);
    let key = "k".repeat(32);
    for (field, good, bad) in [
        ("name", json!(wide(60)), json!(wide(61))),
        ("name", json!("x"), json!("  ")),
        ("name", json!("a b"), json!("a\nb")),
        ("screen", json!(key), json!(format!("{key}k"))),
        ("screen", json!("reports"), json!("")),
        ("screen", json!("a_B9"), json!("a-b")),
        ("filter", json!(wide(2000)), json!(wide(2001))),
        ("filter", json!(""), json!("a\u{0}b")),
        ("scope", json!(key), json!(format!("{key}k"))),
        ("scope", Value::Null, json!("")),
        ("sort", json!(sort(32)), json!(sort(33))),
        (
            "sort",
            json!([]),
            json!([{ "key": "a", "dir": "asc" }, { "key": "a", "dir": "desc" }]),
        ),
        (
            "sort",
            json!([{ "key": "a", "dir": "asc" }]),
            json!([{ "key": "a", "dir": "ASC" }]),
        ),
        (
            "sort",
            json!([{ "key": "b", "dir": "desc" }]),
            json!([{ "key": "a b", "dir": "asc" }]),
        ),
        ("sort", json!([]), json!([["due", "asc"]])),
        ("columns", json!(keys(32)), json!(keys(33))),
        ("columns", json!(["code"]), json!([])),
        ("columns", json!(["b", "a"]), json!(["a", "b", "a"])),
        ("columns", json!(["doneAt"]), json!(["done.at"])),
        ("columns", json!(["code"]), json!([1])),
    ] {
        let what = format!("{field} {bad}");
        let saved = pc_put(&boss, id, with(template("T"), field, good.clone())).await;
        assert_eq!(saved["templates"][0][field], good, "{field}");
        refused(&boss, id, with(template("T"), field, bad), &what).await;
        assert_eq!(boss.ok("GET", TEMPLATES, None).await, saved, "{what}");
    }

    for field in ["name", "screen", "filter", "sort", "columns"] {
        let mut body = template("T");
        must_some(body.as_object_mut(), "object").remove(field);
        refused(&boss, id, body, &format!("no {field}")).await;
    }
    for body in [json!([]), json!("x"), Value::Null] {
        refused(&boss, id, body.clone(), &body.to_string()).await;
    }
    let (status, _) = put_text(&boss, id, "{".to_string()).await;
    assert_eq!(status, StatusCode::BAD_REQUEST);

    // The .NET client leaves a null scope out.
    let mut body = template("  Trimmed ");
    must_some(body.as_object_mut(), "object").remove("scope");
    let saved = pc_put(&boss, id, body).await;
    assert_eq!(saved["templates"][0]["scope"], Value::Null);
    assert!(saved["templates"][0].get("scope").is_some());
    assert_eq!(names(&saved), ["Trimmed"]);

    // The largest legal template, with every character escaped as the .NET client does.
    let largest = json!({
        "name": wide(60), "screen": key, "filter": wide(2000), "scope": key,
        "sort": sort(32), "columns": keys(32)
    });
    let text = largest.to_string().replace('\u{20000}', "\\ud840\\udc00");
    let (status, saved) = put_text(&boss, id, text).await;
    assert_eq!(status, StatusCode::OK, "{saved}");
    let expected = with(largest.clone(), "id", json!(id.to_string()));
    assert_eq!(saved, json!({ "templates": [expected] }));
    let padded = template("T").to_string() + &" ".repeat(40_000);
    let (status, error) = put_text(&boss, id, padded).await;
    assert_eq!(status, StatusCode::BAD_REQUEST, "a body over 32 KiB");
    assert_eq!(error["error_code"], "validation_failed");

    // What is stored may take 16 KiB, however few bytes the request needed.
    let empty = with(template("T"), "future", json!(""));
    let stored = with(empty, "id", json!(id.to_string()));
    let room = 16 * 1024 - stored.to_string().len();
    let filled = |n: usize| with(template("T"), "future", json!("x".repeat(n)));
    pc_put(&boss, id, filled(room)).await;
    refused(&boss, id, filled(room + 1), "one byte over 16 KiB").await;
    let numbers = format!("{{\"future\":[{}1],", "1e15,".repeat(3_000));
    let numbers = template("T").to_string().replacen('{', &numbers, 1);
    let (status, _) = put_text(&boss, id, numbers).await;
    assert_eq!(status, StatusCode::BAD_REQUEST, "15 KB that grow to 57 KB");

    for n in 1..50 {
        pc_put(&boss, Uuid::new_v4(), template(&format!("T{n}"))).await;
    }
    refused(&boss, Uuid::new_v4(), template("T50"), "template 51").await;
    let full = pc_put(&boss, id, template("Replaced")).await;
    assert_eq!(names(&full).len(), 50);
    assert_eq!(names(&full)[0], "Replaced");
    boss.ok("DELETE", &uri(id), None).await;
    let full = pc_put(&boss, id, template("T50")).await;
    assert_eq!(names(&full).last(), Some(&"T50"));
}

#[tokio::test]
async fn text_that_looks_like_code_comes_back_unchanged() {
    let h = TestHarness::new(0);
    let boss = Pc::login(&h, "boss", "PC-01").await;
    let id = Uuid::new_v4();
    for text in [
        r#"may_in:="Taimes T5" \ 'x' `y`"#,
        "kh\u{e1}ch:\u{110}\u{1eb7}ng Th\u{1ecb} Ng\u{1ecd}c \u{c1}nh",
        "D\u{61}\u{309}ng", // decomposed: must not be normalized
        "<script>alert(1)</script><img src=x onerror=alert(1)>",
        "'; DROP TABLE app_settings; --",
        "  =1+1 %_ {} $1 ?1  ",
    ] {
        let body = with(template(text.trim()), "filter", json!(text));
        let put = pc_put(&boss, id, body).await;
        assert_eq!(put["templates"][0]["filter"], text);
        assert_eq!(put["templates"][0]["name"], text.trim());
        assert_eq!(boss.ok("GET", TEMPLATES, None).await, put);
    }
}

#[tokio::test]
async fn fields_this_server_does_not_know_are_kept() {
    let h = TestHarness::new(0);
    let boss = Pc::login(&h, "boss", "PC-01").await;
    let newer = json!({
        "id": Uuid::new_v4().to_string(), "name": "Newer", "screen": "a screen of a later version",
        "layout": { "widths": [1, 2.5, null], "frozen": true }, "sort": "changed type"
    });
    set_row(&h, "boss", json!([newer]).to_string());
    let retention =
        "SELECT CAST(value AS INTEGER) FROM app_settings WHERE key = 'file_retention_days'";
    let days = count_rows(&h, retention);

    let id = Uuid::new_v4();
    let extra = with(
        template("Extra"),
        "layout",
        json!({ "widths": [3], "note": null }),
    );
    let extra = with(
        extra,
        "sort",
        json!([{ "key": "due", "dir": "asc", "nulls": "last" }]),
    );
    let saved = pc_put(&boss, id, extra.clone()).await;
    let extra = with(extra, "id", json!(id.to_string()));
    assert_eq!(saved, json!({ "templates": [newer, extra] }));
    let left = boss.ok("DELETE", &uri(id), None).await;
    assert_eq!(left, json!({ "templates": [newer] }));
    assert_eq!(count_rows(&h, retention), days);

    // The template itself is the first of 16 levels.
    let deep = |levels: usize| {
        let nested = format!("{}{}", "[".repeat(levels), "]".repeat(levels));
        template("Deep")
            .to_string()
            .replacen('{', &format!("{{\"future\":{nested},"), 1)
    };
    let (status, reply) = put_text(&boss, id, deep(15)).await;
    assert_eq!(status, StatusCode::OK, "{reply}");
    for levels in (16..=20).chain(120..=130) {
        let (status, reply) = put_text(&boss, id, deep(levels)).await;
        assert_eq!(status, StatusCode::BAD_REQUEST, "{levels}: {reply}");
        // `names` fails on a body that does not parse.
        let saved = boss.ok("GET", TEMPLATES, None).await;
        assert_eq!(names(&saved), ["Newer", "Deep"], "{levels}");
    }

    // The limits are for new content: a list from a later version can still be changed and emptied.
    let mut big = with(newer, "layout", json!("x".repeat(20_000)));
    for _ in 0..20 {
        big = with(big.clone(), "deep", json!([big["deep"]]));
    }
    set_row(&h, "boss", json!([big]).to_string());
    let saved = pc_put(&boss, id, template("Small")).await;
    assert_eq!(names(&saved), ["Newer", "Small"]);
    let left = boss.ok("DELETE", &uri(id), None).await;
    assert_eq!(left, json!({ "templates": [big] }));
    let big = must_some(big["id"].as_str(), "id");
    let left = boss.ok("DELETE", &format!("{TEMPLATES}/{big}"), None).await;
    assert_eq!(left, json!({ "templates": [] }));
}

#[tokio::test]
async fn an_unreadable_row_is_reported_and_never_overwritten() {
    let h = TestHarness::new(0);
    let boss = Pc::login(&h, "boss", "PC-01").await;
    let coord = Pc::login(&h, "coord1", "PC-02").await;
    let one = uri(Uuid::new_v4());
    for broken in [
        "",
        "secret-text",
        r#"[{"id":"secret-text","name":"cut"#,
        r#"{"id":"secret-text"}"#,
        r#"["secret-text"]"#,
        r#"[{"name":"secret-text"}]"#,
        r#"[{"id":7,"name":"secret-text"}]"#,
    ] {
        set_row(&h, "boss", broken);
        for (method, uri, body) in [
            ("GET", TEMPLATES, None),
            ("PUT", one.as_str(), Some(template("X"))),
            ("DELETE", one.as_str(), None),
        ] {
            let (status, error) = boss.send(method, uri, body).await;
            let what = format!("{method} {broken}: {error}");
            assert_eq!(status, StatusCode::INTERNAL_SERVER_ERROR, "{what}");
            assert_eq!(
                error,
                json!({
                    "error_code": "internal_error", "message": "saved export templates are unreadable"
                }),
                "{what}"
            );
            assert_eq!(row(&h, "boss").as_deref(), Some(broken), "{what}");
        }
    }
    // Bytes that are not text at all.
    set_row(&h, "boss", vec![0xFF_u8, 0x00]);
    let (status, error) = boss.send("GET", TEMPLATES, None).await;
    assert_eq!(status, StatusCode::INTERNAL_SERVER_ERROR);
    assert_eq!(error["message"], "saved export templates are unreadable");

    let saved = pc_put(&coord, Uuid::new_v4(), template("Mine")).await;
    assert_eq!(names(&saved), ["Mine"]);
}
