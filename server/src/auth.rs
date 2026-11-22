//! Kerberos/LDAP GSSAPI authentication, device key check, RAM rate limiter, and sessions.

use std::collections::HashMap;
use std::future::Future;
use std::net::{IpAddr, SocketAddr};
use std::pin::Pin;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use axum::http::HeaderMap;
use sha2::{Digest, Sha256};

use crate::domain::RoleCode;
use crate::error::{AppError, ErrorCode};

const MAX_FAILED_ATTEMPTS: u32 = 5;
const ATTEMPT_WINDOW: Duration = Duration::from_secs(15 * 60);
const LOCKOUT_DURATION: Duration = Duration::from_secs(15 * 60);

#[derive(Debug, Clone)]
pub struct AdUser {
    pub username: String,
    pub display_name: String,
    pub role_code: RoleCode,
}

pub trait AdAuthenticator: Send + Sync {
    fn authenticate<'a>(
        &'a self,
        username: &'a str,
        password: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<AdUser, AppError>> + Send + 'a>>;
}

#[cfg(target_os = "linux")]
pub struct Krb5LdapAuthenticator {
    realm: String,
    ldap_url: String,
    base_dn: String,
    sasl_host: String,
}

#[cfg(target_os = "linux")]
impl Krb5LdapAuthenticator {
    pub fn new(
        realm: impl Into<String>,
        ldap_url: impl Into<String>,
        base_dn: impl Into<String>,
    ) -> Result<Self, AppError> {
        let ldap_url = ldap_url.into();
        let sasl_host = extract_ldap_host(&ldap_url)?;
        Ok(Self {
            realm: realm.into(),
            ldap_url,
            base_dn: base_dn.into(),
            sasl_host,
        })
    }
}

#[cfg(target_os = "linux")]
mod linux_krb5 {
    use std::ffi::{CStr, CString, c_char, c_int};

    use ldap3::{LdapConn, Scope, SearchEntry};

    use super::AdUser;
    use crate::domain::role_for_dn;
    use crate::error::{AppError, ErrorCode};

    unsafe extern "C" {
        fn pw_krb5_acquire_memory_ccache(
            principal: *const c_char,
            password: *const c_char,
            ccache_name: *const c_char,
            err: *mut c_char,
            errlen: usize,
        ) -> c_int;
        fn pw_krb5_release_memory_ccache(ccache_name: *const c_char);
    }

    struct MemoryCcacheGuard {
        ccache_cstr: CString,
    }

    impl Drop for MemoryCcacheGuard {
        fn drop(&mut self) {
            unsafe {
                pw_krb5_release_memory_ccache(self.ccache_cstr.as_ptr());
            }
        }
    }

    pub fn authenticate_blocking(
        realm: &str,
        ldap_url: &str,
        base_dn: &str,
        sasl_host: &str,
        username: &str,
        password: &str,
    ) -> Result<AdUser, AppError> {
        let principal = CString::new(format!("{username}@{realm}"))
            .map_err(|_| AppError::validation("username contains invalid null byte"))?;
        let password_c = CString::new(password)
            .map_err(|_| AppError::new(ErrorCode::AdInvalidCredentials, "invalid credentials"))?;
        let ccache_name = format!("MEMORY:pw_{}", uuid::Uuid::new_v4().simple());
        let ccache_cstr = CString::new(ccache_name)
            .map_err(|_| AppError::internal("failed to create memory ccache name"))?;
        let mut err_buf = [0 as c_char; 512];

        let rc = unsafe {
            pw_krb5_acquire_memory_ccache(
                principal.as_ptr(),
                password_c.as_ptr(),
                ccache_cstr.as_ptr(),
                err_buf.as_mut_ptr(),
                err_buf.len(),
            )
        };
        let _guard = match rc {
            0 => MemoryCcacheGuard { ccache_cstr },
            1 => {
                return Err(AppError::new(
                    ErrorCode::AdInvalidCredentials,
                    "invalid active directory credentials",
                ));
            }
            2 => {
                return Err(AppError::new(
                    ErrorCode::AdAccountLocked,
                    "active directory account is locked or revoked",
                ));
            }
            _ => {
                let msg = unsafe { CStr::from_ptr(err_buf.as_ptr()) }
                    .to_string_lossy()
                    .into_owned();
                return Err(AppError::new(
                    ErrorCode::AdUnavailable,
                    format!("kdc unavailable: {msg}"),
                ));
            }
        };

        let mut ldap = LdapConn::new(ldap_url).map_err(|e| {
            AppError::new(
                ErrorCode::AdUnavailable,
                format!("ldap connect failed: {e}"),
            )
        })?;
        ldap.sasl_gssapi_bind(sasl_host).map_err(|e| {
            AppError::new(
                ErrorCode::AdUnavailable,
                format!("ldap gssapi bind failed: {e}"),
            )
        })?;

        let filter = format!("(sAMAccountName={})", super::escape_ldap_filter(username));
        let (entries, _res) = ldap
            .search(
                base_dn,
                Scope::Subtree,
                &filter,
                vec!["displayName", "cn", "sAMAccountName"],
            )
            .map_err(|e| {
                AppError::new(ErrorCode::AdUnavailable, format!("ldap search failed: {e}"))
            })?
            .success()
            .map_err(|e| {
                AppError::new(ErrorCode::AdUnavailable, format!("ldap search error: {e}"))
            })?;

        let Some(raw_entry) = entries.into_iter().next() else {
            return Err(AppError::new(
                ErrorCode::AdOuForbidden,
                "active directory entry not found",
            ));
        };
        let entry = SearchEntry::construct(raw_entry);
        let Some(role_code) = role_for_dn(&entry.dn) else {
            return Err(AppError::new(
                ErrorCode::AdOuForbidden,
                "user OU is not authorized for PrintWork",
            ));
        };
        let canonical_username =
            entry_attr(&entry, "sAMAccountName").unwrap_or_else(|| username.to_string());
        let display_name = entry_attr(&entry, "displayName")
            .or_else(|| entry_attr(&entry, "cn"))
            .unwrap_or_else(|| canonical_username.clone());

        Ok(AdUser {
            username: canonical_username,
            display_name,
            role_code,
        })
    }

    fn entry_attr(entry: &SearchEntry, name: &str) -> Option<String> {
        entry
            .attrs
            .iter()
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .and_then(|(_, vals)| vals.first().cloned())
    }
}

#[cfg(target_os = "linux")]
impl AdAuthenticator for Krb5LdapAuthenticator {
    fn authenticate<'a>(
        &'a self,
        username: &'a str,
        password: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<AdUser, AppError>> + Send + 'a>> {
        let realm = self.realm.clone();
        let ldap_url = self.ldap_url.clone();
        let base_dn = self.base_dn.clone();
        let sasl_host = self.sasl_host.clone();
        let user = username.to_string();
        let pass = password.to_string();

        Box::pin(async move {
            tokio::task::spawn_blocking(move || {
                linux_krb5::authenticate_blocking(
                    &realm, &ldap_url, &base_dn, &sasl_host, &user, &pass,
                )
            })
            .await
            .map_err(|e| AppError::internal(format!("auth worker failed: {e}")))?
        })
    }
}

#[cfg(not(target_os = "linux"))]
pub struct StubAdAuthenticator;

#[cfg(not(target_os = "linux"))]
impl AdAuthenticator for StubAdAuthenticator {
    fn authenticate<'a>(
        &'a self,
        _username: &'a str,
        _password: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<AdUser, AppError>> + Send + 'a>> {
        Box::pin(async {
            Err(AppError::new(
                ErrorCode::AdUnavailable,
                "Kerberos/LDAP authentication is only supported on Linux",
            ))
        })
    }
}

#[derive(Debug, Clone)]
struct AttemptBucket {
    failures: u32,
    window_start: Instant,
    locked_until: Option<Instant>,
}

pub struct LoginRateLimiter {
    buckets: Mutex<HashMap<(String, String), AttemptBucket>>,
}

impl Default for LoginRateLimiter {
    fn default() -> Self {
        Self::new()
    }
}

impl LoginRateLimiter {
    pub fn new() -> Self {
        Self {
            buckets: Mutex::new(HashMap::new()),
        }
    }

    pub fn check_not_locked(&self, ip: &str, username: &str) -> Result<(), AppError> {
        let now = Instant::now();
        let key = (ip.to_string(), username.to_ascii_lowercase());
        let mut guard = self
            .buckets
            .lock()
            .map_err(|_| AppError::internal("rate limiter mutex poisoned"))?;
        if let Some(bucket) = guard.get(&key)
            && let Some(until) = bucket.locked_until
        {
            if now < until {
                return Err(AppError::new(
                    ErrorCode::AuthRateLimited,
                    "too many failed login attempts",
                ));
            }
            guard.remove(&key);
        }
        Ok(())
    }

    pub fn record_failure(&self, ip: &str, username: &str) -> Result<(), AppError> {
        let now = Instant::now();
        let key = (ip.to_string(), username.to_ascii_lowercase());
        let mut guard = self
            .buckets
            .lock()
            .map_err(|_| AppError::internal("rate limiter mutex poisoned"))?;
        let entry = guard.entry(key).or_insert(AttemptBucket {
            failures: 0,
            window_start: now,
            locked_until: None,
        });
        if now.duration_since(entry.window_start) >= ATTEMPT_WINDOW {
            entry.failures = 0;
            entry.window_start = now;
            entry.locked_until = None;
        }
        entry.failures += 1;
        if entry.failures >= MAX_FAILED_ATTEMPTS {
            entry.locked_until = Some(now + LOCKOUT_DURATION);
        }
        Ok(())
    }

    pub fn clear(&self, ip: &str, username: &str) {
        if let Ok(mut guard) = self.buckets.lock() {
            guard.remove(&(ip.to_string(), username.to_ascii_lowercase()));
        }
    }
}

pub fn extract_client_ip(peer_addr: SocketAddr, headers: &HeaderMap) -> String {
    if peer_addr.ip().is_loopback()
        && let Some(val) = headers.get("X-Real-IP").and_then(|h| h.to_str().ok())
        && let Ok(parsed) = val.trim().parse::<IpAddr>()
    {
        return parsed.to_string();
    }
    peer_addr.ip().to_string()
}

pub fn verify_device_key(
    headers: &HeaderMap,
    device_keys: &HashMap<String, String>,
) -> Result<String, AppError> {
    let raw_key = headers
        .get("X-PrintWork-Device-Key")
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .ok_or_else(|| AppError::new(ErrorCode::DeviceKeyRequired, "missing device key header"))?;

    let incoming_hash = sha256_hex(raw_key.as_bytes());
    let device_hint = headers
        .get("X-PrintWork-Device-Id")
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|s| !s.is_empty());

    if let Some(hint) = device_hint {
        if let Some(expected) = device_keys.get(hint)
            && constant_time_eq_bytes(incoming_hash.as_bytes(), expected.as_bytes())
        {
            return Ok(hint.to_string());
        }
        return Err(AppError::new(
            ErrorCode::DeviceKeyInvalid,
            "invalid device key",
        ));
    }

    let mut matched_id: Option<String> = None;
    for (device_id, expected_hash) in device_keys {
        if constant_time_eq_bytes(incoming_hash.as_bytes(), expected_hash.as_bytes()) {
            matched_id = Some(device_id.clone());
        }
    }
    matched_id.ok_or_else(|| AppError::new(ErrorCode::DeviceKeyInvalid, "invalid device key"))
}

pub fn generate_session_token() -> Result<String, AppError> {
    let mut bytes = [0_u8; 32];
    getrandom::fill(&mut bytes)
        .map_err(|e| AppError::internal(format!("failed to generate random token: {e}")))?;
    Ok(hex::encode(bytes))
}

pub fn sha256_hex(input: &[u8]) -> String {
    let digest = Sha256::digest(input);
    hex::encode(digest)
}

pub fn extract_ldap_host(ldap_url: &str) -> Result<String, AppError> {
    let without_scheme = ldap_url
        .trim()
        .strip_prefix("ldap://")
        .or_else(|| ldap_url.trim().strip_prefix("ldaps://"))
        .unwrap_or_else(|| ldap_url.trim());
    let host_port = without_scheme.split('/').next().unwrap_or(without_scheme);
    let host = host_port.split(':').next().unwrap_or(host_port).trim();
    if host.is_empty() {
        return Err(AppError::validation("AD_LDAP_URL missing host"));
    }
    Ok(host.to_string())
}

pub fn escape_ldap_filter(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for ch in value.chars() {
        match ch {
            '\\' => out.push_str(r"\5c"),
            '*' => out.push_str(r"\2a"),
            '(' => out.push_str(r"\28"),
            ')' => out.push_str(r"\29"),
            '\0' => out.push_str(r"\00"),
            other => out.push(other),
        }
    }
    out
}

fn constant_time_eq_bytes(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff = 0_u8;
    for (x, y) in a.iter().zip(b.iter()) {
        diff |= x ^ y;
    }
    diff == 0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rate_limiter_locks_after_five_failures() {
        let limiter = LoginRateLimiter::new();
        for _ in 0..5 {
            assert!(limiter.check_not_locked("10.0.0.5", "In01").is_ok());
            assert!(limiter.record_failure("10.0.0.5", "In01").is_ok());
        }
        let Err(err) = limiter.check_not_locked("10.0.0.5", "in01") else {
            panic!("expected rate limit error");
        };
        assert_eq!(err.code, ErrorCode::AuthRateLimited);
        assert!(limiter.check_not_locked("10.0.0.5", "In02").is_ok());

        limiter.clear("10.0.0.5", "In01");
        assert!(limiter.check_not_locked("10.0.0.5", "In01").is_ok());
    }

    #[test]
    fn x_real_ip_is_trusted_only_from_loopback() {
        let mut headers = HeaderMap::new();
        let Ok(hdr) = "203.0.113.42".parse() else {
            panic!("header parse failed");
        };
        headers.insert("X-Real-IP", hdr);

        let Ok(loopback) = "127.0.0.1:41234".parse::<SocketAddr>() else {
            panic!("addr parse failed");
        };
        assert_eq!(extract_client_ip(loopback, &headers), "203.0.113.42");

        let Ok(remote) = "198.51.100.7:41234".parse::<SocketAddr>() else {
            panic!("addr parse failed");
        };
        assert_eq!(extract_client_ip(remote, &headers), "198.51.100.7");
    }

    #[test]
    fn device_key_verification_matches_sha256_hash() {
        let keys = HashMap::from([("pc-01".to_string(), sha256_hex(b"secret-key-1"))]);
        let mut headers = HeaderMap::new();
        assert_eq!(
            verify_device_key(&headers, &keys).err().map(|e| e.code),
            Some(ErrorCode::DeviceKeyRequired)
        );
        let Ok(bad) = "wrong".parse() else {
            panic!("header parse failed");
        };
        headers.insert("X-PrintWork-Device-Key", bad);
        assert_eq!(
            verify_device_key(&headers, &keys).err().map(|e| e.code),
            Some(ErrorCode::DeviceKeyInvalid)
        );
        let Ok(good) = "secret-key-1".parse() else {
            panic!("header parse failed");
        };
        headers.insert("X-PrintWork-Device-Key", good);
        assert_eq!(
            verify_device_key(&headers, &keys).ok(),
            Some("pc-01".to_string())
        );
    }

    #[test]
    fn ldap_filter_and_host_extraction_work() {
        assert_eq!(escape_ldap_filter("a*b(c)\\d"), r"a\2ab\28c\29\5cd");
        assert_eq!(
            extract_ldap_host("ldap://NAS.adver-tt.local:389").ok(),
            Some("NAS.adver-tt.local".to_string())
        );
    }
}
