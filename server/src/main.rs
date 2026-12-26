//! PrintWork v1.0 server binary entrypoint.

use std::collections::BTreeMap;
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use tokio::net::TcpListener;
use tracing_subscriber::EnvFilter;

use printwork_server::auth::{AdAuthenticator, LoginRateLimiter};
use printwork_server::config::{AppConfig, load_secret_file, read_release_manifest};
use printwork_server::db::{Db, recover_role_mapping_change};
use printwork_server::domain::{NetworkZone, now_ms};
use printwork_server::events::EventHub;
use printwork_server::files::{
    FileBackend, FileService, cleanup_stale_data_tmp, run_old_version_recycle_pass,
    run_pending_dropzone_cleanup, run_pending_recycle_pass, run_retention_recycle_pass,
};
use printwork_server::nas_probe::{NasProbeState, WorkshopProbeClient};
use printwork_server::role_mapping::{
    RoleMappingFs, RoleMappingStore, SharedRoleMappingStore, StdRoleMappingFs,
};
use printwork_server::routes::{AppState, build_router};

#[tokio::main]
async fn main() {
    let filter = EnvFilter::try_from_default_env().unwrap_or_else(|_| EnvFilter::new("info"));
    tracing_subscriber::fmt().with_env_filter(filter).init();

    if let Err(err) = run().await {
        tracing::error!(error = %err, "printwork-server exited with error");
        std::process::exit(1);
    }
}

async fn run() -> Result<(), Box<dyn std::error::Error>> {
    let cfg = AppConfig::from_env()?;
    let mut listeners = Vec::new();
    for (address, zone) in [
        (Some(cfg.public_listen_addr), NetworkZone::OfficeLan),
        (cfg.tailscale_listen_addr, NetworkZone::WorkshopLan),
        (cfg.tunnel_listen_addr, NetworkZone::ExternalInternet),
    ] {
        if let Some(address) = address {
            let listener = TcpListener::bind(address).await?;
            tracing::info!(addr = %address, network_zone = zone.as_str(), "listener bound");
            listeners.push((listener, zone));
        }
    }
    let tmp_dir = cfg.data_dir.join("tmp");
    std::fs::create_dir_all(&tmp_dir)?;
    let cleaned_data_tmp = cleanup_stale_data_tmp(&tmp_dir, Duration::from_secs(0))?;

    let db = Db::open_with_deployment(&cfg.data_dir.join("printwork.db"), cfg.deployment_id)?;

    // Startup step 2: recover any pending role_mapping_change BEFORE cleanup passes and serving.
    let role_mapping_fs: Arc<dyn RoleMappingFs> = Arc::new(StdRoleMappingFs);
    let role_mapping = SharedRoleMappingStore::new(RoleMappingStore::empty());
    match recover_role_mapping_change(
        &db,
        &cfg.role_mapping_file,
        role_mapping_fs.as_ref(),
        &role_mapping,
    ) {
        Ok(outcome) => {
            let snap = role_mapping.current().ok();
            tracing::info!(
                ?outcome,
                loaded = snap.as_ref().is_some_and(|s| s.is_loaded()),
                entries = snap.as_ref().map_or(0, |s| s.entry_count()),
                "role mapping startup recovery completed"
            );
        }
        Err(err) => {
            tracing::error!(
                error = %err,
                "role mapping recovery failed; starting fail-closed until restored via Deployer"
            );
        }
    }

    if let Err(err) = read_release_manifest(&cfg.updates_dir) {
        tracing::warn!(error = %err, "release manifest invalid or missing; server starting in degraded mode");
    }

    let synced_years = db.sync_order_sequences_from_disk(&cfg.sanxuat_dir)?;
    tracing::info!(synced_years, "synchronized order sequences from SanXuat");

    let _ds923_pass = load_secret_file(&cfg.ds923_smb_secret_file)?;
    let _probe_pass = load_secret_file(&cfg.workshop_probe_secret_file)?;

    #[cfg(target_os = "linux")]
    let (file_backend, probe_client, ad_auth): (
        Arc<dyn FileBackend>,
        Arc<dyn WorkshopProbeClient>,
        Arc<dyn AdAuthenticator>,
    ) = {
        use printwork_server::auth::Krb5LdapAuthenticator;
        use printwork_server::files::SmbFicloneBackend;
        use printwork_server::nas_probe::SmbWorkshopProbeClient;

        let backend = Arc::new(SmbFicloneBackend::new(
            cfg.dropzone_dir.clone(),
            cfg.sanxuat_dir.clone(),
            tmp_dir.clone(),
            cfg.ds923_smb_host.clone(),
            cfg.ds923_smb_username.clone(),
            _ds923_pass,
        ));
        let probe = Arc::new(SmbWorkshopProbeClient::new(
            cfg.workshop_tailscale_probe_target.clone(),
            cfg.workshop_probe_username.clone(),
            _probe_pass,
            tmp_dir.clone(),
            Duration::from_millis(cfg.nas_probe_timeout_ms),
        ));
        let ad = Arc::new(Krb5LdapAuthenticator::new(
            cfg.ad_realm.clone(),
            cfg.ad_ldap_url.clone(),
            cfg.ad_base_dn.clone(),
        )?);
        (backend, probe, ad)
    };

    #[cfg(not(target_os = "linux"))]
    let (file_backend, probe_client, ad_auth): (
        Arc<dyn FileBackend>,
        Arc<dyn WorkshopProbeClient>,
        Arc<dyn AdAuthenticator>,
    ) = {
        use printwork_server::auth::StubAdAuthenticator;
        use printwork_server::files::LocalTestFileBackend;
        use printwork_server::nas_probe::LocalWorkshopProbeClient;

        let backend = Arc::new(LocalTestFileBackend::new(
            cfg.dropzone_dir.clone(),
            cfg.sanxuat_dir.clone(),
        ));
        let probe = Arc::new(LocalWorkshopProbeClient::new(cfg.sanxuat_dir.clone()));
        let ad = Arc::new(StubAdAuthenticator);
        (backend, probe, ad)
    };

    let files = Arc::new(FileService::new(
        file_backend,
        cfg.dropzone_dir.clone(),
        cfg.dropzone_stable_secs,
    ));

    let cleaned_dz = run_pending_dropzone_cleanup(&db, &files).await?;
    let cleaned_pending_recycle = run_pending_recycle_pass(&db, &files, &cfg.sanxuat_dir).await?;
    let cleaned_tmp = files
        .backend
        .cleanup_stale_tmp_files(Duration::from_secs(3600))?;
    tracing::info!(
        cleaned_dz,
        cleaned_pending_recycle,
        cleaned_tmp,
        cleaned_data_tmp,
        "startup cleanup completed"
    );

    let nas_probe = Arc::new(NasProbeState::new());
    let events = EventHub::new();
    let thumbs = printwork_server::thumbs::ThumbnailService::from_optional(
        cfg.thumbs_socket_path.clone(),
        cfg.thumbs_cache_dir.clone(),
        cfg.thumbs_cache_max_bytes,
    );

    spawn_background_tasks(
        db.clone(),
        files.clone(),
        nas_probe.clone(),
        probe_client,
        cfg.sanxuat_dir.clone(),
        cfg.nas_probe_interval_secs,
        cfg.v_cleanup_buffer_secs,
    );
    tracing::info!(
        enabled = db.get_admin_settings()?.monthly_auto_close,
        "automatic monthly closing at start"
    );
    let db_close = db.clone();
    tokio::spawn(async move {
        let mut last_error = None;
        // Due at 23:59, so a pass every 30 seconds closes the month before midnight.
        let mut tick = tokio::time::interval(Duration::from_secs(30));
        loop {
            tick.tick().await;
            db_close.run_monthly_auto_close_pass(now_ms(), &mut last_error);
        }
    });

    let state = AppState {
        db,
        files,
        nas_probe,
        events,
        ad_auth,
        rate_limiter: Arc::new(LoginRateLimiter::new()),
        updates_dir: cfg.updates_dir,
        tmp_dir,
        dropzone_dir: cfg.dropzone_dir,
        sanxuat_dir: cfg.sanxuat_dir,
        thumbs,
        fallback_min_supported_version: cfg.min_supported_version,
        server_version: cfg.server_version,
        deployment_id: cfg.deployment_id,
        ad_ldap_configured: cfg!(target_os = "linux") && !cfg.ad_ldap_url.is_empty(),
        ad_realm: cfg.ad_realm,
        trusted_proxy_ips: Arc::new(cfg.trusted_proxy_ips),
        role_mapping,
        role_mapping_path: cfg.role_mapping_file,
        role_mapping_fs,
        role_mapping_write_lock: Arc::new(tokio::sync::Mutex::new(())),
        #[cfg(feature = "test-hooks")]
        test_hooks: None,
    };

    let (shutdown_tx, shutdown_rx) = tokio::sync::watch::channel(false);
    tokio::spawn(async move {
        shutdown_signal().await;
        let _ = shutdown_tx.send(true);
    });

    let servers = listeners.into_iter().map(|(listener, zone)| {
        let router = build_router(state.clone(), zone, cfg.workshop_proxy_ip);
        axum::serve(
            listener,
            router.into_make_service_with_connect_info::<SocketAddr>(),
        )
        .with_graceful_shutdown(wait_for_shutdown(shutdown_rx.clone()))
        .into_future()
    });
    futures_util::future::try_join_all(servers).await?;
    Ok(())
}

async fn wait_for_shutdown(mut rx: tokio::sync::watch::Receiver<bool>) {
    if !*rx.borrow() {
        let _ = rx.changed().await;
    }
}

fn spawn_background_tasks(
    db: Db,
    files: Arc<FileService>,
    nas_probe: Arc<NasProbeState>,
    probe_client: Arc<dyn WorkshopProbeClient>,
    sanxuat_dir: std::path::PathBuf,
    probe_interval_secs: u64,
    v_cleanup_buffer_secs: u64,
) {
    let files_dz = files.clone();
    let db_dz = db.clone();
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_secs(1));
        loop {
            tick.tick().await;
            let Ok(staged) = db_dz.list_dropzone_items() else {
                continue;
            };
            if staged.is_empty() {
                continue;
            }
            let attached = db_dz
                .list_attached_dropzone_map()
                .unwrap_or_else(|_| BTreeMap::new());
            if let Err(err) = files_dz.inspect_staged_dropzone(&staged, &attached) {
                tracing::debug!(error = %err, "dropzone staged inspect error");
            }
        }
    });

    let db_probe = db.clone();
    let files_probe = files.clone();
    let probe_state = nas_probe.clone();
    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_secs(probe_interval_secs.max(5)));
        loop {
            tick.tick().await;
            if let Err(err) = probe_state
                .run_probe_once(&db_probe, &files_probe, probe_client.as_ref())
                .await
            {
                tracing::warn!(error = %err, "dual-nas probe pass failed");
            }
            if let Err(err) = run_old_version_recycle_pass(
                &db_probe,
                &files_probe,
                &probe_state,
                v_cleanup_buffer_secs,
            )
            .await
            {
                tracing::warn!(error = %err, "old-version recycle pass failed");
            }
        }
    });

    tokio::spawn(async move {
        let mut tick = tokio::time::interval(Duration::from_secs(3600));
        loop {
            tick.tick().await;
            if let Err(err) = run_pending_recycle_pass(&db, &files, &sanxuat_dir).await {
                tracing::warn!(error = %err, "pending recycle pass failed");
            }
            if let Err(err) = run_retention_recycle_pass(&db, &files).await {
                tracing::warn!(error = %err, "retention recycle pass failed");
            }
            let cutoff = now_ms().saturating_sub(30 * 24 * 3600 * 1000);
            if let Err(err) = db.purge_expired_sessions(cutoff) {
                tracing::warn!(error = %err, "session purge failed");
            }
        }
    });
}

async fn shutdown_signal() {
    let ctrl_c = async {
        let _ = tokio::signal::ctrl_c().await;
    };
    #[cfg(unix)]
    let terminate = async {
        if let Ok(mut sig) =
            tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate())
        {
            sig.recv().await;
        }
    };
    #[cfg(not(unix))]
    let terminate = std::future::pending::<()>();

    tokio::select! {
        _ = ctrl_c => {},
        _ = terminate => {},
    }
}
