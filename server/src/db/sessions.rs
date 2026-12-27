//! Session persistence helpers.

use rusqlite::{OptionalExtension, Transaction, params};
use serde::{Deserialize, Serialize};

use crate::domain::{NetworkZone, RoleCode, now_ms};
use crate::error::{AppError, ErrorCode};
use crate::role_mapping::Sid;

use super::Db;
use super::audit::insert_admin_audit_log;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SessionRecord {
    pub id: i64,
    pub username: String,
    pub display_name: String,
    pub role_code: RoleCode,
    pub device_id: String,
    pub created_at: i64,
    pub expires_at: i64,
    pub revoked_at: Option<i64>,
    pub revoked_by: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub created_network_zone: Option<NetworkZone>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_network_zone: Option<NetworkZone>,
    /// Hash of the role mapping that granted this session; never serialized to API clients.
    #[serde(default, skip_serializing)]
    pub role_mapping_hash: Option<String>,
    /// Effective AD SIDs captured at login as JSON array of strings; cleared on revoke/logout
    /// and never serialized to API clients.
    #[serde(default, skip_serializing)]
    pub ad_sids_json: Option<String>,
}

/// Verifies inside an already-open `BEGIN IMMEDIATE` write transaction that the actor session
/// still exists, has not been revoked, and has not expired. Must be called before the first write.
pub(crate) fn require_active_session_tx(
    tx: &Transaction<'_>,
    session_id: i64,
    now_ms: i64,
) -> Result<(), AppError> {
    let row: Option<(i64, Option<i64>)> = tx
        .query_row(
            "SELECT expires_at, revoked_at FROM sessions WHERE id = ?1",
            params![session_id],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()?;
    let Some((expires_at, revoked_at)) = row else {
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "session not found or revoked",
        ));
    };
    if revoked_at.is_some() {
        return Err(AppError::new(
            ErrorCode::SessionRevoked,
            "session has been revoked",
        ));
    }
    if now_ms >= expires_at {
        return Err(AppError::new(
            ErrorCode::SessionExpired,
            "session has expired",
        ));
    }
    Ok(())
}

pub(crate) fn touch_session_network_zone_tx(
    tx: &Transaction<'_>,
    session_id: i64,
    zone: NetworkZone,
) -> Result<(), AppError> {
    tx.execute(
        "UPDATE sessions SET last_network_zone = ?1
         WHERE id = ?2 AND (last_network_zone IS NULL OR last_network_zone != ?1)",
        params![zone.as_str(), session_id],
    )?;
    Ok(())
}

/// Reads a stored `ad_sids_json`; `None` when it is missing, empty, or holds anything but valid SIDs.
pub(crate) fn parse_stored_session_sids(raw: Option<&str>) -> Option<Vec<Sid>> {
    let text = raw?;
    let items: Vec<String> = serde_json::from_str(text).ok()?;
    if items.is_empty() {
        return None;
    }
    let mut sids = Vec::with_capacity(items.len());
    for item in items {
        sids.push(Sid::parse(&item).ok()?);
    }
    Some(sids)
}

/// Revokes one session because of the role mapping, clears `ad_sids_json`, and logs one audit row.
/// Returns false when the session was already revoked.
pub(crate) fn revoke_session_stale_mapping_tx(
    tx: &Transaction<'_>,
    session_id: i64,
    now: i64,
) -> Result<bool, AppError> {
    const ACTOR: &str = "system:role-mapping-change";
    let changed = tx.execute(
        "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2, ad_sids_json = NULL
         WHERE id = ?3 AND revoked_at IS NULL",
        params![now, ACTOR, session_id],
    )?;
    if changed > 0 {
        insert_admin_audit_log(
            tx,
            ACTOR,
            "revoke_session",
            "session",
            &session_id.to_string(),
            NetworkZone::OfficeLan,
            Some(1),
            now,
        )?;
    }
    Ok(changed > 0)
}

/// Revokes all active sessions inside the caller's write transaction, clears `ad_sids_json`,
/// logs one `revoke_session` admin audit row per newly revoked session, and returns their IDs.
fn revoke_all_sessions_in_tx(
    tx: &Transaction<'_>,
    actor_username: &str,
    audit_zone: NetworkZone,
    now: i64,
) -> Result<Vec<i64>, AppError> {
    let revoked = {
        let mut statement = tx.prepare(
            "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2, ad_sids_json = NULL
             WHERE revoked_at IS NULL RETURNING id",
        )?;
        statement
            .query_map(params![now, actor_username], |row| row.get(0))?
            .collect::<Result<Vec<i64>, _>>()?
    };
    for &sid in &revoked {
        insert_admin_audit_log(
            tx,
            actor_username,
            "revoke_session",
            "session",
            &sid.to_string(),
            audit_zone,
            None,
            now,
        )?;
    }
    Ok(revoked)
}

impl Db {
    pub fn touch_session_network_zone(
        &self,
        session_id: i64,
        zone: NetworkZone,
    ) -> Result<(), AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        touch_session_network_zone_tx(&tx, session_id, zone)?;
        tx.commit()?;
        Ok(())
    }

    #[allow(clippy::too_many_arguments)]
    pub fn create_session(
        &self,
        token_hash: &str,
        username: &str,
        display_name: &str,
        role_code: RoleCode,
        device_id: &str,
        network_zone: NetworkZone,
        role_mapping_hash: &str,
        ad_sids_json: Option<&str>,
    ) -> Result<SessionRecord, AppError> {
        let now = now_ms();
        let expires_at = now + role_code.session_ttl_ms();
        let zone_str = network_zone.as_str();
        let conn = self.lock()?;
        conn.execute(
            "INSERT INTO sessions (
                token_hash, username, display_name, role_code, device_id,
                created_at, expires_at, created_network_zone, last_network_zone,
                role_mapping_hash, ad_sids_json
             ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)",
            params![
                token_hash,
                username,
                display_name,
                role_code.as_str(),
                device_id,
                now,
                expires_at,
                zone_str,
                zone_str,
                role_mapping_hash,
                ad_sids_json
            ],
        )?;
        let id = conn.last_insert_rowid();
        Ok(SessionRecord {
            id,
            username: username.to_string(),
            display_name: display_name.to_string(),
            role_code,
            device_id: device_id.to_string(),
            created_at: now,
            expires_at,
            revoked_at: None,
            revoked_by: None,
            created_network_zone: Some(network_zone),
            last_network_zone: Some(network_zone),
            role_mapping_hash: Some(role_mapping_hash.to_string()),
            ad_sids_json: ad_sids_json.map(str::to_string),
        })
    }

    pub fn get_session_by_id(&self, session_id: i64) -> Result<Option<SessionRecord>, AppError> {
        let conn = self.lock()?;
        let row = conn
            .query_row(
                "SELECT id, username, display_name, role_code, device_id, created_at, expires_at,
                        revoked_at, revoked_by, created_network_zone, last_network_zone,
                        role_mapping_hash, ad_sids_json
                 FROM sessions WHERE id = ?1",
                params![session_id],
                map_session_row,
            )
            .optional();
        match row {
            Ok(row) => Ok(row),
            Err(rusqlite::Error::InvalidColumnType(..)) => {
                tracing::warn!("session row has an invalid role_code; treating it as absent");
                Ok(None)
            }
            Err(error) => Err(error.into()),
        }
    }

    pub fn get_session_by_token_hash(
        &self,
        token_hash: &str,
    ) -> Result<Option<SessionRecord>, AppError> {
        let conn = self.lock()?;
        let row = conn
            .query_row(
                "SELECT id, username, display_name, role_code, device_id, created_at, expires_at,
                        revoked_at, revoked_by, created_network_zone, last_network_zone,
                        role_mapping_hash, ad_sids_json
                 FROM sessions WHERE token_hash = ?1",
                params![token_hash],
                map_session_row,
            )
            .optional();
        match row {
            Ok(row) => Ok(row),
            // A stored role outside the closed set is treated as no session, never as a default role.
            Err(rusqlite::Error::InvalidColumnType(..)) => {
                tracing::warn!("session row has an invalid role_code; treating it as absent");
                Ok(None)
            }
            Err(error) => Err(error.into()),
        }
    }

    pub fn list_sessions(&self) -> Result<Vec<SessionRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, username, display_name, role_code, device_id, created_at, expires_at,
                    revoked_at, revoked_by, created_network_zone, last_network_zone,
                    role_mapping_hash, ad_sids_json
             FROM sessions ORDER BY id DESC LIMIT 200",
        )?;
        let mut rows = Vec::new();
        for row in stmt.query_map([], map_session_row)? {
            match row {
                Ok(record) => rows.push(record),
                Err(rusqlite::Error::InvalidColumnType(..)) => {
                    tracing::warn!("skipping a session row with an invalid role_code");
                }
                Err(error) => return Err(error.into()),
            }
        }
        Ok(rows)
    }

    /// Revokes one session whose role mapping hash no longer matches the loaded mapping
    /// (or whose stored AD SIDs are missing/corrupt during role-mapping PUT).
    /// Returns true only for the call that actually revoked it, so concurrent stale requests
    /// write one audit row in total.
    pub fn revoke_session_stale_mapping(&self, session_id: i64) -> Result<bool, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let revoked = revoke_session_stale_mapping_tx(&tx, session_id, now_ms())?;
        tx.commit()?;
        Ok(revoked)
    }

    pub fn self_logout_session(
        &self,
        session_id: i64,
        actor_username: &str,
        zone: NetworkZone,
    ) -> Result<bool, AppError> {
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let changed = tx.execute(
            "UPDATE sessions
             SET revoked_at = ?1, revoked_by = ?2, last_network_zone = ?3, ad_sids_json = NULL
             WHERE id = ?4 AND revoked_at IS NULL",
            params![now, actor_username, zone.as_str(), session_id],
        )?;
        tx.commit()?;
        Ok(changed > 0)
    }

    pub fn revoke_session(
        &self,
        session_id: i64,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<bool, AppError> {
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now)?;
        let existing: Option<Option<i64>> = tx
            .query_row(
                "SELECT revoked_at FROM sessions WHERE id = ?1",
                params![session_id],
                |row| row.get(0),
            )
            .optional()?;
        let Some(revoked_at) = existing else {
            return Ok(false);
        };
        if revoked_at.is_none() {
            tx.execute(
                "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2, ad_sids_json = NULL
                 WHERE id = ?3 AND revoked_at IS NULL",
                params![now, actor_username, session_id],
            )?;
            insert_admin_audit_log(
                &tx,
                actor_username,
                "revoke_session",
                "session",
                &session_id.to_string(),
                zone,
                None,
                now,
            )?;
            touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        }
        tx.commit()?;
        Ok(true)
    }

    pub fn revoke_all_sessions(
        &self,
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<Vec<i64>, AppError> {
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now)?;
        let revoked = revoke_all_sessions_in_tx(&tx, actor_username, zone, now)?;
        if !revoked.is_empty() {
            touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        }
        tx.commit()?;
        Ok(revoked)
    }

    pub fn purge_expired_sessions(&self, cutoff_ms: i64) -> Result<usize, AppError> {
        let conn = self.lock()?;
        let changed = conn.execute(
            "DELETE FROM sessions WHERE expires_at < ?1 OR (revoked_at IS NOT NULL AND revoked_at < ?1)",
            params![cutoff_ms],
        )?;
        // Database backups must not carry the SIDs of people who are no longer signed in.
        conn.execute(
            "UPDATE sessions SET ad_sids_json = NULL WHERE expires_at <= ?1 AND ad_sids_json IS NOT NULL",
            params![now_ms()],
        )?;
        Ok(changed)
    }

    #[allow(clippy::type_complexity)]
    pub fn batch_revoke_sessions(
        &self,
        session_ids: &[i64],
        actor_username: &str,
        actor_session_id: i64,
        zone: NetworkZone,
    ) -> Result<
        (
            Vec<BatchRevokeSessionOutcome>,
            Vec<BatchRevokeSessionFailed>,
            Vec<i64>,
        ),
        AppError,
    > {
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now)?;
        let mut succeeded = Vec::new();
        let mut failed = Vec::new();
        let mut newly_revoked = Vec::new();

        for &session_id in session_ids {
            let existing: Option<Option<i64>> = tx
                .query_row(
                    "SELECT revoked_at FROM sessions WHERE id = ?1",
                    params![session_id],
                    |row| row.get(0),
                )
                .optional()?;
            match existing {
                None => {
                    failed.push(BatchRevokeSessionFailed {
                        session_id,
                        status_code: 404,
                    });
                }
                Some(Some(_)) => {
                    succeeded.push(BatchRevokeSessionOutcome {
                        session_id,
                        outcome: "already_revoked",
                    });
                }
                Some(None) => {
                    tx.execute(
                        "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2, ad_sids_json = NULL
                         WHERE id = ?3 AND revoked_at IS NULL",
                        params![now, actor_username, session_id],
                    )?;
                    insert_admin_audit_log(
                        &tx,
                        actor_username,
                        "revoke_session",
                        "session",
                        &session_id.to_string(),
                        zone,
                        None,
                        now,
                    )?;
                    succeeded.push(BatchRevokeSessionOutcome {
                        session_id,
                        outcome: "revoked",
                    });
                    newly_revoked.push(session_id);
                }
            }
        }
        if !newly_revoked.is_empty() {
            touch_session_network_zone_tx(&tx, actor_session_id, zone)?;
        }

        tx.commit()?;
        Ok((succeeded, failed, newly_revoked))
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct BatchRevokeSessionOutcome {
    pub session_id: i64,
    pub outcome: &'static str,
}

#[derive(Debug, Clone, Serialize)]
pub struct BatchRevokeSessionFailed {
    pub session_id: i64,
    pub status_code: u16,
}

fn map_session_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<SessionRecord> {
    let role_str: String = row.get(3)?;
    let Ok(role_code) = RoleCode::parse(&role_str) else {
        return Err(rusqlite::Error::InvalidColumnType(
            3,
            "role_code".to_string(),
            rusqlite::types::Type::Text,
        ));
    };
    let created_zone_str: Option<String> = row.get(9)?;
    let last_zone_str: Option<String> = row.get(10)?;
    Ok(SessionRecord {
        id: row.get(0)?,
        username: row.get(1)?,
        display_name: row.get(2)?,
        role_code,
        device_id: row.get(4)?,
        created_at: row.get(5)?,
        expires_at: row.get(6)?,
        revoked_at: row.get(7)?,
        revoked_by: row.get(8)?,
        created_network_zone: created_zone_str
            .as_deref()
            .and_then(|s| NetworkZone::parse(s).ok()),
        last_network_zone: last_zone_str
            .as_deref()
            .and_then(|s| NetworkZone::parse(s).ok()),
        role_mapping_hash: row.get(11)?,
        ad_sids_json: row.get(12)?,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn open_db() -> Db {
        let Ok(db) = Db::open_in_memory() else {
            panic!("failed to open test database");
        };
        db
    }

    fn seed_actor(db: &Db, token: &str) -> i64 {
        let Ok(s) = db.create_session(
            token,
            "manager",
            "Manager",
            RoleCode::Manager,
            "dev-mgr",
            NetworkZone::OfficeLan,
            "hash-1",
            Some(r#"["S-1-5-21-1-2-3-1105"]"#),
        ) else {
            panic!("failed to create actor session");
        };
        s.id
    }

    #[test]
    fn revoke_all_returns_only_newly_revoked_sessions_and_clears_ad_sids() {
        let db = open_db();
        let actor_id = seed_actor(&db, "mgr-tok");
        let Ok(prior) = db.create_session(
            "a",
            "prior",
            "Prior",
            RoleCode::Operator,
            "device-a",
            NetworkZone::WorkshopLan,
            "hash-1",
            Some(r#"["S-1-5-21-1-2-3-1107"]"#),
        ) else {
            panic!("failed to create prior session");
        };
        let Ok(active) = db.create_session(
            "b",
            "active",
            "Active",
            RoleCode::Operator,
            "device-b",
            NetworkZone::WorkshopLan,
            "hash-1",
            Some(r#"["S-1-5-21-1-2-3-1107"]"#),
        ) else {
            panic!("failed to create active session");
        };
        assert!(matches!(
            db.revoke_session(
                prior.id,
                "original-manager",
                actor_id,
                NetworkZone::OfficeLan
            ),
            Ok(true)
        ));

        let Ok(revoked) =
            db.revoke_all_sessions("manager", actor_id, NetworkZone::ExternalInternet)
        else {
            panic!("revoke_all_sessions failed");
        };
        assert_eq!(revoked, vec![actor_id, active.id]);
        // Calling revoke_all_sessions with the now-revoked actor session returns SessionRevoked.
        let again = db.revoke_all_sessions("manager", actor_id, NetworkZone::ExternalInternet);
        assert_eq!(again.err().map(|e| e.code), Some(ErrorCode::SessionRevoked));

        let Ok(Some(prior)) = db.get_session_by_token_hash("a") else {
            panic!("prior session not found");
        };
        let Ok(Some(active)) = db.get_session_by_token_hash("b") else {
            panic!("active session not found");
        };
        assert_eq!(prior.revoked_by.as_deref(), Some("original-manager"));
        assert_eq!(active.revoked_by.as_deref(), Some("manager"));
        assert_eq!(prior.ad_sids_json, None);
        assert_eq!(active.ad_sids_json, None);
        // Revoking another user's session must not alter the target session's last_network_zone.
        assert_eq!(prior.last_network_zone, Some(NetworkZone::WorkshopLan));
        assert_eq!(active.last_network_zone, Some(NetworkZone::WorkshopLan));
    }

    fn insert_session_with_invalid_role(db: &Db, token_hash: &str) {
        let Ok(conn) = db.lock() else {
            panic!("failed to lock test database");
        };
        let sql = format!(
            "PRAGMA ignore_check_constraints = ON;
             INSERT INTO sessions (token_hash, username, display_name, role_code, device_id, created_at, expires_at)
             VALUES ('{token_hash}', 'u', 'U', 'superuser', 'dev', 1, 9999999999999);
             PRAGMA ignore_check_constraints = OFF;"
        );
        assert!(conn.execute_batch(&sql).is_ok());
    }

    #[test]
    fn create_session_stores_role_mapping_hash_and_ad_sids_and_hides_both_in_json() {
        let db = open_db();
        let Ok(created) = db.create_session(
            "t1",
            "boss",
            "Boss",
            RoleCode::Manager,
            "dev",
            NetworkZone::OfficeLan,
            "abc123",
            Some(r#"["S-1-5-21-1-2-3-500","S-1-5-21-1-2-3-1105"]"#),
        ) else {
            panic!("create_session failed");
        };
        assert_eq!(created.role_mapping_hash.as_deref(), Some("abc123"));
        assert_eq!(
            created.ad_sids_json.as_deref(),
            Some(r#"["S-1-5-21-1-2-3-500","S-1-5-21-1-2-3-1105"]"#)
        );
        let Ok(Some(read)) = db.get_session_by_token_hash("t1") else {
            panic!("session not found");
        };
        assert_eq!(read.role_mapping_hash.as_deref(), Some("abc123"));
        assert_eq!(read.ad_sids_json, created.ad_sids_json);
        let Ok(json) = serde_json::to_string(&read) else {
            panic!("serialize failed");
        };
        assert!(!json.contains("role_mapping_hash"));
        assert!(!json.contains("abc123"));
        assert!(!json.contains("ad_sids_json"));
        assert!(!json.contains("S-1-5-21-1-2-3-500"));

        assert!(matches!(
            db.self_logout_session(read.id, "boss", NetworkZone::OfficeLan),
            Ok(true)
        ));
        let Ok(Some(after_logout)) = db.get_session_by_id(read.id) else {
            panic!("session missing after logout");
        };
        assert_eq!(after_logout.ad_sids_json, None);
    }

    #[test]
    fn invalid_stored_role_is_absent_not_operator() {
        let db = open_db();
        insert_session_with_invalid_role(&db, "bad");
        assert!(matches!(db.get_session_by_token_hash("bad"), Ok(None)));
        let Ok(good) = db.create_session(
            "ok",
            "u2",
            "U2",
            RoleCode::Coordinator,
            "dev",
            NetworkZone::OfficeLan,
            "h",
            None,
        ) else {
            panic!("create_session failed");
        };
        let Ok(list) = db.list_sessions() else {
            panic!("list_sessions failed");
        };
        assert_eq!(list.len(), 1);
        assert_eq!(list[0].id, good.id);
    }

    #[test]
    fn stale_mapping_revocation_runs_once_clears_sids_and_audits_once() {
        let db = open_db();
        let Ok(session) = db.create_session(
            "t2",
            "coord",
            "Coord",
            RoleCode::Coordinator,
            "dev",
            NetworkZone::OfficeLan,
            "old",
            Some(r#"["S-1-5-21-1-2-3-1106"]"#),
        ) else {
            panic!("create_session failed");
        };
        assert!(matches!(
            db.revoke_session_stale_mapping(session.id),
            Ok(true)
        ));
        assert!(matches!(
            db.revoke_session_stale_mapping(session.id),
            Ok(false)
        ));
        let Ok(Some(read)) = db.get_session_by_token_hash("t2") else {
            panic!("session not found");
        };
        assert!(read.revoked_at.is_some());
        assert_eq!(read.ad_sids_json, None);
        assert_eq!(
            read.revoked_by.as_deref(),
            Some("system:role-mapping-change")
        );
        let Ok(logs) = db.list_admin_audit_logs() else {
            panic!("audit logs unreadable");
        };
        let ours: Vec<_> = logs
            .iter()
            .filter(|l| l.actor_username == "system:role-mapping-change")
            .collect();
        assert_eq!(ours.len(), 1);
        assert_eq!(ours[0].network_zone, NetworkZone::OfficeLan);
        assert_eq!(ours[0].affected_count, Some(1));
    }

    #[test]
    fn require_active_session_tx_distinguishes_active_revoked_and_expired() {
        let db = open_db();
        let Ok(active) = db.create_session(
            "active",
            "boss",
            "Boss",
            RoleCode::Manager,
            "dev",
            NetworkZone::OfficeLan,
            "h",
            None,
        ) else {
            panic!("create_session failed");
        };
        let Ok(mut conn) = db.lock() else {
            panic!("lock failed");
        };
        let Ok(tx) = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
        else {
            panic!("tx failed");
        };
        assert!(require_active_session_tx(&tx, active.id, active.expires_at - 1).is_ok());
        assert_eq!(
            require_active_session_tx(&tx, active.id, active.expires_at)
                .err()
                .map(|e| e.code),
            Some(ErrorCode::SessionExpired)
        );
        assert_eq!(
            require_active_session_tx(&tx, 0, active.created_at)
                .err()
                .map(|e| e.code),
            Some(ErrorCode::SessionRevoked)
        );
        drop(tx);
        drop(conn);

        assert!(matches!(
            db.revoke_session_stale_mapping(active.id),
            Ok(true)
        ));
        let Ok(mut conn) = db.lock() else {
            panic!("lock failed");
        };
        let Ok(tx) = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
        else {
            panic!("tx failed");
        };
        assert_eq!(
            require_active_session_tx(&tx, active.id, active.created_at)
                .err()
                .map(|e| e.code),
            Some(ErrorCode::SessionRevoked)
        );
    }
}
