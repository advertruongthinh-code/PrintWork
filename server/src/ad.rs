//! AD lookup over the LDAP v3 interface, authenticated with GSSAPI.
//! Linux only: the GSSAPI feature of the LDAP client needs system Kerberos.

use ldap3::{LdapConn, Scope, SearchEntry};

use crate::auth::{AuthError, DirectoryLookup, DirectoryUser};

pub struct AdDirectory {
    url: String,
    base_dn: String,
    /// Hostname only. `ldap3` builds the `ldap@<host>` service name itself.
    sasl_host: String,
}

impl AdDirectory {
    pub fn new(
        url: impl Into<String>,
        base_dn: impl Into<String>,
        sasl_host: impl Into<String>,
    ) -> Self {
        Self {
            url: url.into(),
            base_dn: base_dn.into(),
            sasl_host: sasl_host.into(),
        }
    }
}

impl DirectoryLookup for AdDirectory {
    fn lookup(&self, username: &str) -> Result<Option<DirectoryUser>, AuthError> {
        let mut ldap = LdapConn::new(self.url.as_str())
            .map_err(|error| AuthError::DirectoryUnavailable(error.to_string()))?;
        ldap.sasl_gssapi_bind(&self.sasl_host)
            .map_err(|error| AuthError::DirectoryUnavailable(error.to_string()))?;

        let filter = format!("(sAMAccountName={})", escape_filter(username));
        let (entries, _result) = ldap
            .search(
                &self.base_dn,
                Scope::Subtree,
                &filter,
                vec!["displayName", "cn", "sAMAccountName"],
            )
            .map_err(|error| AuthError::DirectoryUnavailable(error.to_string()))?
            .success()
            .map_err(|error| AuthError::DirectoryUnavailable(error.to_string()))?;

        let Some(entry) = entries.into_iter().next() else {
            return Ok(None);
        };
        let entry = SearchEntry::construct(entry);
        let display_name = attribute(&entry, "displayName")
            .or_else(|| attribute(&entry, "cn"))
            .unwrap_or_else(|| username.to_string());
        Ok(Some(DirectoryUser {
            username: username.to_string(),
            display_name,
            dn: entry.dn,
        }))
    }
}

fn attribute(entry: &SearchEntry, name: &str) -> Option<String> {
    entry
        .attrs
        .iter()
        .find(|(key, _)| key.eq_ignore_ascii_case(name))
        .and_then(|(_, values)| values.first().cloned())
}

/// RFC 4515 escaping for a value placed inside a search filter.
pub fn escape_filter(value: &str) -> String {
    let mut out = String::with_capacity(value.len());
    for character in value.chars() {
        match character {
            '\\' => out.push_str("\\5c"),
            '*' => out.push_str("\\2a"),
            '(' => out.push_str("\\28"),
            ')' => out.push_str("\\29"),
            '\0' => out.push_str("\\00"),
            other => out.push(other),
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::escape_filter;

    #[test]
    fn filter_values_are_escaped() {
        assert_eq!(escape_filter("In01"), "In01");
        assert_eq!(escape_filter("a*b(c)"), "a\\2ab\\28c\\29");
        assert_eq!(escape_filter("a\\b"), "a\\5cb");
    }
}
