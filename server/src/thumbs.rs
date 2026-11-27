//! Thumbnail key derivation, single-owner disk LRU cache, and 2-lane sidecar client.

use std::collections::{HashMap, HashSet, VecDeque};
use std::fs::{self, File};
use std::future::Future;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use tokio::sync::{Notify, watch};

use crate::error::{AppError, ErrorCode};

pub const MAX_THUMB_PX: u32 = 320;
pub const DEFAULT_THUMB_QUALITY: u8 = 78;
pub const MAX_THUMB_JPEG_BYTES: usize = 1_048_576;
pub const MAX_QUEUED_JOBS: usize = 24;
pub const DEMAND_TTL: Duration = Duration::from_secs(12);
pub const TOMBSTONE_TTL: Duration = Duration::from_secs(120);
pub const FAST_LANE_BUDGET: Duration = Duration::from_secs(10);
pub const BACKGROUND_LANE_BUDGET: Duration = Duration::from_secs(60);

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ThumbnailSource {
    Xuatfile,
    Sanxuat,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ThumbnailDecodeLane {
    Fast,
    Background,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ThumbnailWorkerRequest {
    pub source: ThumbnailSource,
    pub rel_path: String,
    pub generation: String,
    pub max_px: u32,
    pub quality: u8,
    pub lane: ThumbnailDecodeLane,
    pub timeout_secs: u64,
}

#[derive(Debug, Clone)]
pub enum ThumbnailWorkerError {
    KeyChanged(String),
    UnsupportedFormat(String),
    DecodeFailed(String),
    Unavailable(String),
}

pub trait ThumbnailWorkerClient: Send + Sync {
    fn decode<'a>(
        &'a self,
        req: ThumbnailWorkerRequest,
        cancel: watch::Receiver<bool>,
    ) -> Pin<Box<dyn Future<Output = Result<Vec<u8>, ThumbnailWorkerError>> + Send + 'a>>;

    fn probe_available<'a>(&'a self) -> Pin<Box<dyn Future<Output = bool> + Send + 'a>>;
}

pub struct UnixSocketWorkerClient {
    #[cfg_attr(not(unix), allow(dead_code))]
    socket_path: PathBuf,
}

impl UnixSocketWorkerClient {
    pub fn new(socket_path: PathBuf) -> Self {
        Self { socket_path }
    }
}

#[cfg_attr(not(unix), allow(dead_code))]
async fn wait_for_cancel(cancel: &mut watch::Receiver<bool>) {
    while !*cancel.borrow() {
        if cancel.changed().await.is_err() {
            std::future::pending::<()>().await;
        }
    }
}

#[cfg(unix)]
#[derive(Debug, Deserialize)]
struct WorkerResponseHeader {
    ok: bool,
    content_length: Option<usize>,
    error_code: Option<String>,
    message: Option<String>,
}

#[cfg(unix)]
impl ThumbnailWorkerClient for UnixSocketWorkerClient {
    fn decode<'a>(
        &'a self,
        req: ThumbnailWorkerRequest,
        mut cancel: watch::Receiver<bool>,
    ) -> Pin<Box<dyn Future<Output = Result<Vec<u8>, ThumbnailWorkerError>> + Send + 'a>> {
        Box::pin(async move {
            use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
            use tokio::net::UnixStream;

            let stream = tokio::time::timeout(
                Duration::from_millis(500),
                UnixStream::connect(&self.socket_path),
            )
            .await
            .map_err(|_| ThumbnailWorkerError::Unavailable("worker socket connect timeout".into()))?
            .map_err(|e| ThumbnailWorkerError::Unavailable(format!("worker unavailable: {e}")))?;

            let (read_half, mut write_half) = stream.into_split();
            let mut line = serde_json::to_string(&req)
                .map_err(|e| ThumbnailWorkerError::DecodeFailed(e.to_string()))?;
            line.push('\n');
            write_half.write_all(line.as_bytes()).await.map_err(|e| {
                ThumbnailWorkerError::Unavailable(format!("worker write failed: {e}"))
            })?;
            write_half.flush().await.map_err(|e| {
                ThumbnailWorkerError::Unavailable(format!("worker flush failed: {e}"))
            })?;

            let mut reader = BufReader::new(read_half);
            let mut hdr_line = String::new();
            let deadline = Duration::from_secs(req.timeout_secs.saturating_add(2));

            let read_hdr = async {
                let n = reader.read_line(&mut hdr_line).await.map_err(|e| {
                    ThumbnailWorkerError::Unavailable(format!("worker read failed: {e}"))
                })?;
                if n == 0 {
                    return Err(ThumbnailWorkerError::Unavailable(
                        "worker closed socket".into(),
                    ));
                }
                let hdr: WorkerResponseHeader =
                    serde_json::from_str(hdr_line.trim()).map_err(|e| {
                        ThumbnailWorkerError::DecodeFailed(format!("bad worker json: {e}"))
                    })?;
                if !hdr.ok {
                    let msg = hdr.message.unwrap_or_else(|| "decode failed".into());
                    return Err(match hdr.error_code.as_deref() {
                        Some("thumbnail_key_changed") => ThumbnailWorkerError::KeyChanged(msg),
                        Some("thumbnail_unsupported_format") => {
                            ThumbnailWorkerError::UnsupportedFormat(msg)
                        }
                        Some("thumbnail_unavailable") => ThumbnailWorkerError::Unavailable(msg),
                        _ => ThumbnailWorkerError::DecodeFailed(msg),
                    });
                }
                let len = hdr.content_length.unwrap_or(0);
                if len == 0 || len > MAX_THUMB_JPEG_BYTES {
                    return Err(ThumbnailWorkerError::DecodeFailed(format!(
                        "invalid worker jpeg length {len}"
                    )));
                }
                let mut jpeg = vec![0u8; len];
                reader.read_exact(&mut jpeg).await.map_err(|e| {
                    ThumbnailWorkerError::DecodeFailed(format!("short jpeg read: {e}"))
                })?;
                Ok(jpeg)
            };

            tokio::select! {
                res = tokio::time::timeout(deadline, read_hdr) => {
                    res.unwrap_or_else(|_| Err(ThumbnailWorkerError::DecodeFailed("worker IPC timeout".into())))
                }
                _ = wait_for_cancel(&mut cancel) => {
                    Err(ThumbnailWorkerError::DecodeFailed("job preempted".into()))
                }
            }
        })
    }

    fn probe_available<'a>(&'a self) -> Pin<Box<dyn Future<Output = bool> + Send + 'a>> {
        Box::pin(async move {
            use tokio::net::UnixStream;
            matches!(
                tokio::time::timeout(
                    Duration::from_millis(200),
                    UnixStream::connect(&self.socket_path),
                )
                .await,
                Ok(Ok(_))
            )
        })
    }
}

#[cfg(not(unix))]
impl ThumbnailWorkerClient for UnixSocketWorkerClient {
    fn decode<'a>(
        &'a self,
        _req: ThumbnailWorkerRequest,
        _cancel: watch::Receiver<bool>,
    ) -> Pin<Box<dyn Future<Output = Result<Vec<u8>, ThumbnailWorkerError>> + Send + 'a>> {
        Box::pin(async move {
            Err(ThumbnailWorkerError::Unavailable(
                "unix domain socket thumbnails unsupported on this OS".into(),
            ))
        })
    }

    fn probe_available<'a>(&'a self) -> Pin<Box<dyn Future<Output = bool> + Send + 'a>> {
        Box::pin(async move { false })
    }
}

pub fn sha256_hex_str(input: &str) -> String {
    let digest = Sha256::digest(input.as_bytes());
    hex::encode(digest)
}

pub fn dropzone_thumb_key(rel_path: &str, generation: &str) -> String {
    let hash = sha256_hex_str(&format!("{rel_path}|{generation}"));
    format!("dz_{hash}.jpg")
}

pub fn draft_manual_thumb_key(order_id: i64, rel_path: &str, generation: &str) -> String {
    let hash = sha256_hex_str(&format!("{rel_path}|{generation}"));
    format!("ord_{order_id}_v0_{}.jpg", &hash[..16])
}

pub fn published_dropzone_thumb_key(order_id: i64, version: i32, rel_path: &str) -> String {
    let hash = sha256_hex_str(rel_path);
    format!("ord_{order_id}_v{version}_{}.jpg", &hash[..8])
}

pub fn published_manual_thumb_key(
    order_id: i64,
    version: i32,
    rel_path: &str,
    generation: &str,
) -> String {
    let hash = sha256_hex_str(&format!("{rel_path}|{generation}"));
    format!("ord_{order_id}_v{version}_{}.jpg", &hash[..8])
}

pub fn validate_jpeg_bytes(data: &[u8]) -> bool {
    if data.len() < 4 || data.len() > MAX_THUMB_JPEG_BYTES {
        return false;
    }
    if data[0] != 0xFF
        || data[1] != 0xD8
        || data[data.len() - 2] != 0xFF
        || data[data.len() - 1] != 0xD9
    {
        return false;
    }
    let mut i = 2usize;
    while i + 3 < data.len() {
        if data[i] != 0xFF {
            i += 1;
            continue;
        }
        while i < data.len() && data[i] == 0xFF {
            i += 1;
        }
        if i >= data.len() {
            break;
        }
        let marker = data[i];
        i += 1;
        if marker == 0xD8 || marker == 0xD9 || marker == 0x00 || (0xD0..=0xD7).contains(&marker) {
            continue;
        }
        if i + 1 >= data.len() {
            break;
        }
        let seg_len = u16::from_be_bytes([data[i], data[i + 1]]) as usize;
        if seg_len < 2 || i + seg_len > data.len() {
            break;
        }
        if matches!(
            marker,
            0xC0..=0xC3 | 0xC5..=0xC7 | 0xC9..=0xCB | 0xCD..=0xCF
        ) && seg_len >= 7
        {
            let h = u16::from_be_bytes([data[i + 3], data[i + 4]]) as u32;
            let w = u16::from_be_bytes([data[i + 5], data[i + 6]]) as u32;
            return w > 0 && h > 0 && w <= MAX_THUMB_PX && h <= MAX_THUMB_PX;
        }
        i += seg_len;
    }
    false
}

pub fn inspect_source_generation(root: &Path, rel_path: &str) -> Result<Option<String>, AppError> {
    if rel_path.is_empty()
        || rel_path.starts_with('/')
        || rel_path.contains('\\')
        || rel_path.contains('\0')
    {
        return Err(AppError::validation("invalid relative path"));
    }
    let parts: Vec<&str> = rel_path.split('/').collect();
    if parts
        .iter()
        .any(|p| p.is_empty() || *p == "." || *p == "..")
    {
        return Err(AppError::validation("path traversal segment rejected"));
    }

    #[cfg(unix)]
    {
        use std::ffi::CString;
        use std::os::unix::fs::{FileTypeExt, MetadataExt};
        use std::os::unix::io::FromRawFd;

        let root_c = CString::new(root.to_string_lossy().as_bytes())
            .map_err(|_| AppError::validation("invalid root path"))?;
        let mut cur_fd = unsafe {
            libc::openat(
                libc::AT_FDCWD,
                root_c.as_ptr(),
                libc::O_RDONLY | libc::O_DIRECTORY | libc::O_CLOEXEC,
            )
        };
        if cur_fd < 0 {
            return Ok(None);
        }
        for (idx, part) in parts.iter().enumerate() {
            let is_last = idx + 1 == parts.len();
            let c_part = CString::new(part.as_bytes()).map_err(|_| {
                unsafe { libc::close(cur_fd) };
                AppError::validation("invalid path segment")
            })?;
            let flags = if is_last {
                libc::O_RDONLY | libc::O_NOFOLLOW | libc::O_CLOEXEC
            } else {
                libc::O_RDONLY | libc::O_NOFOLLOW | libc::O_CLOEXEC | libc::O_DIRECTORY
            };
            let next_fd = unsafe { libc::openat(cur_fd, c_part.as_ptr(), flags) };
            unsafe { libc::close(cur_fd) };
            if next_fd < 0 {
                let err = std::io::Error::last_os_error();
                if err.raw_os_error() == Some(libc::ELOOP) {
                    return Err(AppError::validation("symlink segment rejected"));
                }
                return Ok(None);
            }
            cur_fd = next_fd;
        }
        let file = unsafe { File::from_raw_fd(cur_fd) };
        let Ok(meta) = file.metadata() else {
            return Ok(None);
        };
        let ft = meta.file_type();
        if !ft.is_file()
            || ft.is_symlink()
            || ft.is_fifo()
            || ft.is_socket()
            || ft.is_char_device()
            || ft.is_block_device()
        {
            return Err(AppError::validation("non-regular file rejected"));
        }
        Ok(Some(format!(
            "{}:{}:{}:{}:{}",
            meta.dev(),
            meta.ino(),
            meta.size(),
            i128::from(meta.mtime()) * 1_000_000_000 + i128::from(meta.mtime_nsec()),
            i128::from(meta.ctime()) * 1_000_000_000 + i128::from(meta.ctime_nsec()),
        )))
    }

    #[cfg(not(unix))]
    {
        use std::time::UNIX_EPOCH;
        let mut current = root.to_path_buf();
        for (idx, part) in parts.iter().enumerate() {
            current.push(part);
            let Ok(meta) = fs::symlink_metadata(&current) else {
                return Ok(None);
            };
            if meta.file_type().is_symlink() {
                return Err(AppError::validation("symlink segment rejected"));
            }
            if idx + 1 < parts.len() && !meta.is_dir() {
                return Ok(None);
            }
        }
        let Ok(meta) = fs::symlink_metadata(&current) else {
            return Ok(None);
        };
        if !meta.is_file() {
            return Err(AppError::validation("non-regular file rejected"));
        }
        let mtime_ns = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        Ok(Some(format!("{}:{}", meta.len(), mtime_ns)))
    }
}

pub fn select_decode_lane(rel_path: &str, size_bytes: Option<u64>) -> ThumbnailDecodeLane {
    let ext = Path::new(rel_path)
        .extension()
        .and_then(|s| s.to_str())
        .map(str::to_ascii_lowercase);
    if ext.as_deref() == Some("pdf") && size_bytes.unwrap_or(0) >= 64 * 1024 * 1024 {
        return ThumbnailDecodeLane::Background;
    }
    ThumbnailDecodeLane::Fast
}

#[derive(Debug)]
struct CacheIndex {
    entries: HashMap<String, u64>,
    lru: VecDeque<String>,
    total_bytes: u64,
}

impl CacheIndex {
    fn open_dir(dir: &Path) -> Self {
        let mut idx = Self {
            entries: HashMap::new(),
            lru: VecDeque::new(),
            total_bytes: 0,
        };
        if fs::create_dir_all(dir).is_err() {
            return idx;
        }
        let mut found = Vec::new();
        if let Ok(read_dir) = fs::read_dir(dir) {
            for entry in read_dir.flatten() {
                let path = entry.path();
                let name = entry.file_name().to_string_lossy().to_string();
                if name.starts_with('.') || name.contains(".tmp.") {
                    let _ = fs::remove_file(&path);
                    continue;
                }
                if let Ok(meta) = entry.metadata()
                    && meta.is_file()
                {
                    let mtime = meta.modified().ok();
                    found.push((mtime, name, meta.len()));
                }
            }
        }
        found.sort_by_key(|(mtime, _, _)| *mtime);
        for (_, name, len) in found {
            idx.total_bytes = idx.total_bytes.saturating_add(len);
            idx.entries.insert(name.clone(), len);
            idx.lru.push_back(name);
        }
        idx
    }

    fn touch(&mut self, key: &str) {
        if self.entries.contains_key(key) {
            if let Some(pos) = self.lru.iter().position(|k| k == key) {
                self.lru.remove(pos);
            }
            self.lru.push_back(key.to_string());
        }
    }

    fn insert_and_evict(&mut self, dir: &Path, key: String, len: u64, max_bytes: u64) {
        if let Some(old_len) = self.entries.remove(&key) {
            self.total_bytes = self.total_bytes.saturating_sub(old_len);
            if let Some(pos) = self.lru.iter().position(|k| k == &key) {
                self.lru.remove(pos);
            }
        }
        self.total_bytes = self.total_bytes.saturating_add(len);
        self.entries.insert(key.clone(), len);
        self.lru.push_back(key.clone());

        while self.total_bytes > max_bytes {
            let Some(oldest) = self.lru.front().cloned() else {
                break;
            };
            if oldest == key && self.entries.len() == 1 {
                break;
            }
            self.lru.pop_front();
            if let Some(sz) = self.entries.remove(&oldest) {
                self.total_bytes = self.total_bytes.saturating_sub(sz);
                let _ = fs::remove_file(dir.join(&oldest));
            }
        }
    }

    fn remove_matching<F>(&mut self, dir: &Path, mut pred: F)
    where
        F: FnMut(&str) -> bool,
    {
        let keys: Vec<String> = self
            .entries
            .keys()
            .filter(|k| pred(k.as_str()))
            .cloned()
            .collect();
        for k in keys {
            if let Some(sz) = self.entries.remove(&k) {
                self.total_bytes = self.total_bytes.saturating_sub(sz);
                if let Some(pos) = self.lru.iter().position(|x| x == &k) {
                    self.lru.remove(pos);
                }
                let _ = fs::remove_file(dir.join(&k));
            }
        }
    }
}

#[derive(Debug, Clone)]
struct TombstoneEntry {
    code: ErrorCode,
    message: String,
    expires_at: Instant,
}

#[derive(Debug, Clone)]
struct QueuedJob {
    key: String,
    source: ThumbnailSource,
    rel_path: String,
    generation: String,
    source_root: PathBuf,
    lane: ThumbnailDecodeLane,
    view_detail: bool,
    last_demand_at: Instant,
    budget_used: Duration,
}

struct ActiveBackgroundJob {
    job: QueuedJob,
    cancel_tx: watch::Sender<bool>,
    started_at: Instant,
}

struct QueueState {
    fast_queue: VecDeque<QueuedJob>,
    bg_queue: VecDeque<QueuedJob>,
    in_flight_fast: Option<String>,
    active_bg: Option<ActiveBackgroundJob>,
    tombstones: HashMap<String, TombstoneEntry>,
}

impl QueueState {
    fn total_pending_and_active(&self) -> usize {
        self.fast_queue.len()
            + self.bg_queue.len()
            + usize::from(self.in_flight_fast.is_some())
            + usize::from(self.active_bg.is_some())
    }

    fn contains_key(&self, key: &str) -> bool {
        self.in_flight_fast.as_deref() == Some(key)
            || self.active_bg.as_ref().is_some_and(|bg| bg.job.key == key)
            || self.fast_queue.iter().any(|j| j.key == key)
            || self.bg_queue.iter().any(|j| j.key == key)
    }

    fn refresh_demand(&mut self, key: &str, view_detail: bool, now: Instant) -> bool {
        if self.in_flight_fast.as_deref() == Some(key) {
            return true;
        }
        if let Some(bg) = self.active_bg.as_mut()
            && bg.job.key == key
        {
            bg.job.last_demand_at = now;
            return true;
        }
        if let Some(pos) = self.fast_queue.iter().position(|j| j.key == key) {
            if let Some(mut job) = self.fast_queue.remove(pos) {
                job.last_demand_at = now;
                if view_detail && !job.view_detail {
                    job.view_detail = true;
                    let insert_at = self
                        .fast_queue
                        .iter()
                        .position(|j| !j.view_detail)
                        .unwrap_or(self.fast_queue.len());
                    self.fast_queue.insert(insert_at, job);
                } else {
                    self.fast_queue.insert(pos, job);
                }
            }
            return true;
        }
        if let Some(job) = self.bg_queue.iter_mut().find(|j| j.key == key) {
            job.last_demand_at = now;
            return true;
        }
        false
    }

    fn prune_expired(&mut self, now: Instant) {
        self.tombstones.retain(|_, v| v.expires_at > now);
        self.fast_queue
            .retain(|j| now.saturating_duration_since(j.last_demand_at) <= DEMAND_TTL);
        self.bg_queue
            .retain(|j| now.saturating_duration_since(j.last_demand_at) <= DEMAND_TTL);
    }
}

pub struct ThumbnailFetchRequest {
    pub key: String,
    pub source: ThumbnailSource,
    pub rel_path: String,
    pub generation: String,
    pub source_root: PathBuf,
    pub lane: ThumbnailDecodeLane,
    pub view_detail: bool,
}

pub enum ThumbnailFetchOutcome {
    Hit {
        key: String,
        bytes: Vec<u8>,
    },
    Pending {
        retry_after_secs: u64,
    },
    Error {
        error: AppError,
        retry_after_secs: Option<u64>,
    },
}

pub struct ThumbnailService {
    cache_dir: Option<PathBuf>,
    max_cache_bytes: u64,
    worker: Option<Arc<dyn ThumbnailWorkerClient>>,
    cache: Arc<Mutex<Option<CacheIndex>>>,
    queue: Arc<Mutex<QueueState>>,
    notify: Arc<Notify>,
}

impl ThumbnailService {
    pub fn disabled() -> Self {
        Self {
            cache_dir: None,
            max_cache_bytes: 0,
            worker: None,
            cache: Arc::new(Mutex::new(None)),
            queue: Arc::new(Mutex::new(QueueState {
                fast_queue: VecDeque::new(),
                bg_queue: VecDeque::new(),
                in_flight_fast: None,
                active_bg: None,
                tombstones: HashMap::new(),
            })),
            notify: Arc::new(Notify::new()),
        }
    }

    pub fn from_optional(
        socket_path: Option<PathBuf>,
        cache_dir: Option<PathBuf>,
        max_cache_bytes: u64,
    ) -> Arc<Self> {
        match (socket_path, cache_dir) {
            (Some(sock), Some(cache)) => {
                let client: Arc<dyn ThumbnailWorkerClient> =
                    Arc::new(UnixSocketWorkerClient::new(sock));
                Self::with_worker(cache, max_cache_bytes, client)
            }
            _ => Arc::new(Self::disabled()),
        }
    }

    pub fn with_worker(
        cache_dir: PathBuf,
        max_cache_bytes: u64,
        worker: Arc<dyn ThumbnailWorkerClient>,
    ) -> Arc<Self> {
        let index = CacheIndex::open_dir(&cache_dir);
        let svc = Arc::new(Self {
            cache_dir: Some(cache_dir),
            max_cache_bytes: max_cache_bytes.max(1_048_576),
            worker: Some(worker),
            cache: Arc::new(Mutex::new(Some(index))),
            queue: Arc::new(Mutex::new(QueueState {
                fast_queue: VecDeque::new(),
                bg_queue: VecDeque::new(),
                in_flight_fast: None,
                active_bg: None,
                tombstones: HashMap::new(),
            })),
            notify: Arc::new(Notify::new()),
        });
        Self::spawn_worker_loop(&svc);
        svc
    }

    pub fn is_configured(&self) -> bool {
        self.worker.is_some() && self.cache_dir.is_some()
    }

    pub async fn probe_status(&self) -> &'static str {
        let Some(worker) = self.worker.as_ref() else {
            return "not_configured";
        };
        if worker.probe_available().await {
            "ok"
        } else {
            "unreachable"
        }
    }

    pub fn cache_bytes(&self) -> Option<u64> {
        if !self.is_configured() {
            return None;
        }
        let guard = self.cache.lock().ok()?;
        guard.as_ref().map(|c| c.total_bytes)
    }

    pub fn evict_order_thumbnails(&self, order_id: i64) {
        let Some(dir) = self.cache_dir.as_ref() else {
            return;
        };
        let prefix = format!("ord_{order_id}_");
        if let Ok(mut guard) = self.cache.lock()
            && let Some(idx) = guard.as_mut()
        {
            idx.remove_matching(dir, |k| k.starts_with(&prefix));
        }
        if let Ok(entries) = fs::read_dir(dir) {
            for entry in entries.flatten() {
                if entry.file_name().to_string_lossy().starts_with(&prefix) {
                    let _ = fs::remove_file(entry.path());
                }
            }
        }
    }

    pub fn prune_unreferenced_cache(&self, keep_keys: &HashSet<String>) {
        let Some(dir) = self.cache_dir.as_ref() else {
            return;
        };
        if let Ok(mut guard) = self.cache.lock()
            && let Some(idx) = guard.as_mut()
        {
            idx.remove_matching(dir, |k| !keep_keys.contains(k));
        }
    }

    pub async fn fetch_or_enqueue(&self, req: ThumbnailFetchRequest) -> ThumbnailFetchOutcome {
        let Some(cache_dir) = self.cache_dir.as_ref() else {
            return ThumbnailFetchOutcome::Error {
                error: AppError::new(
                    ErrorCode::ThumbnailUnavailable,
                    "thumbnail service is not configured",
                ),
                retry_after_secs: Some(30),
            };
        };
        let Some(worker) = self.worker.as_ref() else {
            return ThumbnailFetchOutcome::Error {
                error: AppError::new(
                    ErrorCode::ThumbnailUnavailable,
                    "thumbnail service is not configured",
                ),
                retry_after_secs: Some(30),
            };
        };

        // Open cache handle BEFORE returning hit; update LRU position on read.
        let cached_path = cache_dir.join(&req.key);
        if let Ok(mut file) = File::open(&cached_path) {
            let mut bytes = Vec::new();
            if file.read_to_end(&mut bytes).is_ok() && validate_jpeg_bytes(&bytes) {
                if let Ok(mut guard) = self.cache.lock()
                    && let Some(idx) = guard.as_mut()
                {
                    idx.touch(&req.key);
                }
                return ThumbnailFetchOutcome::Hit {
                    key: req.key,
                    bytes,
                };
            }
        }

        if !worker.probe_available().await {
            return ThumbnailFetchOutcome::Error {
                error: AppError::new(
                    ErrorCode::ThumbnailUnavailable,
                    "thumbnail worker unavailable",
                ),
                retry_after_secs: Some(30),
            };
        }

        let now = Instant::now();
        let wake: bool;
        {
            let Ok(mut q) = self.queue.lock() else {
                return ThumbnailFetchOutcome::Error {
                    error: AppError::internal("thumbnail queue lock poisoned"),
                    retry_after_secs: None,
                };
            };
            q.prune_expired(now);

            if let Some(tomb) = q.tombstones.get(&req.key) {
                let rem = tomb
                    .expires_at
                    .saturating_duration_since(now)
                    .as_secs()
                    .max(1);
                return ThumbnailFetchOutcome::Error {
                    error: AppError::new(tomb.code, tomb.message.clone()),
                    retry_after_secs: Some(rem),
                };
            }

            if q.contains_key(&req.key) {
                q.refresh_demand(&req.key, req.view_detail, now);
                return ThumbnailFetchOutcome::Pending {
                    retry_after_secs: 2,
                };
            }

            if q.total_pending_and_active() >= MAX_QUEUED_JOBS {
                return ThumbnailFetchOutcome::Error {
                    error: AppError::new(ErrorCode::ThumbnailQueueFull, "thumbnail queue is full"),
                    retry_after_secs: Some(5),
                };
            }

            let job = QueuedJob {
                key: req.key,
                source: req.source,
                rel_path: req.rel_path,
                generation: req.generation,
                source_root: req.source_root,
                lane: req.lane,
                view_detail: req.view_detail,
                last_demand_at: now,
                budget_used: Duration::ZERO,
            };

            match req.lane {
                ThumbnailDecodeLane::Fast => {
                    if req.view_detail {
                        let pos = q
                            .fast_queue
                            .iter()
                            .position(|j| !j.view_detail)
                            .unwrap_or(q.fast_queue.len());
                        q.fast_queue.insert(pos, job);
                    } else {
                        q.fast_queue.push_back(job);
                    }
                    if let Some(active_bg) = q.active_bg.as_ref() {
                        let _ = active_bg.cancel_tx.send(true);
                    }
                    wake = true;
                }
                ThumbnailDecodeLane::Background => {
                    q.bg_queue.push_back(job);
                    wake = true;
                }
            }
        }
        if wake {
            self.notify.notify_one();
        }
        ThumbnailFetchOutcome::Pending {
            retry_after_secs: 2,
        }
    }

    fn spawn_worker_loop(svc: &Arc<Self>) {
        let Some(worker) = svc.worker.clone() else {
            return;
        };
        let Some(cache_dir) = svc.cache_dir.clone() else {
            return;
        };
        let weak_svc = Arc::downgrade(svc);
        let max_bytes = svc.max_cache_bytes;
        let cache = svc.cache.clone();
        let queue = svc.queue.clone();
        let notify = svc.notify.clone();

        tokio::spawn(async move {
            loop {
                if weak_svc.strong_count() == 0 {
                    break;
                }
                let next_job = {
                    let Ok(mut q) = queue.lock() else {
                        break;
                    };
                    let now = Instant::now();
                    q.prune_expired(now);
                    if let Some(job) = q.fast_queue.pop_front() {
                        q.in_flight_fast = Some(job.key.clone());
                        let (tx, rx) = watch::channel(false);
                        Some((job, true, rx, Some(tx)))
                    } else if let Some(job) = q.bg_queue.pop_front() {
                        let (tx, rx) = watch::channel(false);
                        q.active_bg = Some(ActiveBackgroundJob {
                            job: job.clone(),
                            cancel_tx: tx,
                            started_at: now,
                        });
                        Some((job, false, rx, None))
                    } else {
                        None
                    }
                };

                let Some((job, is_fast, cancel_rx, _fast_cancel_tx)) = next_job else {
                    notify.notified().await;
                    continue;
                };

                let remaining_secs = if is_fast {
                    FAST_LANE_BUDGET.as_secs()
                } else {
                    BACKGROUND_LANE_BUDGET
                        .saturating_sub(job.budget_used)
                        .as_secs()
                        .max(1)
                };
                let req = ThumbnailWorkerRequest {
                    source: job.source,
                    rel_path: job.rel_path.clone(),
                    generation: job.generation.clone(),
                    max_px: MAX_THUMB_PX,
                    quality: DEFAULT_THUMB_QUALITY,
                    lane: job.lane,
                    timeout_secs: remaining_secs,
                };
                let started = Instant::now();
                let res = worker.decode(req, cancel_rx).await;
                let elapsed = started.elapsed();

                let mut preempted_requeue = false;
                let mut skip_tombstone_for_preempt = false;
                {
                    let Ok(mut q) = queue.lock() else {
                        break;
                    };
                    if is_fast {
                        q.in_flight_fast = None;
                    } else if let Some(active_bg) = q.active_bg.take()
                        && *active_bg.cancel_tx.borrow()
                    {
                        let now = Instant::now();
                        let total_used = active_bg
                            .job
                            .budget_used
                            .saturating_add(now.saturating_duration_since(active_bg.started_at));
                        let still_demanded = now
                            .saturating_duration_since(active_bg.job.last_demand_at)
                            <= DEMAND_TTL;
                        if still_demanded && total_used < BACKGROUND_LANE_BUDGET {
                            let mut requeued = active_bg.job;
                            requeued.budget_used = total_used;
                            q.bg_queue.push_back(requeued);
                            preempted_requeue = true;
                        } else if total_used < BACKGROUND_LANE_BUDGET {
                            skip_tombstone_for_preempt = true;
                        }
                    }

                    if !preempted_requeue && !skip_tombstone_for_preempt {
                        match &res {
                            Ok(_) => {}
                            Err(ThumbnailWorkerError::UnsupportedFormat(msg)) => {
                                q.tombstones.insert(
                                    job.key.clone(),
                                    TombstoneEntry {
                                        code: ErrorCode::ThumbnailUnsupportedFormat,
                                        message: msg.clone(),
                                        expires_at: Instant::now() + TOMBSTONE_TTL,
                                    },
                                );
                            }
                            Err(ThumbnailWorkerError::DecodeFailed(msg)) => {
                                q.tombstones.insert(
                                    job.key.clone(),
                                    TombstoneEntry {
                                        code: ErrorCode::ThumbnailDecodeFailed,
                                        message: msg.clone(),
                                        expires_at: Instant::now() + TOMBSTONE_TTL,
                                    },
                                );
                            }
                            Err(ThumbnailWorkerError::KeyChanged(_))
                            | Err(ThumbnailWorkerError::Unavailable(_)) => {}
                        }
                    }
                }

                if !preempted_requeue && let Ok(jpeg) = res {
                    let still_valid = validate_jpeg_bytes(&jpeg)
                        && matches!(
                            inspect_source_generation(&job.source_root, &job.rel_path),
                            Ok(Some(ref cur_gen)) if cur_gen == &job.generation
                        );
                    if still_valid {
                        let tmp_name = format!(
                            ".tmp.{}.{}",
                            uuid::Uuid::new_v4().simple(),
                            elapsed.as_millis()
                        );
                        let tmp_path = cache_dir.join(&tmp_name);
                        let final_path = cache_dir.join(&job.key);
                        if fs::write(&tmp_path, &jpeg).is_ok() {
                            if fs::rename(&tmp_path, &final_path).is_ok() {
                                if let Ok(mut guard) = cache.lock()
                                    && let Some(idx) = guard.as_mut()
                                {
                                    idx.insert_and_evict(
                                        &cache_dir,
                                        job.key.clone(),
                                        jpeg.len() as u64,
                                        max_bytes,
                                    );
                                }
                            } else {
                                let _ = fs::remove_file(&tmp_path);
                            }
                        }
                    }
                }
            }
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn wait_for_cancel_stays_pending_when_sender_dropped_false() {
        let (tx, mut rx) = watch::channel(false);
        drop(tx);
        let res = tokio::time::timeout(Duration::from_millis(50), wait_for_cancel(&mut rx)).await;
        assert!(res.is_err(), "dropped false sender must not preempt");
    }

    #[tokio::test]
    async fn wait_for_cancel_resolves_when_cancelled_true() {
        let (tx, mut rx) = watch::channel(true);
        drop(tx);
        let immediate =
            tokio::time::timeout(Duration::from_millis(200), wait_for_cancel(&mut rx)).await;
        assert!(immediate.is_ok(), "pre-cancelled watch must resolve");

        let (tx2, mut rx2) = watch::channel(false);
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(15)).await;
            let _ = tx2.send(true);
        });
        let signalled =
            tokio::time::timeout(Duration::from_millis(200), wait_for_cancel(&mut rx2)).await;
        assert!(signalled.is_ok(), "sent true cancellation must resolve");
    }
}
