//! Active Directory role mapping by objectSid: parsing, resolution, canonical hash and the
//! immutable store loaded once at startup. This module has no LDAP dependency so it is
//! testable on every platform.

use std::collections::{HashMap, HashSet};
use std::fmt;
use std::fs;
use std::io::Read;
use std::path::Path;

use serde::Deserialize;

use crate::auth::sha256_hex;
use crate::domain::RoleCode;
use crate::error::{AppError, ErrorCode};

/// The only supported value of "schema_version" in role-mapping.json.
pub const MAPPING_SCHEMA_VERSION: u32 = 1;
const MAX_ENTRIES: usize = 4096;
const MAX_FILE_BYTES: u64 = 1024 * 1024;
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
    const fn as_str(self) -> &'static str {
        match self {
            Self::Group => "group",
            Self::User => "user",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MappingEntry {
    pub sid: Sid,
    pub kind: EntryKind,
    pub role: RoleCode,
}

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
struct RawFile {
    schema_version: u32,
    #[serde(default)]
    #[allow(dead_code)]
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
    #[allow(dead_code)]
    display_name_snapshot: Option<String>,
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
            let kind = match item.kind.as_str() {
                "group" => EntryKind::Group,
                "user" => EntryKind::User,
                other => return err(format!("invalid entry kind: {other}")),
            };
            let role = RoleCode::parse(&item.role)
                .map_err(|_| RoleMappingError(format!("invalid role: {}", item.role)))?;
            if by_sid.insert(sid.clone(), role).is_some() {
                return err(format!("duplicate sid: {}", sid.as_str()));
            }
            entries.push(MappingEntry { sid, kind, role });
        }
        if !entries.iter().any(|e| e.role == RoleCode::Manager) {
            return err("role mapping must contain at least one manager");
        }
        entries.sort_by(|a, b| a.sid.cmp(&b.sid));
        Ok(Self { entries, by_sid })
    }

    pub fn entries(&self) -> &[MappingEntry] {
        &self.entries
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
}

/// Immutable result of one resolution: the role and the hash of the very mapping that produced it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ResolvedRole {
    pub role: RoleCode,
    pub hash: String,
}

/// Mapping loaded once at startup. A missing or invalid file leaves the store empty, and every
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
        Self {
            loaded: Some(Loaded { mapping, hash }),
        }
    }

    pub fn load(path: &Path) -> Self {
        match read_mapping_file(path) {
            Ok(mapping) => Self::from_mapping(mapping),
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

fn read_mapping_file(path: &Path) -> Result<RoleMapping, RoleMappingError> {
    let file = fs::File::open(path)
        .map_err(|e| RoleMappingError(format!("cannot open role mapping file: {e}")))?;
    let mut text = String::new();
    file.take(MAX_FILE_BYTES + 1)
        .read_to_string(&mut text)
        .map_err(|e| RoleMappingError(format!("cannot read role mapping file: {e}")))?;
    if text.len() as u64 > MAX_FILE_BYTES {
        return err("role mapping file is too large");
    }
    RoleMapping::from_json_str(&text)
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
    }

    #[test]
    fn shared_vectors_match_resolution_and_canonical_hash() {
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
        }
    }

    #[test]
    fn canonical_hash_ignores_display_name_and_updated_time() {
        let sid = "S-1-5-21-1-2-3-500";
        let plain = must(RoleMapping::from_json_str(&mapping_json(&entry(
            sid, "user", "manager",
        ))));
        let decorated = must(RoleMapping::from_json_str(&format!(
            "{{\"schema_version\":1,\"updated_utc\":\"2026-11-29T00:00:00Z\",\"entries\":[{{\"sid\":\"{sid}\",\"kind\":\"user\",\"role\":\"manager\",\"display_name_snapshot\":\"Another name\"}}]}}"
        )));
        assert_eq!(plain.canonical_hash(), decorated.canonical_hash());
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
    fn empty_store_rejects_every_login() {
        let store = RoleMappingStore::empty();
        assert!(!store.is_loaded());
        assert_eq!(store.entry_count(), 0);
        assert_eq!(store.hash(), None);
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
        must(fs::write(
            &good,
            mapping_json(&entry("S-1-5-21-1-2-3-500", "user", "manager")),
        ));
        assert!(RoleMappingStore::load(&good).is_loaded());
        let _ = fs::remove_dir_all(&dir);
    }
}
