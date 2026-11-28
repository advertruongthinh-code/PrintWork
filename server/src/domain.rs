//! Domain types, measurement invariants, role mapping, path rules, and SemVer.

use std::fmt;

use chrono::{Datelike, NaiveDate, TimeZone, Utc};
use serde::{Deserialize, Serialize};
use unicode_normalization::UnicodeNormalization;

use crate::error::{AppError, ErrorCode};

pub const MAX_WIDTH_MM: u32 = 100_000;
pub const MAX_HEIGHT_MM: u32 = 1_000_000;
pub const MAX_PRINTWORK_REL_PATH_UTF16: usize = 160;
pub const MAX_WORKSHOP_UNC_LEN_UTF16: usize = 260;
pub const WORKSHOP_UNC_PREFIX: &str = r"\\192.168.1.10\SanXuat\";
pub const VN_OFFSET_SECS: i64 = 7 * 3600;
pub const ALLOWED_PRINT_EXTENSIONS: [&str; 6] = ["tif", "tiff", "jpg", "jpeg", "png", "pdf"];

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub struct Mm(u32);

impl Mm {
    pub fn width(value: u32) -> Result<Self, AppError> {
        if value == 0 || value > MAX_WIDTH_MM {
            return Err(AppError::validation(format!(
                "width_mm must be within 1..={MAX_WIDTH_MM}"
            )));
        }
        Ok(Self(value))
    }

    pub fn height(value: u32) -> Result<Self, AppError> {
        if value == 0 || value > MAX_HEIGHT_MM {
            return Err(AppError::validation(format!(
                "height_mm must be within 1..={MAX_HEIGHT_MM}"
            )));
        }
        Ok(Self(value))
    }

    pub fn printer_max_width(value: u32) -> Result<Self, AppError> {
        Self::width(value)
    }

    pub const fn get(self) -> u32 {
        self.0
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub struct Quantity(u32);

impl Quantity {
    pub fn new(value: u32) -> Result<Self, AppError> {
        if value == 0 {
            return Err(AppError::validation("quantity must be at least 1"));
        }
        Ok(Self(value))
    }

    pub const fn get(self) -> u32 {
        self.0
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub struct AreaMm2(i64);

impl AreaMm2 {
    pub fn compute(width: Mm, height: Mm, quantity: Quantity) -> Result<Self, AppError> {
        let product =
            u128::from(width.get()) * u128::from(height.get()) * u128::from(quantity.get());
        let signed = i64::try_from(product)
            .map_err(|_| AppError::validation("area_mm2 overflows signed 64-bit integer"))?;
        if signed <= 0 {
            return Err(AppError::validation("area_mm2 must be positive"));
        }
        Ok(Self(signed))
    }

    pub fn from_stored(value: i64) -> Result<Self, AppError> {
        if value <= 0 {
            return Err(AppError::new(
                ErrorCode::ValidationFailed,
                "stored area_mm2 must be positive",
            ));
        }
        Ok(Self(value))
    }

    pub const fn get(self) -> i64 {
        self.0
    }

    pub fn to_m2(self) -> f64 {
        self.0 as f64 / 1_000_000.0
    }
}

pub fn check_roll_width(width: Mm, height: Mm, max_roll_width: Mm) -> Result<(), AppError> {
    let min_side = width.get().min(height.get());
    if min_side > max_roll_width.get() {
        return Err(AppError::new(
            ErrorCode::RollWidthExceeded,
            format!(
                "minimum side {min_side} mm exceeds printer roll width {} mm",
                max_roll_width.get()
            ),
        ));
    }
    Ok(())
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RoleCode {
    Manager,
    Coordinator,
    Operator,
}

impl RoleCode {
    pub const ALL: [Self; 3] = [Self::Manager, Self::Coordinator, Self::Operator];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Manager => "manager",
            Self::Coordinator => "coordinator",
            Self::Operator => "operator",
        }
    }

    pub fn parse(s: &str) -> Result<Self, AppError> {
        match s {
            "manager" => Ok(Self::Manager),
            "coordinator" => Ok(Self::Coordinator),
            "operator" => Ok(Self::Operator),
            _ => Err(AppError::validation(format!("invalid role_code: {s}"))),
        }
    }

    pub const fn session_ttl_ms(self) -> i64 {
        match self {
            Self::Manager | Self::Coordinator => 8 * 3600 * 1000,
            Self::Operator => 12 * 3600 * 1000,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum NetworkZone {
    OfficeLan,
    WorkshopLan,
    ExternalInternet,
}

impl NetworkZone {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::OfficeLan => "office_lan",
            Self::WorkshopLan => "workshop_lan",
            Self::ExternalInternet => "external_internet",
        }
    }

    pub const fn display_vi(self) -> &'static str {
        match self {
            Self::OfficeLan => "V\u{0103}n ph\u{00f2}ng",
            Self::WorkshopLan => "X\u{01b0}\u{1edf}ng",
            Self::ExternalInternet => "Internet ngo\u{00e0}i",
        }
    }

    pub fn parse(s: &str) -> Result<Self, AppError> {
        match s {
            "office_lan" => Ok(Self::OfficeLan),
            "workshop_lan" => Ok(Self::WorkshopLan),
            "external_internet" => Ok(Self::ExternalInternet),
            _ => Err(AppError::validation(format!("invalid network_zone: {s}"))),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct MutationOrigin {
    pub session_id: i64,
    pub zone: NetworkZone,
}

impl MutationOrigin {
    pub const fn new(session_id: i64, zone: NetworkZone) -> Self {
        Self { session_id, zone }
    }

    pub const fn for_test(zone: NetworkZone) -> Self {
        Self {
            session_id: 0,
            zone,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ActorScope {
    Manager(String),
    Coordinator(String),
    Operator(String),
}

impl ActorScope {
    pub fn from_role_and_username(role: RoleCode, username: impl Into<String>) -> Self {
        let user = username.into();
        match role {
            RoleCode::Manager => Self::Manager(user),
            RoleCode::Coordinator => Self::Coordinator(user),
            RoleCode::Operator => Self::Operator(user),
        }
    }

    pub const fn role_code(&self) -> RoleCode {
        match self {
            Self::Manager(_) => RoleCode::Manager,
            Self::Coordinator(_) => RoleCode::Coordinator,
            Self::Operator(_) => RoleCode::Operator,
        }
    }

    pub fn username(&self) -> &str {
        match self {
            Self::Manager(u) | Self::Coordinator(u) | Self::Operator(u) => u,
        }
    }

    pub const fn is_office(&self) -> bool {
        matches!(self, Self::Manager(_) | Self::Coordinator(_))
    }

    pub const fn is_manager(&self) -> bool {
        matches!(self, Self::Manager(_))
    }
}

pub fn role_for_dn(dn: &str) -> Option<RoleCode> {
    let first_ou = split_dn_components(dn).into_iter().find_map(|comp| {
        let trimmed = comp.trim();
        let rest = if trimmed.len() >= 3 && trimmed[..3].eq_ignore_ascii_case("OU=") {
            &trimmed[3..]
        } else {
            return None;
        };
        Some(unescape_dn_value(rest))
    })?;

    match first_ou.as_str() {
        "Administration Dept." => Some(RoleCode::Manager),
        "Office Dept." => Some(RoleCode::Coordinator),
        "Production Dept." => Some(RoleCode::Operator),
        _ => None,
    }
}

fn split_dn_components(dn: &str) -> Vec<String> {
    let mut parts = Vec::new();
    let mut cur = String::new();
    let mut escaped = false;
    for ch in dn.chars() {
        if escaped {
            cur.push('\\');
            cur.push(ch);
            escaped = false;
        } else if ch == '\\' {
            escaped = true;
        } else if ch == ',' {
            parts.push(std::mem::take(&mut cur));
        } else {
            cur.push(ch);
        }
    }
    if escaped {
        cur.push('\\');
    }
    if !cur.is_empty() {
        parts.push(cur);
    }
    parts
}

fn unescape_dn_value(raw: &str) -> String {
    let mut out = String::with_capacity(raw.len());
    let mut chars = raw.trim().chars();
    while let Some(ch) = chars.next() {
        if ch == '\\' {
            if let Some(next) = chars.next() {
                out.push(next);
            }
        } else {
            out.push(ch);
        }
    }
    out
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum OrderStatus {
    Pending,
    Done,
    Cancelled,
}

impl OrderStatus {
    pub const ALL: [Self; 3] = [Self::Pending, Self::Done, Self::Cancelled];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Pending => "pending",
            Self::Done => "done",
            Self::Cancelled => "cancelled",
        }
    }

    pub fn parse(s: &str) -> Result<Self, AppError> {
        match s {
            "pending" => Ok(Self::Pending),
            "done" => Ok(Self::Done),
            "cancelled" => Ok(Self::Cancelled),
            _ => Err(AppError::validation(format!("invalid status: {s}"))),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PathSourceType {
    Dropzone,
    Manual,
}

impl PathSourceType {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Dropzone => "dropzone",
            Self::Manual => "manual",
        }
    }

    pub fn parse(s: &str) -> Result<Self, AppError> {
        match s {
            "dropzone" => Ok(Self::Dropzone),
            "manual" => Ok(Self::Manual),
            _ => Err(AppError::validation(format!(
                "invalid path_source_type: {s}"
            ))),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DimUnit {
    Mm,
    Cm,
    M,
}

impl DimUnit {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Mm => "mm",
            Self::Cm => "cm",
            Self::M => "m",
        }
    }

    pub fn parse(s: &str) -> Result<Self, AppError> {
        match s {
            "mm" => Ok(Self::Mm),
            "cm" => Ok(Self::Cm),
            "m" => Ok(Self::M),
            _ => Err(AppError::validation(format!("invalid dim_unit: {s}"))),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum AreaUnit {
    Mm2,
    Cm2,
    M2,
}

impl AreaUnit {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Mm2 => "mm2",
            Self::Cm2 => "cm2",
            Self::M2 => "m2",
        }
    }

    pub fn parse(s: &str) -> Result<Self, AppError> {
        match s {
            "mm2" => Ok(Self::Mm2),
            "cm2" => Ok(Self::Cm2),
            "m2" => Ok(Self::M2),
            _ => Err(AppError::validation(format!("invalid area_unit: {s}"))),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum NasState {
    InDropzone,
    Syncing,
    Ready,
    CleanedOrMissing,
    ProbeUnavailable,
}

impl NasState {
    pub const ALL: [Self; 5] = [
        Self::InDropzone,
        Self::Syncing,
        Self::Ready,
        Self::CleanedOrMissing,
        Self::ProbeUnavailable,
    ];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::InDropzone => "in_dropzone",
            Self::Syncing => "syncing",
            Self::Ready => "ready",
            Self::CleanedOrMissing => "cleaned_or_missing",
            Self::ProbeUnavailable => "probe_unavailable",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ReasonCode {
    ManagerOverride,
    CustomerFileUpdated,
    PrintDefectReprint,
    PrinterMaintenanceSwitch,
    PrinterLoadBalance,
    CustomerCancelled,
    DuplicateOrder,
    DataEntryCorrection,
    LateCompletionCover,
    Custom,
}

impl ReasonCode {
    pub const ALL: [Self; 10] = [
        Self::ManagerOverride,
        Self::CustomerFileUpdated,
        Self::PrintDefectReprint,
        Self::PrinterMaintenanceSwitch,
        Self::PrinterLoadBalance,
        Self::CustomerCancelled,
        Self::DuplicateOrder,
        Self::DataEntryCorrection,
        Self::LateCompletionCover,
        Self::Custom,
    ];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::ManagerOverride => "manager_override",
            Self::CustomerFileUpdated => "customer_file_updated",
            Self::PrintDefectReprint => "print_defect_reprint",
            Self::PrinterMaintenanceSwitch => "printer_maintenance_switch",
            Self::PrinterLoadBalance => "printer_load_balance",
            Self::CustomerCancelled => "customer_cancelled",
            Self::DuplicateOrder => "duplicate_order",
            Self::DataEntryCorrection => "data_entry_correction",
            Self::LateCompletionCover => "late_completion_cover",
            Self::Custom => "custom",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum EventType {
    DraftCreated,
    DraftDuplicated,
    Published,
    FileReplaced,
    PrinterChanged,
    Edited,
    Completed,
    Reopened,
    Cancelled,
    SoftDeleted,
    OfflineCompleteConflict,
}

impl EventType {
    pub const ALL: [Self; 11] = [
        Self::DraftCreated,
        Self::DraftDuplicated,
        Self::Published,
        Self::FileReplaced,
        Self::PrinterChanged,
        Self::Edited,
        Self::Completed,
        Self::Reopened,
        Self::Cancelled,
        Self::SoftDeleted,
        Self::OfflineCompleteConflict,
    ];

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::DraftCreated => "draft_created",
            Self::DraftDuplicated => "draft_duplicated",
            Self::Published => "published",
            Self::FileReplaced => "file_replaced",
            Self::PrinterChanged => "printer_changed",
            Self::Edited => "edited",
            Self::Completed => "completed",
            Self::Reopened => "reopened",
            Self::Cancelled => "cancelled",
            Self::SoftDeleted => "soft_deleted",
            Self::OfflineCompleteConflict => "offline_complete_conflict",
        }
    }
}

pub fn validate_reason(
    role: RoleCode,
    required_for_non_manager: bool,
    reason_code: Option<ReasonCode>,
    reason_text: Option<String>,
) -> Result<(Option<ReasonCode>, Option<String>), AppError> {
    let cleaned_text = reason_text
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty());

    match reason_code {
        Some(ReasonCode::Custom) => {
            let Some(text) = cleaned_text else {
                return Err(AppError::validation(
                    "reason_text is required when reason_code is custom",
                ));
            };
            Ok((Some(ReasonCode::Custom), Some(text)))
        }
        Some(code) => Ok((Some(code), cleaned_text)),
        None => {
            if !required_for_non_manager {
                return Ok((None, cleaned_text));
            }
            if role == RoleCode::Manager {
                return Ok((Some(ReasonCode::ManagerOverride), cleaned_text));
            }
            Err(AppError::validation("reason_code is required"))
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RelativeSanXuatPath(String);

impl RelativeSanXuatPath {
    pub fn parse_manual(raw: &str) -> Result<Self, AppError> {
        let normalized = normalize_and_validate_rel_path(raw, 2, 6, true)?;
        let unc_utf16 = WORKSHOP_UNC_PREFIX.encode_utf16().count()
            + normalized.replace('/', "\\").encode_utf16().count();
        if unc_utf16 >= MAX_WORKSHOP_UNC_LEN_UTF16 {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "manual path exceeds Windows UNC MAX_PATH limit",
            ));
        }
        Ok(Self(normalized))
    }

    pub fn parse_dropzone(raw: &str) -> Result<Self, AppError> {
        let normalized = normalize_and_validate_rel_path(raw, 1, 10, true)?;
        Ok(Self(normalized))
    }

    pub fn as_str(&self) -> &str {
        &self.0
    }

    pub fn file_name(&self) -> &str {
        self.0.rsplit('/').next().unwrap_or(&self.0)
    }
}

impl fmt::Display for RelativeSanXuatPath {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

fn normalize_and_validate_rel_path(
    raw: &str,
    min_segments: usize,
    max_segments: usize,
    require_print_ext: bool,
) -> Result<String, AppError> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "path cannot be empty",
        ));
    }
    if trimmed.chars().any(|c| (c as u32) < 0x20) {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "path contains control characters",
        ));
    }
    let normalized: String = trimmed.nfc().collect();
    let unified = normalized.replace('\\', "/");
    if unified.starts_with('/') || unified.ends_with('/') {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "path must be relative without leading or trailing slash",
        ));
    }
    if unified.chars().count() >= 2 && unified.chars().nth(1) == Some(':') {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "drive letter prefix is not allowed",
        ));
    }
    let segments: Vec<&str> = unified.split('/').collect();
    if segments.len() < min_segments || segments.len() > max_segments {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            format!("path must have {min_segments}..={max_segments} segments"),
        ));
    }
    for seg in &segments {
        if seg.is_empty() || *seg == "." || *seg == ".." {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "invalid path segment",
            ));
        }
        if is_forbidden_system_segment(seg) {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "forbidden system or temporary path segment",
            ));
        }
        if seg
            .chars()
            .any(|c| matches!(c, ':' | '*' | '?' | '"' | '<' | '>' | '|'))
        {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "path contains forbidden Windows characters",
            ));
        }
    }
    if require_print_ext {
        let last = segments.last().copied().unwrap_or("");
        let ext = last.rsplit_once('.').map(|(_, e)| e.to_ascii_lowercase());
        let Some(ext) = ext else {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "file must have a supported extension",
            ));
        };
        if !ALLOWED_PRINT_EXTENSIONS.contains(&ext.as_str()) {
            return Err(AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                format!("unsupported print file extension: .{ext}"),
            ));
        }
    }
    Ok(segments.join("/"))
}

pub fn is_forbidden_system_segment(seg: &str) -> bool {
    let lower = seg.to_ascii_lowercase();
    seg.starts_with('.')
        || lower.starts_with("~$")
        || lower.starts_with("._")
        || lower.ends_with(".tmp")
        || lower.ends_with(".part")
        || matches!(
            lower.as_str(),
            "#recycle"
                | "@eadir"
                | "$recycle.bin"
                | "system volume information"
                | "thumbs.db"
                | "desktop.ini"
        )
}

pub fn is_supported_print_filename(name: &str) -> bool {
    let Some((_, ext)) = name.rsplit_once('.') else {
        return false;
    };
    let lower = ext.to_ascii_lowercase();
    ALLOWED_PRINT_EXTENSIONS.contains(&lower.as_str())
}

pub fn build_safe_rel_path(
    date_vn: &str,
    order_code: &str,
    version_no: i32,
    original_filename: &str,
) -> Result<String, AppError> {
    if !is_valid_yyyy_mm_dd(date_vn) {
        return Err(AppError::validation("date_vn must be valid YYYY-MM-DD"));
    }
    if version_no < 1 {
        return Err(AppError::validation("version_no must be >= 1"));
    }
    let nfc_name: String = original_filename.trim().nfc().collect();
    let basename = nfc_name
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or(&nfc_name)
        .trim();
    let (raw_stem, raw_ext) = basename
        .rsplit_once('.')
        .ok_or_else(|| AppError::new(ErrorCode::FileTooLongOrInvalid, "missing file extension"))?;
    let ext = raw_ext.to_ascii_lowercase();
    if !ALLOWED_PRINT_EXTENSIONS.contains(&ext.as_str()) {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            format!("unsupported print file extension: .{ext}"),
        ));
    }

    let mut sanitized_stem: String = raw_stem
        .chars()
        .map(|c| {
            if (c as u32) < 0x20
                || matches!(c, '\\' | '/' | ':' | '*' | '?' | '"' | '<' | '>' | '|')
            {
                '_'
            } else {
                c
            }
        })
        .collect();
    while sanitized_stem.ends_with(['.', ' ']) {
        sanitized_stem.pop();
    }
    if sanitized_stem.is_empty() {
        sanitized_stem = "file".to_string();
    }
    if is_windows_reserved_name(&sanitized_stem) {
        sanitized_stem.insert(0, '_');
    }

    let prefix = format!("{date_vn}/{order_code}_v{version_no}_");
    let suffix = format!(".{ext}");
    let sanxuat_prefix_utf16 = "SanXuat/".encode_utf16().count();
    let fixed_utf16 =
        sanxuat_prefix_utf16 + prefix.encode_utf16().count() + suffix.encode_utf16().count();
    let budget = MAX_PRINTWORK_REL_PATH_UTF16
        .checked_sub(fixed_utf16)
        .filter(|&b| b >= 1)
        .ok_or_else(|| {
            AppError::new(
                ErrorCode::FileTooLongOrInvalid,
                "order prefix exceeds relative path budget",
            )
        })?;

    let mut clipped_stem = truncate_by_utf16_units(&sanitized_stem, budget);
    while clipped_stem.ends_with(['.', ' ']) {
        clipped_stem.pop();
    }
    if clipped_stem.is_empty() {
        clipped_stem = "f".to_string();
    }
    if is_windows_reserved_name(&clipped_stem) {
        let with_underscore = format!("_{clipped_stem}");
        clipped_stem = truncate_by_utf16_units(&with_underscore, budget);
    }

    let rel = format!("{prefix}{clipped_stem}{suffix}");
    if sanxuat_prefix_utf16 + rel.encode_utf16().count() > MAX_PRINTWORK_REL_PATH_UTF16 {
        return Err(AppError::new(
            ErrorCode::FileTooLongOrInvalid,
            "generated path exceeds 160 UTF-16 code units",
        ));
    }
    Ok(rel)
}

fn truncate_by_utf16_units(s: &str, max_units: usize) -> String {
    let mut out = String::new();
    let mut used = 0;
    for ch in s.chars() {
        let w = ch.len_utf16();
        if used + w > max_units {
            break;
        }
        out.push(ch);
        used += w;
    }
    out
}

fn is_windows_reserved_name(stem: &str) -> bool {
    let upper = stem.to_ascii_uppercase();
    matches!(
        upper.as_str(),
        "CON"
            | "PRN"
            | "AUX"
            | "NUL"
            | "COM1"
            | "COM2"
            | "COM3"
            | "COM4"
            | "COM5"
            | "COM6"
            | "COM7"
            | "COM8"
            | "COM9"
            | "LPT1"
            | "LPT2"
            | "LPT3"
            | "LPT4"
            | "LPT5"
            | "LPT6"
            | "LPT7"
            | "LPT8"
            | "LPT9"
    )
}

pub fn is_valid_yyyy_mm_dd(s: &str) -> bool {
    NaiveDate::parse_from_str(s, "%Y-%m-%d").is_ok()
}

pub fn is_valid_yyyy_mm(s: &str) -> bool {
    if s.len() != 7 || s.as_bytes()[4] != b'-' {
        return false;
    }
    NaiveDate::parse_from_str(&format!("{s}-01"), "%Y-%m-%d").is_ok()
}

pub fn now_ms() -> i64 {
    Utc::now().timestamp_millis()
}

pub fn vn_date_from_ms(epoch_ms: i64) -> String {
    let vn_secs = epoch_ms.div_euclid(1000) + VN_OFFSET_SECS;
    match Utc.timestamp_opt(vn_secs, 0).single() {
        Some(dt) => dt.format("%Y-%m-%d").to_string(),
        None => "1970-01-01".to_string(),
    }
}

pub fn vn_year_month_from_ms(epoch_ms: i64) -> String {
    let vn_secs = epoch_ms.div_euclid(1000) + VN_OFFSET_SECS;
    match Utc.timestamp_opt(vn_secs, 0).single() {
        Some(dt) => dt.format("%Y-%m").to_string(),
        None => "1970-01".to_string(),
    }
}

pub fn vn_year_from_ms(epoch_ms: i64) -> i32 {
    let vn_secs = epoch_ms.div_euclid(1000) + VN_OFFSET_SECS;
    match Utc.timestamp_opt(vn_secs, 0).single() {
        Some(dt) => dt.year(),
        None => 1970,
    }
}

pub fn vn_month_bounds_ms(year_month: &str) -> Result<(i64, i64), AppError> {
    if !is_valid_yyyy_mm(year_month) {
        return Err(AppError::validation("year_month must be YYYY-MM"));
    }
    let start_date = NaiveDate::parse_from_str(&format!("{year_month}-01"), "%Y-%m-%d")
        .map_err(|_| AppError::validation("invalid year_month"))?;
    let (next_y, next_m) = if start_date.month() == 12 {
        (start_date.year() + 1, 1)
    } else {
        (start_date.year(), start_date.month() + 1)
    };
    let end_date = NaiveDate::from_ymd_opt(next_y, next_m, 1)
        .ok_or_else(|| AppError::validation("invalid month boundary"))?;

    let start_naive = start_date
        .and_hms_opt(0, 0, 0)
        .ok_or_else(|| AppError::validation("invalid start midnight"))?;
    let end_naive = end_date
        .and_hms_opt(0, 0, 0)
        .ok_or_else(|| AppError::validation("invalid end midnight"))?;

    let start_ms = (start_naive.and_utc().timestamp() - VN_OFFSET_SECS) * 1000;
    let end_ms = (end_naive.and_utc().timestamp() - VN_OFFSET_SECS) * 1000;
    Ok((start_ms, end_ms))
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SemVer {
    pub major: u64,
    pub minor: u64,
    pub patch: u64,
    pub rc: Option<u64>,
}

impl SemVer {
    pub fn parse(raw: &str) -> Result<Self, AppError> {
        let trimmed = raw.trim();
        let (core, rc) = match trimmed.split_once('-') {
            Some((c, pre)) => {
                let rc_num = pre.strip_prefix("rc.").ok_or_else(|| {
                    AppError::validation(format!("invalid prerelease tag in SemVer: {trimmed}"))
                })?;
                let n: u64 = rc_num.parse().map_err(|_| {
                    AppError::validation(format!("invalid rc number in SemVer: {trimmed}"))
                })?;
                (c, Some(n))
            }
            None => (trimmed, None),
        };
        let mut nums = core.split('.');
        let major: u64 = nums
            .next()
            .and_then(|s| s.parse().ok())
            .ok_or_else(|| AppError::validation(format!("invalid SemVer major: {trimmed}")))?;
        let minor: u64 = nums
            .next()
            .and_then(|s| s.parse().ok())
            .ok_or_else(|| AppError::validation(format!("invalid SemVer minor: {trimmed}")))?;
        let patch: u64 = nums
            .next()
            .and_then(|s| s.parse().ok())
            .ok_or_else(|| AppError::validation(format!("invalid SemVer patch: {trimmed}")))?;
        if nums.next().is_some() {
            return Err(AppError::validation(format!("invalid SemVer: {trimmed}")));
        }
        Ok(Self {
            major,
            minor,
            patch,
            rc,
        })
    }
}

impl Ord for SemVer {
    fn cmp(&self, other: &Self) -> std::cmp::Ordering {
        (self.major, self.minor, self.patch)
            .cmp(&(other.major, other.minor, other.patch))
            .then_with(|| match (self.rc, other.rc) {
                (None, None) => std::cmp::Ordering::Equal,
                (Some(_), None) => std::cmp::Ordering::Less,
                (None, Some(_)) => std::cmp::Ordering::Greater,
                (Some(a), Some(b)) => a.cmp(&b),
            })
    }
}

impl PartialOrd for SemVer {
    fn partial_cmp(&self, other: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(other))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn dimensions_and_area_overflow_are_enforced() {
        assert!(Mm::width(0).is_err());
        assert!(Mm::width(MAX_WIDTH_MM).is_ok());
        assert!(Mm::width(MAX_WIDTH_MM + 1).is_err());
        assert!(Mm::height(MAX_HEIGHT_MM).is_ok());
        assert!(Mm::height(MAX_HEIGHT_MM + 1).is_err());

        let Ok(w) = Mm::width(100_000) else {
            panic!("valid width failed");
        };
        let Ok(h) = Mm::height(1_000_000) else {
            panic!("valid height failed");
        };
        let Ok(q_big) = Quantity::new(100_000_000) else {
            panic!("valid qty failed");
        };
        assert!(AreaMm2::compute(w, h, q_big).is_err());

        let Ok(w_rot) = Mm::width(3200) else {
            panic!("valid width failed");
        };
        let Ok(h_rot) = Mm::height(1500) else {
            panic!("valid height failed");
        };
        let Ok(max_roll) = Mm::printer_max_width(1600) else {
            panic!("valid printer width failed");
        };
        assert!(check_roll_width(w_rot, h_rot, max_roll).is_ok());
        let Ok(small_roll) = Mm::printer_max_width(1200) else {
            panic!("valid small roll failed");
        };
        assert!(check_roll_width(w_rot, h_rot, small_roll).is_err());
    }

    #[test]
    fn first_ou_in_ad_dn_maps_roles() {
        assert_eq!(
            role_for_dn(
                "CN=Nguy\u{1ec5}n Quang Tho\u{1ea1}i,OU=Production Dept.,OU=BENTRE,DC=adver-tt,DC=local"
            ),
            Some(RoleCode::Operator)
        );
        assert_eq!(
            role_for_dn("CN=Smith\\, John,ou=Office Dept.,OU=BENTRE,DC=adver-tt,DC=local"),
            Some(RoleCode::Coordinator)
        );
        assert_eq!(
            role_for_dn("CN=Boss,OU=Administration Dept.,DC=adver-tt,DC=local"),
            Some(RoleCode::Manager)
        );
        assert_eq!(
            role_for_dn("CN=Design,OU=Design Dept.,DC=adver-tt,DC=local"),
            None
        );
        assert_eq!(role_for_dn("CN=Root,DC=adver-tt,DC=local"), None);
    }

    #[test]
    fn manual_relative_paths_validate_segments_and_extensions() {
        assert!(RelativeSanXuatPath::parse_manual(r"2026\1.11.2026\banner.tif").is_ok());
        assert!(RelativeSanXuatPath::parse_manual("a/b/c/d/e/file.PDF").is_ok());
        assert!(RelativeSanXuatPath::parse_manual("single.tif").is_err());
        assert!(RelativeSanXuatPath::parse_manual("a/b/c/d/e/f/seven.tif").is_err());
        assert!(RelativeSanXuatPath::parse_manual("2026/../secret.tif").is_err());
        assert!(RelativeSanXuatPath::parse_manual("2026/sub/file.exe").is_err());
        assert!(RelativeSanXuatPath::parse_manual("2026/sub/bad*name.tif").is_err());
        assert!(RelativeSanXuatPath::parse_manual("#recycle/sub/banner.tif").is_err());
    }

    #[test]
    fn dropzone_relative_paths_reject_recycle_system_and_temp_segments() {
        assert!(
            RelativeSanXuatPath::parse_dropzone("ThietKe01/2026/11/KhachA/TAIMES/banner.tif")
                .is_ok()
        );
        for bad in [
            "#recycle/banner.tif",
            "#RECYCLE/ThietKe01/banner.tif",
            "@eaDir/thumb.tif",
            "$RECYCLE.BIN/old.tif",
            "System Volume Information/a.tif",
            "ThietKe01/.DS_Store.tif",
            "ThietKe01/._meta.tif",
            "ThietKe01/~$draft.tif",
            "ThietKe01/partial.tif.tmp",
            "ThietKe01/partial.part",
            "ThietKe01/Thumbs.db",
            "ThietKe01/desktop.ini",
        ] {
            assert!(
                RelativeSanXuatPath::parse_dropzone(bad).is_err(),
                "expected forbidden dropzone path to be rejected: {bad}"
            );
        }
    }

    #[test]
    fn build_safe_rel_path_sanitizes_reserved_names_and_utf16_surrogates() {
        let Ok(reserved) = build_safe_rel_path("2026-11-22", "PW-2026-000001", 1, "CON.tif") else {
            panic!("reserved filename failed");
        };
        assert_eq!(reserved, "2026-11-22/PW-2026-000001_v1__CON.tif");

        let long_stem = format!("{}..\u{1F600}test.tiff", "a\u{0301}".repeat(120));
        let Ok(clipped) = build_safe_rel_path("2026-11-22", "PW-2026-000002", 2, &long_stem) else {
            panic!("long filename failed");
        };
        assert!(
            format!("SanXuat/{clipped}").encode_utf16().count() <= MAX_PRINTWORK_REL_PATH_UTF16
        );
        assert!(clipped.starts_with("2026-11-22/PW-2026-000002_v2_"));
        assert!(clipped.ends_with(".tiff"));
    }

    #[test]
    fn closed_enums_serialize_pure_ascii() {
        for r in RoleCode::ALL {
            assert!(r.as_str().is_ascii());
        }
        for s in OrderStatus::ALL {
            assert!(s.as_str().is_ascii());
        }
        for n in NasState::ALL {
            assert!(n.as_str().is_ascii());
        }
        for rc in ReasonCode::ALL {
            assert!(rc.as_str().is_ascii());
        }
        for ev in EventType::ALL {
            assert!(ev.as_str().is_ascii());
        }
    }

    #[test]
    fn semver_ordering_and_vn_timezone_bounds_work() {
        let Ok(rc1) = SemVer::parse("1.0.0-rc.1") else {
            panic!("rc1 failed");
        };
        let Ok(rc2) = SemVer::parse("1.0.0-rc.2") else {
            panic!("rc2 failed");
        };
        let Ok(ga) = SemVer::parse("1.0.0") else {
            panic!("ga failed");
        };
        assert!(rc1 < rc2);
        assert!(rc2 < ga);

        // 2026-11-01 00:00:00 +07:00 == 2026-10-31 17:00:00 UTC
        let Ok((start_ms, end_ms)) = vn_month_bounds_ms("2026-11") else {
            panic!("month bounds failed");
        };
        assert_eq!(vn_year_month_from_ms(start_ms), "2026-11");
        assert_eq!(vn_year_month_from_ms(start_ms - 1), "2026-10");
        assert_eq!(vn_year_month_from_ms(end_ms), "2026-12");
        assert_eq!(vn_year_month_from_ms(end_ms - 1), "2026-11");
    }
}
