//! Login orchestration: lockout, password check, directory lookup, OU to role
//! mapping and session creation. The Kerberos and LDAP adapters implement the
//! two traits below; the tests use fakes.

use std::collections::{BTreeMap, HashMap};
use std::sync::Mutex;

use rusqlite::Connection;

use crate::config::Role;
use crate::role::role_for_dn;
use crate::session::{self, SessionError};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DirectoryUser {
    pub username: String,
    pub display_name: String,
    pub dn: String,
}

#[derive(Debug, thiserror::Error)]
pub enum AuthError {
    #[error("invalid credentials")]
    InvalidCredentials,
    #[error("too many failed attempts")]
    Locked,
    #[error("directory unavailable: {0}")]
    DirectoryUnavailable(String),
    #[error("user has no role mapping")]
    UnmappedOu,
    #[error("unknown user")]
    UnknownUser,
    #[error(transparent)]
    Session(#[from] SessionError),
}

/// Checks a user password. The Kerberos adapter sends an AS-REQ and returns
/// true only when the KDC issues a ticket.
pub trait CredentialVerifier {
    fn verify(&self, username: &str, password: &str) -> Result<bool, AuthError>;
}

/// Finds the user and the DN that carries the OU.
pub trait DirectoryLookup {
    fn lookup(&self, username: &str) -> Result<Option<DirectoryUser>, AuthError>;
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CurrentUser {
    pub username: String,
    pub role: Role,
}

/// Reads `Authorization: Bearer <token>` and resolves the session. Every
/// protected route calls this before touching business data.
pub fn current_user(
    conn: &Connection,
    authorization: Option<&str>,
    now_ms: i64,
) -> Result<CurrentUser, AuthError> {
    let header = authorization.ok_or(AuthError::InvalidCredentials)?;
    let token = header
        .strip_prefix("Bearer ")
        .ok_or(AuthError::InvalidCredentials)?;
    let session = crate::session::lookup(conn, token, now_ms)?.ok_or(AuthError::InvalidCredentials)?;
    Ok(CurrentUser {
        username: session.username,
        role: session.role,
    })
}

struct Attempt {
    failures: u32,
    last_failure_ms: i64,
}

/// Counts failed passwords per account and blocks after a threshold inside a
/// rolling window. The server never retries by itself, so a wrong password
/// cannot lock the AD account from the server side.
pub struct LoginLimiter {
    threshold: u32,
    window_ms: i64,
    attempts: Mutex<HashMap<String, Attempt>>,
}

impl LoginLimiter {
    pub fn new(threshold: u32, window_ms: i64) -> Self {
        Self {
            threshold: threshold.max(1),
            window_ms: window_ms.max(0),
            attempts: Mutex::new(HashMap::new()),
        }
    }

    pub fn is_blocked(&self, username: &str, now_ms: i64) -> bool {
        let attempts = self.attempts.lock().expect("lock attempts");
        match attempts.get(&username.to_lowercase()) {
            Some(attempt) => {
                attempt.failures >= self.threshold
                    && now_ms.saturating_sub(attempt.last_failure_ms) < self.window_ms
            }
            None => false,
        }
    }

    pub fn record_failure(&self, username: &str, now_ms: i64) {
        let mut attempts = self.attempts.lock().expect("lock attempts");
        let entry = attempts
            .entry(username.to_lowercase())
            .or_insert(Attempt {
                failures: 0,
                last_failure_ms: now_ms,
            });
        if now_ms.saturating_sub(entry.last_failure_ms) >= self.window_ms {
            entry.failures = 0;
        }
        entry.failures = entry.failures.saturating_add(1);
        entry.last_failure_ms = now_ms;
    }

    pub fn reset(&self, username: &str) {
        self.attempts
            .lock()
            .expect("lock attempts")
            .remove(&username.to_lowercase());
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Login {
    pub token: String,
    pub username: String,
    pub display_name: String,
    pub role: Role,
}

pub struct AuthService<V, D> {
    verifier: V,
    directory: D,
    limiter: LoginLimiter,
}

impl<V: CredentialVerifier, D: DirectoryLookup> AuthService<V, D> {
    pub fn new(verifier: V, directory: D, limiter: LoginLimiter) -> Self {
        Self {
            verifier,
            directory,
            limiter,
        }
    }

    pub fn is_blocked(&self, username: &str, now_ms: i64) -> bool {
        self.limiter.is_blocked(username, now_ms)
    }

    /// A failed directory call is a 503 for the caller and does not count as a
    /// wrong password; only a rejected credential does.
    pub fn login(
        &self,
        conn: &Connection,
        username: &str,
        password: &str,
        now_ms: i64,
        ttl_ms: i64,
        ou_role_map: &BTreeMap<String, Role>,
    ) -> Result<Login, AuthError> {
        if self.limiter.is_blocked(username, now_ms) {
            return Err(AuthError::Locked);
        }

        let verified = self.verifier.verify(username, password)?;
        if !verified {
            self.limiter.record_failure(username, now_ms);
            return Err(AuthError::InvalidCredentials);
        }

        let user = self
            .directory
            .lookup(username)?
            .ok_or(AuthError::UnknownUser)?;
        let role = role_for_dn(&user.dn, ou_role_map).ok_or(AuthError::UnmappedOu)?;
        self.limiter.reset(username);

        let token = session::create(conn, &user.username, role, now_ms, ttl_ms)?;
        Ok(Login {
            token,
            username: user.username,
            display_name: user.display_name,
            role,
        })
    }
}
