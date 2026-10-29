use printwork_server::config::{Config, Role};

const FULL_CONFIG: &str = r#"
listen = "127.0.0.1:8080"
db_path = "/data/printwork.db"
backup_dir = "/data/backup"
archive_dir = "/data/backup/archive"
audit_path = "/data/audit.log"
realm = "NAS.LOCAL"
kdc = ["nas.nas-local.local"]
base_dn = "DC=nas,DC=local"
ldap_url = "ldap://nas.adver-tt.local:389"
sasl_host = "nas.adver-tt.local"
allowed_extensions = [".pdf", ".tif"]
session_ttl_minutes = 480
ws_ping_seconds = 25
login_lockout_attempts = 5
min_version = "0.1.0"
timezone = "Asia/Ho_Chi_Minh"
log_level = "info"

[ou_role_map]
"Administration Dept." = "manager"
"Office Dept." = "coordinator"
"Production Dept." = "operator"
"#;

#[test]
fn parses_a_complete_config() {
    let config = Config::from_toml_str(FULL_CONFIG).expect("valid config");
    assert_eq!(config.listen, "127.0.0.1:8080");
    assert_eq!(config.kdc, vec!["nas.nas-local.local".to_string()]);
    assert_eq!(config.session_ttl_minutes, 480);
    assert_eq!(config.ws_ping_seconds, 25);
    assert_eq!(
        config.ou_role_map.get("Office Dept."),
        Some(&Role::Coordinator)
    );
    assert_eq!(
        config.ou_role_map.get("Production Dept."),
        Some(&Role::Operator)
    );
}

#[test]
fn rejects_unknown_keys() {
    let raw = FULL_CONFIG.replace("log_level = \"info\"", "log_level = \"info\"\nbogus = 1");
    let error = Config::from_toml_str(&raw).expect_err("unknown key must be rejected");
    assert!(error.to_string().contains("bogus"));
}

#[test]
fn rejects_a_missing_required_key() {
    let raw = FULL_CONFIG.replace("ws_ping_seconds = 25\n", "");
    let error = Config::from_toml_str(&raw).expect_err("missing key must be rejected");
    assert!(error.to_string().contains("ws_ping_seconds"));
}

#[test]
fn rejects_a_zero_session_lifetime() {
    let raw = FULL_CONFIG.replace("session_ttl_minutes = 480", "session_ttl_minutes = 0");
    let error = Config::from_toml_str(&raw).expect_err("zero lifetime must be rejected");
    assert!(error.to_string().contains("session_ttl_minutes"));
}

#[test]
fn rejects_an_empty_kdc_list() {
    let raw = FULL_CONFIG.replace("kdc = [\"nas.nas-local.local\"]", "kdc = []");
    let error = Config::from_toml_str(&raw).expect_err("empty kdc must be rejected");
    assert!(error.to_string().contains("kdc"));
}
