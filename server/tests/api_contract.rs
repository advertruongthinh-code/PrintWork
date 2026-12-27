//! API contract: the field names and types of every JSON response and event the server sends,
//! compared with `contracts/api/`. The .NET client tests read the same files. A field is `|null` or `?` only when
//! `run_scenario` sees it null or absent, so a response that can be null for a new reason needs a new step there.

use std::collections::{BTreeMap, BTreeSet};

use super::*;
use printwork_server::db::BatchOrderResponse;
use printwork_server::thumbs::ThumbnailService;
use serde_json::Map;

const REPO_ROOT: &str = concat!(env!("CARGO_MANIFEST_DIR"), "/..");
const ROUTES_SRC: &str = include_str!("../src/routes/mod.rs");
const EVENTS_SRC: &str = include_str!("../src/events.rs");

const HOW_TO_FIX: &str = "New field or endpoint: rerun this test with UPDATE_API_CONTRACT=1 and commit contracts/api/.\n\
    Removed, renamed or retyped field, or one that became optional/nullable: only allowed when \
    VERSION raises MAJOR and min_supported_version is raised with it; then rerun with UPDATE_API_CONTRACT=1.";

/// Routes without a JSON body, so without a contract file.
const NO_JSON: &[(&str, &str)] = &[
    ("GET /api/events", "SSE/WebSocket stream; see event.*.json"),
    ("GET /api/updates/{filename}", "binary installer package"),
    ("GET /api/dropzone/files/thumbnail", "binary JPEG"),
    ("GET /api/orders/{id}/thumbnail", "binary JPEG"),
    ("POST /api/reports/monthly/{id}/xlsx", "binary XLSX"),
    ("POST /api/exports/xlsx", "binary XLSX"),
    ("POST /api/auth/logout", "empty 200"),
    ("POST /api/orders/{id}/soft-delete", "empty 200"),
    ("DELETE /api/orders/{id}", "empty 200"),
    ("POST /api/admin/sessions/{id}/revoke", "empty 200"),
];

/// Fields that are null or `[]` in every response of every endpoint, so their type is unknown.
const NEVER_FILLED: &[(&str, &str)] = &[
    ("deleted_at", "deleted orders are never returned"),
    (
        "pending_dropzone_cleanup_path",
        "only rows from before the publish queue hold it",
    ),
];

type Fields<'a> = BTreeMap<&'a str, (bool, bool, &'a Value)>;

/// Splits the `name[?][|null]` keys of an object shape into name -> (optional, nullable, shape).
fn fields(shape: &Map<String, Value>) -> Fields<'_> {
    shape
        .iter()
        .map(|(key, value)| {
            let bare = key.strip_suffix("|null").unwrap_or(key);
            let name = bare.strip_suffix('?').unwrap_or(bare);
            (name, (name != bare, bare != key, value))
        })
        .collect()
}

fn names<'a>(a: &Fields<'a>, b: &Fields<'a>) -> BTreeSet<&'a str> {
    a.keys().chain(b.keys()).copied().collect()
}

fn child(path: &str, name: &str) -> String {
    format!("{path}{}{name}", if path.is_empty() { "" } else { "." })
}

fn shape_of(value: &Value, path: &str) -> Value {
    match value {
        Value::Null => json!("null"),
        Value::Bool(_) => json!("boolean"),
        Value::Number(n) if n.is_f64() => json!("number"),
        Value::Number(_) => json!("integer"),
        Value::String(_) => json!("string"),
        Value::Array(items) => {
            let path = format!("{path}[]");
            assert!(!items.contains(&Value::Null), "{path}: null array element");
            items
                .iter()
                .map(|item| shape_of(item, &path))
                .reduce(|a, b| merge(&a, &b, &path))
                .map_or(json!([]), |item| json!([item]))
        }
        Value::Object(map) => map
            .iter()
            .map(|(name, v)| {
                let suffix = if v.is_null() { "|null" } else { "" };
                (format!("{name}{suffix}"), shape_of(v, &child(path, name)))
            })
            .collect(),
    }
}

fn merge(a: &Value, b: &Value, path: &str) -> Value {
    match (a, b) {
        (Value::Object(a), Value::Object(b)) => {
            let (a, b) = (fields(a), fields(b));
            names(&a, &b)
                .into_iter()
                .map(|name| {
                    let (optional, nullable, shape) = match (a.get(name), b.get(name)) {
                        (Some(l), Some(r)) => {
                            (l.0 || r.0, l.1 || r.1, merge(l.2, r.2, &child(path, name)))
                        }
                        (Some(one), None) | (None, Some(one)) => (true, one.1, one.2.clone()),
                        (None, None) => unreachable!("name comes from one of the two"),
                    };
                    let optional = if optional { "?" } else { "" };
                    let nullable = if nullable { "|null" } else { "" };
                    (format!("{name}{optional}{nullable}"), shape)
                })
                .collect()
        }
        (Value::Array(l), Value::Array(r)) => match (l.first(), r.first()) {
            (Some(l), Some(r)) => json!([merge(l, r, &format!("{path}[]"))]),
            (Some(one), None) | (None, Some(one)) => json!([one]),
            (None, None) => json!([]),
        },
        _ if a == b => a.clone(),
        (Value::String(null), other) | (other, Value::String(null)) if null == "null" => {
            other.clone()
        }
        _ => panic!("{path}: mixed shapes {a} and {b}"),
    }
}

/// Sorts field names into those seen with a value and those seen as null or `[]`.
fn sort_names(
    shape: &Value,
    name: &str,
    filled: &mut BTreeSet<String>,
    empty: &mut BTreeSet<String>,
) {
    match shape {
        Value::Object(map) => {
            filled.insert(name.to_string());
            for (name, (_, _, shape)) in fields(map) {
                sort_names(shape, name, filled, empty);
            }
        }
        Value::Array(items) if !items.is_empty() => sort_names(&items[0], name, filled, empty),
        Value::String(scalar) if scalar != "null" => {
            filled.insert(name.to_string());
        }
        _ => {
            empty.insert(name.to_string());
        }
    }
}

/// Lists the differences between two shapes as (breaks released clients, description).
fn diff(old: &Value, new: &Value, path: &str, out: &mut Vec<(bool, String)>) {
    match (old, new) {
        (Value::Object(old), Value::Object(new)) => {
            let (old, new) = (fields(old), fields(new));
            for name in names(&old, &new) {
                let at = child(path, name);
                match (old.get(name), new.get(name)) {
                    (Some(o), Some(n)) => {
                        for (mark, was, is) in [("?", o.0, n.0), ("|null", o.1, n.1)] {
                            if was != is {
                                let verb = if is { "gained" } else { "lost" };
                                out.push((is, format!("{at}: {verb} the `{mark}` mark")));
                            }
                        }
                        diff(o.2, n.2, &at, out);
                    }
                    (Some(_), None) => out.push((true, format!("{at}: field removed"))),
                    _ => out.push((false, format!("{at}: new field"))),
                }
            }
        }
        (Value::Array(old), Value::Array(new)) if !old.is_empty() && !new.is_empty() => {
            diff(&old[0], &new[0], &format!("{path}[]"), out);
        }
        _ if old == new => {}
        _ => {
            let was_unknown = *old == json!("null") || (*old == json!([]) && new.is_array());
            out.push((!was_unknown, format!("{path}: type {old} became {new}")));
        }
    }
}

/// Reads every `METHOD /path` from the route table in `build_router`.
fn parse_routes(src: &str) -> Vec<String> {
    let table = src
        .split_once("fn build_router(")
        .and_then(|(_, rest)| rest.split_once("api.layer("));
    let (table, _) = must_some(table, "route table in routes/mod.rs");
    for unsupported in [".nest(", ".merge(", "_service("] {
        assert!(
            !table.contains(unsupported),
            "teach parse_routes about {unsupported}"
        );
    }
    let mut routes = Vec::new();
    for chunk in table.split(".route(").skip(1) {
        let path = must_some(chunk.split('"').nth(1), "route path");
        let before = routes.len();
        for method in ["get", "post", "put", "patch", "delete"] {
            let is_call = |(at, _): (usize, &str)| {
                !chunk[..at].ends_with(|c: char| c.is_alphanumeric() || c == '_')
            };
            if chunk.match_indices(&format!("{method}(")).any(is_call) {
                routes.push(format!("{} {path}", method.to_uppercase()));
            }
        }
        assert!(routes.len() > before, "no known method on route {path}");
    }
    routes
}

/// Catalog responses differ by kind; post-processes share the materials shape and file.
fn contract_labels(route: &str) -> Vec<String> {
    if route.contains("{kind}") {
        ["printers", "materials"]
            .map(|kind| route.replace("{kind}", kind))
            .to_vec()
    } else {
        vec![route.to_string()]
    }
}

struct Actor {
    router: Router,
    token: String,
}

struct Contract {
    h: TestHarness,
    dep: String,
    routes: Vec<String>,
    /// (`endpoint` or `event`, its label) -> union of every response shape seen.
    shapes: BTreeMap<(&'static str, String), Value>,
}

impl Contract {
    fn record(&mut self, kind: &'static str, label: &str, value: &Value) {
        let shape = shape_of(value, "");
        self.shapes
            .entry((kind, label.to_string()))
            .and_modify(|seen| *seen = merge(seen, &shape, ""))
            .or_insert(shape);
    }

    fn label(&self, method: &str, uri: &str) -> String {
        let path = uri.split('?').next().unwrap_or(uri);
        let wanted = format!("{method} {path}");
        let route = self
            .routes
            .iter()
            .filter(|route| {
                route.split('/').count() == wanted.split('/').count()
                    && route
                        .split('/')
                        .zip(wanted.split('/'))
                        .all(|(seg, part)| seg == part || seg.starts_with('{'))
            })
            .min_by_key(|route| route.matches('{').count());
        let kind = usize::from(!path.starts_with("/api/catalogs/printers"));
        let labels = contract_labels(must_some(route.map(String::as_str), &wanted));
        labels[kind.min(labels.len() - 1)].clone()
    }

    async fn send(&self, who: &Actor, method: &str, uri: &str, body: Value) -> (StatusCode, Value) {
        let body = (!body.is_null()).then_some(body);
        let (token, dep) = (Some(who.token.as_str()), Some(self.dep.as_str()));
        send_with_dep(&who.router, method, uri, token, dep, body).await
    }

    async fn call(&mut self, who: &Actor, method: &str, uri: &str, body: Value) -> Value {
        let (status, value) = self.send(who, method, uri, body).await;
        assert!(status.is_success(), "{method} {uri}: {status} {value}");
        if !value.is_null() {
            let label = self.label(method, uri);
            self.record("endpoint", &label, &value);
        }
        value
    }

    async fn fail(&mut self, who: &Actor, method: &str, uri: &str, body: Value) {
        let (status, value) = self.send(who, method, uri, body).await;
        assert!(!status.is_success(), "{method} {uri} should fail: {value}");
        self.record("endpoint", "error", &value);
    }

    async fn login(&mut self, router: &Router, username: &str) -> Actor {
        let mut actor = Actor {
            router: router.clone(),
            token: String::new(),
        };
        let body = json!({ "username": username, "password": "secret" });
        let login = self.call(&actor, "POST", "/api/auth/login", body).await;
        actor.token = must_some(login["token"].as_str(), "token").to_string();
        actor
    }

    async fn probe(&self) {
        let h = &self.h;
        let probe = h
            .nas_probe
            .run_probe_once(&h.db, &h.files, h.workshop_probe.as_ref());
        must(probe.await, "probe");
    }

    fn sql(&self, sql: &str) {
        let conn = must(
            rusqlite::Connection::open(self.h._root.path().join("printwork.db")),
            "db",
        );
        must(conn.execute(sql, []), sql);
    }

    /// Everything the scenario failed to cover, or lists here that went stale.
    fn coverage_problems(&self) -> Vec<String> {
        let mut problems = Vec::new();
        for route in &self.routes {
            let excluded = NO_JSON.iter().any(|(r, _)| r == route);
            for label in contract_labels(route) {
                let seen = self.shapes.contains_key(&("endpoint", label.clone()));
                if seen == excluded {
                    problems.push(if seen {
                        format!("{label}: listed in NO_JSON but answered JSON")
                    } else {
                        format!("{label}: no JSON response seen; call it in run_scenario or list it in NO_JSON")
                    });
                }
            }
        }
        for (route, _) in NO_JSON {
            if !self.routes.iter().any(|r| r == route) {
                problems.push(format!("{route}: listed in NO_JSON but not a route"));
            }
        }

        let variants = EVENTS_SRC
            .split_once("pub enum ServerEventType {")
            .and_then(|(_, rest)| rest.split_once('}'));
        let (variants, _) = must_some(variants, "ServerEventType in events.rs");
        let variants = variants
            .lines()
            .filter_map(|l| l.split("//").next())
            .filter(|l| l.trim_end().ends_with(','));
        let seen: Vec<_> = self
            .shapes
            .keys()
            .filter(|(kind, _)| *kind == "event")
            .collect();
        // Two more than the enum: `server.hello` and `stream_ready` open every stream.
        if seen.len() != variants.count() + 2 {
            problems.push(format!(
                "ServerEventType variants not all seen, only {seen:?}"
            ));
        }

        // Null in one endpoint is fine (a new draft has no `done_at`) while another one shows the type.
        let (mut filled, mut empty) = (BTreeSet::new(), BTreeSet::new());
        for shape in self.shapes.values() {
            sort_names(shape, "", &mut filled, &mut empty);
        }
        for name in empty.difference(&filled) {
            if !NEVER_FILLED.iter().any(|(known, _)| known == name) {
                problems.push(format!(
                    "{name}: only null or [] seen; make run_scenario fill it, or list it in \
                     NEVER_FILLED if the server never can"
                ));
            }
        }
        for (name, _) in NEVER_FILLED {
            if filled.contains(*name) || !empty.contains(*name) {
                problems.push(format!("{name}: stale NEVER_FILLED entry"));
            }
        }
        problems
    }
}

fn file_stem(kind: &str, label: &str) -> String {
    if kind == "event" {
        return format!("event.{label}");
    }
    label
        .to_lowercase()
        .replace(" /api/", ".")
        .replace('/', ".")
        .replace(['{', '}'], "")
}

fn with(base: &Value, extra: Value) -> Value {
    let mut out = base.clone();
    if let (Some(out), Value::Object(extra)) = (out.as_object_mut(), extra) {
        out.extend(extra);
    }
    out
}

fn id_of(value: &Value) -> i64 {
    must_some(value["id"].as_i64(), "id")
}

async fn run_scenario() -> Contract {
    // 2020-02-15 in UTC+7, and an expected delivery long after every received date.
    const DONE_AT: i64 = 1_581_700_000_000;
    const DELIVERY_AT: i64 = 1_796_167_800;
    const MISSING_ID: i64 = 999_999;

    let h = TestHarness::new(0);
    let office = build_router(h.state.clone(), NetworkZone::OfficeLan, None);
    let mut thumbs_state = h.state.clone();
    thumbs_state.thumbs = ThumbnailService::from_optional(
        Some(h.tmp_dir.join("absent.sock")),
        Some(h.tmp_dir.join("thumbs")),
        0,
    );
    let with_thumbs = build_router(thumbs_state, NetworkZone::OfficeLan, None);
    let workshop = h.router.clone();
    let dropzone = h.dropzone_dir.clone();
    let write = |path: PathBuf| must(std::fs::write(path, b"fixture"), "write fixture");
    must(
        std::fs::create_dir_all(h.sanxuat_dir.join("Khach")),
        "mkdir",
    );
    write(h.sanxuat_dir.join("Khach/full.tif"));
    write(h.sanxuat_dir.join("Khach/min.tif"));
    for name in [
        "full.tif",
        "bare.tif",
        "spare.tif",
        "v2.tif",
        "v3.tif",
        "v4.tif",
        "batch0.tif",
        "batch1.tif",
    ] {
        write(dropzone.join(name));
    }
    let mut c = Contract {
        dep: h.deployment_id.to_string(),
        routes: parse_routes(ROUTES_SRC),
        shapes: BTreeMap::new(),
        h,
    };

    // System, before and after a manifest and a first NAS probe exist.
    let nobody = Actor {
        router: workshop.clone(),
        token: String::new(),
    };
    c.call(&nobody, "GET", "/api/health", Value::Null).await;
    c.fail(&nobody, "GET", "/api/version", Value::Null).await;
    c.fail(&nobody, "GET", "/api/auth/me", Value::Null).await;
    let boss = c.login(&office, "boss").await;
    let coord = c.login(&office, "coord1").await;
    let printer = c.login(&workshop, "in01").await;
    c.call(&boss, "GET", "/api/auth/me", Value::Null).await;
    c.call(&boss, "GET", "/api/admin/diagnostics", Value::Null)
        .await;
    let manifest = json!({
        "latest_version": "1.0.0", "min_supported_version": "1.0.0", "filename": "PrintWork.zip",
        "sha256": "b".repeat(64), "signature": "SIG==", "release_notes": "Notes"
    });
    must(
        std::fs::write(
            c.h.updates_dir.join("release-manifest.json"),
            manifest.to_string(),
        ),
        "write manifest",
    );
    c.probe().await;
    c.call(&boss, "GET", "/api/health", Value::Null).await;
    c.call(&nobody, "GET", "/api/version", Value::Null).await;
    let boss_thumbs = Actor {
        router: with_thumbs,
        token: boss.token.clone(),
    };
    c.call(&boss_thumbs, "GET", "/api/admin/diagnostics", Value::Null)
        .await;

    // Streams stay open for the whole scenario and end with the final revoke-all.
    let mut streams = Vec::new();
    for who in [&boss, &coord, &printer] {
        let request = must(
            Request::get("/api/events")
                .header("X-PrintWork-Client-Version", "1.0.0")
                .header("X-PrintWork-Device-Id", "PC-TEST-01")
                .header(header::AUTHORIZATION, format!("Bearer {}", who.token))
                .body(Body::empty()),
            "events request",
        );
        let response = must(who.router.clone().oneshot(request).await, "events");
        assert_eq!(response.status(), StatusCode::OK);
        streams.push(response.into_body());
    }

    // Catalogs and settings.
    let mut ids = Vec::new();
    for (kind, name) in [
        ("printers", "P1"),
        ("printers", "P2"),
        ("materials", "M1"),
        ("post-processes", "PP1"),
    ] {
        let uri = format!("/api/catalogs/{kind}");
        let body = json!({ "code": name, "name": name, "max_width_mm": 3200 });
        ids.push(id_of(&c.call(&boss, "POST", &uri, body).await));
        let body =
            json!({ "code": format!("{name}X"), "name": format!("{name}X"), "max_width_mm": 3200 });
        let spare = c.call(&coord, "POST", &uri, body).await;
        let item = format!("{uri}/{}", id_of(&spare));
        let body = json!({ "name": format!("{name}Y"), "expected_token": spare["read_token"] });
        let spare = c.call(&coord, "PATCH", &item, body).await;
        let token = must_some(spare["read_token"].as_str(), "read_token");
        let query = format!("{item}?expected_token={token}&expected_action=hard_deleted");
        c.call(&coord, "DELETE", &query, Value::Null).await;
        c.call(&coord, "GET", &uri, Value::Null).await;
    }
    let [p1, p2, material, post_process] = ids[..] else {
        panic!("four catalog items");
    };
    for id in [p1, p2] {
        let uri = format!("/api/catalogs/printers/{id}/materials");
        let current = c.call(&boss, "GET", &uri, Value::Null).await;
        let body = json!({ "material_ids": [material], "expected_token": current["read_token"] });
        c.call(&boss, "PUT", &uri, body).await;
        c.call(&boss, "GET", &uri, Value::Null).await;
    }
    let settings = c
        .call(&boss, "GET", "/api/admin/settings", Value::Null)
        .await;
    c.call(&boss, "PUT", "/api/admin/settings", settings).await;
    let body = json!({ "file_retention_days": 30 });
    c.call(&boss, "PUT", "/api/admin/settings", body).await;
    c.call(&boss, "GET", "/api/admin/settings", Value::Null)
        .await;

    // Export templates: every answer has one with a scope and one without.
    let templates = "/api/export-templates";
    c.call(&boss, "GET", templates, Value::Null).await;
    let mut spare = String::new();
    for scope in [json!("open"), Value::Null, Value::Null] {
        let body = json!({
            "name": "Contract", "screen": "orders", "filter": "", "scope": scope,
            "sort": [{ "key": "due", "dir": "asc" }], "columns": ["code"]
        });
        spare = format!("{templates}/{}", uuid::Uuid::new_v4());
        c.call(&boss, "PUT", &spare, body).await;
    }
    c.call(&boss, "GET", templates, Value::Null).await;
    c.call(&boss, "DELETE", &spare, Value::Null).await;

    // Drafts: `full` fills every input, `min` only what publishing needs, `bare` nothing.
    let min = json!({
        "customer_name": "Khach", "performer_username": "in01", "received_date": "2020-01-01",
        "printer_id": p1, "material_id": material, "width_mm": 1000, "height_mm": 1000, "quantity": 2
    });
    let full = with(
        &min,
        json!({
            "performer_display_name": "In 01", "expected_delivery_at": DELIVERY_AT, "dim_unit": "cm",
            "area_unit": "m2", "notes": "Ghi chu", "post_process_ids": [post_process]
        }),
    );
    let reason = json!({ "reason_code": "custom", "reason_text": "Contract" });
    let body = json!({ "rel_paths": ["full.tif", "bare.tif", "absent.tif"] });
    c.call(&boss, "POST", "/api/dropzone/files", body).await;
    let body = json!({ "dropzone_rel_paths": ["full.tif"], "common": full });
    let drafts = c.call(&boss, "POST", "/api/orders/batch-draft", body).await;
    let full_dropzone = id_of(&drafts["items"][0]["order"]);
    let body = json!({ "dropzone_rel_paths": ["bare.tif"] });
    let drafts = c
        .call(&coord, "POST", "/api/orders/batch-draft", body)
        .await;
    let bare_dropzone = id_of(&drafts["items"][0]["order"]);
    // A staged file that vanished from disk has no thumb_key.
    must(
        std::fs::remove_file(dropzone.join("bare.tif")),
        "drop source file",
    );
    let body = json!({ "rel_paths": ["full.tif", "spare.tif"] });
    c.call(&boss, "POST", "/api/dropzone/files", body.clone())
        .await;
    c.call(&boss, "GET", "/api/dropzone/files", Value::Null)
        .await;
    c.call(&boss, "POST", "/api/dropzone/files/remove", body)
        .await;

    let body = with(&full, json!({ "file_rel_path": "Khach/full.tif" }));
    let full_manual = id_of(&c.call(&boss, "POST", "/api/orders", body).await["order"]);
    let body = with(&min, json!({ "file_rel_path": "Khach/min.tif" }));
    let min_manual = id_of(&c.call(&coord, "POST", "/api/orders", body).await["order"]);
    let bare = id_of(&c.call(&coord, "POST", "/api/orders", json!({})).await["order"]);
    for (who, id) in [(&boss, full_manual), (&coord, bare)] {
        let uri = format!("/api/orders/{id}/duplicate");
        let copy = c.call(who, "POST", &uri, Value::Null).await;
        let (id, rev) = (id_of(&copy["order"]), &copy["order"]["revision"]);
        let uri = format!("/api/orders/{id}?expected_revision={rev}");
        c.call(who, "DELETE", &uri, Value::Null).await;
    }
    for id in [bare, bare_dropzone] {
        c.call(&coord, "GET", &format!("/api/orders/{id}"), Value::Null)
            .await;
    }
    c.call(&boss, "GET", "/api/orders", Value::Null).await;
    for (who, id) in [(&coord, bare), (&boss, full_dropzone)] {
        let body = with(
            &reason,
            json!({ "expected_revision": 1, "received_date": "2020-01-02" }),
        );
        c.call(who, "PATCH", &format!("/api/orders/{id}"), body)
            .await;
    }

    let source = c.h.sanxuat_dir.join("Khach/min.tif");
    // Whole life of a dropzone order and a manual order; round 2 starts from a reopened order.
    for (who, id, mut rev) in [
        (&boss, full_dropzone, json!(2)),
        (&coord, min_manual, json!(1)),
    ] {
        let order = format!("/api/orders/{id}");
        let steps = [
            ("publish", json!({})),
            ("ack", json!({})),
            ("", json!({ "customer_name": "Khach 0" })),
            ("", json!({ "performer_username": "in02" })),
            ("", json!({ "performer_username": "in01" })),
            ("seen", json!({})),
            ("", json!({ "customer_name": "Khach 1" })),
            ("change-printer", json!({ "printer_id": p2 })),
            ("seen", json!({})),
            ("complete", json!({})),
            ("done-at", json!({ "done_at": DONE_AT })),
            ("reopen", json!({})),
            ("seen", json!({})),
            ("", json!({ "customer_name": "Khach 2" })),
            ("change-printer", json!({ "printer_id": p1 })),
            ("seen", json!({})),
            ("complete", json!({})),
            ("done-at", json!({ "done_at": DONE_AT })),
        ];
        let mut reopened = false;
        for (action, extra) in steps {
            if action == "ack" {
                // Read before any milestone; one bad item shows the fields only a rejection has.
                let stats = "/api/order-statistics?from=2020-01-01&through=2020-12-31";
                for uri in ["/api/orders", order.as_str(), stats] {
                    c.call(who, "GET", uri, Value::Null).await;
                }
                c.call(&printer, "GET", "/api/orders", Value::Null).await;
                let detail = c.call(&printer, "GET", &order, Value::Null).await;
                let mine = &detail["my_delivery"];
                let lost = with(
                    &ack_item(id, mine, "seen"),
                    json!({ "delivery_id": "lost" }),
                );
                let items = [
                    ack_item(id, mine, "received"),
                    ack_item(id, mine, "seen"),
                    lost,
                ];
                let body = json!({ "items": items });
                c.call(&printer, "POST", "/api/deliveries/ack", body).await;
                continue;
            }
            if action == "seen" {
                for version in [0, 1] {
                    let body = json!({ "expected_file_version": version });
                    c.call(&printer, "POST", &format!("{order}/seen"), body)
                        .await;
                }
                continue;
            }
            let method = if matches!(action, "" | "done-at") {
                "PATCH"
            } else {
                "POST"
            };
            let uri = if action.is_empty() {
                order.clone()
            } else {
                format!("{order}/{action}")
            };
            let mut body = with(
                &extra,
                json!({ "expected_revision": rev, "reason_text": "Contract" }),
            );
            if action != "done-at" {
                body = with(&body, reason.clone());
            }
            // The second round of the manual order runs without its source file, where the server allows it.
            if id == min_manual && reopened {
                if action == "change-printer" {
                    write(source.clone());
                } else if source.exists() {
                    must(std::fs::remove_file(&source), "drop source file");
                }
            }
            // The printer completes once too: only the workshop gets `my_delivery`.
            let who = if action == "complete" && id == min_manual && reopened {
                &printer
            } else {
                who
            };
            reopened |= action == "reopen";
            rev = c.call(who, method, &uri, body).await["order"]["revision"].clone();
            if action == "publish" {
                c.probe().await;
            }
        }
        c.call(who, "GET", &order, Value::Null).await;
        write(source.clone());
        c.call(&printer, "GET", &order, Value::Null).await;
    }

    // Lists and reports while both orders are done.
    for who in [&boss, &coord] {
        for query in ["", "&limit=1"] {
            let uri = format!("/api/order-statistics?from=2020-01-01&through=2020-12-31{query}");
            c.call(who, "GET", &uri, Value::Null).await;
        }
        c.call(
            who,
            "POST",
            "/api/reports/monthly/2020-02/finalize",
            Value::Null,
        )
        .await;
        c.call(
            who,
            "GET",
            "/api/reports/monthly?year_month=2020-02",
            Value::Null,
        )
        .await;
    }
    // A version that had changes before schema 10 started counting has no `changed_orders`.
    c.sql("UPDATE monthly_reports SET has_post_finalize_changes = 1, changes_tracked = 0 WHERE revision_no = 1");
    let uri = "/api/reports/monthly?year_month=2020-02";
    c.call(&boss, "GET", uri, Value::Null).await;
    let latest = must(c.h.db.latest_order_event_id(), "latest event");
    let alerts =
        format!("/api/orders?limit=1&alert_after_event_id=0&alert_through_event_id={latest}");
    for who in [&boss, &coord, &printer] {
        c.call(who, "GET", "/api/orders", Value::Null).await;
        c.call(who, "GET", &alerts, Value::Null).await;
    }

    // Reopen, a rejected offline completion, two file replacements, cancel, soft delete.
    for (who, id) in [(&boss, full_dropzone), (&coord, min_manual)] {
        let order = format!("/api/orders/{id}");
        let current = c.call(who, "GET", &order, Value::Null).await;
        let body = with(
            &reason,
            json!({ "expected_revision": current["order"]["revision"] }),
        );
        if id == min_manual {
            must(std::fs::remove_file(&source), "drop source file");
        }
        let mut last = c.call(who, "POST", &format!("{order}/reopen"), body).await;
        write(source.clone());
        let mut version = 1;
        if id == full_dropzone {
            let body = json!({
                "expected_revision": 1, "expected_file_version": 9,
                "client_op_id": uuid::Uuid::new_v4().to_string(), "client_completed_at_ms": DONE_AT
            });
            c.fail(&printer, "POST", &format!("{order}/complete"), body)
                .await;
            for (who, file) in [(&boss, "v2.tif"), (&coord, "v3.tif")] {
                let body = with(
                    &reason,
                    json!({ "expected_revision": last["order"]["revision"], "dropzone_rel_path": file }),
                );
                last = c
                    .call(who, "POST", &format!("{order}/replace-file"), body)
                    .await;
                if version == 1 {
                    // The recycler took the first version: later answers still list it.
                    let old = last["file_versions"].as_array().into_iter().flatten();
                    let old = old
                        .filter(|file| file["version_no"] == 1)
                        .find_map(|file| file["file_rel_path"].as_str());
                    let old = c.h.sanxuat_dir.join(must_some(old, "first version"));
                    must(std::fs::remove_file(old), "drop first version");
                }
                version += 1;
            }
            let body = with(
                &reason,
                json!({ "expected_revision": last["order"]["revision"], "printer_id": p2 }),
            );
            last = c
                .call(who, "POST", &format!("{order}/change-printer"), body)
                .await;
            let current =
                c.h.sanxuat_dir
                    .join(must_some(last["order"]["file_rel_path"].as_str(), "file"));
            must(std::fs::remove_file(current), "drop current file");
        }
        let body = json!({ "expected_file_version": version });
        c.call(&printer, "POST", &format!("{order}/seen"), body)
            .await;
        for action in ["cancel", "soft-delete"] {
            let body = with(
                &reason,
                json!({ "expected_revision": last["order"]["revision"] }),
            );
            let reply = c
                .call(who, "POST", &format!("{order}/{action}"), body)
                .await;
            if !reply.is_null() {
                last = reply;
            }
        }
    }
    let body = with(&reason, json!({ "expected_revision": 1 }));
    c.call(
        &coord,
        "POST",
        &format!("/api/orders/{bare_dropzone}/cancel"),
        body,
    )
    .await;

    // An order with only the required fields that nobody opened and the workshop NAS was not probed for.
    // Completed by the office, by the printer, and for a printer signed in nowhere, so without a delivery.
    for (performer, completes) in [("in01", &boss), ("in01", &printer), ("in02", &boss)] {
        let body = with(
            &min,
            json!({ "file_rel_path": "Khach/min.tif", "performer_username": performer }),
        );
        let unseen = c.call(&boss, "POST", "/api/orders", body).await;
        let order = format!("/api/orders/{}", id_of(&unseen["order"]));
        let mut rev = unseen["order"]["revision"].clone();
        for (method, action, extra) in [
            ("POST", "/publish", json!({})),
            ("POST", "/complete", json!({})),
            (
                "PATCH",
                "/done-at",
                json!({ "done_at": DONE_AT, "reason_code": null }),
            ),
            ("POST", "/reopen", json!({})),
            (
                "POST",
                "/replace-file",
                json!({ "dropzone_rel_path": "v4.tif" }),
            ),
            ("PATCH", "", json!({ "received_date": "2020-01-03" })),
            ("POST", "/cancel", json!({})),
        ] {
            let mut body = with(&with(&reason, json!({ "expected_revision": rev })), extra);
            if let Some(body) = body.as_object_mut() {
                body.retain(|_, value| !value.is_null());
            }
            let who = if action == "/complete" {
                completes
            } else {
                &boss
            };
            let reply = c.call(who, method, &format!("{order}{action}"), body).await;
            rev = reply["order"]["revision"].clone();
        }
    }

    // Each batch call has one success, one stale draft and one missing order.
    for (who, file) in [(&boss, "batch0.tif"), (&coord, "batch1.tif")] {
        let body = json!({ "dropzone_rel_paths": [file], "common": min });
        let draft = &c.call(who, "POST", "/api/orders/batch-draft", body).await["items"][0];
        let (id, mut rev) = (id_of(&draft["order"]), draft["order"]["revision"].clone());
        let mut copy = (0, Value::Null);
        for action in [
            "publish",
            "complete",
            "reopen",
            "change-printer",
            "patch-fields",
            "duplicate",
            "delete-drafts",
            "cancel",
            "soft-delete",
        ] {
            let target = if action == "delete-drafts" {
                copy.clone()
            } else {
                (id, rev.clone())
            };
            let items: Vec<Value> = [target, (bare, json!(999)), (MISSING_ID, json!(1))]
                .into_iter()
                .map(|(id, rev)| {
                    let item =
                        json!({ "id": id, "expected_revision": rev, "expected_file_version": 1 });
                    if file == "batch0.tif" || action == "duplicate" {
                        let op = uuid::Uuid::new_v4().to_string();
                        with(&item, json!({ "client_op_id": op }))
                    } else {
                        item
                    }
                })
                .collect();
            let printer_id = if action == "change-printer" {
                json!(p2)
            } else {
                Value::Null
            };
            let body = with(
                &reason,
                json!({
                    "items": items, "printer_id": printer_id, "notes": "Batch",
                    "batch_op_id": uuid::Uuid::new_v4().to_string()
                }),
            );
            let reply = c
                .call(who, "POST", &format!("/api/orders/batch/{action}"), body)
                .await;
            let done = &reply["succeeded"][0];
            match action {
                "duplicate" => copy = (id_of(done), done["revision"].clone()),
                "delete-drafts" => {}
                _ => rev = done["revision"].clone(),
            }
        }
    }
    // Only sent when one batch publish outlasts its 90 s window, so serialize the type directly.
    let timed_out = BatchOrderResponse {
        succeeded: Vec::new(),
        failed: Vec::new(),
        unprocessed_ids: Some(vec![1]),
    };
    let timed_out = must(serde_json::to_value(timed_out), "batch response");
    c.record("endpoint", "POST /api/orders/batch/publish", &timed_out);

    // Role mapping, then sessions; revoke-all closes the event streams.
    let uri = "/api/admin/role-mapping";
    let mapping = c.call(&boss, "GET", uri, Value::Null).await;
    let mut entries = mapping["entries"].clone();
    entries[0]["display_name_snapshot"] = json!("Quan ly");
    let body = json!({ "schema_version": 1, "expected_revision": mapping["revision"], "entries": entries });
    c.call(&boss, "PUT", uri, body).await;
    c.call(&boss, "GET", uri, Value::Null).await;

    let gone = c.login(&workshop, "in02").await;
    c.call(&gone, "POST", "/api/auth/logout", Value::Null).await;
    // Sessions from before migration 0005 have no zones.
    c.sql("UPDATE sessions SET created_network_zone = NULL, last_network_zone = NULL WHERE username = 'in02'");
    for username in ["in02", "coord2"] {
        c.login(&workshop, username).await;
    }
    let sessions = c
        .call(&boss, "GET", "/api/admin/sessions", Value::Null)
        .await;
    let active = |username: &str| {
        let items = must_some(sessions["items"].as_array(), "sessions");
        let mut items = items.iter();
        id_of(must_some(
            items.find(|s| s["username"] == username && s["revoked_at"].is_null()),
            username,
        ))
    };
    let uri = format!("/api/admin/sessions/{}/revoke", active("in02"));
    c.call(&boss, "POST", &uri, Value::Null).await;
    let body = json!({ "session_ids": [active("coord2"), MISSING_ID] });
    c.call(&boss, "POST", "/api/admin/sessions/batch-revoke", body)
        .await;
    c.call(&boss, "POST", "/api/admin/sessions/revoke-all", Value::Null)
        .await;

    for stream in streams {
        let frames = tokio::time::timeout(std::time::Duration::from_secs(10), stream.collect());
        let frames = must(
            must(frames.await, "event stream did not end"),
            "event frames",
        );
        for line in String::from_utf8_lossy(&frames.to_bytes()).lines() {
            if let Some(data) = line.strip_prefix("data: ") {
                let event: Value = must(serde_json::from_str(data), "event JSON");
                let name = must_some(event["type"].as_str(), "event type").to_string();
                c.record("event", &name, &event);
            }
        }
    }
    c
}

/// Compares rendered contract files with the ones in `dir`, as (breaks released clients, text).
fn compare(dir: &std::path::Path, rendered: &BTreeMap<String, String>) -> Vec<(bool, String)> {
    let mut committed = BTreeMap::new();
    for entry in std::fs::read_dir(dir).into_iter().flatten() {
        let entry = must(entry, "contract entry");
        let name = entry.file_name().to_string_lossy().into_owned();
        if name != "version.json" {
            committed.insert(
                name,
                must(std::fs::read_to_string(entry.path()), "contract file"),
            );
        }
    }
    let mut changes = Vec::new();
    for name in committed
        .keys()
        .filter(|name| !rendered.contains_key(*name))
    {
        changes.push((
            true,
            format!("{name}: no endpoint or event matches this file"),
        ));
    }
    for (name, new) in rendered {
        let Some(old) = committed.get(name) else {
            changes.push((false, format!("{name}: contract file missing")));
            continue;
        };
        if old == new {
            continue;
        }
        let parse = |text: &str| -> Value { must(serde_json::from_str(text), name) };
        let mut lines = Vec::new();
        diff(
            &parse(old)["response"],
            &parse(new)["response"],
            "",
            &mut lines,
        );
        if lines.is_empty() {
            lines.push((false, "same shape, different text".to_string()));
        }
        changes.extend(
            lines
                .into_iter()
                .map(|(b, line)| (b, format!("{name} {line}"))),
        );
    }
    changes
}

/// Checks `rendered` against `dir`, or rewrites `dir` when `update` is set.
fn check_or_update(
    dir: &std::path::Path,
    rendered: &BTreeMap<String, String>,
    major: u64,
    update: bool,
) -> Result<(), String> {
    let version_path = dir.join("version.json");
    let recorded: Option<Value> = std::fs::read_to_string(&version_path)
        .ok()
        .map(|text| must(serde_json::from_str(&text), "version.json"));
    let recorded = recorded.and_then(|v| v["major"].as_u64());
    let mut changes = compare(dir, rendered);
    if update {
        // Without a recorded major there is no raise to rely on, so breaking changes stay refused.
        if recorded.is_some_and(|recorded| major > recorded) {
            changes.clear();
        }
        changes.retain(|(breaking, _)| *breaking);
    } else if recorded != Some(major) {
        // Left behind, the old major would let the next breaking change through.
        changes.push((false, format!("version.json: `major` is not {major}")));
    }
    if !changes.is_empty() {
        let lines: Vec<String> = changes
            .iter()
            .map(|(breaking, line)| {
                format!("- {line}{}", if *breaking { " [BREAKING]" } else { "" })
            })
            .collect();
        return Err(format!(
            "contracts/api differs from the server:\n{}\n{HOW_TO_FIX}",
            lines.join("\n")
        ));
    }
    if update {
        must(std::fs::create_dir_all(dir), "mkdir contracts");
        for entry in must(std::fs::read_dir(dir), "contracts") {
            let entry = must(entry, "contract entry");
            if !rendered.contains_key(&*entry.file_name().to_string_lossy()) {
                must(std::fs::remove_file(entry.path()), "remove stale contract");
            }
        }
        for (name, text) in rendered {
            must(std::fs::write(dir.join(name), text), name);
        }
        must(
            std::fs::write(version_path, render(&json!({ "major": major }))),
            "version.json",
        );
    }
    Ok(())
}

fn render(value: &Value) -> String {
    must(serde_json::to_string_pretty(value), "render") + "\n"
}

#[tokio::test]
async fn api_contract_matches_committed_files() {
    let contract = run_scenario().await;
    let problems = contract.coverage_problems();
    assert!(
        problems.is_empty(),
        "contract scenario:\n- {}",
        problems.join("\n- ")
    );

    let rendered = contract
        .shapes
        .iter()
        .map(|((kind, label), shape)| {
            let doc = json!({ *kind: label, "response": shape });
            (format!("{}.json", file_stem(kind, label)), render(&doc))
        })
        .collect();
    let root = std::path::Path::new(REPO_ROOT);
    let version = must(std::fs::read_to_string(root.join("VERSION")), "VERSION");
    let major = must(
        version.split('.').next().unwrap_or_default().parse(),
        "MAJOR",
    );
    // Against main (verify.ps1), as an update of a throwaway copy: only a breaking change without a new major is refused.
    if let Ok(base) = std::env::var("API_CONTRACT_BASE") {
        let result = check_or_update(std::path::Path::new(&base), &rendered, major, true);
        must(result, "compared with main");
    }
    let update = std::env::var_os("CI").is_none()
        && std::env::var("UPDATE_API_CONTRACT").is_ok_and(|v| v == "1");
    if let Err(report) = check_or_update(&root.join("contracts/api"), &rendered, major, update) {
        panic!("{report}");
    }
}

#[test]
fn shapes_merge_optional_nullable_and_array_items() {
    let seen = json!([
        { "id": 1, "note": null, "tags": [] },
        { "id": 2, "note": "x", "tags": [{ "a": 1.5 }], "zone": null }
    ]);
    assert_eq!(
        shape_of(&seen, ""),
        json!([{ "id": "integer", "note|null": "string", "tags": [{ "a": "number" }], "zone?|null": "null" }])
    );
    let (mut filled, mut empty) = (BTreeSet::new(), BTreeSet::new());
    sort_names(&shape_of(&seen, ""), "", &mut filled, &mut empty);
    assert_eq!(empty.into_iter().collect::<Vec<_>>(), ["zone"]);
    assert_eq!(
        filled.into_iter().collect::<Vec<_>>(),
        ["", "a", "id", "note", "tags"]
    );
}

#[test]
fn diff_flags_only_changes_that_break_released_clients() {
    let base = json!({ "a": "string", "b?|null": "integer", "c|null": "null" });
    for (new, expected) in [
        (
            json!({ "a": "string", "b?|null": "integer", "c|null": "null" }),
            None,
        ),
        (
            json!({ "a": "string", "b": "integer", "c|null": ["string"], "d": "string" }),
            Some(false),
        ),
        (
            json!({ "b?|null": "integer", "c|null": "null" }),
            Some(true),
        ),
        (
            json!({ "a": "integer", "b?|null": "integer", "c|null": "null" }),
            Some(true),
        ),
        (
            json!({ "a?": "string", "b?|null": "integer", "c|null": "null" }),
            Some(true),
        ),
        (
            json!({ "a|null": "string", "b?|null": "integer", "c|null": "null" }),
            Some(true),
        ),
    ] {
        let mut changes = Vec::new();
        diff(&base, &new, "", &mut changes);
        let worst = changes.iter().map(|(breaking, _)| *breaking).max();
        assert_eq!(worst, expected, "{new}: {changes:?}");
    }
}

#[test]
fn update_refuses_breaking_changes_until_major_is_raised() {
    let dir = must(tempfile::tempdir(), "tempdir");
    let file = |shape: Value| {
        let doc = json!({ "endpoint": "GET /api/x", "response": shape });
        BTreeMap::from([("get.x.json".to_string(), render(&doc))])
    };
    let (old, wider, narrower) = (
        file(json!({ "a": "string" })),
        file(json!({ "a": "string", "b": "string" })),
        file(json!({ "b": "string" })),
    );
    assert!(check_or_update(dir.path(), &old, 0, false).is_err());
    assert!(check_or_update(dir.path(), &old, 0, true).is_ok());
    assert!(check_or_update(dir.path(), &wider, 0, false).is_err());
    assert!(check_or_update(dir.path(), &wider, 0, true).is_ok());
    assert!(check_or_update(dir.path(), &narrower, 0, true).is_err());
    assert!(check_or_update(dir.path(), &wider, 0, false).is_ok());
    assert!(check_or_update(dir.path(), &BTreeMap::new(), 0, true).is_err());
    assert!(check_or_update(dir.path(), &wider, 1, false).is_err());
    assert!(check_or_update(dir.path(), &narrower, 1, true).is_ok());
    assert!(check_or_update(dir.path(), &narrower, 1, false).is_ok());
    assert!(check_or_update(dir.path(), &old, 1, true).is_err());
}
