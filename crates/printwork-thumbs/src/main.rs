//! Isolated thumbnail decoder sidecar (`printwork-thumbs`) communicating over Unix domain socket.
#![cfg_attr(not(unix), allow(dead_code))]

mod tiff_strip;

use std::path::Path;

pub const MAX_JPEG_BYTES: usize = 1_048_576;
pub const MAX_FAST_TIMEOUT_SECS: u64 = 10;
pub const MAX_BACKGROUND_TIMEOUT_SECS: u64 = 60;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, serde::Deserialize, serde::Serialize)]
#[serde(rename_all = "snake_case")]
pub enum DecodeLane {
    #[default]
    Fast,
    Background,
}

pub fn effective_timeout_secs(lane: DecodeLane, requested: Option<u64>) -> u64 {
    match lane {
        DecodeLane::Fast => requested
            .unwrap_or(MAX_FAST_TIMEOUT_SECS)
            .clamp(1, MAX_FAST_TIMEOUT_SECS),
        DecodeLane::Background => requested
            .unwrap_or(MAX_BACKGROUND_TIMEOUT_SECS)
            .clamp(1, MAX_BACKGROUND_TIMEOUT_SECS),
    }
}

pub fn is_supported_thumbnail_extension(rel_path: &str) -> bool {
    let ext = Path::new(rel_path)
        .extension()
        .and_then(|s| s.to_str())
        .map(str::to_ascii_lowercase);
    matches!(
        ext.as_deref(),
        Some("tif" | "tiff" | "pdf" | "jpg" | "jpeg" | "png" | "webp")
    )
}

pub fn validate_rel_path(rel_path: &str) -> Result<Vec<&str>, &'static str> {
    if rel_path.is_empty()
        || rel_path.starts_with('/')
        || rel_path.contains('\\')
        || rel_path.contains('\0')
    {
        return Err("invalid relative path");
    }
    let parts: Vec<&str> = rel_path.split('/').collect();
    if parts
        .iter()
        .any(|p| p.is_empty() || *p == "." || *p == "..")
    {
        return Err("path traversal segment rejected");
    }
    Ok(parts)
}

pub fn parse_jpeg_dimensions(data: &[u8]) -> Option<(u32, u32)> {
    if data.len() < 4 || data[0] != 0xFF || data[1] != 0xD8 {
        return None;
    }
    if data[data.len() - 2] != 0xFF || data[data.len() - 1] != 0xD9 {
        return None;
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
            return Some((w, h));
        }
        i += seg_len;
    }
    None
}

#[cfg(not(unix))]
fn main() {
    eprintln!("printwork-thumbs requires Unix/Linux runtime");
}

#[cfg(unix)]
mod unix_runtime {
    use super::*;
    use serde::{Deserialize, Serialize};
    use std::ffi::CString;
    use std::fs::{self, File};
    use std::os::unix::fs::{FileTypeExt, MetadataExt, PermissionsExt};
    use std::os::unix::io::{AsRawFd, FromRawFd, RawFd};
    use std::path::PathBuf;
    use std::process::Stdio;
    use std::sync::Arc;
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::time::Duration;
    use tokio::io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader};
    use tokio::net::{UnixListener, UnixStream};
    use tokio::process::{Child, Command};
    use tokio::sync::Semaphore;

    const TMP_BUDGET_BYTES: u64 = 64 * 1024 * 1024;

    #[derive(Debug, Deserialize)]
    struct DecodeRequest {
        source: String,
        rel_path: String,
        #[serde(default)]
        generation: String,
        #[serde(default = "default_max_px")]
        max_px: u32,
        #[serde(default = "default_quality")]
        quality: u8,
        #[serde(default)]
        lane: DecodeLane,
        #[serde(default)]
        timeout_secs: Option<u64>,
    }

    fn default_max_px() -> u32 {
        320
    }

    fn default_quality() -> u8 {
        78
    }

    #[derive(Debug, Serialize)]
    struct DecodeResponse {
        ok: bool,
        #[serde(skip_serializing_if = "Option::is_none")]
        content_length: Option<usize>,
        #[serde(skip_serializing_if = "Option::is_none")]
        error_code: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        message: Option<String>,
    }

    impl DecodeResponse {
        fn ok(len: usize) -> Self {
            Self {
                ok: true,
                content_length: Some(len),
                error_code: None,
                message: None,
            }
        }

        fn err(code: impl Into<String>, msg: impl Into<String>) -> Self {
            Self {
                ok: false,
                content_length: None,
                error_code: Some(code.into()),
                message: Some(msg.into()),
            }
        }
    }

    struct WorkerState {
        dropzone_dir: PathBuf,
        sanxuat_dir: PathBuf,
        tmp_root: PathBuf,
        gate: Semaphore,
        job_seq: AtomicU64,
    }

    fn open_source_nofollow(root: &Path, rel_path: &str) -> Result<File, (String, String)> {
        let parts = validate_rel_path(rel_path)
            .map_err(|e| ("validation_failed".to_string(), e.to_string()))?;
        let root_c = CString::new(root.to_string_lossy().as_bytes())
            .map_err(|_| ("validation_failed".into(), "invalid root path".into()))?;
        let mut cur_fd = unsafe {
            libc::openat(
                libc::AT_FDCWD,
                root_c.as_ptr(),
                libc::O_RDONLY | libc::O_DIRECTORY | libc::O_CLOEXEC,
            )
        };
        if cur_fd < 0 {
            return Err((
                "file_missing_for_operation".into(),
                "cannot open source root".into(),
            ));
        }

        for (idx, part) in parts.iter().enumerate() {
            let is_last = idx + 1 == parts.len();
            let c_part = CString::new(part.as_bytes()).map_err(|_| {
                unsafe { libc::close(cur_fd) };
                ("validation_failed".into(), "nul byte in path".into())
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
                let code = if err.raw_os_error() == Some(libc::ELOOP) {
                    "validation_failed"
                } else {
                    "file_missing_for_operation"
                };
                return Err((code.into(), format!("openat failed for {}: {}", part, err)));
            }
            cur_fd = next_fd;
        }

        let file = unsafe { File::from_raw_fd(cur_fd) };
        let meta = file.metadata().map_err(|e| {
            (
                "file_missing_for_operation".into(),
                format!("fstat failed: {e}"),
            )
        })?;
        let ft = meta.file_type();
        if !ft.is_file()
            || ft.is_symlink()
            || ft.is_fifo()
            || ft.is_socket()
            || ft.is_char_device()
            || ft.is_block_device()
        {
            return Err((
                "validation_failed".into(),
                "non-regular file rejected".into(),
            ));
        }
        Ok(file)
    }

    fn generation_from_file(file: &File) -> Result<String, String> {
        let m = file.metadata().map_err(|e| format!("fstat failed: {e}"))?;
        Ok(format!(
            "{}:{}:{}:{}:{}",
            m.dev(),
            m.ino(),
            m.size(),
            i128::from(m.mtime()) * 1_000_000_000 + i128::from(m.mtime_nsec()),
            i128::from(m.ctime()) * 1_000_000_000 + i128::from(m.ctime_nsec()),
        ))
    }

    fn clean_dir_contents(dir: &Path) {
        if let Ok(entries) = fs::read_dir(dir) {
            for entry in entries.flatten() {
                let p = entry.path();
                if p.is_dir() {
                    let _ = fs::remove_dir_all(&p);
                } else {
                    let _ = fs::remove_file(&p);
                }
            }
        }
    }

    struct FdGuard(Option<RawFd>);
    impl Drop for FdGuard {
        fn drop(&mut self) {
            if let Some(fd) = self.0.take() {
                unsafe { libc::close(fd) };
            }
        }
    }

    struct JobDirGuard(PathBuf);
    impl Drop for JobDirGuard {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn spawn_limited(cmd: &mut Command, dup_fd: Option<RawFd>) -> std::io::Result<Child> {
        unsafe {
            cmd.pre_exec(move || {
                if libc::setsid() < 0 {
                    return Err(std::io::Error::last_os_error());
                }
                let rlim = libc::rlimit {
                    rlim_cur: TMP_BUDGET_BYTES,
                    rlim_max: TMP_BUDGET_BYTES,
                };
                if libc::setrlimit(libc::RLIMIT_FSIZE, &rlim) < 0 {
                    return Err(std::io::Error::last_os_error());
                }
                if let Some(fd) = dup_fd {
                    if libc::fcntl(fd, libc::F_SETFD, 0) < 0 {
                        return Err(std::io::Error::last_os_error());
                    }
                }
                Ok(())
            });
        }
        cmd.spawn()
    }

    fn kill_process_group(child: &Child) {
        if let Some(pid) = child.id() {
            if let Ok(pgid) = i32::try_from(pid) {
                unsafe {
                    libc::kill(-pgid, libc::SIGKILL);
                    libc::kill(pgid, libc::SIGKILL);
                }
            }
        }
    }

    async fn wait_child_with_abort<R: tokio::io::AsyncRead + Unpin>(
        child: &mut Child,
        deadline: tokio::time::Instant,
        peer_rx: &mut R,
    ) -> Result<std::process::ExitStatus, (String, String)> {
        let mut drain = [0u8; 64];
        tokio::select! {
            status = child.wait() => {
                status.map_err(|e| ("thumbnail_decode_failed".into(), format!("wait failed: {e}")))
            }
            _ = tokio::time::sleep_until(deadline) => {
                kill_process_group(child);
                let _ = child.wait().await;
                Err(("thumbnail_decode_failed".into(), "decoder watchdog timeout".into()))
            }
            read_res = peer_rx.read(&mut drain) => {
                if matches!(read_res, Ok(0) | Err(_)) {
                    kill_process_group(child);
                    let _ = child.wait().await;
                    Err(("thumbnail_decode_failed".into(), "client disconnected / preempted".into()))
                } else {
                    kill_process_group(child);
                    let _ = child.wait().await;
                    Err(("validation_failed".into(), "unexpected extra bytes on socket".into()))
                }
            }
        }
    }

    async fn process_request<R: tokio::io::AsyncRead + Unpin>(
        state: &WorkerState,
        req: DecodeRequest,
        peer_rx: &mut R,
    ) -> Result<Vec<u8>, (String, String)> {
        if !is_supported_thumbnail_extension(&req.rel_path) {
            return Err((
                "thumbnail_unsupported_format".into(),
                "unsupported thumbnail extension".into(),
            ));
        }

        let root = match req.source.as_str() {
            "xuatfile" => &state.dropzone_dir,
            "sanxuat" => &state.sanxuat_dir,
            _ => return Err(("validation_failed".into(), "invalid source".into())),
        };
        let max_px = req.max_px.clamp(32, 320);
        let quality = req.quality.clamp(10, 95);
        let timeout_secs = effective_timeout_secs(req.lane, req.timeout_secs);

        let file = open_source_nofollow(root, &req.rel_path)?;
        let gen_before =
            generation_from_file(&file).map_err(|e| ("thumbnail_decode_failed".into(), e))?;
        if !req.generation.is_empty() && req.generation != gen_before {
            return Err((
                "thumbnail_key_changed".into(),
                "generation mismatch before decode".into(),
            ));
        }

        let seq = state.job_seq.fetch_add(1, Ordering::Relaxed);
        let job_tmp = state.tmp_root.join(format!("job-{seq}"));
        fs::create_dir_all(&job_tmp).map_err(|e| {
            (
                "thumbnail_decode_failed".into(),
                format!("mkdir tmp failed: {e}"),
            )
        })?;
        let _dir_guard = JobDirGuard(job_tmp.clone());

        let out_jpg = job_tmp.join("out.jpg");
        let out_spec = format!("{}[Q={},strip]", out_jpg.display(), quality);
        let size_arg = format!("{max_px}x{max_px}");
        let ext = Path::new(&req.rel_path)
            .extension()
            .and_then(|s| s.to_str())
            .map(str::to_ascii_lowercase)
            .unwrap_or_default();

        let deadline = tokio::time::Instant::now() + Duration::from_secs(timeout_secs);
        let mut used_fast_strip = false;

        if matches!(ext.as_str(), "tif" | "tiff") {
            let ppm_path = job_tmp.join("sampled.ppm");
            let src_raw = file.as_raw_fd();
            match tiff_strip::linux_reader::try_extract_subsampled_ppm(src_raw, max_px, &ppm_path) {
                Ok(true) => {
                    used_fast_strip = true;
                    let mut vips_cmd = Command::new("vipsthumbnail");
                    vips_cmd
                        .arg(&ppm_path)
                        .arg("-s")
                        .arg(&size_arg)
                        .arg("--export-profile")
                        .arg("srgb")
                        .arg("-o")
                        .arg(&out_spec)
                        .env("TMPDIR", &job_tmp)
                        .env("VIPS_DISC_THRESHOLD", "16m")
                        .stdin(Stdio::null())
                        .stdout(Stdio::null())
                        .stderr(Stdio::null());
                    let mut child = spawn_limited(&mut vips_cmd, None).map_err(|e| {
                        (
                            "thumbnail_decode_failed".into(),
                            format!("spawn vipsthumbnail failed: {e}"),
                        )
                    })?;
                    let status = wait_child_with_abort(&mut child, deadline, peer_rx).await?;
                    if !status.success() {
                        return Err((
                            "thumbnail_decode_failed".into(),
                            format!("vipsthumbnail exited with {:?}", status.code()),
                        ));
                    }
                }
                Ok(false) => {}
                Err(msg) => return Err(("thumbnail_decode_failed".into(), msg)),
            }
        }

        if !used_fast_strip {
            let dup_fd = unsafe { libc::dup(file.as_raw_fd()) };
            if dup_fd < 0 {
                return Err(("thumbnail_decode_failed".into(), "dup failed".into()));
            }
            let _fd_guard = FdGuard(Some(dup_fd));
            let fd_path = format!("/proc/self/fd/{dup_fd}");

            if ext == "pdf" {
                let png_prefix = job_tmp.join("page");
                let mut pdf_cmd = Command::new("pdftoppm");
                pdf_cmd
                    .arg("-png")
                    .arg("-f")
                    .arg("1")
                    .arg("-l")
                    .arg("1")
                    .arg("-singlefile")
                    .arg("-scale-to")
                    .arg("640")
                    .arg(&fd_path)
                    .arg(&png_prefix)
                    .env("TMPDIR", &job_tmp)
                    .stdin(Stdio::null())
                    .stdout(Stdio::null())
                    .stderr(Stdio::null());
                let mut child = spawn_limited(&mut pdf_cmd, Some(dup_fd)).map_err(|e| {
                    (
                        "thumbnail_decode_failed".into(),
                        format!("spawn pdftoppm failed: {e}"),
                    )
                })?;
                let status = wait_child_with_abort(&mut child, deadline, peer_rx).await?;
                if !status.success() {
                    return Err((
                        "thumbnail_decode_failed".into(),
                        format!("pdftoppm exited with {:?}", status.code()),
                    ));
                }

                let page_png = job_tmp.join("page.png");
                let mut vips_cmd = Command::new("vipsthumbnail");
                vips_cmd
                    .arg(&page_png)
                    .arg("-s")
                    .arg(&size_arg)
                    .arg("--export-profile")
                    .arg("srgb")
                    .arg("-o")
                    .arg(&out_spec)
                    .env("TMPDIR", &job_tmp)
                    .env("VIPS_DISC_THRESHOLD", "16m")
                    .stdin(Stdio::null())
                    .stdout(Stdio::null())
                    .stderr(Stdio::null());
                let mut child = spawn_limited(&mut vips_cmd, None).map_err(|e| {
                    (
                        "thumbnail_decode_failed".into(),
                        format!("spawn vipsthumbnail failed: {e}"),
                    )
                })?;
                let status = wait_child_with_abort(&mut child, deadline, peer_rx).await?;
                if !status.success() {
                    return Err((
                        "thumbnail_decode_failed".into(),
                        format!("vipsthumbnail exited with {:?}", status.code()),
                    ));
                }
            } else {
                let mut vips_cmd = Command::new("vipsthumbnail");
                vips_cmd
                    .arg(&fd_path)
                    .arg("-s")
                    .arg(&size_arg)
                    .arg("--export-profile")
                    .arg("srgb")
                    .arg("-o")
                    .arg(&out_spec)
                    .env("TMPDIR", &job_tmp)
                    .env("VIPS_DISC_THRESHOLD", "16m")
                    .stdin(Stdio::null())
                    .stdout(Stdio::null())
                    .stderr(Stdio::null());
                let mut child = spawn_limited(&mut vips_cmd, Some(dup_fd)).map_err(|e| {
                    (
                        "thumbnail_decode_failed".into(),
                        format!("spawn vipsthumbnail failed: {e}"),
                    )
                })?;
                let status = wait_child_with_abort(&mut child, deadline, peer_rx).await?;
                if !status.success() {
                    return Err((
                        "thumbnail_decode_failed".into(),
                        format!("vipsthumbnail exited with {:?}", status.code()),
                    ));
                }
            }
        }

        let jpeg = tokio::fs::read(&out_jpg).await.map_err(|e| {
            (
                "thumbnail_decode_failed".into(),
                format!("read out.jpg failed: {e}"),
            )
        })?;
        if jpeg.is_empty() || jpeg.len() > MAX_JPEG_BYTES {
            return Err((
                "thumbnail_decode_failed".into(),
                format!("invalid jpeg byte length {}", jpeg.len()),
            ));
        }
        let (w, h) = parse_jpeg_dimensions(&jpeg).ok_or_else(|| {
            (
                "thumbnail_decode_failed".to_string(),
                "invalid jpeg structure".into(),
            )
        })?;
        if w == 0 || h == 0 || w > max_px || h > max_px {
            return Err((
                "thumbnail_decode_failed".into(),
                format!("output dimensions {w}x{h} exceed {max_px}"),
            ));
        }

        let gen_after =
            generation_from_file(&file).map_err(|e| ("thumbnail_decode_failed".into(), e))?;
        if gen_after != gen_before {
            return Err((
                "thumbnail_key_changed".into(),
                "source file mutated during decode".into(),
            ));
        }
        Ok(jpeg)
    }

    async fn handle_connection(stream: UnixStream, state: Arc<WorkerState>) {
        let (read_half, mut write_half) = stream.into_split();
        let mut reader = BufReader::new(read_half);
        let mut line = String::new();
        while matches!(reader.read_line(&mut line).await, Ok(n) if n > 0) {
            let trimmed = line.trim();
            if !trimmed.is_empty() {
                match serde_json::from_str::<DecodeRequest>(trimmed) {
                    Ok(req) => {
                        let Ok(_permit) = state.gate.acquire().await else {
                            break;
                        };
                        match process_request(&state, req, &mut reader).await {
                            Ok(jpeg) => {
                                if let Ok(mut hdr) =
                                    serde_json::to_string(&DecodeResponse::ok(jpeg.len()))
                                {
                                    hdr.push('\n');
                                    if write_half.write_all(hdr.as_bytes()).await.is_err()
                                        || write_half.write_all(&jpeg).await.is_err()
                                        || write_half.flush().await.is_err()
                                    {
                                        break;
                                    }
                                }
                            }
                            Err((code, msg)) => {
                                if let Ok(mut hdr) =
                                    serde_json::to_string(&DecodeResponse::err(code, msg))
                                {
                                    hdr.push('\n');
                                    if write_half.write_all(hdr.as_bytes()).await.is_err()
                                        || write_half.flush().await.is_err()
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    Err(e) => {
                        if let Ok(mut hdr) = serde_json::to_string(&DecodeResponse::err(
                            "validation_failed",
                            format!("invalid request json: {e}"),
                        )) {
                            hdr.push('\n');
                            if write_half.write_all(hdr.as_bytes()).await.is_err()
                                || write_half.flush().await.is_err()
                            {
                                break;
                            }
                        }
                    }
                }
            }
            line.clear();
        }
    }

    pub async fn run() -> Result<(), Box<dyn std::error::Error>> {
        let dropzone_dir = PathBuf::from(
            std::env::var("DROPZONE_DIR").unwrap_or_else(|_| "/mnt/volume1/XuatFile".into()),
        );
        let sanxuat_dir = PathBuf::from(
            std::env::var("SANXUAT_DIR").unwrap_or_else(|_| "/mnt/volume1/SanXuat".into()),
        );
        let socket_path = PathBuf::from(
            std::env::var("THUMBS_SOCKET_PATH")
                .unwrap_or_else(|_| "/thumbs/ipc/worker.sock".into()),
        );
        let tmp_root =
            PathBuf::from(std::env::var("THUMBS_TMP_DIR").unwrap_or_else(|_| "/thumbs/tmp".into()));

        clean_dir_contents(&tmp_root);
        let _ = fs::remove_file(&socket_path);
        if let Some(parent) = socket_path.parent() {
            fs::create_dir_all(parent)?;
        }

        let listener = UnixListener::bind(&socket_path)?;
        fs::set_permissions(&socket_path, fs::Permissions::from_mode(0o660))?;
        let state = Arc::new(WorkerState {
            dropzone_dir,
            sanxuat_dir,
            tmp_root,
            gate: Semaphore::new(1),
            job_seq: AtomicU64::new(0),
        });

        loop {
            tokio::select! {
                _ = tokio::signal::ctrl_c() => {
                    let _ = fs::remove_file(&socket_path);
                    break;
                }
                accepted = listener.accept() => {
                    if let Ok((stream, _)) = accepted {
                        let st = Arc::clone(&state);
                        tokio::spawn(async move {
                            handle_connection(stream, st).await;
                        });
                    }
                }
            }
        }
        Ok(())
    }
}

#[cfg(unix)]
#[tokio::main(flavor = "current_thread")]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    unix_runtime::run().await
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rel_path_rejects_traversal_and_backslashes() {
        assert!(validate_rel_path("2026-11/sample.tif").is_ok());
        assert!(validate_rel_path("/abs/sample.tif").is_err());
        assert!(validate_rel_path("../escape.tif").is_err());
        assert!(validate_rel_path("sub\\win.tif").is_err());
        assert!(validate_rel_path("").is_err());
    }

    #[test]
    fn extension_allowlist_matches_spec_only() {
        for ok in [
            "a.tif", "b.TIFF", "c.pdf", "d.jpg", "e.jpeg", "f.png", "g.webp",
        ] {
            assert!(is_supported_thumbnail_extension(ok), "{ok}");
        }
        for bad in ["a.cdr", "b.nc", "c.dxf", "d.skp", "noext"] {
            assert!(!is_supported_thumbnail_extension(bad), "{bad}");
        }
    }

    #[test]
    fn jpeg_sof_parser_extracts_dimensions_and_rejects_corrupt() {
        let valid = [
            0xFF, 0xD8, // SOI
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0xD6, 0x01, 0x40, 0x03, 0x01, // 320x214
            0xFF, 0xD9, // EOI
        ];
        assert_eq!(parse_jpeg_dimensions(&valid), Some((320, 214)));
        assert_eq!(parse_jpeg_dimensions(&valid[..valid.len() - 1]), None);
        assert_eq!(parse_jpeg_dimensions(b"NOT_JPEG"), None);
    }

    #[test]
    fn lane_timeouts_clamp_to_10s_fast_and_60s_background() {
        assert_eq!(effective_timeout_secs(DecodeLane::Fast, None), 10);
        assert_eq!(effective_timeout_secs(DecodeLane::Fast, Some(99)), 10);
        assert_eq!(effective_timeout_secs(DecodeLane::Background, None), 60);
        assert_eq!(effective_timeout_secs(DecodeLane::Background, Some(45)), 45);
        assert_eq!(
            effective_timeout_secs(DecodeLane::Background, Some(120)),
            60
        );
    }
}
