//! Session persistence helpers.

use rusqlite::{OptionalExtension, Transaction, params};
use serde::{Deserialize, Serialize};

use crate::domain::{NetworkZone, RoleCode, now_ms};
use crate::error::AppError;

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
    ) -> Result<SessionRecord, AppError> {
        let now = now_ms();
        let expires_at = now + role_code.session_ttl_ms();
        let zone_str = network_zone.as_str();
        let conn = self.lock()?;
        conn.execute(
            "INSERT INTO sessions (
                token_hash, username, display_name, role_code, device_id,
                created_at, expires_at, created_network_zone, last_network_zone, role_mapping_hash
             ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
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
                role_mapping_hash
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
        })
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
                        role_mapping_hash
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
                    role_mapping_hash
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

    /// Revokes one session whose role mapping hash no longer matches the loaded mapping.
    /// Returns true only for the call that actually revoked it, so concurrent stale requests
    /// write one audit row in total.
    pub fn revoke_session_stale_mapping(&self, session_id: i64) -> Result<bool, AppError> {
        const ACTOR: &str = "system:role-mapping-change";
        let now = now_ms();
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)?;
        let changed = tx.execute(
            "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2
             WHERE id = ?3 AND revoked_at IS NULL",
            params![now, ACTOR, session_id],
        )?;
        if changed > 0 {
            insert_admin_audit_log(
                &tx,
                ACTOR,
                "revoke_session",
                "session",
                &session_id.to_string(),
                NetworkZone::OfficeLan,
                Some(1),
                now,
            )?;
        }
        tx.commit()?;
        Ok(changed > 0)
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
             SET revoked_at = ?1, revoked_by = ?2, last_network_zone = ?3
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
                "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2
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
        let revoked = {
            let mut statement = tx.prepare(
                "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2
                 WHERE revoked_at IS NULL RETURNING id",
            )?;
            statement
                .query_map(params![now, actor_username], |row| row.get(0))?
                .collect::<Result<Vec<i64>, _>>()?
        };
        if !revoked.is_empty() {
            for &sid in &revoked {
                insert_admin_audit_log(
                    &tx,
                    actor_username,
                    "revoke_session",
                    "session",
                    &sid.to_string(),
                    zone,
                    None,
                    now,
                )?;
            }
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
                        "UPDATE sessions SET revoked_at = ?1, revoked_by = ?2 WHERE id = ?3 AND revoked_at IS NULL",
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
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn revoke_all_returns_only_newly_revoked_sessions() {
        let Ok(db) = Db::open_in_memory() else {
            panic!("failed to open test database");
        };
        let Ok(prior) = db.create_session(
            "a",
            "prior",
            "Prior",
            RoleCode::Operator,
            "device-a",
            NetworkZone::WorkshopLan,
            "hash-1",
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
        ) else {
            panic!("failed to create active session");
        };
        assert!(matches!(
            db.revoke_session(prior.id, "original-manager", 0, NetworkZone::OfficeLan),
            Ok(true)
        ));

        assert!(matches!(
            db.revoke_all_sessions("manager", 0, NetworkZone::ExternalInternet),
            Ok(ids) if ids == vec![active.id]
        ));
        assert!(matches!(
            db.revoke_all_sessions("manager", 0, NetworkZone::ExternalInternet),
            Ok(ids) if ids.is_empty()
        ));
        let Ok(Some(prior)) = db.get_session_by_token_hash("a") else {
            panic!("prior session not found");
        };
        let Ok(Some(active)) = db.get_session_by_token_hash("b") else {
            panic!("active session not found");
        };
        assert_eq!(prior.revoked_by.as_deref(), Some("original-manager"));
        assert_eq!(active.revoked_by.as_deref(), Some("manager"));
        // Revoking another user's session must not alter the target session's last_network_zone.
        assert_eq!(prior.last_network_zone, Some(NetworkZone::WorkshopLan));
        assert_eq!(active.last_network_zone, Some(NetworkZone::WorkshopLan));
    }

    fn open_db() -> Db {
        let Ok(db) = Db::open_in_memory() else {
            panic!("failed to open test database");
        };
        db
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
    fn create_session_stores_role_mapping_hash_and_hides_it_in_json() {
        let db = open_db();
        let Ok(created) = db.create_session(
            "t1",
            "boss",
            "Boss",
            RoleCode::Manager,
            "dev",
            NetworkZone::OfficeLan,
            "abc123",
        ) else {
            panic!("create_session failed");
        };
        assert_eq!(created.role_mapping_hash.as_deref(), Some("abc123"));
        let Ok(Some(read)) = db.get_session_by_token_hash("t1") else {
            panic!("session not found");
        };
        assert_eq!(read.role_mapping_hash.as_deref(), Some("abc123"));
        let Ok(json) = serde_json::to_string(&read) else {
            panic!("serialize failed");
        };
        assert!(!json.contains("role_mapping_hash"));
        assert!(!json.contains("abc123"));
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
    fn stale_mapping_revocation_runs_once_and_audits_once() {
        let db = open_db();
        let Ok(session) = db.create_session(
            "t2",
            "coord",
            "Coord",
            RoleCode::Coordinator,
            "dev",
            NetworkZone::OfficeLan,
            "old",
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
}
