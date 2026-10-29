//! Login service abstraction so the HTTP layer builds on any platform while
//! the Kerberos and AD adapters exist only on Linux.

use rusqlite::Connection;

use crate::auth::{AuthError, Login};

#[cfg(target_os = "linux")]
use std::collections::BTreeMap;

#[cfg(target_os = "linux")]
use crate::auth::{AuthService, LoginLimiter};
#[cfg(target_os = "linux")]
use crate::config::{Config, Role};

pub trait LoginService: Send + Sync {
    fn login(
        &self,
        conn: &Connection,
        username: &str,
        password: &str,
        now_ms: i64,
        ttl_ms: i64,
    ) -> Result<Login, AuthError>;
}

/// Used on platforms without the Kerberos and AD adapters.
pub struct UnavailableLogin;

impl LoginService for UnavailableLogin {
    fn login(
        &self,
        _conn: &Connection,
        _username: &str,
        _password: &str,
        _now_ms: i64,
        _ttl_ms: i64,
    ) -> Result<Login, AuthError> {
        Err(AuthError::DirectoryUnavailable(
            "no login adapter on this platform".to_string(),
        ))
    }
}

#[cfg(target_os = "linux")]
pub struct AdLogin {
    auth: AuthService<crate::krb5::Krb5Verifier, crate::ad::AdDirectory>,
    ou_role_map: BTreeMap<String, Role>,
}

#[cfg(target_os = "linux")]
impl AdLogin {
    pub fn new(config: &Config) -> Self {
        let auth = AuthService::new(
            crate::krb5::Krb5Verifier::new(config.realm.clone()),
            crate::ad::AdDirectory::new(
                config.ldap_url.clone(),
                config.base_dn.clone(),
                config.sasl_host.clone(),
            ),
            LoginLimiter::new(config.login_lockout_attempts, 15 * 60 * 1000),
        );
        Self {
            auth,
            ou_role_map: config.ou_role_map.clone(),
        }
    }
}

#[cfg(target_os = "linux")]
impl LoginService for AdLogin {
    fn login(
        &self,
        conn: &Connection,
        username: &str,
        password: &str,
        now_ms: i64,
        ttl_ms: i64,
    ) -> Result<Login, AuthError> {
        self.auth
            .login(conn, username, password, now_ms, ttl_ms, &self.ou_role_map)
    }
}
