//! Export templates of one account, kept as a JSON array in that account's `app_settings` row.

use std::collections::HashSet;

use rusqlite::{Connection, OptionalExtension, TransactionBehavior, params};
use serde::Deserialize;
use serde_json::{Map, Value, json};
use uuid::Uuid;

use crate::domain::{NetworkZone, now_ms};
use crate::error::AppError;

use super::Db;
use super::sessions::{require_active_session_tx, touch_session_network_zone_tx};

/// The whole JSON object, so fields this server does not know survive every write.
pub type ExportTemplate = Map<String, Value>;

const MAX_TEMPLATES: usize = 50;
const MAX_NAME_CHARS: usize = 60;
const MAX_FILTER_CHARS: usize = 2_000;
const MAX_KEY_LEN: usize = 32;
const MAX_KEYS: usize = 32;
/// Every save rewrites the whole list under the database lock. The largest template of known fields takes 11.3 KB.
const MAX_STORED_BYTES: usize = 16 * 1024;
/// The .NET client reads at most 64 levels, and the list around a template adds two.
const MAX_DEPTH: usize = 16;

/// The fields the server checks. Whether a column or scope exists is the client's business.
#[derive(Deserialize)]
struct KnownFields<'a> {
    #[serde(borrow)]
    name: &'a str,
    screen: &'a str,
    filter: &'a str,
    scope: Option<&'a str>,
    sort: Vec<SortLevel<'a>>,
    columns: Vec<&'a str>,
}

#[derive(Deserialize)]
struct SortLevel<'a> {
    key: &'a str,
    dir: &'a str,
}

fn is_key(raw: &str) -> bool {
    (1..=MAX_KEY_LEN).contains(&raw.len())
        && raw.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
}

fn are_distinct_keys<'a>(mut keys: impl Iterator<Item = &'a str>) -> bool {
    let mut seen = HashSet::new();
    keys.all(|key| is_key(key) && seen.insert(key))
}

/// Levels of nested arrays and objects.
fn depth(value: &Value) -> usize {
    match value {
        Value::Array(items) => 1 + items.iter().map(depth).max().unwrap_or(0),
        Value::Object(fields) => 1 + fields.values().map(depth).max().unwrap_or(0),
        _ => 0,
    }
}

/// Checks a template from a request and gives it the id of its path.
fn checked(id: Uuid, mut template: ExportTemplate) -> Result<ExportTemplate, AppError> {
    let fields = KnownFields::deserialize(&template).map_err(|_| {
        AppError::validation("a template needs name, screen, filter, sort and columns")
    })?;
    let name = fields.name.trim().to_string();
    if !(1..=MAX_NAME_CHARS).contains(&name.chars().count()) || name.contains(char::is_control) {
        return Err(AppError::validation(
            "name must be 1 to 60 characters without control characters",
        ));
    }
    if !is_key(fields.screen) || !fields.scope.is_none_or(is_key) {
        return Err(AppError::validation(
            "screen and scope must be 1 to 32 of A-Z, a-z, 0-9 and _",
        ));
    }
    if fields.filter.chars().count() > MAX_FILTER_CHARS || fields.filter.contains(char::is_control)
    {
        return Err(AppError::validation(
            "filter must be at most 2000 characters without control characters",
        ));
    }
    // Serde also reads a struct from an array.
    let sort = template.get("sort").and_then(Value::as_array);
    if fields.sort.len() > MAX_KEYS
        || !sort.is_some_and(|levels| levels.iter().all(Value::is_object))
        || !fields.sort.iter().all(|s| matches!(s.dir, "asc" | "desc"))
        || !are_distinct_keys(fields.sort.iter().map(|s| s.key))
    {
        return Err(AppError::validation(
            "sort must be at most 32 different keys, each asc or desc",
        ));
    }
    if !(1..=MAX_KEYS).contains(&fields.columns.len())
        || !are_distinct_keys(fields.columns.iter().copied())
    {
        return Err(AppError::validation(
            "columns must be 1 to 32 different keys",
        ));
    }
    template.insert("name".to_string(), Value::String(name));
    template.insert("id".to_string(), Value::String(id.to_string()));
    // The .NET client leaves null fields out.
    template.entry("scope").or_insert(Value::Null);
    if template.values().any(|v| depth(v) >= MAX_DEPTH)
        || json!(template).to_string().len() > MAX_STORED_BYTES
    {
        return Err(AppError::validation(
            "a template can take at most 16 KiB and 16 nested levels",
        ));
    }
    Ok(template)
}

fn has_id(template: &ExportTemplate, id: Uuid) -> bool {
    template.get("id").and_then(Value::as_str) == Some(id.to_string().as_str())
}

/// Two spellings of one account share a row, as Active Directory ignores case.
fn settings_key(username: &str) -> String {
    format!("export_templates:{}", username.to_lowercase())
}

fn parse(raw: &[u8]) -> Option<Vec<ExportTemplate>> {
    let templates: Vec<ExportTemplate> = serde_json::from_slice(raw).ok()?;
    let all_have_id = templates
        .iter()
        .all(|t| t.get("id").is_some_and(Value::is_string));
    all_have_id.then_some(templates)
}

fn read(conn: &Connection, username: &str) -> Result<Vec<ExportTemplate>, AppError> {
    let raw: Option<Vec<u8>> = conn
        .query_row(
            "SELECT CAST(value AS BLOB) FROM app_settings WHERE key = ?1",
            params![settings_key(username)],
            |row| row.get(0),
        )
        .optional()?;
    let Some(raw) = raw else {
        return Ok(Vec::new());
    };
    parse(&raw).ok_or_else(|| {
        tracing::error!(
            username,
            "saved export templates are unreadable; the row is left as it is"
        );
        AppError::internal("saved export templates are unreadable")
    })
}

impl Db {
    pub fn export_templates(&self, username: &str) -> Result<Vec<ExportTemplate>, AppError> {
        read(&*self.lock()?, username)
    }

    /// Replaces the template with this id in its place, or adds it at the end.
    pub fn put_export_template(
        &self,
        id: Uuid,
        template: ExportTemplate,
        username: &str,
        session_id: i64,
        zone: NetworkZone,
    ) -> Result<Vec<ExportTemplate>, AppError> {
        let template = checked(id, template)?;
        self.change_export_templates(username, session_id, zone, |templates| {
            if let Some(saved) = templates.iter_mut().find(|t| has_id(t, id)) {
                *saved = template;
            } else if templates.len() < MAX_TEMPLATES {
                templates.push(template);
            } else {
                return Err(AppError::validation(
                    "an account can keep at most 50 export templates",
                ));
            }
            Ok(())
        })
    }

    /// An unknown id leaves the list as it is and is not an error.
    pub fn delete_export_template(
        &self,
        id: Uuid,
        username: &str,
        session_id: i64,
        zone: NetworkZone,
    ) -> Result<Vec<ExportTemplate>, AppError> {
        self.change_export_templates(username, session_id, zone, |templates| {
            templates.retain(|t| !has_id(t, id));
            Ok(())
        })
    }

    fn change_export_templates(
        &self,
        username: &str,
        session_id: i64,
        zone: NetworkZone,
        change: impl FnOnce(&mut Vec<ExportTemplate>) -> Result<(), AppError>,
    ) -> Result<Vec<ExportTemplate>, AppError> {
        let mut conn = self.lock()?;
        let tx = conn.transaction_with_behavior(TransactionBehavior::Immediate)?;
        let now = now_ms();
        require_active_session_tx(&tx, session_id, now)?;
        let mut templates = read(&tx, username)?;
        change(&mut templates)?;
        let json = json!(templates).to_string();
        tx.execute(
            "INSERT INTO app_settings (key, value, updated_at, updated_by_username, network_zone)
             VALUES (?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(key) DO UPDATE SET
               value = excluded.value,
               updated_at = excluded.updated_at,
               updated_by_username = excluded.updated_by_username,
               network_zone = excluded.network_zone",
            params![settings_key(username), json, now, username, zone.as_str()],
        )?;
        touch_session_network_zone_tx(&tx, session_id, zone)?;
        tx.commit()?;
        Ok(templates)
    }
}
