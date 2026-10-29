//! Server configuration loaded from a TOML file at start-up.

use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};

use serde::Deserialize;

/// Role derived from the user's first directory OU.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Role {
    Manager,
    Coordinator,
    Operator,
}

impl Role {
    pub fn as_str(self) -> &'static str {
        match self {
            Role::Manager => "manager",
            Role::Coordinator => "coordinator",
            Role::Operator => "operator",
        }
    }

    pub fn parse(value: &str) -> Option<Self> {
        match value {
            "manager" => Some(Role::Manager),
            "coordinator" => Some(Role::Coordinator),
            "operator" => Some(Role::Operator),
            _ => None,
        }
    }
}

/// Everything the server needs to start. The file is read once; the server
/// never writes configuration at runtime.
#[derive(Debug, Clone, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Config {
    pub listen: String,
    pub db_path: PathBuf,
    pub backup_dir: PathBuf,
    pub archive_dir: PathBuf,
    pub audit_path: PathBuf,
    pub realm: String,
    pub kdc: Vec<String>,
    pub base_dn: String,
    pub ldap_url: String,
    pub sasl_host: String,
    pub ou_role_map: BTreeMap<String, Role>,
    pub allowed_extensions: Vec<String>,
    pub session_ttl_minutes: u32,
    pub ws_ping_seconds: u64,
    pub login_lockout_attempts: u32,
    pub min_version: String,
    pub timezone: String,
    pub log_level: String,
    #[serde(default = "default_report_day")]
    pub report_day: u32,
}

fn default_report_day() -> u32 {
    1
}

#[derive(Debug, thiserror::Error)]
pub enum ConfigError {
    #[error("cannot read config file {path}: {source}")]
    Read {
        path: PathBuf,
        #[source]
        source: std::io::Error,
    },
    #[error("invalid config: {0}")]
    Parse(#[from] toml::de::Error),
    #[error("invalid config value for {field}: {reason}")]
    Value {
        field: &'static str,
        reason: &'static str,
    },
}

impl Config {
    pub fn load(path: &Path) -> Result<Self, ConfigError> {
        let raw = fs::read_to_string(path).map_err(|source| ConfigError::Read {
            path: path.to_path_buf(),
            source,
        })?;
        Self::from_toml_str(&raw)
    }

    pub fn from_toml_str(raw: &str) -> Result<Self, ConfigError> {
        let config: Self = toml::from_str(raw)?;
        config.validate()?;
        Ok(config)
    }

    fn validate(&self) -> Result<(), ConfigError> {
        if self.listen.trim().is_empty() {
            return Err(ConfigError::Value {
                field: "listen",
                reason: "must not be empty",
            });
        }
        if self.kdc.is_empty() || self.kdc.iter().any(|host| host.trim().is_empty()) {
            return Err(ConfigError::Value {
                field: "kdc",
                reason: "needs at least one non-empty host",
            });
        }
        if self.session_ttl_minutes == 0 {
            return Err(ConfigError::Value {
                field: "session_ttl_minutes",
                reason: "must be at least one minute",
            });
        }
        if self.ws_ping_seconds == 0 {
            return Err(ConfigError::Value {
                field: "ws_ping_seconds",
                reason: "must be at least one second",
            });
        }
        if self.login_lockout_attempts == 0 {
            return Err(ConfigError::Value {
                field: "login_lockout_attempts",
                reason: "must be at least one attempt",
            });
        }
        if self.ou_role_map.is_empty() {
            return Err(ConfigError::Value {
                field: "ou_role_map",
                reason: "needs at least one OU",
            });
        }
        if self.ldap_url.trim().is_empty() {
            return Err(ConfigError::Value {
                field: "ldap_url",
                reason: "must not be empty",
            });
        }
        if self.sasl_host.trim().is_empty() {
            return Err(ConfigError::Value {
                field: "sasl_host",
                reason: "must not be empty; it is the host inside ldap@<host>",
            });
        }
        Ok(())
    }
}
