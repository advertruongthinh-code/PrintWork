//! Environment configuration and update manifest parsing.

use std::env;
use std::net::{IpAddr, SocketAddr};
use std::path::{Path, PathBuf};
use std::str::FromStr;

use serde::{Deserialize, Serialize};
use uuid::{Uuid, Variant, Version};

use crate::domain::SemVer;
use crate::error::{AppError, ErrorCode};

#[derive(Debug, Clone)]
pub struct AppConfig {
    pub public_listen_addr: SocketAddr,
    pub tailscale_listen_addr: Option<SocketAddr>,
    pub trusted_proxy_ips: Vec<IpAddr>,
    pub data_dir: PathBuf,
    pub dropzone_dir: PathBuf,
    pub sanxuat_dir: PathBuf,
    pub updates_dir: PathBuf,
    pub ds923_smb_host: String,
    pub ds923_smb_username: String,
    pub ds923_smb_secret_file: PathBuf,
    pub workshop_tailscale_probe_target: String,
    pub workshop_probe_username: String,
    pub workshop_probe_secret_file: PathBuf,
    pub ad_realm: String,
    pub ad_ldap_url: String,
    pub ad_base_dn: String,
    pub min_supported_version: String,
    pub version_file: PathBuf,
    pub server_version: String,
    pub dropzone_stable_secs: u64,
    pub v_cleanup_buffer_secs: u64,
    pub nas_probe_interval_secs: u64,
    pub nas_probe_timeout_ms: u64,
    pub deployment_id: Uuid,
    pub thumbs_socket_path: Option<PathBuf>,
    pub thumbs_cache_dir: Option<PathBuf>,
    pub thumbs_cache_max_bytes: u64,
}

impl AppConfig {
    pub fn from_env() -> Result<Self, AppError> {
        let listen_raw = env_or_default("PUBLIC_LISTEN_ADDR", "127.0.0.1:8080");
        let public_listen_addr: SocketAddr = listen_raw.parse().map_err(|e| {
            AppError::validation(format!("invalid PUBLIC_LISTEN_ADDR '{listen_raw}': {e}"))
        })?;
        let tailscale_listen_addr = match env::var("TAILSCALE_LISTEN_ADDR") {
            Ok(raw) if !raw.trim().is_empty() => {
                let trimmed = raw.trim();
                let addr: SocketAddr = trimmed.parse().map_err(|e| {
                    AppError::validation(format!("invalid TAILSCALE_LISTEN_ADDR '{trimmed}': {e}"))
                })?;
                if addr.ip().is_unspecified() {
                    return Err(AppError::validation(
                        "TAILSCALE_LISTEN_ADDR cannot bind unspecified address",
                    ));
                }
                Some(addr)
            }
            _ => None,
        };
        let trusted_proxy_raw = env_or_default("TRUSTED_PROXY_IPS", "127.0.0.1,::1");
        let trusted_proxy_ips = parse_trusted_proxy_ips(&trusted_proxy_raw)?;

        let data_dir = PathBuf::from(require_env("DATA_DIR")?);
        let dropzone_dir = PathBuf::from(require_env("DROPZONE_DIR")?);
        let sanxuat_dir = PathBuf::from(require_env("SANXUAT_DIR")?);
        let updates_dir = PathBuf::from(require_env("UPDATES_DIR")?);
        let ds923_smb_host = env_or_default("DS923_SMB_HOST", "127.0.0.1");
        let ds923_smb_username = env_or_default("DS923_SMB_USERNAME", "printwork-svc");
        let ds923_smb_secret_file = PathBuf::from(require_env("DS923_SMB_SECRET_FILE")?);
        let workshop_tailscale_probe_target = require_env("WORKSHOP_TAILSCALE_PROBE_TARGET")?;
        let workshop_probe_username = env_or_default("WORKSHOP_PROBE_USERNAME", "printwork-probe");
        let workshop_probe_secret_file = PathBuf::from(require_env("WORKSHOP_PROBE_SECRET_FILE")?);
        let ad_realm = require_env("AD_REALM")?;
        let ad_ldap_url = require_env("AD_LDAP_URL")?;
        let ad_base_dn = require_env("AD_BASE_DN")?;
        let min_supported_version = require_env("MIN_SUPPORTED_VERSION")?;
        SemVer::parse(&min_supported_version)?;

        let version_file = PathBuf::from(require_env("VERSION_FILE")?);
        let server_version = read_version_file(&version_file)?;

        let dropzone_stable_secs = parse_u64_env("DROPZONE_STABLE_SECS", 5)?;
        let v_cleanup_buffer_secs = parse_u64_env("V_CLEANUP_BUFFER_SECS", 120)?;
        let nas_probe_interval_secs = parse_u64_env("NAS_PROBE_INTERVAL_SECS", 15)?;
        let nas_probe_timeout_ms = parse_u64_env("NAS_PROBE_TIMEOUT_MS", 2000)?;
        let deployment_id = parse_deployment_id(&require_env("DEPLOYMENT_ID")?)?;
        let thumbs_socket_path = optional_path_env("THUMBS_SOCKET_PATH");
        let thumbs_cache_dir = optional_path_env("THUMBS_CACHE_DIR");
        let thumbs_cache_max_bytes = parse_u64_env("THUMBS_CACHE_MAX_BYTES", 536_870_912)?;

        Ok(Self {
            public_listen_addr,
            tailscale_listen_addr,
            trusted_proxy_ips,
            data_dir,
            dropzone_dir,
            sanxuat_dir,
            updates_dir,
            ds923_smb_host,
            ds923_smb_username,
            ds923_smb_secret_file,
            workshop_tailscale_probe_target,
            workshop_probe_username,
            workshop_probe_secret_file,
            ad_realm,
            ad_ldap_url,
            ad_base_dn,
            min_supported_version,
            version_file,
            server_version,
            dropzone_stable_secs,
            v_cleanup_buffer_secs,
            nas_probe_interval_secs,
            nas_probe_timeout_ms,
            deployment_id,
            thumbs_socket_path,
            thumbs_cache_dir,
            thumbs_cache_max_bytes,
        })
    }
}

fn optional_path_env(name: &str) -> Option<PathBuf> {
    env::var(name)
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
}

fn parse_deployment_id(raw: &str) -> Result<Uuid, AppError> {
    Uuid::parse_str(raw)
        .ok()
        .filter(|id| {
            id.get_version() == Some(Version::Random) && id.get_variant() == Variant::RFC4122
        })
        .ok_or_else(|| AppError::validation("DEPLOYMENT_ID must be a UUID v4"))
}

pub fn load_secret_file(path: &Path) -> Result<String, AppError> {
    let raw = std::fs::read_to_string(path)
        .map_err(|e| AppError::internal(format!("failed to read secret file: {e}")))?;
    let trimmed = raw.trim().to_string();
    if trimmed.is_empty() {
        return Err(AppError::validation("secret file cannot be empty"));
    }
    Ok(trimmed)
}

pub fn read_version_file(path: &Path) -> Result<String, AppError> {
    let raw = std::fs::read_to_string(path)
        .map_err(|e| AppError::internal(format!("failed to read VERSION_FILE: {e}")))?;
    let ver = raw.trim().to_string();
    SemVer::parse(&ver)?;
    Ok(ver)
}

#[derive(Debug, Clone, Deserialize, Serialize)]
pub struct ReleaseManifestDisk {
    pub latest_version: String,
    pub min_supported_version: String,
    pub filename: String,
    pub sha256: String,
    pub signature: String,
    pub release_notes: String,
}

#[derive(Debug, Clone, Serialize)]
pub struct ReleaseManifestResponse {
    pub latest_version: String,
    pub min_supported_version: String,
    pub filename: String,
    pub download_url: String,
    pub sha256: String,
    pub signature: String,
    pub release_notes: String,
}

pub fn read_release_manifest(updates_dir: &Path) -> Result<ReleaseManifestResponse, AppError> {
    let manifest_path = updates_dir.join("release-manifest.json");
    let raw = std::fs::read_to_string(&manifest_path).map_err(|e| {
        AppError::new(
            ErrorCode::ManifestUnavailable,
            format!("manifest unreadable: {e}"),
        )
    })?;
    let parsed: ReleaseManifestDisk = serde_json::from_str(&raw).map_err(|e| {
        AppError::new(
            ErrorCode::ManifestUnavailable,
            format!("manifest invalid json: {e}"),
        )
    })?;

    let latest = SemVer::parse(&parsed.latest_version).map_err(|_| {
        AppError::new(
            ErrorCode::ManifestUnavailable,
            "manifest latest_version is invalid SemVer",
        )
    })?;
    let min_sup = SemVer::parse(&parsed.min_supported_version).map_err(|_| {
        AppError::new(
            ErrorCode::ManifestUnavailable,
            "manifest min_supported_version is invalid SemVer",
        )
    })?;
    if min_sup > latest {
        return Err(AppError::new(
            ErrorCode::ManifestUnavailable,
            "manifest min_supported_version exceeds latest_version",
        ));
    }
    if !is_safe_installer_filename(&parsed.filename) {
        return Err(AppError::new(
            ErrorCode::ManifestUnavailable,
            "manifest filename is unsafe",
        ));
    }
    let sha_lower = parsed.sha256.trim().to_ascii_lowercase();
    if !is_sha256_hex(&sha_lower) {
        return Err(AppError::new(
            ErrorCode::ManifestUnavailable,
            "manifest sha256 must be 64 lowercase hex characters",
        ));
    }
    if parsed.signature.trim().is_empty() {
        return Err(AppError::new(
            ErrorCode::ManifestUnavailable,
            "manifest signature cannot be empty",
        ));
    }

    Ok(ReleaseManifestResponse {
        latest_version: parsed.latest_version.trim().to_string(),
        min_supported_version: parsed.min_supported_version.trim().to_string(),
        filename: parsed.filename.clone(),
        download_url: format!("/api/updates/{}", parsed.filename),
        sha256: sha_lower,
        signature: parsed.signature,
        release_notes: parsed.release_notes,
    })
}

pub fn is_safe_installer_filename(filename: &str) -> bool {
    let lower = filename.to_ascii_lowercase();
    !filename.is_empty()
        && filename.is_ascii()
        && !filename.contains('/')
        && !filename.contains('\\')
        && !filename.contains("..")
        && (lower.ends_with(".zip") || lower.ends_with(".exe"))
        && filename
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_'))
}

pub fn is_sha256_hex(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| matches!(b, b'0'..=b'9' | b'a'..=b'f'))
}

fn require_env(name: &str) -> Result<String, AppError> {
    let val = env::var(name)
        .map_err(|_| AppError::validation(format!("missing required env var: {name}")))?;
    let trimmed = val.trim().to_string();
    if trimmed.is_empty() {
        return Err(AppError::validation(format!(
            "env var {name} cannot be empty"
        )));
    }
    Ok(trimmed)
}

fn env_or_default(name: &str, default: &str) -> String {
    env::var(name)
        .ok()
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| default.to_string())
}

fn parse_u64_env(name: &str, default: u64) -> Result<u64, AppError> {
    match env::var(name) {
        Ok(raw) if !raw.trim().is_empty() => raw
            .trim()
            .parse::<u64>()
            .map_err(|e| AppError::validation(format!("invalid integer in {name}: {e}"))),
        _ => Ok(default),
    }
}

pub fn parse_trusted_proxy_ips(raw: &str) -> Result<Vec<IpAddr>, AppError> {
    let mut out = Vec::new();
    for token in raw.split(',') {
        let trimmed = token.trim();
        if trimmed.is_empty() {
            continue;
        }
        let ip = IpAddr::from_str(trimmed).map_err(|e| {
            AppError::validation(format!("invalid TRUSTED_PROXY_IPS entry '{trimmed}': {e}"))
        })?;
        out.push(ip);
    }
    if out.is_empty() {
        return Err(AppError::validation("TRUSTED_PROXY_IPS cannot be empty"));
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn release_manifest_validation_checks_schema_and_filename() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        assert!(read_release_manifest(dir.path()).is_err());

        let valid = serde_json::json!({
            "latest_version": "1.0.0",
            "min_supported_version": "1.0.0-rc.1",
            "filename": "PrintWork-Portable-1.0.0-x64.zip",
            "sha256": "a".repeat(64),
            "signature": "BASE64SIG==",
            "release_notes": "Initial release"
        });
        if std::fs::write(dir.path().join("release-manifest.json"), valid.to_string()).is_err() {
            panic!("write failed");
        }
        let Ok(parsed) = read_release_manifest(dir.path()) else {
            panic!("valid manifest failed");
        };
        assert_eq!(
            parsed.download_url,
            "/api/updates/PrintWork-Portable-1.0.0-x64.zip"
        );

        let traversal_zip = serde_json::json!({
            "latest_version": "1.0.0",
            "min_supported_version": "1.0.0",
            "filename": "../evil.zip",
            "sha256": "a".repeat(64),
            "signature": "BASE64SIG==",
            "release_notes": "Bad"
        });
        assert!(!is_safe_installer_filename(
            traversal_zip["filename"].as_str().unwrap_or("")
        ));

        let traversal = serde_json::json!({
            "latest_version": "1.0.0",
            "min_supported_version": "1.0.0",
            "filename": "../evil.exe",
            "sha256": "a".repeat(64),
            "signature": "BASE64SIG==",
            "release_notes": "Bad"
        });
        if std::fs::write(
            dir.path().join("release-manifest.json"),
            traversal.to_string(),
        )
        .is_err()
        {
            panic!("write failed");
        }
        assert!(read_release_manifest(dir.path()).is_err());
    }
}
