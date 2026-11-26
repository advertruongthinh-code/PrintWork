//! Fast strip-subsampled ClassicTIFF CMYK/CMYK+Alpha reader for large print files (< 4 GiB).
#![cfg_attr(not(target_os = "linux"), allow(dead_code))]

use std::fs::File;
use std::io::Write;
use std::path::Path;

pub const MAX_TIFF_DIMENSION: u32 = 100_000;
pub const MAX_ROWS_PER_STRIP: u32 = 64;

pub fn compute_sampled_dimensions(width: u32, height: u32, max_px: u32) -> Option<(u32, u32)> {
    if width == 0 || height == 0 || width > MAX_TIFF_DIMENSION || height > MAX_TIFF_DIMENSION {
        return None;
    }
    let clamped_max = max_px.clamp(32, 320);
    let largest = width.max(height);
    let out_w = ((u64::from(width) * u64::from(clamped_max) + u64::from(largest) / 2)
        / u64::from(largest))
    .max(1) as u32;
    let out_h = ((u64::from(height) * u64::from(clamped_max) + u64::from(largest) / 2)
        / u64::from(largest))
    .max(1) as u32;
    Some((out_w.min(clamped_max), out_h.min(clamped_max)))
}

pub fn sample_strip_indices(height: u32, rows_per_strip: u32, out_height: u32) -> Vec<(u32, u32)> {
    let mut out = Vec::with_capacity(out_height as usize);
    let rps = rows_per_strip.max(1);
    for out_y in 0..out_height {
        let src_y = ((2 * u64::from(out_y) + 1) * u64::from(height) / (2 * u64::from(out_height)))
            .min(u64::from(height.saturating_sub(1))) as u32;
        let strip_idx = src_y / rps;
        let row_in_strip = src_y % rps;
        out.push((strip_idx, row_in_strip));
    }
    out
}

pub fn is_supported_compression(compression: u16) -> bool {
    matches!(compression, 1 | 5 | 8 | 32773 | 32946)
}

pub fn composite_cmyk_alpha_pixel(c: u8, m: u8, y: u8, k: u8, alpha: Option<u8>) -> [u8; 3] {
    let cf = f32::from(c) / 255.0;
    let mf = f32::from(m) / 255.0;
    let yf = f32::from(y) / 255.0;
    let kf = f32::from(k) / 255.0;
    let r = (1.0 - cf) * (1.0 - kf);
    let g = (1.0 - mf) * (1.0 - kf);
    let b = (1.0 - yf) * (1.0 - kf);
    let (r, g, b) = match alpha {
        Some(a) => {
            let af = f32::from(a) / 255.0;
            (
                r * af + (1.0 - af),
                g * af + (1.0 - af),
                b * af + (1.0 - af),
            )
        }
        None => (r, g, b),
    };
    [
        (r.clamp(0.0, 1.0) * 255.0).round() as u8,
        (g.clamp(0.0, 1.0) * 255.0).round() as u8,
        (b.clamp(0.0, 1.0) * 255.0).round() as u8,
    ]
}

pub fn write_ppm_file(path: &Path, width: u32, height: u32, rgb: &[u8]) -> std::io::Result<()> {
    let mut file = File::create(path)?;
    let header = format!("P6\n{} {}\n255\n", width, height);
    file.write_all(header.as_bytes())?;
    file.write_all(rgb)?;
    file.flush()
}

#[cfg(target_os = "linux")]
pub mod linux_reader {
    use super::*;
    use std::ffi::{CString, c_char, c_int, c_void};
    use std::os::unix::io::RawFd;
    use std::ptr;

    const TIFFTAG_IMAGEWIDTH: u32 = 256;
    const TIFFTAG_IMAGELENGTH: u32 = 257;
    const TIFFTAG_BITSPERSAMPLE: u32 = 258;
    const TIFFTAG_COMPRESSION: u32 = 259;
    const TIFFTAG_PHOTOMETRIC: u32 = 262;
    const TIFFTAG_SAMPLESPERPIXEL: u32 = 277;
    const TIFFTAG_ROWSPERSTRIP: u32 = 278;
    const TIFFTAG_PLANARCONFIG: u32 = 284;
    const TIFFTAG_TILEWIDTH: u32 = 322;

    type TiffOpenFdFn = unsafe extern "C" fn(c_int, *const c_char, *const c_char) -> *mut c_void;
    type TiffCloseFn = unsafe extern "C" fn(*mut c_void);
    type TiffGetFieldU32Fn = unsafe extern "C" fn(*mut c_void, u32, *mut u32) -> c_int;
    type TiffGetFieldU16Fn = unsafe extern "C" fn(*mut c_void, u32, *mut u16) -> c_int;
    type TiffNumberOfStripsFn = unsafe extern "C" fn(*mut c_void) -> u32;
    type TiffRawStripSizeFn = unsafe extern "C" fn(*mut c_void, u32) -> isize;
    type TiffReadEncodedStripFn =
        unsafe extern "C" fn(*mut c_void, u32, *mut c_void, isize) -> isize;

    struct LibTiff {
        dl_handle: *mut c_void,
        fd_open: TiffOpenFdFn,
        close: TiffCloseFn,
        get_u32: TiffGetFieldU32Fn,
        get_u16: TiffGetFieldU16Fn,
        num_strips: TiffNumberOfStripsFn,
        raw_strip_size: TiffRawStripSizeFn,
        read_encoded_strip: TiffReadEncodedStripFn,
    }

    impl Drop for LibTiff {
        fn drop(&mut self) {
            if !self.dl_handle.is_null() {
                unsafe { libc::dlclose(self.dl_handle) };
            }
        }
    }

    unsafe fn load_sym<T>(handle: *mut c_void, name: &[u8]) -> Option<T> {
        let ptr = unsafe { libc::dlsym(handle, name.as_ptr().cast::<c_char>()) };
        if ptr.is_null() {
            None
        } else {
            Some(unsafe { std::mem::transmute_copy(&ptr) })
        }
    }

    impl LibTiff {
        fn load() -> Option<Self> {
            let candidates: [&[u8]; 2] = [b"libtiff.so.6\0", b"libtiff.so\0"];
            let mut handle = ptr::null_mut();
            for cand in candidates {
                let h = unsafe {
                    libc::dlopen(
                        cand.as_ptr().cast::<c_char>(),
                        libc::RTLD_NOW | libc::RTLD_LOCAL,
                    )
                };
                if !h.is_null() {
                    handle = h;
                    break;
                }
            }
            if handle.is_null() {
                return None;
            }
            let Some(fd_open) = (unsafe { load_sym::<TiffOpenFdFn>(handle, b"TIFFFdOpen\0") })
            else {
                unsafe { libc::dlclose(handle) };
                return None;
            };
            let Some(close) = (unsafe { load_sym::<TiffCloseFn>(handle, b"TIFFClose\0") }) else {
                unsafe { libc::dlclose(handle) };
                return None;
            };
            let Some(get_u32) =
                (unsafe { load_sym::<TiffGetFieldU32Fn>(handle, b"TIFFGetField\0") })
            else {
                unsafe { libc::dlclose(handle) };
                return None;
            };
            let Some(get_u16) =
                (unsafe { load_sym::<TiffGetFieldU16Fn>(handle, b"TIFFGetField\0") })
            else {
                unsafe { libc::dlclose(handle) };
                return None;
            };
            let Some(num_strips) =
                (unsafe { load_sym::<TiffNumberOfStripsFn>(handle, b"TIFFNumberOfStrips\0") })
            else {
                unsafe { libc::dlclose(handle) };
                return None;
            };
            let Some(raw_strip_size) =
                (unsafe { load_sym::<TiffRawStripSizeFn>(handle, b"TIFFRawStripSize\0") })
            else {
                unsafe { libc::dlclose(handle) };
                return None;
            };
            let Some(read_encoded_strip) =
                (unsafe { load_sym::<TiffReadEncodedStripFn>(handle, b"TIFFReadEncodedStrip\0") })
            else {
                unsafe { libc::dlclose(handle) };
                return None;
            };
            Some(Self {
                dl_handle: handle,
                fd_open,
                close,
                get_u32,
                get_u16,
                num_strips,
                raw_strip_size,
                read_encoded_strip,
            })
        }
    }

    struct TiffGuard<'a> {
        lib: &'a LibTiff,
        handle: *mut c_void,
    }

    impl Drop for TiffGuard<'_> {
        fn drop(&mut self) {
            if !self.handle.is_null() {
                unsafe { (self.lib.close)(self.handle) };
            }
        }
    }

    /// Attempts fast strip-subsampled decoding into `out_ppm`.
    /// Returns `Ok(true)` if handled cleanly, `Ok(false)` if file is not eligible for fast strip path.
    pub fn try_extract_subsampled_ppm(
        src_fd: RawFd,
        max_px: u32,
        out_ppm: &Path,
    ) -> Result<bool, String> {
        let dup_fd = unsafe { libc::dup(src_fd) };
        if dup_fd < 0 {
            return Ok(false);
        }
        unsafe {
            let _ = libc::lseek(dup_fd, 0, libc::SEEK_SET);
            let _ = libc::posix_fadvise(dup_fd, 0, 0, libc::POSIX_FADV_RANDOM);
        }
        let Some(lib) = LibTiff::load() else {
            unsafe { libc::close(dup_fd) };
            return Ok(false);
        };
        let Ok(name) = CString::new("printwork.tif") else {
            unsafe { libc::close(dup_fd) };
            return Ok(false);
        };
        let Ok(mode) = CString::new("rmc") else {
            unsafe { libc::close(dup_fd) };
            return Ok(false);
        };
        let handle = unsafe { (lib.fd_open)(dup_fd, name.as_ptr(), mode.as_ptr()) };
        if handle.is_null() {
            unsafe { libc::close(dup_fd) };
            return Ok(false);
        }
        let guard = TiffGuard { lib: &lib, handle };

        let mut tile_w = 0u32;
        if unsafe { (lib.get_u32)(guard.handle, TIFFTAG_TILEWIDTH, &mut tile_w) } != 0 {
            return Ok(false);
        }
        let (mut width, mut height, mut rps) = (0u32, 0u32, 0u32);
        let (mut bps, mut comp, mut photo, mut spp, mut planar) = (0u16, 0u16, 0u16, 0u16, 0u16);
        if unsafe { (lib.get_u32)(guard.handle, TIFFTAG_IMAGEWIDTH, &mut width) } == 0
            || unsafe { (lib.get_u32)(guard.handle, TIFFTAG_IMAGELENGTH, &mut height) } == 0
            || unsafe { (lib.get_u16)(guard.handle, TIFFTAG_BITSPERSAMPLE, &mut bps) } == 0
            || unsafe { (lib.get_u16)(guard.handle, TIFFTAG_COMPRESSION, &mut comp) } == 0
            || unsafe { (lib.get_u16)(guard.handle, TIFFTAG_PHOTOMETRIC, &mut photo) } == 0
            || unsafe { (lib.get_u16)(guard.handle, TIFFTAG_SAMPLESPERPIXEL, &mut spp) } == 0
            || unsafe { (lib.get_u32)(guard.handle, TIFFTAG_ROWSPERSTRIP, &mut rps) } == 0
            || unsafe { (lib.get_u16)(guard.handle, TIFFTAG_PLANARCONFIG, &mut planar) } == 0
        {
            return Ok(false);
        }

        if bps != 8
            || photo != 5
            || !(4..=5).contains(&spp)
            || planar != 1
            || !is_supported_compression(comp)
            || rps == 0
            || rps > MAX_ROWS_PER_STRIP
        {
            return Ok(false);
        }

        let Some((out_w, out_h)) = compute_sampled_dimensions(width, height, max_px) else {
            return Ok(false);
        };
        let total_strips = unsafe { (lib.num_strips)(guard.handle) };
        let expected_strips = height.div_ceil(rps);
        if total_strips < expected_strips {
            return Ok(false);
        }

        let row_bytes = usize::try_from(width)
            .ok()
            .and_then(|w| w.checked_mul(usize::from(spp)))
            .ok_or_else(|| "row byte overflow".to_string())?;
        let strip_buf_bytes = row_bytes
            .checked_mul(usize::try_from(rps).unwrap_or(1))
            .ok_or_else(|| "strip byte overflow".to_string())?;
        if strip_buf_bytes > 32 * 1024 * 1024 {
            return Ok(false);
        }

        let samples = sample_strip_indices(height, rps, out_h);
        let cols: Vec<usize> = (0..out_w)
            .map(|ox| {
                ((2 * u64::from(ox) + 1) * u64::from(width) / (2 * u64::from(out_w))) as usize
            })
            .collect();

        let mut strip_buf = vec![0u8; strip_buf_bytes];
        let mut rgb = Vec::with_capacity((out_w as usize) * (out_h as usize) * 3);
        let mut last_strip: Option<u32> = None;

        for (strip_idx, row_in_strip) in samples {
            if last_strip != Some(strip_idx) {
                let raw_sz = unsafe { (lib.raw_strip_size)(guard.handle, strip_idx) };
                if raw_sz <= 0 || raw_sz > (strip_buf_bytes as isize) * 2 + 65536 {
                    return Err(format!("unexpected TIFF strip size {}", raw_sz));
                }
                let decoded = unsafe {
                    (lib.read_encoded_strip)(
                        guard.handle,
                        strip_idx,
                        strip_buf.as_mut_ptr().cast::<c_void>(),
                        strip_buf_bytes as isize,
                    )
                };
                if decoded <= 0 {
                    return Err(format!(
                        "TIFFReadEncodedStrip failed on strip {}",
                        strip_idx
                    ));
                }
                last_strip = Some(strip_idx);
            }
            let row_offset = (row_in_strip as usize) * row_bytes;
            if row_offset + row_bytes > strip_buf.len() {
                return Err("strip row out of bounds".into());
            }
            for &col in &cols {
                let px_off = row_offset + col * usize::from(spp);
                let alpha = if spp == 5 {
                    Some(strip_buf[px_off + 4])
                } else {
                    None
                };
                let [r, g, b] = composite_cmyk_alpha_pixel(
                    strip_buf[px_off],
                    strip_buf[px_off + 1],
                    strip_buf[px_off + 2],
                    strip_buf[px_off + 3],
                    alpha,
                );
                rgb.push(r);
                rgb.push(g);
                rgb.push(b);
            }
        }

        write_ppm_file(out_ppm, out_w, out_h, &rgb)
            .map_err(|e| format!("failed to write sampled PPM: {e}"))?;
        Ok(true)
    }
}

#[cfg(not(target_os = "linux"))]
pub mod linux_reader {
    #[cfg(unix)]
    use std::os::unix::io::RawFd;
    use std::path::Path;
    #[cfg(not(unix))]
    pub type RawFd = i32;

    pub fn try_extract_subsampled_ppm(
        _src_fd: RawFd,
        _max_px: u32,
        _out_ppm: &Path,
    ) -> Result<bool, String> {
        Ok(false)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sampled_dimensions_scale_proportionally_within_320() {
        assert_eq!(
            compute_sampled_dimensions(24_576, 21_884, 320),
            Some((320, 285))
        );
        assert_eq!(
            compute_sampled_dimensions(29_536, 2_481, 320),
            Some((320, 27))
        );
        assert_eq!(compute_sampled_dimensions(0, 100, 320), None);
        assert_eq!(compute_sampled_dimensions(100_001, 100, 320), None);
    }

    #[test]
    fn strip_indices_span_image_height_for_single_and_multi_row_strips() {
        let single = sample_strip_indices(1000, 1, 10);
        assert_eq!(single.len(), 10);
        assert_eq!(single[0], (50, 0));
        assert_eq!(single[9], (950, 0));

        let multi = sample_strip_indices(1024, 64, 8);
        assert_eq!(multi[0], (1, 0)); // row 64 => strip 1, row 0
        assert_eq!(multi[7], (15, 0)); // row 960 => strip 15, row 0
    }

    #[test]
    fn cmyk_alpha_compositing_blends_over_white() {
        assert_eq!(
            composite_cmyk_alpha_pixel(0, 0, 0, 0, Some(0)),
            [255, 255, 255]
        );
        assert_eq!(
            composite_cmyk_alpha_pixel(0, 0, 0, 255, Some(255)),
            [0, 0, 0]
        );
        assert_eq!(
            composite_cmyk_alpha_pixel(0, 0, 0, 255, Some(0)),
            [255, 255, 255]
        );
        assert_eq!(
            composite_cmyk_alpha_pixel(255, 0, 0, 0, None),
            [0, 255, 255]
        );
    }
}
