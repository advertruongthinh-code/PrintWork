//! Dropzone scanning, Hybrid FICLONE + internal SMB2 transfers, and #recycle cleanup.

use std::collections::{BTreeMap, HashMap};
use std::fs::{self, Metadata};
use std::future::Future;
use std::path::{Path, PathBuf};
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde::Serialize;
use unicode_normalization::UnicodeNormalization;

use crate::db::Db;
use crate::domain::{is_supported_print_filename, is_valid_yyyy_mm_dd, now_ms};
use crate::error::{AppError, ErrorCode};

const STALE_DROPZONE_MS: i64 = 7 * 24 * 3600 * 1000;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum DropzoneFileState {
    Ready,
    Writing,
    Attached,
    StaleGt7d,
}

#[derive(Debug, Clone, Serialize)]
pub struct DropzoneFileItem {
    pub rel_path: String,
    pub size_bytes: u64,
    pub modified_at: i64,
    pub state: DropzoneFileState,
    pub attached_order_code: Option<String>,
}

pub trait FileBackend: Send + Sync {
    fn transfer_dropzone_to_sanxuat<'a>(
        &'a self,
        dropzone_rel: &'a str,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>>;

    fn delete_dropzone_file<'a>(
        &'a self,
        dropzone_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>>;

    fn move_sanxuat_to_recycle<'a>(
        &'a self,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>>;

    fn exists_on_sanxuat(&self, sanxuat_rel: &str) -> bool;

    fn cleanup_stale_tmp_files(&self, max_age: Duration) -> Result<usize, AppError>;
}

#[cfg(target_os = "linux")]
pub struct SmbFicloneBackend {
    dropzone_dir: PathBuf,
    sanxuat_dir: PathBuf,
    tmp_dir: PathBuf,
    smb_host: String,
    smb_username: String,
    smb_password: String,
}

#[cfg(target_os = "linux")]
struct TempAuthFileGuard(PathBuf);

#[cfg(target_os = "linux")]
impl Drop for TempAuthFileGuard {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
    }
}

#[cfg(target_os = "linux")]
impl SmbFicloneBackend {
    pub fn new(
        dropzone_dir: PathBuf,
        sanxuat_dir: PathBuf,
        tmp_dir: PathBuf,
        smb_host: String,
        smb_username: String,
        smb_password: String,
    ) -> Self {
        Self {
            dropzone_dir,
            sanxuat_dir,
            tmp_dir,
            smb_host,
            smb_username,
            smb_password,
        }
    }

    async fn run_smbclient(&self, share: &str, command: &str) -> Result<String, AppError> {
        let auth_path = self
            .tmp_dir
            .join(format!(".pw_smb_{}.auth", uuid::Uuid::new_v4().simple()));
        let auth_content = format!(
            "username={}\npassword={}\n",
            self.smb_username, self.smb_password
        );
        let _auth_guard = TempAuthFileGuard(auth_path.clone());
        {
            use std::os::unix::fs::OpenOptionsExt;
            let mut file = fs::OpenOptions::new()
                .write(true)
                .create_new(true)
                .mode(0o600)
                .open(&auth_path)
                .map_err(|e| AppError::internal(format!("failed to write smb auth file: {e}")))?;
            use std::io::Write;
            file.write_all(auth_content.as_bytes())
                .map_err(|e| AppError::internal(format!("failed to flush smb auth file: {e}")))?;
        }
        let unc = format!("//{}/{}", self.smb_host, share);
        let output = tokio::process::Command::new("smbclient")
            .arg(&unc)
            .arg("-p")
            .arg("445")
            .arg("-m")
            .arg("SMB3")
            .arg("-A")
            .arg(&auth_path)
            .arg("-c")
            .arg(command)
            .kill_on_drop(true)
            .output()
            .await
            .map_err(|e| AppError::internal(format!("failed to invoke smbclient: {e}")))?;
        let stdout = String::from_utf8_lossy(&output.stdout).into_owned();
        let stderr = String::from_utf8_lossy(&output.stderr).into_owned();
        if !output.status.success() {
            return Err(AppError::internal(format!(
                "smbclient failed ({}): {stdout} {stderr}",
                output.status
            )));
        }
        Ok(stdout)
    }
}

#[cfg(target_os = "linux")]
impl FileBackend for SmbFicloneBackend {
    fn transfer_dropzone_to_sanxuat<'a>(
        &'a self,
        dropzone_rel: &'a str,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>> {
        Box::pin(async move {
            const FICLONE: libc::Ioctl = 0x4004_9409;

            let src_path = safe_join(&self.dropzone_dir, dropzone_rel)?;
            let dst_path = safe_join(&self.sanxuat_dir, sanxuat_rel)?;
            let Some(dst_parent) = dst_path.parent() else {
                return Err(AppError::internal("invalid destination parent"));
            };
            fs::create_dir_all(dst_parent).map_err(|e| {
                AppError::internal(format!("failed to create SanXuat date dir: {e}"))
            })?;

            let tmp_name = format!(".pw_tmp_{}", uuid::Uuid::new_v4().simple());
            let tmp_path = dst_parent.join(&tmp_name);
            let src_clone = src_path.clone();
            let tmp_clone = tmp_path.clone();

            tokio::task::spawn_blocking(move || -> Result<(), AppError> {
                use std::os::unix::fs::OpenOptionsExt;
                use std::os::unix::io::AsRawFd;
                let src_file = fs::OpenOptions::new()
                    .read(true)
                    .custom_flags(libc::O_NOFOLLOW)
                    .open(&src_clone)
                    .map_err(|e| {
                        AppError::new(
                            ErrorCode::FileMissingForOperation,
                            format!("cannot open dropzone source: {e}"),
                        )
                    })?;
                let src_meta = src_file
                    .metadata()
                    .map_err(|e| AppError::internal(format!("cannot stat dropzone source: {e}")))?;
                let dst_file = fs::OpenOptions::new()
                    .write(true)
                    .create_new(true)
                    .open(&tmp_clone)
                    .map_err(|e| {
                        AppError::internal(format!("cannot create FICLONE temp file: {e}"))
                    })?;

                let rc =
                    unsafe { libc::ioctl(dst_file.as_raw_fd(), FICLONE, src_file.as_raw_fd()) };
                if rc != 0 {
                    let os_err = std::io::Error::last_os_error();
                    let _ = fs::remove_file(&tmp_clone);
                    return Err(AppError::internal(format!("FICLONE failed: {os_err}")));
                }
                if let Ok(mtime) = src_meta.modified() {
                    let _ = dst_file.set_modified(mtime);
                }
                dst_file.sync_all().map_err(|e| {
                    let _ = fs::remove_file(&tmp_clone);
                    AppError::internal(format!("fsync failed: {e}"))
                })?;
                Ok(())
            })
            .await
            .map_err(|e| AppError::internal(format!("ficlone task failed: {e}")))??;

            let rel_parent = sanxuat_rel.rsplit_once('/').map(|(d, _)| d).unwrap_or("");
            let tmp_rel_raw = if rel_parent.is_empty() {
                tmp_name
            } else {
                format!("{rel_parent}/{tmp_name}")
            };
            let tmp_rel_smb = validate_smb_quoted_path(&tmp_rel_raw)?;
            let dst_rel_smb = validate_smb_quoted_path(sanxuat_rel)?;
            let cmd = format!("rename \"{tmp_rel_smb}\" \"{dst_rel_smb}\"");
            if let Err(err) = self.run_smbclient("SanXuat", &cmd).await {
                let _ = fs::remove_file(&tmp_path);
                return Err(err);
            }
            Ok(())
        })
    }

    fn delete_dropzone_file<'a>(
        &'a self,
        dropzone_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>> {
        Box::pin(async move {
            let local = safe_join(&self.dropzone_dir, dropzone_rel)?;
            if !local.exists() {
                return Ok(());
            }
            let smb_rel = validate_smb_quoted_path(dropzone_rel)?;
            let cmd = format!("del \"{smb_rel}\"");
            self.run_smbclient("XuatFile", &cmd).await?;
            Ok(())
        })
    }

    fn move_sanxuat_to_recycle<'a>(
        &'a self,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>> {
        Box::pin(async move {
            if !is_printwork_dated_path(sanxuat_rel) {
                return Ok(());
            }
            let local = safe_join(&self.sanxuat_dir, sanxuat_rel)?;
            if !local.exists() {
                return Ok(());
            }
            let smb_rel = validate_smb_quoted_path(sanxuat_rel)?;
            let cmd = format!("del \"{smb_rel}\"");
            self.run_smbclient("SanXuat", &cmd).await?;
            Ok(())
        })
    }

    fn exists_on_sanxuat(&self, sanxuat_rel: &str) -> bool {
        safe_join(&self.sanxuat_dir, sanxuat_rel)
            .map(|p| p.is_file())
            .unwrap_or(false)
    }

    fn cleanup_stale_tmp_files(&self, max_age: Duration) -> Result<usize, AppError> {
        cleanup_stale_pw_tmp_in_dir(&self.sanxuat_dir, max_age)
    }
}

pub struct LocalTestFileBackend {
    pub dropzone_dir: PathBuf,
    pub sanxuat_dir: PathBuf,
    pub recycled_paths: Mutex<Vec<String>>,
}

impl LocalTestFileBackend {
    pub fn new(dropzone_dir: PathBuf, sanxuat_dir: PathBuf) -> Self {
        Self {
            dropzone_dir,
            sanxuat_dir,
            recycled_paths: Mutex::new(Vec::new()),
        }
    }

    pub fn recycled(&self) -> Vec<String> {
        self.recycled_paths
            .lock()
            .map(|g| g.clone())
            .unwrap_or_default()
    }
}

impl FileBackend for LocalTestFileBackend {
    fn transfer_dropzone_to_sanxuat<'a>(
        &'a self,
        dropzone_rel: &'a str,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>> {
        Box::pin(async move {
            let src = safe_join(&self.dropzone_dir, dropzone_rel)?;
            let dst = safe_join(&self.sanxuat_dir, sanxuat_rel)?;
            if !src.is_file() {
                return Err(AppError::new(
                    ErrorCode::FileMissingForOperation,
                    "dropzone file missing",
                ));
            }
            if let Some(parent) = dst.parent() {
                fs::create_dir_all(parent).map_err(|e| {
                    AppError::internal(format!("failed to create local target dir: {e}"))
                })?;
            }
            fs::copy(&src, &dst)
                .map_err(|e| AppError::internal(format!("local file copy failed: {e}")))?;
            Ok(())
        })
    }

    fn delete_dropzone_file<'a>(
        &'a self,
        dropzone_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>> {
        Box::pin(async move {
            let src = safe_join(&self.dropzone_dir, dropzone_rel)?;
            if src.exists() {
                fs::remove_file(&src)
                    .map_err(|e| AppError::internal(format!("local delete failed: {e}")))?;
            }
            Ok(())
        })
    }

    fn move_sanxuat_to_recycle<'a>(
        &'a self,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>> {
        Box::pin(async move {
            if !is_printwork_dated_path(sanxuat_rel) {
                return Ok(());
            }
            let src = safe_join(&self.sanxuat_dir, sanxuat_rel)?;
            if !src.exists() {
                return Ok(());
            }
            let recycle_dst = safe_join(&self.sanxuat_dir.join("#recycle"), sanxuat_rel)?;
            if let Some(parent) = recycle_dst.parent() {
                fs::create_dir_all(parent).map_err(|e| {
                    AppError::internal(format!("failed to create #recycle dir: {e}"))
                })?;
            }
            fs::rename(&src, &recycle_dst)
                .map_err(|e| AppError::internal(format!("failed moving file to #recycle: {e}")))?;
            if let Ok(mut guard) = self.recycled_paths.lock() {
                guard.push(sanxuat_rel.to_string());
            }
            Ok(())
        })
    }

    fn exists_on_sanxuat(&self, sanxuat_rel: &str) -> bool {
        safe_join(&self.sanxuat_dir, sanxuat_rel)
            .map(|p| p.is_file())
            .unwrap_or(false)
    }

    fn cleanup_stale_tmp_files(&self, max_age: Duration) -> Result<usize, AppError> {
        cleanup_stale_pw_tmp_in_dir(&self.sanxuat_dir, max_age)
    }
}

#[derive(Debug, Clone)]
struct ObservedFile {
    fingerprint: (u64, i128),
    stable_since: Instant,
}

pub struct DropzoneScanner {
    dropzone_dir: PathBuf,
    stable_secs: u64,
    observed: Mutex<HashMap<String, ObservedFile>>,
}

impl DropzoneScanner {
    pub fn new(dropzone_dir: PathBuf, stable_secs: u64) -> Self {
        Self {
            dropzone_dir,
            stable_secs,
            observed: Mutex::new(HashMap::new()),
        }
    }

    pub fn scan(
        &self,
        attached: &BTreeMap<String, String>,
    ) -> Result<Vec<DropzoneFileItem>, AppError> {
        let mut disk_entries = Vec::new();
        if self.dropzone_dir.is_dir() {
            collect_dropzone_files(&self.dropzone_dir, &self.dropzone_dir, &mut disk_entries)?;
        }

        let now = Instant::now();
        let now_epoch = now_ms();
        let mut guard = self
            .observed
            .lock()
            .map_err(|_| AppError::internal("dropzone scanner mutex poisoned"))?;

        let mut current_paths = std::collections::HashSet::with_capacity(disk_entries.len());
        let mut out = Vec::with_capacity(disk_entries.len());

        for (rel_path, size_bytes, fp, modified_at) in disk_entries {
            current_paths.insert(rel_path.clone());
            let non_empty = fp.0 > 0 && size_bytes > 0;
            let entry = guard.entry(rel_path.clone()).or_insert(ObservedFile {
                fingerprint: fp,
                stable_since: now,
            });
            if entry.fingerprint != fp || !non_empty {
                entry.fingerprint = fp;
                entry.stable_since = now;
            }
            let is_stable = non_empty
                && now.duration_since(entry.stable_since) >= Duration::from_secs(self.stable_secs);

            let attached_order_code = attached.get(&rel_path).cloned();
            let state = if !is_stable {
                DropzoneFileState::Writing
            } else if attached_order_code.is_some() {
                DropzoneFileState::Attached
            } else if now_epoch.saturating_sub(modified_at) > STALE_DROPZONE_MS {
                DropzoneFileState::StaleGt7d
            } else {
                DropzoneFileState::Ready
            };

            out.push(DropzoneFileItem {
                rel_path,
                size_bytes,
                modified_at,
                state,
                attached_order_code,
            });
        }
        guard.retain(|k, _| current_paths.contains(k));
        out.sort_by(|a, b| {
            b.modified_at
                .cmp(&a.modified_at)
                .then_with(|| a.rel_path.cmp(&b.rel_path))
        });
        Ok(out)
    }

    pub fn ensure_ready(&self, rel_path: &str) -> Result<(), AppError> {
        let items = self.scan(&BTreeMap::new())?;
        let Some(found) = items.into_iter().find(|f| f.rel_path == rel_path) else {
            return Err(AppError::new(
                ErrorCode::FileMissingForOperation,
                format!("dropzone file not found: {rel_path}"),
            ));
        };
        if found.state == DropzoneFileState::Writing {
            return Err(AppError::new(
                ErrorCode::FileWritingInProgress,
                format!("dropzone file is still writing: {rel_path}"),
            ));
        }
        Ok(())
    }
}

pub struct FileService {
    pub backend: Arc<dyn FileBackend>,
    pub scanner: DropzoneScanner,
    pub transfer_lock: tokio::sync::Mutex<()>,
}

impl FileService {
    pub fn new(backend: Arc<dyn FileBackend>, dropzone_dir: PathBuf, stable_secs: u64) -> Self {
        Self {
            backend,
            scanner: DropzoneScanner::new(dropzone_dir, stable_secs),
            transfer_lock: tokio::sync::Mutex::new(()),
        }
    }

    pub fn scan_dropzone(
        &self,
        attached: &BTreeMap<String, String>,
    ) -> Result<Vec<DropzoneFileItem>, AppError> {
        self.scanner.scan(attached)
    }

    pub fn ensure_dropzone_ready(&self, rel_path: &str) -> Result<(), AppError> {
        self.scanner.ensure_ready(rel_path)
    }

    pub fn exists_on_sanxuat(&self, sanxuat_rel: &str) -> bool {
        self.backend.exists_on_sanxuat(sanxuat_rel)
    }
}

pub async fn run_pending_dropzone_cleanup(db: &Db, files: &FileService) -> Result<usize, AppError> {
    let pending = db.list_pending_dropzone_cleanups()?;
    let mut cleaned = 0;
    for (order_id, dz_rel) in pending {
        if files.backend.delete_dropzone_file(&dz_rel).await.is_ok() {
            db.clear_pending_dropzone_cleanup(order_id)?;
            cleaned += 1;
        }
    }
    Ok(cleaned)
}

pub async fn run_old_version_recycle_pass(
    db: &Db,
    files: &FileService,
    nas_probe: &crate::nas_probe::NasProbeState,
    buffer_secs: u64,
) -> Result<usize, AppError> {
    let candidates = db.list_old_version_cleanup_candidates()?;
    let now = now_ms();
    let buffer_ms = (buffer_secs as i64).saturating_mul(1000);
    let mut recycled = 0;

    for cand in candidates {
        let Some(ready_since) =
            nas_probe.ds918_ready_since(cand.order_id, cand.current_file_version)
        else {
            continue;
        };
        if now.saturating_sub(ready_since) < buffer_ms {
            continue;
        }
        if files
            .backend
            .move_sanxuat_to_recycle(&cand.file_rel_path)
            .await
            .is_ok()
        {
            recycled += 1;
        }
    }
    Ok(recycled)
}

pub async fn run_retention_recycle_pass(db: &Db, files: &FileService) -> Result<usize, AppError> {
    let days = db.get_file_retention_days()?;
    if days <= 0 {
        return Ok(0);
    }
    let cutoff_ms = now_ms().saturating_sub(days.saturating_mul(86_400_000));
    let candidates = db.list_retention_cleanup_candidates(cutoff_ms)?;
    let mut recycled = 0;
    for rel_path in candidates {
        if files
            .backend
            .move_sanxuat_to_recycle(&rel_path)
            .await
            .is_ok()
        {
            recycled += 1;
        }
    }
    Ok(recycled)
}

pub fn is_printwork_dated_path(rel: &str) -> bool {
    let mut parts = rel.split('/');
    let Some(first) = parts.next() else {
        return false;
    };
    let Some(second) = parts.next() else {
        return false;
    };
    parts.next().is_none() && is_valid_yyyy_mm_dd(first) && second.starts_with("PW-")
}

#[cfg(target_os = "linux")]
fn validate_smb_quoted_path(raw: &str) -> Result<String, AppError> {
    if raw
        .chars()
        .any(|c| (c as u32) < 0x20 || matches!(c, '"' | ';'))
    {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "path contains characters forbidden in smbclient command",
        ));
    }
    Ok(raw.replace('/', "\\"))
}

fn canonical_root_or_self(path: &Path) -> Result<PathBuf, AppError> {
    let mut cur = path.to_path_buf();
    let mut tail = Vec::new();
    while !cur.exists() {
        let Some(name) = cur.file_name().map(std::ffi::OsStr::to_os_string) else {
            return Ok(path.to_path_buf());
        };
        tail.push(name);
        if !cur.pop() {
            return Ok(path.to_path_buf());
        }
    }
    let meta = fs::symlink_metadata(&cur)
        .map_err(|e| AppError::internal(format!("cannot inspect path root: {e}")))?;
    if meta.file_type().is_symlink() {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "symlink not allowed in file path",
        ));
    }
    let mut canon = cur
        .canonicalize()
        .map_err(|e| AppError::internal(format!("failed to canonicalize path: {e}")))?;
    for seg in tail.into_iter().rev() {
        canon.push(seg);
    }
    Ok(canon)
}

fn ensure_canonical_child(root: &Path, target: &Path) -> Result<(), AppError> {
    let canon_root = canonical_root_or_self(root)?;
    let canon_target = canonical_root_or_self(target)?;
    if !canon_target.starts_with(&canon_root) {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "resolved path escapes allowed directory",
        ));
    }
    if fs::symlink_metadata(target).is_ok_and(|m| m.file_type().is_symlink()) {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "symlink files are not allowed",
        ));
    }
    Ok(())
}

fn safe_join(root: &Path, rel: &str) -> Result<PathBuf, AppError> {
    let mut path = root.to_path_buf();
    for seg in rel.split(['/', '\\']) {
        if seg.is_empty() || seg == "." || seg == ".." {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "invalid relative file path segment",
            ));
        }
        path.push(seg);
    }
    ensure_canonical_child(root, &path)?;
    Ok(path)
}

type CollectedEntry = (String, u64, (u64, i128), i64);

fn collect_dropzone_files(
    root: &Path,
    cur: &Path,
    out: &mut Vec<CollectedEntry>,
) -> Result<(), AppError> {
    let entries = fs::read_dir(cur)
        .map_err(|e| AppError::internal(format!("failed reading dropzone directory: {e}")))?;
    for entry in entries.flatten() {
        let name_os = entry.file_name();
        let name_raw = name_os.to_string_lossy();
        if should_ignore_dropzone_name(&name_raw) {
            continue;
        }
        let path = entry.path();
        let Ok(meta) = fs::symlink_metadata(&path) else {
            continue;
        };
        if meta.file_type().is_symlink() {
            continue;
        }
        if meta.is_dir() {
            collect_dropzone_files(root, &path, out)?;
            continue;
        }
        if !meta.is_file() || !is_supported_print_filename(&name_raw) {
            continue;
        }
        let Ok(rel) = path.strip_prefix(root) else {
            continue;
        };
        let rel_nfc: String = rel.to_string_lossy().replace('\\', "/").nfc().collect();
        let modified_ms = system_time_to_ms(meta.modified().unwrap_or(UNIX_EPOCH));
        let fp = file_fingerprint(&meta);
        out.push((rel_nfc, meta.len(), fp, modified_ms));
    }
    Ok(())
}

fn should_ignore_dropzone_name(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    name == "@eaDir"
        || name.starts_with('.')
        || name.starts_with("~$")
        || lower.ends_with(".tmp")
        || lower.ends_with(".part")
}

fn file_fingerprint(meta: &Metadata) -> (u64, i128) {
    let mtime_ns = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_nanos() as i128)
        .unwrap_or(0);
    #[cfg(target_os = "linux")]
    {
        use std::os::unix::fs::MetadataExt;
        (meta.blocks(), mtime_ns)
    }
    #[cfg(not(target_os = "linux"))]
    {
        (meta.len(), mtime_ns)
    }
}

fn system_time_to_ms(t: SystemTime) -> i64 {
    t.duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

pub fn cleanup_stale_data_tmp(tmp_dir: &Path, max_age: Duration) -> Result<usize, AppError> {
    cleanup_files_in_dir(tmp_dir, None, max_age)
}

fn cleanup_files_in_dir(
    dir: &Path,
    prefix: Option<&str>,
    max_age: Duration,
) -> Result<usize, AppError> {
    if !dir.is_dir() {
        return Ok(0);
    }
    let now = SystemTime::now();
    let mut removed = 0;
    let Ok(files) = fs::read_dir(dir) else {
        return Ok(0);
    };
    for f in files.flatten() {
        let name = f.file_name();
        let name_str = name.to_string_lossy();
        if let Some(pfx) = prefix
            && !name_str.starts_with(pfx)
        {
            continue;
        }
        let p = f.path();
        if let Ok(meta) = fs::symlink_metadata(&p)
            && !meta.file_type().is_symlink()
            && meta.is_file()
            && let Ok(modified) = meta.modified()
            && let Ok(age) = now.duration_since(modified)
            && age >= max_age
            && fs::remove_file(&p).is_ok()
        {
            removed += 1;
        }
    }
    Ok(removed)
}

fn cleanup_stale_pw_tmp_in_dir(sanxuat_dir: &Path, max_age: Duration) -> Result<usize, AppError> {
    if !sanxuat_dir.is_dir() {
        return Ok(0);
    }
    let mut removed = 0;
    let Ok(days) = fs::read_dir(sanxuat_dir) else {
        return Ok(0);
    };
    for day in days.flatten() {
        let day_path = day.path();
        if !day_path.is_dir() {
            continue;
        }
        let day_name = day.file_name();
        if !is_valid_yyyy_mm_dd(&day_name.to_string_lossy()) {
            continue;
        }
        removed += cleanup_files_in_dir(&day_path, Some(".pw_tmp_"), max_age)?;
    }
    Ok(removed)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dropzone_scanner_filters_temp_files_and_tracks_stability() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        if std::fs::create_dir_all(dir.path().join("@eaDir")).is_err() {
            panic!("mkdir failed");
        }
        if std::fs::write(dir.path().join("@eaDir/thumb.tif"), b"x").is_err()
            || std::fs::write(dir.path().join(".hidden.tif"), b"x").is_err()
            || std::fs::write(dir.path().join("draft.tmp"), b"x").is_err()
            || std::fs::write(dir.path().join("notes.txt"), b"x").is_err()
            || std::fs::write(dir.path().join("banner.tif"), b"hello").is_err()
        {
            panic!("write failed");
        }

        let scanner = DropzoneScanner::new(dir.path().to_path_buf(), 5);
        let Ok(first) = scanner.scan(&BTreeMap::new()) else {
            panic!("scan failed");
        };
        assert_eq!(first.len(), 1);
        assert_eq!(first[0].rel_path, "banner.tif");
        assert_eq!(first[0].state, DropzoneFileState::Writing);

        let instant_scanner = DropzoneScanner::new(dir.path().to_path_buf(), 0);
        let Ok(ready) = instant_scanner.scan(&BTreeMap::new()) else {
            panic!("instant scan failed");
        };
        assert_eq!(ready[0].state, DropzoneFileState::Ready);

        let attached = BTreeMap::from([("banner.tif".to_string(), "PW-2026-000001".to_string())]);
        let Ok(marked) = instant_scanner.scan(&attached) else {
            panic!("attached scan failed");
        };
        assert_eq!(marked[0].state, DropzoneFileState::Attached);
        assert_eq!(
            marked[0].attached_order_code.as_deref(),
            Some("PW-2026-000001")
        );
    }

    #[test]
    fn printwork_dated_path_guard_protects_manual_folders() {
        assert!(is_printwork_dated_path(
            "2026-11-22/PW-2026-000001_v1_a.tif"
        ));
        assert!(!is_printwork_dated_path("2026/1.11.2026/banner.tif"));
        assert!(!is_printwork_dated_path("2026-11-22/manual_name.tif"));
    }
}
