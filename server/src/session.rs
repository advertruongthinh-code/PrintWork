//! Session tokens. Only the SHA-256 hash is stored; the plain token exists in
//! the client and in memory, never in the database.

use rusqlite::{Connection, OptionalExtension, params};
use sha2::{Digest, Sha256};

use crate::config::Role;

pub const TOKEN_BYTES: usize = 32;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Session {
    pub username: String,
    pub role: Role,
    pub role_checked_at: i64,
    pub expires_at: i64,
}

#[derive(Debug, thiserror::Error)]
pub enum SessionError {
    #[error("sqlite error: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("cannot read random bytes: {0}")]
    Random(String),
    #[error("stored role {0:?} is not one of manager, coordinator, operator")]
    UnknownRole(String),
}

pub fn hash_token(token: &str) -> String {
    let digest = Sha256::digest(token.as_bytes());
    let mut hex = String::with_capacity(digest.len() * 2);
    for byte in digest {
        use std::fmt::Write;
        let _ = write!(hex, "{byte:02x}");
    }
    hex
}

fn new_token() -> Result<String, SessionError> {
    let mut bytes = [0u8; TOKEN_BYTES];
    getrandom::fill(&mut bytes).map_err(|error| SessionError::Random(error.to_string()))?;
    let mut hex = String::with_capacity(TOKEN_BYTES * 2);
    for byte in bytes {
        use std::fmt::Write;
        let _ = write!(hex, "{byte:02x}");
    }
    Ok(hex)
}

/// Create a session and return the plain token. The caller gives it to the
/// client once; only the hash stays in `sessions`.
pub fn create(
    conn: &Connection,
    username: &str,
    role: Role,
    now_ms: i64,
    ttl_ms: i64,
) -> Result<String, SessionError> {
    let token = new_token()?;
    conn.execute(
        "INSERT INTO sessions (token_hash, username, role, role_checked_at, expires_at)
         VALUES (?1, ?2, ?3, ?4, ?5)",
        params![hash_token(&token), username, role.as_str(), now_ms, now_ms + ttl_ms],
    )?;
    Ok(token)
}

pub fn lookup(conn: &Connection, token: &str, now_ms: i64) -> Result<Option<Session>, SessionError> {
    let row: Option<(String, String, i64, i64)> = conn
        .query_row(
            "SELECT username, role, role_checked_at, expires_at
             FROM sessions WHERE token_hash = ?1 AND expires_at > ?2",
            params![hash_token(token), now_ms],
            |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
        )
        .optional()?;
    let Some((username, role, role_checked_at, expires_at)) = row else {
        return Ok(None);
    };
    let role = Role::parse(&role).ok_or(SessionError::UnknownRole(role))?;
    Ok(Some(Session {
        username,
        role,
        role_checked_at,
        expires_at,
    }))
}

pub fn purge_expired(conn: &Connection, now_ms: i64) -> Result<usize, SessionError> {
    Ok(conn.execute("DELETE FROM sessions WHERE expires_at <= ?1", [now_ms])?)
}

pub fn set_role(
    conn: &Connection,
    token: &str,
    role: Role,
    now_ms: i64,
) -> Result<(), SessionError> {
    conn.execute(
        "UPDATE sessions SET role = ?1, role_checked_at = ?2 WHERE token_hash = ?3",
        params![role.as_str(), now_ms, hash_token(token)],
    )?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hashing_is_stable_and_not_the_token() {
        assert_eq!(hash_token("abc").len(), 64);
        assert_eq!(hash_token("abc"), hash_token("abc"));
        assert_ne!(hash_token("abc"), hash_token("abd"));
        assert_ne!(hash_token("abc"), "abc");
    }
}
