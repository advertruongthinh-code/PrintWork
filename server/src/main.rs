use std::path::Path;
use std::sync::{Arc, Mutex};

use printwork_server::config::Config;
use printwork_server::db;
use printwork_server::http::{AppState, router};
use printwork_server::login::{LoginService, UnavailableLogin};

#[cfg(target_os = "linux")]
use printwork_server::login::AdLogin;

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let config_path = std::env::args()
        .nth(1)
        .unwrap_or_else(|| "printwork.toml".to_string());
    let config = Config::load(Path::new(&config_path))?;

    let mut conn = db::open(&config.db_path)?;
    db::migrate(&mut conn)?;

    #[cfg(target_os = "linux")]
    let login: Arc<dyn LoginService> = Arc::new(AdLogin::new(&config));
    #[cfg(not(target_os = "linux"))]
    let login: Arc<dyn LoginService> = Arc::new(UnavailableLogin);

    let ttl_ms = i64::from(config.session_ttl_minutes) * 60_000;
    let (hub, _hub_keepalive) = tokio::sync::broadcast::channel(256);
    let state = Arc::new(AppState {
        db: Mutex::new(conn),
        login,
        ttl_ms,
        allowed_extensions: config.allowed_extensions.clone(),
        audit_path: config.audit_path.clone(),
        hub,
    });

    let listener = tokio::net::TcpListener::bind(&config.listen).await?;
    printwork_server::scheduler::spawn(state.clone(), config.report_day);
    println!("printwork-server listening on {}", config.listen);
    axum::serve(listener, router(state)).await?;
    Ok(())
}
