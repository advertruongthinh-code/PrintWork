//! End-to-end login probe for the Linux container.
//! Reads configuration from the environment so no credential lives in the repo.

#[cfg(not(target_os = "linux"))]
fn main() {
    eprintln!("login_probe only runs on linux");
}

#[cfg(target_os = "linux")]
fn main() -> Result<(), Box<dyn std::error::Error>> {
    use std::collections::BTreeMap;

    use printwork_server::ad::AdDirectory;
    use printwork_server::auth::{AuthService, LoginLimiter};
    use printwork_server::config::Role;
    use printwork_server::db;
    use printwork_server::krb5::Krb5Verifier;

    let username = std::env::var("PW_USER")?;
    let password = std::env::var("PW_PASS")?;
    let realm = std::env::var("PW_REALM")?;
    let url = std::env::var("PW_LDAP_URL")?;
    let base_dn = std::env::var("PW_BASE_DN")?;
    let sasl_host = std::env::var("PW_SASL_HOST")?;
    let db_path = std::env::var("PW_DB_PATH").unwrap_or_else(|_| "/tmp/probe.db".to_string());

    let mut conn = db::open(std::path::Path::new(&db_path))?;
    db::migrate(&mut conn)?;

    let ou_map = BTreeMap::from([
        ("Administration Dept.".to_string(), Role::Manager),
        ("Office Dept.".to_string(), Role::Coordinator),
        ("Production Dept.".to_string(), Role::Operator),
    ]);
    let auth = AuthService::new(
        Krb5Verifier::new(realm),
        AdDirectory::new(url, base_dn, sasl_host),
        LoginLimiter::new(5, 15 * 60 * 1000),
    );

    let login = auth.login(
        &conn,
        &username,
        &password,
        db::now_ms(),
        8 * 60 * 60 * 1000,
        &ou_map,
    )?;
    println!(
        "LOGIN_OK user={} display={} role={:?} token_len={}",
        login.username,
        login.display_name,
        login.role,
        login.token.len()
    );
    Ok(())
}
