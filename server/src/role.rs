//! Directory OU to role mapping. The first OU in the DN decides; an OU that is
//! not in the configured map is rejected rather than defaulted.

use std::collections::BTreeMap;

use crate::config::Role;

pub fn role_for_dn(dn: &str, map: &BTreeMap<String, Role>) -> Option<Role> {
    let first_ou = dn.split(',').find_map(|part| {
        let part = part.trim();
        part.strip_prefix("OU=")
            .or_else(|| part.strip_prefix("ou="))
    })?;
    map.get(first_ou).copied()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn map() -> BTreeMap<String, Role> {
        BTreeMap::from([
            ("Administration Dept.".to_string(), Role::Manager),
            ("Office Dept.".to_string(), Role::Coordinator),
            ("Production Dept.".to_string(), Role::Operator),
        ])
    }

    #[test]
    fn the_first_ou_decides_the_role() {
        assert_eq!(
            role_for_dn("CN=In 01,OU=Production Dept.,OU=Users,DC=adver-tt,DC=local", &map()),
            Some(Role::Operator)
        );
        assert_eq!(
            role_for_dn("CN=Thao,OU=Office Dept.,DC=adver-tt,DC=local", &map()),
            Some(Role::Coordinator)
        );
        assert_eq!(
            role_for_dn("CN=Trinh,OU=Administration Dept.,DC=adver-tt,DC=local", &map()),
            Some(Role::Manager)
        );
    }

    #[test]
    fn an_unknown_or_missing_ou_is_rejected() {
        assert_eq!(
            role_for_dn("CN=Guest,OU=Contractors,DC=adver-tt,DC=local", &map()),
            None
        );
        assert_eq!(role_for_dn("CN=Root,DC=adver-tt,DC=local", &map()), None);
        assert_eq!(role_for_dn("", &map()), None);
    }
}
