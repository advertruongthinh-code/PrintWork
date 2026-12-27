//! Saving the role mapping signs out only the sessions whose role it changes, and every doubtful one.

use super::*;
use printwork_server::auth::sha256_hex;
use printwork_server::db::SessionRecord;
use printwork_server::role_mapping::test_hooks::HookFaultKind;
use std::time::Duration;
use tokio::task::JoinHandle;

type Pairs<'a> = &'a [(&'a str, &'a str, &'a str)];
type Reply = (StatusCode, Value);

const MAPPING: &str = "/api/admin/role-mapping";
const ME: &str = "/api/auth/me";
const SYSTEM: &str = "system:role-mapping-change";

const PROMOTED: &str = "S-1-5-21-1-2-3-6001";
const DEMOTED: &str = "S-1-5-21-1-2-3-6002";
const DROPPED: &str = "S-1-5-21-1-2-3-6003";
const CLASHING: &str = "S-1-5-21-1-2-3-6004";

const OLD: Pairs<'static> = &[
    (SID_MANAGER_GROUP, "group", "manager"),
    (SID_COORDINATOR_GROUP, "group", "coordinator"),
    (SID_OPERATOR_GROUP, "group", "operator"),
    (PROMOTED, "user", "operator"),
    (DEMOTED, "user", "coordinator"),
    (DROPPED, "user", "operator"),
];
const NEW: Pairs<'static> = &[
    (SID_MANAGER_GROUP, "group", "manager"),
    (SID_COORDINATOR_GROUP, "group", "coordinator"),
    (SID_OPERATOR_GROUP, "group", "operator"),
    (PROMOTED, "user", "manager"),
    (DEMOTED, "user", "operator"),
    (CLASHING, "user", "manager"),
];

struct Session {
    id: i64,
    token: String,
}

struct Rig {
    hooks: Arc<TestHooks>,
    office: Router,
    workshop: Router,
    boss: String,
    // Last: the routers above keep the database in its temp folder open.
    h: TestHarness,
}

async fn within<T>(what: &str, future: impl Future<Output = T>) -> T {
    must(
        tokio::time::timeout(Duration::from_secs(10), future).await,
        what,
    )
}

async fn assert_waiting<T: std::fmt::Debug>(task: &mut JoinHandle<T>, what: &str) {
    let done = tokio::time::timeout(Duration::from_millis(300), task).await;
    assert!(done.is_err(), "{what} did not wait: {done:?}");
}

fn hash_of(pairs: Pairs<'_>) -> String {
    let store = must(mapping_from_pairs(pairs).current(), "mapping");
    must_some(store.hash(), "mapping hash").to_string()
}

fn sids(list: &[&str]) -> Option<String> {
    Some(must(serde_json::to_string(list), "SID list"))
}

/// Starts a request at once, so that a test can look at the server while it waits.
fn start(
    router: &Router,
    method: &'static str,
    uri: &'static str,
    token: &str,
) -> JoinHandle<Reply> {
    let (router, token) = (router.clone(), token.to_string());
    let body = (method == "POST").then(|| json!({ "customer_name": "Selective" }));
    tokio::spawn(async move { send(&router, method, uri, Some(&token), body).await })
}

impl Rig {
    async fn new() -> Self {
        let hooks = TestHooks::new();
        let (h, office) = new_office_harness_with_hooks(Some(Arc::clone(&hooks)), None, OLD);
        let workshop = build_router(h.state.clone(), NetworkZone::WorkshopLan, None);
        let boss = login_via(&office, "boss", "secret").await.1;
        let boss = must_some(boss["token"].as_str(), "boss token").to_string();
        Self {
            h,
            hooks,
            office,
            workshop,
            boss,
        }
    }

    fn seed(&self, name: &str, role: RoleCode, hash: &str, sids: Option<String>) -> Session {
        let token = format!("token-{name}");
        let zone = NetworkZone::WorkshopLan;
        let created = self.h.db.create_session(
            &sha256_hex(token.as_bytes()),
            name,
            name,
            role,
            "PC-TEST-01",
            zone,
            hash,
            sids.as_deref(),
        );
        let id = must(created, "seed session").id;
        Session { id, token }
    }

    /// A coordinator whose role is the same in `OLD` and `NEW`.
    fn seed_kept(&self) -> Session {
        let list = sids(&["S-1-5-32-545", SID_COORDINATOR_GROUP]);
        self.seed("kept", RoleCode::Coordinator, &hash_of(OLD), list)
    }

    /// A coordinator who is an operator in `NEW`.
    fn seed_demoted(&self) -> Session {
        let list = sids(&[DEMOTED]);
        self.seed("demoted", RoleCode::Coordinator, &hash_of(OLD), list)
    }

    fn sql(&self, sql: &str) {
        let path = self.h._root.path().join("printwork.db");
        let conn = must(rusqlite::Connection::open(path), "open db");
        must(conn.execute_batch(sql), sql);
    }

    fn row(&self, id: i64) -> SessionRecord {
        must_some(must(self.h.db.get_session_by_id(id), "read row"), "row")
    }

    fn ram(&self) -> Arc<RoleMappingStore> {
        must(self.h.state.role_mapping.current(), "RAM mapping")
    }

    fn ram_hash(&self) -> String {
        must_some(self.ram().hash(), "RAM hash").to_string()
    }

    async fn me(&self, token: &str) -> Reply {
        within("me", send(&self.workshop, "GET", ME, Some(token), None)).await
    }

    async fn assert_kept(&self, session: &Session, what: &str) {
        let (status, me) = self.me(&session.token).await;
        assert_eq!(status, StatusCode::OK, "{what}: {me}");
        let row = self.row(session.id);
        assert_eq!(me["role_code"], row.role_code.as_str(), "{what}");
        assert_eq!(row.revoked_at, None, "{what}");
        assert!(row.ad_sids_json.is_some(), "{what}");
        assert_eq!(row.role_mapping_hash, Some(self.ram_hash()), "{what}");
    }

    async fn assert_revoked(&self, session: &Session, what: &str) {
        let (status, body) = self.me(&session.token).await;
        assert_eq!(status, StatusCode::UNAUTHORIZED, "{what}: {body}");
        assert_eq!(body["error_code"], "session_revoked", "{what}");
        let row = self.row(session.id);
        assert_eq!(row.revoked_by.as_deref(), Some(SYSTEM), "{what}");
        assert_eq!(row.ad_sids_json, None, "{what}");
    }

    /// Session ids with a revocation row in the audit log, one entry per row, sorted.
    fn audited(&self) -> Vec<i64> {
        let logs = must(self.h.db.list_admin_audit_logs(), "audit");
        let mut ids = Vec::new();
        for log in logs.iter().filter(|l| l.action_type == "revoke_session") {
            assert_eq!(log.actor_username, SYSTEM);
            assert_eq!(log.network_zone, NetworkZone::OfficeLan);
            assert_eq!(log.affected_count, Some(1));
            ids.push(must(log.target_id.parse(), "session id"));
        }
        ids.sort_unstable();
        ids
    }

    fn start_save(&self, token: &str, pairs: Pairs<'_>, revision: &str) -> JoinHandle<Reply> {
        let entries: Vec<Value> = pairs
            .iter()
            .map(|(sid, kind, role)| {
                json!({ "sid": sid, "kind": kind, "role": role, "display_name_snapshot": null })
            })
            .collect();
        let body =
            json!({ "schema_version": 1, "expected_revision": revision, "entries": entries });
        let (router, token) = (self.office.clone(), token.to_string());
        let deployment = self.h.deployment_id.to_string();
        tokio::spawn(async move {
            let (token, deployment) = (Some(token.as_str()), Some(deployment.as_str()));
            send_with_dep(&router, "PUT", MAPPING, token, deployment, Some(body)).await
        })
    }

    /// The boss saves `pairs` over the mapping now in use.
    fn start_boss_save(&self, pairs: Pairs<'_>) -> JoinHandle<Reply> {
        let ram = self.ram();
        self.start_save(&self.boss, pairs, must_some(ram.revision(), "revision"))
    }

    fn edit_by_hand(&self, json: &str) {
        must(std::fs::write(&self.h.role_mapping_path, json), "edit file");
    }

    fn file(&self) -> String {
        must(
            std::fs::read_to_string(&self.h.role_mapping_path),
            "read file",
        )
    }

    /// Starts again from what is in the database and on disk.
    fn restart(&mut self) -> Result<RoleMappingRecoveryOutcome, printwork_server::error::AppError> {
        let store = SharedRoleMappingStore::new(RoleMappingStore::empty());
        let path = &self.h.role_mapping_path;
        let outcome = recover_role_mapping_change(&self.h.db, path, &StdRoleMappingFs, &store);
        self.h.state.role_mapping = store;
        self.workshop = build_router(self.h.state.clone(), NetworkZone::WorkshopLan, None);
        outcome
    }

    async fn save(&self, pairs: Pairs<'_>) -> Value {
        let (status, body) = joined("save", self.start_boss_save(pairs)).await;
        assert_eq!(status, StatusCode::OK, "{body}");
        assert_eq!(body["reauth_required"], false, "the saver stays signed in");
        assert_eq!(self.me(&self.boss).await.0, StatusCode::OK);
        body
    }
}

async fn joined(what: &str, task: JoinHandle<Reply>) -> Reply {
    must(within(what, task).await, what)
}

fn revoked_events(
    rx: &mut tokio::sync::broadcast::Receiver<printwork_server::events::ServerEvent>,
) -> Vec<i64> {
    let mut ids = Vec::new();
    while let Ok(event) = rx.try_recv() {
        assert_eq!(event.event_type, ServerEventType::SessionRevoked);
        ids.push(must_some(event.session_id, "session id"));
    }
    ids.sort_unstable();
    ids
}

#[tokio::test]
async fn a_save_revokes_only_changed_and_doubtful_sessions() {
    let rig = Rig::new().await;
    let old = hash_of(OLD);
    let (manager, coordinator, operator) =
        (RoleCode::Manager, RoleCode::Coordinator, RoleCode::Operator);

    let kept = [
        ("manager", manager, sids(&[SID_MANAGER_GROUP])),
        (
            "coordinator",
            coordinator,
            sids(&["S-1-5-32-545", SID_COORDINATOR_GROUP]),
        ),
        ("operator", operator, sids(&[SID_OPERATOR_GROUP])),
    ]
    .map(|(name, role, list)| (name, rig.seed(name, role, &old, list)));

    let coordinator_sids = || sids(&[SID_COORDINATOR_GROUP]);
    let new = hash_of(NEW);
    let revoked = [
        ("promoted", operator, &old, sids(&[PROMOTED])),
        ("demoted", coordinator, &old, sids(&[DEMOTED])),
        ("unmapped", operator, &old, sids(&[DROPPED])),
        (
            "conflict",
            coordinator,
            &old,
            sids(&[SID_COORDINATOR_GROUP, CLASHING]),
        ),
        ("role not from SIDs", manager, &old, coordinator_sids()),
        ("missing SIDs", coordinator, &old, None),
        ("empty SIDs", coordinator, &old, sids(&[])),
        ("not JSON", coordinator, &old, Some("{not-json".to_string())),
        ("not text", coordinator, &old, Some("[1106]".to_string())),
        (
            "one broken SID",
            coordinator,
            &old,
            sids(&[SID_COORDINATOR_GROUP, "nonsense"]),
        ),
        ("unreadable SIDs", coordinator, &old, coordinator_sids()),
        (
            "older hash",
            coordinator,
            &"older".to_string(),
            coordinator_sids(),
        ),
        (
            "hash of the new mapping",
            coordinator,
            &new,
            coordinator_sids(),
        ),
        ("no hash", coordinator, &old, coordinator_sids()),
    ]
    .map(|(name, role, hash, list)| (name, rig.seed(name, role, hash, list)));
    rig.sql("UPDATE sessions SET ad_sids_json = X'FF00' WHERE username = 'unreadable SIDs'");
    rig.sql("UPDATE sessions SET role_mapping_hash = NULL WHERE username = 'no hash'");

    // Neither of these is an open session: the save leaves them alone and does not count them.
    let expired = rig.seed("expired", coordinator, &old, sids(&[DEMOTED]));
    rig.sql("UPDATE sessions SET expires_at = 1 WHERE username = 'expired'");
    let signed_out = rig.seed("signed out", coordinator, &old, sids(&[DEMOTED]));
    let zone = NetworkZone::WorkshopLan;
    assert!(matches!(
        rig.h
            .db
            .self_logout_session(signed_out.id, "signed out", zone),
        Ok(true)
    ));

    let mut events = rig.h.events.subscribe();
    let saved = rig.save(NEW).await;
    assert_eq!(saved["hash"], new);
    assert_eq!(saved["sessions_revoked"], revoked.len());

    let mut ids: Vec<i64> = revoked.iter().map(|(_, s)| s.id).collect();
    ids.sort_unstable();
    assert_eq!(rig.audited(), ids);
    assert_eq!(revoked_events(&mut events), ids);
    for (name, session) in &kept {
        rig.assert_kept(session, name).await;
    }
    for (name, session) in &revoked {
        rig.assert_revoked(session, name).await;
    }
    assert_eq!(rig.audited(), ids, "a refused request writes nothing more");

    assert_eq!(rig.row(expired.id).revoked_at, None);
    assert_eq!(
        rig.me(&expired.token).await.1["error_code"],
        "session_expired"
    );
    let row = rig.row(signed_out.id);
    assert_eq!(row.revoked_by.as_deref(), Some("signed out"));

    let (_, mapping) = send(&rig.office, "GET", MAPPING, Some(&rig.boss), None).await;
    assert_eq!(mapping["revokes_changed_only"], true, "{mapping}");
    assert_eq!(mapping["hash"], new);
}

#[tokio::test]
async fn the_saver_can_save_again_and_a_second_manager_only_gets_a_conflict() {
    let rig = Rig::new().await;
    let old = hash_of(OLD);
    let second = rig.seed(
        "second",
        RoleCode::Manager,
        &old,
        sids(&[SID_MANAGER_GROUP]),
    );
    let kept = rig.seed_kept();
    let demoted = rig.seed_demoted();
    let dropped = rig.seed("dropped", RoleCode::Operator, &old, sids(&[DROPPED]));
    let first_revision = must_some(rig.ram().revision(), "revision").to_string();

    let mut pairs = OLD.to_vec();
    pairs[4].2 = "operator";
    assert_eq!(rig.save(&pairs).await["sessions_revoked"], 1);
    rig.assert_revoked(&demoted, "first save").await;
    rig.assert_kept(&dropped, "first save").await;

    pairs.pop();
    assert_eq!(rig.save(&pairs).await["sessions_revoked"], 1);
    rig.assert_revoked(&dropped, "second save").await;

    // Another kind changes the hash, not a role.
    let before = rig.ram_hash();
    pairs[1].1 = "user";
    assert_eq!(rig.save(&pairs).await["sessions_revoked"], 0);
    assert_ne!(rig.ram_hash(), before);

    let late = rig.start_save(&second.token, NEW, &first_revision);
    let (status, body) = joined("late save", late).await;
    assert_eq!(status, StatusCode::CONFLICT, "{body}");
    assert_eq!(body["error_code"], "revision_conflict");
    rig.assert_kept(&second, "second manager").await;
    rig.assert_kept(&kept, "all saves").await;
    assert_eq!(rig.audited(), [demoted.id, dropped.id]);
}

#[tokio::test]
async fn saving_only_labels_leaves_every_session_alone() {
    let rig = Rig::new().await;
    let doubtful = rig.seed("doubtful", RoleCode::Coordinator, "older", None);
    let kept = rig.seed_kept();
    assert_eq!(rig.save(OLD).await["sessions_revoked"], 0);
    assert_eq!(rig.audited(), Vec::<i64>::new());
    let row = rig.row(doubtful.id);
    assert_eq!(row.revoked_at, None);
    assert_eq!(row.role_mapping_hash.as_deref(), Some("older"));
    rig.assert_kept(&kept, "label only").await;
}

#[tokio::test]
async fn between_commit_and_publish_kept_sessions_wait_and_revoked_ones_are_refused() {
    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    let demoted = rig.seed_demoted();
    let gate = rig.hooks.pause_at(HookPoint::AfterCommit);
    let save = rig.start_boss_save(NEW);
    within("commit", gate.wait_reached()).await;
    assert_eq!(rig.ram_hash(), hash_of(OLD), "memory is still the old one");
    assert_eq!(rig.row(kept.id).role_mapping_hash, Some(hash_of(NEW)));

    // The role that was just taken away is gone at once, for reads and writes, without a wait.
    rig.assert_revoked(&demoted, "in the window").await;
    let write = start(&rig.office, "POST", "/api/orders", &demoted.token);
    let (status, body) = joined("write in the window", write).await;
    assert_eq!(status, StatusCode::UNAUTHORIZED, "{body}");
    // A caller without a session never reaches the lock.
    let unknown = rig.me("no-such-token").await;
    assert_eq!(unknown.1["error_code"], "session_expired");

    let mut read = start(&rig.workshop, "GET", ME, &kept.token);
    let mut mapping = start(&rig.office, "GET", MAPPING, &rig.boss);
    assert_waiting(&mut read, "kept session").await;
    assert_waiting(&mut mapping, "the saver").await;

    gate.release();
    let (status, body) = joined("save", save).await;
    assert_eq!(status, StatusCode::OK, "{body}");
    assert_eq!(body["sessions_revoked"], 1);
    assert_eq!(joined("kept read", read).await.0, StatusCode::OK);
    let (status, mapping) = joined("saver read", mapping).await;
    assert_eq!(status, StatusCode::OK, "{mapping}");
    assert_eq!(mapping["revision"], body["revision"]);
    rig.assert_kept(&kept, "after the save").await;
    assert_eq!(rig.audited(), [demoted.id]);
}

#[tokio::test]
async fn only_a_mismatch_takes_the_lock() {
    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    let stale = rig.seed(
        "stale",
        RoleCode::Coordinator,
        "older",
        sids(&[SID_COORDINATOR_GROUP]),
    );
    rig.assert_revoked(&stale, "first use").await;

    let lock = Arc::clone(&rig.h.state.role_mapping_write_lock);
    let _held = lock.lock().await;
    rig.assert_kept(&kept, "matching hash").await;
    rig.assert_revoked(&stale, "a revoked session cannot queue again")
        .await;
    assert_eq!(rig.audited(), [stale.id]);
}

#[tokio::test]
async fn a_request_that_read_the_session_before_the_commit_reads_it_again() {
    let commits = [
        ("kept", StatusCode::OK, 0),
        ("revoked", StatusCode::UNAUTHORIZED, 0),
        ("untouched", StatusCode::UNAUTHORIZED, 1),
    ];
    for (outcome, expected, revoked_here) in commits {
        let rig = Rig::new().await;
        let session = rig.seed_kept();
        let mut events = rig.h.events.subscribe();
        // Memory is new while the request still reads the old row, as when a whole save fits between its two reads.
        let lock = Arc::clone(&rig.h.state.role_mapping_write_lock);
        let held = lock.lock().await;
        let json = mapping_json_from_pairs(NEW);
        let new = must(RoleMappingStore::from_bytes(json.as_bytes()), "new mapping");
        must(rig.h.state.role_mapping.replace(new), "publish");
        let mut read = start(&rig.workshop, "GET", ME, &session.token);
        assert_waiting(&mut read, outcome).await;
        let new = hash_of(NEW);
        match outcome {
            "kept" => rig.sql(&format!("UPDATE sessions SET role_mapping_hash = '{new}' WHERE username = 'kept'")),
            // Kept by the save, then signed out by a manager.
            "revoked" => rig.sql(&format!(
                "UPDATE sessions SET role_mapping_hash = '{new}', revoked_at = 1, revoked_by = '{SYSTEM}',
                 ad_sids_json = NULL WHERE username = 'kept'"
            )),
            _ => {}
        }
        drop(held);
        let (status, body) = joined("read", read).await;
        assert_eq!(status, expected, "{outcome}: {body}");
        assert_eq!(rig.audited().len(), revoked_here, "{outcome}");
        assert_eq!(revoked_events(&mut events).len(), revoked_here, "{outcome}");
        if expected == StatusCode::OK {
            rig.assert_kept(&session, outcome).await;
        } else {
            rig.assert_revoked(&session, outcome).await;
        }
    }
}

#[tokio::test]
async fn a_write_that_was_running_ends_with_its_session() {
    for (demote, expected, orders) in [
        (false, StatusCode::CREATED, 1),
        (true, StatusCode::UNAUTHORIZED, 0),
    ] {
        let rig = Rig::new().await;
        let session = if demote {
            rig.seed_demoted()
        } else {
            rig.seed_kept()
        };
        let gate = rig.hooks.pause_at(HookPoint::AfterAuthSession);
        let write = start(&rig.office, "POST", "/api/orders", &session.token);
        within("write authenticated", gate.wait_reached()).await;
        rig.save(NEW).await;
        gate.release();
        let (status, body) = joined("write", write).await;
        assert_eq!(status, expected, "{body}");
        let scope = printwork_server::domain::ActorScope::Manager("boss".to_string());
        let list = must(rig.h.db.list_orders(&scope, &Default::default()), "orders");
        assert_eq!(list.items.len(), orders);
    }
}

#[tokio::test]
async fn a_stop_at_any_point_leaves_database_and_file_on_the_same_hash() {
    let points = [
        (HookPoint::BeforeIntentWrite, false),
        (HookPoint::AfterIntentWrite, false),
        (HookPoint::BeforeRename, false),
        (HookPoint::AfterRename, false),
        (HookPoint::AfterDirSync, false),
        (HookPoint::BeforeCommit, false),
        (HookPoint::AfterCommit, true),
        (HookPoint::AfterRamPublish, true),
        (HookPoint::BeforeCleanup, true),
    ];
    for kind in [HookFaultKind::Crash, HookFaultKind::Fail] {
        for (point, committed) in points {
            let at = format!("{kind:?} {point:?}");
            let mut rig = Rig::new().await;
            let kept = rig.seed_kept();
            let demoted = rig.seed_demoted();
            match kind {
                HookFaultKind::Crash => rig.hooks.crash_at(point),
                HookFaultKind::Fail => rig.hooks.fail_at(point),
            }
            let mut events = rig.h.events.subscribe();
            let (status, _) = joined(&at, rig.start_boss_save(NEW)).await;
            assert_eq!(status, StatusCode::INTERNAL_SERVER_ERROR, "{at}");

            // A crash needs a restart, twice to see that recovery is stable. A failure recovers in place
            // and still tells the revoked sessions, some of them twice.
            if kind == HookFaultKind::Crash {
                must(rig.restart(), &at);
                must(rig.restart(), &at);
            } else {
                let mut told = revoked_events(&mut events);
                told.dedup();
                let revoked = if committed { vec![demoted.id] } else { vec![] };
                assert_eq!(told, revoked, "{at}");
            }

            let expected = hash_of(if committed { NEW } else { OLD });
            assert_eq!(rig.ram_hash(), expected, "{at}");
            let file = RoleMappingStore::load(&rig.h.role_mapping_path);
            assert_eq!(file.hash(), Some(expected.as_str()), "{at}");
            rig.assert_kept(&kept, &at).await;
            assert_eq!(rig.me(&rig.boss).await.0, StatusCode::OK, "{at}");
            if committed {
                rig.assert_revoked(&demoted, &at).await;
                assert_eq!(rig.audited(), [demoted.id], "{at}");
            } else {
                rig.assert_kept(&demoted, &at).await;
                assert!(rig.audited().is_empty(), "{at}");
            }
        }
    }
}

#[tokio::test]
async fn a_file_changed_by_hand_or_by_an_upgrade_still_revokes_everyone() {
    let mut rig = Rig::new().await;
    let kept = rig.seed_kept();
    rig.save(NEW).await;

    must(rig.restart(), "restart");
    rig.assert_kept(&kept, "same file").await;

    rig.edit_by_hand(&edited_by_hand());
    must(rig.restart(), "restart");
    rig.assert_revoked(&kept, "edited file").await;
    let (status, body) = rig.me(&rig.boss).await;
    assert_eq!(status, StatusCode::UNAUTHORIZED, "{body}");
}

/// `NEW` without the coordinators.
fn edited_by_hand() -> String {
    let mut pairs = NEW.to_vec();
    pairs.remove(1);
    mapping_json_from_pairs(&pairs)
}

const BROKEN: &str = "{\"schema_version\": 1";

#[tokio::test]
async fn a_restart_over_a_leftover_save_loads_a_hand_edit_only_when_valid() {
    let edited = edited_by_hand();
    let old = mapping_json_from_pairs(OLD);
    for (point, file, loads) in [
        (HookPoint::AfterIntentWrite, edited.as_str(), true),
        (HookPoint::BeforeCommit, &edited, true),
        (HookPoint::AfterCommit, &edited, true),
        (HookPoint::BeforeCleanup, &edited, true),
        (HookPoint::AfterCommit, &old, true),
        (HookPoint::BeforeCleanup, &old, true),
        (HookPoint::AfterCommit, BROKEN, false),
        (HookPoint::BeforeCleanup, BROKEN, false),
    ] {
        let at = format!("{point:?} {file}");
        let mut rig = Rig::new().await;
        let kept = rig.seed_kept();
        rig.hooks.crash_at(point);
        joined(&at, rig.start_boss_save(NEW)).await;
        rig.edit_by_hand(file);

        let first = rig.restart().ok();
        let by_hand = loads.then_some(RoleMappingRecoveryOutcome::LoadedHandEdit);
        assert_eq!(first, by_hand, "{at}");
        let again = rig.restart().ok();
        let loaded = loads.then_some(RoleMappingRecoveryOutcome::NoPendingIntentLoaded);
        assert_eq!(again, loaded, "{at}");

        let revision = loads.then(|| sha256_hex(file.as_bytes()));
        assert_eq!(rig.ram().revision(), revision.as_deref(), "{at}");
        assert_eq!(rig.file(), file, "{at}");
        rig.assert_revoked(&kept, &at).await;
        assert_eq!(rig.me(&rig.boss).await.0, StatusCode::UNAUTHORIZED, "{at}");
    }
}

#[tokio::test]
async fn a_running_server_never_loads_a_hand_edit() {
    let edited = edited_by_hand();
    for (point, file, serves) in [
        (HookPoint::AfterIntentWrite, edited.as_str(), OLD),
        (HookPoint::BeforeCommit, &edited, OLD),
        (HookPoint::BeforeCleanup, &edited, NEW),
        (HookPoint::BeforeCleanup, BROKEN, NEW),
    ] {
        let at = format!("{point:?} {file}");
        let mut rig = Rig::new().await;
        let kept = rig.seed_kept();
        // The clean-up of this save fails, the server goes on.
        rig.hooks.crash_at(point);
        joined(&at, rig.start_boss_save(NEW)).await;
        rig.edit_by_hand(file);

        let mut events = rig.h.events.subscribe();
        for _ in 0..2 {
            let (status, body) = joined(&at, rig.start_boss_save(OLD)).await;
            assert_eq!(status, StatusCode::CONFLICT, "{at}: {body}");
            assert_eq!(body["error_code"], "role_mapping_drift", "{at}");
        }
        assert_eq!(rig.ram_hash(), hash_of(serves), "{at}");
        assert_eq!(rig.file(), file, "{at}");
        assert!(must(rig.h.db.get_role_mapping_change(), &at).is_none());
        assert!(revoked_events(&mut events).is_empty(), "{at}");
        rig.assert_kept(&kept, &at).await;
        assert_eq!(rig.me(&rig.boss).await.0, StatusCode::OK, "{at}");

        must(rig.restart(), &at);
        rig.assert_revoked(&kept, &at).await;
    }
}

#[tokio::test]
async fn a_hand_edit_during_a_failing_save_is_neither_loaded_nor_undone() {
    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    let gate = rig.hooks.pause_at(HookPoint::AfterDirSync);
    rig.hooks.fail_at(HookPoint::BeforeCommit);
    let save = rig.start_boss_save(NEW);
    within("renamed", gate.wait_reached()).await;
    rig.edit_by_hand(&edited_by_hand());
    gate.release();
    let (status, body) = joined("save", save).await;
    assert_eq!(status, StatusCode::INTERNAL_SERVER_ERROR, "{body}");
    assert_eq!(rig.ram_hash(), hash_of(OLD));
    assert_eq!(rig.file(), edited_by_hand());
    rig.assert_kept(&kept, "failed save").await;
}

#[tokio::test]
async fn a_leftover_save_that_cannot_be_cleaned_up_locks_nobody_out() {
    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    rig.hooks.crash_at(HookPoint::BeforeCleanup);
    joined("save", rig.start_boss_save(NEW)).await;
    rig.sql(
        "CREATE TRIGGER stuck BEFORE DELETE ON role_mapping_change
         BEGIN SELECT RAISE(ABORT, 'stuck'); END",
    );
    let (status, body) = joined("next save", rig.start_boss_save(OLD)).await;
    assert_eq!(status, StatusCode::INTERNAL_SERVER_ERROR, "{body}");
    assert_eq!(rig.ram_hash(), hash_of(NEW));
    rig.assert_kept(&kept, "still served").await;
}

#[tokio::test]
async fn a_committed_save_whose_rename_was_lost_rolls_forward_unless_edited_by_hand() {
    let old = mapping_json_from_pairs(OLD);
    for (file, outcome) in [
        (old, RoleMappingRecoveryOutcome::RolledForwardToNew),
        (edited_by_hand(), RoleMappingRecoveryOutcome::LoadedHandEdit),
    ] {
        let mut rig = Rig::new().await;
        let kept = rig.seed_kept();
        rig.hooks.crash_at(HookPoint::AfterCommit);
        joined("save", rig.start_boss_save(NEW)).await;
        let intent = must(rig.h.db.get_role_mapping_change(), "read intent");
        let intent = must_some(intent, "intent");
        let main = rig.h.role_mapping_path.clone();
        let staged = printwork_server::role_mapping::temp_new_path(&main, &intent.operation_id);
        must(std::fs::rename(&main, must(staged, "staged path")), "undo");
        rig.edit_by_hand(&file);

        assert_eq!(must(rig.restart(), "restart"), outcome);
        if outcome == RoleMappingRecoveryOutcome::RolledForwardToNew {
            assert_eq!(rig.ram_hash(), hash_of(NEW));
            rig.assert_kept(&kept, "rolled forward").await;
        } else {
            assert_eq!(rig.file(), file);
            rig.assert_revoked(&kept, "edited by hand").await;
        }
    }
}

#[tokio::test]
async fn the_hourly_purge_forgets_the_sids_of_expired_sessions() {
    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    let expired = rig.seed_demoted();
    rig.sql("UPDATE sessions SET expires_at = 1 WHERE username = 'demoted'");
    assert_eq!(must(rig.h.db.purge_expired_sessions(0), "purge"), 0);
    let row = rig.row(expired.id);
    assert_eq!((row.ad_sids_json, row.revoked_at), (None, None));
    rig.assert_kept(&kept, "after the purge").await;
}

#[tokio::test]
async fn a_login_during_a_save_gets_the_new_role() {
    for point in [HookPoint::BeforeCommit, HookPoint::AfterCommit] {
        let rig = Rig::new().await;
        let before = login_via(&rig.workshop, "coord1", "secret").await.1;
        assert_eq!(before["actor"]["role_code"], "coordinator");
        let mut pairs = OLD.to_vec();
        pairs[1].2 = "operator";
        let gate = rig.hooks.pause_at(point);
        let save = rig.start_boss_save(&pairs);
        within("save", gate.wait_reached()).await;
        let workshop = rig.workshop.clone();
        let mut login = tokio::spawn(async move { login_via(&workshop, "coord1", "secret").await });
        assert_waiting(&mut login, "login").await;
        gate.release();
        assert_eq!(joined("save", save).await.0, StatusCode::OK);

        let (status, after) = joined("login", login).await;
        assert_eq!(status, StatusCode::OK, "{after}");
        assert_eq!(after["actor"]["role_code"], "operator");
        let session = |login: &Value| Session {
            id: must_some(login["session_id"].as_i64(), "session id"),
            token: must_some(login["token"].as_str(), "token").to_string(),
        };
        rig.assert_kept(&session(&after), "new login").await;
        rig.assert_revoked(&session(&before), "old login").await;
    }
}

#[tokio::test]
async fn event_streams_end_only_for_revoked_sessions() {
    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    let demoted = rig.seed_demoted();
    // More leftovers than the event channel holds: announcing them would cut every open stream.
    rig.sql(
        "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 300)
         INSERT INTO sessions (token_hash, username, display_name, role_code, device_id, created_at, expires_at)
         SELECT 'leftover-' || i, 'u', 'U', 'operator', 'PC', 1, 2 FROM n",
    );
    let open = async |token: &str| {
        let request = Request::builder()
            .uri("/api/events")
            .header(header::AUTHORIZATION, format!("Bearer {token}"))
            .header("X-PrintWork-Client-Version", "1.0.0")
            .body(Body::empty());
        let request = must(request, "stream request");
        let response = must(rig.workshop.clone().oneshot(request).await, "stream");
        assert_eq!(response.status(), StatusCode::OK);
        response.into_body()
    };
    async fn next_event(body: &mut Body) -> Option<String> {
        let frame = within("stream frame", body.frame()).await?;
        let frame = must(frame, "frame");
        let text = must_some(frame.data_ref(), "frame data").to_vec();
        let text = must(String::from_utf8(text), "UTF-8");
        let json = must_some(text.strip_prefix("data: "), "data line");
        let event: Value = must(serde_json::from_str(json.trim()), "event JSON");
        Some(must_some(event["type"].as_str(), "event type").to_string())
    }
    let mut streams = [
        (open(&kept.token).await, false),
        (open(&rig.boss).await, false),
        (open(&demoted.token).await, true),
    ];
    for (body, _) in &mut streams {
        assert_eq!(next_event(body).await.as_deref(), Some("stream_ready"));
    }

    assert_eq!(rig.save(NEW).await["sessions_revoked"], 1);
    let item = json!({ "name": "Can bong" });
    let uri = "/api/catalogs/post-processes";
    let (status, body) = send(&rig.workshop, "POST", uri, Some(&kept.token), Some(item)).await;
    assert_eq!(status, StatusCode::CREATED, "{body}");
    for (body, revoked) in &mut streams {
        if *revoked {
            assert_eq!(next_event(body).await.as_deref(), Some("session_revoked"));
            assert_eq!(next_event(body).await, None);
        } else {
            assert_eq!(next_event(body).await.as_deref(), Some("catalog.updated"));
        }
    }
}

#[tokio::test]
async fn web_sockets_end_only_for_revoked_sessions() {
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::{TcpListener, TcpStream};

    /// The type of the next event; `None` when the server closes the socket.
    async fn next_event(socket: &mut TcpStream) -> Option<String> {
        let mut head = [0; 2];
        must(within("frame", socket.read_exact(&mut head)).await, "frame");
        if head[0] == 0x88 {
            return None;
        }
        assert_eq!(head[0], 0x81, "a whole text frame");
        let size = match head[1] {
            126 => usize::from(must(socket.read_u16().await, "frame size")),
            size => usize::from(size),
        };
        let mut text = vec![0; size];
        must(
            within("frame", socket.read_exact(&mut text)).await,
            "frame text",
        );
        let event: Value = must(serde_json::from_slice(&text), "event JSON");
        Some(must_some(event["type"].as_str(), "event type").to_string())
    }

    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    let demoted = rig.seed_demoted();
    let listener = must(TcpListener::bind("127.0.0.1:0").await, "bind");
    let address = must(listener.local_addr(), "address");
    let service = rig
        .workshop
        .clone()
        .into_make_service_with_connect_info::<SocketAddr>();
    let server = tokio::spawn(async move { axum::serve(listener, service).await });
    let open = async |token: &str| {
        let mut socket = must(TcpStream::connect(address).await, "connect");
        let request = format!(
            "GET /api/events HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {token}\r\n\
             X-PrintWork-Client-Version: 1.0.0\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n\
             Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: {}\r\n\r\n",
            websocket_key()
        );
        must(socket.write_all(request.as_bytes()).await, "handshake");
        let mut reply = Vec::new();
        while !reply.ends_with(b"\r\n\r\n") {
            reply.push(must(within("reply", socket.read_u8()).await, "reply"));
        }
        let reply = String::from_utf8_lossy(&reply).to_string();
        assert!(reply.starts_with("HTTP/1.1 101"), "{reply}");
        assert_eq!(
            next_event(&mut socket).await.as_deref(),
            Some("stream_ready")
        );
        socket
    };
    let mut kept_socket = open(&kept.token).await;
    let mut demoted_socket = open(&demoted.token).await;

    rig.save(NEW).await;
    let item = json!({ "name": "Can bong" });
    let uri = "/api/catalogs/post-processes";
    let (status, body) = send(&rig.workshop, "POST", uri, Some(&kept.token), Some(item)).await;
    assert_eq!(status, StatusCode::CREATED, "{body}");

    let told = next_event(&mut demoted_socket).await;
    assert_eq!(told.as_deref(), Some("session_revoked"));
    assert_eq!(next_event(&mut demoted_socket).await, None);
    let told = next_event(&mut kept_socket).await;
    assert_eq!(told.as_deref(), Some("catalog.updated"));
    server.abort();
    let _ = server.await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn requests_during_many_saves_never_lose_a_kept_session() {
    let rig = Rig::new().await;
    let kept = rig.seed_kept();
    let stop = Arc::new(std::sync::atomic::AtomicBool::new(false));
    let readers: Vec<_> = (0..4)
        .map(|_| {
            let (router, token) = (rig.workshop.clone(), kept.token.clone());
            let stop = Arc::clone(&stop);
            tokio::spawn(async move {
                let mut reads = 0;
                while !stop.load(std::sync::atomic::Ordering::Relaxed) {
                    let (status, body) = send(&router, "GET", ME, Some(&token), None).await;
                    assert_eq!(status, StatusCode::OK, "{body}");
                    reads += 1;
                    tokio::task::yield_now().await;
                }
                reads
            })
        })
        .collect();
    for round in 0..10 {
        let demoted = rig.seed(
            &format!("demoted {round}"),
            RoleCode::Coordinator,
            &hash_of(OLD),
            sids(&[DEMOTED]),
        );
        assert_eq!(rig.save(NEW).await["sessions_revoked"], 1);
        rig.assert_revoked(&demoted, "round").await;
        rig.save(OLD).await;
    }
    stop.store(true, std::sync::atomic::Ordering::Relaxed);
    for reader in readers {
        let reads: i32 = must(within("reader", reader).await, "reader");
        assert!(reads > 0);
    }
    rig.assert_kept(&kept, "all rounds").await;
}
