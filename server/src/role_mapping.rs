//! Active Directory role mapping by objectSid: parsing, resolution, canonical hash, atomic
//! persistence helpers, and the shared store refreshed after validated commits. This module has
//! no LDAP dependency so it is testable on every platform.

use std::collections::{HashMap, HashSet};
use std::fmt;
use std::fs;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};
use std::sync::{Arc, RwLock};

use serde::Deserialize;

use crate::auth::sha256_hex;
use crate::domain::RoleCode;
use crate::error::{AppError, ErrorCode};

/// The only supported value of "schema_version" in role-mapping.json.
pub const MAPPING_SCHEMA_VERSION: u32 = 1;
/// Hard byte cap enforced when loading, preparing a PUT, and recovering role-mapping.json.
pub const MAX_FILE_BYTES: usize = 1024 * 1024;
/// Maximum display_name_snapshot length accepted by PUT /api/admin/role-mapping (Unicode scalars).
pub const MAX_DISPLAY_NAME_SCALARS: usize = 128;

const MAX_ENTRIES: usize = 4096;
const MAX_SUBAUTHORITIES: usize = 15;
const MAX_AUTHORITY: u64 = (1 << 48) - 1;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RoleMappingError(pub String);

impl fmt::Display for RoleMappingError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for RoleMappingError {}

fn err<T>(message: impl Into<String>) -> Result<T, RoleMappingError> {
    Err(RoleMappingError(message.into()))
}

/// Security identifier in canonical text form ("S-1-5-21-...").
#[derive(Debug, Clone, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct Sid(String);

impl Sid {
    pub fn as_str(&self) -> &str {
        &self.0
    }

    pub fn parse(text: &str) -> Result<Self, RoleMappingError> {
        let mut parts = text.split('-');
        if parts.next() != Some("S") || parts.next() != Some("1") {
            return err(format!("invalid sid: {text}"));
        }
        let Some(authority) = parts.next().and_then(parse_decimal) else {
            return err(format!("invalid sid authority: {text}"));
        };
        if authority > MAX_AUTHORITY {
            return err(format!("sid authority out of range: {text}"));
        }
        let mut count = 0usize;
        for part in parts {
            match parse_decimal(part) {
                Some(value) if u32::try_from(value).is_ok() => count += 1,
                _ => return err(format!("invalid sid subauthority: {text}")),
            }
        }
        if count == 0 || count > MAX_SUBAUTHORITIES {
            return err(format!("invalid sid subauthority count: {text}"));
        }
        Ok(Self(text.to_string()))
    }

    /// Converts the binary form of objectSid (revision, count, 48-bit big-endian authority,
    /// little-endian 32-bit subauthorities) to text.
    pub fn from_binary(bytes: &[u8]) -> Result<Self, RoleMappingError> {
        let (Some(&revision), Some(&count)) = (bytes.first(), bytes.get(1)) else {
            return err("binary sid is too short");
        };
        let count = usize::from(count);
        if revision != 1 || count == 0 || count > MAX_SUBAUTHORITIES || bytes.len() != 8 + 4 * count
        {
            return err("binary sid has an invalid header or length");
        }
        let mut authority = 0u64;
        for byte in &bytes[2..8] {
            authority = (authority << 8) | u64::from(*byte);
        }
        let mut text = format!("S-1-{authority}");
        for index in 0..count {
            let at = 8 + 4 * index;
            let value =
                u32::from_le_bytes([bytes[at], bytes[at + 1], bytes[at + 2], bytes[at + 3]]);
            text.push('-');
            text.push_str(&value.to_string());
        }
        Ok(Self(text))
    }

    pub fn is_broad(&self) -> bool {
        is_broad_sid(&self.0)
    }
}

/// Exact match to Deployer's `RoleMappingValidator.IsBroad`: Everyone, Authenticated Users,
/// BUILTIN\Users, and Domain Users (RID 513) / Domain Guests (RID 514) of any domain.
pub fn is_broad_sid(sid: &str) -> bool {
    matches!(sid, "S-1-1-0" | "S-1-5-11" | "S-1-5-32-545")
        || (sid.starts_with("S-1-5-21-") && (sid.ends_with("-513") || sid.ends_with("-514")))
}

/// Validates and normalizes `display_name_snapshot` submitted via `PUT /api/admin/role-mapping`.
/// Control (Cc) and format (Cf) characters and strings exceeding 128 Unicode scalars are rejected;
/// blank labels normalize to `None`.
pub fn validate_display_name_for_put(
    raw: Option<&str>,
) -> Result<Option<String>, RoleMappingError> {
    let Some(text) = raw else {
        return Ok(None);
    };
    if text.chars().any(|c| c.is_control() || is_format_char(c)) {
        return err("display_name_snapshot must not contain control or format characters");
    }
    if text.chars().count() > MAX_DISPLAY_NAME_SCALARS {
        return err(format!(
            "display_name_snapshot exceeds {MAX_DISPLAY_NAME_SCALARS} characters"
        ));
    }
    if text.trim().is_empty() {
        return Ok(None);
    }
    Ok(Some(text.to_string()))
}

/// Unicode general category Cf (Unicode 15.1), e.g. zero-width and bidi override characters.
fn is_format_char(c: char) -> bool {
    matches!(
        c,
        '\u{00AD}'
            | '\u{0600}'..='\u{0605}'
            | '\u{061C}'
            | '\u{06DD}'
            | '\u{070F}'
            | '\u{0890}'..='\u{0891}'
            | '\u{08E2}'
            | '\u{180E}'
            | '\u{200B}'..='\u{200F}'
            | '\u{202A}'..='\u{202E}'
            | '\u{2060}'..='\u{2064}'
            | '\u{2066}'..='\u{206F}'
            | '\u{FEFF}'
            | '\u{FFF9}'..='\u{FFFB}'
            | '\u{110BD}'
            | '\u{110CD}'
            | '\u{13430}'..='\u{1343F}'
            | '\u{1BCA0}'..='\u{1BCA3}'
            | '\u{1D173}'..='\u{1D17A}'
            | '\u{E0001}'
            | '\u{E0020}'..='\u{E007F}'
    )
}

fn parse_decimal(text: &str) -> Option<u64> {
    if text.is_empty() || !text.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    if text.len() > 1 && text.starts_with('0') {
        return None;
    }
    text.parse::<u64>().ok()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EntryKind {
    Group,
    User,
}

impl EntryKind {
    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Group => "group",
            Self::User => "user",
        }
    }

    pub fn parse(raw: &str) -> Result<Self, RoleMappingError> {
        match raw {
            "group" => Ok(Self::Group),
            "user" => Ok(Self::User),
            other => err(format!("invalid entry kind: {other}")),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MappingEntry {
    pub sid: Sid,
    pub kind: EntryKind,
    pub role: RoleCode,
    pub display_name_snapshot: Option<String>,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
struct RawFile {
    schema_version: u32,
    #[serde(default)]
    updated_utc: Option<String>,
    entries: Vec<RawEntry>,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
struct RawEntry {
    sid: String,
    kind: String,
    role: String,
    #[serde(default)]
    display_name_snapshot: Option<String>,
}

/// Writes role-mapping.json byte for byte like Deployer `ConfigGenerator.GenerateRoleMapping`
/// (`Utf8JsonWriter`, `Indented = true`, default encoder, on Windows): CRLF between lines,
/// two-space indent, `": "`, entries sorted by SID ordinal, empty label as `null`, final LF.
fn deployer_json(updated_utc: Option<&str>, entries: &[MappingEntry]) -> String {
    let mut sorted: Vec<&MappingEntry> = entries.iter().collect();
    sorted.sort_by(|a, b| a.sid.cmp(&b.sid));
    let mut out =
        format!("{{\r\n  \"schema_version\": {MAPPING_SCHEMA_VERSION},\r\n  \"updated_utc\": ");
    push_json_value(&mut out, updated_utc);
    out.push_str(",\r\n  \"entries\": [");
    for (index, entry) in sorted.iter().enumerate() {
        out.push_str(if index == 0 { "\r\n" } else { ",\r\n" });
        out.push_str("    {\r\n      \"sid\": ");
        push_json_value(&mut out, Some(entry.sid.as_str()));
        out.push_str(",\r\n      \"kind\": ");
        push_json_value(&mut out, Some(entry.kind.as_str()));
        out.push_str(",\r\n      \"role\": ");
        push_json_value(&mut out, Some(entry.role.as_str()));
        out.push_str(",\r\n      \"display_name_snapshot\": ");
        let label = entry
            .display_name_snapshot
            .as_deref()
            .filter(|s| !s.is_empty());
        push_json_value(&mut out, label);
        out.push_str("\r\n    }");
    }
    if !sorted.is_empty() {
        out.push_str("\r\n  ");
    }
    out.push_str("]\r\n}\n");
    out
}

/// JSON string escaping of .NET `JavaScriptEncoder.Default`: printable ASCII stays literal except
/// quote, ampersand, apostrophe, plus, angle brackets and backtick; backslash, LF, CR, tab,
/// backspace and form feed use short escapes; everything else is `\uXXXX` (uppercase hex, UTF-16
/// surrogate pairs above U+FFFF). `None` is `null`.
fn push_json_value(out: &mut String, text: Option<&str>) {
    let Some(text) = text else {
        out.push_str("null");
        return;
    };
    out.push('"');
    for c in text.chars() {
        match c {
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            '\u{8}' => out.push_str("\\b"),
            '\u{c}' => out.push_str("\\f"),
            ' '..='~' if !matches!(c, '"' | '&' | '\'' | '+' | '<' | '>' | '`') => out.push(c),
            _ => {
                let mut units = [0u16; 2];
                for unit in c.encode_utf16(&mut units) {
                    out.push_str(&format!("\\u{unit:04X}"));
                }
            }
        }
    }
    out.push('"');
}

/// Why a set of SIDs did not resolve to exactly one role.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RoleResolution {
    Unmapped,
    Conflict,
}

/// Validated mapping, entries sorted by SID (byte order).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RoleMapping {
    pub updated_utc: Option<String>,
    entries: Vec<MappingEntry>,
    by_sid: HashMap<Sid, RoleCode>,
}

impl RoleMapping {
    pub fn from_json_str(text: &str) -> Result<Self, RoleMappingError> {
        let raw: RawFile = serde_json::from_str(text)
            .map_err(|e| RoleMappingError(format!("invalid role mapping json: {e}")))?;
        if raw.schema_version != MAPPING_SCHEMA_VERSION {
            return err(format!("unsupported schema_version {}", raw.schema_version));
        }
        if raw.entries.len() > MAX_ENTRIES {
            return err("too many role mapping entries");
        }
        let mut entries = Vec::with_capacity(raw.entries.len());
        let mut by_sid = HashMap::with_capacity(raw.entries.len());
        for item in raw.entries {
            let sid = Sid::parse(&item.sid)?;
            let kind = EntryKind::parse(&item.kind)?;
            let role = RoleCode::parse(&item.role)
                .map_err(|_| RoleMappingError(format!("invalid role: {}", item.role)))?;
            if by_sid.insert(sid.clone(), role).is_some() {
                return err(format!("duplicate sid: {}", sid.as_str()));
            }
            entries.push(MappingEntry {
                sid,
                kind,
                role,
                display_name_snapshot: item.display_name_snapshot,
            });
        }
        if !entries.iter().any(|e| e.role == RoleCode::Manager) {
            return err("role mapping must contain at least one manager");
        }
        entries.sort_by(|a, b| a.sid.cmp(&b.sid));
        Ok(Self {
            updated_utc: raw.updated_utc,
            entries,
            by_sid,
        })
    }

    /// Shared byte validator used by startup loading, PUT preparation, and recovery:
    /// checks `MAX_FILE_BYTES`, UTF-8, parses JSON via `from_json_str`, and returns
    /// `(RoleMapping, revision)` where `revision` is the lowercase SHA-256 hex of `bytes`.
    pub fn from_json_bytes(bytes: &[u8]) -> Result<(Self, String), RoleMappingError> {
        if bytes.len() > MAX_FILE_BYTES {
            return err("role mapping file is too large");
        }
        let text = std::str::from_utf8(bytes)
            .map_err(|e| RoleMappingError(format!("role mapping file is not valid UTF-8: {e}")))?;
        let mapping = Self::from_json_str(text)?;
        let revision = sha256_hex(bytes);
        Ok((mapping, revision))
    }

    /// Formats the mapping byte for byte like Deployer's `ConfigGenerator.GenerateRoleMapping`
    /// (see `deployer_json`); checked against `tests/fixtures/role_mapping_byte_vectors.json`.
    pub fn to_pretty_json(&self) -> Result<String, RoleMappingError> {
        let json = deployer_json(self.updated_utc.as_deref(), &self.entries);
        if json.len() > MAX_FILE_BYTES {
            return err("role mapping file is too large");
        }
        Ok(json)
    }

    /// Formats the canonical UTC timestamp matching Deployer `ConfigGenerator.RoleMappingTimeFormat`.
    pub fn format_updated_utc_now() -> String {
        chrono::Utc::now().format("%Y-%m-%dT%H:%M:%SZ").to_string()
    }

    /// Builds a validated `RoleMapping`, canonical UTF-8 JSON bytes, and revision from PUT entries.
    pub fn from_put_entries(
        updated_utc: String,
        entries: Vec<MappingEntry>,
    ) -> Result<(Self, Vec<u8>, String), RoleMappingError> {
        if entries.len() > MAX_ENTRIES {
            return err("too many role mapping entries");
        }
        let bytes = deployer_json(Some(updated_utc.as_str()), &entries).into_bytes();
        // Run the exact same byte cap and parser used on startup/recovery.
        let (mapping, revision) = Self::from_json_bytes(&bytes)?;
        Ok((mapping, bytes, revision))
    }

    pub fn entries(&self) -> &[MappingEntry] {
        &self.entries
    }

    pub fn updated_utc(&self) -> Option<&str> {
        self.updated_utc.as_deref()
    }

    /// Resolves the effective SIDs to one role. Several entries pointing to the same role are
    /// valid; two different roles are a conflict and no role is chosen.
    pub fn resolve_role(&self, sids: &[Sid]) -> Result<RoleCode, RoleResolution> {
        let mut found: Option<RoleCode> = None;
        for sid in sids {
            if let Some(&role) = self.by_sid.get(sid) {
                match found {
                    None => found = Some(role),
                    Some(existing) if existing != role => return Err(RoleResolution::Conflict),
                    Some(_) => {}
                }
            }
        }
        found.ok_or(RoleResolution::Unmapped)
    }

    /// SHA-256 (lowercase hex) of the canonical form: compact JSON, key order
    /// schema_version, entries; entry key order sid, kind, role; entries sorted by SID in byte
    /// order; no "updated_utc" and no "display_name_snapshot"; no trailing newline.
    pub fn canonical_hash(&self) -> String {
        let mut text = format!("{{\"schema_version\":{MAPPING_SCHEMA_VERSION},\"entries\":[");
        for (index, entry) in self.entries.iter().enumerate() {
            if index > 0 {
                text.push(',');
            }
            text.push_str(&format!(
                "{{\"sid\":\"{}\",\"kind\":\"{}\",\"role\":\"{}\"}}",
                entry.sid.as_str(),
                entry.kind.as_str(),
                entry.role.as_str()
            ));
        }
        text.push_str("]}");
        sha256_hex(text.as_bytes())
    }
}

#[derive(Debug)]
struct Loaded {
    mapping: RoleMapping,
    hash: String,
    revision: String,
}

/// Immutable result of one resolution: the role and the hash of the very mapping that produced it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ResolvedRole {
    pub role: RoleCode,
    pub hash: String,
}

/// Immutable role-mapping snapshot. A missing or invalid file leaves the store empty, and every
/// login is then rejected (fail-closed).
#[derive(Debug)]
pub struct RoleMappingStore {
    loaded: Option<Loaded>,
}

impl RoleMappingStore {
    pub fn empty() -> Self {
        Self { loaded: None }
    }

    pub fn from_mapping(mapping: RoleMapping) -> Self {
        let hash = mapping.canonical_hash();
        let revision = mapping
            .to_pretty_json()
            .map(|s| sha256_hex(s.as_bytes()))
            .unwrap_or_else(|_| hash.clone());
        Self {
            loaded: Some(Loaded {
                mapping,
                hash,
                revision,
            }),
        }
    }

    pub fn from_bytes(bytes: &[u8]) -> Result<Self, RoleMappingError> {
        let (mapping, revision) = RoleMapping::from_json_bytes(bytes)?;
        let hash = mapping.canonical_hash();
        Ok(Self {
            loaded: Some(Loaded {
                mapping,
                hash,
                revision,
            }),
        })
    }

    pub fn load(path: &Path) -> Self {
        Self::load_with_fs(path, &StdRoleMappingFs)
    }

    pub fn load_with_fs(path: &Path, fs_ops: &dyn RoleMappingFs) -> Self {
        match fs_ops.read(path).and_then(|bytes| Self::from_bytes(&bytes)) {
            Ok(store) => store,
            Err(error) => {
                tracing::warn!(path = %path.display(), %error, "role mapping not loaded; logins are rejected");
                Self::empty()
            }
        }
    }

    pub fn is_loaded(&self) -> bool {
        self.loaded.is_some()
    }

    pub fn entry_count(&self) -> usize {
        self.loaded.as_ref().map_or(0, |l| l.mapping.entries.len())
    }

    pub fn hash(&self) -> Option<&str> {
        self.loaded.as_ref().map(|l| l.hash.as_str())
    }

    /// First 8 characters of the hash, safe to expose on the office network.
    pub fn hash_prefix(&self) -> Option<&str> {
        self.hash().and_then(|h| h.get(..8))
    }

    /// Lowercase SHA-256 hex of the exact file bytes on disk.
    pub fn revision(&self) -> Option<&str> {
        self.loaded.as_ref().map(|l| l.revision.as_str())
    }

    pub fn updated_utc(&self) -> Option<&str> {
        self.loaded
            .as_ref()
            .and_then(|l| l.mapping.updated_utc.as_deref())
    }

    pub fn mapping(&self) -> Option<&RoleMapping> {
        self.loaded.as_ref().map(|l| &l.mapping)
    }

    pub fn resolve(&self, sids: &[Sid]) -> Result<ResolvedRole, AppError> {
        let Some(loaded) = &self.loaded else {
            return Err(AppError::new(
                ErrorCode::AdUnavailable,
                "role mapping is not loaded",
            ));
        };
        match loaded.mapping.resolve_role(sids) {
            Ok(role) => Ok(ResolvedRole {
                role,
                hash: loaded.hash.clone(),
            }),
            Err(RoleResolution::Unmapped) => Err(AppError::new(
                ErrorCode::AdRoleUnmapped,
                "no role is mapped to this account",
            )),
            Err(RoleResolution::Conflict) => Err(AppError::new(
                ErrorCode::AdRoleConflict,
                "this account maps to more than one role",
            )),
        }
    }
}

/// Thread-safe shared handle publishing immutable `Arc<RoleMappingStore>` snapshots.
/// Never hold the inner RwLock across `.await`; callers clone the `Arc` via `current()`.
#[derive(Clone, Debug)]
pub struct SharedRoleMappingStore {
    inner: Arc<RwLock<Arc<RoleMappingStore>>>,
}

impl SharedRoleMappingStore {
    pub fn new(store: RoleMappingStore) -> Self {
        Self {
            inner: Arc::new(RwLock::new(Arc::new(store))),
        }
    }

    pub fn current(&self) -> Result<Arc<RoleMappingStore>, AppError> {
        let guard = self
            .inner
            .read()
            .map_err(|_| AppError::internal("role mapping store lock poisoned"))?;
        Ok(Arc::clone(&guard))
    }

    pub fn replace(&self, store: RoleMappingStore) -> Result<(), AppError> {
        let mut guard = self
            .inner
            .write()
            .map_err(|_| AppError::internal("role mapping store lock poisoned"))?;
        *guard = Arc::new(store);
        Ok(())
    }
}

/// Validates that an operation_id is a 32-char lowercase hex UUID v4 string (no path traversal).
pub fn validate_operation_id(operation_id: &str) -> Result<(), RoleMappingError> {
    if operation_id.len() != 32
        || !operation_id
            .bytes()
            .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
    {
        return err("invalid role mapping operation_id");
    }
    Ok(())
}

pub fn temp_old_path(main_path: &Path, operation_id: &str) -> Result<PathBuf, RoleMappingError> {
    temp_sibling_path(main_path, operation_id, "old")
}

pub fn temp_new_path(main_path: &Path, operation_id: &str) -> Result<PathBuf, RoleMappingError> {
    temp_sibling_path(main_path, operation_id, "new")
}

fn temp_sibling_path(
    main_path: &Path,
    operation_id: &str,
    suffix: &str,
) -> Result<PathBuf, RoleMappingError> {
    validate_operation_id(operation_id)?;
    let Some(parent) = main_path.parent() else {
        return err("role mapping path has no parent directory");
    };
    let Some(file_name) = main_path.file_name().and_then(|n| n.to_str()) else {
        return err("role mapping path has no valid file name");
    };
    Ok(parent.join(format!("{file_name}.{operation_id}.{suffix}")))
}

/// Filesystem abstraction for atomic role-mapping writes and crash recovery.
pub trait RoleMappingFs: Send + Sync {
    fn read(&self, path: &Path) -> Result<Vec<u8>, RoleMappingError>;
    fn write_new(
        &self,
        path: &Path,
        bytes: &[u8],
        template_path: &Path,
    ) -> Result<(), RoleMappingError>;
    fn fsync_file(&self, path: &Path) -> Result<(), RoleMappingError>;
    fn rename(&self, from: &Path, to: &Path) -> Result<(), RoleMappingError>;
    fn sync_dir(&self, dir: &Path) -> Result<(), RoleMappingError>;
    fn remove(&self, path: &Path) -> Result<(), RoleMappingError>;
}

/// Production filesystem implementation backed by `std::fs`.
#[derive(Debug, Default, Clone, Copy)]
pub struct StdRoleMappingFs;

impl RoleMappingFs for StdRoleMappingFs {
    fn read(&self, path: &Path) -> Result<Vec<u8>, RoleMappingError> {
        let file = fs::File::open(path)
            .map_err(|e| RoleMappingError(format!("cannot open role mapping file: {e}")))?;
        let mut bytes = Vec::new();
        file.take((MAX_FILE_BYTES + 1) as u64)
            .read_to_end(&mut bytes)
            .map_err(|e| RoleMappingError(format!("cannot read role mapping file: {e}")))?;
        if bytes.len() > MAX_FILE_BYTES {
            return err("role mapping file is too large");
        }
        Ok(bytes)
    }

    fn write_new(
        &self,
        path: &Path,
        bytes: &[u8],
        template_path: &Path,
    ) -> Result<(), RoleMappingError> {
        if bytes.len() > MAX_FILE_BYTES {
            return err("role mapping file is too large");
        }
        let mut opts = fs::OpenOptions::new();
        opts.write(true).create_new(true);

        #[cfg(unix)]
        let target_mode = {
            use std::os::unix::fs::{OpenOptionsExt, PermissionsExt};
            let mode = fs::metadata(template_path)
                .map(|m| m.permissions().mode() & 0o777)
                .unwrap_or(0o600);
            opts.mode(mode);
            mode
        };
        #[cfg(not(unix))]
        let _ = template_path;

        let mut file = opts
            .open(path)
            .map_err(|e| RoleMappingError(format!("cannot create role mapping temp file: {e}")))?;

        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let _ = file.set_permissions(fs::Permissions::from_mode(target_mode));
        }

        file.write_all(bytes)
            .map_err(|e| RoleMappingError(format!("cannot write role mapping temp file: {e}")))?;
        file.sync_all()
            .map_err(|e| RoleMappingError(format!("cannot fsync role mapping temp file: {e}")))?;
        Ok(())
    }

    fn fsync_file(&self, path: &Path) -> Result<(), RoleMappingError> {
        let file = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .open(path)
            .map_err(|e| RoleMappingError(format!("cannot open file for fsync: {e}")))?;
        file.sync_all()
            .map_err(|e| RoleMappingError(format!("cannot fsync file: {e}")))?;
        Ok(())
    }

    fn rename(&self, from: &Path, to: &Path) -> Result<(), RoleMappingError> {
        fs::rename(from, to)
            .map_err(|e| RoleMappingError(format!("cannot rename role mapping file: {e}")))
    }

    fn sync_dir(&self, dir: &Path) -> Result<(), RoleMappingError> {
        #[cfg(unix)]
        {
            let handle = fs::File::open(dir)
                .map_err(|e| RoleMappingError(format!("cannot open directory for sync: {e}")))?;
            handle
                .sync_all()
                .map_err(|e| RoleMappingError(format!("cannot sync directory: {e}")))?;
            Ok(())
        }
        #[cfg(not(unix))]
        {
            // Windows does not permit FlushFileBuffers on directory handles.
            if !dir.is_dir() {
                return err("role mapping parent directory does not exist");
            }
            Ok(())
        }
    }

    fn remove(&self, path: &Path) -> Result<(), RoleMappingError> {
        match fs::remove_file(path) {
            Ok(()) => Ok(()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
            Err(e) => err(format!("cannot remove role mapping temp file: {e}")),
        }
    }
}

/// Fault-injection hooks compiled ONLY when Cargo feature `test-hooks` is enabled.
#[cfg(feature = "test-hooks")]
pub mod test_hooks {
    use super::*;
    use std::collections::VecDeque;
    use std::sync::Mutex;
    use tokio::sync::Notify;

    #[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
    pub enum HookPoint {
        AfterAuthSession,
        BeforeIntentWrite,
        AfterIntentWrite,
        BeforeRename,
        AfterRename,
        AfterDirSync,
        BeforeCommit,
        AfterCommit,
        AfterRamPublish,
        BeforeCleanup,
        BeforeSmbRename,
    }

    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    pub enum HookFaultKind {
        /// Normal runtime failure (triggers inline error recovery).
        Fail,
        /// Simulated hard crash / power loss (skips inline recovery so startup recovery runs).
        Crash,
    }

    #[derive(Debug, Clone)]
    pub struct PauseGate {
        reached: Arc<Notify>,
        release: Arc<Notify>,
    }

    impl PauseGate {
        pub async fn wait_reached(&self) {
            self.reached.notified().await;
        }

        pub fn release(&self) {
            self.release.notify_one();
        }
    }

    #[derive(Default)]
    struct HooksState {
        faults: HashMap<HookPoint, VecDeque<HookFaultKind>>,
        pauses: HashMap<HookPoint, VecDeque<PauseGate>>,
    }

    #[derive(Default)]
    pub struct TestHooks {
        state: Mutex<HooksState>,
    }

    impl TestHooks {
        pub fn new() -> Arc<Self> {
            Arc::new(Self::default())
        }

        pub fn fail_at(&self, point: HookPoint) {
            if let Ok(mut guard) = self.state.lock() {
                guard
                    .faults
                    .entry(point)
                    .or_default()
                    .push_back(HookFaultKind::Fail);
            }
        }

        pub fn crash_at(&self, point: HookPoint) {
            if let Ok(mut guard) = self.state.lock() {
                guard
                    .faults
                    .entry(point)
                    .or_default()
                    .push_back(HookFaultKind::Crash);
            }
        }

        pub fn pause_at(&self, point: HookPoint) -> PauseGate {
            let gate = PauseGate {
                reached: Arc::new(Notify::new()),
                release: Arc::new(Notify::new()),
            };
            if let Ok(mut guard) = self.state.lock() {
                guard
                    .pauses
                    .entry(point)
                    .or_default()
                    .push_back(gate.clone());
            }
            gate
        }

        pub async fn hit(&self, point: HookPoint) -> Result<(), (HookFaultKind, AppError)> {
            let pause = self
                .state
                .lock()
                .ok()
                .and_then(|mut g| g.pauses.get_mut(&point).and_then(VecDeque::pop_front));
            if let Some(gate) = pause {
                gate.reached.notify_one();
                gate.release.notified().await;
            }
            let fault = self
                .state
                .lock()
                .ok()
                .and_then(|mut g| g.faults.get_mut(&point).and_then(VecDeque::pop_front));
            if let Some(kind) = fault {
                return Err((
                    kind,
                    AppError::internal(format!("injected test-hook fault at {point:?}")),
                ));
            }
            Ok(())
        }
    }

    #[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
    pub enum FsOp {
        Read,
        WriteNew,
        FsyncFile,
        Rename,
        SyncDir,
        Remove,
    }

    /// RoleMappingFs wrapper that injects one-shot failures on chosen filesystem calls.
    #[derive(Default)]
    pub struct FaultyRoleMappingFs {
        inner: StdRoleMappingFs,
        faults: Mutex<HashMap<FsOp, VecDeque<String>>>,
    }

    impl FaultyRoleMappingFs {
        pub fn new() -> Arc<Self> {
            Arc::new(Self::default())
        }

        pub fn fail_next(&self, op: FsOp, message: impl Into<String>) {
            if let Ok(mut guard) = self.faults.lock() {
                guard.entry(op).or_default().push_back(message.into());
            }
        }

        fn check(&self, op: FsOp) -> Result<(), RoleMappingError> {
            let fault = self
                .faults
                .lock()
                .ok()
                .and_then(|mut g| g.get_mut(&op).and_then(VecDeque::pop_front));
            if let Some(msg) = fault {
                return Err(RoleMappingError(msg));
            }
            Ok(())
        }
    }

    impl RoleMappingFs for FaultyRoleMappingFs {
        fn read(&self, path: &Path) -> Result<Vec<u8>, RoleMappingError> {
            self.check(FsOp::Read)?;
            self.inner.read(path)
        }

        fn write_new(
            &self,
            path: &Path,
            bytes: &[u8],
            template_path: &Path,
        ) -> Result<(), RoleMappingError> {
            self.check(FsOp::WriteNew)?;
            self.inner.write_new(path, bytes, template_path)
        }

        fn fsync_file(&self, path: &Path) -> Result<(), RoleMappingError> {
            self.check(FsOp::FsyncFile)?;
            self.inner.fsync_file(path)
        }

        fn rename(&self, from: &Path, to: &Path) -> Result<(), RoleMappingError> {
            self.check(FsOp::Rename)?;
            self.inner.rename(from, to)
        }

        fn sync_dir(&self, dir: &Path) -> Result<(), RoleMappingError> {
            self.check(FsOp::SyncDir)?;
            self.inner.sync_dir(dir)
        }

        fn remove(&self, path: &Path) -> Result<(), RoleMappingError> {
            self.check(FsOp::Remove)?;
            self.inner.remove(path)
        }
    }
}

/// Collects the values of one LDAP attribute from both the text and the binary maps of a search
/// entry. Values that happen to be valid UTF-8 land in the text map, so both must be read.
pub fn sid_values_from_entry(
    attrs: &HashMap<String, Vec<String>>,
    bin_attrs: &HashMap<String, Vec<Vec<u8>>>,
    name: &str,
) -> Vec<Vec<u8>> {
    let mut values = Vec::new();
    for (key, items) in attrs {
        if key.eq_ignore_ascii_case(name) {
            values.extend(items.iter().map(|v| v.as_bytes().to_vec()));
        }
    }
    for (key, items) in bin_attrs {
        if key.eq_ignore_ascii_case(name) {
            values.extend(items.iter().cloned());
        }
    }
    values
}

/// Effective SIDs = {objectSid} union tokenGroups. Fails closed (AdUnavailable) when the account
/// has no single readable objectSid, when tokenGroups is empty, or when any element is unreadable.
pub fn resolve_sids(
    object_sid_values: &[Vec<u8>],
    token_group_values: &[Vec<u8>],
) -> Result<Vec<Sid>, AppError> {
    let unavailable = |message: &str| AppError::new(ErrorCode::AdUnavailable, message.to_string());
    let [object_sid] = object_sid_values else {
        return Err(unavailable("active directory returned no single objectSid"));
    };
    if token_group_values.is_empty() {
        return Err(unavailable("active directory returned no tokenGroups"));
    }
    let own = Sid::from_binary(object_sid).map_err(|_| unavailable("unreadable objectSid"))?;
    let mut seen = HashSet::new();
    let mut sids = Vec::with_capacity(token_group_values.len() + 1);
    seen.insert(own.clone());
    sids.push(own);
    for value in token_group_values {
        let sid =
            Sid::from_binary(value).map_err(|_| unavailable("unreadable tokenGroups element"))?;
        if seen.insert(sid.clone()) {
            sids.push(sid);
        }
    }
    Ok(sids)
}

#[cfg(test)]
mod tests {
    use super::*;

    const VECTORS: &str = include_str!("../tests/fixtures/role_mapping_vectors.json");

    fn must<T, E: std::fmt::Debug>(result: Result<T, E>) -> T {
        match result {
            Ok(value) => value,
            Err(error) => panic!("unexpected error: {error:?}"),
        }
    }

    fn mapping_json(entries: &str) -> String {
        format!("{{\"schema_version\":1,\"entries\":[{entries}]}}")
    }

    fn entry(sid: &str, kind: &str, role: &str) -> String {
        format!("{{\"sid\":\"{sid}\",\"kind\":\"{kind}\",\"role\":\"{role}\"}}")
    }

    #[derive(Deserialize)]
    struct VectorEntry {
        sid: String,
        kind: String,
        role: String,
    }

    #[derive(Deserialize)]
    struct Vector {
        name: String,
        entries: Vec<VectorEntry>,
        sids: Vec<String>,
        expected: String,
        canonical_hash: String,
        #[serde(default)]
        broad_sids: Vec<String>,
    }

    #[test]
    fn shared_vectors_match_resolution_canonical_hash_and_broad_sids() {
        let vectors: Vec<Vector> = must(serde_json::from_str(VECTORS));
        assert!(!vectors.is_empty());
        for vector in vectors {
            let entries: Vec<String> = vector
                .entries
                .iter()
                .map(|e| entry(&e.sid, &e.kind, &e.role))
                .collect();
            let mapping = must(RoleMapping::from_json_str(&mapping_json(
                &entries.join(","),
            )));
            assert_eq!(
                mapping.canonical_hash(),
                vector.canonical_hash,
                "hash of {}",
                vector.name
            );
            let sids: Vec<Sid> = vector.sids.iter().map(|s| must(Sid::parse(s))).collect();
            let actual = match mapping.resolve_role(&sids) {
                Ok(role) => role.as_str().to_string(),
                Err(RoleResolution::Unmapped) => "unmapped".to_string(),
                Err(RoleResolution::Conflict) => "conflict".to_string(),
            };
            assert_eq!(actual, vector.expected, "resolution of {}", vector.name);

            let mut actual_broad: Vec<String> = mapping
                .entries()
                .iter()
                .filter(|e| e.sid.is_broad())
                .map(|e| e.sid.as_str().to_string())
                .collect();
            actual_broad.sort();
            let mut expected_broad = vector.broad_sids.clone();
            expected_broad.sort();
            assert_eq!(
                actual_broad, expected_broad,
                "broad_sids of {}",
                vector.name
            );
        }
    }

    #[test]
    fn canonical_hash_ignores_display_name_and_updated_time_while_revision_changes() {
        let sid = "S-1-5-21-1-2-3-500";
        let plain_str = mapping_json(&entry(sid, "user", "manager"));
        let decorated_str = format!(
            "{{\"schema_version\":1,\"updated_utc\":\"2026-11-29T00:00:00Z\",\"entries\":[{{\"sid\":\"{sid}\",\"kind\":\"user\",\"role\":\"manager\",\"display_name_snapshot\":\"Another name\"}}]}}"
        );
        let (plain, rev_plain) = must(RoleMapping::from_json_bytes(plain_str.as_bytes()));
        let (decorated, rev_decorated) =
            must(RoleMapping::from_json_bytes(decorated_str.as_bytes()));
        assert_eq!(plain.canonical_hash(), decorated.canonical_hash());
        assert_ne!(rev_plain, rev_decorated);
        assert_eq!(plain.updated_utc(), None);
        assert_eq!(plain.entries()[0].display_name_snapshot, None);
        assert_eq!(decorated.updated_utc(), Some("2026-11-29T00:00:00Z"));
        assert_eq!(
            decorated.entries()[0].display_name_snapshot.as_deref(),
            Some("Another name")
        );
    }

    const BYTE_VECTORS: &str = include_str!("../tests/fixtures/role_mapping_byte_vectors.json");

    #[derive(Deserialize)]
    struct ByteVectorEntry {
        sid: String,
        kind: String,
        role: String,
        display_name_snapshot: Option<String>,
    }

    #[derive(Deserialize)]
    struct ByteVector {
        name: String,
        updated_utc: String,
        entries: Vec<ByteVectorEntry>,
        expected_hex: String,
    }

    #[test]
    fn put_bytes_match_deployer_byte_vectors_and_roundtrip() {
        let vectors: Vec<ByteVector> = must(serde_json::from_str(BYTE_VECTORS));
        assert!(vectors.len() >= 8);
        for vector in vectors {
            let entries: Vec<MappingEntry> = vector
                .entries
                .iter()
                .map(|e| MappingEntry {
                    sid: must(Sid::parse(&e.sid)),
                    kind: must(EntryKind::parse(&e.kind)),
                    role: must(RoleCode::parse(&e.role)),
                    display_name_snapshot: e.display_name_snapshot.clone(),
                })
                .collect();
            let (mapping, bytes, rev) = must(RoleMapping::from_put_entries(
                vector.updated_utc.clone(),
                entries.clone(),
            ));
            let hex: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
            assert_eq!(hex, vector.expected_hex, "bytes of {}", vector.name);
            assert_eq!(
                must(mapping.to_pretty_json()).into_bytes(),
                bytes,
                "to_pretty_json of {}",
                vector.name
            );
            assert_eq!(rev, sha256_hex(&bytes));
            let store = must(RoleMappingStore::from_bytes(&bytes));
            assert_eq!(store.revision(), Some(rev.as_str()));
            assert_eq!(store.updated_utc(), Some(vector.updated_utc.as_str()));
            let mut expected = entries;
            expected.sort_by(|a, b| a.sid.cmp(&b.sid));
            assert_eq!(
                mapping.entries(),
                expected.as_slice(),
                "labels of {}",
                vector.name
            );
        }
    }

    #[test]
    fn legacy_lf_raw_utf8_file_still_parses_with_the_same_hash() {
        let legacy = "{\n  \"schema_version\": 1,\n  \"updated_utc\": \"2026-12-25T04:30:00Z\",\n  \"entries\": [\n    {\n      \"sid\": \"S-1-5-21-1-2-3-1104\",\n      \"kind\": \"group\",\n      \"role\": \"manager\",\n      \"display_name_snapshot\": \"Qu\u{1ea3}n \\\"x\\\"\"\n    }\n  ]\n}\n";
        let (old, old_rev) = must(RoleMapping::from_json_bytes(legacy.as_bytes()));
        let (new, new_bytes, new_rev) = must(RoleMapping::from_put_entries(
            "2026-12-25T04:30:00Z".to_string(),
            old.entries().to_vec(),
        ));
        assert_eq!(old.entries(), new.entries());
        assert_eq!(old.canonical_hash(), new.canonical_hash());
        assert_ne!(old_rev, new_rev);
        assert!(must(std::str::from_utf8(&new_bytes)).contains("Qu\\u1EA3n \\u0022x\\u0022"));
    }

    #[test]
    fn from_json_str_preserves_legacy_long_labels_while_put_enforces_128_scalars_and_no_controls() {
        let long_legacy = "a".repeat(200);
        let legacy_json = format!(
            "{{\"schema_version\":1,\"entries\":[{{\"sid\":\"S-1-5-21-1-2-3-500\",\"kind\":\"user\",\"role\":\"manager\",\"display_name_snapshot\":\"{long_legacy}\"}}]}}"
        );
        let parsed = must(RoleMapping::from_json_str(&legacy_json));
        assert_eq!(
            parsed.entries()[0].display_name_snapshot.as_deref(),
            Some(long_legacy.as_str())
        );

        let exact_128_multibyte = "\u{00e9}".repeat(MAX_DISPLAY_NAME_SCALARS);
        assert!(exact_128_multibyte.len() > MAX_DISPLAY_NAME_SCALARS);
        assert_eq!(
            must(validate_display_name_for_put(Some(&exact_128_multibyte))),
            Some(exact_128_multibyte)
        );
        let over_128 = "\u{00e9}".repeat(MAX_DISPLAY_NAME_SCALARS + 1);
        assert!(validate_display_name_for_put(Some(&over_128)).is_err());
        assert!(validate_display_name_for_put(Some("line1\nline2")).is_err());
        assert!(validate_display_name_for_put(Some("tab\there")).is_err());
        assert!(validate_display_name_for_put(Some("nul\0byte")).is_err());
        for format_char in [
            '\u{00AD}',
            '\u{200B}',
            '\u{200F}',
            '\u{202A}',
            '\u{202E}',
            '\u{2066}',
            '\u{2069}',
            '\u{FEFF}',
            '\u{E0001}',
        ] {
            let label = format!("Mana{format_char}gers");
            assert!(
                validate_display_name_for_put(Some(&label)).is_err(),
                "format char U+{:04X} must be rejected",
                format_char as u32
            );
        }
        assert_eq!(
            must(validate_display_name_for_put(Some(
                "Qu\u{1EA3}n l\u{00FD} s\u{1EA3}n xu\u{1EA5}t"
            ))),
            Some("Qu\u{1EA3}n l\u{00FD} s\u{1EA3}n xu\u{1EA5}t".to_string())
        );
        assert_eq!(must(validate_display_name_for_put(Some(""))), None);
        assert_eq!(must(validate_display_name_for_put(Some("   "))), None);
        assert_eq!(must(validate_display_name_for_put(None)), None);
    }

    #[test]
    fn max_file_bytes_boundary_checked_at_minus_one_exact_and_plus_one() {
        let prefix = "{\"schema_version\":1,\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-500\",\"kind\":\"user\",\"role\":\"manager\",\"display_name_snapshot\":\"";
        let suffix = "\"}]}";
        let overhead = prefix.len() + suffix.len();

        let make_bytes = |total_len: usize| -> Vec<u8> {
            let pad = total_len - overhead;
            let mut s = String::with_capacity(total_len);
            s.push_str(prefix);
            for _ in 0..pad {
                s.push('x');
            }
            s.push_str(suffix);
            s.into_bytes()
        };

        let at_minus_one = make_bytes(MAX_FILE_BYTES - 1);
        assert_eq!(at_minus_one.len(), MAX_FILE_BYTES - 1);
        assert!(RoleMapping::from_json_bytes(&at_minus_one).is_ok());

        let at_exact = make_bytes(MAX_FILE_BYTES);
        assert_eq!(at_exact.len(), MAX_FILE_BYTES);
        assert!(RoleMapping::from_json_bytes(&at_exact).is_ok());

        let at_plus_one = make_bytes(MAX_FILE_BYTES + 1);
        assert_eq!(at_plus_one.len(), MAX_FILE_BYTES + 1);
        assert!(RoleMapping::from_json_bytes(&at_plus_one).is_err());

        // Also check multibyte escaped content near the byte limit.
        let dir = std::env::temp_dir().join(format!("pw-rm-limit-{}", uuid::Uuid::new_v4()));
        must(fs::create_dir_all(&dir));
        let exact_file = dir.join("exact.json");
        let over_file = dir.join("over.json");
        must(fs::write(&exact_file, &at_exact));
        must(fs::write(&over_file, &at_plus_one));
        assert!(RoleMappingStore::load(&exact_file).is_loaded());
        assert!(!RoleMappingStore::load(&over_file).is_loaded());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn parser_rejects_invalid_files() {
        let manager = entry("S-1-5-21-1-2-3-500", "user", "manager");
        let cases = [
            (
                "wrong schema version",
                format!("{{\"schema_version\":2,\"entries\":[{manager}]}}"),
            ),
            (
                "no manager",
                mapping_json(&entry("S-1-5-21-1-2-3-500", "user", "operator")),
            ),
            (
                "duplicate sid",
                mapping_json(&format!("{manager},{manager}")),
            ),
            (
                "unknown role",
                mapping_json(&entry("S-1-5-21-1-2-3-500", "user", "admin")),
            ),
            (
                "unknown kind",
                mapping_json(&entry("S-1-5-21-1-2-3-500", "computer", "manager")),
            ),
            (
                "bad sid",
                mapping_json(&entry("not-a-sid", "user", "manager")),
            ),
            (
                "unknown field",
                format!("{{\"schema_version\":1,\"entries\":[{manager}],\"extra\":true}}"),
            ),
            ("not json", "[".to_string()),
            ("empty entries", mapping_json("")),
        ];
        for (name, text) in cases {
            assert!(RoleMapping::from_json_str(&text).is_err(), "{name}");
        }
    }

    #[test]
    fn sid_text_validation() {
        assert!(Sid::parse("S-1-5-32-545").is_ok());
        assert!(Sid::parse("S-1-5-21-111-222-333-1105").is_ok());
        for bad in [
            "",
            "S",
            "S-1",
            "S-1-5",
            "S-2-5-32",
            "S-1-5-032",
            "S-1-5--1",
            "S-1-5-+1",
            "s-1-5-32",
            "S-1-5-4294967296",
            "S-1-5-32-545-",
            "S-1-281474976710656-1",
        ] {
            assert!(Sid::parse(bad).is_err(), "{bad}");
        }
    }

    #[test]
    fn binary_sid_converts_to_text() {
        let bytes = [1u8, 2, 0, 0, 0, 0, 0, 5, 0x20, 0, 0, 0, 0x21, 0x02, 0, 0];
        assert_eq!(must(Sid::from_binary(&bytes)).as_str(), "S-1-5-32-545");
        assert!(Sid::from_binary(&bytes[..15]).is_err());
        let mut wrong_revision = bytes;
        wrong_revision[0] = 2;
        assert!(Sid::from_binary(&wrong_revision).is_err());
        assert!(Sid::from_binary(&[]).is_err());
    }

    fn binary(text: &str) -> Vec<u8> {
        let parts: Vec<&str> = text.split('-').collect();
        let authority: u64 = must(parts[2].parse());
        let subs: Vec<u32> = parts[3..].iter().map(|p| must(p.parse())).collect();
        let mut out = vec![1u8, subs.len() as u8];
        out.extend_from_slice(&authority.to_be_bytes()[2..]);
        for sub in subs {
            out.extend_from_slice(&sub.to_le_bytes());
        }
        out
    }

    #[test]
    fn resolve_sids_rejects_empty_token_groups() {
        let user = binary("S-1-5-21-1-2-3-1000");
        let result = resolve_sids(&[user], &[]);
        assert_eq!(result.err().map(|e| e.code), Some(ErrorCode::AdUnavailable));
    }

    #[test]
    fn resolve_sids_rejects_unparsable_element() {
        let user = binary("S-1-5-21-1-2-3-1000");
        let result = resolve_sids(&[user], &[binary("S-1-5-32-545"), vec![1, 2, 3]]);
        assert_eq!(result.err().map(|e| e.code), Some(ErrorCode::AdUnavailable));
    }

    #[test]
    fn resolve_sids_requires_exactly_one_object_sid() {
        let user = binary("S-1-5-21-1-2-3-1000");
        let group = binary("S-1-5-32-545");
        let none = resolve_sids(&[], std::slice::from_ref(&group));
        assert_eq!(none.err().map(|e| e.code), Some(ErrorCode::AdUnavailable));
        let two = resolve_sids(&[user.clone(), user], std::slice::from_ref(&group));
        assert_eq!(two.err().map(|e| e.code), Some(ErrorCode::AdUnavailable));
    }

    #[test]
    fn resolve_sids_unions_object_sid_and_groups_without_duplicates() {
        let user = binary("S-1-5-21-1-2-3-1000");
        let group = binary("S-1-5-32-545");
        let sids = must(resolve_sids(
            std::slice::from_ref(&user),
            &[group.clone(), group, user.clone()],
        ));
        let texts: Vec<&str> = sids.iter().map(Sid::as_str).collect();
        assert_eq!(texts, ["S-1-5-21-1-2-3-1000", "S-1-5-32-545"]);
    }

    #[test]
    fn sid_values_read_from_attrs_and_bin_attrs() {
        // S-1-5-32-545 has only bytes below 0x80 after the header, so ldap3 stores it as text.
        let ascii_sid = binary("S-1-5-32-545");
        assert!(std::str::from_utf8(&ascii_sid).is_ok());
        let high_sid = binary("S-1-5-21-1-2-3-1000");
        let mut attrs = HashMap::new();
        attrs.insert(
            "objectSid".to_string(),
            vec![must(String::from_utf8(ascii_sid.clone()))],
        );
        let mut bin_attrs = HashMap::new();
        bin_attrs.insert("TOKENGROUPS".to_string(), vec![high_sid.clone()]);
        assert_eq!(
            sid_values_from_entry(&attrs, &bin_attrs, "objectsid"),
            vec![ascii_sid]
        );
        assert_eq!(
            sid_values_from_entry(&attrs, &bin_attrs, "tokenGroups"),
            vec![high_sid]
        );
        assert!(sid_values_from_entry(&attrs, &bin_attrs, "missing").is_empty());
    }

    #[test]
    fn store_resolve_returns_role_and_hash_from_one_snapshot() {
        let manager = "S-1-5-21-1-2-3-500";
        let mapping = must(RoleMapping::from_json_str(&mapping_json(&entry(
            manager, "user", "manager",
        ))));
        let expected_hash = mapping.canonical_hash();
        let store = RoleMappingStore::from_mapping(mapping);
        assert!(store.is_loaded());
        assert_eq!(store.entry_count(), 1);
        assert_eq!(store.hash(), Some(expected_hash.as_str()));
        assert_eq!(store.hash_prefix(), expected_hash.get(..8));
        assert!(store.revision().is_some());
        let resolved = must(store.resolve(&[must(Sid::parse(manager))]));
        assert_eq!(resolved.role, RoleCode::Manager);
        assert_eq!(resolved.hash, expected_hash);
        let unmapped = store.resolve(&[must(Sid::parse("S-1-5-32-545"))]);
        assert_eq!(
            unmapped.err().map(|e| e.code),
            Some(ErrorCode::AdRoleUnmapped)
        );
    }

    #[test]
    fn shared_store_publishes_new_snapshot_without_mutating_prior_arc() {
        let m1 = must(RoleMapping::from_json_str(&mapping_json(&entry(
            "S-1-5-21-1-2-3-500",
            "user",
            "manager",
        ))));
        let m2 = must(RoleMapping::from_json_str(&mapping_json(&format!(
            "{},{}",
            entry("S-1-5-21-1-2-3-500", "user", "manager"),
            entry("S-1-5-21-1-2-3-501", "user", "operator")
        ))));
        let shared = SharedRoleMappingStore::new(RoleMappingStore::from_mapping(m1));
        let snap1 = must(shared.current());
        assert_eq!(snap1.entry_count(), 1);
        must(shared.replace(RoleMappingStore::from_mapping(m2)));
        let snap2 = must(shared.current());
        assert_eq!(snap1.entry_count(), 1);
        assert_eq!(snap2.entry_count(), 2);
    }

    #[test]
    fn empty_store_rejects_every_login() {
        let store = RoleMappingStore::empty();
        assert!(!store.is_loaded());
        assert_eq!(store.entry_count(), 0);
        assert_eq!(store.hash(), None);
        assert_eq!(store.revision(), None);
        let result = store.resolve(&[must(Sid::parse("S-1-5-32-545"))]);
        assert_eq!(result.err().map(|e| e.code), Some(ErrorCode::AdUnavailable));
    }

    #[test]
    fn load_missing_or_invalid_file_leaves_store_empty() {
        let dir = std::env::temp_dir().join(format!("pw-role-map-{}", uuid::Uuid::new_v4()));
        must(fs::create_dir_all(&dir));
        assert!(!RoleMappingStore::load(&dir.join("absent.json")).is_loaded());
        let bad = dir.join("bad.json");
        must(fs::write(&bad, "{"));
        assert!(!RoleMappingStore::load(&bad).is_loaded());
        let good = dir.join("good.json");
        let good_bytes = mapping_json(&entry("S-1-5-21-1-2-3-500", "user", "manager"));
        must(fs::write(&good, &good_bytes));
        let loaded = RoleMappingStore::load(&good);
        assert!(loaded.is_loaded());
        assert_eq!(
            loaded.revision(),
            Some(sha256_hex(good_bytes.as_bytes()).as_str())
        );
        let _ = fs::remove_dir_all(&dir);
    }
}
