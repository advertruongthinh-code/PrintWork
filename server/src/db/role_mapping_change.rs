//! Durable role-mapping change intent, append-only history, and crash recovery.

use std::path::Path;

use rusqlite::{OptionalExtension, Transaction, TransactionBehavior, params};

use crate::domain::{NetworkZone, RoleCode, now_ms};
use crate::error::AppError;
use crate::role_mapping::{
    MAX_FILE_BYTES, RoleMapping, RoleMappingFs, RoleMappingStore, SharedRoleMappingStore,
    temp_new_path, temp_old_path,
};

use super::audit::insert_admin_audit_log;
use super::sessions::{
    parse_stored_session_sids, require_active_session_tx, revoke_session_stale_mapping_tx,
    touch_session_network_zone_tx,
};
use super::{Db, SynchronousFullGuard};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RoleMappingChangePhase {
    Prepared,
    Committed,
}

impl RoleMappingChangePhase {
    fn parse(raw: &str) -> Result<Self, AppError> {
        match raw {
            "prepared" => Ok(Self::Prepared),
            "committed" => Ok(Self::Committed),
            other => Err(AppError::internal(format!(
                "invalid role_mapping_change phase: {other}"
            ))),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RoleMappingChangeRecord {
    pub operation_id: String,
    pub old_revision: String,
    pub new_revision: String,
    pub phase: RoleMappingChangePhase,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RoleMappingHistoryRecord {
    pub id: i64,
    pub operation_id: String,
    pub created_at: i64,
    pub actor_username: String,
    pub network_zone: NetworkZone,
    pub old_revision: String,
    pub new_revision: String,
    pub old_hash: String,
    pub new_hash: String,
    pub old_json: String,
    pub new_json: String,
}

pub struct RoleMappingCommitInput<'a> {
    pub operation_id: &'a str,
    pub actor_username: &'a str,
    pub actor_session_id: i64,
    pub network_zone: NetworkZone,
    pub old_revision: &'a str,
    pub new_revision: &'a str,
    pub old_hash: &'a str,
    pub new_hash: &'a str,
    pub old_json: &'a str,
    pub new_json: &'a str,
    pub new_mapping: &'a RoleMapping,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RoleMappingRecoveryOutcome {
    NoPendingIntentLoaded,
    NoPendingIntentUnavailable,
    RolledBackToOld,
    RolledForwardToNew,
    LoadedHandEdit,
}

/// Re-resolves every open session against the new mapping from its stored SIDs. A session granted
/// under the old mapping whose role is still the same moves to the new hash. Every other one is
/// revoked, also when its row cannot be read; the revoked ids are returned.
fn revoke_changed_sessions_tx(
    tx: &Transaction<'_>,
    input: &RoleMappingCommitInput<'_>,
    now: i64,
) -> Result<Vec<i64>, AppError> {
    let open = {
        let mut statement = tx.prepare(
            "SELECT id, role_mapping_hash, role_code, ad_sids_json FROM sessions
             WHERE revoked_at IS NULL AND expires_at > ?1 ORDER BY id",
        )?;
        statement
            .query_map(params![now], |row| {
                let text = |index| row.get::<_, Option<String>>(index).ok().flatten();
                Ok((row.get::<_, i64>(0)?, text(1), text(2), text(3)))
            })?
            .collect::<Result<Vec<_>, _>>()?
    };
    let mut revoked = Vec::new();
    for (id, hash, role, sids) in open {
        let role = role.and_then(|raw| RoleCode::parse(&raw).ok());
        let new_role = parse_stored_session_sids(sids.as_deref())
            .and_then(|sids| input.new_mapping.resolve_role(&sids).ok());
        if hash.as_deref() == Some(input.old_hash) && new_role.is_some() && new_role == role {
            tx.execute(
                "UPDATE sessions SET role_mapping_hash = ?1 WHERE id = ?2",
                params![input.new_hash, id],
            )?;
        } else if revoke_session_stale_mapping_tx(tx, id, now)? {
            revoked.push(id);
        }
    }
    Ok(revoked)
}

impl Db {
    pub fn get_role_mapping_change(&self) -> Result<Option<RoleMappingChangeRecord>, AppError> {
        let conn = self.lock()?;
        let row: Option<(String, String, String, String)> = conn
            .query_row(
                "SELECT operation_id, old_revision, new_revision, phase
                 FROM role_mapping_change WHERE id = 1",
                [],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
            )
            .optional()?;
        match row {
            Some((operation_id, old_revision, new_revision, phase_str)) => {
                Ok(Some(RoleMappingChangeRecord {
                    operation_id,
                    old_revision,
                    new_revision,
                    phase: RoleMappingChangePhase::parse(&phase_str)?,
                }))
            }
            None => Ok(None),
        }
    }

    pub fn insert_role_mapping_change_prepared(
        &self,
        operation_id: &str,
        old_revision: &str,
        new_revision: &str,
        actor_session_id: i64,
    ) -> Result<(), AppError> {
        let now = now_ms();
        let mut conn = self.lock()?;
        let mut sync_guard = SynchronousFullGuard::enter(&mut conn)?;
        let tx = sync_guard
            .conn()
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, actor_session_id, now)?;
        tx.execute(
            "INSERT INTO role_mapping_change (id, operation_id, old_revision, new_revision, phase)
             VALUES (1, ?1, ?2, ?3, 'prepared')",
            params![operation_id, old_revision, new_revision],
        )?;
        tx.commit()?;
        Ok(())
    }

    pub fn commit_role_mapping_change(
        &self,
        input: &RoleMappingCommitInput<'_>,
    ) -> Result<Vec<i64>, AppError> {
        if input.old_json.len() > MAX_FILE_BYTES || input.new_json.len() > MAX_FILE_BYTES {
            return Err(AppError::validation("role mapping payload exceeds limit"));
        }
        let now = now_ms();
        let mut conn = self.lock()?;
        let mut sync_guard = SynchronousFullGuard::enter(&mut conn)?;
        let tx = sync_guard
            .conn()
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        require_active_session_tx(&tx, input.actor_session_id, now)?;

        let current_phase: Option<String> = tx
            .query_row(
                "SELECT phase FROM role_mapping_change WHERE id = 1 AND operation_id = ?1",
                params![input.operation_id],
                |row| row.get(0),
            )
            .optional()?;
        if current_phase.as_deref() != Some("prepared") {
            return Err(AppError::internal(
                "role mapping change intent missing or not in prepared phase",
            ));
        }

        insert_admin_audit_log(
            &tx,
            input.actor_username,
            "update_role_mapping",
            "role_mapping",
            input.operation_id,
            input.network_zone,
            Some(input.new_mapping.entries().len() as i64),
            now,
        )?;

        tx.execute(
            "INSERT INTO role_mapping_history (
                operation_id, created_at, actor_username, network_zone,
                old_revision, new_revision, old_hash, new_hash, old_json, new_json
             ) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10)",
            params![
                input.operation_id,
                now,
                input.actor_username,
                input.network_zone.as_str(),
                input.old_revision,
                input.new_revision,
                input.old_hash,
                input.new_hash,
                input.old_json,
                input.new_json
            ],
        )?;

        let revoked_ids = if input.new_hash != input.old_hash {
            revoke_changed_sessions_tx(&tx, input, now)?
        } else {
            Vec::new()
        };
        touch_session_network_zone_tx(&tx, input.actor_session_id, input.network_zone)?;

        let updated = tx.execute(
            "UPDATE role_mapping_change SET phase = 'committed'
             WHERE id = 1 AND operation_id = ?1 AND phase = 'prepared'",
            params![input.operation_id],
        )?;
        if updated != 1 {
            return Err(AppError::internal(
                "failed to transition role_mapping_change to committed",
            ));
        }

        tx.commit()?;
        Ok(revoked_ids)
    }

    pub fn delete_role_mapping_change(&self, operation_id: &str) -> Result<(), AppError> {
        let mut conn = self.lock()?;
        let mut sync_guard = SynchronousFullGuard::enter(&mut conn)?;
        let tx = sync_guard
            .conn()
            .transaction_with_behavior(TransactionBehavior::Immediate)?;
        tx.execute(
            "DELETE FROM role_mapping_change WHERE id = 1 AND operation_id = ?1",
            params![operation_id],
        )?;
        tx.commit()?;
        Ok(())
    }

    pub fn list_role_mapping_history(&self) -> Result<Vec<RoleMappingHistoryRecord>, AppError> {
        let conn = self.lock()?;
        let mut stmt = conn.prepare(
            "SELECT id, operation_id, created_at, actor_username, network_zone,
                    old_revision, new_revision, old_hash, new_hash, old_json, new_json
             FROM role_mapping_history
             ORDER BY created_at DESC, id DESC",
        )?;
        let rows = stmt
            .query_map([], |row| {
                let zone_str: String = row.get(4)?;
                Ok(RoleMappingHistoryRecord {
                    id: row.get(0)?,
                    operation_id: row.get(1)?,
                    created_at: row.get(2)?,
                    actor_username: row.get(3)?,
                    network_zone: NetworkZone::parse(&zone_str).unwrap_or(NetworkZone::OfficeLan),
                    old_revision: row.get(5)?,
                    new_revision: row.get(6)?,
                    old_hash: row.get(7)?,
                    new_hash: row.get(8)?,
                    old_json: row.get(9)?,
                    new_json: row.get(10)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()?;
        Ok(rows)
    }
}

/// Recovers any pending `role_mapping_change` intent on startup or after a PUT write failure,
/// then publishes the verified snapshot to `store`. If DB or file consistency cannot be verified,
/// publishes `RoleMappingStore::empty()` (fail-closed) and preserves evidence on disk and in DB.
/// A valid file edited by hand is loaded at startup only: a running server keeps what it serves.
pub fn recover_role_mapping_change(
    db: &Db,
    main_path: &Path,
    fs_ops: &dyn RoleMappingFs,
    store: &SharedRoleMappingStore,
) -> Result<RoleMappingRecoveryOutcome, AppError> {
    let pending = match db.get_role_mapping_change() {
        Ok(pending) => pending,
        Err(err) => {
            let _ = store.replace(RoleMappingStore::empty());
            return Err(err);
        }
    };

    let Some(intent) = pending else {
        // Without a DB intent, never use stray temp files to overwrite role-mapping.json.
        let loaded = RoleMappingStore::load_with_fs(main_path, fs_ops);
        let is_loaded = loaded.is_loaded();
        store.replace(loaded)?;
        return Ok(if is_loaded {
            RoleMappingRecoveryOutcome::NoPendingIntentLoaded
        } else {
            RoleMappingRecoveryOutcome::NoPendingIntentUnavailable
        });
    };

    // This server already serves the committed save: whatever the file holds now, only the clean-up is left.
    if intent.phase == RoleMappingChangePhase::Committed
        && store.current()?.revision() == Some(intent.new_revision.as_str())
    {
        clean_up_intent(db, main_path, fs_ops, &intent.operation_id)?;
        return Ok(RoleMappingRecoveryOutcome::RolledForwardToNew);
    }

    let result = recover_intent_inner(db, main_path, fs_ops, store, &intent);
    if result.is_err() {
        let _ = store.replace(RoleMappingStore::empty());
    }
    result
}

/// Clears the intent marker BEFORE removing the temp files.
fn clean_up_intent(
    db: &Db,
    main_path: &Path,
    fs_ops: &dyn RoleMappingFs,
    operation_id: &str,
) -> Result<(), AppError> {
    db.delete_role_mapping_change(operation_id)?;
    for path in [
        temp_old_path(main_path, operation_id),
        temp_new_path(main_path, operation_id),
    ]
    .into_iter()
    .flatten()
    {
        let _ = fs_ops.remove(&path);
    }
    if let Some(parent_dir) = main_path.parent() {
        let _ = fs_ops.sync_dir(parent_dir);
    }
    Ok(())
}

fn recover_intent_inner(
    db: &Db,
    main_path: &Path,
    fs_ops: &dyn RoleMappingFs,
    store: &SharedRoleMappingStore,
    intent: &RoleMappingChangeRecord,
) -> Result<RoleMappingRecoveryOutcome, AppError> {
    let old_path = temp_old_path(main_path, &intent.operation_id)
        .map_err(|e| AppError::internal(format!("recovery temp old path error: {e}")))?;
    let new_path = temp_new_path(main_path, &intent.operation_id)
        .map_err(|e| AppError::internal(format!("recovery temp new path error: {e}")))?;
    let Some(parent_dir) = main_path.parent() else {
        return Err(AppError::internal(
            "role mapping path has no parent directory",
        ));
    };

    // `unfinished` is the other file a stop can leave behind; any further valid file was put there by hand.
    let (target_revision, unfinished, backup_path, mut outcome) = match intent.phase {
        RoleMappingChangePhase::Prepared => (
            intent.old_revision.as_str(),
            Some(intent.new_revision.as_str()),
            &old_path,
            RoleMappingRecoveryOutcome::RolledBackToOld,
        ),
        RoleMappingChangePhase::Committed => (
            intent.new_revision.as_str(),
            // Without its staged copy the rename was done, so even the old file came back by hand.
            (!matches!(new_path.try_exists(), Ok(false))).then_some(intent.old_revision.as_str()),
            &new_path,
            RoleMappingRecoveryOutcome::RolledForwardToNew,
        ),
    };

    let verified_bytes = match fs_ops
        .read(main_path)
        .and_then(|bytes| RoleMapping::from_json_bytes(&bytes).map(|(_, rev)| (bytes, rev)))
    {
        Ok((bytes, rev)) if rev == target_revision => bytes,
        Ok((bytes, rev)) if Some(rev.as_str()) != unfinished => {
            if store.current()?.revision() == Some(target_revision) {
                clean_up_intent(db, main_path, fs_ops, &intent.operation_id)?;
                return Ok(outcome);
            }
            outcome = RoleMappingRecoveryOutcome::LoadedHandEdit;
            bytes
        }
        _ => {
            let backup_bytes = fs_ops.read(backup_path).map_err(|e| {
                AppError::internal(format!("cannot read role mapping recovery backup: {e}"))
            })?;
            let (_, backup_rev) = RoleMapping::from_json_bytes(&backup_bytes).map_err(|e| {
                AppError::internal(format!("invalid role mapping recovery backup: {e}"))
            })?;
            if backup_rev != target_revision {
                return Err(AppError::internal(
                    "role mapping recovery backup revision mismatch",
                ));
            }
            fs_ops.rename(backup_path, main_path).map_err(|e| {
                AppError::internal(format!("cannot restore role mapping file: {e}"))
            })?;
            fs_ops.sync_dir(parent_dir).map_err(|e| {
                AppError::internal(format!("cannot sync role mapping directory: {e}"))
            })?;
            let reread = fs_ops.read(main_path).map_err(|e| {
                AppError::internal(format!("cannot re-read restored role mapping file: {e}"))
            })?;
            let (_, reread_rev) = RoleMapping::from_json_bytes(&reread).map_err(|e| {
                AppError::internal(format!("restored role mapping file invalid: {e}"))
            })?;
            if reread_rev != target_revision {
                return Err(AppError::internal(
                    "restored role mapping file revision mismatch",
                ));
            }
            reread
        }
    };

    fs_ops
        .sync_dir(parent_dir)
        .map_err(|e| AppError::internal(format!("cannot sync role mapping directory: {e}")))?;

    let recovered_store = RoleMappingStore::from_bytes(&verified_bytes)
        .map_err(|e| AppError::internal(format!("cannot load recovered role mapping: {e}")))?;
    store.replace(recovered_store)?;

    clean_up_intent(db, main_path, fs_ops, &intent.operation_id)?;
    Ok(outcome)
}
