use std::collections::{BTreeMap, HashMap};
use std::path::PathBuf;

use printwork_server::auth::{
    AuthError, AuthService, CredentialVerifier, DirectoryLookup, DirectoryUser, LoginLimiter,
};
use printwork_server::config::Role;
use printwork_server::db;
use printwork_server::session;
use rusqlite::Connection;
use tempfile::TempDir;

const NOW: i64 = 1_767_200_400_000;
const TTL: i64 = 8 * 60 * 60 * 1000;

fn scratch_dir() -> TempDir {
    let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../target/test-data");
    std::fs::create_dir_all(&base).expect("create scratch directory");
    tempfile::Builder::new()
        .prefix("auth-")
        .tempdir_in(base)
        .expect("temp dir")
}

fn database() -> (Connection, TempDir) {
    let dir = scratch_dir();
    let mut conn = db::open(&dir.path().join("printwork.db")).expect("open database");
    db::migrate(&mut conn).expect("migrate database");
    (conn, dir)
}

fn ou_map() -> BTreeMap<String, Role> {
    BTreeMap::from([
        ("Administration Dept.".to_string(), Role::Manager),
        ("Office Dept.".to_string(), Role::Coordinator),
        ("Production Dept.".to_string(), Role::Operator),
    ])
}

struct FakeVerifier {
    passwords: HashMap<String, String>,
}

impl CredentialVerifier for FakeVerifier {
    fn verify(&self, username: &str, password: &str) -> Result<bool, AuthError> {
        Ok(self
            .passwords
            .get(username)
            .is_some_and(|expected| expected == password))
    }
}

struct FakeDirectory {
    users: HashMap<String, DirectoryUser>,
    down: bool,
}

impl DirectoryLookup for FakeDirectory {
    fn lookup(&self, username: &str) -> Result<Option<DirectoryUser>, AuthError> {
        if self.down {
            return Err(AuthError::DirectoryUnavailable("ldap down".to_string()));
        }
        Ok(self.users.get(username).cloned())
    }
}

fn user(username: &str, display_name: &str, dn: &str) -> DirectoryUser {
    DirectoryUser {
        username: username.to_string(),
        display_name: display_name.to_string(),
        dn: dn.to_string(),
    }
}

fn service(threshold: u32) -> AuthService<FakeVerifier, FakeDirectory> {
    let verifier = FakeVerifier {
        passwords: HashMap::from([
            ("In01".to_string(), "correct".to_string()),
            ("Thao".to_string(), "correct".to_string()),
        ]),
    };
    let directory = FakeDirectory {
        users: HashMap::from([
            (
                "In01".to_string(),
                user("In01", "In 01", "CN=In 01,OU=Production Dept.,DC=adver-tt,DC=local"),
            ),
            (
                "Thao".to_string(),
                user("Thao", "Thao", "CN=Thao,OU=Office Dept.,DC=adver-tt,DC=local"),
            ),
            (
                "Guest".to_string(),
                user("Guest", "Guest", "CN=Guest,OU=Contractors,DC=adver-tt,DC=local"),
            ),
        ]),
        down: false,
    };
    AuthService::new(verifier, directory, LoginLimiter::new(threshold, 15 * 60 * 1000))
}

#[test]
fn a_valid_login_creates_a_session_with_the_mapped_role() {
    let (conn, _dir) = database();
    let auth = service(5);
    let login = auth
        .login(&conn, "Thao", "correct", NOW, TTL, &ou_map())
        .expect("login");

    assert_eq!(login.username, "Thao");
    assert_eq!(login.role, Role::Coordinator);

    let stored = session::lookup(&conn, &login.token, NOW).expect("lookup");
    assert_eq!(stored.expect("session").username, "Thao");
}

#[test]
fn a_wrong_password_counts_up_and_then_blocks() {
    let (conn, _dir) = database();
    let auth = service(3);

    for _ in 0..3 {
        let error = auth
            .login(&conn, "In01", "wrong", NOW, TTL, &ou_map())
            .expect_err("wrong password");
        assert!(matches!(error, AuthError::InvalidCredentials));
    }
    let blocked = auth
        .login(&conn, "In01", "correct", NOW, TTL, &ou_map())
        .expect_err("blocked");
    assert!(matches!(blocked, AuthError::Locked));

    let later = NOW + 16 * 60 * 1000;
    assert!(
        auth.login(&conn, "In01", "correct", later, TTL, &ou_map())
            .is_ok(),
        "the window must expire"
    );
}

#[test]
fn an_unmapped_ou_is_rejected() {
    let (conn, _dir) = database();
    let auth = AuthService::new(
        FakeVerifier {
            passwords: HashMap::from([("Guest".to_string(), "correct".to_string())]),
        },
        FakeDirectory {
            users: HashMap::from([(
                "Guest".to_string(),
                user("Guest", "Guest", "CN=Guest,OU=Contractors,DC=adver-tt,DC=local"),
            )]),
            down: false,
        },
        LoginLimiter::new(5, 15 * 60 * 1000),
    );
    let error = auth
        .login(&conn, "Guest", "correct", NOW, TTL, &ou_map())
        .expect_err("unmapped ou");
    assert!(matches!(error, AuthError::UnmappedOu));
}

#[test]
fn a_directory_failure_is_not_a_wrong_password() {
    let (conn, _dir) = database();
    let auth = AuthService::new(
        FakeVerifier {
            passwords: HashMap::from([("In01".to_string(), "correct".to_string())]),
        },
        FakeDirectory {
            users: HashMap::new(),
            down: true,
        },
        LoginLimiter::new(3, 15 * 60 * 1000),
    );

    let error = auth
        .login(&conn, "In01", "correct", NOW, TTL, &ou_map())
        .expect_err("directory down");
    assert!(matches!(error, AuthError::DirectoryUnavailable(_)));

    // Not counted: the user is not blocked afterwards.
    assert!(!auth.is_blocked("In01", NOW));
}

#[test]
fn an_expired_session_is_not_returned() {
    let (conn, _dir) = database();
    let auth = service(5);
    let login = auth
        .login(&conn, "In01", "correct", NOW, TTL, &ou_map())
        .expect("login");

    let expired = session::lookup(&conn, &login.token, NOW + TTL + 1).expect("lookup");
    assert!(expired.is_none());
}

#[test]
fn purging_removes_only_expired_sessions() {
    let (conn, _dir) = database();
    let auth = service(5);
    auth.login(&conn, "In01", "correct", NOW, TTL, &ou_map())
        .expect("first");
    let removed = session::purge_expired(&conn, NOW + TTL - 1).expect("purge before expiry");
    assert_eq!(removed, 0, "a live session must survive");
    let removed = session::purge_expired(&conn, NOW + TTL + 1).expect("purge after expiry");
    assert_eq!(removed, 1);
}
