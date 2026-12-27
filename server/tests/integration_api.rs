//! End-to-end API integration tests and server-side ASCII contract checks.

use std::collections::{HashMap, HashSet};
use std::future::Future;
use std::io::Read;
use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::path::PathBuf;
use std::pin::Pin;
use std::sync::{Arc, Mutex};

use axum::Router;
use axum::body::Body;
use axum::extract::ConnectInfo;
use axum::http::{Request, StatusCode, header};
use http_body_util::BodyExt;
use serde_json::{Value, json};
use tempfile::TempDir;
use tower::ServiceExt;

use printwork_server::auth::{AdAuthenticator, AdUser, LoginRateLimiter};
use printwork_server::db::{
    Db, RoleMappingChangePhase, RoleMappingRecoveryOutcome, recover_role_mapping_change,
};
use printwork_server::domain::{
    ActorScope, NasState, NetworkZone, RoleCode, now_ms, vn_date_from_ms, vn_year_month_from_ms,
};
use printwork_server::error::ErrorCode;
use printwork_server::events::{AlertKind, EventHub, ServerEventType, should_deliver};
use printwork_server::files::{
    FileService, LocalTestFileBackend, run_old_version_recycle_pass, run_pending_dropzone_cleanup,
    run_pending_recycle_pass, run_retention_recycle_pass,
};
use printwork_server::nas_probe::{NasProbeState, ProbeDirFuture, WorkshopProbeClient};
use printwork_server::role_mapping::test_hooks::{FaultyRoleMappingFs, FsOp, HookPoint, TestHooks};
use printwork_server::role_mapping::{
    RoleMapping, RoleMappingFs, RoleMappingStore, SharedRoleMappingStore, Sid, StdRoleMappingFs,
};
use printwork_server::routes::{AppState, build_router};

mod api_contract;
mod export_closed_month;
mod export_templates;
mod monthly_closing;
mod order_text_limits;
mod printer_material;
mod selective_revoke;

fn must<T, E: std::fmt::Display>(res: Result<T, E>, ctx: &str) -> T {
    match res {
        Ok(v) => v,
        Err(e) => panic!("{ctx}: {e}"),
    }
}

fn must_some<T>(opt: Option<T>, ctx: &str) -> T {
    match opt {
        Some(v) => v,
        None => panic!("missing expected value: {ctx}"),
    }
}

/// A fresh WebSocket handshake key, so no fixed sample value needs a secret-scanner exemption.
fn websocket_key() -> String {
    let mut nonce = [0; 16];
    must(getrandom::fill(&mut nonce), "generate websocket nonce");
    base64::Engine::encode(&base64::engine::general_purpose::STANDARD, nonce)
}

const SID_MANAGER_GROUP: &str = "S-1-5-21-1-2-3-1105";
const SID_COORDINATOR_GROUP: &str = "S-1-5-21-1-2-3-1106";
const SID_OPERATOR_GROUP: &str = "S-1-5-21-1-2-3-1107";

fn role_group_sid(role: RoleCode) -> &'static str {
    match role {
        RoleCode::Manager => SID_MANAGER_GROUP,
        RoleCode::Coordinator => SID_COORDINATOR_GROUP,
        RoleCode::Operator => SID_OPERATOR_GROUP,
    }
}

fn user_sid(username: &str) -> String {
    let n: u32 = username.bytes().map(u32::from).sum();
    format!("S-1-5-21-1-2-3-{}", 3000 + n)
}

fn mapping_json_from_pairs(pairs: &[(&str, &str, &str)]) -> String {
    let entries: Vec<String> = pairs
        .iter()
        .map(|(sid, kind, role)| {
            format!("{{\"sid\":\"{sid}\",\"kind\":\"{kind}\",\"role\":\"{role}\"}}")
        })
        .collect();
    let json = format!(
        "{{\"schema_version\":1,\"entries\":[{}]}}",
        entries.join(",")
    );
    let mapping = must(RoleMapping::from_json_str(&json), "role mapping json");
    must(mapping.to_pretty_json(), "pretty role mapping json")
}

fn mapping_from_pairs(pairs: &[(&str, &str, &str)]) -> SharedRoleMappingStore {
    let pretty = mapping_json_from_pairs(pairs);
    let store = must(
        RoleMappingStore::from_bytes(pretty.as_bytes()),
        "role mapping bytes",
    );
    SharedRoleMappingStore::new(store)
}

fn standard_role_mapping_pairs() -> &'static [(&'static str, &'static str, &'static str)] {
    &[
        (SID_MANAGER_GROUP, "group", "manager"),
        (SID_COORDINATOR_GROUP, "group", "coordinator"),
        (SID_OPERATOR_GROUP, "group", "operator"),
    ]
}

fn standard_role_mapping() -> SharedRoleMappingStore {
    mapping_from_pairs(standard_role_mapping_pairs())
}

struct MockAdAuth {
    users: HashMap<String, (String, String, RoleCode)>,
    /// Replaces the default SIDs (own SID plus the role group) for a username.
    sid_overrides: HashMap<String, Vec<String>>,
}

impl MockAdAuth {
    fn with_sids(mut self, username: &str, sids: &[&str]) -> Self {
        self.sid_overrides.insert(
            username.to_string(),
            sids.iter().map(|s| s.to_string()).collect(),
        );
        self
    }

    fn default_users() -> Self {
        Self {
            sid_overrides: HashMap::new(),
            users: HashMap::from([
                (
                    "boss".to_string(),
                    (
                        "secret".to_string(),
                        "Boss Manager".to_string(),
                        RoleCode::Manager,
                    ),
                ),
                (
                    "coord1".to_string(),
                    (
                        "secret".to_string(),
                        "Coord One".to_string(),
                        RoleCode::Coordinator,
                    ),
                ),
                (
                    "coord2".to_string(),
                    (
                        "secret".to_string(),
                        "Coord Two".to_string(),
                        RoleCode::Coordinator,
                    ),
                ),
                (
                    "in01".to_string(),
                    (
                        "secret".to_string(),
                        "In 01".to_string(),
                        RoleCode::Operator,
                    ),
                ),
                (
                    "in02".to_string(),
                    (
                        "secret".to_string(),
                        "In 02".to_string(),
                        RoleCode::Operator,
                    ),
                ),
            ]),
        }
    }
}

impl AdAuthenticator for MockAdAuth {
    fn authenticate<'a>(
        &'a self,
        username: &'a str,
        password: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<AdUser, printwork_server::error::AppError>> + Send + 'a>>
    {
        let u = username.to_string();
        let p = password.to_string();
        Box::pin(async move {
            let Some((expected_pw, display_name, role)) = self.users.get(&u) else {
                return Err(printwork_server::error::AppError::new(
                    ErrorCode::AdInvalidCredentials,
                    "unknown user",
                ));
            };
            if expected_pw != &p {
                return Err(printwork_server::error::AppError::new(
                    ErrorCode::AdInvalidCredentials,
                    "wrong password",
                ));
            }
            let sid_texts = self
                .sid_overrides
                .get(&u)
                .cloned()
                .unwrap_or_else(|| vec![user_sid(&u), role_group_sid(*role).to_string()]);
            let sids = sid_texts
                .iter()
                .map(|s| must(Sid::parse(s), "mock sid"))
                .collect();
            Ok(AdUser {
                username: u,
                display_name: display_name.clone(),
                sids,
            })
        })
    }
}

struct MockWorkshopProbe {
    dirs: Mutex<HashMap<String, HashSet<String>>>,
    unavailable: Mutex<bool>,
}

impl MockWorkshopProbe {
    fn new() -> Self {
        Self {
            dirs: Mutex::new(HashMap::new()),
            unavailable: Mutex::new(false),
        }
    }

    fn add_file(&self, rel_path: &str) {
        let (dir, name) = rel_path.rsplit_once('/').unwrap_or(("", rel_path));
        if let Ok(mut guard) = self.dirs.lock() {
            guard
                .entry(dir.to_string())
                .or_default()
                .insert(name.to_string());
        }
    }
}

impl WorkshopProbeClient for MockWorkshopProbe {
    fn list_directory<'a>(&'a self, rel_dir: &'a str) -> ProbeDirFuture<'a> {
        let dir = rel_dir.to_string();
        Box::pin(async move {
            let is_down = self.unavailable.lock().map(|g| *g).unwrap_or(false);
            if is_down {
                return Err("tailscale unreachable".to_string());
            }
            let guard = self.dirs.lock().map_err(|_| "lock poisoned".to_string())?;
            Ok(guard.get(&dir).cloned())
        })
    }
}

struct TestHarness {
    dropzone_dir: PathBuf,
    sanxuat_dir: PathBuf,
    updates_dir: PathBuf,
    tmp_dir: PathBuf,
    role_mapping_path: PathBuf,
    db: Db,
    backend: Arc<LocalTestFileBackend>,
    files: Arc<FileService>,
    nas_probe: Arc<NasProbeState>,
    workshop_probe: Arc<MockWorkshopProbe>,
    events: EventHub,
    deployment_id: uuid::Uuid,
    state: AppState,
    router: Router,
    // Last: Windows keeps a folder whose database is still open.
    _root: TempDir,
}

#[tokio::test]
async fn harness_leaves_no_temp_folder() {
    let h = TestHarness::new(0);
    let root = h._root.path().to_path_buf();
    drop(h);
    assert!(!root.exists());
}

struct CallOpts<'a> {
    token: Option<&'a str>,
    client_version: Option<&'a str>,
    device_id: Option<&'a str>,
    peer_ip: Option<&'a str>,
    x_real_ip: Option<&'a str>,
}

#[tokio::test]
async fn listener_zone_applies_role_policy_to_login_rest_and_events() {
    let harness = TestHarness::new(0);
    let operator = harness.login("in01").await;
    for zone in [
        NetworkZone::OfficeLan,
        NetworkZone::WorkshopLan,
        NetworkZone::ExternalInternet,
    ] {
        let router = build_router(harness.state.clone(), zone, None);
        for username in ["boss", "coord1", "in01"] {
            let request = must(
                Request::post("/api/auth/login")
                    .header("X-PrintWork-Client-Version", "1.0.0")
                    .header(header::CONTENT_TYPE, "application/json")
                    .body(Body::from(
                        json!({"username": username, "password": "secret"}).to_string(),
                    )),
                "build login request",
            );
            let response = must(router.clone().oneshot(request).await, "login");
            let allowed = username != "in01" || zone == NetworkZone::WorkshopLan;
            assert_eq!(
                response.status(),
                if allowed {
                    StatusCode::OK
                } else {
                    StatusCode::FORBIDDEN
                }
            );
        }
        for path in ["/api/auth/me", "/api/events"] {
            let request = must(
                Request::get(path)
                    .header("X-PrintWork-Client-Version", "1.0.0")
                    .header("X-PrintWork-Device-Id", "PC-TEST-01")
                    .header(header::AUTHORIZATION, format!("Bearer {operator}"))
                    .body(Body::empty()),
                "build authenticated request",
            );
            let response = must(
                router.clone().oneshot(request).await,
                "authenticated request",
            );
            if zone == NetworkZone::WorkshopLan {
                assert_eq!(response.status(), StatusCode::OK);
            } else {
                assert_eq!(response.status(), StatusCode::FORBIDDEN);
                let body = must(response.into_body().collect().await, "read rejection").to_bytes();
                assert!(String::from_utf8_lossy(&body).contains("network_zone_forbidden"));
            }
        }
    }
    let workshop = build_router(
        harness.state.clone(),
        NetworkZone::WorkshopLan,
        Some(IpAddr::from([100, 111, 97, 82])),
    );
    let mut request = must(Request::get("/api/health").body(Body::empty()), "health");
    request
        .extensions_mut()
        .insert(ConnectInfo(SocketAddr::from(([127, 0, 0, 1], 3000))));
    assert_eq!(
        must(workshop.oneshot(request).await, "health").status(),
        StatusCode::FORBIDDEN
    );
}

#[tokio::test]
async fn wave7a_multi_listener_zone_peer_ws_and_precedence() {
    use tokio::io::{AsyncReadExt, AsyncWriteExt};

    async fn send_http(addr: SocketAddr, raw_req: &str) -> String {
        let mut stream = must(tokio::net::TcpStream::connect(addr).await, "connect tcp");
        must(stream.write_all(raw_req.as_bytes()).await, "write tcp");
        let mut buf = Vec::new();
        must(stream.read_to_end(&mut buf).await, "read tcp");
        String::from_utf8_lossy(&buf).into_owned()
    }

    let harness = TestHarness::new(0);
    let operator = harness.login("in01").await;

    let office_listener = must(
        tokio::net::TcpListener::bind("127.0.0.1:0").await,
        "bind office",
    );
    let workshop_listener = must(
        tokio::net::TcpListener::bind("127.0.0.1:0").await,
        "bind workshop",
    );
    let tunnel_listener = must(
        tokio::net::TcpListener::bind("127.0.0.1:0").await,
        "bind tunnel",
    );

    let office_addr = must(office_listener.local_addr(), "office addr");
    let workshop_addr = must(workshop_listener.local_addr(), "workshop addr");
    let tunnel_addr = must(tunnel_listener.local_addr(), "tunnel addr");

    let office_router = build_router(harness.state.clone(), NetworkZone::OfficeLan, None);
    let workshop_router = build_router(
        harness.state.clone(),
        NetworkZone::WorkshopLan,
        Some(IpAddr::from([127, 0, 0, 1])),
    );
    let tunnel_router = build_router(harness.state.clone(), NetworkZone::ExternalInternet, None);

    let h1 = tokio::spawn(async move {
        let _ = axum::serve(
            office_listener,
            office_router.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .await;
    });
    let h2 = tokio::spawn(async move {
        let _ = axum::serve(
            workshop_listener,
            workshop_router.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .await;
    });
    let h3 = tokio::spawn(async move {
        let _ = axum::serve(
            tunnel_listener,
            tunnel_router.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .await;
    });

    // Spoofed headers cannot turn office/tunnel into workshop_lan.
    for addr in [office_addr, tunnel_addr] {
        let req = format!(
            "GET /api/auth/me HTTP/1.1\r\nHost: 192.168.1.10:8443\r\nX-PrintWork-Client-Version: 1.0.0\r\nX-PrintWork-Device-Id: PC-TEST-01\r\nAuthorization: Bearer {operator}\r\nX-Forwarded-For: 192.168.1.55\r\nCF-Connecting-IP: 192.168.1.55\r\nConnection: close\r\n\r\n"
        );
        let resp = send_http(addr, &req).await;
        assert!(
            resp.starts_with("HTTP/1.1 403"),
            "expected 403, got: {resp}"
        );
        assert!(resp.contains("network_zone_forbidden"));
    }

    // Allowed peer on workshop listener succeeds.
    let ws_ok_req = format!(
        "GET /api/auth/me HTTP/1.1\r\nHost: 127.0.0.1\r\nX-PrintWork-Client-Version: 1.0.0\r\nX-PrintWork-Device-Id: PC-TEST-01\r\nAuthorization: Bearer {operator}\r\nConnection: close\r\n\r\n"
    );
    let ws_ok = send_http(workshop_addr, &ws_ok_req).await;
    assert!(
        ws_ok.starts_with("HTTP/1.1 200"),
        "expected 200, got: {ws_ok}"
    );

    // 426 and 401 take precedence over 403 network_zone_forbidden on office listener.
    let old_ver_req = format!(
        "GET /api/auth/me HTTP/1.1\r\nHost: 127.0.0.1\r\nX-PrintWork-Client-Version: 0.1.0\r\nX-PrintWork-Device-Id: PC-TEST-01\r\nAuthorization: Bearer {operator}\r\nConnection: close\r\n\r\n"
    );
    let old_ver = send_http(office_addr, &old_ver_req).await;
    assert!(
        old_ver.starts_with("HTTP/1.1 426"),
        "expected 426, got: {old_ver}"
    );

    let bad_tok_req = "GET /api/auth/me HTTP/1.1\r\nHost: 127.0.0.1\r\nX-PrintWork-Client-Version: 1.0.0\r\nX-PrintWork-Device-Id: PC-TEST-01\r\nAuthorization: Bearer invalid-token\r\nConnection: close\r\n\r\n";
    let bad_tok = send_http(office_addr, bad_tok_req).await;
    assert!(
        bad_tok.starts_with("HTTP/1.1 401"),
        "expected 401, got: {bad_tok}"
    );

    // WebSocket handshake on /api/events rejects operator on office listener with 403 network_zone_forbidden.
    let ws_router = build_router(harness.state.clone(), NetworkZone::OfficeLan, None);
    let ws_req = must(
        Request::get("/api/events")
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-TEST-01")
            .header(header::AUTHORIZATION, format!("Bearer {operator}"))
            .header(header::CONNECTION, "Upgrade")
            .header(header::UPGRADE, "websocket")
            .header("Sec-WebSocket-Version", "13")
            .header("Sec-WebSocket-Key", websocket_key())
            .body(Body::empty()),
        "ws req",
    );
    let ws_resp = must(ws_router.oneshot(ws_req).await, "ws oneshot");
    assert_eq!(ws_resp.status(), StatusCode::FORBIDDEN);
    let ws_body = must(ws_resp.into_body().collect().await, "ws body").to_bytes();
    assert!(String::from_utf8_lossy(&ws_body).contains("network_zone_forbidden"));

    // An aborted server lets go of the database only once it has ended.
    for server in [h1, h2, h3] {
        server.abort();
        let _ = server.await;
    }
}

impl<'a> CallOpts<'a> {
    fn standard(token: Option<&'a str>) -> Self {
        Self {
            token,
            client_version: Some("1.0.0"),
            device_id: Some("PC-TEST-01"),
            peer_ip: Some("127.0.0.1"),
            x_real_ip: None,
        }
    }
}

impl TestHarness {
    fn new(stable_secs: u64) -> Self {
        let root = must(tempfile::tempdir(), "tempdir");
        let dropzone_dir = root.path().join("XuatFile");
        let sanxuat_dir = root.path().join("SanXuat");
        let updates_dir = root.path().join("updates");
        let tmp_dir = root.path().join("data_tmp");
        let role_mapping_path = root.path().join("role-mapping.json");
        must(std::fs::create_dir_all(&dropzone_dir), "mkdir dropzone");
        must(std::fs::create_dir_all(&sanxuat_dir), "mkdir sanxuat");
        must(std::fs::create_dir_all(&updates_dir), "mkdir updates");
        must(std::fs::create_dir_all(&tmp_dir), "mkdir tmp");
        let initial_mapping_json = mapping_json_from_pairs(standard_role_mapping_pairs());
        must(
            std::fs::write(&role_mapping_path, initial_mapping_json.as_bytes()),
            "write role-mapping.json",
        );
        let role_mapping = SharedRoleMappingStore::new(RoleMappingStore::load(&role_mapping_path));

        let deployment_id = uuid::Uuid::new_v4();
        let db = must(
            Db::open_with_deployment(&root.path().join("printwork.db"), deployment_id),
            "db open",
        );
        let backend = Arc::new(LocalTestFileBackend::new(
            dropzone_dir.clone(),
            sanxuat_dir.clone(),
        ));
        let files = Arc::new(FileService::new(
            backend.clone(),
            dropzone_dir.clone(),
            stable_secs,
        ));
        let nas_probe = Arc::new(NasProbeState::new());
        let workshop_probe = Arc::new(MockWorkshopProbe::new());
        let events = EventHub::new();

        let state = AppState {
            db: db.clone(),
            files: files.clone(),
            nas_probe: nas_probe.clone(),
            events: events.clone(),
            ad_auth: Arc::new(MockAdAuth::default_users()),
            rate_limiter: Arc::new(LoginRateLimiter::new()),
            updates_dir: updates_dir.clone(),
            tmp_dir: tmp_dir.clone(),
            dropzone_dir: dropzone_dir.clone(),
            sanxuat_dir: sanxuat_dir.clone(),
            thumbs: Arc::new(printwork_server::thumbs::ThumbnailService::disabled()),
            fallback_min_supported_version: "1.0.0-rc.1".to_string(),
            server_version: "1.0.0-rc.1".to_string(),
            deployment_id,
            ad_ldap_configured: false,
            ad_realm: "FIXTURE.LOCAL".to_string(),
            role_mapping,
            role_mapping_path: role_mapping_path.clone(),
            role_mapping_fs: Arc::new(StdRoleMappingFs),
            role_mapping_write_lock: Arc::new(tokio::sync::Mutex::new(())),
            test_hooks: None,
            trusted_proxy_ips: Arc::new(vec![
                IpAddr::V4(Ipv4Addr::LOCALHOST),
                IpAddr::V4(Ipv4Addr::new(100, 111, 97, 82)),
            ]),
        };
        let router = build_router(state.clone(), NetworkZone::WorkshopLan, None);

        Self {
            _root: root,
            dropzone_dir,
            sanxuat_dir,
            updates_dir,
            tmp_dir,
            role_mapping_path,
            db,
            backend,
            files,
            nas_probe,
            workshop_probe,
            events,
            deployment_id,
            state,
            router,
        }
    }

    async fn call_batch(
        &self,
        method: &str,
        path: &str,
        token: &str,
        dep_header: Option<&str>,
        body: Value,
    ) -> (StatusCode, Value) {
        let mut builder = Request::builder()
            .method(method)
            .uri(path)
            .header(header::AUTHORIZATION, format!("Bearer {token}"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-TEST-01")
            .header(header::CONTENT_TYPE, "application/json");
        if let Some(dep) = dep_header {
            builder = builder.header("X-PrintWork-Deployment-Id", dep);
        }
        let req = must(
            builder.body(Body::from(body.to_string())),
            "build batch request",
        );
        let resp = must(self.router.clone().oneshot(req).await, "oneshot");
        let status = resp.status();
        let bytes = must(resp.into_body().collect().await, "collect").to_bytes();
        let val = if bytes.is_empty() {
            Value::Null
        } else {
            must(
                serde_json::from_slice(&bytes),
                &format!(
                    "parse json ({method} {path} -> {status}): {}",
                    String::from_utf8_lossy(&bytes)
                ),
            )
        };
        (status, val)
    }

    fn seed_db_session_id(&self) -> i64 {
        let hash = must(self.state.role_mapping.current(), "rm snap")
            .hash()
            .unwrap_or("seed-hash")
            .to_string();
        let tok = format!("seed-tok-{}", uuid::Uuid::new_v4().simple());
        let s = must(
            self.db.create_session(
                &tok,
                "boss",
                "Boss Manager",
                RoleCode::Manager,
                "seed-dev",
                NetworkZone::OfficeLan,
                &hash,
                Some(&format!(
                    r#"["{}","{}"]"#,
                    user_sid("boss"),
                    SID_MANAGER_GROUP
                )),
            ),
            "seed db session",
        );
        s.id
    }

    fn seed_catalogs(&self) -> (i64, i64, i64, i64) {
        let sid = self.seed_db_session_id();
        let p1 = must(
            self.db.create_printer(
                "TAIMES",
                "Taimes C8",
                3200,
                1,
                "boss",
                sid,
                NetworkZone::OfficeLan,
            ),
            "p1",
        );
        let p2 = must(
            self.db.create_printer(
                "WIT",
                "WitColor",
                1600,
                2,
                "boss",
                sid,
                NetworkZone::OfficeLan,
            ),
            "p2",
        );
        let m1 = must(
            self.db
                .create_material("Hiflex 3.2m", 1, "boss", sid, NetworkZone::OfficeLan),
            "m1",
        );
        let m2 = must(
            self.db
                .create_material("PP Backlit", 2, "boss", sid, NetworkZone::OfficeLan),
            "m2",
        );
        must(
            self.db.set_printer_materials(
                p1.id,
                &[m1.id, m2.id],
                "boss",
                sid,
                NetworkZone::OfficeLan,
            ),
            "pm1",
        );
        must(
            self.db
                .set_printer_materials(p2.id, &[m2.id], "boss", sid, NetworkZone::OfficeLan),
            "pm2",
        );
        (p1.id, p2.id, m1.id, m2.id)
    }

    async fn call_raw(
        &self,
        method: &str,
        uri: &str,
        body: Option<Value>,
        opts: CallOpts<'_>,
    ) -> (StatusCode, Vec<u8>) {
        let mut builder = Request::builder().method(method).uri(uri);
        if let Some(did) = opts.device_id {
            builder = builder.header("X-PrintWork-Device-Id", did);
        }
        if let Some(ver) = opts.client_version {
            builder = builder.header("X-PrintWork-Client-Version", ver);
        }
        if let Some(tok) = opts.token {
            builder = builder.header(header::AUTHORIZATION, format!("Bearer {tok}"));
        }
        if let Some(xrip) = opts.x_real_ip {
            builder = builder.header("X-Real-IP", xrip);
        }
        let req_body = if let Some(json_val) = body {
            builder = builder.header(header::CONTENT_TYPE, "application/json");
            Body::from(json_val.to_string())
        } else {
            Body::empty()
        };
        let mut req = must(builder.body(req_body), "build request");
        if let Some(ip_str) = opts.peer_ip {
            let addr: SocketAddr = must(format!("{ip_str}:50000").parse(), "parse peer addr");
            req.extensions_mut().insert(ConnectInfo(addr));
        }

        let resp = must(self.router.clone().oneshot(req).await, "oneshot router");
        let status = resp.status();
        let bytes = must(resp.into_body().collect().await, "collect body")
            .to_bytes()
            .to_vec();
        (status, bytes)
    }

    async fn call_json(
        &self,
        method: &str,
        uri: &str,
        token: Option<&str>,
        body: Option<Value>,
    ) -> (StatusCode, Value) {
        let (status, bytes) = self
            .call_raw(method, uri, body, CallOpts::standard(token))
            .await;
        let val = if bytes.is_empty() {
            Value::Null
        } else {
            must(serde_json::from_slice(&bytes), "parse json response")
        };
        (status, val)
    }

    async fn login(&self, username: &str) -> String {
        let (status, val) = self
            .call_json(
                "POST",
                "/api/auth/login",
                None,
                Some(json!({ "username": username, "password": "secret" })),
            )
            .await;
        assert_eq!(status, StatusCode::OK, "login failed for {username}: {val}");
        must_some(val["token"].as_str(), "login token").to_string()
    }
}

impl TestHarness {
    async fn set_catalog_materials(&self, boss: &str, printer: i64, materials: &[i64]) -> Value {
        let path = format!("/api/catalogs/printers/{printer}/materials");
        let (status, current) = self.call_json("GET", &path, Some(boss), None).await;
        assert_eq!(status, StatusCode::OK, "{current}");
        let (status, updated) = self
            .call_json(
                "PUT",
                &path,
                Some(boss),
                Some(json!({
                    "material_ids": materials, "expected_token": current["read_token"]
                })),
            )
            .await;
        assert_eq!(status, StatusCode::OK, "{updated}");
        updated
    }
}

async fn s7_completed_order(h: &TestHarness, boss: &str, p: i64, m: i64, file: &str) -> Value {
    must(
        std::fs::write(h.dropzone_dir.join(file), b"fixture"),
        "fixture file",
    );
    let (status, draft) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(boss),
            Some(json!({
                "dropzone_rel_paths": [file], "common": {
                    "customer_name": "S7 fixture", "performer_username": "in01",
                    "received_date": "2020-01-01", "printer_id": p, "material_id": m,
                    "width_mm": 100, "height_mm": 100, "quantity": 1
                }
            })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED, "{draft}");
    let order = &draft["items"][0]["order"];
    let id = must_some(order["id"].as_i64(), "fixture id");
    let (status, published) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id}/publish"),
            Some(boss),
            Some(json!({"expected_revision": order["revision"]})),
        )
        .await;
    assert_eq!(status, StatusCode::OK, "{published}");
    let (status, done) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id}/complete"),
            Some(boss),
            Some(json!({"expected_revision": published["order"]["revision"]})),
        )
        .await;
    assert_eq!(status, StatusCode::OK, "{done}");
    done
}

#[tokio::test]
async fn s7_order_statistics_uses_current_status_vietnam_range_and_office_paging() {
    let h = TestHarness::new(0);
    let boss = h.login("boss").await;
    let coord = h.login("coord1").await;
    let operator = h.login("in01").await;
    let (start, end) = must(
        printwork_server::domain::vn_month_bounds_ms("2020-01"),
        "bounds",
    );
    let conn = must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "fixture DB",
    );
    for (code, status, received, done, deleted) in [
        ("DONE-START", "done", Some("2019-12-31"), Some(start), None),
        ("DONE-END", "done", Some("2020-01-01"), Some(end), None),
        ("DONE-NO-TIME", "done", Some("2020-01-01"), None, None),
        (
            "REOPENED-IN",
            "pending",
            Some("2020-01-31"),
            Some(start - 1),
            None,
        ),
        (
            "REOPENED-OUT",
            "pending",
            Some("2019-12-31"),
            Some(start),
            None,
        ),
        (
            "CANCELLED",
            "cancelled",
            Some("2020-01-01"),
            Some(start - 1),
            None,
        ),
        ("NO-RECEIVED", "pending", None, None, None),
        ("DELETED", "pending", Some("2020-01-01"), None, Some(start)),
    ] {
        must(
            conn.execute(
                "INSERT INTO orders (code, status, received_date, done_at, deleted_at, assignee_username,
                                     assignee_display_name, created_at, updated_at)
                 VALUES (?1, ?2, ?3, ?4, ?5, 'coord1', 'Coordinator', 1, 1)",
                rusqlite::params![code, status, received, done, deleted],
            ),
            "insert fixture order",
        );
    }
    let path = "/api/order-statistics?from=2020-01-01&through=2020-01-31&limit=2";
    let (status, _) = h.call_json("GET", path, Some(&operator), None).await;
    assert_eq!(status, StatusCode::FORBIDDEN);
    let (status, _) = h
        .call_json(
            "GET",
            "/api/order-statistics?from=2020-02-30&through=2020-03-01",
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::BAD_REQUEST);
    for office in [&boss, &coord] {
        let (status, first) = h.call_json("GET", path, Some(office), None).await;
        assert_eq!(status, StatusCode::OK, "{first}");
        assert_eq!(first["items"][0]["code"], "CANCELLED");
        assert_eq!(first["items"][1]["code"], "REOPENED-IN");
        let cursor = must_some(first["next_cursor"].as_str(), "next page");
        let (status, second) = h
            .call_json(
                "GET",
                &format!("{path}&cursor={cursor}"),
                Some(office),
                None,
            )
            .await;
        assert_eq!(status, StatusCode::OK, "{second}");
        assert_eq!(must_some(second["items"].as_array(), "rows").len(), 1);
        assert_eq!(second["items"][0]["code"], "DONE-START");
        assert!(second["next_cursor"].is_null());
    }
}

#[tokio::test]
async fn s7_done_at_edit_guards_audit_revision_and_month_snapshots() {
    let h = TestHarness::new(0);
    let (p, _, m, _) = h.seed_catalogs();
    let boss = h.login("boss").await;
    let coord = h.login("coord1").await;
    let operator = h.login("in01").await;
    let done = s7_completed_order(&h, &boss, p, m, "s7-edit.tif").await;
    let id = must_some(done["order"]["id"].as_i64(), "id");
    let path = format!("/api/orders/{id}/done-at");
    let revision = done["order"]["revision"].clone();
    let jan = must(
        printwork_server::domain::vn_month_bounds_ms("2020-01"),
        "January",
    )
    .0;
    for (token, timestamp, reason, expected) in [
        (&operator, jan, "correct entry", StatusCode::FORBIDDEN),
        (&coord, jan, "   ", StatusCode::BAD_REQUEST),
        (&coord, jan - 1, "correct entry", StatusCode::BAD_REQUEST),
        (
            &coord,
            now_ms() + 86_400_000,
            "correct entry",
            StatusCode::BAD_REQUEST,
        ),
        (&boss, i64::MIN, "", StatusCode::BAD_REQUEST),
    ] {
        let (status, _) = h
            .call_json(
                "PATCH",
                &path,
                Some(token),
                Some(json!({
                    "expected_revision": revision, "done_at": timestamp, "reason_text": reason
                })),
            )
            .await;
        assert_eq!(status, expected);
    }
    let mut rx = h.events.subscribe();
    let (status, edited) = h
        .call_json(
            "PATCH",
            &path,
            Some(&coord),
            Some(json!({
                "expected_revision": revision, "done_at": jan, "reason_text": "correct entry"
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK, "{edited}");
    assert_eq!(edited["order"]["done_at"], jan);
    let event = must_some(edited["events"].as_array(), "events").last();
    let event = must_some(event, "edit event");
    assert_eq!(event["event_type"], "edited");
    assert_eq!(event["reason_code"], "custom");
    let before: Value = must(
        serde_json::from_str(must_some(event["before_json"].as_str(), "before")),
        "before JSON",
    );
    let after: Value = must(
        serde_json::from_str(must_some(event["after_json"].as_str(), "after")),
        "after JSON",
    );
    assert_eq!(before["done_at"], done["order"]["done_at"]);
    assert_eq!(after["done_at"], jan);
    assert!(event.get("network_zone").is_none());
    assert_eq!(
        must(rx.try_recv(), "SSE").event_type,
        ServerEventType::OrdersChanged
    );
    let (status, _) = h
        .call_json(
            "PATCH",
            &path,
            Some(&boss),
            Some(json!({
                "expected_revision": revision, "done_at": jan
            })),
        )
        .await;
    assert_eq!(status, StatusCode::CONFLICT);

    let (status, snapshot) = h
        .call_json(
            "POST",
            "/api/reports/monthly/2020-01/finalize",
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::CREATED, "{snapshot}");
    assert_eq!(snapshot["items"][0]["done_at"], jan);
    let feb = must(
        printwork_server::domain::vn_month_bounds_ms("2020-02"),
        "February",
    )
    .0;
    let (status, _) = h.call_json("PATCH", &path, Some(&coord), Some(json!({
        "expected_revision": edited["order"]["revision"], "done_at": feb, "reason_text": "correct entry"
    }))).await;
    assert_eq!(status, StatusCode::FORBIDDEN, "old month is locked");
    let (status, _) = h
        .call_json(
            "POST",
            "/api/reports/monthly/2020-02/finalize",
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let (status, moved) = h
        .call_json(
            "PATCH",
            &path,
            Some(&boss),
            Some(json!({
                "expected_revision": edited["order"]["revision"], "done_at": feb
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK, "{moved}");
    assert_eq!(
        must_some(moved["events"].as_array(), "events")
            .last()
            .map(|e| &e["reason_code"]),
        Some(&json!("manager_override"))
    );
    for month in ["2020-01", "2020-02"] {
        let (_, report) = h
            .call_json(
                "GET",
                &format!("/api/reports/monthly?year_month={month}"),
                Some(&boss),
                None,
            )
            .await;
        assert_eq!(report["reports"][0]["has_post_finalize_changes"], true);
    }
    let conn = must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "raw DB",
    );
    let snapshot_done: i64 = must(
        conn.query_row(
            "SELECT done_at FROM monthly_report_items WHERE order_id = ?1",
            [id],
            |row| row.get(0),
        ),
        "snapshot time",
    );
    assert_eq!(snapshot_done, jan, "snapshot remains immutable");

    // Locking the destination alone is also sufficient, including a legacy null timestamp.
    must(
        conn.execute("UPDATE orders SET done_at = NULL WHERE id = ?1", [id]),
        "legacy null",
    );
    let (status, _) = h.call_json("PATCH", &path, Some(&coord), Some(json!({
        "expected_revision": moved["order"]["revision"], "done_at": jan, "reason_text": "correct entry"
    }))).await;
    assert_eq!(status, StatusCode::FORBIDDEN, "new month is locked");
}

#[tokio::test]
async fn s7_done_at_lifecycle_single_batch_retry_and_legacy_month_filter() {
    let h = TestHarness::new(0);
    let (p, _, m, _) = h.seed_catalogs();
    let boss = h.login("boss").await;
    let done = s7_completed_order(&h, &boss, p, m, "s7-life.tif").await;
    let id = must_some(done["order"]["id"].as_i64(), "id");
    let jan = must(
        printwork_server::domain::vn_month_bounds_ms("2020-01"),
        "January",
    )
    .0;
    let (status, edited) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{id}/done-at"),
            Some(&boss),
            Some(json!({
                "expected_revision": done["order"]["revision"], "done_at": jan
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    let (status, reopened) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id}/reopen"),
            Some(&boss),
            Some(json!({
                "expected_revision": edited["order"]["revision"]
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(reopened["order"]["done_at"], jan);
    let (status, _) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{id}/done-at"),
            Some(&boss),
            Some(json!({
                "expected_revision": reopened["order"]["revision"], "done_at": jan
            })),
        )
        .await;
    assert_eq!(status, StatusCode::UNPROCESSABLE_ENTITY);
    let (_, jan_list) = h
        .call_json("GET", "/api/orders?month=2020-01", Some(&boss), None)
        .await;
    assert!(
        must_some(jan_list["items"].as_array(), "January list").is_empty(),
        "reopened uses creation month"
    );
    let (_, current_list) = h
        .call_json(
            "GET",
            &format!("/api/orders?month={}", vn_year_month_from_ms(now_ms())),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(
        must_some(current_list["items"].as_array(), "current list").len(),
        1
    );
    let accepted_after = now_ms();
    let complete_body = json!({"expected_revision": reopened["order"]["revision"], "client_op_id": "s7-completion", "expected_file_version": 1, "client_completed_at_ms": jan});
    let (status, completed) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id}/complete"),
            Some(&boss),
            Some(complete_body.clone()),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert!(must_some(completed["order"]["done_at"].as_i64(), "done") >= accepted_after);
    let (_, retry) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id}/complete"),
            Some(&boss),
            Some(complete_body),
        )
        .await;
    assert_eq!(retry["order"], completed["order"]);
    let dep = h.deployment_id.to_string();
    let (status, batch) = h
        .call_batch(
            "POST",
            "/api/orders/batch/reopen",
            &boss,
            Some(&dep),
            json!({
                "items": [{"id": id, "expected_revision": completed["order"]["revision"]}]
            }),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(
        must_some(batch["succeeded"].as_array(), "reopened").len(),
        1
    );
    let (_, reopened) = h
        .call_json("GET", &format!("/api/orders/{id}"), Some(&boss), None)
        .await;
    assert_eq!(reopened["order"]["done_at"], completed["order"]["done_at"]);
    let batch_body = json!({
        "items": [{"id": id, "expected_revision": reopened["order"]["revision"],
            "expected_file_version": reopened["order"]["file_version"], "client_op_id": "s7-batch-completion"}]
    });
    let (status, batch) = h
        .call_batch(
            "POST",
            "/api/orders/batch/complete",
            &boss,
            Some(&dep),
            batch_body.clone(),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(
        must_some(batch["succeeded"].as_array(), "completed").len(),
        1,
        "{batch}"
    );
    let (_, completed) = h
        .call_json("GET", &format!("/api/orders/{id}"), Some(&boss), None)
        .await;
    let (status, retry_batch) = h
        .call_batch(
            "POST",
            "/api/orders/batch/complete",
            &boss,
            Some(&dep),
            batch_body,
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(
        must_some(retry_batch["succeeded"].as_array(), "retried completion").len(),
        1,
        "{retry_batch}"
    );
    let (_, after_retry) = h
        .call_json("GET", &format!("/api/orders/{id}"), Some(&boss), None)
        .await;
    assert_eq!(after_retry["order"], completed["order"]);
    let (status, batch) = h
        .call_batch(
            "POST",
            "/api/orders/batch/cancel",
            &boss,
            Some(&dep),
            json!({
                "items": [{"id": id, "expected_revision": completed["order"]["revision"]}]
            }),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(
        must_some(batch["succeeded"].as_array(), "cancelled").len(),
        1
    );
    let (_, cancelled) = h
        .call_json("GET", &format!("/api/orders/{id}"), Some(&boss), None)
        .await;
    assert_eq!(cancelled["order"]["done_at"], completed["order"]["done_at"]);
    let second = s7_completed_order(&h, &boss, p, m, "s7-cancel.tif").await;
    let id = must_some(second["order"]["id"].as_i64(), "second id");
    let (status, cancelled) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id}/cancel"),
            Some(&boss),
            Some(json!({
                "expected_revision": second["order"]["revision"]
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(cancelled["order"]["done_at"], second["order"]["done_at"]);
}

#[tokio::test]
async fn cuj1_dropzone_batch_draft_publish_and_conflict() {
    let h = TestHarness::new(0);
    let (p1, _p2, m1, _m2) = h.seed_catalogs();
    let coord = h.login("coord1").await;

    must(
        std::fs::create_dir_all(h.dropzone_dir.join("@eaDir")),
        "mkdir @eaDir",
    );
    must(
        std::fs::create_dir_all(h.dropzone_dir.join("#recycle")),
        "mkdir #recycle",
    );
    must(
        std::fs::write(h.dropzone_dir.join("@eaDir/skip.tif"), b"x"),
        "write",
    );
    must(
        std::fs::write(h.dropzone_dir.join("#recycle/old.tif"), b"x"),
        "write",
    );
    must(
        std::fs::write(h.dropzone_dir.join(".tmp_hidden.tif"), b"x"),
        "write",
    );
    must(
        std::fs::write(h.dropzone_dir.join("banner1.tif"), b"img1"),
        "write",
    );
    must(
        std::fs::write(h.dropzone_dir.join("banner2.tif"), b"img2"),
        "write",
    );
    must(
        std::fs::write(h.dropzone_dir.join("gone.tif"), b"tmpgone"),
        "write",
    );

    // Explicit staging tray starts empty even when disk files exist in XuatFile.
    let (st_empty, dz_empty) = h
        .call_json("GET", "/api/dropzone/files", Some(&coord), None)
        .await;
    assert_eq!(st_empty, StatusCode::OK);
    assert_eq!(
        must_some(dz_empty["items"].as_array(), "dz empty items").len(),
        0
    );

    // Stage multi-file selection: rejects #recycle / nonexistent while adding valid files.
    let (st_stage, staged_res) = h
        .call_json(
            "POST",
            "/api/dropzone/files",
            Some(&coord),
            Some(json!({
                "rel_paths": ["banner1.tif", "banner2.tif", "gone.tif", "#recycle/old.tif", "does_not_exist.tif"]
            })),
        )
        .await;
    assert_eq!(st_stage, StatusCode::OK);
    assert_eq!(must_some(staged_res["added"].as_array(), "added").len(), 3);
    let rejected = must_some(staged_res["rejected"].as_array(), "rejected");
    assert_eq!(rejected.len(), 2);

    let (st, dz) = h
        .call_json("GET", "/api/dropzone/files", Some(&coord), None)
        .await;
    assert_eq!(st, StatusCode::OK);
    let items = must_some(dz["items"].as_array(), "dz items");
    assert_eq!(items.len(), 3);

    // Track missing state when Designer deletes a staged file on disk, then remove from tray.
    must(
        std::fs::remove_file(h.dropzone_dir.join("gone.tif")),
        "remove gone",
    );
    let (_, dz_missing) = h
        .call_json("GET", "/api/dropzone/files", Some(&coord), None)
        .await;
    let gone_row = must_some(
        must_some(dz_missing["items"].as_array(), "items")
            .iter()
            .find(|i| i["rel_path"] == "gone.tif"),
        "missing row",
    );
    assert_eq!(gone_row["state"], "missing");

    // Wait-state check: harness with stable_secs = 5 returns writing and blocks batch-draft.
    let h_wait = TestHarness::new(5);
    let coord_wait = h_wait.login("coord1").await;
    must(
        std::fs::write(h_wait.dropzone_dir.join("writing.tif"), b"partial"),
        "write",
    );
    let (st_w, err_w) = h_wait
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord_wait),
            Some(json!({ "dropzone_rel_paths": ["writing.tif"], "common": {} })),
        )
        .await;
    assert_eq!(st_w, StatusCode::UNPROCESSABLE_ENTITY);
    assert_eq!(err_w["error_code"], "file_writing_in_progress");

    // Batch draft creation in ready state
    let (st_b, batch) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": ["banner1.tif", "banner2.tif"],
                "common": {
                    "customer_name": "Alpha Co",
                    "performer_username": "in01",
                    "received_date": "2026-11-22",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1500,
                    "height_mm": 3000,
                    "quantity": 2
                }
            })),
        )
        .await;
    assert_eq!(st_b, StatusCode::CREATED);
    let created = must_some(batch["items"].as_array(), "created batch items");
    assert_eq!(created.len(), 2);
    // Dropzone files stay untouched while still in draft
    assert!(h.dropzone_dir.join("banner1.tif").is_file());
    assert!(h.dropzone_dir.join("banner2.tif").is_file());

    // Remove tray test: unattached missing file removed, attached draft skipped.
    let (st_rm, rm_res) = h
        .call_json(
            "POST",
            "/api/dropzone/files/remove",
            Some(&coord),
            Some(json!({ "rel_paths": ["gone.tif", "banner1.tif"] })),
        )
        .await;
    assert_eq!(st_rm, StatusCode::OK);
    assert_eq!(rm_res["removed"], json!(["gone.tif"]));
    assert_eq!(rm_res["skipped_attached"], json!(["banner1.tif"]));

    let id1 = must_some(created[0]["order"]["id"].as_i64(), "id1");
    let rev1 = must_some(created[0]["order"]["revision"].as_i64(), "rev1");

    // Publish order 1 -> clones to SanXuat, clears from Dropzone tray, preserves source in XuatFile (Decision 1A).
    let (st_p, pub1) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id1}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": rev1 })),
        )
        .await;
    assert_eq!(st_p, StatusCode::OK);
    assert_eq!(pub1["order"]["file_version"], 1);
    let rel1 = must_some(pub1["order"]["file_rel_path"].as_str(), "rel1");
    assert!(h.sanxuat_dir.join(rel1).is_file());
    assert!(h.dropzone_dir.join("banner1.tif").is_file());
    let (_, dz_after_pub) = h
        .call_json("GET", "/api/dropzone/files", Some(&coord), None)
        .await;
    let remaining: Vec<_> = must_some(dz_after_pub["items"].as_array(), "remaining")
        .iter()
        .filter_map(|i| i["rel_path"].as_str())
        .collect();
    assert!(!remaining.contains(&"banner1.tif"));
    assert!(remaining.contains(&"banner2.tif"));

    // Stale expected_revision triggers 409 conflict
    let (st_c, err_c) = h
        .call_json(
            "POST",
            &format!("/api/orders/{id1}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": rev1 })),
        )
        .await;
    assert_eq!(st_c, StatusCode::CONFLICT);
    assert_eq!(err_c["error_code"], "revision_conflict");

    // Probe transitions Syncing -> Ready
    must(
        h.nas_probe
            .run_probe_once(&h.db, &h.files, h.workshop_probe.as_ref())
            .await,
        "probe syncing",
    );
    let (_, det_sync) = h
        .call_json("GET", &format!("/api/orders/{id1}"), Some(&coord), None)
        .await;
    assert_eq!(det_sync["nas_status"]["ds923"], "ready");
    assert_eq!(det_sync["nas_status"]["ds918"], "syncing");

    h.workshop_probe.add_file(rel1);
    must(
        h.nas_probe
            .run_probe_once(&h.db, &h.files, h.workshop_probe.as_ref())
            .await,
        "probe ready",
    );
    let (_, det_ready) = h
        .call_json("GET", &format!("/api/orders/{id1}"), Some(&coord), None)
        .await;
    assert_eq!(det_ready["nas_status"]["ds918"], "ready");
}

#[tokio::test]
async fn cuj2_operator_isolation_stale_seen_and_role_completion_rules() {
    let h = TestHarness::new(0);
    let (p1, _p2, m1, _m2) = h.seed_catalogs();
    let coord = h.login("coord1").await;
    let in01 = h.login("in01").await;
    let in02 = h.login("in02").await;
    let boss = h.login("boss").await;

    must(std::fs::write(h.dropzone_dir.join("v1.tif"), b"v1"), "w");
    must(std::fs::write(h.dropzone_dir.join("v2.tif"), b"v2"), "w");

    let (_, draft) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": ["v1.tif"],
                "common": {
                    "customer_name": "Beta",
                    "performer_username": "in01",
                    "received_date": "2026-11-22",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 1
                }
            })),
        )
        .await;
    let oid = must_some(draft["items"][0]["order"]["id"].as_i64(), "oid");
    let rev = must_some(draft["items"][0]["order"]["revision"].as_i64(), "rev");

    // Operator cannot see drafts in list or detail
    let (_, op_list) = h.call_json("GET", "/api/orders", Some(&in01), None).await;
    assert_eq!(must_some(op_list["items"].as_array(), "items").len(), 0);
    let (st_draft_op, _) = h
        .call_json("GET", &format!("/api/orders/{oid}"), Some(&in01), None)
        .await;
    assert_eq!(st_draft_op, StatusCode::FORBIDDEN);

    // Publish
    let (_, pub_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": rev })),
        )
        .await;
    let rev_pub = must_some(pub_res["order"]["revision"].as_i64(), "rev_pub");

    // Other operator (in02) cannot access in01's published order
    let (st_other, _) = h
        .call_json("GET", &format!("/api/orders/{oid}"), Some(&in02), None)
        .await;
    assert_eq!(st_other, StatusCode::FORBIDDEN);
    let (_, op2_list) = h.call_json("GET", "/api/orders", Some(&in02), None).await;
    assert_eq!(must_some(op2_list["items"].as_array(), "items").len(), 0);

    // Replace file -> V2
    let (st_rep, rep_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/replace-file"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev_pub,
                "dropzone_rel_path": "v2.tif",
                "reason_code": "customer_file_updated"
            })),
        )
        .await;
    assert_eq!(st_rep, StatusCode::OK);
    assert!(h.dropzone_dir.join("v2.tif").is_file());
    let rev_v2 = must_some(rep_res["order"]["revision"].as_i64(), "rev_v2");

    // Stale seen with expected_file_version = 1 returns 200 without bumping revision
    let (st_seen, seen_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/seen"),
            Some(&in01),
            Some(json!({ "expected_file_version": 1 })),
        )
        .await;
    assert_eq!(st_seen, StatusCode::OK);
    assert_eq!(seen_res["ignored_stale"], true);
    assert_eq!(seen_res["revision"], rev_v2);

    // Operator completes in 1 click using rev_v2 (no reason needed, no 409)
    let (st_comp, comp_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/complete"),
            Some(&in01),
            Some(json!({ "expected_revision": rev_v2 })),
        )
        .await;
    assert_eq!(st_comp, StatusCode::OK);
    assert_eq!(comp_res["order"]["status"], "done");
    let rev_done = must_some(comp_res["order"]["revision"].as_i64(), "rev_done");

    // Manager can reopen without explicit reason (stores manager_override)
    let (st_reopen, reopen_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/reopen"),
            Some(&boss),
            Some(json!({ "expected_revision": rev_done })),
        )
        .await;
    assert_eq!(st_reopen, StatusCode::OK);
    let rev_reopen = must_some(reopen_res["order"]["revision"].as_i64(), "rev_reopen");
    let events = must_some(reopen_res["events"].as_array(), "events");
    let last_ev = must_some(events.last(), "last ev");
    assert_eq!(last_ev["reason_code"], "manager_override");

    // Coordinator completing on behalf MUST provide a reason
    let (st_no_reason, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/complete"),
            Some(&coord),
            Some(json!({ "expected_revision": rev_reopen })),
        )
        .await;
    assert_eq!(st_no_reason, StatusCode::BAD_REQUEST);

    let (st_ok_reason, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/complete"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev_reopen,
                "reason_code": "late_completion_cover"
            })),
        )
        .await;
    assert_eq!(st_ok_reason, StatusCode::OK);
}

#[tokio::test]
async fn cuj3_guards_manual_preservation_and_vn_recycle() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let coord = h.login("coord1").await;

    // AreaMm2 overflow guard
    let (st_ovf, err_ovf) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "width_mm": 100000,
                "height_mm": 1000000,
                "quantity": 100000000
            })),
        )
        .await;
    assert_eq!(st_ovf, StatusCode::BAD_REQUEST);
    assert_eq!(err_ovf["error_code"], "validation_failed");

    // Create manual order on SanXuat with rotated dimensions fitting p2 (1600mm): 3200 x 1500
    must(
        std::fs::create_dir_all(h.sanxuat_dir.join("2026/1.11.2026")),
        "mkdir manual",
    );
    must(
        std::fs::write(h.sanxuat_dir.join("2026/1.11.2026/legacy.tif"), b"manual"),
        "write manual",
    );

    let (st_man, man_draft) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "customer_name": "Manual Cust",
                "performer_username": "in01",
                "received_date": "2026-11-22",
                "printer_id": p2,
                "material_id": m2,
                "width_mm": 3200,
                "height_mm": 1500,
                "quantity": 1,
                "file_rel_path": "2026/1.11.2026/legacy.tif"
            })),
        )
        .await;
    assert_eq!(st_man, StatusCode::CREATED);
    let oid = must_some(man_draft["order"]["id"].as_i64(), "oid");
    let rev0 = must_some(man_draft["order"]["revision"].as_i64(), "rev0");

    // Publish manual V1
    let (st_pub, pub_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": rev0 })),
        )
        .await;
    assert_eq!(st_pub, StatusCode::OK);
    let rev1 = must_some(pub_res["order"]["revision"].as_i64(), "rev1");
    assert_eq!(
        pub_res["order"]["file_rel_path"],
        "2026/1.11.2026/legacy.tif"
    );

    // PATCH changing printer_id after publish is forbidden (422)
    let (st_patch_p, err_patch_p) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev1,
                "printer_id": p1,
                "reason_code": "data_entry_correction"
            })),
        )
        .await;
    assert_eq!(st_patch_p, StatusCode::UNPROCESSABLE_ENTITY);
    assert_eq!(
        err_patch_p["error_code"],
        "printer_change_forbidden_after_publish"
    );

    // Replace V1 (manual) -> V2 (dropzone) -> V3 (dropzone)
    must(std::fs::write(h.dropzone_dir.join("dz_v2.tif"), b"v2"), "w");
    must(std::fs::write(h.dropzone_dir.join("dz_v3.tif"), b"v3"), "w");
    let (_, r2) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/replace-file"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev1,
                "dropzone_rel_path": "dz_v2.tif",
                "reason_code": "customer_file_updated"
            })),
        )
        .await;
    let rev2 = must_some(r2["order"]["revision"].as_i64(), "rev2");
    let v2_rel = must_some(r2["order"]["file_rel_path"].as_str(), "v2_rel").to_string();

    let (_, r3) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/replace-file"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev2,
                "dropzone_rel_path": "dz_v3.tif",
                "reason_code": "print_defect_reprint"
            })),
        )
        .await;
    let rev3 = must_some(r3["order"]["revision"].as_i64(), "rev3");
    let v3_rel = must_some(r3["order"]["file_rel_path"].as_str(), "v3_rel").to_string();

    // Sync V3 to workshop probe and run old version recycle pass (buffer = 0s)
    h.workshop_probe.add_file(&v3_rel);
    must(
        h.nas_probe
            .run_probe_once(&h.db, &h.files, h.workshop_probe.as_ref())
            .await,
        "probe",
    );
    let recycled = must(
        run_old_version_recycle_pass(&h.db, &h.files, &h.nas_probe, 0).await,
        "old version recycle",
    );
    assert_eq!(recycled, 1);
    // V2 (dropzone) moved to #recycle, V1 (manual) and V3 (active) preserved!
    assert!(!h.sanxuat_dir.join(&v2_rel).exists());
    assert!(h.backend.recycled().contains(&v2_rel));
    assert!(h.sanxuat_dir.join("2026/1.11.2026/legacy.tif").is_file());
    assert!(h.sanxuat_dir.join(&v3_rel).is_file());

    // Change printer to p1 keeps file_rel_path unchanged, resets seen_at; incompatible material rejected
    let (st_cp_ok, cp_ok) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/change-printer"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev3,
                "printer_id": p1,
                "reason_code": "printer_load_balance"
            })),
        )
        .await;
    assert_eq!(st_cp_ok, StatusCode::OK);
    assert_eq!(cp_ok["order"]["file_rel_path"], v3_rel);
    let rev4 = must_some(cp_ok["order"]["revision"].as_i64(), "rev4");

    // Switch material to m1 (only compatible with p1), then try changing printer back to p2 -> 422
    let (_, ed) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev4,
                "material_id": m1,
                "reason_code": "data_entry_correction"
            })),
        )
        .await;
    let rev5 = must_some(ed["order"]["revision"].as_i64(), "rev5");
    let (st_incompat, err_incompat) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/change-printer"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev5,
                "printer_id": p2,
                "reason_code": "printer_maintenance_switch"
            })),
        )
        .await;
    assert_eq!(st_incompat, StatusCode::UNPROCESSABLE_ENTITY);
    assert_eq!(err_incompat["error_code"], "material_incompatible");

    // Cancel order moves V3 to #recycle and locks PATCH / change-printer (422)
    let (st_can, can_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/cancel"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev5,
                "reason_code": "customer_cancelled"
            })),
        )
        .await;
    assert_eq!(st_can, StatusCode::OK);
    let rev6 = must_some(can_res["order"]["revision"].as_i64(), "rev6");
    assert!(!h.sanxuat_dir.join(&v3_rel).exists());
    assert!(h.sanxuat_dir.join("2026/1.11.2026/legacy.tif").is_file());

    let (st_locked_patch, err_lp) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            Some(json!({ "expected_revision": rev6, "notes": "no", "reason_code": "custom", "reason_text": "test" })),
        )
        .await;
    assert_eq!(st_locked_patch, StatusCode::UNPROCESSABLE_ENTITY);
    assert_eq!(err_lp["error_code"], "order_immutable_in_status");

    let (st_locked_cp, err_lcp) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/change-printer"),
            Some(&coord),
            Some(json!({ "expected_revision": rev6, "printer_id": p1, "reason_code": "printer_load_balance" })),
        )
        .await;
    assert_eq!(st_locked_cp, StatusCode::UNPROCESSABLE_ENTITY);
    assert_eq!(err_lcp["error_code"], "order_immutable_in_status");

    // Duplicate copies print specs into new draft without carrying over file path
    let (st_dup, dup_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/duplicate"),
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(st_dup, StatusCode::CREATED);
    assert!(dup_res["order"]["path_source_type"].is_null());
    assert!(dup_res["order"]["file_rel_path"].is_null());
    assert_eq!(dup_res["order"]["file_version"], 0);
    assert_eq!(dup_res["order"]["width_mm"], 3200);
    let dup_id = must_some(dup_res["order"]["id"].as_i64(), "dup_id");
    let dup_rev = must_some(dup_res["order"]["revision"].as_i64(), "dup_rev");

    // Cannot replace-file or change-printer on a draft (file_version == 0)
    let (st_rf_draft, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{dup_id}/replace-file"),
            Some(&coord),
            Some(json!({ "expected_revision": dup_rev, "dropzone_rel_path": "dz_v2.tif", "reason_code": "customer_file_updated" })),
        )
        .await;
    assert_eq!(st_rf_draft, StatusCode::UNPROCESSABLE_ENTITY);
    let (st_cp_draft, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{dup_id}/change-printer"),
            Some(&coord),
            Some(json!({ "expected_revision": dup_rev, "printer_id": p1, "reason_code": "printer_load_balance" })),
        )
        .await;
    assert_eq!(st_cp_draft, StatusCode::UNPROCESSABLE_ENTITY);

    // Catalog GET/POST/PATCH permissions (operator read-only, manager write)
    let boss = h.login("boss").await;
    let in01 = h.login("in01").await;
    let (st_cat_get, _) = h
        .call_json("GET", "/api/catalogs/printers", Some(&in01), None)
        .await;
    assert_eq!(st_cat_get, StatusCode::OK);
    let (st_cat_op_post, _) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&in01),
            Some(json!({ "name": "Grommet" })),
        )
        .await;
    assert_eq!(st_cat_op_post, StatusCode::FORBIDDEN);
    let (st_cat_mgr_post, pp_created) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&boss),
            Some(json!({ "name": "Grommet", "sort_order": 5 })),
        )
        .await;
    assert_eq!(st_cat_mgr_post, StatusCode::CREATED);
    let pp_id = must_some(pp_created["id"].as_i64(), "pp_id");
    let (st_cat_patch, _) = h
        .call_json(
            "PATCH",
            &format!("/api/catalogs/post-processes/{pp_id}"),
            Some(&boss),
            Some(json!({ "active": false, "expected_token": pp_created["read_token"] })),
        )
        .await;
    assert_eq!(st_cat_patch, StatusCode::OK);
}

#[tokio::test]
async fn live_report_rows_carry_file_version_and_expected_delivery() {
    let h = TestHarness::new(0);
    let (p1, _p2, m1, _m2) = h.seed_catalogs();
    let coord = h.login("coord1").await;
    let conn = must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "open printwork.db",
    );
    let frozen_rows = || -> Vec<Vec<rusqlite::types::Value>> {
        let mut stmt = must(
            conn.prepare("SELECT * FROM monthly_report_items ORDER BY report_id, order_id"),
            "prepare snapshot rows",
        );
        let width = stmt.column_count();
        let rows = must(
            stmt.query_map([], |row| (0..width).map(|i| row.get(i)).collect()),
            "query snapshot rows",
        );
        must(rows.collect(), "read snapshot rows")
    };

    for name in ["r1.tif", "r2.tif", "r1_v2.tif", "r1_v3.tif"] {
        must(std::fs::write(h.dropzone_dir.join(name), name), "w");
    }
    let mut orders = Vec::new();
    // Unix seconds, as in the orders payload.
    for (file, delivery) in [("r1.tif", json!(1_795_300_000)), ("r2.tif", Value::Null)] {
        let (_, batch) = h
            .call_json(
                "POST",
                "/api/orders/batch-draft",
                Some(&coord),
                Some(json!({
                    "dropzone_rel_paths": [file],
                    "common": {
                        "customer_name": "Live Columns",
                        "performer_username": "in01",
                        "received_date": "2026-11-22",
                        "expected_delivery_at": delivery,
                        "printer_id": p1,
                        "material_id": m1,
                        "width_mm": 2000,
                        "height_mm": 3000,
                        "quantity": 1
                    }
                })),
            )
            .await;
        orders.push(batch["items"][0].clone());
    }
    let (o1, o2) = (
        orders[0]["order"]["id"].clone(),
        orders[1]["order"]["id"].clone(),
    );
    let mut done = Vec::new();
    for (order, actions) in orders.iter().zip([
        &["publish", "replace-file", "complete"][..],
        &["publish", "complete"][..],
    ]) {
        let mut current = order.clone();
        for action in actions {
            current = report_order_action(&h, &coord, &current, action, "r1_v2.tif").await;
        }
        done.push(current);
    }
    let ym = vn_year_month_from_ms(must_some(done[0]["order"]["done_at"].as_i64(), "done_at"));
    let report_uri = format!("/api/reports/monthly?year_month={ym}");
    let live_row = |view: &Value, id: &Value| -> Value {
        let rows = must_some(view["live_items"].as_array(), "live_items");
        must_some(rows.iter().find(|r| r["order_id"] == *id), "live row").clone()
    };

    let (_, view) = h.call_json("GET", &report_uri, Some(&coord), None).await;
    let operator = h.login("in01").await;
    let (status, _) = h.call_json("GET", &report_uri, Some(&operator), None).await;
    assert_eq!(status, StatusCode::FORBIDDEN);
    let row1 = live_row(&view, &o1);
    assert_eq!(row1["file_version"], 2);
    assert_eq!(row1["expected_delivery_at"], 1_795_300_000);
    let row2 = live_row(&view, &o2);
    assert_eq!(row2["file_version"], 1);
    // Present and null, as in the orders payload, not absent.
    assert_eq!(row2.get("expected_delivery_at"), Some(&Value::Null));
    assert_eq!(
        done[1]["order"].get("expected_delivery_at"),
        Some(&Value::Null)
    );

    // A closed version stores neither value, so its rows do not carry the fields.
    let (status, closed) = h
        .call_json(
            "POST",
            &format!("/api/reports/monthly/{ym}/finalize"),
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let closed_items = must_some(closed["items"].as_array(), "items");
    assert_eq!(closed_items.len(), 2);
    for item in closed_items {
        assert_eq!(item.get("file_version"), None);
        assert_eq!(item.get("expected_delivery_at"), None);
    }

    // The live row follows the order; the closed rows and totals stay as they were.
    let frozen = frozen_rows();
    assert_eq!(frozen.len(), 2);
    let mut current = done[0].clone();
    for action in ["reopen", "replace-file"] {
        current = report_order_action(&h, &coord, &current, action, "r1_v3.tif").await;
    }
    let (status, current) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{o1}"),
            Some(&coord),
            Some(json!({
                "expected_revision": current["order"]["revision"],
                "expected_delivery_at": 1_795_400_000,
                "reason_code": "data_entry_correction"
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK, "{current}");
    report_order_action(&h, &coord, &current, "complete", "").await;
    let (_, view) = h.call_json("GET", &report_uri, Some(&coord), None).await;
    let row1 = live_row(&view, &o1);
    assert_eq!(row1["file_version"], 3);
    assert_eq!(row1["expected_delivery_at"], 1_795_400_000);
    assert_eq!(frozen_rows(), frozen);
    for total in ["total_orders", "total_area_mm2"] {
        assert_eq!(view["reports"][0][total], closed["report"][total]);
    }
}

async fn report_order_action(
    h: &TestHarness,
    who: &str,
    current: &Value,
    action: &str,
    new_file: &str,
) -> Value {
    let mut body = json!({ "expected_revision": current["order"]["revision"] });
    match action {
        "replace-file" => {
            body["dropzone_rel_path"] = json!(new_file);
            body["reason_code"] = json!("customer_file_updated");
        }
        "complete" => body["reason_code"] = json!("late_completion_cover"),
        "reopen" => body["reason_code"] = json!("data_entry_correction"),
        _ => {}
    }
    let uri = format!("/api/orders/{}/{action}", current["order"]["id"]);
    let (status, res) = h.call_json("POST", &uri, Some(who), Some(body)).await;
    assert_eq!(status, StatusCode::OK, "{action}: {res}");
    res
}

#[tokio::test]
async fn cuj4_reports_post_finalize_flags_and_xlsx_formula_protection() {
    let h = TestHarness::new(0);
    let (p1, _p2, m1, _m2) = h.seed_catalogs();
    let coord1 = h.login("coord1").await;
    let coord2 = h.login("coord2").await;

    must(std::fs::write(h.dropzone_dir.join("r1.tif"), b"r1"), "w");
    must(std::fs::write(h.dropzone_dir.join("r2.tif"), b"r2"), "w");
    let (_, batch) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord1),
            Some(json!({
                "dropzone_rel_paths": ["r1.tif", "r2.tif"],
                "common": {
                    "customer_name": "=CMD|'/C calc'!A0",
                    "performer_username": "in01",
                    "received_date": "2026-11-22",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 2000,
                    "height_mm": 3000,
                    "quantity": 1
                }
            })),
        )
        .await;
    let o1 = must_some(batch["items"][0]["order"]["id"].as_i64(), "o1");
    let r1 = must_some(batch["items"][0]["order"]["revision"].as_i64(), "r1");
    let o2 = must_some(batch["items"][1]["order"]["id"].as_i64(), "o2");
    let r2 = must_some(batch["items"][1]["order"]["revision"].as_i64(), "r2");

    // Cross-coordinator publish & complete order 1
    let (_, p1_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o1}/publish"),
            Some(&coord2),
            Some(json!({ "expected_revision": r1 })),
        )
        .await;
    let r1_pub = must_some(p1_res["order"]["revision"].as_i64(), "r1_pub");
    let (_, c1_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o1}/complete"),
            Some(&coord2),
            Some(json!({ "expected_revision": r1_pub, "reason_code": "late_completion_cover" })),
        )
        .await;
    let r1_done = must_some(c1_res["order"]["revision"].as_i64(), "r1_done");
    let done_at = must_some(c1_res["order"]["done_at"].as_i64(), "done_at");
    let ym = vn_year_month_from_ms(done_at);

    // Finalize rev 1
    let (st_fin, fin1) = h
        .call_json(
            "POST",
            &format!("/api/reports/monthly/{ym}/finalize"),
            Some(&coord1),
            None,
        )
        .await;
    assert_eq!(st_fin, StatusCode::CREATED);
    let rep1_id = must_some(fin1["report"]["id"].as_i64(), "rep1_id");
    assert_eq!(fin1["report"]["has_post_finalize_changes"], false);

    // Export XLSX & inspect zip + temp cleanup
    let (st_x, xlsx_bytes) = h
        .call_raw(
            "POST",
            &format!("/api/reports/monthly/{rep1_id}/xlsx"),
            Some(json!({ "labels": { "sheet_summary": "TongHop", "sheet_details": "ChiTiet" } })),
            CallOpts::standard(Some(&coord1)),
        )
        .await;
    assert_eq!(st_x, StatusCode::OK);
    assert!(!xlsx_bytes.is_empty());
    let mut archive = must(
        zip::ZipArchive::new(std::io::Cursor::new(xlsx_bytes)),
        "open xlsx zip",
    );
    let mut xml_all = String::new();
    for i in 0..archive.len() {
        let mut f = must(archive.by_index(i), "zip entry");
        if must(f.name(), "zip entry name").ends_with(".xml") {
            let _ = f.read_to_string(&mut xml_all);
        }
    }
    assert!(xml_all.contains("TongHop"));
    assert!(xml_all.contains("ChiTiet"));
    assert!(xml_all.contains("'=CMD"));
    // Verify temp directory is empty after stream finished
    let leftover = must(std::fs::read_dir(&h.tmp_dir), "read tmp_dir").count();
    assert_eq!(leftover, 0);

    // Reopen o1 -> flips has_post_finalize_changes = true on rev 1
    let (_, re1) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o1}/reopen"),
            Some(&coord1),
            Some(json!({ "expected_revision": r1_done, "reason_code": "data_entry_correction" })),
        )
        .await;
    let r1_re = must_some(re1["order"]["revision"].as_i64(), "r1_re");
    let (_, mv) = h
        .call_json(
            "GET",
            &format!("/api/reports/monthly?year_month={ym}"),
            Some(&coord1),
            None,
        )
        .await;
    assert_eq!(mv["reports"][0]["has_post_finalize_changes"], true);

    // Re-complete o1 & finalize rev 2 -> starts clean at false, then test cancel + soft_delete + late complete
    let (_, c1b) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o1}/complete"),
            Some(&coord1),
            Some(json!({ "expected_revision": r1_re, "reason_code": "late_completion_cover" })),
        )
        .await;
    let r1_done2 = must_some(c1b["order"]["revision"].as_i64(), "r1_done2");

    let (_, fin2) = h
        .call_json(
            "POST",
            &format!("/api/reports/monthly/{ym}/finalize"),
            Some(&coord1),
            None,
        )
        .await;
    assert_eq!(fin2["report"]["revision_no"], 2);
    assert_eq!(fin2["report"]["has_post_finalize_changes"], false);

    // Cancel o1 -> flips rev 2
    let (_, can1) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o1}/cancel"),
            Some(&coord1),
            Some(json!({ "expected_revision": r1_done2, "reason_code": "customer_cancelled" })),
        )
        .await;
    let r1_can = must_some(can1["order"]["revision"].as_i64(), "r1_can");
    let (_, mv2) = h
        .call_json(
            "GET",
            &format!("/api/reports/monthly?year_month={ym}"),
            Some(&coord1),
            None,
        )
        .await;
    assert_eq!(mv2["reports"][0]["has_post_finalize_changes"], true);

    // Finalize rev 3, then soft-delete o1 (which was in rev 1/2 snapshots; let's finalize o2 and soft-delete o1 too)
    let (_, p2_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o2}/publish"),
            Some(&coord1),
            Some(json!({ "expected_revision": r2 })),
        )
        .await;
    let r2_pub = must_some(p2_res["order"]["revision"].as_i64(), "r2_pub");
    let (_, fin3) = h
        .call_json(
            "POST",
            &format!("/api/reports/monthly/{ym}/finalize"),
            Some(&coord1),
            None,
        )
        .await;
    assert_eq!(fin3["report"]["revision_no"], 3);
    assert_eq!(fin3["report"]["has_post_finalize_changes"], false);

    // Late complete of o2 flips rev 3
    let (_, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o2}/complete"),
            Some(&coord1),
            Some(json!({ "expected_revision": r2_pub, "reason_code": "late_completion_cover" })),
        )
        .await;
    let (_, mv3) = h
        .call_json(
            "GET",
            &format!("/api/reports/monthly?year_month={ym}"),
            Some(&coord1),
            None,
        )
        .await;
    assert_eq!(mv3["reports"][0]["has_post_finalize_changes"], true);

    // Soft-delete o1 flips reports containing o1
    let (st_sd, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{o1}/soft-delete"),
            Some(&coord1),
            Some(json!({ "expected_revision": r1_can, "reason_code": "duplicate_order" })),
        )
        .await;
    assert_eq!(st_sd, StatusCode::OK);

    // Filtered ad-hoc XLSX export with ASCII fallback labels cleans up temp dir
    let (st_exp, exp_bytes) = h
        .call_raw(
            "POST",
            "/api/exports/xlsx",
            Some(json!({ "filters": { "month": ym } })),
            CallOpts::standard(Some(&coord1)),
        )
        .await;
    assert_eq!(st_exp, StatusCode::OK);
    assert!(!exp_bytes.is_empty());
    assert_eq!(
        must(std::fs::read_dir(&h.tmp_dir), "read tmp_dir").count(),
        0
    );
}

#[tokio::test]
async fn cuj5_version_gate_426_rate_limit_and_session_revocation() {
    let h = TestHarness::new(0);

    // Missing manifest -> /api/health degraded, /api/version 503, and fallback min_supported_version still gates 426
    let (st_h, h_val) = h.call_json("GET", "/api/health", None, None).await;
    assert_eq!(st_h, StatusCode::OK);
    assert_eq!(h_val["status"], "degraded");
    assert_eq!(h_val["manifest_ok"], false);
    let (st_v, v_err) = h.call_json("GET", "/api/version", None, None).await;
    assert_eq!(st_v, StatusCode::SERVICE_UNAVAILABLE);
    assert_eq!(v_err["error_code"], "manifest_unavailable");

    let (st_fb426, _) = h
        .call_raw(
            "POST",
            "/api/auth/login",
            Some(json!({ "username": "boss", "password": "secret" })),
            CallOpts {
                token: None,
                client_version: Some("0.9.9"),
                device_id: Some("PC-TEST-01"),
                peer_ip: Some("127.0.0.1"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_fb426, StatusCode::UPGRADE_REQUIRED);

    // Zero-Touch Device ID: omitting X-PrintWork-Device-Id works seamlessly without manual keys
    let (st_no_did, no_did_bytes) = h
        .call_raw(
            "POST",
            "/api/auth/login",
            Some(json!({ "username": "boss", "password": "secret" })),
            CallOpts {
                token: None,
                client_version: Some("1.0.0-rc.1"),
                device_id: None,
                peer_ip: Some("127.0.0.1"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_no_did, StatusCode::OK);
    let no_did_login: Value = must(serde_json::from_slice(&no_did_bytes), "parse");
    assert!(no_did_login["token"].as_str().is_some());

    // Bound Device ID: session created on PC-XUONG-01 rejects replay from PC-KHAC-02
    let (st_bound, bound_bytes) = h
        .call_raw(
            "POST",
            "/api/auth/login",
            Some(json!({ "username": "in01", "password": "secret" })),
            CallOpts {
                token: None,
                client_version: Some("1.0.0-rc.1"),
                device_id: Some("PC-XUONG-01"),
                peer_ip: Some("127.0.0.1"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_bound, StatusCode::OK);
    let bound_val: Value = must(serde_json::from_slice(&bound_bytes), "parse");
    let bound_tok = must_some(bound_val["token"].as_str(), "bound tok");
    let (st_same_dev, _) = h
        .call_raw(
            "GET",
            "/api/auth/me",
            None,
            CallOpts {
                token: Some(bound_tok),
                client_version: Some("1.0.0-rc.1"),
                device_id: Some("PC-XUONG-01"),
                peer_ip: Some("127.0.0.1"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_same_dev, StatusCode::OK);
    let (st_other_dev, _) = h
        .call_raw(
            "GET",
            "/api/auth/me",
            None,
            CallOpts {
                token: Some(bound_tok),
                client_version: Some("1.0.0-rc.1"),
                device_id: Some("PC-KHAC-02"),
                peer_ip: Some("127.0.0.1"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_other_dev, StatusCode::UNAUTHORIZED);

    // Invalid sAMAccountName rejected cleanly before KDC auth
    let (st_bad_user, _) = h
        .call_json(
            "POST",
            "/api/auth/login",
            None,
            Some(json!({ "username": "bad*user", "password": "secret" })),
        )
        .await;
    assert_eq!(st_bad_user, StatusCode::BAD_REQUEST);

    // Write valid manifest + dummy installer file
    let exe_name = "PrintWork-Setup-1.0.0-x64.exe";
    must(
        std::fs::write(h.updates_dir.join(exe_name), b"MZ_EXE_PAYLOAD"),
        "write exe",
    );
    must(
        std::fs::write(h.updates_dir.join("notes.txt"), b"BAD"),
        "write txt",
    );
    must(
        std::fs::write(h.updates_dir.join("other.exe"), b"OTHER"),
        "write other exe",
    );
    must(
        std::fs::write(
            h.updates_dir.join("release-manifest.json"),
            json!({
                "latest_version": "1.0.0",
                "min_supported_version": "1.0.0",
                "filename": exe_name,
                "sha256": "b".repeat(64),
                "signature": "SIG==",
                "release_notes": "Upgrade required"
            })
            .to_string(),
        ),
        "write manifest",
    );

    // Non-.exe or unlisted installer files rejected by /api/updates/
    let (st_txt, _) = h
        .call_raw(
            "GET",
            "/api/updates/notes.txt",
            None,
            CallOpts::standard(None),
        )
        .await;
    assert_eq!(st_txt, StatusCode::BAD_REQUEST);
    let (st_other, _) = h
        .call_raw(
            "GET",
            "/api/updates/other.exe",
            None,
            CallOpts::standard(None),
        )
        .await;
    assert_eq!(st_other, StatusCode::NOT_FOUND);

    // Old client blocked with 426 on login, EXCEPT /api/updates/{filename} is exempt!
    let (st_426, b_426) = h
        .call_raw(
            "POST",
            "/api/auth/login",
            Some(json!({ "username": "boss", "password": "secret" })),
            CallOpts {
                token: None,
                client_version: Some("0.9.9"),
                device_id: Some("PC-TEST-01"),
                peer_ip: Some("127.0.0.1"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_426, StatusCode::UPGRADE_REQUIRED);
    let v_426: Value = must(serde_json::from_slice(&b_426), "parse");
    assert_eq!(v_426["error_code"], "client_upgrade_required");

    let (st_dl, dl_bytes) = h
        .call_raw(
            "GET",
            &format!("/api/updates/{exe_name}"),
            None,
            CallOpts {
                token: None,
                client_version: Some("0.9.9"),
                device_id: Some("PC-TEST-01"),
                peer_ip: Some("127.0.0.1"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_dl, StatusCode::OK);
    assert_eq!(dl_bytes, b"MZ_EXE_PAYLOAD");

    // 2-tier rate limit: 5 failures for coord1 across distinct IPs locks coord1 globally
    for i in 0..5 {
        let spoof_ip = format!("10.20.30.{}", 10 + i);
        let (st_bad, _) = h
            .call_raw(
                "POST",
                "/api/auth/login",
                Some(json!({ "username": "coord1", "password": "wrong" })),
                CallOpts {
                    token: None,
                    client_version: Some("1.0.0"),
                    device_id: Some("PC-TEST-01"),
                    peer_ip: Some("127.0.0.1"),
                    x_real_ip: Some(&spoof_ip),
                },
            )
            .await;
        assert_eq!(st_bad, StatusCode::UNAUTHORIZED);
    }
    let (st_rl, rl_bytes) = h
        .call_raw(
            "POST",
            "/api/auth/login",
            Some(json!({ "username": "coord1", "password": "secret" })),
            CallOpts {
                token: None,
                client_version: Some("1.0.0"),
                device_id: Some("PC-TEST-01"),
                peer_ip: Some("198.51.100.9"),
                x_real_ip: None,
            },
        )
        .await;
    assert_eq!(st_rl, StatusCode::TOO_MANY_REQUESTS);
    let rl_val: Value = must(serde_json::from_slice(&rl_bytes), "parse");
    assert_eq!(rl_val["error_code"], "auth_rate_limited");

    // Non-loopback peer still allowed for distinct non-locked account coord2 despite X-Real-IP
    let (st_nonloop, _) = h
        .call_raw(
            "POST",
            "/api/auth/login",
            Some(json!({ "username": "coord2", "password": "secret" })),
            CallOpts {
                token: None,
                client_version: Some("1.0.0"),
                device_id: Some("PC-TEST-01"),
                peer_ip: Some("198.51.100.9"),
                x_real_ip: Some("10.20.30.40"),
            },
        )
        .await;
    assert_eq!(st_nonloop, StatusCode::OK);

    // Session revocation (single and revoke-all)
    let boss = h.login("boss").await;
    let in01 = h.login("in01").await;
    let coord2 = h.login("coord2").await;

    let (_, sess_list) = h
        .call_json("GET", "/api/admin/sessions", Some(&boss), None)
        .await;
    let items = must_some(sess_list["items"].as_array(), "sessions");
    let in01_sid = must_some(
        items
            .iter()
            .find(|s| s["username"] == "in01")
            .and_then(|s| s["id"].as_i64()),
        "in01 session id",
    );

    let (st_rev1, _) = h
        .call_json(
            "POST",
            &format!("/api/admin/sessions/{in01_sid}/revoke"),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(st_rev1, StatusCode::OK);
    let (st_rev_use, rev_err) = h.call_json("GET", "/api/auth/me", Some(&in01), None).await;
    assert_eq!(st_rev_use, StatusCode::UNAUTHORIZED);
    assert_eq!(rev_err["error_code"], "session_revoked");

    let (st_rall, _) = h
        .call_json("POST", "/api/admin/sessions/revoke-all", Some(&boss), None)
        .await;
    assert_eq!(st_rall, StatusCode::OK);
    let (st_c2, c2_err) = h
        .call_json("GET", "/api/auth/me", Some(&coord2), None)
        .await;
    assert_eq!(st_c2, StatusCode::UNAUTHORIZED);
    assert_eq!(c2_err["error_code"], "session_revoked");
}

#[tokio::test]
async fn retention_cleanup_startup_dropzone_recovery_and_patch_reassignment_events() {
    let h = TestHarness::new(0);
    let (p1, _p2, m1, _m2) = h.seed_catalogs();
    let boss = h.login("boss").await;
    let coord = h.login("coord1").await;

    // 1. Reassignment event filtering via PATCH performer_username
    let mut rx = h.events.subscribe();
    must(std::fs::write(h.dropzone_dir.join("ev.tif"), b"ev"), "w");
    let (_, draft) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": ["ev.tif"],
                "common": {
                    "customer_name": "EventCo",
                    "performer_username": "in01",
                    "received_date": "2026-11-22",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 1
                }
            })),
        )
        .await;
    let oid = must_some(draft["items"][0]["order"]["id"].as_i64(), "oid");
    let rev = must_some(draft["items"][0]["order"]["revision"].as_i64(), "rev");
    let (_, pub_o) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": rev })),
        )
        .await;
    let rev_p = must_some(pub_o["order"]["revision"].as_i64(), "rev_p");

    // Clear prior events
    while rx.try_recv().is_ok() {}

    let (st_re, _) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev_p,
                "performer_username": "in02",
                "reason_code": "printer_load_balance"
            })),
        )
        .await;
    assert_eq!(st_re, StatusCode::OK);
    let ev = must(rx.try_recv(), "expected OrdersChanged event");
    assert_eq!(ev.event_type, ServerEventType::OrdersChanged);
    assert!(should_deliver(
        &ev,
        1,
        &printwork_server::domain::ActorScope::Operator("in01".to_string())
    ));
    assert!(should_deliver(
        &ev,
        2,
        &printwork_server::domain::ActorScope::Operator("in02".to_string())
    ));

    // 2. Pending dropzone cleanup recovery
    must(
        std::fs::write(h.dropzone_dir.join("orphan.tif"), b"orphan"),
        "w",
    );
    let conn = rusqlite::Connection::open(h._root.path().join("printwork.db"));
    let conn = must(conn, "open raw db");
    must(
        conn.execute(
            "UPDATE orders SET pending_dropzone_cleanup_path = 'orphan.tif' WHERE id = ?1",
            rusqlite::params![oid],
        ),
        "set pending cleanup",
    );
    let cleaned = must(
        run_pending_dropzone_cleanup(&h.db, &h.files).await,
        "run pending cleanup",
    );
    assert_eq!(cleaned, 1);
    assert!(h.dropzone_dir.join("orphan.tif").is_file());

    // 3. file_retention_days = 0 skips cleanup; file_retention_days = 1 recycles old done dropzone orders
    let (st_set0, _) = h
        .call_json(
            "PUT",
            "/api/admin/settings",
            Some(&boss),
            Some(json!({ "file_retention_days": 0 })),
        )
        .await;
    assert_eq!(st_set0, StatusCode::OK);

    // Complete order and backdate the actual transition by 5 days.
    let (_, det_now) = h
        .call_json("GET", &format!("/api/orders/{oid}"), Some(&coord), None)
        .await;
    let rev_cur = must_some(det_now["order"]["revision"].as_i64(), "rev_cur");
    let rel_active =
        must_some(det_now["order"]["file_rel_path"].as_str(), "rel_active").to_string();
    let (_, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/complete"),
            Some(&boss),
            Some(json!({ "expected_revision": rev_cur })),
        )
        .await;
    let old_ts = now_ms() - 5 * 86_400_000;
    must(
        conn.execute(
            "UPDATE orders SET done_at = ?1, updated_at = ?1 WHERE id = ?2",
            rusqlite::params![old_ts, oid],
        ),
        "backdate done_at",
    );
    must(
        conn.execute(
            "UPDATE order_events SET created_at = ?1 WHERE order_id = ?2 AND event_type = 'completed'",
            rusqlite::params![old_ts, oid],
        ),
        "backdate true transition",
    );

    assert_eq!(
        must(
            run_retention_recycle_pass(&h.db, &h.files).await,
            "retention=0"
        ),
        0
    );
    assert!(h.sanxuat_dir.join(&rel_active).is_file());

    let (st_set1, _) = h
        .call_json(
            "PUT",
            "/api/admin/settings",
            Some(&boss),
            Some(json!({ "file_retention_days": 1 })),
        )
        .await;
    assert_eq!(st_set1, StatusCode::OK);
    assert_eq!(
        must(
            run_retention_recycle_pass(&h.db, &h.files).await,
            "retention=1"
        ),
        1
    );
    assert!(!h.sanxuat_dir.join(&rel_active).exists());
    assert_eq!(vn_date_from_ms(now_ms()).len(), 10);
    assert_eq!(NasState::Ready.as_str(), "ready");
}

#[tokio::test]
async fn deployment_guard_preserves_legacy_clients_and_blocks_other_clusters() {
    let h = TestHarness::new(0);
    let (status, health) = h.call_json("GET", "/api/health", None, None).await;
    assert_eq!(status, StatusCode::OK);
    let deployment = must_some(health["deployment_id"].as_str(), "health deployment id");
    assert_eq!(
        must(uuid::Uuid::parse_str(deployment), "health uuid").get_version_num(),
        4
    );

    for (deployment_id, expected_status, code) in [
        ("invalid", StatusCode::BAD_REQUEST, "validation_failed"),
        (
            "9da26466-ca90-44c5-a33b-cc3514dd8751",
            StatusCode::CONFLICT,
            "deployment_mismatch",
        ),
    ] {
        for (method, path, body) in [
            (
                "POST",
                "/api/auth/login",
                Body::from(r#"{"username":"in01","password":"fixture-invalid"}"#),
            ),
            ("GET", "/api/auth/me", Body::empty()),
            ("GET", "/api/events", Body::empty()),
        ] {
            let request = must(
                Request::builder()
                    .method(method)
                    .uri(path)
                    .header(header::CONTENT_TYPE, "application/json")
                    .header("X-PrintWork-Client-Version", "1.0.0")
                    .header("X-PrintWork-Deployment-Id", deployment_id)
                    .body(body),
                "deployment guard request",
            );
            let response = must(h.router.clone().oneshot(request).await, "deploy guard");
            assert_eq!(response.status(), expected_status, "{method} {path}");
            let body = must(response.into_body().collect().await, "deployment response");
            let error: Value = must(serde_json::from_slice(&body.to_bytes()), "deployment error");
            assert_eq!(error["error_code"], code);
        }
    }

    let (status, login) = h
        .call_json(
            "POST",
            "/api/auth/login",
            None,
            Some(json!({ "username": "in01", "password": "secret" })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(login["deployment_id"], deployment);
    let token = must_some(login["token"].as_str(), "login token");
    let request = must(
        Request::builder()
            .uri("/api/auth/me")
            .header(header::AUTHORIZATION, format!("Bearer {token}"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Deployment-Id", deployment)
            .body(Body::empty()),
        "verified deployment request",
    );
    let response = must(
        h.router.clone().oneshot(request).await,
        "verified deployment",
    );
    assert_eq!(response.status(), StatusCode::OK);
    let body = must(response.into_body().collect().await, "session response");
    let session: Value = must(serde_json::from_slice(&body.to_bytes()), "session JSON");
    assert_eq!(session["session_id"], login["session_id"]);
}

#[tokio::test]
async fn sse_connect_sends_server_hello_with_manifest_versions_first() {
    let h = TestHarness::new(0);
    must(
        std::fs::write(
            h.updates_dir.join("release-manifest.json"),
            json!({
                "latest_version": "1.3.0",
                "min_supported_version": "1.0.0",
                "filename": "PrintWork-Portable-1.3.0-x64.zip",
                "sha256": "a".repeat(64),
                "signature": "SIG==",
                "release_notes": "Notes"
            })
            .to_string(),
        ),
        "write manifest",
    );
    let token = h.login("in01").await;
    let request = must(
        Request::builder()
            .uri("/api/events")
            .header(header::AUTHORIZATION, format!("Bearer {token}"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .body(Body::empty()),
        "SSE request",
    );
    let sse = must(h.router.clone().oneshot(request).await, "SSE response");
    assert_eq!(sse.status(), StatusCode::OK);
    let mut body = sse.into_body();
    let mut next_event = async || -> Value {
        let frame = must(must_some(body.frame().await, "SSE frame"), "SSE payload");
        let data = must_some(frame.data_ref(), "SSE data");
        let line = must(std::str::from_utf8(data), "SSE UTF-8");
        let payload = must_some(line.strip_prefix("data: "), "SSE data prefix");
        must(serde_json::from_str(payload.trim()), "SSE JSON")
    };
    let hello = next_event().await;
    assert_eq!(
        hello,
        json!({
            "type": "server.hello",
            "latest_version": "1.3.0",
            "min_supported_version": "1.0.0"
        })
    );
    assert_eq!(next_event().await["type"], "stream_ready");
}

#[tokio::test]
async fn diagnostics_counts_sse_connections_and_requires_manager_role() {
    let h = TestHarness::new(0);
    let manager = h.login("boss").await;
    let operator = h.login("in01").await;
    let url = "/api/admin/diagnostics";
    let (status, _) = h.call_json("GET", url, Some(&operator), None).await;
    assert_eq!(status, StatusCode::FORBIDDEN);

    let request = must(
        Request::builder()
            .uri("/api/events")
            .header(header::AUTHORIZATION, format!("Bearer {operator}"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .body(Body::empty()),
        "SSE request",
    );
    let sse = must(h.router.clone().oneshot(request).await, "SSE response");
    assert_eq!(sse.status(), StatusCode::OK);
    assert_eq!(sse.headers()[header::CONTENT_TYPE], "text/event-stream");
    let (status, diagnostics) = h.call_json("GET", url, Some(&manager), None).await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(diagnostics["active_sse_connections"], 1);
    assert_eq!(diagnostics["active_ws_connections"], 0);
    assert_eq!(diagnostics["thumbs_status"], "not_configured");
    assert_eq!(diagnostics["thumbs_cache_bytes"], Value::Null);
    assert_eq!(diagnostics["nas_state"], "probe_unavailable");
    assert_eq!(diagnostics["nas_last_probe_ms"], Value::Null);

    let mut body = sse.into_body();
    let frame = must_some(body.frame().await, "SSE frame");
    let frame = must(frame, "SSE data frame");
    let line = must_some(frame.data_ref(), "SSE data");
    let line = must(std::str::from_utf8(line), "SSE UTF-8");
    let ready = must_some(line.strip_prefix("data: "), "SSE data prefix");
    let ready: Value = must(serde_json::from_str(ready.trim()), "stream ready JSON");
    assert_eq!(ready["type"], "stream_ready");
    assert_eq!(ready["deployment_id"], diagnostics["deployment_id"]);

    let (status, _) = h
        .call_json("POST", "/api/auth/logout", Some(&operator), None)
        .await;
    assert_eq!(status, StatusCode::OK);
    let frame = must(
        tokio::time::timeout(std::time::Duration::from_secs(1), body.frame()).await,
        "logout notification deadline",
    );
    let frame = must(must_some(frame, "logout SSE frame"), "logout SSE payload");
    let data = must_some(frame.data_ref(), "logout SSE data");
    let line = must(std::str::from_utf8(data), "logout SSE UTF-8");
    let payload = must_some(line.strip_prefix("data: "), "logout SSE data prefix");
    let revoked: Value = must(serde_json::from_str(payload.trim()), "logout event JSON");
    assert_eq!(revoked["type"], "session_revoked");
    assert!(body.frame().await.is_none());
    drop(body);

    let (_, diagnostics) = h.call_json("GET", url, Some(&manager), None).await;
    assert_eq!(diagnostics["active_sse_connections"], 0);
}

async fn read_ws_event(reader: &mut (impl tokio::io::AsyncRead + Unpin)) -> Value {
    use tokio::io::AsyncReadExt;

    let mut header = [0; 2];
    must(reader.read_exact(&mut header).await, "WS text frame header");
    assert_eq!(header[0], 0x81);
    let length = match header[1] {
        0..=125 => usize::from(header[1]),
        126 => usize::from(must(reader.read_u16().await, "WS text frame length")),
        _ => panic!("expected an unmasked WS text frame within 64 KiB"),
    };
    let mut text = vec![0; length];
    must(reader.read_exact(&mut text).await, "WS text frame");
    must(serde_json::from_slice(&text), "WS event JSON")
}

#[tokio::test]
async fn real_tcp_server_health_login_and_dispatch_roundtrip() {
    use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};

    let h = TestHarness::new(0);
    let listener = must(
        tokio::net::TcpListener::bind("127.0.0.1:0").await,
        "bind tcp",
    );
    let addr = must(listener.local_addr(), "local_addr");
    let router = h.router.clone();

    let server_task = tokio::spawn(async move {
        let _ = axum::serve(
            listener,
            router.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .await;
    });

    let mut health_stream = must(tokio::net::TcpStream::connect(addr).await, "connect health");
    must(
        health_stream
            .write_all(b"GET /api/health HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n")
            .await,
        "write health req",
    );
    let mut health_buf = Vec::new();
    must(
        health_stream.read_to_end(&mut health_buf).await,
        "read health resp",
    );
    let health_resp = String::from_utf8_lossy(&health_buf);
    assert!(
        health_resp.starts_with("HTTP/1.1 200"),
        "unexpected health response: {health_resp}"
    );
    assert!(
        health_resp.contains("\"db_ok\":true")
            && health_resp.contains("\"server_version\":\"1.0.0-rc.1\""),
        "unexpected health JSON in response: {health_resp}"
    );

    let login_body = "{\"username\":\"in01\",\"password\":\"secret\"}";
    let login_req = format!(
        "POST /api/auth/login HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nX-PrintWork-Client-Version: 1.0.0\r\nX-PrintWork-Device-Id: pc-rip-01\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
        login_body.len(),
        login_body
    );
    let mut login_stream = must(tokio::net::TcpStream::connect(addr).await, "connect login");
    must(
        login_stream.write_all(login_req.as_bytes()).await,
        "write login req",
    );
    let mut login_buf = Vec::new();
    must(
        login_stream.read_to_end(&mut login_buf).await,
        "read login resp",
    );
    let login_resp = String::from_utf8_lossy(&login_buf);
    assert!(
        login_resp.starts_with("HTTP/1.1 200"),
        "unexpected login response: {login_resp}"
    );
    assert!(
        login_resp.contains("\"token\""),
        "missing token in login response"
    );
    assert!(
        login_resp.contains("\"role_code\":\"operator\""),
        "missing operator role in login response: {login_resp}"
    );

    let (_, body) = must_some(login_resp.split_once("\r\n\r\n"), "HTTP response");
    let login: Value = must(serde_json::from_str(body), "login JSON");
    let token = must_some(login["token"].as_str(), "login token");
    let deployment = must_some(login["deployment_id"].as_str(), "login deployment");
    let coordinator = h.login("coord1").await;
    let (printer, _, material, _) = h.seed_catalogs();
    must(
        std::fs::write(h.dropzone_dir.join("dispatch-fixture.tif"), b"synthetic"),
        "write dispatch fixture",
    );
    let (status, _) = h
        .call_json(
            "POST",
            "/api/dropzone/files",
            Some(&coordinator),
            Some(json!({ "rel_paths": ["dispatch-fixture.tif"] })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    let (status, drafts) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coordinator),
            Some(json!({
                "dropzone_rel_paths": ["dispatch-fixture.tif"],
                "common": {
                    "customer_name": "Dispatch Fixture",
                    "performer_username": "in01",
                    "received_date": "2026-11-26",
                    "printer_id": printer,
                    "material_id": material,
                    "width_mm": 600,
                    "height_mm": 900,
                    "quantity": 1
                }
            })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let order = &drafts["items"][0]["order"];
    let order_id = must_some(order["id"].as_i64(), "fixture order ID");
    let revision = must_some(order["revision"].as_i64(), "fixture revision");

    let websocket_key = websocket_key();
    let ws_request = format!(
        "GET /api/events HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: {websocket_key}\r\nSec-WebSocket-Version: 13\r\nAuthorization: Bearer {token}\r\nX-PrintWork-Device-Id: pc-rip-01\r\nX-PrintWork-Client-Version: 1.0.0\r\nX-PrintWork-Deployment-Id: {deployment}\r\n\r\n"
    );
    let stream = must(tokio::net::TcpStream::connect(addr).await, "connect WS");
    let mut ws = BufReader::new(stream);
    must(
        ws.get_mut().write_all(ws_request.as_bytes()).await,
        "write WS",
    );
    let ready = must(
        tokio::time::timeout(std::time::Duration::from_secs(2), async {
            let mut status = String::new();
            must(ws.read_line(&mut status).await, "WS status line");
            assert!(status.starts_with("HTTP/1.1 101 "), "{status}");
            let mut line = String::new();
            loop {
                line.clear();
                assert!(must(ws.read_line(&mut line).await, "WS header") > 0);
                if line == "\r\n" {
                    break;
                }
            }
            read_ws_event(&mut ws).await
        })
        .await,
        "WS handshake and first frame deadline",
    );
    assert_eq!(ready["type"], "stream_ready");
    assert_eq!(ready["deployment_id"], deployment);
    assert_eq!(h.events.active_connections(), (0, 1));

    let body = json!({ "expected_revision": revision }).to_string();
    let publish_request = format!(
        "POST /api/orders/{order_id}/publish HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nX-PrintWork-Client-Version: 1.0.0\r\nX-PrintWork-Device-Id: PC-TEST-01\r\nX-PrintWork-Deployment-Id: {deployment}\r\nAuthorization: Bearer {coordinator}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len(),
    );
    let publisher = must(
        tokio::net::TcpStream::connect(addr).await,
        "connect publish",
    );
    let mut publisher = BufReader::new(publisher);
    let dispatch_deadline = std::time::Duration::from_secs(5);
    let started = std::time::Instant::now();
    let (published, dispatch) = tokio::join!(
        tokio::time::timeout(std::time::Duration::from_secs(5), async {
            must(
                publisher
                    .get_mut()
                    .write_all(publish_request.as_bytes())
                    .await,
                "write publish",
            );
            let mut status = String::new();
            assert!(
                must(
                    publisher.read_line(&mut status).await,
                    "read publish status"
                ) > 0
            );
            status
        }),
        tokio::time::timeout(dispatch_deadline, async {
            let event = read_ws_event(&mut ws).await;
            (event, started.elapsed())
        }),
    );
    let (dispatch, dispatch_elapsed) = must(dispatch, "operator dispatch deadline");
    assert!(
        dispatch_elapsed <= dispatch_deadline,
        "{dispatch_elapsed:?}"
    );
    assert!(must(published, "publish response deadline").starts_with("HTTP/1.1 200 "));
    assert_eq!(dispatch["type"], "orders_changed");
    assert!(
        dispatch["order_id"].is_null(),
        "operator orders_changed must strip order_id"
    );
    assert!(
        dispatch["target_username"].is_null(),
        "operator orders_changed must strip target_username"
    );
    assert!(
        dispatch["file_version"].is_null(),
        "operator orders_changed must strip file_version"
    );
    eprintln!(
        "fixture_dispatch_ms={:.3}",
        dispatch_elapsed.as_secs_f64() * 1_000.0
    );
    drop(ws);

    server_task.abort();
    let _ = server_task.await;
}

#[tokio::test]
async fn offline_complete_idempotency_and_a3_conflict_guards() {
    let h = TestHarness::new(0);
    let (p1, _p2, m1, _m2) = h.seed_catalogs();
    let coord = h.login("coord1").await;
    let boss = h.login("boss").await;
    let in01 = h.login("in01").await;
    let in02 = h.login("in02").await;

    // Helper closure to create and publish a manual order assigned to in01
    let mut orders: Vec<(i64, i64)> = Vec::new();
    for idx in 1..=7 {
        let (st, created) = h
            .call_json(
                "POST",
                "/api/orders",
                Some(&coord),
                Some(json!({
                    "customer_name": format!("Offline Cust {idx}"),
                    "performer_username": "in01",
                    "performer_display_name": "In 01",
                    "received_date": "2026-11-23",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 2000,
                    "quantity": 1,
                    "file_rel_path": format!("2026/11.2026/off_{idx}.tif"),
                })),
            )
            .await;
        assert_eq!(st, StatusCode::CREATED);
        let oid = must_some(created["order"]["id"].as_i64(), "oid");
        let rev = must_some(created["order"]["revision"].as_i64(), "rev");
        let (pst, pub_res) = h
            .call_json(
                "POST",
                &format!("/api/orders/{oid}/publish"),
                Some(&coord),
                Some(json!({ "expected_revision": rev })),
            )
            .await;
        assert_eq!(pst, StatusCode::OK);
        let pub_rev = must_some(pub_res["order"]["revision"].as_i64(), "pub_rev");
        orders.push((oid, pub_rev));
    }

    // 1. Clean offline complete + replay idempotency
    let (oid1, rev1) = orders[0];
    let (st1, done1) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid1}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev1,
                "client_op_id": "op-clean-1",
                "expected_file_version": 1,
                "client_completed_at_ms": 1_763_890_000_000_i64,
            })),
        )
        .await;
    assert_eq!(st1, StatusCode::OK);
    assert_eq!(done1["order"]["status"], "done");
    let ev_count_1 = must_some(done1["events"].as_array(), "events1").len();

    let (st1_rep, done1_rep) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid1}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev1,
                "client_op_id": "op-clean-1",
                "expected_file_version": 1,
                "client_completed_at_ms": 1_763_890_000_000_i64,
            })),
        )
        .await;
    assert_eq!(st1_rep, StatusCode::OK);
    assert_eq!(done1_rep["order"]["revision"], done1["order"]["revision"]);
    assert_eq!(
        must_some(done1_rep["events"].as_array(), "events1_rep").len(),
        ev_count_1
    );

    // 2. Spec edit by Office while offline -> 409 offline_complete_conflict + idempotent conflict replay
    let (oid2, rev2) = orders[1];
    let (ep_st, _) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid2}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev2,
                "quantity": 10,
                "reason_code": "data_entry_correction",
            })),
        )
        .await;
    assert_eq!(ep_st, StatusCode::OK);
    let (st2, err2) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid2}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev2,
                "client_op_id": "op-spec-drift-2",
                "expected_file_version": 1,
            })),
        )
        .await;
    assert_eq!(st2, StatusCode::CONFLICT);
    assert_eq!(err2["error_code"], "offline_complete_conflict");

    let (_, det2) = h
        .call_json("GET", &format!("/api/orders/{oid2}"), Some(&coord), None)
        .await;
    assert_eq!(det2["order"]["status"], "pending");
    let conflict_evs: Vec<_> = must_some(det2["events"].as_array(), "det2_evs")
        .iter()
        .filter(|e| e["event_type"] == "offline_complete_conflict")
        .collect();
    assert_eq!(conflict_evs.len(), 1);

    // Replaying same conflict client_op_id keeps single event and returns 409
    let (st2_rep, err2_rep) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid2}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev2,
                "client_op_id": "op-spec-drift-2",
                "expected_file_version": 1,
            })),
        )
        .await;
    assert_eq!(st2_rep, StatusCode::CONFLICT);
    assert_eq!(err2_rep["error_code"], "offline_complete_conflict");
    let (_, det2_after) = h
        .call_json("GET", &format!("/api/orders/{oid2}"), Some(&coord), None)
        .await;
    let conflict_evs_after: Vec<_> = must_some(det2_after["events"].as_array(), "det2_after")
        .iter()
        .filter(|e| e["event_type"] == "offline_complete_conflict")
        .collect();
    assert_eq!(conflict_evs_after.len(), 1);

    // 3. File replaced (V1 -> V2) -> 409 offline_complete_conflict
    let (oid3, rev3) = orders[2];
    must(
        std::fs::write(h.dropzone_dir.join("new_v2.tif"), b"v2-bytes"),
        "write dropzone v2",
    );
    let (rf_st, rf_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid3}/replace-file"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev3,
                "dropzone_rel_path": "new_v2.tif",
                "reason_code": "customer_file_updated",
            })),
        )
        .await;
    assert_eq!(rf_st, StatusCode::OK);
    let rf_rev = must_some(rf_res["order"]["revision"].as_i64(), "rf_rev");
    let (st3, err3) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid3}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rf_rev,
                "client_op_id": "op-v1-stale-3",
                "expected_file_version": 1,
            })),
        )
        .await;
    assert_eq!(st3, StatusCode::CONFLICT);
    assert_eq!(err3["error_code"], "offline_complete_conflict");

    // 4. Cancelled while offline -> 409 offline_complete_conflict
    let (oid4, rev4) = orders[3];
    let (cn_st, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid4}/cancel"),
            Some(&boss),
            Some(json!({ "expected_revision": rev4 })),
        )
        .await;
    assert_eq!(cn_st, StatusCode::OK);
    let (st4, err4) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid4}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev4,
                "client_op_id": "op-cancelled-4",
                "expected_file_version": 1,
            })),
        )
        .await;
    assert_eq!(st4, StatusCode::CONFLICT);
    assert_eq!(err4["error_code"], "offline_complete_conflict");

    // 5. Soft-deleted while offline -> 409 offline_complete_conflict (NOT 404)
    let (oid5, rev5) = orders[4];
    let (c5_st, c5_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid5}/cancel"),
            Some(&boss),
            Some(json!({ "expected_revision": rev5 })),
        )
        .await;
    assert_eq!(c5_st, StatusCode::OK);
    let rev5_c = must_some(c5_res["order"]["revision"].as_i64(), "rev5_c");
    let (sd_st, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid5}/soft-delete"),
            Some(&boss),
            Some(json!({ "expected_revision": rev5_c })),
        )
        .await;
    assert_eq!(sd_st, StatusCode::OK);
    let (st5, err5) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid5}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev5,
                "client_op_id": "op-deleted-5",
                "expected_file_version": 1,
            })),
        )
        .await;
    assert_eq!(st5, StatusCode::CONFLICT);
    assert_eq!(err5["error_code"], "offline_complete_conflict");

    // 6. Reassigned operator (in01 -> in02) -> 409 + OrderUrgentAlert routed to Office, in02, and in01
    let (oid6, rev6) = orders[5];
    let (ra_st, _) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid6}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev6,
                "performer_username": "in02",
                "performer_display_name": "In 02",
                "reason_code": "data_entry_correction",
            })),
        )
        .await;
    assert_eq!(ra_st, StatusCode::OK);
    let mut ev_rx = h.events.subscribe();
    let (st6, err6) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid6}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev6,
                "client_op_id": "op-reassigned-6",
                "expected_file_version": 1,
            })),
        )
        .await;
    assert_eq!(st6, StatusCode::CONFLICT);
    assert_eq!(err6["error_code"], "offline_complete_conflict");

    let ev = must(ev_rx.try_recv(), "expected conflict alert event");
    assert_eq!(ev.event_type, ServerEventType::OrderUrgentAlert);
    assert_eq!(ev.alert_kind, Some(AlertKind::OfflineConflict));
    assert_eq!(ev.order_id, Some(oid6));
    assert!(printwork_server::events::should_deliver(
        &ev,
        1,
        &printwork_server::domain::ActorScope::Coordinator("coord1".to_string())
    ));
    assert!(printwork_server::events::should_deliver(
        &ev,
        2,
        &printwork_server::domain::ActorScope::Operator("in01".to_string())
    ));
    assert!(printwork_server::events::should_deliver(
        &ev,
        3,
        &printwork_server::domain::ActorScope::Operator("in02".to_string())
    ));
    let _ = in02;

    // 7. Already done by Boss at V1 -> idempotent 200 OK
    let (oid7, rev7) = orders[6];
    let (bd_st, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid7}/complete"),
            Some(&boss),
            Some(json!({ "expected_revision": rev7 })),
        )
        .await;
    assert_eq!(bd_st, StatusCode::OK);
    let (st7, done7) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid7}/complete"),
            Some(&in01),
            Some(json!({
                "expected_revision": rev7,
                "client_op_id": "op-already-done-7",
                "expected_file_version": 1,
            })),
        )
        .await;
    assert_eq!(st7, StatusCode::OK);
    assert_eq!(done7["order"]["status"], "done");
}

#[tokio::test]
async fn wave2_post_process_ids_embedded_and_delete_draft_v0() {
    let h = TestHarness::new(0);
    let boss = h.login("boss").await;
    let coord = h.login("coord1").await;
    let in01 = h.login("in01").await;

    let seed_sid = h.seed_db_session_id();
    let printer = must(
        h.db.create_printer(
            "TAIMES",
            "Taimes C8",
            3200,
            1,
            "boss",
            seed_sid,
            NetworkZone::OfficeLan,
        ),
        "create printer",
    );
    let material = must(
        h.db.create_material("Hiflex 3.2m", 1, "boss", seed_sid, NetworkZone::OfficeLan),
        "create material",
    );
    must(
        h.db.set_printer_materials(
            printer.id,
            &[material.id],
            "boss",
            seed_sid,
            NetworkZone::OfficeLan,
        ),
        "link printer material",
    );

    let (st_pp1, pp1) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&boss),
            Some(json!({ "name": "Can mang mo", "sort_order": 20 })),
        )
        .await;
    assert_eq!(st_pp1, StatusCode::CREATED);
    let pp1_id = must_some(pp1["id"].as_i64(), "pp1_id");

    let (st_pp2, pp2) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&boss),
            Some(json!({ "name": "Dong khoen", "sort_order": 5 })),
        )
        .await;
    assert_eq!(st_pp2, StatusCode::CREATED);
    let pp2_id = must_some(pp2["id"].as_i64(), "pp2_id");

    // Stage a Dropzone file and create 1 attached draft + 1 empty-pp manual draft
    let dz_rel = "ThietKe01/wave2-draft.tif";
    let dz_file = h.dropzone_dir.join("ThietKe01").join("wave2-draft.tif");
    if let Some(p) = dz_file.parent() {
        must(std::fs::create_dir_all(p), "mkdir dz");
    }
    must(std::fs::write(&dz_file, b"tiff"), "write dz");

    let (st_bd, bd_json) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": [dz_rel],
                "common": {
                    "customer_name": "Wave 2 Draft",
                    "printer_id": printer.id,
                    "material_id": material.id,
                    "post_process_ids": [pp1_id, pp2_id]
                }
            })),
        )
        .await;
    assert_eq!(st_bd, StatusCode::CREATED);
    let d1_id = must_some(bd_json["items"][0]["order"]["id"].as_i64(), "d1_id");
    let d1_rev = must_some(bd_json["items"][0]["order"]["revision"].as_i64(), "d1_rev");
    let d1_code = must_some(bd_json["items"][0]["order"]["code"].as_str(), "d1_code").to_string();

    let (st_m, m_json) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "customer_name": "Manual No PP",
                "printer_id": printer.id,
                "material_id": material.id
            })),
        )
        .await;
    assert_eq!(st_m, StatusCode::CREATED);
    let d2_id = must_some(m_json["order"]["id"].as_i64(), "d2_id");
    let d2_rev = must_some(m_json["order"]["revision"].as_i64(), "d2_rev");

    // Verify GET /api/orders embeds post_process_ids ordered by (sort_order ASC, id ASC)
    let (st_list, list_json) = h.call_json("GET", "/api/orders", Some(&coord), None).await;
    assert_eq!(st_list, StatusCode::OK);
    let items = must_some(list_json["items"].as_array(), "items array");
    let item1 = must_some(items.iter().find(|i| i["id"] == d1_id), "item1 in list");
    assert_eq!(item1["post_process_ids"], json!([pp2_id, pp1_id]));
    let item2 = must_some(items.iter().find(|i| i["id"] == d2_id), "item2 in list");
    assert_eq!(item2["post_process_ids"], json!([]));

    // Error branches for DELETE /api/orders/{id}?expected_revision=N
    let (st_400a, _) = h
        .call_json(
            "DELETE",
            &format!("/api/orders/{d1_id}"),
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(st_400a, StatusCode::BAD_REQUEST);

    let (st_400b, _) = h
        .call_json(
            "DELETE",
            &format!("/api/orders/{d1_id}?expected_revision=0"),
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(st_400b, StatusCode::BAD_REQUEST);

    let (st_403, _) = h
        .call_json(
            "DELETE",
            &format!("/api/orders/{d1_id}?expected_revision={d1_rev}"),
            Some(&in01),
            None,
        )
        .await;
    assert_eq!(st_403, StatusCode::FORBIDDEN);

    let (st_404, _) = h
        .call_json(
            "DELETE",
            "/api/orders/999999?expected_revision=1",
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(st_404, StatusCode::NOT_FOUND);

    let (st_409, _) = h
        .call_json(
            "DELETE",
            &format!("/api/orders/{d1_id}?expected_revision=999"),
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(st_409, StatusCode::CONFLICT);

    // Cancel d2 -> cancelled draft cannot be hard-deleted (422), and after soft-delete returns 404
    let (st_c2, c2_json) = h
        .call_json(
            "POST",
            &format!("/api/orders/{d2_id}/cancel"),
            Some(&boss),
            Some(json!({ "expected_revision": d2_rev })),
        )
        .await;
    assert_eq!(st_c2, StatusCode::OK);
    let d2_rev_c = must_some(c2_json["order"]["revision"].as_i64(), "d2_rev_c");
    let (st_422, err_422) = h
        .call_json(
            "DELETE",
            &format!("/api/orders/{d2_id}?expected_revision={d2_rev_c}"),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(st_422, StatusCode::UNPROCESSABLE_ENTITY);
    assert_eq!(err_422["error_code"], "order_immutable_in_status");

    let (st_sd2, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{d2_id}/soft-delete"),
            Some(&boss),
            Some(json!({ "expected_revision": d2_rev_c })),
        )
        .await;
    assert_eq!(st_sd2, StatusCode::OK);
    let (st_404_sd, _) = h
        .call_json(
            "DELETE",
            &format!("/api/orders/{d2_id}?expected_revision={}", d2_rev_c + 1),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(st_404_sd, StatusCode::NOT_FOUND);

    // Subscribe to events and hard-delete d1
    let mut ev_rx = h.events.subscribe();
    let (st_del, del_bytes) = h
        .call_raw(
            "DELETE",
            &format!("/api/orders/{d1_id}?expected_revision={d1_rev}"),
            None,
            CallOpts::standard(Some(&coord)),
        )
        .await;
    assert_eq!(st_del, StatusCode::OK);
    assert!(del_bytes.is_empty());

    // EventHub emits OrderDeleted to Office only
    let ev = must(ev_rx.try_recv(), "expected OrderDeleted event");
    assert_eq!(ev.event_type, ServerEventType::OrderDeleted);
    assert_eq!(ev.order_id, Some(d1_id));
    assert!(printwork_server::events::should_deliver(
        &ev,
        1,
        &printwork_server::domain::ActorScope::Manager("boss".to_string())
    ));
    assert!(printwork_server::events::should_deliver(
        &ev,
        2,
        &printwork_server::domain::ActorScope::Coordinator("coord1".to_string())
    ));
    assert!(!printwork_server::events::should_deliver(
        &ev,
        3,
        &printwork_server::domain::ActorScope::Operator("in01".to_string())
    ));

    // Order is gone, Dropzone file is ready again, audit log has snapshot_json with reason = None
    let (st_get_gone, _) = h
        .call_json("GET", &format!("/api/orders/{d1_id}"), Some(&boss), None)
        .await;
    assert_eq!(st_get_gone, StatusCode::NOT_FOUND);

    let (st_dz, dz_json) = h
        .call_json("GET", "/api/dropzone/files", Some(&coord), None)
        .await;
    assert_eq!(st_dz, StatusCode::OK);
    let dz_items = must_some(dz_json["items"].as_array(), "dz items");
    let dz_entry = must_some(
        dz_items.iter().find(|i| i["rel_path"] == dz_rel),
        "dz entry restored",
    );
    assert_eq!(dz_entry["state"], "ready");

    let audits = must(h.db.list_deletion_audit_logs(), "list_deletion_audit_logs");
    assert_eq!(audits.len(), 1);
    assert_eq!(audits[0].order_id, d1_id);
    assert_eq!(audits[0].order_code, d1_code);
    assert!(audits[0].reason.is_none());
    let snap: printwork_server::db::OrderDetailRecord = must(
        serde_json::from_str(&audits[0].snapshot_json),
        "parse snapshot_json",
    );
    assert_eq!(snap.order.id, d1_id);
    assert_eq!(snap.post_process_ids, vec![pp2_id, pp1_id]);

    // order_sequences is preserved (next created order does NOT reuse d1_code)
    let (st_next, next_json) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({ "customer_name": "After Hard Delete" })),
        )
        .await;
    assert_eq!(st_next, StatusCode::CREATED);
    assert_ne!(next_json["order"]["code"], d1_code);
}

struct MockThumbWorker {
    available: std::sync::atomic::AtomicBool,
    jpeg_bytes: Vec<u8>,
}

impl printwork_server::thumbs::ThumbnailWorkerClient for MockThumbWorker {
    fn decode<'a>(
        &'a self,
        req: printwork_server::thumbs::ThumbnailWorkerRequest,
        _cancel: tokio::sync::watch::Receiver<bool>,
    ) -> Pin<
        Box<
            dyn Future<Output = Result<Vec<u8>, printwork_server::thumbs::ThumbnailWorkerError>>
                + Send
                + 'a,
        >,
    > {
        Box::pin(async move {
            tokio::time::sleep(std::time::Duration::from_millis(25)).await;
            if !self.available.load(std::sync::atomic::Ordering::Relaxed) {
                return Err(printwork_server::thumbs::ThumbnailWorkerError::Unavailable(
                    "mock worker stopped".into(),
                ));
            }
            if req.rel_path.ends_with(".cdr") {
                return Err(
                    printwork_server::thumbs::ThumbnailWorkerError::UnsupportedFormat(
                        "unsupported format".into(),
                    ),
                );
            }
            if req.rel_path.contains("corrupt") {
                return Err(
                    printwork_server::thumbs::ThumbnailWorkerError::DecodeFailed(
                        "corrupt input".into(),
                    ),
                );
            }
            Ok(self.jpeg_bytes.clone())
        })
    }

    fn probe_available<'a>(&'a self) -> Pin<Box<dyn Future<Output = bool> + Send + 'a>> {
        Box::pin(async move { self.available.load(std::sync::atomic::Ordering::Relaxed) })
    }
}

#[tokio::test]
async fn wave3_thumbnails_routes_cache_eviction_and_batch_100_limit() {
    let valid_jpeg = vec![
        0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x64, 0x00, 0x64, 0x03, 0x01, 0xFF, 0xD9,
    ];
    let root = must(tempfile::tempdir(), "tempdir");
    let dropzone_dir = root.path().join("dropzone");
    let sanxuat_dir = root.path().join("sanxuat");
    let updates_dir = root.path().join("updates");
    let tmp_dir = root.path().join("tmp");
    let cache_dir = root.path().join("thumbs_cache");
    for d in [
        &dropzone_dir,
        &sanxuat_dir,
        &updates_dir,
        &tmp_dir,
        &cache_dir,
    ] {
        must(std::fs::create_dir_all(d), "mkdir");
    }

    let db = must(Db::open(&root.path().join("pw.db")), "open db");
    let backend = Arc::new(LocalTestFileBackend::new(
        dropzone_dir.clone(),
        sanxuat_dir.clone(),
    ));
    let files = Arc::new(FileService::new(backend.clone(), dropzone_dir.clone(), 0));
    let worker = Arc::new(MockThumbWorker {
        available: std::sync::atomic::AtomicBool::new(true),
        jpeg_bytes: valid_jpeg.clone(),
    });
    let thumbs = printwork_server::thumbs::ThumbnailService::with_worker(
        cache_dir.clone(),
        4 * 1024 * 1024,
        worker.clone(),
    );
    let nas_probe = Arc::new(NasProbeState::new());
    let events = EventHub::new();

    let role_mapping_path = root.path().join("role-mapping.json");
    must(
        std::fs::write(
            &role_mapping_path,
            mapping_json_from_pairs(standard_role_mapping_pairs()),
        ),
        "write thumb role-mapping.json",
    );
    let state = AppState {
        db: db.clone(),
        files: files.clone(),
        nas_probe: nas_probe.clone(),
        events: events.clone(),
        ad_auth: Arc::new(MockAdAuth::default_users()),
        rate_limiter: Arc::new(LoginRateLimiter::new()),
        updates_dir: updates_dir.clone(),
        tmp_dir: tmp_dir.clone(),
        dropzone_dir: dropzone_dir.clone(),
        sanxuat_dir: sanxuat_dir.clone(),
        thumbs: thumbs.clone(),
        fallback_min_supported_version: "1.0.0-rc.1".to_string(),
        server_version: "1.0.0-rc.1".to_string(),
        deployment_id: uuid::Uuid::from_u128(1),
        ad_ldap_configured: false,
        ad_realm: "FIXTURE.LOCAL".to_string(),
        trusted_proxy_ips: Arc::new(vec![IpAddr::V4(Ipv4Addr::LOCALHOST)]),
        role_mapping: SharedRoleMappingStore::new(RoleMappingStore::load(&role_mapping_path)),
        role_mapping_path: role_mapping_path.clone(),
        role_mapping_fs: Arc::new(StdRoleMappingFs),
        role_mapping_write_lock: Arc::new(tokio::sync::Mutex::new(())),
        test_hooks: None,
    };
    let router = build_router(state.clone(), NetworkZone::WorkshopLan, None);

    let h = TestHarness {
        _root: root,
        dropzone_dir: dropzone_dir.clone(),
        sanxuat_dir: sanxuat_dir.clone(),
        updates_dir,
        tmp_dir,
        role_mapping_path,
        db,
        backend,
        files,
        nas_probe,
        workshop_probe: Arc::new(MockWorkshopProbe::new()),
        events,
        deployment_id: uuid::Uuid::from_u128(1),
        state,
        router,
    };

    let coord = h.login("coord1").await;
    let op1 = h.login("in01").await;

    async fn get_with_headers(
        router: &Router,
        uri: &str,
        tok: &str,
    ) -> (StatusCode, axum::http::HeaderMap, Vec<u8>) {
        let req = must(
            Request::builder()
                .method("GET")
                .uri(uri)
                .header(header::AUTHORIZATION, format!("Bearer {tok}"))
                .header("X-PrintWork-Client-Version", "1.0.0-rc.1")
                .body(Body::empty()),
            "build get req",
        );
        let resp = must(router.clone().oneshot(req).await, "oneshot");
        let st = resp.status();
        let hdr = resp.headers().clone();
        let bytes = must(resp.into_body().collect().await, "collect")
            .to_bytes()
            .to_vec();
        (st, hdr, bytes)
    }

    // 101 dropzone batch items must be rejected with 400 BEFORE any file I/O
    let over_101: Vec<String> = (1..=101).map(|i| format!("missing_{i}.tif")).collect();
    let (st_101, j_101) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({ "dropzone_rel_paths": over_101 })),
        )
        .await;
    assert_eq!(st_101, StatusCode::BAD_REQUEST);
    assert_eq!(j_101["error_code"], "validation_failed");

    // Create 100 valid staged dropzone files and batch-draft them in 1 request
    let mut paths_100 = Vec::with_capacity(100);
    for i in 1..=100 {
        let rel = format!("b_{i:03}.tif");
        must(
            std::fs::write(dropzone_dir.join(&rel), format!("tif-{i}")),
            "write b",
        );
        paths_100.push(rel);
    }
    let (st_stage, _) = h
        .call_json(
            "POST",
            "/api/dropzone/files",
            Some(&coord),
            Some(json!({ "rel_paths": paths_100 })),
        )
        .await;
    assert_eq!(st_stage, StatusCode::OK);
    let (st_100, j_100) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({ "dropzone_rel_paths": paths_100 })),
        )
        .await;
    assert_eq!(st_100, StatusCode::CREATED);
    assert_eq!(
        must_some(j_100["items"].as_array(), "100 drafts").len(),
        100
    );

    // Stage and test Dropzone thumbnail: 202 -> 200 -> 304 -> 409 on change -> 403 for operator
    let dz_rel = "sample_thumb.tif";
    must(
        std::fs::write(dropzone_dir.join(dz_rel), b"tif-v1"),
        "write dz",
    );
    let _ = h
        .call_json(
            "POST",
            "/api/dropzone/files",
            Some(&coord),
            Some(json!({ "rel_paths": [dz_rel] })),
        )
        .await;
    let (st_dz, dz_json) = h
        .call_json("GET", "/api/dropzone/files", Some(&coord), None)
        .await;
    assert_eq!(st_dz, StatusCode::OK);
    let thumb_key = must_some(
        dz_json["items"]
            .as_array()
            .and_then(|arr| arr.iter().find(|i| i["rel_path"] == dz_rel))
            .and_then(|i| i["thumb_key"].as_str()),
        "dz thumb_key",
    )
    .to_string();

    // Operator forbidden on dropzone thumbnail
    let (st_op_dz, _, _) = get_with_headers(
        &h.router,
        &format!("/api/dropzone/files/thumbnail?rel_path={dz_rel}&v={thumb_key}"),
        &op1,
    )
    .await;
    assert_eq!(st_op_dz, StatusCode::FORBIDDEN);

    // First fetch -> 202 Accepted with Retry-After
    let (st_202, hdr_202, _) = get_with_headers(
        &h.router,
        &format!("/api/dropzone/files/thumbnail?rel_path={dz_rel}&v={thumb_key}"),
        &coord,
    )
    .await;
    assert_eq!(st_202, StatusCode::ACCEPTED);
    assert!(hdr_202.get("retry-after").is_some());

    // Poll until 200 image/jpeg
    let mut got_200 = false;
    for _ in 0..20 {
        tokio::time::sleep(std::time::Duration::from_millis(20)).await;
        let (st, hdr, body) = get_with_headers(
            &h.router,
            &format!("/api/dropzone/files/thumbnail?rel_path={dz_rel}&v={thumb_key}"),
            &coord,
        )
        .await;
        if st == StatusCode::OK {
            assert_eq!(
                hdr.get("content-type").and_then(|v| v.to_str().ok()),
                Some("image/jpeg")
            );
            assert_eq!(
                hdr.get("cache-control").and_then(|v| v.to_str().ok()),
                Some("private, no-cache")
            );
            assert_eq!(body, valid_jpeg);
            got_200 = true;
            break;
        }
    }
    assert!(got_200, "expected 200 image/jpeg");

    // If-None-Match -> 304 Not Modified
    let req_304 = must(
        Request::builder()
            .method("GET")
            .uri(format!(
                "/api/dropzone/files/thumbnail?rel_path={dz_rel}&v={thumb_key}"
            ))
            .header("authorization", format!("Bearer {coord}"))
            .header("X-PrintWork-Client-Version", "1.0.0-rc.1")
            .header("if-none-match", format!("\"{thumb_key}\""))
            .body(Body::empty()),
        "req_304",
    );
    let resp_304 = must(h.router.clone().oneshot(req_304).await, "304");
    assert_eq!(resp_304.status(), StatusCode::NOT_MODIFIED);

    // Mutate file -> 409 thumbnail_key_changed
    must(
        std::fs::write(dropzone_dir.join(dz_rel), b"tif-v2-longer"),
        "mutate dz",
    );
    let (st_409, _, body_409) = get_with_headers(
        &h.router,
        &format!("/api/dropzone/files/thumbnail?rel_path={dz_rel}&v={thumb_key}"),
        &coord,
    )
    .await;
    assert_eq!(st_409, StatusCode::CONFLICT);
    let err_409: serde_json::Value = must(serde_json::from_slice(&body_409), "409 json");
    assert_eq!(err_409["error_code"], "thumbnail_key_changed");

    // Manual order + Delete draft evicts ord_<id>_* while preserving dz_*
    let (st_m, j_m) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({ "customer_name": "Manual Thumb" })),
        )
        .await;
    assert_eq!(st_m, StatusCode::CREATED);
    let m_id = must_some(j_m["order"]["id"].as_i64(), "m_id");
    let ord_cache_file = cache_dir.join(format!("ord_{m_id}_v0_1234567890abcdef.jpg"));
    must(
        std::fs::write(&ord_cache_file, &valid_jpeg),
        "seed ord cache",
    );
    assert!(cache_dir.join(&thumb_key).exists());
    let (st_del, _) = h
        .call_raw(
            "DELETE",
            &format!("/api/orders/{m_id}?expected_revision=1"),
            None,
            CallOpts::standard(Some(&coord)),
        )
        .await;
    assert_eq!(st_del, StatusCode::OK);
    assert!(
        !ord_cache_file.exists(),
        "ord_* must be evicted on draft delete"
    );
    assert!(
        cache_dir.join(&thumb_key).exists(),
        "dz_* must be preserved on draft delete"
    );

    // Worker stopped -> 503 thumbnail_unavailable with Retry-After: 30, while order creation still works
    worker
        .available
        .store(false, std::sync::atomic::Ordering::Relaxed);
    let (_, dz2) = h
        .call_json("GET", "/api/dropzone/files", Some(&coord), None)
        .await;
    let key2 = must_some(
        dz2["items"]
            .as_array()
            .and_then(|arr| arr.iter().find(|i| i["rel_path"] == dz_rel))
            .and_then(|i| i["thumb_key"].as_str()),
        "dz2 key",
    )
    .to_string();
    let (st_503, hdr_503, body_503) = get_with_headers(
        &h.router,
        &format!("/api/dropzone/files/thumbnail?rel_path={dz_rel}&v={key2}"),
        &coord,
    )
    .await;
    assert_eq!(st_503, StatusCode::SERVICE_UNAVAILABLE);
    assert_eq!(
        hdr_503.get("retry-after").and_then(|v| v.to_str().ok()),
        Some("30")
    );
    let err_503: serde_json::Value = must(serde_json::from_slice(&body_503), "503 json");
    assert_eq!(err_503["error_code"], "thumbnail_unavailable");

    let (st_order_ok, _) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({ "customer_name": "Works While Thumbs Stopped" })),
        )
        .await;
    assert_eq!(st_order_ok, StatusCode::CREATED);
}

#[tokio::test]
async fn wave5_deployment_identity_batch_apis_and_alert_catchup() {
    let h = TestHarness::new(0);
    let (p1, p2, m1, m2) = h.seed_catalogs();
    let seed_sid = h.seed_db_session_id();
    let pp1 = must(
        h.db.create_post_process("Can mang", 1, "boss", seed_sid, NetworkZone::OfficeLan),
        "pp1",
    );
    let pp2 = must(
        h.db.create_post_process(
            "Cat thanh pham",
            2,
            "boss",
            seed_sid,
            NetworkZone::OfficeLan,
        ),
        "pp2",
    );
    let boss = h.login("boss").await;
    let coord = h.login("coord1").await;
    let in01 = h.login("in01").await;
    let in02 = h.login("in02").await;
    let dep = h.deployment_id.to_string();

    // 1. Db::open_with_deployment rejects mismatched deployment_identity on existing DB
    let mismatched_dep = uuid::Uuid::new_v4();
    let mismatch_open =
        Db::open_with_deployment(&h._root.path().join("printwork.db"), mismatched_dep);
    assert!(mismatch_open.is_err());

    // 2. X-PrintWork-Deployment-Id missing -> 400; mismatch -> 409 deployment_mismatch
    let (st_missing_hdr, _) = h
        .call_batch(
            "POST",
            "/api/orders/batch/publish",
            &coord,
            None,
            json!({ "items": [{ "id": 1, "expected_revision": 1 }] }),
        )
        .await;
    assert_eq!(st_missing_hdr, StatusCode::BAD_REQUEST);

    let (st_bad_hdr, bad_hdr_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/publish",
            &coord,
            Some(&mismatched_dep.to_string()),
            json!({ "items": [{ "id": 1, "expected_revision": 1 }] }),
        )
        .await;
    assert_eq!(st_bad_hdr, StatusCode::CONFLICT);
    assert_eq!(bad_hdr_json["error_code"], "deployment_mismatch");

    // 3. Stage 2 Dropzone files + 1 Manual file, create drafts
    let dz1 = "2026/b1.tif";
    let dz2 = "2026/b2.tif";
    let manual_rel = "CustomFolder/manual_b3.tif";
    must(
        std::fs::create_dir_all(h.dropzone_dir.join("2026")),
        "mkdir dz",
    );
    must(
        std::fs::create_dir_all(h.sanxuat_dir.join("CustomFolder")),
        "mkdir manual",
    );
    must(
        std::fs::write(h.dropzone_dir.join(dz1), b"DZ1"),
        "write dz1",
    );
    must(
        std::fs::write(h.dropzone_dir.join(dz2), b"DZ2"),
        "write dz2",
    );
    must(
        std::fs::write(h.sanxuat_dir.join(manual_rel), b"MANUAL3"),
        "write manual",
    );
    let (st_stage, _) = h
        .call_json(
            "POST",
            "/api/dropzone/files",
            Some(&coord),
            Some(json!({ "rel_paths": [dz1, dz2] })),
        )
        .await;
    assert_eq!(st_stage, StatusCode::OK);

    let (st_bd, bd_json) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": [dz1, dz2],
                "common": {
                    "customer_name": "Khach Batch",
                    "performer_username": "in01",
                    "received_date": "2026-11-27",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 2
                }
            })),
        )
        .await;
    assert_eq!(st_bd, StatusCode::CREATED);
    let o1_id = must_some(bd_json["items"][0]["order"]["id"].as_i64(), "o1_id");
    let o1_rev = must_some(bd_json["items"][0]["order"]["revision"].as_i64(), "o1_rev");
    let o2_id = must_some(bd_json["items"][1]["order"]["id"].as_i64(), "o2_id");
    let o2_rev = must_some(bd_json["items"][1]["order"]["revision"].as_i64(), "o2_rev");

    let (st_m, m_json) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "customer_name": "Khach Manual",
                "performer_username": "in01",
                "received_date": "2026-11-27",
                "printer_id": p1,
                "material_id": m1,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1,
                "file_rel_path": manual_rel
            })),
        )
        .await;
    assert_eq!(st_m, StatusCode::CREATED);
    let o3_id = must_some(m_json["order"]["id"].as_i64(), "o3_id");
    let o3_rev = must_some(m_json["order"]["revision"].as_i64(), "o3_rev");

    // Create 1 incomplete draft to test partial failure on batch/publish
    let (st_inc, inc_json) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({ "customer_name": "Incomplete Draft" })),
        )
        .await;
    assert_eq!(st_inc, StatusCode::CREATED);
    let o_inc_id = must_some(inc_json["order"]["id"].as_i64(), "o_inc_id");
    let o_inc_rev = must_some(inc_json["order"]["revision"].as_i64(), "o_inc_rev");

    // 4. batch/publish (3 succeed, 1 incomplete fails)
    let (st_pub, pub_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/publish",
            &coord,
            Some(&dep),
            json!({
                "items": [
                    { "id": o1_id, "expected_revision": o1_rev },
                    { "id": o2_id, "expected_revision": o2_rev },
                    { "id": o3_id, "expected_revision": o3_rev },
                    { "id": o_inc_id, "expected_revision": o_inc_rev }
                ]
            }),
        )
        .await;
    assert_eq!(st_pub, StatusCode::OK);
    assert_eq!(pub_json["succeeded"].as_array().map(|a| a.len()), Some(3));
    assert_eq!(pub_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(pub_json["failed"][0]["id"], o_inc_id);
    assert_eq!(pub_json["failed"][0]["error_code"], "validation_failed");
    let o1_rev = must_some(pub_json["succeeded"][0]["revision"].as_i64(), "o1 pub rev");
    let o2_rev = must_some(pub_json["succeeded"][1]["revision"].as_i64(), "o2 pub rev");
    let o3_rev = must_some(pub_json["succeeded"][2]["revision"].as_i64(), "o3 pub rev");

    // 5. batch/duplicate with durable receipt replay and 409 batch_payload_mismatch
    let batch_op_id = uuid::Uuid::new_v4().to_string();
    let op_dup1 = uuid::Uuid::new_v4().to_string();
    let op_dup2 = uuid::Uuid::new_v4().to_string();
    let dup_payload = json!({
        "batch_op_id": batch_op_id,
        "received_date": "2026-11-28",
        "items": [
            { "id": o1_id, "expected_revision": o1_rev, "client_op_id": op_dup1 },
            { "id": o_inc_id, "expected_revision": 999, "client_op_id": op_dup2 }
        ]
    });
    let (st_dup1, dup1_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/duplicate",
            &coord,
            Some(&dep),
            dup_payload.clone(),
        )
        .await;
    assert_eq!(st_dup1, StatusCode::OK);
    assert_eq!(dup1_json["succeeded"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(dup1_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(dup1_json["failed"][0]["error_code"], "revision_conflict");
    let dup_new_id = must_some(dup1_json["succeeded"][0]["id"].as_i64(), "dup_new_id");
    let dup_new_rev = must_some(
        dup1_json["succeeded"][0]["revision"].as_i64(),
        "dup_new_rev",
    );

    // Replay same batch_op_id + same payload -> exact same response
    let (st_dup_replay, dup_replay_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/duplicate",
            &coord,
            Some(&dep),
            dup_payload,
        )
        .await;
    assert_eq!(st_dup_replay, StatusCode::OK);
    assert_eq!(dup_replay_json, dup1_json);

    // Mutated payload with same batch_op_id -> 409 batch_payload_mismatch
    let (st_dup_mismatch, dup_mismatch_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/duplicate",
            &coord,
            Some(&dep),
            json!({
                "batch_op_id": batch_op_id,
                "received_date": "2026-11-29",
                "items": [
                    { "id": o1_id, "expected_revision": o1_rev, "client_op_id": op_dup1 }
                ]
            }),
        )
        .await;
    assert_eq!(st_dup_mismatch, StatusCode::CONFLICT);
    assert_eq!(dup_mismatch_json["error_code"], "batch_payload_mismatch");

    // 6. batch/patch-fields: draft_only rejects published order, succeeds on drafts, and supports modes
    let (st_pf_draft, pf_draft_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/patch-fields",
            &coord,
            Some(&dep),
            json!({
                "items": [
                    { "id": dup_new_id, "expected_revision": dup_new_rev },
                    { "id": o1_id, "expected_revision": o1_rev }
                ],
                "draft_only": true,
                "customer_name": "Khach Da Sua",
                "material_id": m2,
                "post_process_ids": [pp1.id],
                "post_process_mode": "replace",
                "notes": "Ghi chu 1",
                "notes_mode": "replace"
            }),
        )
        .await;
    assert_eq!(st_pf_draft, StatusCode::OK);
    assert_eq!(
        pf_draft_json["succeeded"].as_array().map(|a| a.len()),
        Some(1)
    );
    assert_eq!(pf_draft_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(
        pf_draft_json["failed"][0]["error_code"],
        "order_immutable_in_status"
    );
    let dup_new_rev = must_some(
        pf_draft_json["succeeded"][0]["revision"].as_i64(),
        "dup rev2",
    );

    // Add post_process & append notes on draft
    let (st_pf_add, pf_add_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/patch-fields",
            &coord,
            Some(&dep),
            json!({
                "items": [{ "id": dup_new_id, "expected_revision": dup_new_rev }],
                "post_process_ids": [pp2.id],
                "post_process_mode": "add",
                "notes": "Ghi chu 2",
                "notes_mode": "append"
            }),
        )
        .await;
    assert_eq!(st_pf_add, StatusCode::OK);
    let dup_new_rev = must_some(pf_add_json["succeeded"][0]["revision"].as_i64(), "dup rev3");
    let (_, dup_detail) = h
        .call_json(
            "GET",
            &format!("/api/orders/{dup_new_id}"),
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(dup_detail["post_process_ids"], json!([pp1.id, pp2.id]));
    assert_eq!(dup_detail["order"]["notes"], "Ghi chu 1\nGhi chu 2");

    // 7. batch/change-printer: compatible material on p2 works for dup_new_id (which has m2)
    // and fails material_incompatible on o1_id (which has m1)
    let (st_cp, cp_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/change-printer",
            &coord,
            Some(&dep),
            json!({
                "printer_id": p2,
                "reason_code": "printer_maintenance_switch",
                "items": [
                    { "id": dup_new_id, "expected_revision": dup_new_rev },
                    { "id": o1_id, "expected_revision": o1_rev }
                ]
            }),
        )
        .await;
    assert_eq!(st_cp, StatusCode::OK);
    assert_eq!(cp_json["succeeded"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(cp_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(cp_json["failed"][0]["error_code"], "material_incompatible");
    let dup_new_rev = must_some(cp_json["succeeded"][0]["revision"].as_i64(), "dup rev4");

    // 8. batch/complete: online, Manual generation mismatch, offline idempotency + 409 batch_payload_mismatch + offline_complete_conflict
    let manual_gen = must_some(
        printwork_server::thumbs::inspect_source_generation(&h.sanxuat_dir, manual_rel)
            .ok()
            .flatten(),
        "manual_gen",
    );
    let (list_status, listed) = h.call_json("GET", "/api/orders", Some(&in01), None).await;
    assert_eq!(list_status, StatusCode::OK);
    let items = must_some(listed["items"].as_array(), "listed batch orders");
    let manual = must_some(
        items.iter().find(|item| item["id"] == o3_id),
        "Manual order",
    );
    assert_eq!(manual["file_generation"], manual_gen);
    let dropzone = must_some(
        items.iter().find(|item| item["id"] == o1_id),
        "Dropzone order",
    );
    assert!(dropzone.get("file_generation").is_none());
    let (detail_status, detail) = h
        .call_json("GET", &format!("/api/orders/{o3_id}"), Some(&in01), None)
        .await;
    assert_eq!(detail_status, StatusCode::OK);
    assert_eq!(detail["file_generation"], manual_gen);
    let op_c1 = uuid::Uuid::new_v4().to_string();
    let op_c3_bad = uuid::Uuid::new_v4().to_string();
    let (st_comp, comp_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/complete",
            &in01,
            Some(&dep),
            json!({
                "items": [
                    {
                        "id": o1_id,
                        "expected_revision": o1_rev,
                        "expected_file_version": 1,
                        "client_op_id": op_c1,
                        "client_completed_at_ms": now_ms()
                    },
                    {
                        "id": o3_id,
                        "expected_revision": o3_rev,
                        "expected_file_version": 1,
                        "expected_file_generation": "wrong-gen",
                        "client_op_id": op_c3_bad,
                        "client_completed_at_ms": now_ms()
                    }
                ]
            }),
        )
        .await;
    assert_eq!(st_comp, StatusCode::OK);
    assert_eq!(comp_json["succeeded"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(comp_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(
        comp_json["failed"][0]["error_code"],
        "offline_complete_conflict"
    );

    // Re-send op_c1 with mismatched expected_revision -> 409 batch_payload_mismatch
    let (st_comp_mismatch, comp_mismatch_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/complete",
            &in01,
            Some(&dep),
            json!({
                "items": [
                    {
                        "id": o1_id,
                        "expected_revision": o1_rev + 99,
                        "expected_file_version": 1,
                        "client_op_id": op_c1,
                        "client_completed_at_ms": now_ms()
                    },
                    {
                        "id": o3_id,
                        "expected_revision": o3_rev,
                        "expected_file_version": 1,
                        "expected_file_generation": manual_gen
                    }
                ]
            }),
        )
        .await;
    assert_eq!(st_comp_mismatch, StatusCode::OK);
    assert_eq!(
        comp_mismatch_json["succeeded"].as_array().map(|a| a.len()),
        Some(1)
    );
    assert_eq!(
        comp_mismatch_json["failed"].as_array().map(|a| a.len()),
        Some(1)
    );
    assert_eq!(
        comp_mismatch_json["failed"][0]["error_code"],
        "batch_payload_mismatch"
    );
    let o1_rev = must_some(
        comp_json["succeeded"][0]["revision"].as_i64(),
        "o1 done rev",
    );
    let o3_rev = must_some(
        comp_mismatch_json["succeeded"][0]["revision"].as_i64(),
        "o3 done rev",
    );

    // Operator in02 cannot complete o2_id (assigned to in01) online -> 403 forbidden_role
    let (st_other_op, other_op_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/complete",
            &in02,
            Some(&dep),
            json!({
                "items": [{ "id": o2_id, "expected_revision": o2_rev, "expected_file_version": 1 }]
            }),
        )
        .await;
    assert_eq!(st_other_op, StatusCode::OK);
    assert_eq!(other_op_json["failed"][0]["error_code"], "forbidden_role");

    // 9. batch/reopen: o1_id succeeds, o2_id (still pending) fails
    let (st_reopen, reopen_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/reopen",
            &coord,
            Some(&dep),
            json!({
                "reason_code": "print_defect_reprint",
                "items": [
                    { "id": o1_id, "expected_revision": o1_rev },
                    { "id": o2_id, "expected_revision": o2_rev }
                ]
            }),
        )
        .await;
    assert_eq!(st_reopen, StatusCode::OK);
    assert_eq!(
        reopen_json["succeeded"].as_array().map(|a| a.len()),
        Some(1)
    );
    assert_eq!(reopen_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(
        reopen_json["failed"][0]["error_code"],
        "order_immutable_in_status"
    );
    let o1_rev = must_some(
        reopen_json["succeeded"][0]["revision"].as_i64(),
        "o1 reopen rev",
    );

    // 10. batch/cancel: Dropzone file moved to #recycle via pending_recycle_paths, Manual file preserved
    let (st_cancel, cancel_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/cancel",
            &coord,
            Some(&dep),
            json!({
                "reason_code": "customer_cancelled",
                "items": [
                    { "id": o1_id, "expected_revision": o1_rev },
                    { "id": o3_id, "expected_revision": o3_rev }
                ]
            }),
        )
        .await;
    assert_eq!(st_cancel, StatusCode::OK);
    assert_eq!(
        cancel_json["succeeded"].as_array().map(|a| a.len()),
        Some(2)
    );
    assert!(
        h.sanxuat_dir.join(manual_rel).exists(),
        "Manual file must never be recycled on batch/cancel"
    );
    let o1_rev = must_some(
        cancel_json["succeeded"][0]["revision"].as_i64(),
        "o1 cancel rev",
    );

    // 11. batch/soft-delete: o1_id (cancelled) succeeds, o2_id (pending) fails
    let (st_sdel, sdel_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/soft-delete",
            &coord,
            Some(&dep),
            json!({
                "reason_code": "customer_cancelled",
                "items": [
                    { "id": o1_id, "expected_revision": o1_rev },
                    { "id": o2_id, "expected_revision": o2_rev }
                ]
            }),
        )
        .await;
    assert_eq!(st_sdel, StatusCode::OK);
    assert_eq!(sdel_json["succeeded"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(sdel_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(
        sdel_json["failed"][0]["error_code"],
        "order_immutable_in_status"
    );

    // 12. batch/delete-drafts: dup_new_id succeeds, o2_id (published) fails
    let (st_dd, dd_json) = h
        .call_batch(
            "POST",
            "/api/orders/batch/delete-drafts",
            &coord,
            Some(&dep),
            json!({
                "items": [
                    { "id": dup_new_id, "expected_revision": dup_new_rev },
                    { "id": o2_id, "expected_revision": o2_rev }
                ]
            }),
        )
        .await;
    assert_eq!(st_dd, StatusCode::OK);
    assert_eq!(dd_json["succeeded"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(dd_json["failed"].as_array().map(|a| a.len()), Some(1));
    assert_eq!(
        dd_json["failed"][0]["error_code"],
        "order_immutable_in_status"
    );

    // 13. GET /api/orders alert catch-up: Manager sees OfflineConflict + Reopened + Cancelled (on non-deleted),
    // Operator in01 never sees OfflineConflict
    let latest_ev = must(h.db.latest_order_event_id(), "latest_ev");
    let (st_mgr_cu, mgr_cu) = h
        .call_json(
            "GET",
            &format!("/api/orders?alert_after_event_id=0&alert_through_event_id={latest_ev}"),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(st_mgr_cu, StatusCode::OK);
    let mgr_alerts = must_some(mgr_cu["alert_events"].as_array(), "mgr alert_events");
    assert!(
        mgr_alerts
            .iter()
            .any(|a| a["alert_kind"] == "offline_conflict"),
        "manager catch-up must include offline_conflict"
    );
    assert!(
        mgr_alerts
            .iter()
            .any(|a| a["alert_kind"] == "order_cancelled"),
        "manager catch-up must include order_cancelled for o3"
    );

    let (st_op_cu, op_cu) = h
        .call_json(
            "GET",
            &format!("/api/orders?alert_after_event_id=0&alert_through_event_id={latest_ev}"),
            Some(&in01),
            None,
        )
        .await;
    assert_eq!(st_op_cu, StatusCode::OK);
    let op_alerts = must_some(op_cu["alert_events"].as_array(), "op alert_events");
    assert!(
        !op_alerts
            .iter()
            .any(|a| a["alert_kind"] == "offline_conflict"),
        "operator catch-up must never include offline_conflict"
    );

    // 14. POST /api/admin/sessions/batch-revoke (Manager only, revoked + already_revoked + 404)
    let sessions = must(h.db.list_sessions(), "list_sessions");
    let in02_sid = must_some(
        sessions.iter().find(|s| s.username == "in02").map(|s| s.id),
        "in02 session",
    );
    let (st_br_forbidden, _) = h
        .call_batch(
            "POST",
            "/api/admin/sessions/batch-revoke",
            &coord,
            Some(&dep),
            json!({ "session_ids": [in02_sid] }),
        )
        .await;
    assert_eq!(st_br_forbidden, StatusCode::FORBIDDEN);

    let (st_br1, br1_json) = h
        .call_batch(
            "POST",
            "/api/admin/sessions/batch-revoke",
            &boss,
            Some(&dep),
            json!({ "session_ids": [in02_sid, 999999] }),
        )
        .await;
    assert_eq!(st_br1, StatusCode::OK);
    assert_eq!(br1_json["succeeded"][0]["session_id"], in02_sid);
    assert_eq!(br1_json["succeeded"][0]["outcome"], "revoked");
    assert_eq!(br1_json["failed"][0]["session_id"], 999999);
    assert_eq!(br1_json["failed"][0]["status_code"], 404);

    let (st_br2, br2_json) = h
        .call_batch(
            "POST",
            "/api/admin/sessions/batch-revoke",
            &boss,
            Some(&dep),
            json!({ "session_ids": [in02_sid] }),
        )
        .await;
    assert_eq!(st_br2, StatusCode::OK);
    assert_eq!(br2_json["succeeded"][0]["outcome"], "already_revoked");
}

#[tokio::test]
async fn wave7c_network_zone_persistence_audit_and_role_projection() {
    use std::io::Read;

    let h = TestHarness::new(0);
    let (printer_id, _, material_id, _) = h.seed_catalogs();
    let office = build_router(h.state.clone(), NetworkZone::OfficeLan, None);
    let workshop = build_router(h.state.clone(), NetworkZone::WorkshopLan, None);
    let tunnel = build_router(h.state.clone(), NetworkZone::ExternalInternet, None);

    // Manager logs in on OfficeLan.
    let login_req = must(
        Request::post("/api/auth/login")
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-MGR-01")
            .header(header::CONTENT_TYPE, "application/json")
            .body(Body::from(r#"{"username":"boss","password":"secret"}"#)),
        "mgr login req",
    );
    let login_resp = must(office.clone().oneshot(login_req).await, "mgr login");
    assert_eq!(login_resp.status(), StatusCode::OK);
    let login_bytes = must(login_resp.into_body().collect().await, "mgr login body").to_bytes();
    let login_json: Value = must(serde_json::from_slice(&login_bytes), "parse login");
    let boss = must_some(login_json["token"].as_str(), "boss token").to_string();

    let coord = h.login("coord1").await;
    let in01 = h.login("in01").await;

    // Manager creates & publishes an order on ExternalInternet.
    let manual_rel = "2026-11-28/manual_w7c.tif";
    let manual_disk = h.sanxuat_dir.join(manual_rel);
    if let Some(parent) = manual_disk.parent() {
        must(std::fs::create_dir_all(parent), "mkdir manual");
    }
    must(std::fs::write(&manual_disk, b"TIFDATA"), "write manual");
    let create_req = must(
        Request::post("/api/orders")
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-MGR-01")
            .header(header::AUTHORIZATION, format!("Bearer {boss}"))
            .header(header::CONTENT_TYPE, "application/json")
            .body(Body::from(
                json!({
                    "customer_name": "Khach W7C",
                    "performer_username": "in01",
                    "received_date": "2026-11-28",
                    "printer_id": printer_id,
                    "material_id": material_id,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 1,
                    "file_rel_path": manual_rel
                })
                .to_string(),
            )),
        "create req",
    );
    let create_resp = must(tunnel.clone().oneshot(create_req).await, "create");
    assert_eq!(create_resp.status(), StatusCode::CREATED);
    let create_bytes = must(create_resp.into_body().collect().await, "create body").to_bytes();
    let create_json: Value = must(serde_json::from_slice(&create_bytes), "parse create");
    let order_id = must_some(create_json["order"]["id"].as_i64(), "order id");
    assert_eq!(
        create_json["order"]["last_network_zone"],
        "external_internet"
    );

    // Session created_network_zone stays office_lan while last_network_zone is external_internet.
    let sessions = must(h.db.list_sessions(), "list_sessions");
    let mgr_sess = must_some(
        sessions.iter().find(|s| s.username == "boss"),
        "boss session",
    );
    assert_eq!(mgr_sess.created_network_zone, Some(NetworkZone::OfficeLan));
    assert_eq!(
        mgr_sess.last_network_zone,
        Some(NetworkZone::ExternalInternet)
    );

    // Coordinator reading the same order must not see any network_zone keys.
    let coord_get = must(
        Request::get(format!("/api/orders/{order_id}"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-TEST-01")
            .header(header::AUTHORIZATION, format!("Bearer {coord}"))
            .body(Body::empty()),
        "coord get",
    );
    let coord_resp = must(office.clone().oneshot(coord_get).await, "coord resp");
    assert_eq!(coord_resp.status(), StatusCode::OK);
    let coord_bytes = must(coord_resp.into_body().collect().await, "coord body").to_bytes();
    let coord_str = String::from_utf8_lossy(&coord_bytes);
    assert!(!coord_str.contains("network_zone"));

    // Publish + complete order on workshop, then export XLSX as manager vs coordinator.
    let pub_req = must(
        Request::post(format!("/api/orders/{order_id}/publish"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-MGR-01")
            .header(header::AUTHORIZATION, format!("Bearer {boss}"))
            .header(header::CONTENT_TYPE, "application/json")
            .body(Body::from(json!({"expected_revision": 1}).to_string())),
        "pub req",
    );
    assert_eq!(
        must(office.clone().oneshot(pub_req).await, "pub").status(),
        StatusCode::OK
    );
    let done_req = must(
        Request::post(format!("/api/orders/{order_id}/complete"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-TEST-01")
            .header(header::AUTHORIZATION, format!("Bearer {in01}"))
            .header(header::CONTENT_TYPE, "application/json")
            .body(Body::from(json!({"expected_revision": 2}).to_string())),
        "done req",
    );
    assert_eq!(
        must(workshop.clone().oneshot(done_req).await, "done").status(),
        StatusCode::OK
    );

    let mgr_xlsx_req = must(
        Request::post("/api/exports/xlsx")
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-MGR-01")
            .header(header::AUTHORIZATION, format!("Bearer {boss}"))
            .header(header::CONTENT_TYPE, "application/json")
            .body(Body::from(
                r#"{"labels":{"col_network_zone":"NguonThaoTacCuoi"}}"#,
            )),
        "mgr xlsx req",
    );
    let mgr_xlsx_resp = must(office.clone().oneshot(mgr_xlsx_req).await, "mgr xlsx");
    assert_eq!(mgr_xlsx_resp.status(), StatusCode::OK);
    let mgr_xlsx_bytes =
        must(mgr_xlsx_resp.into_body().collect().await, "mgr xlsx bytes").to_bytes();
    let mut mgr_zip = must(
        zip::ZipArchive::new(std::io::Cursor::new(mgr_xlsx_bytes)),
        "mgr zip",
    );
    let mut mgr_shared = String::new();
    let _ =
        must(mgr_zip.by_name("xl/sharedStrings.xml"), "mgr shared").read_to_string(&mut mgr_shared);
    assert!(mgr_shared.contains("NguonThaoTacCuoi"));
    assert!(mgr_shared.contains("X\u{01b0}\u{1edf}ng"));

    let coord_xlsx_req = must(
        Request::post("/api/exports/xlsx")
            .header("X-PrintWork-Client-Version", "1.0.0")
            .header("X-PrintWork-Device-Id", "PC-TEST-01")
            .header(header::AUTHORIZATION, format!("Bearer {coord}"))
            .header(header::CONTENT_TYPE, "application/json")
            .body(Body::from(
                r#"{"labels":{"col_network_zone":"NguonThaoTacCuoi"}}"#,
            )),
        "coord xlsx req",
    );
    let coord_xlsx_resp = must(office.clone().oneshot(coord_xlsx_req).await, "coord xlsx");
    assert_eq!(coord_xlsx_resp.status(), StatusCode::OK);
    let coord_xlsx_bytes = must(
        coord_xlsx_resp.into_body().collect().await,
        "coord xlsx bytes",
    )
    .to_bytes();
    let mut coord_zip = must(
        zip::ZipArchive::new(std::io::Cursor::new(coord_xlsx_bytes)),
        "coord zip",
    );
    let mut coord_shared = String::new();
    let _ = must(coord_zip.by_name("xl/sharedStrings.xml"), "coord shared")
        .read_to_string(&mut coord_shared);
    assert!(!coord_shared.contains("NguonThaoTacCuoi"));
    assert!(!coord_shared.contains("X\u{01b0}\u{1edf}ng"));
}

// ---- Role mapping by objectSid (Lat 1a) ----

async fn send(
    router: &Router,
    method: &str,
    uri: &str,
    token: Option<&str>,
    body: Option<Value>,
) -> (StatusCode, Value) {
    let mut builder = Request::builder()
        .method(method)
        .uri(uri)
        .header("X-PrintWork-Client-Version", "1.0.0")
        .header("X-PrintWork-Device-Id", "PC-TEST-01");
    if let Some(tok) = token {
        builder = builder.header(header::AUTHORIZATION, format!("Bearer {tok}"));
    }
    let payload = match body {
        Some(value) => {
            builder = builder.header(header::CONTENT_TYPE, "application/json");
            Body::from(value.to_string())
        }
        None => Body::empty(),
    };
    let mut req = must(builder.body(payload), "build request");
    req.extensions_mut()
        .insert(ConnectInfo(SocketAddr::from(([127, 0, 0, 1], 50000))));
    let resp = must(router.clone().oneshot(req).await, "oneshot");
    let status = resp.status();
    let bytes = must(resp.into_body().collect().await, "collect").to_bytes();
    let value = if bytes.is_empty() {
        Value::Null
    } else {
        must(serde_json::from_slice(&bytes), "parse json")
    };
    (status, value)
}

fn router_with(
    h: &TestHarness,
    zone: NetworkZone,
    store: SharedRoleMappingStore,
    ad: Option<MockAdAuth>,
) -> Router {
    let mut state = h.state.clone();
    state.role_mapping = store;
    if let Some(ad) = ad {
        state.ad_auth = Arc::new(ad);
    }
    build_router(state, zone, None)
}

async fn login_via(router: &Router, username: &str, password: &str) -> (StatusCode, Value) {
    send(
        router,
        "POST",
        "/api/auth/login",
        None,
        Some(json!({ "username": username, "password": password })),
    )
    .await
}

#[tokio::test]
async fn login_succeeds_by_user_sid() {
    let h = TestHarness::new(0);
    let sid = user_sid("boss");
    let router = router_with(
        &h,
        NetworkZone::OfficeLan,
        mapping_from_pairs(&[(&sid, "user", "manager")]),
        Some(MockAdAuth::default_users().with_sids("boss", &[&sid, "S-1-5-32-545"])),
    );
    let (status, val) = login_via(&router, "boss", "secret").await;
    assert_eq!(status, StatusCode::OK, "{val}");
    assert_eq!(val["actor"]["role_code"], "manager");
}

#[tokio::test]
async fn login_succeeds_by_group_sid() {
    let h = TestHarness::new(0);
    let router = router_with(&h, NetworkZone::OfficeLan, standard_role_mapping(), None);
    let (status, val) = login_via(&router, "coord1", "secret").await;
    assert_eq!(status, StatusCode::OK, "{val}");
    assert_eq!(val["actor"]["role_code"], "coordinator");
}

#[tokio::test]
async fn login_rejected_ad_role_unmapped() {
    let h = TestHarness::new(0);
    let router = router_with(
        &h,
        NetworkZone::OfficeLan,
        mapping_from_pairs(&[(SID_MANAGER_GROUP, "group", "manager")]),
        None,
    );
    let (status, val) = login_via(&router, "in01", "secret").await;
    assert_eq!(status, StatusCode::FORBIDDEN);
    assert_eq!(val["error_code"], "ad_role_unmapped");
}

#[tokio::test]
async fn login_rejected_ad_role_conflict() {
    let h = TestHarness::new(0);
    let router = router_with(
        &h,
        NetworkZone::OfficeLan,
        standard_role_mapping(),
        Some(
            MockAdAuth::default_users()
                .with_sids("coord1", &[SID_MANAGER_GROUP, SID_COORDINATOR_GROUP]),
        ),
    );
    let (status, val) = login_via(&router, "coord1", "secret").await;
    assert_eq!(status, StatusCode::FORBIDDEN);
    assert_eq!(val["error_code"], "ad_role_conflict");
}

#[tokio::test]
async fn role_errors_do_not_feed_rate_limiter_but_bad_passwords_do() {
    let h = TestHarness::new(0);
    let router = router_with(
        &h,
        NetworkZone::OfficeLan,
        mapping_from_pairs(&[(SID_MANAGER_GROUP, "group", "manager")]),
        None,
    );
    for attempt in 0..8 {
        let (status, val) = login_via(&router, "in01", "secret").await;
        assert_eq!(status, StatusCode::FORBIDDEN, "attempt {attempt}");
        assert_eq!(val["error_code"], "ad_role_unmapped", "attempt {attempt}");
    }
    let mut statuses = Vec::new();
    for _ in 0..6 {
        statuses.push(login_via(&router, "coord1", "wrong").await.0);
    }
    assert!(statuses[..5].iter().all(|s| *s == StatusCode::UNAUTHORIZED));
    assert_eq!(statuses[5], StatusCode::TOO_MANY_REQUESTS);
}

#[tokio::test]
async fn login_rejected_when_mapping_file_missing_but_health_ok() {
    let h = TestHarness::new(0);
    let router = router_with(
        &h,
        NetworkZone::WorkshopLan,
        SharedRoleMappingStore::new(RoleMappingStore::empty()),
        None,
    );
    let (status, val) = login_via(&router, "boss", "secret").await;
    assert_eq!(status, StatusCode::SERVICE_UNAVAILABLE);
    assert_eq!(val["error_code"], "ad_unavailable");
    let (health_status, health) = send(&router, "GET", "/api/health", None, None).await;
    assert_eq!(health_status, StatusCode::OK);
    assert_eq!(health["role_mapping"]["loaded"], false);
}

#[tokio::test]
async fn session_revoked_when_mapping_hash_changes() {
    let h = TestHarness::new(0);
    let token = h.login("coord1").await;
    let (status, _) = h.call_json("GET", "/api/auth/me", Some(&token), None).await;
    assert_eq!(status, StatusCode::OK);

    let changed = router_with(
        &h,
        NetworkZone::WorkshopLan,
        mapping_from_pairs(&[
            (SID_MANAGER_GROUP, "group", "manager"),
            (SID_COORDINATOR_GROUP, "group", "operator"),
        ]),
        None,
    );
    let (status, val) = send(&changed, "GET", "/api/auth/me", Some(&token), None).await;
    assert_eq!(status, StatusCode::UNAUTHORIZED);
    assert_eq!(val["error_code"], "session_revoked");
    let (again, _) = h.call_json("GET", "/api/auth/me", Some(&token), None).await;
    assert_eq!(again, StatusCode::UNAUTHORIZED);
}

#[tokio::test]
async fn session_kept_when_mapping_hash_same() {
    let h = TestHarness::new(0);
    let token = h.login("coord1").await;
    let rebuilt = router_with(&h, NetworkZone::WorkshopLan, standard_role_mapping(), None);
    let (status, val) = send(&rebuilt, "GET", "/api/auth/me", Some(&token), None).await;
    assert_eq!(status, StatusCode::OK, "{val}");
}

#[tokio::test]
async fn session_with_null_hash_revoked_once() {
    let h = TestHarness::new(0);
    let token = h.login("coord1").await;
    let conn = must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "open db",
    );
    must(
        conn.execute("UPDATE sessions SET role_mapping_hash = NULL", []),
        "null hash",
    );
    for _ in 0..2 {
        let (status, val) = h.call_json("GET", "/api/auth/me", Some(&token), None).await;
        assert_eq!(status, StatusCode::UNAUTHORIZED);
        assert_eq!(val["error_code"], "session_revoked");
    }
    let logs = must(h.db.list_admin_audit_logs(), "audit logs");
    let ours = logs
        .iter()
        .filter(|l| l.actor_username == "system:role-mapping-change")
        .count();
    assert_eq!(ours, 1);
}

#[tokio::test]
async fn role_mapping_store_resolve_returns_role_and_hash_together() {
    let store = must(standard_role_mapping().current(), "snapshot");
    let sids = vec![must(Sid::parse(SID_COORDINATOR_GROUP), "sid")];
    let resolved = must(store.resolve(&sids), "resolve");
    assert_eq!(resolved.role, RoleCode::Coordinator);
    assert_eq!(Some(resolved.hash.as_str()), store.hash());
}

#[tokio::test]
async fn admin_sessions_list_hides_role_mapping_hash() {
    let h = TestHarness::new(0);
    let boss = h.login("boss").await;
    let (status, val) = h
        .call_json("GET", "/api/admin/sessions", Some(&boss), None)
        .await;
    assert_eq!(status, StatusCode::OK);
    let items = must_some(val["items"].as_array(), "items");
    assert!(!items.is_empty());
    assert!(
        items
            .iter()
            .all(|s| s.get("role_mapping_hash").is_none() && s.get("ad_sids_json").is_none())
    );
}

#[tokio::test]
async fn health_entries_hidden_outside_office_lan() {
    let h = TestHarness::new(0);
    let office = router_with(&h, NetworkZone::OfficeLan, standard_role_mapping(), None);
    let (status, val) = send(&office, "GET", "/api/health", None, None).await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(val["role_mapping"]["loaded"], true);
    assert_eq!(val["role_mapping"]["entries"], 3);
    assert_eq!(
        must_some(val["role_mapping"]["hash_prefix"].as_str(), "hash_prefix").len(),
        8
    );

    let workshop = router_with(&h, NetworkZone::WorkshopLan, standard_role_mapping(), None);
    let (status, val) = send(&workshop, "GET", "/api/health", None, None).await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(val["role_mapping"]["loaded"], true);
    assert!(val["role_mapping"].get("entries").is_none());
    assert!(val["role_mapping"].get("hash_prefix").is_none());
}

#[tokio::test]
async fn operator_still_forbidden_on_office_lan_after_mapping() {
    let h = TestHarness::new(0);
    let router = router_with(&h, NetworkZone::OfficeLan, standard_role_mapping(), None);
    let (status, val) = login_via(&router, "in01", "secret").await;
    assert_eq!(status, StatusCode::FORBIDDEN);
    assert_eq!(val["error_code"], "network_zone_forbidden");
}

#[tokio::test]
async fn session_revoked_when_mapping_not_loaded_even_with_null_hash() {
    let h = TestHarness::new(0);
    let token = h.login("boss").await;
    let conn = must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "open db",
    );
    must(
        conn.execute("UPDATE sessions SET role_mapping_hash = NULL", []),
        "null hash",
    );
    let unloaded = router_with(
        &h,
        NetworkZone::WorkshopLan,
        SharedRoleMappingStore::new(RoleMappingStore::empty()),
        None,
    );
    let (status, val) = send(&unloaded, "GET", "/api/auth/me", Some(&token), None).await;
    assert_eq!(status, StatusCode::UNAUTHORIZED);
    assert_eq!(val["error_code"], "session_revoked");
}

#[tokio::test]
async fn s1_expected_delivery_at_lifecycle_and_utc7_invariants() {
    let h = TestHarness::new(0);
    let boss = h.login("boss").await;
    let coord = h.login("coord1").await;
    let (_, pr) = h
        .call_json(
            "POST",
            "/api/catalogs/printers",
            Some(&boss),
            Some(
                json!({ "code": "T5", "name": "Taimes T5", "max_width_mm": 3200, "sort_order": 1 }),
            ),
        )
        .await;
    let (_, mt) = h
        .call_json(
            "POST",
            "/api/catalogs/materials",
            Some(&boss),
            Some(json!({ "name": "Bat Hiflex", "sort_order": 1 })),
        )
        .await;
    let pid = must_some(pr["id"].as_i64(), "pid");
    let mid = must_some(mt["id"].as_i64(), "mid");
    h.set_catalog_materials(&boss, pid, &[mid]).await;

    // 2026-12-01 23:30:00 UTC == 2026-12-02 06:30:00 +07:00
    let ts_dec02_vn = 1_796_167_800_i64;

    // Rejected when vn_date(expected_delivery_at) < received_date
    let (status, val) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "customer_name": "Cust A",
                "received_date": "2026-12-03",
                "expected_delivery_at": ts_dec02_vn,
                "printer_id": pid,
                "material_id": mid,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1
            })),
        )
        .await;
    assert_eq!(status, StatusCode::BAD_REQUEST);
    assert_eq!(val["error_code"], "validation_failed");

    // Accepted when same UTC+7 day
    let (status, created) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "customer_name": "Cust A",
                "received_date": "2026-12-02",
                "expected_delivery_at": ts_dec02_vn,
                "printer_id": pid,
                "material_id": mid,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1
            })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let oid = must_some(created["order"]["id"].as_i64(), "order id");
    let rev = must_some(created["order"]["revision"].as_i64(), "revision");
    assert_eq!(created["order"]["expected_delivery_at"], ts_dec02_vn);

    // Updating received_date past existing expected_delivery_at is rejected
    let (status, _) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev,
                "received_date": "2026-12-03"
            })),
        )
        .await;
    assert_eq!(status, StatusCode::BAD_REQUEST);

    // Duplicate draft does not copy expected_delivery_at
    let (status, dup) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/duplicate"),
            Some(&coord),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    assert!(dup["order"]["expected_delivery_at"].is_null());

    // PATCH null clears expected_delivery_at
    let (status, patched) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev,
                "expected_delivery_at": null
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert!(patched["order"]["expected_delivery_at"].is_null());

    // Batch patch-fields sets expected_delivery_at back
    let new_rev = must_some(patched["order"]["revision"].as_i64(), "new rev");
    let dep = h.deployment_id.to_string();
    let (status, batch) = h
        .call_batch(
            "POST",
            "/api/orders/batch/patch-fields",
            &coord,
            Some(&dep),
            json!({
                "items": [{ "id": oid, "expected_revision": new_rev }],
                "expected_delivery_at": ts_dec02_vn
            }),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(batch["succeeded"].as_array().map(Vec::len), Some(1));

    let (_, fetched) = h
        .call_json("GET", &format!("/api/orders/{oid}"), Some(&coord), None)
        .await;
    assert_eq!(fetched["order"]["expected_delivery_at"], ts_dec02_vn);
}

#[tokio::test]
async fn s1_validate_reason_single_and_batch_hardening() {
    let h = TestHarness::new(0);
    let boss = h.login("boss").await;
    let coord = h.login("coord1").await;
    let (_, pr) = h
        .call_json(
            "POST",
            "/api/catalogs/printers",
            Some(&boss),
            Some(
                json!({ "code": "T5", "name": "Taimes T5", "max_width_mm": 3200, "sort_order": 1 }),
            ),
        )
        .await;
    let (_, mt) = h
        .call_json(
            "POST",
            "/api/catalogs/materials",
            Some(&boss),
            Some(json!({ "name": "Bat Hiflex", "sort_order": 1 })),
        )
        .await;
    let pid = must_some(pr["id"].as_i64(), "pid");
    let mid = must_some(mt["id"].as_i64(), "mid");
    h.set_catalog_materials(&boss, pid, &[mid]).await;

    let (status, created) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "customer_name": "Cust R",
                "performer_username": "in01",
                "received_date": "2026-12-02",
                "printer_id": pid,
                "material_id": mid,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1
            })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let oid = must_some(created["order"]["id"].as_i64(), "oid");
    let mut rev = must_some(created["order"]["revision"].as_i64(), "rev");
    let (_, patched) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev,
                "manual_file_rel_path": "2026/12/reason.tif"
            })),
        )
        .await;
    rev = must_some(patched["order"]["revision"].as_i64(), "rev2");
    let (_, pub_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": rev })),
        )
        .await;
    rev = must_some(pub_res["order"]["revision"].as_i64(), "rev3");

    // Non-manager spoofing manager_override -> 403
    let (status, val) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/cancel"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev,
                "reason_code": "manager_override"
            })),
        )
        .await;
    assert_eq!(status, StatusCode::FORBIDDEN);
    assert_eq!(val["error_code"], "forbidden_role");

    // Batch cancel also blocks coordinator manager_override spoof
    let dep = h.deployment_id.to_string();
    let (status, batch_res) = h
        .call_batch(
            "POST",
            "/api/orders/batch/cancel",
            &coord,
            Some(&dep),
            json!({
                "items": [{ "id": oid, "expected_revision": rev }],
                "reason_code": "manager_override"
            }),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(
        batch_res["failed"][0]["error_code"],
        json!("forbidden_role")
    );

    // Custom with only punctuation (".....") -> 400
    let (status, val) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/cancel"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev,
                "reason_code": "custom",
                "reason_text": "....."
            })),
        )
        .await;
    assert_eq!(status, StatusCode::BAD_REQUEST);
    assert_eq!(val["error_code"], "validation_failed");

    // Wrong ReasonCode for cancel -> 400
    let (status, val) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/cancel"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev,
                "reason_code": "late_completion_cover"
            })),
        )
        .await;
    assert_eq!(status, StatusCode::BAD_REQUEST);
    assert_eq!(val["error_code"], "validation_failed");

    // Valid custom with >= 5 alphanumeric chars -> 200
    let (status, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/cancel"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev,
                "reason_code": "custom",
                "reason_text": "Khach doi lich"
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);

    // Manager completing a published order without reason_code auto-records manager_override
    let (status, c2) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&coord),
            Some(json!({
                "customer_name": "Cust M",
                "performer_username": "in01",
                "received_date": "2026-12-02",
                "printer_id": pid,
                "material_id": mid,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1
            })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let oid2 = must_some(c2["order"]["id"].as_i64(), "oid2");
    let rev2 = must_some(c2["order"]["revision"].as_i64(), "c2 rev");
    let (status, p_file) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid2}"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev2,
                "manual_file_rel_path": "2026/12/mgr_complete.tif"
            })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    let rev2 = must_some(p_file["order"]["revision"].as_i64(), "p_file rev");
    let (status, p2) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid2}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": rev2 })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    let rev2 = must_some(p2["order"]["revision"].as_i64(), "p2 rev");
    let (status, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid2}/complete"),
            Some(&boss),
            Some(json!({ "expected_revision": rev2 })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    let (_, det2) = h
        .call_json("GET", &format!("/api/orders/{oid2}"), Some(&boss), None)
        .await;
    let last_evt = must_some(
        det2["events"].as_array().and_then(|arr| arr.last()),
        "last event",
    );
    assert_eq!(last_evt["reason_code"], "manager_override");
}

#[tokio::test]
async fn s1_catalog_delete_archive_restore_and_report_snapshot_drift() {
    let h = TestHarness::new(0);
    let boss = h.login("boss").await;
    let operator = h.login("in01").await;
    let mut rx = h.events.subscribe();

    let (_, pr) = h
        .call_json(
            "POST",
            "/api/catalogs/printers",
            Some(&boss),
            Some(
                json!({ "code": "T5", "name": "Taimes T5", "max_width_mm": 3200, "sort_order": 1 }),
            ),
        )
        .await;
    let (_, mt) = h
        .call_json(
            "POST",
            "/api/catalogs/materials",
            Some(&boss),
            Some(json!({ "name": "Bat Hiflex", "sort_order": 1 })),
        )
        .await;
    let pid = must_some(pr["id"].as_i64(), "pid");
    let mid = must_some(mt["id"].as_i64(), "mid");
    h.set_catalog_materials(&boss, pid, &[mid]).await;

    // Create unused and used post-processes
    let (status, pp_unused) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&boss),
            Some(json!({ "name": "Unused PP", "sort_order": 99 })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let unused_id = must_some(pp_unused["id"].as_i64(), "unused pp id");

    let (status, pp_used) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&boss),
            Some(json!({ "name": "Zebra Laminate", "sort_order": 1 })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let used_id = must_some(pp_used["id"].as_i64(), "used pp id");

    let (status, pp_used2) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&boss),
            Some(json!({ "name": "Alpha Grommet", "sort_order": 2 })),
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    let used_id2 = must_some(pp_used2["id"].as_i64(), "used pp id 2");

    // Operator cannot delete catalog (coordinator can since Lat 0, spec 6.1)
    let (status, _) = h
        .call_json(
            "DELETE",
            &format!("/api/catalogs/post-processes/{unused_id}"),
            Some(&operator),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::FORBIDDEN);

    // Unused catalog item -> hard_deleted
    let unused_token = must_some(pp_unused["read_token"].as_str(), "unused token");
    let (status, del_unused) = h
        .call_json(
            "DELETE",
            &format!("/api/catalogs/post-processes/{unused_id}?expected_token={unused_token}&expected_action=hard_deleted"),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(del_unused["action"], "hard_deleted");

    // Verify CatalogUpdated SSE broadcast
    let mut saw_catalog_updated = false;
    while let Ok(ev) = rx.try_recv() {
        if ev.event_type == printwork_server::events::ServerEventType::CatalogUpdated {
            saw_catalog_updated = true;
            break;
        }
    }
    assert!(saw_catalog_updated);

    // Create, publish, complete order using pp_used + pp_used2
    let (_, created) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&boss),
            Some(json!({
                "customer_name": "Cust Snap",
                "performer_username": "in01",
                "received_date": "2026-12-02",
                "printer_id": pid,
                "material_id": mid,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1,
                "post_process_ids": [used_id, used_id2]
            })),
        )
        .await;
    let oid = must_some(created["order"]["id"].as_i64(), "oid");
    let rev = must_some(created["order"]["revision"].as_i64(), "rev");
    let (_, p2) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}"),
            Some(&boss),
            Some(json!({ "expected_revision": rev, "manual_file_rel_path": "2026/12/snap.tif" })),
        )
        .await;
    let rev2 = must_some(p2["order"]["revision"].as_i64(), "rev2");
    let (_, p3) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&boss),
            Some(json!({ "expected_revision": rev2 })),
        )
        .await;
    let rev3 = must_some(p3["order"]["revision"].as_i64(), "rev3");
    let (status, _) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/complete"),
            Some(&boss),
            Some(json!({ "expected_revision": rev3 })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);

    // Finalize monthly report and verify sorted frozen post_process_names
    let ym = printwork_server::domain::vn_year_month_from_ms(printwork_server::domain::now_ms());
    let (status, fin) = h
        .call_json(
            "POST",
            &format!("/api/reports/monthly/{ym}/finalize"),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::CREATED);
    assert_eq!(
        fin["items"][0]["post_process_names"],
        "Alpha Grommet, Zebra Laminate"
    );

    // Rename catalog item -> no false post-finalize drift, frozen snapshot unchanged
    let (_, catalog) = h
        .call_json("GET", "/api/catalogs/post-processes", Some(&boss), None)
        .await;
    let pp_current = must_some(
        must_some(catalog["items"].as_array(), "catalog items")
            .iter()
            .find(|item| item["id"] == used_id),
        "referenced item",
    );
    let (status, renamed) = h
        .call_json(
            "PATCH",
            &format!("/api/catalogs/post-processes/{used_id}"),
            Some(&boss),
            Some(json!({ "name": "Zebra Renamed", "expected_token": pp_current["read_token"] })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    let (_, rep) = h
        .call_json(
            "GET",
            &format!("/api/reports/monthly?year_month={ym}"),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(rep["reports"][0]["has_post_finalize_changes"], false);
    assert_eq!(
        rep["live_items"][0]["post_process_names"],
        "Alpha Grommet, Zebra Renamed"
    );
    let report_id = must_some(fin["report"]["id"].as_i64(), "report id");
    let conn = must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "open printwork.db",
    );
    let frozen_pp: String = must(
        conn.query_row(
            "SELECT post_process_names FROM monthly_report_items WHERE report_id = ?1 LIMIT 1",
            rusqlite::params![report_id],
            |row| row.get(0),
        ),
        "query frozen post_process_names",
    );
    assert_eq!(frozen_pp, "Alpha Grommet, Zebra Laminate");

    // Referenced catalog item -> archived (active=false), then restore via PATCH active:true
    let renamed_token = must_some(renamed["read_token"].as_str(), "renamed token");
    let (status, del_used) = h
        .call_json(
            "DELETE",
            &format!("/api/catalogs/post-processes/{used_id}?expected_token={renamed_token}&expected_action=archived"),
            Some(&boss),
            None,
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(del_used["action"], "archived");

    // Newly creating an order with an archived post-process must fail, while keeping existing links on an already-linked order works.
    let (st_arch_new, _) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&boss),
            Some(json!({
                "customer_name": "Archived PP Blocked",
                "performer_username": "in01",
                "received_date": "2026-12-02",
                "printer_id": pid,
                "material_id": mid,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1,
                "post_process_ids": [used_id]
            })),
        )
        .await;
    assert_eq!(st_arch_new, StatusCode::BAD_REQUEST);

    let (_, draft_ok) = h
        .call_json(
            "POST",
            "/api/orders",
            Some(&boss),
            Some(json!({
                "customer_name": "Draft For Archived PP Patch",
                "performer_username": "in01",
                "received_date": "2026-12-02",
                "printer_id": pid,
                "material_id": mid,
                "width_mm": 1000,
                "height_mm": 1000,
                "quantity": 1,
                "post_process_ids": [used_id2]
            })),
        )
        .await;
    let draft_ok_id = must_some(draft_ok["order"]["id"].as_i64(), "draft_ok_id");
    let draft_ok_rev = must_some(draft_ok["order"]["revision"].as_i64(), "draft_ok_rev");
    let (st_arch_patch, _) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{draft_ok_id}"),
            Some(&boss),
            Some(json!({ "expected_revision": draft_ok_rev, "post_process_ids": [used_id2, used_id] })),
        )
        .await;
    assert_eq!(st_arch_patch, StatusCode::BAD_REQUEST);

    let (_, catalog) = h
        .call_json("GET", "/api/catalogs/post-processes", Some(&boss), None)
        .await;
    let archived = must_some(
        must_some(catalog["items"].as_array(), "catalog items")
            .iter()
            .find(|item| item["id"] == used_id),
        "archived item",
    );
    let (status, restored) = h
        .call_json(
            "PATCH",
            &format!("/api/catalogs/post-processes/{used_id}"),
            Some(&boss),
            Some(json!({ "active": true, "expected_token": archived["read_token"] })),
        )
        .await;
    assert_eq!(status, StatusCode::OK);
    assert_eq!(restored["active"], true);
}

#[tokio::test]
async fn lat2_retention_empty_dirs_done_at_and_server_xlsx() {
    let h = TestHarness::new(0);
    let (p1, _p2, m1, _m2) = h.seed_catalogs();
    let boss = h.login("boss").await;
    let (_, pp) = h
        .call_json(
            "POST",
            "/api/catalogs/post-processes",
            Some(&boss),
            Some(json!({ "name": "Can mang mo", "sort_order": 1 })),
        )
        .await;
    let pp_id = must_some(pp["id"].as_i64(), "pp_id");

    must(
        std::fs::write(h.dropzone_dir.join("lat2.tif"), b"lat2"),
        "write dropzone",
    );
    let expected_ts: i64 = 1_796_252_400; // 2026-12-03 06:00:00 +07:00
    let (_, draft) = h
        .call_json(
            "POST",
            "/api/orders/batch-draft",
            Some(&boss),
            Some(json!({
                "dropzone_rel_paths": ["lat2.tif"],
                "common": {
                    "customer_name": "Khach Lat2",
                    "performer_username": "in01",
                    "received_date": "2026-12-01",
                    "expected_delivery_at": expected_ts,
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 1,
                    "post_process_ids": [pp_id]
                }
            })),
        )
        .await;
    let oid = must_some(draft["items"][0]["order"]["id"].as_i64(), "oid");
    let rev1 = must_some(draft["items"][0]["order"]["revision"].as_i64(), "rev1");
    let (_, pub_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&boss),
            Some(json!({ "expected_revision": rev1 })),
        )
        .await;
    let rev2 = must_some(pub_res["order"]["revision"].as_i64(), "rev2");
    let rel_active =
        must_some(pub_res["order"]["file_rel_path"].as_str(), "rel_active").to_string();
    let (_, comp_res) = h
        .call_json(
            "POST",
            &format!("/api/orders/{oid}/complete"),
            Some(&boss),
            Some(json!({ "expected_revision": rev2 })),
        )
        .await;
    let rev3 = must_some(comp_res["order"]["revision"].as_i64(), "rev3");

    // 1. Server XLSX includes post_process_names & expected_delivery_at.
    let (st_x, xlsx_bytes) = h
        .call_raw(
            "POST",
            "/api/exports/xlsx",
            Some(json!({})),
            CallOpts::standard(Some(&boss)),
        )
        .await;
    assert_eq!(st_x, StatusCode::OK);
    let mut archive = must(
        zip::ZipArchive::new(std::io::Cursor::new(xlsx_bytes)),
        "open xlsx",
    );
    let mut xml_all = String::new();
    for i in 0..archive.len() {
        let mut f = must(archive.by_index(i), "zip entry");
        if must(f.name(), "name").ends_with(".xml") {
            let _ = f.read_to_string(&mut xml_all);
        }
    }
    assert!(xml_all.contains("PostProcesses"));
    assert!(xml_all.contains("ExpectedDeliveryAt"));
    assert!(xml_all.contains("Can mang mo"));
    assert!(xml_all.contains("03/12/2026 06:00 AM"));

    // 2. Backdating done_at via PATCH /done-at without an aged completion transition event must NOT recycle files early.
    let (st_s1, _) = h
        .call_json(
            "PUT",
            "/api/admin/settings",
            Some(&boss),
            Some(json!({ "file_retention_days": 1 })),
        )
        .await;
    assert_eq!(st_s1, StatusCode::OK);
    let old_ts = now_ms() - 5 * 86_400_000;
    let (st_done_edit, _) = h
        .call_json(
            "PATCH",
            &format!("/api/orders/{oid}/done-at"),
            Some(&boss),
            Some(json!({ "expected_revision": rev3, "done_at": old_ts })),
        )
        .await;
    assert_eq!(st_done_edit, StatusCode::OK);
    assert_eq!(
        must(
            run_retention_recycle_pass(&h.db, &h.files).await,
            "no premature delete"
        ),
        0
    );
    assert!(h.sanxuat_dir.join(&rel_active).is_file());

    // 3. Past empty dated folder cleanup keeps #recycle, non-empty dated dirs, and manual folders intact.
    must(
        std::fs::create_dir_all(h.sanxuat_dir.join("2026-11-01")),
        "empty past dir",
    );
    must(
        std::fs::create_dir_all(h.sanxuat_dir.join("2026-11-02")),
        "nonempty past dir",
    );
    must(
        std::fs::write(h.sanxuat_dir.join("2026-11-02/manual.tif"), b"m"),
        "manual file",
    );
    must(
        std::fs::create_dir_all(h.sanxuat_dir.join("#recycle/2026-11-01")),
        "recycle dir",
    );
    must(
        std::fs::write(h.sanxuat_dir.join("#recycle/2026-11-01/rec.tif"), b"r"),
        "recycle file",
    );
    must(
        std::fs::create_dir_all(h.sanxuat_dir.join("ManualFolder")),
        "manual root dir",
    );

    assert_eq!(
        must(
            run_retention_recycle_pass(&h.db, &h.files).await,
            "empty dir pass"
        ),
        0
    );
    assert!(!h.sanxuat_dir.join("2026-11-01").exists());
    assert!(h.sanxuat_dir.join("2026-11-02/manual.tif").is_file());
    assert!(h.sanxuat_dir.join("#recycle/2026-11-01/rec.tif").is_file());
    assert!(h.sanxuat_dir.join("ManualFolder").is_dir());

    // 4. Schema guard fails closed when DB user_version > LATEST_SCHEMA_VERSION.
    let future_db = h._root.path().join("future.db");
    {
        let future_conn = must(rusqlite::Connection::open(&future_db), "open future sqlite");
        must(
            future_conn.execute_batch("PRAGMA user_version = 99;"),
            "set future schema",
        );
    }
    assert!(printwork_server::db::Db::open(&future_db).is_err());
}

async fn send_with_dep(
    router: &Router,
    method: &str,
    uri: &str,
    token: Option<&str>,
    deployment_id: Option<&str>,
    body: Option<Value>,
) -> (StatusCode, Value) {
    let mut builder = Request::builder()
        .method(method)
        .uri(uri)
        .header("X-PrintWork-Client-Version", "1.0.0")
        .header("X-PrintWork-Device-Id", "PC-TEST-01");
    if let Some(tok) = token {
        builder = builder.header(header::AUTHORIZATION, format!("Bearer {tok}"));
    }
    if let Some(dep) = deployment_id {
        builder = builder.header("X-PrintWork-Deployment-Id", dep);
    }
    let payload = match body {
        Some(value) => {
            builder = builder.header(header::CONTENT_TYPE, "application/json");
            Body::from(value.to_string())
        }
        None => Body::empty(),
    };
    let mut req = must(builder.body(payload), "build request");
    req.extensions_mut()
        .insert(ConnectInfo(SocketAddr::from(([127, 0, 0, 1], 50000))));
    let resp = must(router.clone().oneshot(req).await, "oneshot");
    let status = resp.status();
    let bytes = must(resp.into_body().collect().await, "collect").to_bytes();
    let value = if bytes.is_empty() {
        Value::Null
    } else {
        must(serde_json::from_slice(&bytes), "parse json")
    };
    (status, value)
}

fn new_office_harness_with_hooks(
    hooks: Option<Arc<TestHooks>>,
    fs_ops: Option<Arc<dyn RoleMappingFs>>,
    initial_pairs: &[(&str, &str, &str)],
) -> (TestHarness, Router) {
    let mut h = TestHarness::new(0);
    let json = mapping_json_from_pairs(initial_pairs);
    must(
        std::fs::write(&h.role_mapping_path, json.as_bytes()),
        "write initial mapping",
    );
    let fs_impl: Arc<dyn RoleMappingFs> = fs_ops.unwrap_or_else(|| Arc::new(StdRoleMappingFs));
    let store = RoleMappingStore::load_with_fs(&h.role_mapping_path, fs_impl.as_ref());
    must(h.state.role_mapping.replace(store), "replace initial store");
    h.state.role_mapping_fs = fs_impl;
    if let Some(ref th) = hooks {
        let hooked_backend = Arc::new(
            LocalTestFileBackend::new(h.dropzone_dir.clone(), h.sanxuat_dir.clone())
                .with_test_hooks(Arc::clone(th)),
        );
        let hooked_files = Arc::new(FileService::new(
            hooked_backend.clone(),
            h.dropzone_dir.clone(),
            0,
        ));
        h.backend = hooked_backend;
        h.files = hooked_files.clone();
        h.state.files = hooked_files;
        h.state.test_hooks = Some(Arc::clone(th));
    }
    let office = build_router(h.state.clone(), NetworkZone::OfficeLan, None);
    (h, office)
}

#[tokio::test]
async fn lat0_catalog_rbac_coordinator_crud_and_operator_forbidden() {
    let (h, office) = new_office_harness_with_hooks(None, None, standard_role_mapping_pairs());
    let workshop = build_router(h.state.clone(), NetworkZone::WorkshopLan, None);
    let coord = must_some(
        login_via(&office, "coord1", "secret").await.1["token"].as_str(),
        "coord token",
    )
    .to_string();
    let op = must_some(
        login_via(&workshop, "in01", "secret").await.1["token"].as_str(),
        "op token",
    )
    .to_string();
    let mut rx = h.events.subscribe();

    // Coordinator can CRUD printers, materials, post-processes, and printer_materials.
    let (st_p, printer) = send(
        &office,
        "POST",
        "/api/catalogs/printers",
        Some(&coord),
        Some(json!({ "code": "MIMAKI", "name": "Mimaki JV300", "max_width_mm": 1600, "sort_order": 1 })),
    )
    .await;
    assert_eq!(st_p, StatusCode::CREATED, "{printer}");
    let pid = must_some(printer["id"].as_i64(), "pid");
    let p_tok = must_some(printer["read_token"].as_str(), "p_tok").to_string();
    let ev = must(rx.try_recv(), "catalog.updated on create printer");
    assert_eq!(ev.event_type, ServerEventType::CatalogUpdated);

    let (st_m, mat) = send(
        &office,
        "POST",
        "/api/catalogs/materials",
        Some(&coord),
        Some(json!({ "name": "Decal PVC", "sort_order": 1 })),
    )
    .await;
    assert_eq!(st_m, StatusCode::CREATED, "{mat}");
    let mid = must_some(mat["id"].as_i64(), "mid");

    let (st_pp, pp) = send(
        &office,
        "POST",
        "/api/catalogs/post-processes",
        Some(&coord),
        Some(json!({ "name": "Can bong", "sort_order": 1 })),
    )
    .await;
    assert_eq!(st_pp, StatusCode::CREATED, "{pp}");
    let pp_id = must_some(pp["id"].as_i64(), "pp_id");
    let pp_tok = must_some(pp["read_token"].as_str(), "pp_tok").to_string();

    let (st_pm_get, pm_snap) = send(
        &office,
        "GET",
        &format!("/api/catalogs/printers/{pid}/materials"),
        Some(&coord),
        None,
    )
    .await;
    assert_eq!(st_pm_get, StatusCode::OK);
    let pm_tok = must_some(pm_snap["read_token"].as_str(), "pm_tok").to_string();

    let (st_pm_put, pm_updated) = send(
        &office,
        "PUT",
        &format!("/api/catalogs/printers/{pid}/materials"),
        Some(&coord),
        Some(json!({ "material_ids": [mid], "expected_token": pm_tok })),
    )
    .await;
    assert_eq!(st_pm_put, StatusCode::OK, "{pm_updated}");
    assert_eq!(pm_updated["material_ids"], json!([mid]));

    let (st_p_patch, p_patched) = send(
        &office,
        "PATCH",
        &format!("/api/catalogs/printers/{pid}"),
        Some(&coord),
        Some(json!({ "name": "Mimaki JV300 Plus", "expected_token": p_tok })),
    )
    .await;
    // Linking a material changed the printer read_token -> 409 revision_conflict until reloaded!
    assert_eq!(st_p_patch, StatusCode::CONFLICT, "{p_patched}");
    assert_eq!(p_patched["error_code"], "revision_conflict");

    let (_, pp_patched) = send(
        &office,
        "PATCH",
        &format!("/api/catalogs/post-processes/{pp_id}"),
        Some(&coord),
        Some(json!({ "name": "Can bong 2", "expected_token": pp_tok })),
    )
    .await;
    let pp_tok2 = must_some(pp_patched["read_token"].as_str(), "pp_tok2").to_string();
    let (st_pp_del, del_res) = send(
        &office,
        "DELETE",
        &format!(
            "/api/catalogs/post-processes/{pp_id}?expected_token={pp_tok2}&expected_action=hard_deleted"
        ),
        Some(&coord),
        None,
    )
    .await;
    assert_eq!(st_pp_del, StatusCode::OK, "{del_res}");
    assert_eq!(del_res["action"], "hard_deleted");

    // A pair of its own, so the operator checks below keep the linked printer and material.
    let (_, spare_mat) = send(
        &office,
        "POST",
        "/api/catalogs/materials",
        Some(&coord),
        Some(json!({ "name": "Backlit", "sort_order": 2 })),
    )
    .await;
    let spare_mid = must_some(spare_mat["id"].as_i64(), "spare_mid");
    let (st_m_patch, mat_patched) = send(
        &office,
        "PATCH",
        &format!("/api/catalogs/materials/{spare_mid}"),
        Some(&coord),
        Some(json!({ "name": "Backlit 2", "expected_token": spare_mat["read_token"] })),
    )
    .await;
    assert_eq!(st_m_patch, StatusCode::OK, "{mat_patched}");
    assert_eq!(mat_patched["name"], "Backlit 2");
    let (_, spare_printer) = send(
        &office,
        "POST",
        "/api/catalogs/printers",
        Some(&coord),
        Some(json!({ "code": "SPARE", "name": "Spare", "max_width_mm": 1000, "sort_order": 2 })),
    )
    .await;
    for (kind, item) in [("materials", &mat_patched), ("printers", &spare_printer)] {
        let id = must_some(item["id"].as_i64(), "spare id");
        let token = must_some(item["read_token"].as_str(), "spare token");
        let (st, deleted) = send(
            &office,
            "DELETE",
            &format!(
                "/api/catalogs/{kind}/{id}?expected_token={token}&expected_action=hard_deleted"
            ),
            Some(&coord),
            None,
        )
        .await;
        assert_eq!(st, StatusCode::OK, "{kind}: {deleted}");
        assert_eq!(deleted["action"], "hard_deleted", "{kind}");
    }

    // Operator can read catalogs, gets 403 forbidden_role on every catalog write and role-mapping.
    assert_eq!(
        send(&workshop, "GET", "/api/catalogs/printers", Some(&op), None)
            .await
            .0,
        StatusCode::OK
    );
    assert_eq!(
        send(
            &workshop,
            "GET",
            &format!("/api/catalogs/printers/{pid}/materials"),
            Some(&op),
            None,
        )
        .await
        .0,
        StatusCode::OK
    );
    for (method, uri, body) in [
        (
            "POST",
            "/api/catalogs/materials".to_string(),
            Some(json!({ "name": "Forbidden Mat" })),
        ),
        (
            "PATCH",
            format!("/api/catalogs/materials/{mid}"),
            Some(json!({ "name": "Nope", "expected_token": "x" })),
        ),
        (
            "DELETE",
            format!("/api/catalogs/materials/{mid}?expected_token=x&expected_action=archived"),
            None,
        ),
        (
            "PUT",
            format!("/api/catalogs/printers/{pid}/materials"),
            Some(json!({ "material_ids": [], "expected_token": "x" })),
        ),
        ("GET", "/api/admin/role-mapping".to_string(), None),
        (
            "PUT",
            "/api/admin/role-mapping".to_string(),
            Some(json!({ "schema_version": 1, "expected_revision": "x", "entries": [] })),
        ),
    ] {
        let (st, val) = send(&workshop, method, &uri, Some(&op), body).await;
        assert_eq!(st, StatusCode::FORBIDDEN, "{method} {uri}: {val}");
        assert_eq!(val["error_code"], "forbidden_role");
    }

    // Coordinator remains forbidden on manager-only system & role-mapping routes.
    for (method, uri, body) in [
        ("GET", "/api/admin/settings", None),
        (
            "PUT",
            "/api/admin/settings",
            Some(json!({ "file_retention_days": 10 })),
        ),
        ("GET", "/api/admin/sessions", None),
        ("GET", "/api/admin/diagnostics", None),
        ("GET", "/api/admin/role-mapping", None),
        (
            "PUT",
            "/api/admin/role-mapping",
            Some(json!({ "schema_version": 1, "expected_revision": "x", "entries": [] })),
        ),
    ] {
        let (st, val) = send(&office, method, uri, Some(&coord), body).await;
        assert_eq!(st, StatusCode::FORBIDDEN, "{method} {uri}: {val}");
        assert_eq!(val["error_code"], "forbidden_role");
    }
}

#[tokio::test]
async fn lat0_role_mapping_zone_restriction_and_validation_rules() {
    let initial = [
        (SID_MANAGER_GROUP, "group", "manager"),
        (SID_COORDINATOR_GROUP, "group", "coordinator"),
        (SID_OPERATOR_GROUP, "group", "operator"),
        // Existing broad SID loaded at startup (must be preserved on label-only PUT).
        ("S-1-5-11", "group", "operator"),
    ];
    let (h, office) = new_office_harness_with_hooks(None, None, &initial);
    let workshop = build_router(h.state.clone(), NetworkZone::WorkshopLan, None);
    let tunnel = build_router(h.state.clone(), NetworkZone::ExternalInternet, None);
    let dep = h.deployment_id.to_string();

    let boss = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "boss token",
    )
    .to_string();

    // GET & PUT restricted to office_lan only.
    for (zone_name, router) in [("workshop", &workshop), ("external", &tunnel)] {
        let (st_g, val_g) = send(router, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
        assert_eq!(st_g, StatusCode::FORBIDDEN, "{zone_name} GET: {val_g}");
        assert_eq!(val_g["error_code"], "network_zone_forbidden");

        let (st_p, val_p) = send_with_dep(
            router,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({ "schema_version": 1, "expected_revision": "abc", "entries": [] })),
        )
        .await;
        assert_eq!(st_p, StatusCode::FORBIDDEN, "{zone_name} PUT: {val_p}");
        assert_eq!(val_p["error_code"], "network_zone_forbidden");
    }

    // GET on office_lan succeeds and exposes no session SIDs.
    let (st_get, rm) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
    assert_eq!(st_get, StatusCode::OK, "{rm}");
    assert_eq!(rm["schema_version"], 1);
    let rev0 = must_some(rm["revision"].as_str(), "rev0").to_string();
    let hash0 = must_some(rm["hash"].as_str(), "hash0").to_string();
    assert!(!rm.to_string().contains(&user_sid("boss")));

    // Missing or wrong deployment header rejected.
    let (st_no_dep, val_no_dep) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss),
        None,
        Some(json!({ "schema_version": 1, "expected_revision": rev0, "entries": rm["entries"] })),
    )
    .await;
    assert_eq!(st_no_dep, StatusCode::BAD_REQUEST, "{val_no_dep}");
    assert_eq!(val_no_dep["error_code"], "validation_failed");

    let (st_bad_dep, val_bad_dep) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss),
        Some(&uuid::Uuid::new_v4().to_string()),
        Some(json!({ "schema_version": 1, "expected_revision": rev0, "entries": rm["entries"] })),
    )
    .await;
    assert_eq!(st_bad_dep, StatusCode::CONFLICT, "{val_bad_dep}");
    assert_eq!(val_bad_dep["error_code"], "deployment_mismatch");

    // Adding any new broad SID is blocked with 400 validation_failed.
    for broad_sid in [
        "S-1-1-0",
        "S-1-5-32-545",
        "S-1-5-21-1-2-3-513",
        "S-1-5-21-1-2-3-514",
    ] {
        let (st, val) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": [
                    { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": null },
                    { "sid": broad_sid, "kind": "group", "role": "operator", "display_name_snapshot": "Broad" }
                ]
            })),
        )
        .await;
        assert_eq!(st, StatusCode::BAD_REQUEST, "broad {broad_sid}: {val}");
        assert_eq!(val["error_code"], "validation_failed");
    }

    // Changing the role of an existing broad SID (S-1-5-11 operator -> coordinator) is blocked with 400.
    let (st_broad_role, val_broad_role) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss),
        Some(&dep),
        Some(json!({
            "schema_version": 1,
            "expected_revision": rev0,
            "entries": [
                { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": null },
                { "sid": "S-1-5-11", "kind": "group", "role": "coordinator", "display_name_snapshot": "Auth Users" }
            ]
        })),
    )
    .await;
    assert_eq!(st_broad_role, StatusCode::BAD_REQUEST, "{val_broad_role}");
    assert_eq!(val_broad_role["error_code"], "validation_failed");

    // Control characters and labels > 128 Unicode scalars rejected with 400.
    let over_128 = "\u{00e9}".repeat(129);
    for bad_label in ["line1\nline2", "has\0nul", over_128.as_str()] {
        let (st, val) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": [
                    { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": bad_label }
                ]
            })),
        )
        .await;
        assert_eq!(st, StatusCode::BAD_REQUEST, "{val}");
        assert_eq!(val["error_code"], "validation_failed");
    }

    // Missing manager and self-lockout rejected with 400.
    for (case, entries) in [
        (
            "no_manager",
            json!([
                { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null }
            ]),
        ),
        (
            "self_removed",
            json!([
                { "sid": "S-1-5-21-9-9-9-9999", "kind": "group", "role": "manager", "display_name_snapshot": "Other Mgr" }
            ]),
        ),
        (
            "self_demoted",
            json!([
                { "sid": "S-1-5-21-9-9-9-9999", "kind": "group", "role": "manager", "display_name_snapshot": "Other Mgr" },
                { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null }
            ]),
        ),
        (
            "self_conflict",
            json!([
                { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": null },
                { "sid": user_sid("boss"), "kind": "user", "role": "operator", "display_name_snapshot": null }
            ]),
        ),
    ] {
        let (st, val) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": entries
            })),
        )
        .await;
        assert_eq!(st, StatusCode::BAD_REQUEST, "{case}: {val}");
        assert_eq!(val["error_code"], "validation_failed");
    }

    // Label-only PUT keeping existing broad SID (S-1-5-11 as operator) with 128 multi-byte scalars succeeds!
    let exact_128 = "\u{00e9}".repeat(128);
    let (st_ok, put_ok) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss),
        Some(&dep),
        Some(json!({
            "schema_version": 1,
            "expected_revision": rev0,
            "entries": [
                { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": exact_128 },
                { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": "Office Team" },
                { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null },
                { "sid": "S-1-5-11", "kind": "group", "role": "operator", "display_name_snapshot": "Legacy Broad Label" }
            ]
        })),
    )
    .await;
    assert_eq!(st_ok, StatusCode::OK, "{put_ok}");
    assert_eq!(put_ok["hash"], hash0);
    assert_ne!(put_ok["revision"], rev0);
    assert_eq!(put_ok["reauth_required"], false);
    assert_eq!(put_ok["sessions_revoked"], 0);
}

#[tokio::test]
async fn lat0_role_mapping_label_vs_perm_change_and_precedence() {
    let (h, office) = new_office_harness_with_hooks(None, None, standard_role_mapping_pairs());
    let dep = h.deployment_id.to_string();

    let boss1 = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "boss1",
    )
    .to_string();
    let boss2 = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "boss2",
    )
    .to_string();
    let coord = must_some(
        login_via(&office, "coord1", "secret").await.1["token"].as_str(),
        "coord",
    )
    .to_string();

    let (_, rm0) = send(
        &office,
        "GET",
        "/api/admin/role-mapping",
        Some(&boss1),
        None,
    )
    .await;
    let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();
    let hash0 = must_some(rm0["hash"].as_str(), "hash0").to_string();

    // Two managers read the same revision and edit labels -> first succeeds, second gets 409.
    let (st1, res1) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss1),
        Some(&dep),
        Some(json!({
            "schema_version": 1,
            "expected_revision": rev0,
            "entries": [
                { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": "First Label" },
                { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null },
                { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null }
            ]
        })),
    )
    .await;
    assert_eq!(st1, StatusCode::OK, "{res1}");
    assert_eq!(res1["reauth_required"], false);
    assert_eq!(res1["sessions_revoked"], 0);
    assert_eq!(res1["hash"], hash0);
    let rev1 = must_some(res1["revision"].as_str(), "rev1").to_string();
    assert_ne!(rev1, rev0);

    let (st2, res2) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss2),
        Some(&dep),
        Some(json!({
            "schema_version": 1,
            "expected_revision": rev0,
            "entries": [
                { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": "Second Label" },
                { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null },
                { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null }
            ]
        })),
    )
    .await;
    assert_eq!(st2, StatusCode::CONFLICT, "{res2}");
    assert_eq!(res2["error_code"], "revision_conflict");
    // Verify First Label was preserved and sessions remain alive.
    let (_, rm_after_conflict) = send(
        &office,
        "GET",
        "/api/admin/role-mapping",
        Some(&boss2),
        None,
    )
    .await;
    assert_eq!(rm_after_conflict["revision"], rev1);
    assert_eq!(
        send(&office, "GET", "/api/auth/me", Some(&coord), None)
            .await
            .0,
        StatusCode::OK
    );

    // Precedence: stale revision beats missing ad_sids_json (409 revision_conflict without revoking).
    let legacy_tok = "legacy-v7-mgr-token";
    let legacy_hash = printwork_server::auth::sha256_hex(legacy_tok.as_bytes());
    let legacy_sess = must(
        h.db.create_session(
            &legacy_hash,
            "boss",
            "Boss Legacy",
            RoleCode::Manager,
            "PC-TEST-01",
            NetworkZone::OfficeLan,
            &hash0,
            None, // SQL NULL ad_sids_json from v7
        ),
        "create legacy session",
    );

    let (st_stale_legacy, val_stale_legacy) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(legacy_tok),
        Some(&dep),
        Some(json!({
            "schema_version": 1,
            "expected_revision": "stale-rev",
            "entries": rm_after_conflict["entries"]
        })),
    )
    .await;
    assert_eq!(st_stale_legacy, StatusCode::CONFLICT, "{val_stale_legacy}");
    assert_eq!(val_stale_legacy["error_code"], "revision_conflict");
    let legacy_still_active = must_some(
        must(h.db.get_session_by_id(legacy_sess.id), "read legacy"),
        "legacy row",
    );
    assert!(legacy_still_active.revoked_at.is_none());

    // With current revision, NULL / corrupt / empty ad_sids_json revokes session and returns 401 session_revoked
    // even on label-only PUT (and before 400 validation!).
    for (case_name, bad_sids) in [
        ("null_v7", None),
        ("corrupt_json", Some("{not-json")),
        ("empty_array", Some("[]")),
    ] {
        let tok = format!("bad-sids-tok-{case_name}");
        let th = printwork_server::auth::sha256_hex(tok.as_bytes());
        let sess = must(
            h.db.create_session(
                &th,
                "boss",
                "Boss Bad",
                RoleCode::Manager,
                "PC-TEST-01",
                NetworkZone::OfficeLan,
                &hash0,
                bad_sids,
            ),
            "create bad-sids session",
        );
        let (st, val) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&tok),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev1,
                // Even invalid entries must yield 401 session_revoked before 400!
                "entries": []
            })),
        )
        .await;
        assert_eq!(st, StatusCode::UNAUTHORIZED, "{case_name}: {val}");
        assert_eq!(val["error_code"], "session_revoked");
        let after = must_some(must(h.db.get_session_by_id(sess.id), "read"), "row");
        assert!(after.revoked_at.is_some());
        assert_eq!(after.ad_sids_json, None);
    }

    // Precedence: disk-vs-RAM drift -> 409 role_mapping_drift, beats stale revision, keeps serving RAM.
    let original_disk_bytes = must(std::fs::read(&h.role_mapping_path), "read original disk");
    let drifted = mapping_json_from_pairs(&[(SID_MANAGER_GROUP, "group", "manager")]);
    must(
        std::fs::write(&h.role_mapping_path, drifted.as_bytes()),
        "simulate external disk edit",
    );
    let (st_drift, val_drift) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss1),
        Some(&dep),
        Some(json!({
            "schema_version": 1,
            "expected_revision": "even-stale-rev",
            "entries": rm_after_conflict["entries"]
        })),
    )
    .await;
    assert_eq!(st_drift, StatusCode::CONFLICT, "{val_drift}");
    assert_eq!(val_drift["error_code"], "role_mapping_drift");
    // Disk untouched and server keeps serving RAM snapshot.
    assert_eq!(
        must(std::fs::read(&h.role_mapping_path), "read drifted disk"),
        drifted.as_bytes()
    );
    let (st_me, _) = send(&office, "GET", "/api/auth/me", Some(&coord), None).await;
    assert_eq!(st_me, StatusCode::OK);
    let (_, rm_still_ram) = send(
        &office,
        "GET",
        "/api/admin/role-mapping",
        Some(&boss1),
        None,
    )
    .await;
    assert_eq!(rm_still_ram["revision"], rev1);

    // Restore matching disk bytes, then perform a permission-changing PUT -> revokes only the session
    // whose role cannot be resolved again (the legacy one, without stored SIDs).
    must(
        std::fs::write(&h.role_mapping_path, &original_disk_bytes),
        "restore disk bytes",
    );
    let mut sse_rx = h.events.subscribe();
    let (st_perm, res_perm) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss1),
        Some(&dep),
        Some(json!({
            "schema_version": 1,
            "expected_revision": rev1,
            "entries": [
                { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": "Managers" },
                { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null },
                { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null },
                { "sid": "S-1-5-21-1-2-3-7777", "kind": "user", "role": "coordinator", "display_name_snapshot": "Extra Coord" }
            ]
        })),
    )
    .await;
    assert_eq!(st_perm, StatusCode::OK, "{res_perm}");
    assert_eq!(res_perm["reauth_required"], false);
    assert_eq!(res_perm["sessions_revoked"], 1);
    assert_ne!(res_perm["hash"], hash0);

    // One SessionRevoked event, for the legacy session; its token is rejected with 401 session_revoked.
    let mut revoked_events = Vec::new();
    while let Ok(ev) = sse_rx.try_recv() {
        if ev.event_type == ServerEventType::SessionRevoked {
            revoked_events.push(ev.session_id);
        }
    }
    assert_eq!(revoked_events, [Some(legacy_sess.id)]);
    let (st, val) = send(&office, "GET", "/api/auth/me", Some(legacy_tok), None).await;
    assert_eq!(st, StatusCode::UNAUTHORIZED, "{val}");
    assert_eq!(val["error_code"], "session_revoked");

    for old_tok in [&boss1, &boss2, &coord] {
        let (st, val) = send(&office, "GET", "/api/auth/me", Some(old_tok), None).await;
        assert_eq!(st, StatusCode::OK, "{val}");
    }
    // Every revoked session, and only those, had ad_sids_json cleared to NULL.
    let all_sessions = must(h.db.list_sessions(), "list sessions");
    assert!(
        all_sessions
            .iter()
            .all(|s| s.revoked_at.is_some() == s.ad_sids_json.is_none())
    );

    // Role mapping history recorded both label-only and permission-changing commits.
    let history = must(h.db.list_role_mapping_history(), "history");
    assert_eq!(history.len(), 2);
}

#[tokio::test]
async fn lat0_role_mapping_crash_and_fault_recovery_matrix() {
    // 1. Test hard crash at every hook point and double-restart recovery.
    let crash_points = [
        (HookPoint::BeforeIntentWrite, false, false),
        (HookPoint::AfterIntentWrite, true, false),
        (HookPoint::BeforeRename, true, false),
        (HookPoint::AfterRename, true, false),
        (HookPoint::AfterDirSync, true, false),
        (HookPoint::BeforeCommit, true, false),
        (HookPoint::AfterCommit, true, true),
        (HookPoint::AfterRamPublish, true, true),
        (HookPoint::BeforeCleanup, true, true),
    ];

    for (point, expect_intent_before_restart, expect_committed) in crash_points {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(
            Some(Arc::clone(&hooks)),
            None,
            standard_role_mapping_pairs(),
        );
        let dep = h.deployment_id.to_string();
        let boss = must_some(
            login_via(&office, "boss", "secret").await.1["token"].as_str(),
            "boss",
        )
        .to_string();
        let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
        let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

        hooks.crash_at(point);
        let (st, _) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": [
                    { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": format!("Crash {point:?}") },
                    { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null },
                    { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null }
                ]
            })),
        )
        .await;
        assert_eq!(st, StatusCode::INTERNAL_SERVER_ERROR, "point {point:?}");

        let pending = must(h.db.get_role_mapping_change(), "pending intent");
        assert_eq!(
            pending.is_some(),
            expect_intent_before_restart,
            "intent presence at {point:?}"
        );
        let expected_rev = if let Some(ref p) = pending {
            if expect_committed {
                assert_eq!(p.phase, RoleMappingChangePhase::Committed, "at {point:?}");
                p.new_revision.clone()
            } else {
                assert_eq!(p.phase, RoleMappingChangePhase::Prepared, "at {point:?}");
                p.old_revision.clone()
            }
        } else {
            rev0.clone()
        };

        // Restart #1: recover_role_mapping_change resolves intent and publishes RAM.
        let store_restarted = SharedRoleMappingStore::new(RoleMappingStore::empty());
        let outcome1 = must(
            recover_role_mapping_change(
                &h.db,
                &h.role_mapping_path,
                &StdRoleMappingFs,
                &store_restarted,
            ),
            "restart 1",
        );
        if expect_intent_before_restart {
            assert_eq!(
                outcome1,
                if expect_committed {
                    RoleMappingRecoveryOutcome::RolledForwardToNew
                } else {
                    RoleMappingRecoveryOutcome::RolledBackToOld
                },
                "outcome1 at {point:?}"
            );
        }
        assert!(must(h.db.get_role_mapping_change(), "intent cleared").is_none());

        // Restart #2: idempotent, no pending intent, RAM matches disk, no duplicate audit/history.
        let outcome2 = must(
            recover_role_mapping_change(
                &h.db,
                &h.role_mapping_path,
                &StdRoleMappingFs,
                &store_restarted,
            ),
            "restart 2",
        );
        assert_eq!(outcome2, RoleMappingRecoveryOutcome::NoPendingIntentLoaded);

        let disk_bytes = must(
            std::fs::read(&h.role_mapping_path),
            "read disk after restart",
        );
        let disk_rev = printwork_server::auth::sha256_hex(&disk_bytes);
        assert_eq!(disk_rev, expected_rev, "disk rev at {point:?}");
        assert_eq!(
            must(store_restarted.current(), "ram snap").revision(),
            Some(expected_rev.as_str()),
            "ram rev at {point:?}"
        );

        let audit_updates = must(h.db.list_admin_audit_logs(), "audit")
            .into_iter()
            .filter(|a| a.action_type == "update_role_mapping")
            .count();
        let history_count = must(h.db.list_role_mapping_history(), "history").len();
        if expect_committed {
            assert_eq!(audit_updates, 1, "audit count at {point:?}");
            assert_eq!(history_count, 1, "history count at {point:?}");
        } else {
            assert_eq!(audit_updates, 0, "audit count at {point:?}");
            assert_eq!(history_count, 0, "history count at {point:?}");
        }
    }

    // 2. Stray temp files without DB intent must NEVER overwrite role-mapping.json.
    {
        let (h, _office) = new_office_harness_with_hooks(None, None, standard_role_mapping_pairs());
        let orig_bytes = must(std::fs::read(&h.role_mapping_path), "orig");
        let stray_new = h
            ._root
            .path()
            .join("role-mapping.json.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.new");
        let stray_old = h
            ._root
            .path()
            .join("role-mapping.json.aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.old");
        let bogus = mapping_json_from_pairs(&[(SID_MANAGER_GROUP, "group", "manager")]);
        must(std::fs::write(&stray_new, bogus.as_bytes()), "stray new");
        must(std::fs::write(&stray_old, bogus.as_bytes()), "stray old");

        let restarted = SharedRoleMappingStore::new(RoleMappingStore::empty());
        let outcome = must(
            recover_role_mapping_change(&h.db, &h.role_mapping_path, &StdRoleMappingFs, &restarted),
            "stray recovery",
        );
        assert_eq!(outcome, RoleMappingRecoveryOutcome::NoPendingIntentLoaded);
        assert_eq!(
            must(std::fs::read(&h.role_mapping_path), "after"),
            orig_bytes
        );
    }

    // 3. FaultyRoleMappingFs rename failure triggers inline rollback to old_revision.
    {
        let faulty = FaultyRoleMappingFs::new();
        let (h, office) = new_office_harness_with_hooks(
            None,
            Some(faulty.clone() as Arc<dyn RoleMappingFs>),
            standard_role_mapping_pairs(),
        );
        let dep = h.deployment_id.to_string();
        let boss = must_some(
            login_via(&office, "boss", "secret").await.1["token"].as_str(),
            "boss",
        )
        .to_string();
        let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
        let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

        faulty.fail_next(FsOp::Rename, "simulated EIO on rename");
        let (st, _) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": [
                    { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": "Should Rollback" }
                ]
            })),
        )
        .await;
        assert_eq!(st, StatusCode::INTERNAL_SERVER_ERROR);
        assert!(must(h.db.get_role_mapping_change(), "intent cleaned").is_none());
        let (_, rm_after) =
            send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
        assert_eq!(rm_after["revision"], rev0);
    }

    // 4. Unrecoverable recovery failure fails closed: health loaded=false, login 503, session 401.
    {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(
            Some(Arc::clone(&hooks)),
            None,
            standard_role_mapping_pairs(),
        );
        let dep = h.deployment_id.to_string();
        let boss = must_some(
            login_via(&office, "boss", "secret").await.1["token"].as_str(),
            "boss",
        )
        .to_string();
        let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
        let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

        hooks.crash_at(HookPoint::AfterRename);
        let (st, _) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": [
                    { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": "Corrupt Recovery" }
                ]
            })),
        )
        .await;
        assert_eq!(st, StatusCode::INTERNAL_SERVER_ERROR);

        // Corrupt main file and delete backup so recovery cannot verify old_revision.
        let intent = must_some(must(h.db.get_role_mapping_change(), "intent"), "intent");
        let old_bak = must(
            printwork_server::role_mapping::temp_old_path(
                &h.role_mapping_path,
                &intent.operation_id,
            ),
            "old_bak",
        );
        must(std::fs::remove_file(&old_bak), "remove backup");
        must(
            std::fs::write(&h.role_mapping_path, b"corrupt"),
            "corrupt main",
        );

        let rec = recover_role_mapping_change(
            &h.db,
            &h.role_mapping_path,
            &StdRoleMappingFs,
            &h.state.role_mapping,
        );
        assert!(rec.is_err());

        let (st_h, health) = send(&office, "GET", "/api/health", None, None).await;
        assert_eq!(st_h, StatusCode::OK);
        assert_eq!(health["role_mapping"]["loaded"], false);

        let (st_login, val_login) = login_via(&office, "boss", "secret").await;
        assert_eq!(st_login, StatusCode::SERVICE_UNAVAILABLE);
        assert_eq!(val_login["error_code"], "ad_unavailable");

        let (st_me, val_me) = send(&office, "GET", "/api/auth/me", Some(&boss), None).await;
        assert_eq!(st_me, StatusCode::UNAUTHORIZED);
        assert_eq!(val_me["error_code"], "session_revoked");
    }
}

fn label_only_put_body(rev: &str, label: &str) -> Value {
    json!({
        "schema_version": 1,
        "expected_revision": rev,
        "entries": [
            { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": label },
            { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null },
            { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null }
        ]
    })
}

#[tokio::test]
async fn lat0_role_mapping_put_requires_login_within_15_minutes() {
    let (h, office) = new_office_harness_with_hooks(None, None, standard_role_mapping_pairs());
    let dep = h.deployment_id.to_string();
    let conn = must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "open db",
    );
    let age_session = |token: &str, minutes: i64| {
        must(
            conn.execute(
                "UPDATE sessions SET created_at = created_at - ?1 WHERE token_hash = ?2",
                rusqlite::params![
                    minutes * 60 * 1000,
                    printwork_server::auth::sha256_hex(token.as_bytes())
                ],
            ),
            "age session",
        );
    };
    let old = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "old",
    )
    .to_string();
    let recent = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "recent",
    )
    .to_string();
    age_session(&old, 16);
    age_session(&recent, 14);

    // GET is not gated by login age.
    let (st_get, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&old), None).await;
    assert_eq!(st_get, StatusCode::OK, "{rm0}");
    let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();
    let disk0 = must(std::fs::read(&h.role_mapping_path), "disk before");

    let (st, val) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&old),
        Some(&dep),
        Some(label_only_put_body(&rev0, "Old Session")),
    )
    .await;
    assert_eq!(st, StatusCode::UNAUTHORIZED, "{val}");
    assert_eq!(val["error_code"], "session_revoked");
    let revoked: Option<i64> = must(
        conn.query_row(
            "SELECT revoked_at FROM sessions WHERE token_hash = ?1",
            [printwork_server::auth::sha256_hex(old.as_bytes())],
            |r| r.get(0),
        ),
        "read old session",
    );
    assert!(revoked.is_some());
    assert_eq!(
        must(std::fs::read(&h.role_mapping_path), "disk after"),
        disk0
    );
    let (_, rm_after) = send(
        &office,
        "GET",
        "/api/admin/role-mapping",
        Some(&recent),
        None,
    )
    .await;
    assert_eq!(rm_after["revision"], rev0);
    assert!(must(h.db.list_role_mapping_history(), "history").is_empty());

    let (st_ok, val_ok) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&recent),
        Some(&dep),
        Some(label_only_put_body(&rev0, "Recent Session")),
    )
    .await;
    assert_eq!(st_ok, StatusCode::OK, "{val_ok}");
}

#[tokio::test]
async fn lat0_role_mapping_put_recovers_leftover_committed_intent_without_restart() {
    let hooks = TestHooks::new();
    let (h, office) = new_office_harness_with_hooks(
        Some(Arc::clone(&hooks)),
        None,
        standard_role_mapping_pairs(),
    );
    let dep = h.deployment_id.to_string();
    let boss = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "boss",
    )
    .to_string();
    let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
    let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

    // Committed intent stays behind, as when its delete fails after commit.
    hooks.crash_at(HookPoint::BeforeCleanup);
    let (st1, _) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss),
        Some(&dep),
        Some(label_only_put_body(&rev0, "First")),
    )
    .await;
    assert_eq!(st1, StatusCode::INTERNAL_SERVER_ERROR);
    let pending = must_some(must(h.db.get_role_mapping_change(), "intent"), "intent");
    assert_eq!(pending.phase, RoleMappingChangePhase::Committed);
    let (_, rm1) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
    let rev1 = must_some(rm1["revision"].as_str(), "rev1").to_string();
    assert_eq!(rev1, pending.new_revision);

    let (st2, res2) = send_with_dep(
        &office,
        "PUT",
        "/api/admin/role-mapping",
        Some(&boss),
        Some(&dep),
        Some(label_only_put_body(&rev1, "Second")),
    )
    .await;
    assert_eq!(st2, StatusCode::OK, "{res2}");
    assert!(must(h.db.get_role_mapping_change(), "intent cleared").is_none());
    let disk = must(std::fs::read(&h.role_mapping_path), "read disk");
    assert_eq!(
        res2["revision"],
        printwork_server::auth::sha256_hex(&disk).as_str()
    );
    assert_eq!(must(h.db.list_role_mapping_history(), "history").len(), 2);
    let leftovers = must(std::fs::read_dir(h._root.path()), "list dir")
        .filter_map(Result::ok)
        .filter(|e| {
            let name = e.file_name().to_string_lossy().into_owned();
            name.starts_with("role-mapping.json.")
                && (name.ends_with(".old") || name.ends_with(".new"))
        })
        .count();
    assert_eq!(leftovers, 0);
}

#[tokio::test]
async fn lat0_role_mapping_put_aborts_with_drift_when_disk_changes_before_rename() {
    let hooks = TestHooks::new();
    let (h, office) = new_office_harness_with_hooks(
        Some(Arc::clone(&hooks)),
        None,
        standard_role_mapping_pairs(),
    );
    let dep = h.deployment_id.to_string();
    let boss = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "boss",
    )
    .to_string();
    let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
    let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

    let gate = hooks.pause_at(HookPoint::BeforeRename);
    let office_cl = office.clone();
    let boss_cl = boss.clone();
    let dep_cl = dep.clone();
    let body = label_only_put_body(&rev0, "Never Written");
    let put = tokio::spawn(async move {
        send_with_dep(
            &office_cl,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss_cl),
            Some(&dep_cl),
            Some(body),
        )
        .await
    });
    gate.wait_reached().await;
    // Backup must hold the bytes checked against RAM, not a later disk read.
    let intent = must_some(must(h.db.get_role_mapping_change(), "intent"), "intent");
    let old_bak = must(
        printwork_server::role_mapping::temp_old_path(&h.role_mapping_path, &intent.operation_id),
        "old_bak",
    );
    let original = must(std::fs::read(&h.role_mapping_path), "original");
    assert_eq!(must(std::fs::read(&old_bak), "read backup"), original);
    let edited = mapping_json_from_pairs(&[
        (SID_MANAGER_GROUP, "group", "manager"),
        (SID_COORDINATOR_GROUP, "group", "coordinator"),
    ]);
    must(
        std::fs::write(&h.role_mapping_path, edited.as_bytes()),
        "edit disk",
    );
    gate.release();

    let (st, val) = must(put.await, "put task");
    assert_eq!(st, StatusCode::CONFLICT, "{val}");
    assert_eq!(val["error_code"], "role_mapping_drift");
    assert_eq!(
        must(std::fs::read(&h.role_mapping_path), "disk after"),
        edited.as_bytes()
    );
    assert!(must(h.db.get_role_mapping_change(), "intent cleared").is_none());
    assert!(!old_bak.exists());
    let (_, rm_after) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
    assert_eq!(rm_after["revision"], rev0);
    assert!(must(h.db.list_role_mapping_history(), "history").is_empty());
}

#[tokio::test]
async fn lat0_role_mapping_two_parallel_puts_let_exactly_one_through() {
    let hooks = TestHooks::new();
    let (h, office) = new_office_harness_with_hooks(
        Some(Arc::clone(&hooks)),
        None,
        standard_role_mapping_pairs(),
    );
    let dep = h.deployment_id.to_string();
    let boss = must_some(
        login_via(&office, "boss", "secret").await.1["token"].as_str(),
        "boss",
    )
    .to_string();
    let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
    let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

    let put = |label: &str| {
        let (office, boss, dep) = (office.clone(), boss.clone(), dep.clone());
        let body = label_only_put_body(&rev0, label);
        tokio::spawn(async move {
            send_with_dep(
                &office,
                "PUT",
                "/api/admin/role-mapping",
                Some(&boss),
                Some(&dep),
                Some(body),
            )
            .await
        })
    };
    // The first PUT stands between its checks and its write while the second one arrives.
    let gate = hooks.pause_at(HookPoint::BeforeIntentWrite);
    let first = put("First Label");
    gate.wait_reached().await;
    let second = put("Second Label");
    tokio::time::sleep(std::time::Duration::from_millis(200)).await;
    assert!(!second.is_finished(), "the second PUT must wait its turn");
    gate.release();

    let (st1, val1) = must(first.await, "first put");
    let (st2, val2) = must(second.await, "second put");
    assert_eq!(st1, StatusCode::OK, "{val1}");
    assert_eq!(st2, StatusCode::CONFLICT, "{val2}");
    assert_eq!(val2["error_code"], "revision_conflict");

    let (_, after) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
    assert_eq!(after["revision"], val1["revision"]);
    let on_disk = must(
        std::fs::read_to_string(&h.role_mapping_path),
        "mapping file",
    );
    assert!(on_disk.contains("First Label") && !on_disk.contains("Second Label"));
    assert_eq!(must(h.db.list_role_mapping_history(), "history").len(), 1);
    assert!(must(h.db.get_role_mapping_change(), "intent").is_none());
}

#[tokio::test]
async fn lat0_after_auth_session_race_across_write_families() {
    // Helper: pause a coordinator write at AfterAuthSession, run permission-changing PUT,
    // release the paused write -> must return 401 session_revoked with zero side effects.
    let cases = [
        "batch_draft",
        "manual_draft",
        "dropzone_stage",
        "catalog_create",
        "settings_put",
        "monthly_finalize",
        "publish_dropzone",
        "order_edit",
        "order_complete",
        "replace_file",
        "printer_materials",
        "session_revoke",
    ];

    for case in cases {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(
            Some(Arc::clone(&hooks)),
            None,
            standard_role_mapping_pairs(),
        );
        let (p1, _p2, m1, _m2) = h.seed_catalogs();
        let dep = h.deployment_id.to_string();

        let boss = must_some(
            login_via(&office, "boss", "secret").await.1["token"].as_str(),
            "boss",
        )
        .to_string();
        let coord = must_some(
            login_via(&office, "coord1", "secret").await.1["token"].as_str(),
            "coord",
        )
        .to_string();

        // Prepare dropzone file and an unpublished draft if needed.
        must(
            std::fs::write(h.dropzone_dir.join("race.tif"), b"race-data"),
            "write dz",
        );
        must(
            std::fs::write(h.dropzone_dir.join("race2.tif"), b"race-data-2"),
            "write dz 2",
        );
        let needs_order = [
            "publish_dropzone",
            "order_edit",
            "order_complete",
            "replace_file",
        ];
        let order_id = if needs_order.contains(&case) {
            let (st, created) = send(
                &office,
                "POST",
                "/api/orders/batch-draft",
                Some(&coord),
                Some(json!({
                    "dropzone_rel_paths": ["race.tif"],
                    "common": {
                        "customer_name": "Race Cust",
                        "performer_username": "in01",
                        "received_date": "2026-12-25",
                        "printer_id": p1,
                        "material_id": m1,
                        "width_mm": 1000,
                        "height_mm": 1000,
                        "quantity": 1
                    }
                })),
            )
            .await;
            assert_eq!(st, StatusCode::CREATED, "{created}");
            Some(must_some(
                created["items"][0]["order"]["id"].as_i64(),
                "draft id",
            ))
        } else {
            None
        };
        let mut order_rev = 1;
        if case == "order_complete" || case == "replace_file" {
            let oid = must_some(order_id, "oid");
            let (st, published) = send(
                &office,
                "POST",
                &format!("/api/orders/{oid}/publish"),
                Some(&coord),
                Some(json!({ "expected_revision": 1 })),
            )
            .await;
            assert_eq!(st, StatusCode::OK, "{published}");
            order_rev = must_some(
                published["order"]["revision"].as_i64(),
                "published revision",
            );
        }
        let matrix_uri = format!("/api/catalogs/printers/{p1}/materials");
        let (_, matrix) = send(&office, "GET", &matrix_uri, Some(&coord), None).await;
        let matrix_token = matrix["read_token"].clone();
        let conn = must(
            rusqlite::Connection::open(h._root.path().join("printwork.db")),
            "open db",
        );
        let coord_session: i64 = must(
            conn.query_row(
                "SELECT id FROM sessions WHERE username = 'coord1'",
                [],
                |row| row.get(0),
            ),
            "coord session",
        );
        // Everything a write family could leave behind, audit rows included.
        let traces = || -> String {
            must(
                conn.query_row(
                    "SELECT (SELECT COUNT(*) FROM orders) || '/' || (SELECT TOTAL(revision) FROM orders)
                        || '/' || (SELECT COUNT(*) FROM order_events)
                        || '/' || (SELECT COUNT(*) FROM order_file_versions)
                        || '/' || (SELECT COUNT(*) FROM printer_materials)
                        || '/' || (SELECT COUNT(*) FROM admin_audit_log)",
                    [],
                    |row| row.get(0),
                ),
                "traces",
            )
        };

        let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
        let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

        // Arm one-shot pause at AfterAuthSession for the target write request.
        let gate = hooks.pause_at(HookPoint::AfterAuthSession);
        let office_cl = office.clone();
        let actor_tok = if ["settings_put", "order_complete", "session_revoke"].contains(&case) {
            boss.clone()
        } else {
            coord.clone()
        };
        let mut rx = h.events.subscribe();

        let write_handle = tokio::spawn(async move {
            match case {
                "batch_draft" => {
                    send(
                        &office_cl,
                        "POST",
                        "/api/orders/batch-draft",
                        Some(&actor_tok),
                        Some(json!({ "dropzone_rel_paths": ["race.tif"], "common": {} })),
                    )
                    .await
                }
                "manual_draft" => {
                    send(
                        &office_cl,
                        "POST",
                        "/api/orders",
                        Some(&actor_tok),
                        Some(json!({ "customer_name": "Blocked Draft" })),
                    )
                    .await
                }
                "dropzone_stage" => {
                    send(
                        &office_cl,
                        "POST",
                        "/api/dropzone/files",
                        Some(&actor_tok),
                        Some(json!({ "rel_paths": ["race.tif"] })),
                    )
                    .await
                }
                "catalog_create" => {
                    send(
                        &office_cl,
                        "POST",
                        "/api/catalogs/post-processes",
                        Some(&actor_tok),
                        Some(json!({ "name": "Blocked PP" })),
                    )
                    .await
                }
                "settings_put" => {
                    send(
                        &office_cl,
                        "PUT",
                        "/api/admin/settings",
                        Some(&actor_tok),
                        Some(json!({ "file_retention_days": 3 })),
                    )
                    .await
                }
                "monthly_finalize" => {
                    send(
                        &office_cl,
                        "POST",
                        "/api/reports/monthly/2026-12/finalize",
                        Some(&actor_tok),
                        None,
                    )
                    .await
                }
                "publish_dropzone" => {
                    let oid = must_some(order_id, "oid");
                    send(
                        &office_cl,
                        "POST",
                        &format!("/api/orders/{oid}/publish"),
                        Some(&actor_tok),
                        Some(json!({ "expected_revision": 1 })),
                    )
                    .await
                }
                "order_edit" => {
                    let oid = must_some(order_id, "oid");
                    send(
                        &office_cl,
                        "PATCH",
                        &format!("/api/orders/{oid}"),
                        Some(&actor_tok),
                        Some(json!({ "expected_revision": order_rev, "customer_name": "Blocked Edit" })),
                    )
                    .await
                }
                "order_complete" => {
                    let oid = must_some(order_id, "oid");
                    send(
                        &office_cl,
                        "POST",
                        &format!("/api/orders/{oid}/complete"),
                        Some(&actor_tok),
                        Some(json!({ "expected_revision": order_rev })),
                    )
                    .await
                }
                "replace_file" => {
                    let oid = must_some(order_id, "oid");
                    send(
                        &office_cl,
                        "POST",
                        &format!("/api/orders/{oid}/replace-file"),
                        Some(&actor_tok),
                        Some(json!({
                            "expected_revision": order_rev,
                            "dropzone_rel_path": "race2.tif",
                            "reason_code": "customer_file_updated"
                        })),
                    )
                    .await
                }
                "printer_materials" => {
                    send(
                        &office_cl,
                        "PUT",
                        &matrix_uri,
                        Some(&actor_tok),
                        Some(json!({ "material_ids": [], "expected_token": matrix_token })),
                    )
                    .await
                }
                "session_revoke" => {
                    send(
                        &office_cl,
                        "POST",
                        &format!("/api/admin/sessions/{coord_session}/revoke"),
                        Some(&actor_tok),
                        None,
                    )
                    .await
                }
                _ => panic!("unknown case"),
            }
        });

        gate.wait_reached().await;

        // While the target write is paused right after AuthSession, run a PUT that takes its actor's role:
        // coordinators become operators. The paused manager's session has no SIDs to keep it.
        let conn = must(
            rusqlite::Connection::open(h._root.path().join("printwork.db")),
            "open db",
        );
        must(
            conn.execute(
                "UPDATE sessions SET ad_sids_json = NULL WHERE token_hash = ?1",
                [printwork_server::auth::sha256_hex(boss.as_bytes())],
            ),
            "drop stored SIDs",
        );
        let boss_put_tok = must_some(
            login_via(&office, "boss", "secret").await.1["token"].as_str(),
            "boss put",
        )
        .to_string();
        let (st_put, val_put) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss_put_tok),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": [
                    { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": "Mgr" },
                    { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null },
                    { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null }
                ]
            })),
        )
        .await;
        assert_eq!(st_put, StatusCode::OK, "PUT during {case}: {val_put}");
        assert_eq!(val_put["reauth_required"], false);

        // Drain the SessionRevoked events emitted by PUT.
        while rx.try_recv().is_ok() {}
        let traces_before = traces();

        // Release paused write -> must fail inside BEGIN IMMEDIATE with 401 session_revoked!
        gate.release();
        let (st_w, val_w) = must(write_handle.await, "write task");
        assert_eq!(st_w, StatusCode::UNAUTHORIZED, "{case}: {val_w}");
        assert_eq!(val_w["error_code"], "session_revoked", "{case}");

        // Zero business events emitted after release.
        assert!(rx.try_recv().is_err(), "{case} emitted unexpected event");
        assert_eq!(traces(), traces_before, "{case} left rows behind");

        // Verify zero side effects for each write family.
        match case {
            "batch_draft" | "manual_draft" => {
                let list = must(
                    h.db.list_orders(
                        &printwork_server::domain::ActorScope::Manager("boss".to_string()),
                        &Default::default(),
                    ),
                    "list orders",
                );
                assert!(list.items.is_empty(), "{case} should not create orders");
            }
            "dropzone_stage" => {
                assert!(must(h.db.list_dropzone_items(), "dz").is_empty());
            }
            "catalog_create" => {
                assert!(must(h.db.list_post_processes(), "pp").is_empty());
            }
            "settings_put" => {
                assert_eq!(must(h.db.get_file_retention_days(), "ret"), 14);
            }
            "monthly_finalize" => {
                let view = must(h.db.get_monthly_reports("2026-12"), "reports");
                assert!(view.reports.is_empty());
            }
            "publish_dropzone" => {
                let oid = must_some(order_id, "oid");
                let detail = must(
                    h.db.get_order_detail(
                        oid,
                        &printwork_server::domain::ActorScope::Manager("boss".to_string()),
                    ),
                    "detail",
                );
                assert!(detail.order.published_at.is_none());
                assert!(
                    !h.backend.recycled().is_empty(),
                    "rolled back file must be recycled"
                );
                assert!(must(h.db.list_pending_recycle_paths(), "pending").is_empty());
            }
            "replace_file" => {
                assert!(
                    !h.backend.recycled().is_empty(),
                    "rolled back file must be recycled"
                );
                assert!(must(h.db.list_pending_recycle_paths(), "pending").is_empty());
            }
            _ => {}
        }
    }

    // Label-only PUT during paused write MUST allow the paused write to succeed!
    {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(
            Some(Arc::clone(&hooks)),
            None,
            standard_role_mapping_pairs(),
        );
        let dep = h.deployment_id.to_string();
        let boss = must_some(
            login_via(&office, "boss", "secret").await.1["token"].as_str(),
            "boss",
        )
        .to_string();
        let coord = must_some(
            login_via(&office, "coord1", "secret").await.1["token"].as_str(),
            "coord",
        )
        .to_string();
        let (_, rm0) = send(&office, "GET", "/api/admin/role-mapping", Some(&boss), None).await;
        let rev0 = must_some(rm0["revision"].as_str(), "rev0").to_string();

        let gate = hooks.pause_at(HookPoint::AfterAuthSession);
        let office_cl = office.clone();
        let coord_cl = coord.clone();
        let write_handle = tokio::spawn(async move {
            send(
                &office_cl,
                "POST",
                "/api/orders",
                Some(&coord_cl),
                Some(json!({ "customer_name": "Allowed After Label Put" })),
            )
            .await
        });
        gate.wait_reached().await;

        let (st_put, val_put) = send_with_dep(
            &office,
            "PUT",
            "/api/admin/role-mapping",
            Some(&boss),
            Some(&dep),
            Some(json!({
                "schema_version": 1,
                "expected_revision": rev0,
                "entries": [
                    { "sid": SID_MANAGER_GROUP, "kind": "group", "role": "manager", "display_name_snapshot": "Renamed Only" },
                    { "sid": SID_COORDINATOR_GROUP, "kind": "group", "role": "coordinator", "display_name_snapshot": null },
                    { "sid": SID_OPERATOR_GROUP, "kind": "group", "role": "operator", "display_name_snapshot": null }
                ]
            })),
        )
        .await;
        assert_eq!(st_put, StatusCode::OK, "{val_put}");
        assert_eq!(val_put["reauth_required"], false);

        gate.release();
        let (st_w, val_w) = must(write_handle.await, "write task");
        assert_eq!(st_w, StatusCode::CREATED, "{val_w}");
    }
}

#[tokio::test]
async fn lat0_publish_intent_crash_ambiguous_rename_and_concurrent_cancel() {
    // 1. Crash after rename before commit -> startup run_pending_recycle_pass recycles orphan.
    {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(
            Some(Arc::clone(&hooks)),
            None,
            standard_role_mapping_pairs(),
        );
        let (p1, _p2, m1, _m2) = h.seed_catalogs();
        let coord = must_some(
            login_via(&office, "coord1", "secret").await.1["token"].as_str(),
            "coord",
        )
        .to_string();
        must(
            std::fs::write(h.dropzone_dir.join("crashpub.tif"), b"pub-bytes"),
            "dz",
        );
        let (_, batch) = send(
            &office,
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": ["crashpub.tif"],
                "common": {
                    "customer_name": "Crash Pub",
                    "performer_username": "in01",
                    "received_date": "2026-12-25",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 1
                }
            })),
        )
        .await;
        let oid = must_some(batch["items"][0]["order"]["id"].as_i64(), "oid");

        hooks.crash_at(HookPoint::BeforeCommit);
        let (st, _) = send(
            &office,
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": 1 })),
        )
        .await;
        assert_eq!(st, StatusCode::INTERNAL_SERVER_ERROR);

        let pending = must(h.db.list_pending_recycle_paths(), "pending after crash");
        assert_eq!(pending.len(), 1);
        assert_eq!(pending[0].kind, "publish_intent");
        assert_eq!(pending[0].hold_reason, None);
        assert!(h.sanxuat_dir.join(&pending[0].file_rel_path).is_file());

        // Startup cleanup pass moves orphan to #recycle and clears intent.
        let recycled = must(
            run_pending_recycle_pass(&h.db, &h.files, &h.sanxuat_dir).await,
            "startup recycle pass",
        );
        assert_eq!(recycled, 1);
        assert!(!h.sanxuat_dir.join(&pending[0].file_rel_path).exists());
        assert!(must(h.db.list_pending_recycle_paths(), "pending empty").is_empty());
    }

    // 2. Ambiguous rename on replace_file keeps old file & version, holds publish_intent with
    //    hold_reason, and EVERY cleanup pass skips it.
    {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(
            Some(Arc::clone(&hooks)),
            None,
            standard_role_mapping_pairs(),
        );
        let (p1, _p2, m1, _m2) = h.seed_catalogs();
        let coord = must_some(
            login_via(&office, "coord1", "secret").await.1["token"].as_str(),
            "coord",
        )
        .to_string();
        must(
            std::fs::write(h.dropzone_dir.join("v1.tif"), b"v1-bytes"),
            "v1",
        );
        must(
            std::fs::write(h.dropzone_dir.join("v2.tif"), b"v2-bytes"),
            "v2",
        );

        let (_, batch) = send(
            &office,
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": ["v1.tif"],
                "common": {
                    "customer_name": "Ambiguous Cust",
                    "performer_username": "in01",
                    "received_date": "2026-12-25",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 1
                }
            })),
        )
        .await;
        let oid = must_some(batch["items"][0]["order"]["id"].as_i64(), "oid");
        let (st_pub, pub_detail) = send(
            &office,
            "POST",
            &format!("/api/orders/{oid}/publish"),
            Some(&coord),
            Some(json!({ "expected_revision": 1 })),
        )
        .await;
        assert_eq!(st_pub, StatusCode::OK, "{pub_detail}");
        let v1_rel = must_some(pub_detail["order"]["file_rel_path"].as_str(), "v1_rel").to_string();
        let rev_after_pub = must_some(pub_detail["order"]["revision"].as_i64(), "rev");

        // Trigger ambiguous rename during replace-file.
        h.backend.set_ambiguous_rename_next(true);
        let (st_rep, _) = send(
            &office,
            "POST",
            &format!("/api/orders/{oid}/replace-file"),
            Some(&coord),
            Some(json!({
                "expected_revision": rev_after_pub,
                "dropzone_rel_path": "v2.tif",
                "reason_code": "customer_file_updated"
            })),
        )
        .await;
        assert_eq!(st_rep, StatusCode::INTERNAL_SERVER_ERROR);

        // Old v1 file and order remain untouched; v2 publish_intent has hold_reason set.
        let (_, still_v1) = send(
            &office,
            "GET",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            None,
        )
        .await;
        assert_eq!(still_v1["order"]["file_version"], 1);
        assert_eq!(still_v1["order"]["file_rel_path"], v1_rel);
        assert!(h.sanxuat_dir.join(&v1_rel).is_file());

        let held = must(h.db.list_pending_recycle_paths(), "held list");
        assert_eq!(held.len(), 1);
        assert!(
            held[0]
                .hold_reason
                .as_deref()
                .is_some_and(|r| r.contains("ambiguous_rename"))
        );
        let held_path = held[0].file_rel_path.clone();
        assert!(h.sanxuat_dir.join(&held_path).is_file());

        // Every cleanup pass must skip the held row and preserve the file.
        assert_eq!(
            must(
                run_pending_recycle_pass(&h.db, &h.files, &h.sanxuat_dir).await,
                "pending pass"
            ),
            0
        );
        assert_eq!(
            must(
                run_old_version_recycle_pass(&h.db, &h.files, &h.nas_probe, 0).await,
                "old ver"
            ),
            0
        );
        assert_eq!(
            must(
                run_retention_recycle_pass(&h.db, &h.files).await,
                "retention"
            ),
            0
        );
        assert!(h.sanxuat_dir.join(&held_path).is_file());
        assert_eq!(
            must(h.db.list_pending_recycle_paths(), "still held").len(),
            1
        );
    }

    // 3. Concurrent publish_order (paused at BeforeSmbRename) and cancel_order ->
    //    no published order ever points to a file inside #recycle.
    {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(
            Some(Arc::clone(&hooks)),
            None,
            standard_role_mapping_pairs(),
        );
        let (p1, _p2, m1, _m2) = h.seed_catalogs();
        let coord = must_some(
            login_via(&office, "coord1", "secret").await.1["token"].as_str(),
            "coord",
        )
        .to_string();
        must(
            std::fs::write(h.dropzone_dir.join("conc.tif"), b"conc"),
            "dz",
        );
        let (_, batch) = send(
            &office,
            "POST",
            "/api/orders/batch-draft",
            Some(&coord),
            Some(json!({
                "dropzone_rel_paths": ["conc.tif"],
                "common": {
                    "customer_name": "Concurrent Cancel",
                    "performer_username": "in01",
                    "received_date": "2026-12-25",
                    "printer_id": p1,
                    "material_id": m1,
                    "width_mm": 1000,
                    "height_mm": 1000,
                    "quantity": 1
                }
            })),
        )
        .await;
        let oid = must_some(batch["items"][0]["order"]["id"].as_i64(), "oid");

        let gate = hooks.pause_at(HookPoint::BeforeSmbRename);
        let office_pub = office.clone();
        let coord_pub = coord.clone();
        let pub_handle = tokio::spawn(async move {
            send(
                &office_pub,
                "POST",
                &format!("/api/orders/{oid}/publish"),
                Some(&coord_pub),
                Some(json!({ "expected_revision": 1 })),
            )
            .await
        });

        gate.wait_reached().await;

        // While publish is paused holding transfer_lock before SMB rename, cancel the draft!
        let (st_cancel, val_cancel) = send(
            &office,
            "POST",
            &format!("/api/orders/{oid}/cancel"),
            Some(&coord),
            Some(json!({ "expected_revision": 1, "reason_code": "customer_cancelled" })),
        )
        .await;
        assert_eq!(st_cancel, StatusCode::OK, "{val_cancel}");

        // Release publish: rename completes, commit sees revision/status conflict, rolls back to #recycle!
        gate.release();
        let (st_pub, val_pub) = must(pub_handle.await, "publish task");
        assert_eq!(st_pub, StatusCode::CONFLICT, "{val_pub}");
        assert_eq!(val_pub["error_code"], "revision_conflict");

        let (_, final_order) = send(
            &office,
            "GET",
            &format!("/api/orders/{oid}"),
            Some(&coord),
            None,
        )
        .await;
        assert_eq!(final_order["order"]["status"], "cancelled");
        assert!(final_order["order"]["published_at"].is_null());
        assert!(!h.backend.recycled().is_empty());
    }
}

/// ADR #211: one signed-in PC. Every request carries its device id and the deployment header.
struct Pc<'a> {
    h: &'a TestHarness,
    device: &'static str,
    token: String,
}

impl<'a> Pc<'a> {
    async fn login(h: &'a TestHarness, username: &str, device: &'static str) -> Self {
        let mut pc = Self {
            h,
            device,
            token: String::new(),
        };
        let body = json!({ "username": username, "password": "secret" });
        let session = pc.ok("POST", "/api/auth/login", Some(body)).await;
        pc.token = must_some(session["token"].as_str(), "token").to_string();
        pc
    }

    fn request(&self, method: &str, uri: &str, body: Option<Value>) -> Request<Body> {
        must(
            Request::builder()
                .method(method)
                .uri(uri)
                .header("X-PrintWork-Client-Version", "1.0.0")
                .header("X-PrintWork-Device-Id", self.device)
                .header(
                    "X-PrintWork-Deployment-Id",
                    self.h.deployment_id.to_string(),
                )
                .header(header::AUTHORIZATION, format!("Bearer {}", self.token))
                .header(header::CONTENT_TYPE, "application/json")
                .body(body.map_or_else(Body::empty, |b| Body::from(b.to_string()))),
            "build request",
        )
    }

    async fn send(&self, method: &str, uri: &str, body: Option<Value>) -> (StatusCode, Value) {
        let req = self.request(method, uri, body);
        let resp = must(self.h.router.clone().oneshot(req).await, "oneshot");
        let status = resp.status();
        let bytes = must(resp.into_body().collect().await, "collect").to_bytes();
        (
            status,
            serde_json::from_slice(&bytes).unwrap_or(Value::Null),
        )
    }

    async fn ok(&self, method: &str, uri: &str, body: Option<Value>) -> Value {
        let (status, value) = self.send(method, uri, body).await;
        assert!(status.is_success(), "{method} {uri} -> {status}: {value}");
        value
    }

    async fn detail(&self, id: i64) -> Value {
        self.ok("GET", &format!("/api/orders/{id}"), None).await
    }

    async fn list_item(&self, uri: &str, id: i64) -> Value {
        let page = self.ok("GET", uri, None).await;
        let items = must_some(page["items"].as_array(), "items");
        must_some(items.iter().find(|i| i["id"] == id), "listed order").clone()
    }

    async fn ack(&self, items: Vec<Value>) -> Vec<Value> {
        let body = Some(json!({ "items": items }));
        let response = self.ok("POST", "/api/deliveries/ack", body).await;
        must_some(response["results"].as_array(), "results").clone()
    }

    /// Creates and publishes `count` orders for `performer`.
    async fn publish(
        &self,
        performer: &str,
        count: usize,
        printer: i64,
        material: i64,
    ) -> Vec<i64> {
        let files: Vec<String> = (0..count)
            .map(|_| format!("{}.tif", uuid::Uuid::new_v4().simple()))
            .collect();
        for file in &files {
            must(
                std::fs::write(self.h.dropzone_dir.join(file), b"tif"),
                "write file",
            );
        }
        let draft = json!({ "dropzone_rel_paths": files, "common": {
            "customer_name": "ACME", "performer_username": performer, "received_date": "2026-12-01",
            "printer_id": printer, "material_id": material, "width_mm": 100, "height_mm": 100, "quantity": 1
        }});
        let drafts = self
            .ok("POST", "/api/orders/batch-draft", Some(draft))
            .await;
        let items: Vec<Value> = must_some(drafts["items"].as_array(), "drafts")
            .iter()
            .map(|d| {
                assert!(d["delivery_summary"].is_null(), "draft: {d}");
                assert_eq!(d["order"]["delivery_seq"], 0);
                json!({ "id": d["order"]["id"], "expected_revision": d["order"]["revision"] })
            })
            .collect();
        let body = Some(json!({ "items": items }));
        let published = self.ok("POST", "/api/orders/batch/publish", body).await;
        let ids: Vec<i64> = must_some(published["succeeded"].as_array(), "succeeded")
            .iter()
            .filter_map(|s| s["id"].as_i64())
            .collect();
        assert_eq!(ids.len(), count, "{published}");
        ids
    }
}

fn ack_item(order_id: i64, my_delivery: &Value, milestone: &str) -> Value {
    json!({
        "delivery_id": my_delivery["delivery_id"], "order_id": order_id,
        "delivery_seq": my_delivery["delivery_seq"], "file_version": my_delivery["file_version"],
        "milestone": milestone
    })
}

fn ack_statuses(results: &[Value]) -> Vec<&str> {
    results
        .iter()
        .filter_map(|r| r["status"].as_str())
        .collect()
}

fn raw_db(h: &TestHarness) -> rusqlite::Connection {
    must(
        rusqlite::Connection::open(h._root.path().join("printwork.db")),
        "raw db",
    )
}

fn count_rows(h: &TestHarness, sql: &str) -> i64 {
    must(raw_db(h).query_row(sql, [], |r| r.get(0)), sql)
}

/// Every event published since the last call.
fn drain(
    rx: &mut tokio::sync::broadcast::Receiver<printwork_server::events::ServerEvent>,
) -> Vec<printwork_server::events::ServerEvent> {
    std::iter::from_fn(|| rx.try_recv().ok()).collect()
}

fn assert_office_only(events: &[printwork_server::events::ServerEvent], ids: &[i64]) {
    assert_eq!(events.len(), 1, "{events:?}");
    assert_eq!(events[0].event_type, ServerEventType::OrdersChanged);
    assert_eq!(events[0].order_ids.as_deref(), Some(ids));
    for (scope, delivered) in [
        (ActorScope::Coordinator("coord1".to_string()), true),
        (ActorScope::Operator("in01".to_string()), false),
        (ActorScope::Operator("in02".to_string()), false),
    ] {
        assert_eq!(
            should_deliver(&events[0], 1, &scope),
            delivered,
            "{scope:?}"
        );
    }
}

#[tokio::test]
async fn adr211_two_pcs_of_one_account_are_tracked_separately_and_shown_per_role() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let pc2 = Pc::login(&h, "in01", "PC-02").await;
    // A second session on the same PC must not create a second row.
    Pc::login(&h, "in01", "PC-02").await;
    let id = boss.publish("in01", 1, p1, m1).await[0];

    let sent = coord.detail(id).await;
    let summary = &sent["delivery_summary"];
    assert_eq!(summary["aggregate_state"], "sent");
    assert_eq!(summary["target_device_count"], 2);
    assert_eq!(summary["delivery_seq"], 1);
    assert_eq!(summary["sent_at"], sent["order"]["last_dispatched_at"]);
    assert!(summary["wave_reason"].is_null());
    assert!(sent["my_delivery"].is_null());
    assert_eq!(sent["deliveries"][0]["device_id"], "PC-01");
    assert_eq!(sent["deliveries"][1]["device_id"], "PC-02");
    assert_eq!(sent["deliveries"][0]["performer_username"], "in01");
    assert!(sent["deliveries"][0].get("delivery_id").is_none());

    let mine1 = pc1.list_item("/api/orders", id).await;
    let mine2 = pc2.detail(id).await;
    assert!(mine1["delivery_summary"].is_null() && mine2["delivery_summary"].is_null());
    assert_eq!(mine2["deliveries"], json!([]));
    assert_eq!(mine1["my_delivery"]["state"], "sent");
    assert_ne!(
        mine1["my_delivery"]["delivery_id"],
        mine2["my_delivery"]["delivery_id"]
    );
    let (d1, d2) = (&mine1["my_delivery"], &mine2["my_delivery"]);

    let mut rx = h.events.subscribe();
    let first = pc1.ack(vec![ack_item(id, d1, "received")]).await;
    assert_eq!(
        first[0],
        json!({
            "delivery_id": d1["delivery_id"], "milestone": "received", "status": "applied",
            "ignored_stale": false, "revision": sent["order"]["revision"],
            "current_file_version": 1, "current_delivery_seq": 1
        })
    );
    assert_office_only(&drain(&mut rx), &[id]);
    let half = coord.list_item("/api/orders", id).await;
    assert_eq!(half["delivery_summary"]["aggregate_state"], "received");
    assert_eq!(half["delivery_summary"]["received_device_count"], 1);
    assert_eq!(half["delivery_summary"]["target_device_count"], 2);
    let received_at = pc1.detail(id).await["my_delivery"]["received_at"].clone();
    assert!(received_at.is_i64());

    // The repeat is idempotent: same timestamp and no event.
    let again = pc1.ack(vec![ack_item(id, d1, "received")]).await;
    assert_eq!(ack_statuses(&again), ["already_applied"]);
    assert!(drain(&mut rx).is_empty());
    assert_eq!(
        pc1.detail(id).await["my_delivery"]["received_at"],
        received_at
    );

    pc2.ack(vec![ack_item(id, d2, "received")]).await;
    let both = coord.detail(id).await;
    assert_eq!(both["delivery_summary"]["received_device_count"], 2);
    assert!(both["order"]["seen_at"].is_null());

    pc1.ack(vec![ack_item(id, d1, "seen")]).await;
    let seen = coord.detail(id).await;
    assert_eq!(seen["delivery_summary"]["aggregate_state"], "seen");
    assert_eq!(seen["delivery_summary"]["seen_device_count"], 1);
    assert_eq!(seen["deliveries"][0]["state"], "seen");
    assert_eq!(seen["deliveries"][1]["state"], "received");
    assert_eq!(seen["order"]["revision"], sent["order"]["revision"]);
    let first_seen_at = seen["order"]["seen_at"].clone();
    assert_eq!(seen["delivery_summary"]["first_seen_at"], first_seen_at);

    // The second PC keeps its own (late) mark; the order keeps the first one.
    tokio::time::sleep(std::time::Duration::from_millis(5)).await;
    let mut late = ack_item(id, d2, "seen");
    late["queued_offline"] = json!(true);
    assert_eq!(ack_statuses(&pc2.ack(vec![late]).await), ["applied"]);
    let all = boss.detail(id).await;
    assert_eq!(all["order"]["seen_at"], first_seen_at);
    assert_eq!(all["delivery_summary"]["seen_device_count"], 2);
    assert_eq!(all["delivery_summary"]["seen_queued_offline"], false);
    assert_eq!(all["deliveries"][1]["seen_queued_offline"], true);
    assert_ne!(all["deliveries"][1]["seen_at"], first_seen_at);

    // The network zone is for managers only.
    assert_eq!(all["deliveries"][0]["last_network_zone"], "workshop_lan");
    assert!(
        coord.detail(id).await["deliveries"][0]
            .get("last_network_zone")
            .is_none()
    );
    let stats = "/api/order-statistics?from=2026-12-01&through=2026-12-01";
    let counted = coord.list_item(stats, id).await;
    assert_eq!(counted["delivery_summary"], all["delivery_summary"]);
    assert_eq!(counted["delivery_seq"], 1);
}

#[tokio::test]
async fn adr211_ack_rejections_write_nothing() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let pc2 = Pc::login(&h, "in01", "PC-02").await;
    // Another operator on the very same PC: the performer check must win over the device check.
    let other = Pc::login(&h, "in02", "PC-01").await;
    let id = boss.publish("in01", 1, p1, m1).await[0];
    let mine = pc1.detail(id).await["my_delivery"].clone();
    let good = ack_item(id, &mine, "received");
    let with = |key: &str, value: Value| {
        let mut item = good.clone();
        item[key] = value;
        item
    };
    let mut rx = h.events.subscribe();

    for (pc, item, status, code) in [
        (
            &pc1,
            with("delivery_id", json!("nope")),
            404,
            "delivery_not_found",
        ),
        (&other, good.clone(), 403, "forbidden_role"),
        (&pc2, good.clone(), 403, "delivery_device_mismatch"),
        (
            &pc1,
            with("order_id", json!(id + 1)),
            400,
            "validation_failed",
        ),
        (
            &pc1,
            with("delivery_seq", json!(2)),
            400,
            "validation_failed",
        ),
        (
            &pc1,
            with("file_version", json!(2)),
            400,
            "validation_failed",
        ),
    ] {
        let result = &pc.ack(vec![item]).await[0];
        assert_eq!(result["status"], "rejected", "{result}");
        assert_eq!(result["status_code"], status, "{result}");
        assert_eq!(result["error_code"], code, "{result}");
        for hidden in ["revision", "current_file_version", "current_delivery_seq"] {
            assert_eq!(result.get(hidden), Some(&Value::Null), "{hidden}: {result}");
        }
    }

    // Whole-request rejections.
    let ack = "/api/deliveries/ack";
    let body = |items: Vec<Value>| Some(json!({ "items": items }));
    for items in [
        vec![],
        vec![good.clone(), good.clone()],
        (0..51)
            .map(|i| with("delivery_id", json!(i.to_string())))
            .collect(),
    ] {
        let (status, err) = pc1.send("POST", ack, body(items)).await;
        assert_eq!(status, StatusCode::BAD_REQUEST, "{err}");
    }
    let (status, err) = boss.send("POST", ack, body(vec![good.clone()])).await;
    assert_eq!(status, StatusCode::FORBIDDEN);
    assert_eq!(err["error_code"], "forbidden_role");
    for missing in ["X-PrintWork-Deployment-Id", "X-PrintWork-Device-Id"] {
        let mut req = pc1.request("POST", ack, body(vec![good.clone()]));
        req.headers_mut().remove(missing);
        let resp = must(h.router.clone().oneshot(req).await, "oneshot");
        assert_eq!(resp.status(), StatusCode::BAD_REQUEST, "{missing}");
    }

    assert!(drain(&mut rx).is_empty());
    let touched = "SELECT COUNT(*) FROM order_deliveries WHERE received_at IS NOT NULL OR seen_at IS NOT NULL";
    assert_eq!(count_rows(&h, touched), 0);

    // One bad item does not block the good one in the same request.
    let mixed = pc1
        .ack(vec![with("delivery_id", json!("nope")), good])
        .await;
    assert_eq!(ack_statuses(&mixed), ["rejected", "applied"]);
}

#[tokio::test]
async fn adr211_every_redispatch_opens_a_wave_and_old_acks_go_stale() {
    let h = TestHarness::new(0);
    let (p1, p2, _, m2) = h.seed_catalogs();
    let post_process = must(
        h.db.create_post_process(
            "Cut",
            1,
            "boss",
            h.seed_db_session_id(),
            NetworkZone::OfficeLan,
        ),
        "post process",
    );
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let ids = boss.publish("in01", 2, p1, m2).await;
    let id = ids[0];
    must(std::fs::write(h.dropzone_dir.join("v2.tif"), b"v2"), "v2");

    // (batch route, method, path, fields, reason of the new wave or None when the wave must stay)
    let steps = [
        (false, "PATCH", "", json!({"customer_name": "New"}), None),
        (
            false,
            "POST",
            "/replace-file",
            json!({"dropzone_rel_path": "v2.tif"}),
            Some("file_replaced"),
        ),
        (
            false,
            "POST",
            "/change-printer",
            json!({"printer_id": p2}),
            Some("printer_changed"),
        ),
        (
            false,
            "PATCH",
            "",
            json!({"quantity": 2}),
            Some("spec_changed"),
        ),
        (false, "POST", "/complete", json!({}), None),
        (false, "POST", "/reopen", json!({}), Some("reopened")),
        (
            true,
            "POST",
            "change-printer",
            json!({"printer_id": p1}),
            Some("printer_changed"),
        ),
        (
            true,
            "POST",
            "patch-fields",
            json!({"notes": "call first"}),
            None,
        ),
        (
            true,
            "POST",
            "patch-fields",
            json!({"post_process_ids": [post_process.id]}),
            Some("spec_changed"),
        ),
        (false, "POST", "/complete", json!({}), None),
        (true, "POST", "reopen", json!({}), Some("reopened")),
    ];
    let mut seq = 1;
    for (batch, method, path, mut body, reason) in steps {
        let step = format!("{path} {body}");
        let before = pc1.detail(id).await["my_delivery"].clone();
        pc1.ack(vec![ack_item(id, &before, "received")]).await;
        let before = pc1.detail(id).await["my_delivery"].clone();
        assert_eq!(before["state"], "received", "{step}");
        let revision = boss.detail(id).await["order"]["revision"].clone();
        let uri = if batch {
            body["items"] = json!([{ "id": id, "expected_revision": revision }]);
            format!("/api/orders/batch/{path}")
        } else {
            body["expected_revision"] = revision;
            format!("/api/orders/{id}{path}")
        };
        let response = boss.ok(method, &uri, Some(body)).await;
        assert!(
            !batch
                || response["succeeded"]
                    .as_array()
                    .is_some_and(|s| s.len() == 1),
            "{step}: {response}"
        );

        let after = pc1.detail(id).await["my_delivery"].clone();
        let Some(reason) = reason else {
            assert_eq!(after, before, "{step} must keep the wave");
            continue;
        };
        seq += 1;
        let office = boss.detail(id).await;
        let summary = &office["delivery_summary"];
        assert_eq!(summary["delivery_seq"], seq, "{step}");
        assert_eq!(summary["wave_reason"], reason, "{step}");
        assert_eq!(summary["aggregate_state"], "sent", "{step}");
        assert_eq!(summary["target_device_count"], 1, "{step}");
        assert_eq!(
            after["file_version"], office["order"]["file_version"],
            "{step}"
        );
        assert_ne!(after["delivery_id"], before["delivery_id"], "{step}");
        // The milestone that was already recorded answers first, the new one is stale.
        let acks = pc1
            .ack(vec![
                ack_item(id, &before, "received"),
                ack_item(id, &before, "seen"),
            ])
            .await;
        assert_eq!(
            ack_statuses(&acks),
            ["already_applied", "ignored_stale"],
            "{step}"
        );
        assert_eq!(acks[1]["ignored_stale"], true);
        assert_eq!(acks[1]["current_delivery_seq"], seq, "{step}");
        assert!(
            boss.detail(id).await["order"]["seen_at"].is_null(),
            "{step}"
        );
        let closed: String = must(
            raw_db(&h).query_row(
                "SELECT superseded_reason FROM order_deliveries WHERE delivery_id = ?1",
                [before["delivery_id"].as_str()],
                |r| r.get(0),
            ),
            "closed row",
        );
        assert_eq!(closed, reason, "{step}");
    }

    // Reassignment, single and batch: the old operator learns nothing about the new state.
    let mine = pc1.detail(id).await["my_delivery"].clone();
    for (batch, performer) in [(false, "in02"), (true, "in01"), (true, "in02")] {
        let revision = boss.detail(id).await["order"]["revision"].clone();
        if batch {
            let body = json!({ "performer_username": performer,
                "items": [{ "id": id, "expected_revision": revision }] });
            boss.ok("POST", "/api/orders/batch/patch-fields", Some(body))
                .await;
        } else {
            let body = json!({ "performer_username": performer, "expected_revision": revision });
            boss.ok("PATCH", &format!("/api/orders/{id}"), Some(body))
                .await;
        }
        seq += 1;
        let office = boss.detail(id).await;
        assert_eq!(office["delivery_summary"]["delivery_seq"], seq);
        assert_eq!(office["delivery_summary"]["wave_reason"], "reassigned");
        // in02 is not signed in anywhere.
        let state = if performer == "in02" {
            "waiting_device"
        } else {
            "sent"
        };
        assert_eq!(office["delivery_summary"]["aggregate_state"], state);
    }
    let gone = pc1.ack(vec![ack_item(id, &mine, "seen")]).await;
    assert_eq!(ack_statuses(&gone), ["ignored_stale"]);
    for hidden in ["revision", "current_file_version", "current_delivery_seq"] {
        assert_eq!(gone[0].get(hidden), Some(&Value::Null), "{hidden}");
    }
    let (status, _) = pc1.send("GET", &format!("/api/orders/{id}"), None).await;
    assert_eq!(status, StatusCode::FORBIDDEN);

    // Cancel then soft delete, single and batch.
    let second = ids[1];
    let mine = pc1.detail(second).await["my_delivery"].clone();
    pc1.ack(vec![ack_item(second, &mine, "received")]).await;
    let first_cancel = |rev: &Value| json!({ "expected_revision": rev });
    let rev = boss.detail(id).await["order"]["revision"].clone();
    boss.ok(
        "POST",
        &format!("/api/orders/{id}/cancel"),
        Some(first_cancel(&rev)),
    )
    .await;
    let rev = boss.detail(second).await["order"]["revision"].clone();
    let items = json!({ "items": [{ "id": second, "expected_revision": rev }] });
    boss.ok("POST", "/api/orders/batch/cancel", Some(items))
        .await;
    let cancelled = boss.detail(second).await;
    assert!(cancelled["delivery_summary"].is_null());
    assert_eq!(cancelled["deliveries"], json!([]));
    assert_eq!(
        pc1.detail(second).await["my_delivery"]["state"],
        "superseded"
    );
    let stale = pc1.ack(vec![ack_item(second, &mine, "seen")]).await;
    assert_eq!(ack_statuses(&stale), ["ignored_stale"]);
    assert_eq!(stale[0]["revision"], cancelled["order"]["revision"]);
    let open = "SELECT COUNT(*) FROM order_deliveries WHERE superseded_at IS NULL";
    assert_eq!(count_rows(&h, open), 0);
    let by_cancel = "SELECT COUNT(*) FROM order_deliveries WHERE superseded_reason = 'cancelled'";
    assert_eq!(count_rows(&h, by_cancel), 1);

    let rev = boss.detail(id).await["order"]["revision"].clone();
    boss.ok(
        "POST",
        &format!("/api/orders/{id}/soft-delete"),
        Some(first_cancel(&rev)),
    )
    .await;
    let items =
        json!({ "items": [{ "id": second, "expected_revision": cancelled["order"]["revision"] }] });
    boss.ok("POST", "/api/orders/batch/soft-delete", Some(items))
        .await;
    let deleted = pc1.ack(vec![ack_item(second, &mine, "seen")]).await;
    assert_eq!(ack_statuses(&deleted), ["ignored_stale"]);
    assert_eq!(deleted[0].get("revision"), Some(&Value::Null));
    let by_delete =
        "SELECT COUNT(*) FROM order_deliveries WHERE superseded_reason = 'soft_deleted'";
    assert_eq!(count_rows(&h, by_delete), 1);
}

#[tokio::test]
async fn adr211_done_order_still_records_the_pc_that_was_off() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let pc2 = Pc::login(&h, "in01", "PC-02").await;
    let id = boss.publish("in01", 1, p1, m1).await[0];
    let late = pc2.detail(id).await["my_delivery"].clone();
    let revision = pc1.detail(id).await["order"]["revision"].clone();
    let complete = |rev: &Value| Some(json!({ "expected_revision": rev }));
    let done = pc1
        .ok(
            "POST",
            &format!("/api/orders/{id}/complete"),
            complete(&revision),
        )
        .await;
    assert_eq!(done["my_delivery"]["state"], "sent");

    // Completing keeps the wave open, so the summary still counts both PCs.
    let office = boss.detail(id).await;
    assert_eq!(office["delivery_summary"]["aggregate_state"], "sent");
    assert_eq!(office["delivery_summary"]["target_device_count"], 2);

    let mut seen = ack_item(id, &late, "seen");
    seen["queued_offline"] = json!(true);
    assert_eq!(ack_statuses(&pc2.ack(vec![seen]).await), ["applied"]);
    let office = boss.detail(id).await;
    assert_eq!(office["deliveries"][1]["state"], "seen");
    assert_eq!(office["delivery_summary"]["seen_queued_offline"], true);
    assert!(office["order"]["seen_at"].is_null());
    assert_eq!(office["order"]["revision"], done["order"]["revision"]);

    // A PC that signs in after completion gets no row for it.
    let pc3 = Pc::login(&h, "in01", "PC-03").await;
    assert!(pc3.detail(id).await["my_delivery"].is_null());

    // Done without any PC and without a seen mark shows nothing.
    let unseen = boss.publish("in02", 1, p1, m1).await[0];
    let revision = boss.detail(unseen).await["order"]["revision"].clone();
    let done = boss
        .ok(
            "POST",
            &format!("/api/orders/{unseen}/complete"),
            complete(&revision),
        )
        .await;
    assert!(done["delivery_summary"].is_null());
}

#[tokio::test]
async fn adr211_late_pc_catches_up_and_reads_never_fail_on_it() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let id = boss.publish("in01", 1, p1, m1).await[0];
    let waiting = boss.detail(id).await;
    assert_eq!(
        waiting["delivery_summary"]["aggregate_state"],
        "waiting_device"
    );
    assert_eq!(waiting["delivery_summary"]["target_device_count"], 0);
    assert_eq!(waiting["deliveries"], json!([]));

    // Unnamed PCs read their orders but have no delivery and cannot ack.
    for device in ["PC-UNKNOWN", "unknown"] {
        let unnamed = Pc::login(&h, "in01", device).await;
        assert!(unnamed.list_item("/api/orders", id).await["my_delivery"].is_null());
        assert!(unnamed.detail(id).await["my_delivery"].is_null());
        let item = json!({ "delivery_id": "x", "order_id": id, "delivery_seq": 1,
            "file_version": 1, "milestone": "received" });
        let body = Some(json!({ "items": [item] }));
        let (status, err) = unnamed.send("POST", "/api/deliveries/ack", body).await;
        assert_eq!(status, StatusCode::BAD_REQUEST);
        assert_eq!(err["error_code"], "validation_failed");
    }
    let all = "SELECT COUNT(*) FROM order_deliveries";
    assert_eq!(count_rows(&h, all), 0);

    // A database failure during catch-up is logged; the list is still served.
    let pc = Pc::login(&h, "in01", "PC-03").await;
    must(
        raw_db(&h).execute_batch(
            "CREATE TRIGGER fail_catch_up BEFORE INSERT ON order_deliveries
             BEGIN SELECT RAISE(ABORT, 'simulated'); END;",
        ),
        "install trigger",
    );
    assert!(pc.list_item("/api/orders", id).await["my_delivery"].is_null());
    must(
        raw_db(&h).execute_batch("DROP TRIGGER fail_catch_up;"),
        "drop",
    );

    let first = pc.list_item("/api/orders", id).await["my_delivery"].clone();
    assert_eq!(first["state"], "sent");
    for _ in 0..3 {
        assert_eq!(pc.list_item("/api/orders", id).await["my_delivery"], first);
    }
    assert_eq!(count_rows(&h, all), 1);
    let sent = boss.detail(id).await;
    assert_eq!(sent["delivery_summary"]["aggregate_state"], "sent");
    // "Sent at" stays the dispatch time, not the catch-up time.
    assert_eq!(
        sent["delivery_summary"]["sent_at"],
        waiting["delivery_summary"]["sent_at"]
    );

    // A dispatch targets only named PCs with a live session: not the unnamed ones above, not a
    // signed-out one and not an expired one.
    let signed_out = Pc::login(&h, "in01", "PC-08").await;
    signed_out.ok("POST", "/api/auth/logout", None).await;
    Pc::login(&h, "in01", "PC-09").await;
    let expire = "UPDATE sessions SET expires_at = 1 WHERE device_id = 'PC-09'";
    must(raw_db(&h).execute_batch(expire), "expire session");
    let next = boss.publish("in01", 1, p1, m1).await[0];
    let targets = boss.detail(next).await["deliveries"].clone();
    assert_eq!(targets.as_array().map(Vec::len), Some(1), "{targets}");
    assert_eq!(targets[0]["device_id"], "PC-03");
}

#[tokio::test]
async fn adr211_opening_a_detail_first_catches_up_too() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let id = boss.publish("in01", 1, p1, m1).await[0];
    let pc = Pc::login(&h, "in01", "PC-01").await;
    assert_eq!(pc.detail(id).await["my_delivery"]["state"], "sent");
}

#[tokio::test]
async fn adr211_a_wave_holds_at_most_eight_pcs() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    // Device names are self-declared, so one account can invent any number of them.
    for device in [
        "PC-01", "PC-02", "PC-03", "PC-04", "PC-05", "PC-06", "PC-07", "PC-08", "PC-09", "PC-10",
        "PC-01",
    ] {
        Pc::login(&h, "in01", device).await;
    }
    // Logins can share a millisecond; the ids give the order without a tie.
    must(
        raw_db(&h).execute_batch("UPDATE sessions SET created_at = id"),
        "order sessions",
    );
    let id = boss.publish("in01", 1, p1, m1).await[0];
    let office = boss.detail(id).await;
    assert_eq!(office["delivery_summary"]["target_device_count"], 8);
    // The newest sessions win, and PC-01 signed in again last.
    let devices: Vec<&str> = must_some(office["deliveries"].as_array(), "deliveries")
        .iter()
        .filter_map(|d| d["device_id"].as_str())
        .collect();
    assert_eq!(
        devices,
        [
            "PC-01", "PC-04", "PC-05", "PC-06", "PC-07", "PC-08", "PC-09", "PC-10"
        ]
    );

    // Catch-up does not grow a full wave; the extra PC works like one without a device name.
    let extra = Pc::login(&h, "in01", "PC-11").await;
    let listed = extra.list_item("/api/orders", id).await;
    assert!(listed["my_delivery"].is_null());
    assert!(extra.detail(id).await["my_delivery"].is_null());
    assert_eq!(count_rows(&h, "SELECT COUNT(*) FROM order_deliveries"), 8);
    let body = Some(json!({ "expected_file_version": 1 }));
    let seen = extra
        .ok("POST", &format!("/api/orders/{id}/seen"), body)
        .await;
    assert_eq!(seen["newly_marked"], true);

    // Below the limit, catch-up still fills the wave up to it and no further.
    let empty = boss.publish("in02", 1, p1, m1).await[0];
    for device in [
        "PC-21", "PC-22", "PC-23", "PC-24", "PC-25", "PC-26", "PC-27", "PC-28", "PC-29",
    ] {
        let pc = Pc::login(&h, "in02", device).await;
        let mine = pc.detail(empty).await["my_delivery"].clone();
        assert_eq!(mine.is_null(), device == "PC-29", "{device}");
    }
}

#[tokio::test]
async fn adr211_session_revoked_between_auth_and_write_changes_nothing() {
    for route in ["ack", "list"] {
        let hooks = TestHooks::new();
        let mut h = TestHarness::new(0);
        h.state.test_hooks = Some(Arc::clone(&hooks));
        h.router = build_router(h.state.clone(), NetworkZone::WorkshopLan, None);
        let (p1, _, m1, _) = h.seed_catalogs();
        let seed = h.seed_db_session_id();
        let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
        let pc1 = Pc::login(&h, "in01", "PC-01").await;
        let id = boss.publish("in01", 1, p1, m1).await[0];
        let mine = pc1.detail(id).await["my_delivery"].clone();
        // PC-02 signs in after the dispatch, so its first list has a row to create.
        let pc2 = Pc::login(&h, "in01", "PC-02").await;

        let gate = hooks.pause_at(HookPoint::AfterAuthSession);
        let body = Some(json!({ "items": [ack_item(id, &mine, "received")] }));
        let call = async {
            if route == "ack" {
                pc1.send("POST", "/api/deliveries/ack", body).await
            } else {
                pc2.send("GET", "/api/orders", None).await
            }
        };
        let revoke = async {
            gate.wait_reached().await;
            must(
                h.db.revoke_all_sessions("boss", seed, NetworkZone::OfficeLan),
                "revoke",
            );
            gate.release();
        };
        let ((status, err), ()) = tokio::join!(call, revoke);
        assert_eq!(status, StatusCode::UNAUTHORIZED, "{route}: {err}");
        assert_eq!(err["error_code"], "session_revoked", "{route}");
        let untouched = "SELECT COUNT(*) FROM order_deliveries WHERE received_at IS NULL";
        assert_eq!(count_rows(&h, untouched), 1, "{route}");
        assert_eq!(count_rows(&h, "SELECT COUNT(*) FROM order_deliveries"), 1);
    }
}

#[tokio::test]
async fn adr211_batch_of_50_orders_reaches_two_pcs_without_lag_or_leak() {
    use futures_util::StreamExt;

    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let pc2 = Pc::login(&h, "in01", "PC-02").await;
    let other = Pc::login(&h, "in02", "PC-03").await;
    let mut streams = Vec::new();
    for pc in [&boss, &pc1, &pc2, &other] {
        let req = pc.request("GET", "/api/events", None);
        let resp = must(h.router.clone().oneshot(req).await, "open stream");
        assert_eq!(resp.status(), StatusCode::OK);
        streams.push(resp.into_body().into_data_stream());
    }

    let mut ids = boss.publish("in01", 50, p1, m1).await;
    ids.sort_unstable();
    for pc in [&pc1, &pc2] {
        let page = pc.ok("GET", "/api/orders?status=pending", None).await;
        let items: Vec<Value> = must_some(page["items"].as_array(), "items")
            .iter()
            .map(|o| {
                ack_item(
                    must_some(o["id"].as_i64(), "id"),
                    &o["my_delivery"],
                    "received",
                )
            })
            .collect();
        assert_eq!(items.len(), 50);
        assert!(pc.ack(items).await.iter().all(|r| r["status"] == "applied"));
    }
    let page = boss.ok("GET", "/api/orders?limit=50", None).await;
    let items = must_some(page["items"].as_array(), "items");
    assert_eq!(items.len(), 50);
    for order in items {
        assert_eq!(order["delivery_summary"]["received_device_count"], 2);
        assert_eq!(order["delivery_summary"]["target_device_count"], 2);
        assert_eq!(order["delivery_summary"]["aggregate_state"], "received");
        assert!(order["seen_at"].is_null());
    }

    // A lagged receiver ends its stream; every stream must still be open after its backlog.
    let mut texts = Vec::new();
    for stream in &mut streams {
        let mut text = String::new();
        while let Ok(frame) =
            tokio::time::timeout(std::time::Duration::from_millis(100), stream.next()).await
        {
            let bytes = must(must_some(frame, "stream stays open"), "frame");
            text.push_str(&String::from_utf8_lossy(&bytes));
        }
        texts.push(text);
    }
    let changed = |text: &str| text.matches("\"type\":\"orders_changed\"").count();
    assert_eq!(
        texts[0].matches(&json!(ids).to_string()).count(),
        3,
        "the publish and two acks"
    );
    // The performer's PCs get one signal per draft and one for the publish; the acks add none.
    assert_eq!(changed(&texts[1]), 51);
    assert_eq!(changed(&texts[2]), 51);
    assert_eq!(changed(&texts[3]), 0);
    let theirs = other.ok("GET", "/api/orders", None).await;
    assert_eq!(theirs["items"], json!([]));
}

#[tokio::test]
async fn adr211_legacy_seen_route_marks_the_calling_pc() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let pc2 = Pc::login(&h, "in01", "PC-02").await;
    let ids = boss.publish("in01", 2, p1, m1).await;
    let uri = format!("/api/orders/{}/seen", ids[0]);
    let body = || Some(json!({ "expected_file_version": 1 }));
    let mut rx = h.events.subscribe();

    let first = pc1.ok("POST", &uri, body()).await;
    assert_eq!(
        first,
        json!({ "order_id": ids[0], "file_version": 1, "seen_at": first["seen_at"],
            "revision": first["revision"], "ignored_stale": false, "newly_marked": true })
    );
    let events = drain(&mut rx);
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].target_username.as_deref(), Some("in01"));
    let office = boss.detail(ids[0]).await;
    assert_eq!(office["deliveries"][0]["state"], "seen");
    assert_eq!(office["deliveries"][0]["received_at"], first["seen_at"]);
    assert_eq!(office["deliveries"][1]["state"], "sent");

    // The second PC is recorded too, although the order was already seen.
    let second = pc2.ok("POST", &uri, body()).await;
    assert_eq!(second["newly_marked"], false);
    assert_eq!(second["seen_at"], first["seen_at"]);
    assert_office_only(&drain(&mut rx), &[ids[0]]);
    let office = boss.detail(ids[0]).await;
    assert_eq!(office["delivery_summary"]["seen_device_count"], 2);
    pc2.ok("POST", &uri, body()).await;
    assert!(drain(&mut rx).is_empty());
    let mine = pc2.detail(ids[0]).await["my_delivery"].clone();
    let acked = pc2.ack(vec![ack_item(ids[0], &mine, "seen")]).await;
    assert_eq!(ack_statuses(&acked), ["already_applied"]);

    // An unnamed PC still marks the order; no PC is credited for it.
    let unnamed = Pc::login(&h, "in01", "PC-UNKNOWN").await;
    let uri = format!("/api/orders/{}/seen", ids[1]);
    assert_eq!(unnamed.ok("POST", &uri, body()).await["newly_marked"], true);
    let summary = boss.detail(ids[1]).await["delivery_summary"].clone();
    assert_eq!(summary["aggregate_state"], "seen");
    assert_eq!(summary["seen_device_count"], 0);
    assert!(summary["first_seen_at"].is_null());
}

#[tokio::test]
async fn adr211_orders_from_before_the_upgrade_keep_their_seen_mark() {
    for start in [7, 8] {
        let mut h = TestHarness::new(0);
        let path = h._root.path().join("old.db");
        let old = must(rusqlite::Connection::open(&path), "old db");
        let migrations = [
            include_str!("../migrations/0001_initial_schema.sql"),
            include_str!("../migrations/0002_dropzone_inbox.sql"),
            include_str!("../migrations/0003_deletion_audit_log.sql"),
            include_str!("../migrations/0004_duplicate_batch_receipts.sql"),
            include_str!("../migrations/0005_network_zone.sql"),
            include_str!("../migrations/0006_sessions_role_mapping_hash.sql"),
            include_str!("../migrations/0007_expected_delivery_and_catalog_lifecycle.sql"),
            include_str!("../migrations/0008_sessions_ad_sids.sql"),
        ];
        for sql in &migrations[..start] {
            must(old.execute_batch(sql), "old migration");
        }
        for (id, status, seen_at) in [
            (1, "pending", Some(150)),
            (2, "pending", None),
            (3, "done", Some(150)),
            (4, "done", None),
            (5, "cancelled", Some(150)),
        ] {
            must(
                old.execute(
                    "INSERT INTO orders (id, code, assignee_username, assignee_display_name, performer_username, file_version,
                                         published_at, file_published_at, seen_at, status, created_at, updated_at)
                     VALUES (?1, 'OLD-' || ?1, 'coord1', 'Coord One', 'in01', 1, 100, 120, ?2, ?3, ?4, ?4)",
                    rusqlite::params![id, seen_at, status, now_ms()],
                ),
                "old order",
            );
        }
        drop(old);
        h.db = must(Db::open_with_deployment(&path, h.deployment_id), "upgrade");
        h.state.db = h.db.clone();
        h.router = build_router(h.state.clone(), NetworkZone::WorkshopLan, None);

        let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
        for (id, state) in [
            (1, json!("seen")),
            (2, json!("waiting_device")),
            (3, json!("seen")),
            (4, Value::Null),
            (5, Value::Null),
        ] {
            let order = boss.list_item("/api/orders", id).await;
            assert_eq!(order["delivery_summary"]["aggregate_state"], state, "{id}");
            assert_eq!(order["last_dispatched_at"], 120);
        }

        let pc = Pc::login(&h, "in01", "PC-01").await;
        assert!(pc.detail(3).await["my_delivery"].is_null());
        let mine = pc.list_item("/api/orders", 1).await["my_delivery"].clone();
        assert_eq!(mine["state"], "sent");
        assert!(mine["seen_at"].is_null());
        pc.ack(vec![ack_item(1, &mine, "received")]).await;
        let order = boss.detail(1).await;
        assert_eq!(order["delivery_summary"]["aggregate_state"], "seen");
        assert_eq!(order["delivery_summary"]["seen_device_count"], 0);
        assert_eq!(order["deliveries"][0]["state"], "received");
        assert_eq!(order["order"]["seen_at"], 150);
    }
}

/// One order on the single or the batch soft-delete route, with `cancel_first`: the status it got and the reply about it.
async fn soft_delete(
    pc: &Pc<'_>,
    batch: bool,
    id: i64,
    revision: &Value,
    reason: Option<&str>,
) -> (StatusCode, Value) {
    let mut body =
        json!({ "expected_revision": revision, "reason_code": reason, "cancel_first": true });
    if !batch {
        let uri = format!("/api/orders/{id}/soft-delete");
        return pc.send("POST", &uri, Some(body)).await;
    }
    body["items"] = json!([{ "id": id, "expected_revision": revision }]);
    let uri = "/api/orders/batch/soft-delete";
    let (status, reply) = pc.send("POST", uri, Some(body)).await;
    match reply["failed"].get(0) {
        Some(failed) => (
            must(
                StatusCode::from_u16(failed["status_code"].as_u64().unwrap_or(0) as u16),
                "item status",
            ),
            failed.clone(),
        ),
        None => (status, reply),
    }
}

/// `(id, reason_code)` of the order's events of one type, oldest first.
fn events_of(h: &TestHarness, id: i64, event_type: &str) -> Vec<(i64, Option<String>)> {
    let conn = raw_db(h);
    let mut stmt = must(
        conn.prepare(
            "SELECT id, reason_code FROM order_events WHERE order_id = ?1 AND event_type = ?2 ORDER BY id",
        ),
        "prepare events",
    );
    let rows = must(
        stmt.query_map(rusqlite::params![id, event_type], |r| {
            Ok((r.get(0)?, r.get(1)?))
        }),
        "query events",
    );
    rows.map(|r| must(r, "event row")).collect()
}

/// `(status, deleted, revision)` as stored, deleted orders included.
fn stored_order(h: &TestHarness, id: i64) -> (String, bool, i64) {
    must(
        raw_db(h).query_row(
            "SELECT status, deleted_at IS NOT NULL, revision FROM orders WHERE id = ?1",
            [id],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
        ),
        "stored order",
    )
}

fn sanxuat_file(h: &TestHarness, detail: &Value) -> PathBuf {
    h.sanxuat_dir
        .join(must_some(detail["order"]["file_rel_path"].as_str(), "file"))
}

#[tokio::test]
async fn direct_delete_cancels_and_deletes_every_published_status_for_both_office_roles() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let printer = Pc::login(&h, "in01", "PC-01").await;
    for (who, reason, stored_reason) in [
        (&boss, None, "manager_override"),
        (&coord, Some("duplicate_order"), "duplicate_order"),
    ] {
        for batch in [false, true] {
            for status in ["pending", "done", "cancelled"] {
                let step = format!("{status}, batch {batch}, {stored_reason}");
                let id = boss.publish("in01", 1, p1, m1).await[0];
                let file = sanxuat_file(&h, &boss.detail(id).await);
                assert!(file.is_file(), "{step}");
                if status != "pending" {
                    let action = if status == "done" {
                        "complete"
                    } else {
                        "cancel"
                    };
                    let rev = boss.detail(id).await["order"]["revision"].clone();
                    let uri = format!("/api/orders/{id}/{action}");
                    boss.ok("POST", &uri, Some(json!({ "expected_revision": rev })))
                        .await;
                }
                let before = stored_order(&h, id);
                assert_eq!(before.0, status, "{step}");
                let rev = json!(before.2);
                let mut rx = h.events.subscribe();

                // Refused calls: a printer, a coordinator without a valid reason, an old revision.
                let (code, _) = soft_delete(&printer, batch, id, &rev, reason).await;
                assert_eq!(code, StatusCode::FORBIDDEN, "{step}");
                for bad in [None, Some("late_completion_cover")] {
                    let (code, _) = soft_delete(&coord, batch, id, &rev, bad).await;
                    assert_eq!(code, StatusCode::BAD_REQUEST, "{step}");
                }
                let (code, err) = soft_delete(who, batch, id, &json!(before.2 - 1), reason).await;
                assert_eq!(code, StatusCode::CONFLICT, "{step}");
                assert_eq!(err["error_code"], "revision_conflict", "{step}");
                assert_eq!(stored_order(&h, id), before, "{step}");
                assert!(events_of(&h, id, "soft_deleted").is_empty(), "{step}");
                assert!(drain(&mut rx).is_empty(), "{step}");

                let (code, reply) = soft_delete(who, batch, id, &rev, reason).await;
                assert_eq!(code, StatusCode::OK, "{step}: {reply}");
                let steps = if status == "cancelled" { 1 } else { 2 };
                let after = stored_order(&h, id);
                assert_eq!(
                    after,
                    ("cancelled".to_string(), true, before.2 + steps),
                    "{step}"
                );
                if batch {
                    assert_eq!(reply["succeeded"][0]["revision"], after.2, "{step}");
                    assert_eq!(reply["succeeded"][0]["status"], "cancelled", "{step}");
                }
                let cancelled = events_of(&h, id, "cancelled");
                let deleted = events_of(&h, id, "soft_deleted");
                assert_eq!((cancelled.len(), deleted.len()), (1, 1), "{step}");
                assert!(cancelled[0].0 < deleted[0].0, "{step}");
                assert_eq!(deleted[0].1.as_deref(), Some(stored_reason), "{step}");
                if status != "cancelled" {
                    assert_eq!(cancelled[0].1.as_deref(), Some(stored_reason), "{step}");
                }
                assert!(!file.exists(), "{step}");
                let waves = format!(
                    "SELECT COUNT(*) FROM order_deliveries WHERE order_id = {id} AND superseded_at IS NOT NULL
                     AND superseded_reason = 'soft_deleted'"
                );
                assert_eq!(count_rows(&h, &waves), 1, "{step}");

                // The alert of a cancel comes first and only when this call cancelled the order.
                let mut events = drain(&mut rx);
                if status != "cancelled" {
                    let alert = events.remove(0);
                    assert_eq!(alert.event_type, ServerEventType::OrderUrgentAlert);
                    assert_eq!(alert.alert_kind, Some(AlertKind::OrderCancelled));
                    assert_eq!(alert.order_id, Some(id), "{step}");
                    assert_eq!(alert.event_id, Some(cancelled[0].0), "{step}");
                    assert_eq!(alert.file_version, Some(1), "{step}");
                    for (scope, delivered) in [
                        (ActorScope::Coordinator("coord1".to_string()), true),
                        (ActorScope::Operator("in01".to_string()), true),
                        (ActorScope::Operator("in02".to_string()), false),
                    ] {
                        assert_eq!(should_deliver(&alert, 1, &scope), delivered, "{scope:?}");
                    }
                }
                let kinds: Vec<_> = events.iter().map(|e| e.event_type).collect();
                let changed = ServerEventType::OrdersChanged;
                if batch {
                    assert_eq!(kinds, [ServerEventType::OrderDeleted, changed, changed]);
                } else {
                    assert_eq!(kinds, [changed], "{step}");
                }
                for (user, told) in [("in01", 1), ("in02", 0)] {
                    let scope = ActorScope::Operator(user.to_string());
                    let heard = events.iter().filter(|e| should_deliver(e, 1, &scope));
                    assert_eq!(heard.count(), told, "{step}: {user}");
                }

                // Gone for everybody, and a second delete adds nothing.
                let (code, err) = soft_delete(who, batch, id, &json!(after.2), reason).await;
                assert_eq!(code, StatusCode::NOT_FOUND, "{step}");
                assert_eq!(err["error_code"], "order_not_found", "{step}");
                assert_eq!(stored_order(&h, id), after, "{step}");
                assert_eq!(events_of(&h, id, "cancelled"), cancelled, "{step}");
                assert_eq!(events_of(&h, id, "soft_deleted"), deleted, "{step}");
                assert!(drain(&mut rx).is_empty(), "{step}");
            }
        }
    }
}

/// The office client 0.8.0 sends every staged row, whatever its status, and relies on the refusal.
#[tokio::test]
async fn delete_without_cancel_first_takes_cancelled_orders_only() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    for flag in [None, Some(false)] {
        let ids = boss.publish("in01", 4, p1, m1).await;
        let mut items = Vec::new();
        let mut files = Vec::new();
        for (id, action) in ids.iter().zip(["cancel", "", "complete", "cancel"]) {
            let mut order = boss.detail(*id).await;
            files.push(sanxuat_file(&h, &order));
            if !action.is_empty() {
                let body = json!({ "expected_revision": order["order"]["revision"] });
                let uri = format!("/api/orders/{id}/{action}");
                order = boss.ok("POST", &uri, Some(body)).await;
            }
            items.push(json!({ "id": id, "expected_revision": order["order"]["revision"] }));
        }
        let before: Vec<_> = ids.iter().map(|id| stored_order(&h, *id)).collect();
        let mut rx = h.events.subscribe();
        let refused = "only cancelled orders can be soft-deleted";

        let mut body = json!({ "items": items });
        if let Some(flag) = flag {
            body["cancel_first"] = json!(flag);
        }
        let uri = "/api/orders/batch/soft-delete";
        let reply = boss.ok("POST", uri, Some(body)).await;
        let gone: Vec<_> = must_some(reply["succeeded"].as_array(), "succeeded")
            .iter()
            .map(|s| s["id"].as_i64())
            .collect();
        assert_eq!(gone, [Some(ids[0]), Some(ids[3])], "{reply}");
        for (n, status) in [(0, "pending"), (1, "done")] {
            let failed = &reply["failed"][n];
            assert_eq!(failed["id"], ids[n + 1]);
            assert_eq!(failed["status_code"], 422);
            assert_eq!(failed["error_code"], "order_immutable_in_status");
            assert_eq!(failed["message"], refused);
            assert_eq!(failed["conflict"]["current_status"], status);
        }
        for n in [1, 2] {
            let mut body = items[n].clone();
            if let Some(flag) = flag {
                body["cancel_first"] = json!(flag);
            }
            let uri = format!("/api/orders/{}/soft-delete", ids[n]);
            let (code, err) = boss.send("POST", &uri, Some(body)).await;
            assert_eq!(code, StatusCode::UNPROCESSABLE_ENTITY);
            assert_eq!(
                err,
                json!({ "error_code": "order_immutable_in_status", "message": refused })
            );
            assert_eq!(stored_order(&h, ids[n]), before[n]);
            assert!(files[n].is_file());
            assert!(events_of(&h, ids[n], "cancelled").is_empty());
            boss.list_item("/api/orders", ids[n]).await;
        }
        assert!(drain(&mut rx).iter().all(|e| e.alert_kind.is_none()));
    }
}

#[tokio::test]
async fn direct_delete_refuses_drafts_and_alerts_once_per_order_of_a_batch() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let ids = boss.publish("in01", 2, p1, m1).await;
    let uri = format!("/api/orders/{}/duplicate", ids[0]);
    let draft = boss.ok("POST", &uri, None).await["order"].clone();
    let draft_id = must_some(draft["id"].as_i64(), "draft id");
    let before = stored_order(&h, draft_id);
    for batch in [false, true] {
        let (code, err) = soft_delete(&boss, batch, draft_id, &draft["revision"], None).await;
        assert_eq!(code, StatusCode::UNPROCESSABLE_ENTITY);
        assert_eq!(err["error_code"], "order_immutable_in_status");
        assert_eq!(stored_order(&h, draft_id), before);
    }

    // The refused draft does not hold back the published orders of the same batch.
    let mut items = vec![json!({ "id": draft_id, "expected_revision": draft["revision"] })];
    for id in &ids {
        let rev = boss.detail(*id).await["order"]["revision"].clone();
        items.push(json!({ "id": id, "expected_revision": rev }));
    }
    let mut rx = h.events.subscribe();
    let uri = "/api/orders/batch/soft-delete";
    let body = json!({ "items": items, "cancel_first": true });
    let reply = boss.ok("POST", uri, Some(body)).await;
    assert_eq!(reply["succeeded"].as_array().map(Vec::len), Some(2));
    assert_eq!(reply["failed"][0]["id"], draft_id);
    let alerted: Vec<_> = drain(&mut rx)
        .iter()
        .filter(|e| e.alert_kind == Some(AlertKind::OrderCancelled))
        .map(|e| e.order_id)
        .collect();
    assert_eq!(alerted, [Some(ids[0]), Some(ids[1])]);

    // A cancelled draft stays deletable, and the workshop never hears of it.
    let uri = format!("/api/orders/{draft_id}/cancel");
    let body = json!({ "expected_revision": draft["revision"] });
    let rev = boss.ok("POST", &uri, Some(body)).await["order"]["revision"].clone();
    drain(&mut rx);
    let (code, _) = soft_delete(&boss, false, draft_id, &rev, None).await;
    assert_eq!(code, StatusCode::OK);
    let performer = ActorScope::Operator("in01".to_string());
    assert!(
        drain(&mut rx)
            .iter()
            .all(|e| e.alert_kind.is_none() && !should_deliver(e, 1, &performer))
    );
}

#[tokio::test]
async fn direct_delete_recycles_own_files_and_keeps_files_another_order_uses() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    for batch in [false, true] {
        let ids = boss.publish("in01", 2, p1, m1).await;
        let (deleted, user) = (ids[0], ids[1]);
        let file = sanxuat_file(&h, &boss.detail(deleted).await);
        must(
            raw_db(&h).execute(
                "INSERT INTO order_file_versions (order_id, version_no, path_source_type, file_name, file_rel_path,
                                                  published_at, published_by_display_name, source_identity, network_zone)
                 SELECT ?1, 2, path_source_type, file_name, file_rel_path, published_at, published_by_display_name,
                        source_identity, network_zone FROM order_file_versions WHERE order_id = ?2",
                [user, deleted],
            ),
            "share the file",
        );
        let own = sanxuat_file(&h, &boss.detail(user).await);
        for (id, shared_left) in [(deleted, true), (user, false)] {
            let rev = boss.detail(id).await["order"]["revision"].clone();
            let (code, reply) = soft_delete(&boss, batch, id, &rev, None).await;
            assert_eq!(code, StatusCode::OK, "{reply}");
            assert_eq!(file.exists(), shared_left, "batch {batch}");
            assert_eq!(own.exists(), shared_left, "batch {batch}");
        }
        assert!(must(h.db.list_pending_recycle_paths(), "pending").is_empty());
    }
}

#[tokio::test]
async fn direct_delete_alert_reaches_a_pc_that_reconnects_later() {
    let h = TestHarness::new(0);
    let (p1, p2, _, m2) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let pc2 = Pc::login(&h, "in02", "PC-02").await;
    let ids = boss.publish("in01", 3, p1, m2).await;
    let since = must(h.db.latest_order_event_id(), "since");

    // Older alerts of an order that is deleted later must stay silent.
    let mut expected = Vec::new();
    for (id, batch) in [(ids[0], false), (ids[1], true)] {
        let rev = boss.detail(id).await["order"]["revision"].clone();
        let uri = format!("/api/orders/{id}/change-printer");
        let body = json!({ "expected_revision": rev, "printer_id": p2 });
        let rev = boss.ok("POST", &uri, Some(body)).await["order"]["revision"].clone();
        let (code, reply) = soft_delete(&boss, batch, id, &rev, None).await;
        assert_eq!(code, StatusCode::OK, "{reply}");
        expected.push((events_of(&h, id, "cancelled")[0].0, id));
    }
    // A draft that was cancelled and deleted concerns nobody.
    let uri = format!("/api/orders/{}/duplicate", ids[2]);
    let draft = boss.ok("POST", &uri, None).await["order"].clone();
    let draft_id = must_some(draft["id"].as_i64(), "draft id");
    let uri = format!("/api/orders/{draft_id}/cancel");
    let body = json!({ "expected_revision": draft["revision"] });
    let rev = boss.ok("POST", &uri, Some(body)).await["order"]["revision"].clone();
    soft_delete(&boss, false, draft_id, &rev, None).await;

    let through = must(h.db.latest_order_event_id(), "through");
    let uri = format!("/api/orders?alert_after_event_id={since}&alert_through_event_id={through}");
    for (pc, sees) in [(&pc1, true), (&boss, true), (&coord, true), (&pc2, false)] {
        let page = pc.ok("GET", &uri, None).await;
        let alerts: Vec<(i64, i64)> = must_some(page["alert_events"].as_array(), "alerts")
            .iter()
            .map(|a| {
                assert_eq!(a["alert_kind"], "order_cancelled", "{a}");
                (
                    a["event_id"].as_i64().unwrap_or(0),
                    a["order_id"].as_i64().unwrap_or(0),
                )
            })
            .collect();
        assert_eq!(alerts, if sees { expected.clone() } else { Vec::new() });
        assert_eq!(page["alert_cursor"], through);
        let items = must_some(page["items"].as_array(), "items");
        assert!(items.iter().all(|o| o["id"] != ids[0] && o["id"] != ids[1]));
    }
}

#[tokio::test]
async fn direct_delete_turns_a_queued_offline_completion_into_a_lasting_conflict() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let ids = boss.publish("in01", 3, p1, m1).await;
    let queued = |id: i64, rev: &Value| {
        json!({ "id": id, "expected_revision": rev, "expected_file_version": 1,
            "client_op_id": format!("op-gone-{id}"), "client_completed_at_ms": now_ms() })
    };
    let mut outbox = Vec::new();
    for id in &ids {
        let rev = pc1.detail(*id).await["order"]["revision"].clone();
        outbox.push(queued(*id, &rev));
    }
    for (id, item) in [(ids[0], &outbox[0]), (ids[1], &outbox[1])] {
        let (code, reply) = soft_delete(&boss, false, id, &item["expected_revision"], None).await;
        assert_eq!(code, StatusCode::OK, "{reply}");
    }

    // The outbox of the installed client: the deleted order conflicts, the other one completes.
    let uri = "/api/orders/batch/complete";
    let body = json!({ "items": [outbox[0], outbox[2]] });
    for _ in 0..2 {
        let reply = pc1.ok("POST", uri, Some(body.clone())).await;
        assert_eq!(reply["succeeded"][0]["id"], ids[2], "{reply}");
        assert_eq!(reply["failed"][0]["id"], ids[0]);
        assert_eq!(reply["failed"][0]["status_code"], 409);
        assert_eq!(
            reply["failed"][0]["error_code"],
            "offline_complete_conflict"
        );
        assert_eq!(events_of(&h, ids[0], "offline_complete_conflict").len(), 1);
    }

    // The single route answers the same.
    let uri = format!("/api/orders/{}/complete", ids[1]);
    for _ in 0..2 {
        let (code, err) = pc1.send("POST", &uri, Some(outbox[1].clone())).await;
        assert_eq!(code, StatusCode::CONFLICT);
        assert_eq!(err["error_code"], "offline_complete_conflict");
        assert_eq!(events_of(&h, ids[1], "offline_complete_conflict").len(), 1);
    }
    for id in [ids[0], ids[1]] {
        assert_eq!(stored_order(&h, id).0, "cancelled");
        assert!(events_of(&h, id, "completed").is_empty());
    }
}

#[tokio::test]
async fn direct_delete_conflict_reaches_an_office_that_reconnects_later() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    let pc1 = Pc::login(&h, "in01", "PC-01").await;
    let id = boss.publish("in01", 1, p1, m1).await[0];
    let rev = boss.detail(id).await["order"]["revision"].clone();
    let (code, reply) = soft_delete(&boss, false, id, &rev, None).await;
    assert_eq!(code, StatusCode::OK, "{reply}");
    let since = must(h.db.latest_order_event_id(), "since");
    let body =
        json!({ "expected_revision": rev, "expected_file_version": 1, "client_op_id": "op-late" });
    let uri = format!("/api/orders/{id}/complete");
    let (code, _) = pc1.send("POST", &uri, Some(body)).await;
    assert_eq!(code, StatusCode::CONFLICT);

    let through = must(h.db.latest_order_event_id(), "through");
    let uri = format!("/api/orders?alert_after_event_id={since}&alert_through_event_id={through}");
    for (pc, sees) in [(&boss, 1), (&coord, 1), (&pc1, 0)] {
        let page = pc.ok("GET", &uri, None).await;
        let alerts = must_some(page["alert_events"].as_array(), "alerts");
        assert_eq!(alerts.len(), sees, "{page}");
        for alert in alerts {
            assert_eq!(alert["alert_kind"], "offline_conflict");
            assert_eq!(alert["order_id"], id);
        }
    }
}

/// The caller gives up while the recycle pass waits for a running file transfer.
#[tokio::test]
async fn cancel_and_delete_events_survive_a_caller_that_hangs_up() {
    use tokio::io::AsyncWriteExt;

    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let listener = must(
        tokio::net::TcpListener::bind("127.0.0.1:0").await,
        "bind tcp",
    );
    let addr = must(listener.local_addr(), "local_addr");
    let service = h
        .router
        .clone()
        .into_make_service_with_connect_info::<SocketAddr>();
    let server = tokio::spawn(async move {
        let _ = axum::serve(listener, service).await;
    });
    let (alert, deleted, changed) = (
        ServerEventType::OrderUrgentAlert,
        ServerEventType::OrderDeleted,
        ServerEventType::OrdersChanged,
    );
    let mut lost = Vec::new();
    for (batch, action, expected) in [
        (false, "soft-delete", vec![alert, changed]),
        (true, "soft-delete", vec![alert, deleted, changed, changed]),
        (false, "cancel", vec![alert]),
        (true, "cancel", vec![alert]),
    ] {
        let step = format!("{action}, batch {batch}");
        let id = boss.publish("in01", 1, p1, m1).await[0];
        let file = sanxuat_file(&h, &boss.detail(id).await);
        let rev = boss.detail(id).await["order"]["revision"].clone();
        let (uri, body) = if batch {
            (
                format!("/api/orders/batch/{action}"),
                json!({ "items": [{ "id": id, "expected_revision": rev }], "cancel_first": true }),
            )
        } else {
            (
                format!("/api/orders/{id}/{action}"),
                json!({ "expected_revision": rev, "cancel_first": true }),
            )
        };
        let body = body.to_string();
        let request = format!(
            "POST {uri} HTTP/1.1\r\nHost: {addr}\r\nX-PrintWork-Client-Version: 1.0.0\r\nX-PrintWork-Device-Id: {}\r\nX-PrintWork-Deployment-Id: {}\r\nAuthorization: Bearer {}\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{body}",
            boss.device,
            h.deployment_id,
            boss.token,
            body.len()
        );
        let mut rx = h.events.subscribe();
        let transfer = h.files.transfer_lock.lock().await;
        let mut stream = must(tokio::net::TcpStream::connect(addr).await, "connect");
        must(stream.write_all(request.as_bytes()).await, "send");
        let mut tries = 0;
        while stored_order(&h, id).0 != "cancelled" {
            tries += 1;
            assert!(tries < 200, "{step}: never committed");
            tokio::time::sleep(std::time::Duration::from_millis(20)).await;
        }
        drop(stream);
        tokio::time::sleep(std::time::Duration::from_millis(100)).await;
        drop(transfer);
        tokio::time::sleep(std::time::Duration::from_millis(100)).await;
        let kinds: Vec<_> = drain(&mut rx).iter().map(|e| e.event_type).collect();
        if kinds != expected {
            lost.push(format!("{step}: {kinds:?}"));
        }

        // The pass that was dropped with the caller is made up for from the database.
        must(
            run_pending_recycle_pass(&h.db, &h.files, &h.sanxuat_dir).await,
            "next pass",
        );
        assert!(!file.exists(), "{step}");
    }
    server.abort();
    let _ = server.await;
    assert!(lost.is_empty(), "{lost:?}");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn direct_delete_by_two_office_users_at_once_happens_once() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let coord = Pc::login(&h, "coord1", "PC-OFFICE").await;
    for id in boss.publish("in01", 10, p1, m1).await {
        let rev = boss.detail(id).await["order"]["revision"].clone();
        let uri = format!("/api/orders/{id}/soft-delete");
        let mut rx = h.events.subscribe();
        let calls = [&boss, &coord].map(|pc| {
            let body = json!({ "expected_revision": rev, "reason_code": "duplicate_order", "cancel_first": true });
            let request = pc.request("POST", &uri, Some(body));
            tokio::spawn(h.router.clone().oneshot(request))
        });
        let mut codes = Vec::new();
        for call in calls {
            codes.push(must(must(call.await, "task"), "oneshot").status());
        }
        codes.sort();
        assert_eq!(codes, [StatusCode::OK, StatusCode::NOT_FOUND]);
        assert_eq!(events_of(&h, id, "cancelled").len(), 1);
        assert_eq!(events_of(&h, id, "soft_deleted").len(), 1);
        let alerts = drain(&mut rx);
        let alerts = alerts.iter().filter(|e| e.alert_kind.is_some());
        assert_eq!(alerts.count(), 1);
    }
}

#[tokio::test]
async fn direct_delete_never_touches_a_manual_file() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let file = h.sanxuat_dir.join("Khach/manual.tif");
    must(std::fs::create_dir_all(h.sanxuat_dir.join("Khach")), "dir");
    must(std::fs::write(&file, b"manual"), "manual file");
    for batch in [false, true] {
        let body = json!({
            "file_rel_path": "Khach/manual.tif", "customer_name": "ACME", "performer_username": "in01",
            "received_date": "2026-12-01", "printer_id": p1, "material_id": m1,
            "width_mm": 100, "height_mm": 100, "quantity": 1
        });
        let draft = boss.ok("POST", "/api/orders", Some(body)).await["order"].clone();
        let id = must_some(draft["id"].as_i64(), "id");
        let uri = format!("/api/orders/{id}/publish");
        let body = json!({ "expected_revision": draft["revision"] });
        let rev = boss.ok("POST", &uri, Some(body)).await["order"]["revision"].clone();
        let (code, reply) = soft_delete(&boss, batch, id, &rev, None).await;
        assert_eq!(code, StatusCode::OK, "{reply}");
        assert!(stored_order(&h, id).1);
        assert!(file.is_file(), "batch {batch}");
        assert!(must(h.db.list_pending_recycle_paths(), "pending").is_empty());
    }
}

#[tokio::test]
async fn direct_delete_flags_finalised_reports_and_leaves_the_open_month() {
    let h = TestHarness::new(0);
    let (p1, _, m1, _) = h.seed_catalogs();
    let boss = Pc::login(&h, "boss", "PC-OFFICE").await;
    let ids = boss.publish("in01", 3, p1, m1).await;
    let mut done_at = 0;
    for id in &ids {
        let rev = boss.detail(*id).await["order"]["revision"].clone();
        let uri = format!("/api/orders/{id}/complete");
        let done = boss
            .ok("POST", &uri, Some(json!({ "expected_revision": rev })))
            .await;
        done_at = must_some(done["order"]["done_at"].as_i64(), "done_at");
    }
    let ym = vn_year_month_from_ms(done_at);
    let month = format!("/api/reports/monthly?year_month={ym}");
    let delete = async |batch: bool, id: i64| {
        let rev = boss.detail(id).await["order"]["revision"].clone();
        let (code, reply) = soft_delete(&boss, batch, id, &rev, None).await;
        assert_eq!(code, StatusCode::OK, "{reply}");
    };

    // Open month: the order just leaves the figures.
    delete(false, ids[0]).await;
    let view = boss.ok("GET", &month, None).await;
    assert_eq!(view["live_total_orders"], 2);
    assert_eq!(view["reports"], json!([]));

    // Finalised month: the snapshot stays and is marked.
    let uri = format!("/api/reports/monthly/{ym}/finalize");
    for (batch, id, left) in [(false, ids[1], 1), (true, ids[2], 0)] {
        let report = boss.ok("POST", &uri, None).await["report"].clone();
        assert_eq!(report["total_orders"], left + 1);
        assert_eq!(report["has_post_finalize_changes"], false);
        delete(batch, id).await;
        let view = boss.ok("GET", &month, None).await;
        assert_eq!(view["live_total_orders"], left);
        assert_eq!(view["reports"][0]["id"], report["id"]);
        assert_eq!(view["reports"][0]["total_orders"], left + 1);
        assert_eq!(view["reports"][0]["has_post_finalize_changes"], true);
        let kept = format!(
            "SELECT COUNT(*) FROM monthly_report_items WHERE order_id = {id} AND report_id = {}",
            report["id"]
        );
        assert_eq!(count_rows(&h, &kept), 1);
    }
}
