//! Dual-NAS in-memory status tracking (DS923+ local vs DS918+ read-only Tailscale probe).

use std::collections::{HashMap, HashSet};
use std::future::Future;
use std::path::PathBuf;
use std::pin::Pin;
use std::sync::RwLock;
#[cfg(target_os = "linux")]
use std::time::Duration;

use serde::Serialize;

use crate::db::Db;
use crate::domain::{NasState, OrderStatus, PathSourceType, now_ms};
use crate::error::AppError;
use crate::files::FileService;

const FOURTEEN_DAYS_MS: i64 = 14 * 24 * 3600 * 1000;

#[derive(Debug, Clone, Serialize)]
pub struct DualNasStatus {
    pub ds923: NasState,
    pub ds918: NasState,
    pub ds918_checked_at: Option<i64>,
}

impl Default for DualNasStatus {
    fn default() -> Self {
        Self {
            ds923: NasState::ProbeUnavailable,
            ds918: NasState::ProbeUnavailable,
            ds918_checked_at: None,
        }
    }
}

pub type ProbeDirFuture<'a> =
    Pin<Box<dyn Future<Output = Result<Option<HashSet<String>>, String>> + Send + 'a>>;

pub trait WorkshopProbeClient: Send + Sync {
    fn list_directory<'a>(&'a self, rel_dir: &'a str) -> ProbeDirFuture<'a>;
}

#[cfg(target_os = "linux")]
pub struct SmbWorkshopProbeClient {
    target_host: String,
    username: String,
    password: String,
    tmp_dir: PathBuf,
    timeout: Duration,
}

#[cfg(target_os = "linux")]
impl SmbWorkshopProbeClient {
    pub fn new(
        target_host: String,
        username: String,
        password: String,
        tmp_dir: PathBuf,
        timeout: Duration,
    ) -> Self {
        Self {
            target_host,
            username,
            password,
            tmp_dir,
            timeout,
        }
    }
}

#[cfg(target_os = "linux")]
struct TempProbeAuthGuard(PathBuf);

#[cfg(target_os = "linux")]
impl Drop for TempProbeAuthGuard {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}

#[cfg(target_os = "linux")]
impl WorkshopProbeClient for SmbWorkshopProbeClient {
    fn list_directory<'a>(&'a self, rel_dir: &'a str) -> ProbeDirFuture<'a> {
        Box::pin(async move {
            if rel_dir
                .chars()
                .any(|c| (c as u32) < 0x20 || matches!(c, '"' | ';'))
            {
                return Err("invalid smb directory path".to_string());
            }

            let auth_path = self
                .tmp_dir
                .join(format!(".pw_probe_{}.auth", uuid::Uuid::new_v4().simple()));
            let _auth_guard = TempProbeAuthGuard(auth_path.clone());
            {
                use std::io::Write;
                use std::os::unix::fs::OpenOptionsExt;
                let mut file = std::fs::OpenOptions::new()
                    .write(true)
                    .create_new(true)
                    .mode(0o600)
                    .open(&auth_path)
                    .map_err(|e| format!("probe auth file write failed: {e}"))?;
                let content = format!("username={}\npassword={}\n", self.username, self.password);
                file.write_all(content.as_bytes())
                    .map_err(|e| format!("probe auth flush failed: {e}"))?;
            }

            let smb_dir = rel_dir.replace('/', "\\");
            let cmd_str = if smb_dir.is_empty() {
                "ls".to_string()
            } else {
                format!("cd \"{smb_dir}\"; ls")
            };
            let unc = format!("//{}/SanXuat", self.target_host);
            let mut command = tokio::process::Command::new("smbclient");
            command
                .arg(&unc)
                .arg("-p")
                .arg("445")
                .arg("-m")
                .arg("SMB3")
                .arg("-A")
                .arg(&auth_path)
                .arg("-c")
                .arg(&cmd_str)
                .kill_on_drop(true);

            let res = tokio::time::timeout(self.timeout, command.output()).await;

            let output = match res {
                Ok(Ok(out)) => out,
                Ok(Err(e)) => return Err(format!("smbclient spawn error: {e}")),
                Err(_) => return Err("workshop SMB probe timed out".to_string()),
            };

            let stdout = String::from_utf8_lossy(&output.stdout);
            let stderr = String::from_utf8_lossy(&output.stderr);
            if !output.status.success() {
                let combined = format!("{stdout}\n{stderr}");
                if combined.contains("NT_STATUS_OBJECT_NAME_NOT_FOUND")
                    || combined.contains("NT_STATUS_OBJECT_PATH_NOT_FOUND")
                {
                    return Ok(None);
                }
                return Err(format!("smbclient probe failed: {combined}"));
            }

            Ok(Some(parse_smbclient_ls(&stdout)))
        })
    }
}

pub struct LocalWorkshopProbeClient {
    sanxuat_root: PathBuf,
}

impl LocalWorkshopProbeClient {
    pub fn new(sanxuat_root: PathBuf) -> Self {
        Self { sanxuat_root }
    }
}

impl WorkshopProbeClient for LocalWorkshopProbeClient {
    fn list_directory<'a>(&'a self, rel_dir: &'a str) -> ProbeDirFuture<'a> {
        Box::pin(async move {
            let mut dir = self.sanxuat_root.clone();
            for seg in rel_dir.split(['/', '\\']) {
                if !seg.is_empty() && seg != "." && seg != ".." {
                    dir.push(seg);
                }
            }
            if !dir.is_dir() {
                return Ok(None);
            }
            let mut set = HashSet::new();
            let entries = std::fs::read_dir(&dir).map_err(|e| e.to_string())?;
            for entry in entries.flatten() {
                let name = entry.file_name().to_string_lossy().into_owned();
                if name.starts_with('.') {
                    continue;
                }
                set.insert(name);
            }
            Ok(Some(set))
        })
    }
}

#[derive(Default)]
struct ProbeSnapshot {
    entries: HashMap<i64, DualNasStatus>,
    ready_since: HashMap<(i64, i32), i64>,
    last_run_at: Option<i64>,
    failed: bool,
}

pub struct NasProbeState {
    snapshot: RwLock<ProbeSnapshot>,
}

impl Default for NasProbeState {
    fn default() -> Self {
        Self::new()
    }
}

impl NasProbeState {
    pub fn new() -> Self {
        Self {
            snapshot: RwLock::new(ProbeSnapshot::default()),
        }
    }

    pub fn get_for_order(
        &self,
        order_id: i64,
        published_at: Option<i64>,
        path_source_type: Option<PathSourceType>,
    ) -> DualNasStatus {
        if published_at.is_none() {
            return match path_source_type {
                Some(PathSourceType::Manual) => DualNasStatus {
                    ds923: NasState::Ready,
                    ds918: NasState::ProbeUnavailable,
                    ds918_checked_at: None,
                },
                _ => DualNasStatus {
                    ds923: NasState::InDropzone,
                    ds918: NasState::InDropzone,
                    ds918_checked_at: None,
                },
            };
        }
        self.snapshot
            .read()
            .ok()
            .and_then(|g| g.entries.get(&order_id).cloned())
            .unwrap_or_default()
    }

    pub fn last_run_at(&self) -> Option<i64> {
        self.snapshot.read().ok().and_then(|g| g.last_run_at)
    }

    pub fn diagnostic_status(&self) -> (NasState, Option<i64>) {
        let Ok(snapshot) = self.snapshot.read() else {
            return (NasState::ProbeUnavailable, None);
        };
        let state = if snapshot.last_run_at.is_none()
            || snapshot.failed
            || snapshot.entries.values().any(|entry| {
                entry.ds918_checked_at.is_some() && entry.ds918 == NasState::ProbeUnavailable
            }) {
            NasState::ProbeUnavailable
        } else if snapshot
            .entries
            .values()
            .any(|entry| entry.ds918 == NasState::Syncing)
        {
            NasState::Syncing
        } else {
            NasState::Ready
        };
        (state, snapshot.last_run_at)
    }

    pub fn ds918_ready_since(&self, order_id: i64, file_version: i32) -> Option<i64> {
        self.snapshot
            .read()
            .ok()
            .and_then(|g| g.ready_since.get(&(order_id, file_version)).copied())
    }

    pub async fn run_probe_once(
        &self,
        db: &Db,
        files: &FileService,
        probe_client: &dyn WorkshopProbeClient,
    ) -> Result<(), AppError> {
        let now = now_ms();
        let cutoff = now.saturating_sub(FOURTEEN_DAYS_MS);
        let targets = match db.list_probe_target_orders(cutoff) {
            Ok(targets) => targets,
            Err(error) => {
                if let Ok(mut snapshot) = self.snapshot.write() {
                    snapshot.failed = true;
                    snapshot.last_run_at = Some(now);
                }
                return Err(error);
            }
        };

        let mut next_entries: HashMap<i64, DualNasStatus> = HashMap::with_capacity(targets.len());
        let mut dir_groups: HashMap<String, Vec<(i64, i32, String, bool)>> = HashMap::new();

        for target in targets {
            if target.status == OrderStatus::Cancelled {
                continue;
            }
            if target.published_at.is_none() {
                let status = if target.path_source_type == Some(PathSourceType::Manual) {
                    DualNasStatus {
                        ds923: NasState::Ready,
                        ds918: NasState::ProbeUnavailable,
                        ds918_checked_at: None,
                    }
                } else {
                    DualNasStatus {
                        ds923: NasState::InDropzone,
                        ds918: NasState::InDropzone,
                        ds918_checked_at: None,
                    }
                };
                next_entries.insert(target.id, status);
                continue;
            }
            let Some(rel_path) = target.file_rel_path.as_deref() else {
                next_entries.insert(
                    target.id,
                    DualNasStatus {
                        ds923: NasState::CleanedOrMissing,
                        ds918: NasState::CleanedOrMissing,
                        ds918_checked_at: Some(now),
                    },
                );
                continue;
            };
            let ds923_exists = files.exists_on_sanxuat(rel_path);
            let (parent_dir, file_name) = match rel_path.rsplit_once('/') {
                Some((d, f)) => (d.to_string(), f.to_string()),
                None => (String::new(), rel_path.to_string()),
            };
            dir_groups.entry(parent_dir).or_default().push((
                target.id,
                target.file_version,
                file_name,
                ds923_exists,
            ));
        }

        let mut dir_results: HashMap<String, Result<Option<HashSet<String>>, String>> =
            HashMap::with_capacity(dir_groups.len());
        for rel_dir in dir_groups.keys() {
            let res = probe_client.list_directory(rel_dir).await;
            dir_results.insert(rel_dir.clone(), res);
        }

        let mut guard = self
            .snapshot
            .write()
            .map_err(|_| AppError::internal("nas probe lock poisoned"))?;
        let mut next_ready_since = HashMap::new();

        for (rel_dir, items) in dir_groups {
            let dir_res = dir_results.get(&rel_dir);
            for (order_id, file_version, file_name, ds923_exists) in items {
                let ds923 = if ds923_exists {
                    NasState::Ready
                } else {
                    NasState::CleanedOrMissing
                };
                let ds918 = match dir_res {
                    Some(Ok(Some(names))) if names.contains(&file_name) => {
                        let first_seen = guard
                            .ready_since
                            .get(&(order_id, file_version))
                            .copied()
                            .unwrap_or(now);
                        next_ready_since.insert((order_id, file_version), first_seen);
                        NasState::Ready
                    }
                    Some(Ok(_)) => {
                        if ds923_exists {
                            NasState::Syncing
                        } else {
                            NasState::CleanedOrMissing
                        }
                    }
                    Some(Err(_)) | None => NasState::ProbeUnavailable,
                };
                next_entries.insert(
                    order_id,
                    DualNasStatus {
                        ds923,
                        ds918,
                        ds918_checked_at: Some(now),
                    },
                );
            }
        }

        guard.entries = next_entries;
        guard.ready_since = next_ready_since;
        guard.last_run_at = Some(now);
        guard.failed = false;
        Ok(())
    }
}

pub fn parse_smbclient_ls(stdout: &str) -> HashSet<String> {
    let mut names = HashSet::new();
    for line in stdout.lines() {
        let trimmed_end = line.trim_end();
        if trimmed_end.is_empty() {
            continue;
        }
        if let Some(name) = extract_smb_ls_entry_name(trimmed_end) {
            if name == "." || name == ".." || name == "#recycle" || name.starts_with('.') {
                continue;
            }
            names.insert(name);
        }
    }
    names
}

fn extract_smb_ls_entry_name(line: &str) -> Option<String> {
    // smbclient ls line ends with: <ATTRS> <SIZE> <Wday> <Mon> <Day> <HH:MM:SS> <Year>
    let mut tokens_rev = line.split_whitespace().rev();
    let year = tokens_rev.next()?;
    if year.len() != 4 || !year.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let time = tokens_rev.next()?;
    if !time.contains(':') {
        return None;
    }
    let _day = tokens_rev.next()?;
    let _mon = tokens_rev.next()?;
    let _wday = tokens_rev.next()?;
    let size_tok = tokens_rev.next()?;
    if !size_tok.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    let attr_tok = tokens_rev.next()?;
    let attr_ptr = attr_tok.as_ptr() as usize;
    let line_ptr = line.as_ptr() as usize;
    if attr_ptr <= line_ptr {
        return None;
    }
    let name = line[..attr_ptr - line_ptr].trim();
    if name.is_empty() {
        return None;
    }
    Some(name.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn diagnostic_probe_status_tracks_failed_and_syncing_published_orders() {
        let probe = NasProbeState::new();
        assert_eq!(
            probe.diagnostic_status(),
            (NasState::ProbeUnavailable, None)
        );
        for (state, checked_at, expected) in [
            (NasState::ProbeUnavailable, None, NasState::Ready),
            (NasState::Ready, Some(10), NasState::Ready),
            (NasState::Syncing, Some(10), NasState::Syncing),
            (
                NasState::ProbeUnavailable,
                Some(10),
                NasState::ProbeUnavailable,
            ),
        ] {
            {
                let Ok(mut snapshot) = probe.snapshot.write() else {
                    panic!("failed to open probe snapshot");
                };
                snapshot.last_run_at = Some(10);
                snapshot.entries.insert(
                    1,
                    DualNasStatus {
                        ds923: NasState::Ready,
                        ds918: state,
                        ds918_checked_at: checked_at,
                    },
                );
            }
            assert_eq!(probe.diagnostic_status(), (expected, Some(10)));
        }
    }

    #[test]
    fn parse_smbclient_ls_filters_rsync_hidden_and_keeps_spaced_filenames() {
        let sample = "\
  .                                   D        0  Sun Nov 22 21:00:00 2026\n\
  ..                                  D        0  Sun Nov 22 21:00:00 2026\n\
  #recycle                            D        0  Sun Nov 22 21:00:00 2026\n\
  .PW-2026-000001_v1_a.tif.xY9z12     A   102400  Sun Nov 22 21:00:00 2026\n\
  PW-2026-000001_v1_banner test.tif   A   102400  Sun Nov 22 21:00:00 2026\n\
\n\
\t\t100000 blocks of size 1024. 50000 blocks available\n";
        let names = parse_smbclient_ls(sample);
        assert_eq!(names.len(), 1);
        assert!(names.contains("PW-2026-000001_v1_banner test.tif"));
    }
}
