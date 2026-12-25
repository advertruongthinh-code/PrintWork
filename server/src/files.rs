//! Dropzone scanning, Hybrid FICLONE + internal SMB2 transfers, and #recycle cleanup.

use std::collections::{BTreeMap, HashMap};
use std::fs::{self, Metadata};
use std::future::Future;
use std::path::{Path, PathBuf};
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde::Serialize;

use crate::db::{Db, StagedDropzoneItem};
use crate::domain::{is_forbidden_system_segment, is_valid_yyyy_mm_dd, now_ms};
use crate::error::{AppError, ErrorCode};

const STALE_DROPZONE_MS: i64 = 7 * 24 * 3600 * 1000;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum DropzoneFileState {
    Ready,
    Writing,
    Attached,
    StaleGt7d,
    Missing,
}

#[derive(Debug, Clone, Serialize)]
pub struct DropzoneFileItem {
    pub rel_path: String,
    pub size_bytes: u64,
    pub modified_at: i64,
    pub state: DropzoneFileState,
    pub attached_order_code: Option<String>,
    pub added_at: i64,
    pub added_by_display_name: String,
    #[serde(default)]
    pub thumb_key: Option<String>,
}

pub type BeforeRenameHook = Box<dyn FnOnce(Option<String>) -> Result<(), AppError> + Send>;

const AMBIGUOUS_RENAME_PREFIX: &str = "ambiguous rename outcome: ";

/// Rename failed without proof the temp file stayed unrenamed. Sole producer of the marker read by
/// `is_ambiguous_rename`: the spec keeps `FileBackend` and the `AppError` fields unchanged.
pub fn ambiguous_rename_error(detail: impl std::fmt::Display) -> AppError {
    AppError::internal(format!("{AMBIGUOUS_RENAME_PREFIX}{detail}"))
}

pub fn is_ambiguous_rename(err: &AppError) -> bool {
    err.code == ErrorCode::InternalError && err.message.starts_with(AMBIGUOUS_RENAME_PREFIX)
}

pub trait FileBackend: Send + Sync {
    fn transfer_dropzone_to_sanxuat<'a>(
        &'a self,
        dropzone_rel: &'a str,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>>;

    fn transfer_dropzone_with_intent<'a>(
        &'a self,
        dropzone_rel: &'a str,
        sanxuat_rel: &'a str,
        before_rename: BeforeRenameHook,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>> {
        Box::pin(async move {
            before_rename(None)?;
            self.transfer_dropzone_to_sanxuat(dropzone_rel, sanxuat_rel)
                .await
        })
    }

    fn move_sanxuat_to_recycle<'a>(
        &'a self,
        sanxuat_rel: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<(), AppError>> + Send + 'a>>;

    fn exists_on_sanxuat(&self, sanxuat_rel: &str) -> bool;

    fn cleanup_empty_dated_dirs<'a>(
        &'a self,
        before_date_vn: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<usize, AppError>> + Send + 'a>>;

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
        let child_fut = tokio::process::Command::new("smbclient")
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
            .output();
        let output = tokio::time::timeout(Duration::from_secs(15), child_fut)
            .await
            .map_err(|_| AppError::internal("smbclient timed out after 15s"))?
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
        self.transfer_dropzone_with_intent(dropzone_rel, sanxuat_rel, Box::new(|_| Ok(())))
    }

    fn transfer_dropzone_with_intent<'a>(
        &'a self,
        dropzone_rel: &'a str,
        sanxuat_rel: &'a str,
        before_rename: BeforeRenameHook,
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
            let staging_identity = inspect_file_identity(&self.sanxuat_dir, &tmp_rel_raw)
                .ok()
                .flatten();
            if let Err(err) = before_rename(staging_identity) {
                let _ = fs::remove_file(&tmp_path);
                return Err(err);
            }
            let tmp_rel_smb = validate_smb_quoted_path(&tmp_rel_raw)?;
            let dst_rel_smb = validate_smb_quoted_path(sanxuat_rel)?;
            let cmd = format!("rename \"{tmp_rel_smb}\" \"{dst_rel_smb}\"");
            if let Err(err) = self.run_smbclient("SanXuat", &cmd).await {
                let proved_unrenamed = fs::remove_file(&tmp_path).is_ok() && !dst_path.exists();
                if proved_unrenamed {
                    return Err(err);
                }
                return Err(ambiguous_rename_error(err));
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

    fn cleanup_empty_dated_dirs<'a>(
        &'a self,
        before_date_vn: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<usize, AppError>> + Send + 'a>> {
        Box::pin(async move {
            let empty_dirs = collect_empty_printwork_dated_dirs(&self.sanxuat_dir, before_date_vn)?;
            let mut removed = 0;
            for dir_name in empty_dirs {
                let smb_rel = validate_smb_quoted_path(&dir_name)?;
                let cmd = format!("rmdir \"{smb_rel}\"");
                if self.run_smbclient("SanXuat", &cmd).await.is_ok() {
                    removed += 1;
                }
            }
            Ok(removed)
        })
    }

    fn cleanup_stale_tmp_files(&self, max_age: Duration) -> Result<usize, AppError> {
        cleanup_stale_pw_tmp_in_dir(&self.sanxuat_dir, max_age)
    }
}

pub struct LocalTestFileBackend {
    pub dropzone_dir: PathBuf,
    pub sanxuat_dir: PathBuf,
    pub recycled_paths: Mutex<Vec<String>>,
    #[cfg(feature = "test-hooks")]
    pub test_hooks: Option<Arc<crate::role_mapping::test_hooks::TestHooks>>,
    #[cfg(feature = "test-hooks")]
    ambiguous_rename_next: std::sync::atomic::AtomicBool,
}

impl LocalTestFileBackend {
    pub fn new(dropzone_dir: PathBuf, sanxuat_dir: PathBuf) -> Self {
        Self {
            dropzone_dir,
            sanxuat_dir,
            recycled_paths: Mutex::new(Vec::new()),
            #[cfg(feature = "test-hooks")]
            test_hooks: None,
            #[cfg(feature = "test-hooks")]
            ambiguous_rename_next: std::sync::atomic::AtomicBool::new(false),
        }
    }

    #[cfg(feature = "test-hooks")]
    pub fn with_test_hooks(
        mut self,
        hooks: Arc<crate::role_mapping::test_hooks::TestHooks>,
    ) -> Self {
        self.test_hooks = Some(hooks);
        self
    }

    #[cfg(feature = "test-hooks")]
    pub fn set_ambiguous_rename_next(&self, value: bool) {
        self.ambiguous_rename_next
            .store(value, std::sync::atomic::Ordering::SeqCst);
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
        self.transfer_dropzone_with_intent(dropzone_rel, sanxuat_rel, Box::new(|_| Ok(())))
    }

    fn transfer_dropzone_with_intent<'a>(
        &'a self,
        dropzone_rel: &'a str,
        sanxuat_rel: &'a str,
        before_rename: BeforeRenameHook,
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
            let Some(parent) = dst.parent() else {
                return Err(AppError::internal("invalid local target dir"));
            };
            fs::create_dir_all(parent).map_err(|e| {
                AppError::internal(format!("failed to create local target dir: {e}"))
            })?;
            let tmp_name = format!(".pw_tmp_{}", uuid::Uuid::new_v4().simple());
            let tmp_path = parent.join(&tmp_name);
            fs::copy(&src, &tmp_path)
                .map_err(|e| AppError::internal(format!("local file copy failed: {e}")))?;
            let rel_parent = sanxuat_rel.rsplit_once('/').map(|(d, _)| d).unwrap_or("");
            let tmp_rel = if rel_parent.is_empty() {
                tmp_name
            } else {
                format!("{rel_parent}/{tmp_name}")
            };
            let staging_ident = inspect_file_identity(&self.sanxuat_dir, &tmp_rel)
                .ok()
                .flatten();
            if let Err(err) = before_rename(staging_ident) {
                let _ = fs::remove_file(&tmp_path);
                return Err(err);
            }
            #[cfg(feature = "test-hooks")]
            if let Some(ref hooks) = self.test_hooks
                && let Err((_kind, err)) = hooks
                    .hit(crate::role_mapping::test_hooks::HookPoint::BeforeSmbRename)
                    .await
            {
                let _ = fs::remove_file(&tmp_path);
                return Err(err);
            }
            #[cfg(feature = "test-hooks")]
            if self
                .ambiguous_rename_next
                .swap(false, std::sync::atomic::Ordering::SeqCst)
            {
                let _ = fs::rename(&tmp_path, &dst);
                return Err(ambiguous_rename_error("simulated smb timeout"));
            }
            if let Err(e) = fs::rename(&tmp_path, &dst) {
                let proved_unrenamed = fs::remove_file(&tmp_path).is_ok() && !dst.exists();
                if proved_unrenamed {
                    return Err(AppError::internal(format!("local file rename failed: {e}")));
                }
                return Err(ambiguous_rename_error(format_args!(
                    "local file rename failed: {e}"
                )));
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

    fn cleanup_empty_dated_dirs<'a>(
        &'a self,
        before_date_vn: &'a str,
    ) -> Pin<Box<dyn Future<Output = Result<usize, AppError>> + Send + 'a>> {
        Box::pin(async move {
            let empty_dirs = collect_empty_printwork_dated_dirs(&self.sanxuat_dir, before_date_vn)?;
            let mut removed = 0;
            for dir_name in empty_dirs {
                let dir = safe_join(&self.sanxuat_dir, &dir_name)?;
                if fs::remove_dir(&dir).is_ok() {
                    removed += 1;
                }
            }
            Ok(removed)
        })
    }

    fn cleanup_stale_tmp_files(&self, max_age: Duration) -> Result<usize, AppError> {
        cleanup_stale_pw_tmp_in_dir(&self.sanxuat_dir, max_age)
    }
}

#[derive(Debug, Clone)]
struct ObservedFile {
    fingerprint: (u64, i128),
    stable_since: Instant,
    saw_mutation: bool,
}

enum StagedDiskStatus {
    Missing,
    Writing,
    Ready { size_bytes: u64, modified_at: i64 },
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

    pub fn verify_exists(&self, rel_path: &str) -> Result<bool, AppError> {
        let path = safe_join(&self.dropzone_dir, rel_path)?;
        let Ok(meta) = fs::symlink_metadata(&path) else {
            return Ok(false);
        };
        if meta.file_type().is_symlink() || !meta.is_file() {
            return Ok(false);
        }
        let fp = file_fingerprint(&meta);
        let mut guard = self
            .observed
            .lock()
            .map_err(|_| AppError::internal("dropzone scanner mutex poisoned"))?;
        guard.entry(rel_path.to_string()).or_insert(ObservedFile {
            fingerprint: fp,
            stable_since: Instant::now(),
            saw_mutation: false,
        });
        Ok(true)
    }

    pub fn inspect_staged(
        &self,
        staged: &[StagedDropzoneItem],
        attached: &BTreeMap<String, String>,
    ) -> Result<Vec<DropzoneFileItem>, AppError> {
        let now = Instant::now();
        let now_epoch = now_ms();
        let mut guard = self
            .observed
            .lock()
            .map_err(|_| AppError::internal("dropzone scanner mutex poisoned"))?;

        let mut active_paths = std::collections::HashSet::with_capacity(staged.len());
        let mut out = Vec::with_capacity(staged.len());

        for item in staged {
            active_paths.insert(item.rel_path.clone());
            let attached_order_code = attached.get(&item.rel_path).cloned();
            let disk = self.inspect_one(&mut guard, &item.rel_path, now, now_epoch);

            let (size_bytes, modified_at, state) = match disk {
                Ok(StagedDiskStatus::Missing) | Err(_) => {
                    guard.remove(&item.rel_path);
                    (0, 0, DropzoneFileState::Missing)
                }
                Ok(StagedDiskStatus::Writing) => {
                    let meta_pair = self
                        .read_regular_meta(&item.rel_path)
                        .map(|m| {
                            (
                                m.len(),
                                system_time_to_ms(m.modified().unwrap_or(UNIX_EPOCH)),
                            )
                        })
                        .unwrap_or((0, 0));
                    (meta_pair.0, meta_pair.1, DropzoneFileState::Writing)
                }
                Ok(StagedDiskStatus::Ready {
                    size_bytes,
                    modified_at,
                }) => {
                    let state = if attached_order_code.is_some() {
                        DropzoneFileState::Attached
                    } else if now_epoch.saturating_sub(modified_at) > STALE_DROPZONE_MS {
                        DropzoneFileState::StaleGt7d
                    } else {
                        DropzoneFileState::Ready
                    };
                    (size_bytes, modified_at, state)
                }
            };

            out.push(DropzoneFileItem {
                rel_path: item.rel_path.clone(),
                size_bytes,
                modified_at,
                state,
                attached_order_code,
                added_at: item.added_at,
                added_by_display_name: item.added_by_display_name.clone(),
                thumb_key: None,
            });
        }
        guard.retain(|k, _| active_paths.contains(k));
        Ok(out)
    }

    pub fn ensure_ready(&self, rel_path: &str) -> Result<(), AppError> {
        let now = Instant::now();
        let now_epoch = now_ms();
        let mut guard = self
            .observed
            .lock()
            .map_err(|_| AppError::internal("dropzone scanner mutex poisoned"))?;

        match self.inspect_one(&mut guard, rel_path, now, now_epoch)? {
            StagedDiskStatus::Missing => Err(AppError::new(
                ErrorCode::FileMissingForOperation,
                format!("dropzone file not found: {rel_path}"),
            )),
            StagedDiskStatus::Writing => Err(AppError::new(
                ErrorCode::FileWritingInProgress,
                format!("dropzone file is still writing: {rel_path}"),
            )),
            StagedDiskStatus::Ready { .. } => Ok(()),
        }
    }

    fn read_regular_meta(&self, rel_path: &str) -> Option<Metadata> {
        let path = safe_join(&self.dropzone_dir, rel_path).ok()?;
        let meta = fs::symlink_metadata(&path).ok()?;
        if meta.file_type().is_symlink() || !meta.is_file() {
            return None;
        }
        Some(meta)
    }

    fn inspect_one(
        &self,
        guard: &mut HashMap<String, ObservedFile>,
        rel_path: &str,
        now: Instant,
        now_epoch: i64,
    ) -> Result<StagedDiskStatus, AppError> {
        let path = safe_join(&self.dropzone_dir, rel_path)?;
        let Ok(meta) = fs::symlink_metadata(&path) else {
            guard.remove(rel_path);
            return Ok(StagedDiskStatus::Missing);
        };
        if meta.file_type().is_symlink() || !meta.is_file() {
            guard.remove(rel_path);
            return Ok(StagedDiskStatus::Missing);
        }

        let size_bytes = meta.len();
        let fp = file_fingerprint(&meta);
        let modified_at = system_time_to_ms(meta.modified().unwrap_or(UNIX_EPOCH));
        let non_empty = fp.0 > 0 && size_bytes > 0;

        let entry = guard.entry(rel_path.to_string()).or_insert(ObservedFile {
            fingerprint: fp,
            stable_since: now,
            saw_mutation: false,
        });
        if entry.fingerprint != fp || !non_empty {
            entry.fingerprint = fp;
            entry.stable_since = now;
            entry.saw_mutation = true;
        }

        let is_stable = if self.stable_secs == 0 {
            non_empty
        } else {
            let elapsed_ok =
                now.duration_since(entry.stable_since) >= Duration::from_secs(self.stable_secs);
            let mtime_old_enough = !entry.saw_mutation
                && now_epoch.saturating_sub(modified_at)
                    >= (self.stable_secs as i64).saturating_mul(1000);
            non_empty && (elapsed_ok || mtime_old_enough)
        };

        if !is_stable {
            Ok(StagedDiskStatus::Writing)
        } else {
            Ok(StagedDiskStatus::Ready {
                size_bytes,
                modified_at,
            })
        }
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

    pub fn verify_dropzone_file_exists(&self, rel_path: &str) -> Result<bool, AppError> {
        self.scanner.verify_exists(rel_path)
    }

    pub fn inspect_staged_dropzone(
        &self,
        staged: &[StagedDropzoneItem],
        attached: &BTreeMap<String, String>,
    ) -> Result<Vec<DropzoneFileItem>, AppError> {
        self.scanner.inspect_staged(staged, attached)
    }

    pub fn ensure_dropzone_ready(&self, rel_path: &str) -> Result<(), AppError> {
        self.scanner.ensure_ready(rel_path)
    }

    pub fn exists_on_sanxuat(&self, sanxuat_rel: &str) -> bool {
        self.backend.exists_on_sanxuat(sanxuat_rel)
    }
}

pub async fn run_pending_dropzone_cleanup(
    db: &Db,
    _files: &FileService,
) -> Result<usize, AppError> {
    // Dropzone v2 never deletes source files in XuatFile; clear any legacy DB cleanup flags only.
    let pending = db.list_pending_dropzone_cleanups()?;
    let mut cleared = 0;
    for (order_id, _dz_rel) in pending {
        db.clear_pending_dropzone_cleanup(order_id)?;
        cleared += 1;
    }
    Ok(cleared)
}

pub fn inspect_file_identity(root: &Path, rel_path: &str) -> Result<Option<String>, AppError> {
    let Some(gen_str) = crate::thumbs::inspect_source_generation(root, rel_path)? else {
        return Ok(None);
    };
    #[cfg(unix)]
    {
        if let Some((prefix, _ctime)) = gen_str.rsplit_once(':') {
            return Ok(Some(prefix.to_string()));
        }
    }
    Ok(Some(gen_str))
}

pub async fn run_pending_recycle_pass(
    db: &Db,
    files: &FileService,
    sanxuat_dir: &Path,
) -> Result<usize, AppError> {
    let entries = db.list_pending_recycle_paths()?;
    if entries.is_empty() {
        return Ok(0);
    }
    let mut recycled = 0;
    for entry in entries {
        if entry.hold_reason.is_some() {
            tracing::warn!(
                pending_id = entry.id,
                order_id = entry.order_id,
                path = %entry.file_rel_path,
                hold_reason = entry.hold_reason.as_deref().unwrap_or(""),
                "skipping held pending recycle entry; manager intervention required"
            );
            continue;
        }
        let _guard = files.transfer_lock.lock().await;
        if db.is_file_held_in_pending_recycle(&entry.file_rel_path)? {
            continue;
        }
        if !is_printwork_dated_path(&entry.file_rel_path) {
            db.delete_pending_recycle_path(entry.id)?;
            continue;
        }
        if db.is_file_referenced_active(&entry.file_rel_path)? {
            db.delete_pending_recycle_path(entry.id)?;
            continue;
        }
        let actual_identity = inspect_file_identity(sanxuat_dir, &entry.file_rel_path)?;
        let Some(actual) = actual_identity else {
            db.delete_pending_recycle_path(entry.id)?;
            continue;
        };
        if entry.source_identity.as_deref() != Some(actual.as_str()) {
            let _ = db.record_pending_recycle_failure(
                entry.id,
                "source_identity missing or mismatch; manual reconciliation required",
            );
            continue;
        }
        match files
            .backend
            .move_sanxuat_to_recycle(&entry.file_rel_path)
            .await
        {
            Ok(()) => {
                db.delete_pending_recycle_path(entry.id)?;
                recycled += 1;
            }
            Err(err) => {
                let _ = db.record_pending_recycle_failure(entry.id, &err.message);
                tracing::warn!(
                    pending_id = entry.id,
                    order_id = entry.order_id,
                    path = %entry.file_rel_path,
                    error = %err,
                    "pending recycle SMB pass deferred"
                );
            }
        }
    }
    Ok(recycled)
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
        let _guard = files.transfer_lock.lock().await;
        if db.is_file_held_in_pending_recycle(&cand.file_rel_path)? {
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
        let _guard = files.transfer_lock.lock().await;
        if db.is_file_held_in_pending_recycle(&rel_path)? {
            continue;
        }
        if files
            .backend
            .move_sanxuat_to_recycle(&rel_path)
            .await
            .is_ok()
        {
            recycled += 1;
        }
    }
    let today_vn = crate::domain::vn_date_from_epoch_secs(now_ms().div_euclid(1000))?;
    let _guard = files.transfer_lock.lock().await;
    let _ = files.backend.cleanup_empty_dated_dirs(&today_vn).await?;
    Ok(recycled)
}

fn collect_empty_printwork_dated_dirs(
    sanxuat_dir: &Path,
    before_date_vn: &str,
) -> Result<Vec<String>, AppError> {
    let Ok(entries) = fs::read_dir(sanxuat_dir) else {
        return Ok(Vec::new());
    };
    let mut dirs = Vec::new();
    for entry in entries.flatten() {
        let name_os = entry.file_name();
        let Some(name) = name_os.to_str() else {
            continue;
        };
        if !is_valid_yyyy_mm_dd(name) || name >= before_date_vn {
            continue;
        }
        let path = entry.path();
        let Ok(meta) = fs::symlink_metadata(&path) else {
            continue;
        };
        if !meta.is_dir() || meta.file_type().is_symlink() {
            continue;
        }
        let Ok(mut inner) = fs::read_dir(&path) else {
            continue;
        };
        if inner.next().is_none() {
            dirs.push(name.to_string());
        }
    }
    dirs.sort();
    Ok(dirs)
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
        if seg.is_empty() || seg == "." || seg == ".." || is_forbidden_system_segment(seg) {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "invalid or forbidden relative file path segment",
            ));
        }
        path.push(seg);
    }
    ensure_canonical_child(root, &path)?;
    Ok(path)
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
    fn staged_dropzone_inspector_tracks_ready_writing_attached_and_missing() {
        let Ok(dir) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        if std::fs::write(dir.path().join("banner.tif"), b"hello").is_err() {
            panic!("write failed");
        }
        let staged = vec![
            StagedDropzoneItem {
                rel_path: "banner.tif".to_string(),
                added_by_username: "coord1".to_string(),
                added_by_display_name: "Coord One".to_string(),
                added_at: 200,
            },
            StagedDropzoneItem {
                rel_path: "missing.tif".to_string(),
                added_by_username: "coord1".to_string(),
                added_by_display_name: "Coord One".to_string(),
                added_at: 100,
            },
        ];

        let scanner = DropzoneScanner::new(dir.path().to_path_buf(), 5);
        assert_eq!(scanner.verify_exists("banner.tif").ok(), Some(true));
        assert_eq!(scanner.verify_exists("missing.tif").ok(), Some(false));

        let Ok(first) = scanner.inspect_staged(&staged, &BTreeMap::new()) else {
            panic!("inspect_staged failed");
        };
        assert_eq!(first.len(), 2);
        assert_eq!(first[0].rel_path, "banner.tif");
        assert_eq!(first[0].state, DropzoneFileState::Writing);
        assert_eq!(first[1].rel_path, "missing.tif");
        assert_eq!(first[1].state, DropzoneFileState::Missing);
        assert!(scanner.ensure_ready("banner.tif").is_err());
        assert!(scanner.ensure_ready("missing.tif").is_err());

        let instant_scanner = DropzoneScanner::new(dir.path().to_path_buf(), 0);
        assert!(instant_scanner.ensure_ready("banner.tif").is_ok());
        let Ok(ready) = instant_scanner.inspect_staged(&staged, &BTreeMap::new()) else {
            panic!("instant inspect failed");
        };
        assert_eq!(ready[0].state, DropzoneFileState::Ready);
        assert_eq!(ready[1].state, DropzoneFileState::Missing);

        let attached = BTreeMap::from([("banner.tif".to_string(), "PW-2026-000001".to_string())]);
        let Ok(marked) = instant_scanner.inspect_staged(&staged, &attached) else {
            panic!("attached inspect failed");
        };
        assert_eq!(marked[0].state, DropzoneFileState::Attached);
        assert_eq!(
            marked[0].attached_order_code.as_deref(),
            Some("PW-2026-000001")
        );

        let _ = std::fs::remove_file(dir.path().join("banner.tif"));
        let Ok(after_delete) = instant_scanner.inspect_staged(&staged, &attached) else {
            panic!("after_delete inspect failed");
        };
        assert_eq!(after_delete[0].state, DropzoneFileState::Missing);
        assert_eq!(
            after_delete[0].attached_order_code.as_deref(),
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

    #[tokio::test]
    async fn empty_dated_dir_cleanup_protects_recycle_manual_and_nonempty_dirs() {
        let Ok(root) = tempfile::tempdir() else {
            panic!("tempdir failed");
        };
        let dz = root.path().join("XuatFile");
        let sx = root.path().join("SanXuat");
        assert!(std::fs::create_dir_all(&dz).is_ok());
        assert!(std::fs::create_dir_all(sx.join("2026-11-01")).is_ok());
        assert!(std::fs::create_dir_all(sx.join("2026-11-02")).is_ok());
        assert!(std::fs::create_dir_all(sx.join("2026-12-06")).is_ok());
        assert!(std::fs::create_dir_all(sx.join("ManualFolder")).is_ok());
        assert!(std::fs::create_dir_all(sx.join("#recycle/2026-11-01")).is_ok());
        assert!(std::fs::write(sx.join("2026-11-02/keep.tif"), b"keep").is_ok());
        assert!(std::fs::write(sx.join("#recycle/2026-11-01/old.tif"), b"old").is_ok());

        let backend = LocalTestFileBackend::new(dz, sx.clone());
        let removed = backend.cleanup_empty_dated_dirs("2026-12-06").await;
        assert_eq!(removed.ok(), Some(1));
        assert!(!sx.join("2026-11-01").exists());
        assert!(sx.join("2026-11-02/keep.tif").is_file());
        assert!(sx.join("2026-12-06").is_dir());
        assert!(sx.join("ManualFolder").is_dir());
        assert!(sx.join("#recycle/2026-11-01/old.tif").is_file());
    }
}
