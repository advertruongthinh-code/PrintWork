//! Kerberos/LDAP GSSAPI authentication, device ID extraction, RAM rate limiter, and sessions.

use std::collections::HashMap;
use std::future::Future;
use std::net::{IpAddr, SocketAddr};
use std::pin::Pin;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use axum::http::HeaderMap;
use sha2::{Digest, Sha256};

use crate::error::{AppError, ErrorCode};
use crate::role_mapping::Sid;

const MAX_USER_FAILED_ATTEMPTS: u32 = 5;
const MAX_IP_FAILED_ATTEMPTS: u32 = 20;
const ATTEMPT_WINDOW: Duration = Duration::from_secs(15 * 60);
const LOCKOUT_DURATION: Duration = Duration::from_secs(15 * 60);
const MAX_TRACKED_KEYS: usize = 10_000;
const MAX_IDENTIFIER_LEN: usize = 64;

#[derive(Debug, Clone)]
pub struct AdUser {
    pub username: String,
    pub display_name: String,
    /// Effective SIDs: the account's objectSid plus its tokenGroups (nested groups included).
    pub sids: Vec<Sid>,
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
    use crate::error::{AppError, ErrorCode};
    use crate::role_mapping::{resolve_sids, sid_values_from_entry};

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
                vec!["displayName", "cn", "sAMAccountName", "objectSid"],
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
                ErrorCode::AdRoleUnmapped,
                "active directory entry not found",
            ));
        };
        let entry = SearchEntry::construct(raw_entry);
        let object_sid = sid_values_from_entry(&entry.attrs, &entry.bin_attrs, "objectSid");

        // tokenGroups is a constructed attribute: it is only returned by a base-scope read of the
        // entry itself, and it already contains nested groups.
        let (group_entries, _res) = ldap
            .search(
                &entry.dn,
                Scope::Base,
                "(objectClass=*)",
                vec!["tokenGroups"],
            )
            .map_err(|e| {
                AppError::new(
                    ErrorCode::AdUnavailable,
                    format!("ldap tokenGroups search failed: {e}"),
                )
            })?
            .success()
            .map_err(|e| {
                AppError::new(
                    ErrorCode::AdUnavailable,
                    format!("ldap tokenGroups search error: {e}"),
                )
            })?;
        let token_groups = group_entries
            .into_iter()
            .next()
            .map(|raw| {
                let group_entry = SearchEntry::construct(raw);
                sid_values_from_entry(&group_entry.attrs, &group_entry.bin_attrs, "tokenGroups")
            })
            .unwrap_or_default();
        let sids = resolve_sids(&object_sid, &token_groups)?;
        let canonical_username =
            entry_attr(&entry, "sAMAccountName").unwrap_or_else(|| username.to_string());
        let display_name = entry_attr(&entry, "displayName")
            .or_else(|| entry_attr(&entry, "cn"))
            .unwrap_or_else(|| canonical_username.clone());

        Ok(AdUser {
            username: canonical_username,
            display_name,
            sids,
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

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
enum RateKey {
    User(String),
    Ip(String),
}

struct AttemptBucket {
    failures: u32,
    window_start: Instant,
    locked_until: Option<Instant>,
}

pub struct LoginRateLimiter {
    buckets: Mutex<HashMap<RateKey, AttemptBucket>>,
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
        let user_key = RateKey::User(username.to_ascii_lowercase());
        let ip_key = RateKey::Ip(ip.to_string());
        let mut guard = self
            .buckets
            .lock()
            .map_err(|_| AppError::internal("rate limiter mutex poisoned"))?;

        for key in [user_key, ip_key] {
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
        }
        Ok(())
    }

    pub fn record_failure(&self, ip: &str, username: &str) -> Result<(), AppError> {
        let now = Instant::now();
        let user_key = RateKey::User(username.to_ascii_lowercase());
        let ip_key = RateKey::Ip(ip.to_string());
        let mut guard = self
            .buckets
            .lock()
            .map_err(|_| AppError::internal("rate limiter mutex poisoned"))?;

        if guard.len() >= MAX_TRACKED_KEYS {
            guard.retain(|_, b| match b.locked_until {
                Some(until) => now < until,
                None => now.duration_since(b.window_start) < ATTEMPT_WINDOW,
            });
        }

        Self::record_bucket(&mut guard, user_key, MAX_USER_FAILED_ATTEMPTS, now);
        Self::record_bucket(&mut guard, ip_key, MAX_IP_FAILED_ATTEMPTS, now);
        Ok(())
    }

    fn record_bucket(
        guard: &mut HashMap<RateKey, AttemptBucket>,
        key: RateKey,
        max_failures: u32,
        now: Instant,
    ) {
        if !guard.contains_key(&key) && guard.len() >= MAX_TRACKED_KEYS {
            return;
        }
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
        if entry.failures >= max_failures {
            entry.locked_until = Some(now + LOCKOUT_DURATION);
        }
    }

    pub fn clear(&self, _ip: &str, username: &str) {
        if let Ok(mut guard) = self.buckets.lock() {
            guard.remove(&RateKey::User(username.to_ascii_lowercase()));
        }
    }
}

pub fn extract_client_ip(
    peer_addr: SocketAddr,
    headers: &HeaderMap,
    trusted_proxies: &[IpAddr],
    zone: crate::domain::NetworkZone,
) -> String {
    let peer_ip = peer_addr.ip();
    if !trusted_proxies.contains(&peer_ip) {
        return peer_ip.to_string();
    }
    if zone == crate::domain::NetworkZone::ExternalInternet {
        let mut connecting_ips = headers.get_all("CF-Connecting-IP").iter();
        return connecting_ips
            .next()
            .and_then(|header| header.to_str().ok())
            .and_then(|value| value.trim().parse::<IpAddr>().ok())
            .filter(|ip| connecting_ips.next().is_none() && !trusted_proxies.contains(ip))
            .unwrap_or(peer_ip)
            .to_string();
    }
    // Peel X-Forwarded-For right-to-left across trusted proxies so external callers cannot spoof leftmost IPs.
    if let Some(xff) = headers.get("X-Forwarded-For").and_then(|h| h.to_str().ok()) {
        for part in xff.split(',').rev() {
            let candidate = part.trim();
            if candidate.is_empty() {
                continue;
            }
            if let Ok(ip) = candidate.parse::<IpAddr>()
                && !trusted_proxies.contains(&ip)
            {
                return ip.to_string();
            }
        }
    }
    if let Some(val) = headers.get("X-Real-IP").and_then(|h| h.to_str().ok())
        && let Ok(parsed) = val.trim().parse::<IpAddr>()
        && !trusted_proxies.contains(&parsed)
    {
        return parsed.to_string();
    }
    peer_ip.to_string()
}

pub fn extract_device_id(headers: &HeaderMap) -> String {
    headers
        .get("X-PrintWork-Device-Id")
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|s| {
            !s.is_empty()
                && s.len() <= MAX_IDENTIFIER_LEN
                && s.chars()
                    .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '_' | '-'))
        })
        .map(ToString::to_string)
        .unwrap_or_else(|| "unknown".to_string())
}

pub fn validate_sam_account_name(username: &str) -> Result<String, AppError> {
    let trimmed = username.trim();
    let valid = !trimmed.is_empty()
        && trimmed.len() <= MAX_IDENTIFIER_LEN
        && !trimmed.starts_with(['.', '-'])
        && trimmed
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '.' | '_' | '-'));
    if !valid {
        return Err(AppError::validation("invalid AD username format"));
    }
    Ok(trimmed.to_string())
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rate_limiter_locks_user_globally_and_ip_after_threshold() {
        let limiter = LoginRateLimiter::new();
        for i in 0..5 {
            let ip = format!("10.0.0.{}", i + 1);
            assert!(limiter.check_not_locked(&ip, "In01").is_ok());
            assert!(limiter.record_failure(&ip, "In01").is_ok());
        }
        let Err(err) = limiter.check_not_locked("10.0.0.99", "in01") else {
            panic!("expected global user rate limit error");
        };
        assert_eq!(err.code, ErrorCode::AuthRateLimited);
        assert!(limiter.check_not_locked("10.0.0.1", "In02").is_ok());

        limiter.clear("10.0.0.1", "In01");
        assert!(limiter.check_not_locked("10.0.0.99", "In01").is_ok());

        for i in 0..20 {
            assert!(
                limiter
                    .record_failure("10.0.0.50", &format!("user{i}"))
                    .is_ok()
            );
        }
        assert_eq!(
            limiter
                .check_not_locked("10.0.0.50", "freshuser")
                .err()
                .map(|e| e.code),
            Some(ErrorCode::AuthRateLimited)
        );
    }

    #[test]
    fn x_real_ip_is_trusted_only_from_loopback() {
        let trusted = [
            IpAddr::from([127, 0, 0, 1]),
            IpAddr::from([100, 111, 97, 82]),
        ];
        let mut headers = HeaderMap::new();
        let Ok(hdr) = "203.0.113.42".parse() else {
            panic!("header parse failed");
        };
        headers.insert("X-Real-IP", hdr);

        let Ok(loopback) = "127.0.0.1:41234".parse::<SocketAddr>() else {
            panic!("addr parse failed");
        };
        assert_eq!(
            extract_client_ip(
                loopback,
                &headers,
                &trusted,
                crate::domain::NetworkZone::OfficeLan
            ),
            "203.0.113.42"
        );

        let Ok(remote) = "198.51.100.7:41234".parse::<SocketAddr>() else {
            panic!("addr parse failed");
        };
        assert_eq!(
            extract_client_ip(
                remote,
                &headers,
                &trusted,
                crate::domain::NetworkZone::OfficeLan
            ),
            "198.51.100.7"
        );

        // Spoofed leftmost X-Forwarded-For entry must be ignored when Funnel appends true client IP.
        let mut spoofed_headers = HeaderMap::new();
        let Ok(xff_spoof) = "9.9.9.9, 203.0.113.5".parse() else {
            panic!("xff header failed");
        };
        spoofed_headers.insert("X-Forwarded-For", xff_spoof);
        assert_eq!(
            extract_client_ip(
                loopback,
                &spoofed_headers,
                &trusted,
                crate::domain::NetworkZone::OfficeLan
            ),
            "203.0.113.5"
        );

        // Workshop LAN PC behind DS918+ Tailscale proxy resolves to LAN IP.
        let Ok(ds918_peer) = "100.111.97.82:51000".parse::<SocketAddr>() else {
            panic!("ds918 addr parse failed");
        };
        let mut workshop_headers = HeaderMap::new();
        let Ok(xff_ws) = "192.168.1.55, 100.111.97.82".parse() else {
            panic!("xff ws failed");
        };
        workshop_headers.insert("X-Forwarded-For", xff_ws);
        assert_eq!(
            extract_client_ip(
                ds918_peer,
                &workshop_headers,
                &trusted,
                crate::domain::NetworkZone::WorkshopLan
            ),
            "192.168.1.55"
        );
    }

    #[test]
    fn cf_connecting_ip_is_trusted_only_from_trusted_proxy_and_takes_precedence() {
        let trusted = [IpAddr::V4(std::net::Ipv4Addr::LOCALHOST)];
        let Ok(loopback) = "127.0.0.1:41234".parse::<SocketAddr>() else {
            panic!("addr parse failed");
        };
        let Ok(lan_peer) = "10.0.0.55:51234".parse::<SocketAddr>() else {
            panic!("lan addr parse failed");
        };

        let mut headers = HeaderMap::new();
        let Ok(cf_val) = "203.0.113.77".parse() else {
            panic!("cf header failed");
        };
        let Ok(xff_val) = "198.51.100.99".parse() else {
            panic!("xff header failed");
        };
        headers.insert("CF-Connecting-IP", cf_val);
        headers.insert("X-Forwarded-For", xff_val);

        assert_eq!(
            extract_client_ip(
                loopback,
                &headers,
                &trusted,
                crate::domain::NetworkZone::ExternalInternet
            ),
            "203.0.113.77"
        );
        assert_eq!(
            extract_client_ip(
                lan_peer,
                &headers,
                &trusted,
                crate::domain::NetworkZone::ExternalInternet
            ),
            "10.0.0.55"
        );
        assert_eq!(
            extract_client_ip(
                loopback,
                &headers,
                &trusted,
                crate::domain::NetworkZone::OfficeLan
            ),
            "198.51.100.99"
        );
    }

    #[test]
    fn zero_touch_device_id_and_sam_account_validation() {
        let mut headers = HeaderMap::new();
        assert_eq!(extract_device_id(&headers), "unknown");

        let Ok(good) = "PC-XUONG-01".parse() else {
            panic!("header parse failed");
        };
        headers.insert("X-PrintWork-Device-Id", good);
        assert_eq!(extract_device_id(&headers), "PC-XUONG-01");

        let Ok(bad) = "bad/path\tname".parse() else {
            panic!("header parse failed");
        };
        headers.insert("X-PrintWork-Device-Id", bad);
        assert_eq!(extract_device_id(&headers), "unknown");

        assert!(validate_sam_account_name("in.01_test-1").is_ok());
        assert!(validate_sam_account_name(".bad").is_err());
        assert!(validate_sam_account_name("-bad").is_err());
        assert!(validate_sam_account_name("bad*user").is_err());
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
