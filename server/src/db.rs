//! SQLite access: connection settings, the embedded migration runner and the
//! checksum that stops a silently edited migration from being skipped.

use std::path::Path;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use rusqlite::{Connection, OptionalExtension, params};
use sha2::{Digest, Sha256};

/// One embedded migration. The file ships inside the binary so a container
/// upgrade never needs a mounted migrations directory.
struct Migration {
    version: &'static str,
    sql: &'static str,
}

const MIGRATIONS: &[Migration] = &[Migration {
    version: "0001_init",
    sql: include_str!("../migrations/0001_init.sql"),
}];

#[derive(Debug, thiserror::Error)]
pub enum DbError {
    #[error("sqlite error: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("cannot create database directory {path}: {source}")]
    Directory {
        path: std::path::PathBuf,
        #[source]
        source: std::io::Error,
    },
    #[error("migration {version} was edited after it was applied; refusing to start")]
    ChecksumMismatch { version: &'static str },
}

/// Open a database connection with the pragmas the design requires:
/// WAL journal, enforced foreign keys, and a five second busy timeout.
pub fn open(path: &Path) -> Result<Connection, DbError> {
    if let Some(parent) = path.parent().filter(|dir| !dir.as_os_str().is_empty()) {
        std::fs::create_dir_all(parent).map_err(|source| DbError::Directory {
            path: parent.to_path_buf(),
            source,
        })?;
    }
    let conn = Connection::open(path)?;
    conn.busy_timeout(Duration::from_secs(5))?;
    conn.pragma_update(None, "foreign_keys", "ON")?;
    let _mode: String = conn.query_row("PRAGMA journal_mode=WAL", [], |row| row.get(0))?;
    Ok(conn)
}

/// Apply every migration that is not recorded yet, each in its own transaction.
/// A recorded migration whose text changed is a hard error: the database was
/// built from a different schema than the binary carries.
pub fn migrate(conn: &mut Connection) -> Result<(), DbError> {
    conn.execute_batch(
        "CREATE TABLE IF NOT EXISTS schema_migrations (
            version TEXT PRIMARY KEY,
            checksum TEXT NOT NULL,
            applied_at INTEGER NOT NULL
        )",
    )?;
    for migration in MIGRATIONS {
        let checksum = checksum_of(migration.sql);
        let applied: Option<String> = conn
            .query_row(
                "SELECT checksum FROM schema_migrations WHERE version = ?1",
                [migration.version],
                |row| row.get(0),
            )
            .optional()?;
        match applied {
            Some(stored) if stored == checksum => continue,
            Some(_) => {
                return Err(DbError::ChecksumMismatch {
                    version: migration.version,
                });
            }
            None => {}
        }
        let tx = conn.transaction()?;
        tx.execute_batch(migration.sql)?;
        tx.execute(
            "INSERT INTO schema_migrations (version, checksum, applied_at) VALUES (?1, ?2, ?3)",
            params![migration.version, checksum, now_ms()],
        )?;
        tx.commit()?;
    }
    Ok(())
}

/// Hex SHA-256 of a migration file, stored beside the applied version.
pub fn checksum_of(sql: &str) -> String {
    let digest = Sha256::digest(sql.as_bytes());
    let mut hex = String::with_capacity(digest.len() * 2);
    for byte in digest {
        use std::fmt::Write;
        let _ = write!(hex, "{byte:02x}");
    }
    hex
}

/// Milliseconds since the Unix epoch, UTC. Every timestamp column uses this.
pub fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|elapsed| elapsed.as_millis() as i64)
        .unwrap_or_default()
}
