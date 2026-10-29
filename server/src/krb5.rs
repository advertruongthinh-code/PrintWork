//! Kerberos password verification for the AD domain, Linux only.

use std::ffi::{CStr, CString, c_char, c_int};

use crate::auth::{AuthError, CredentialVerifier};

unsafe extern "C" {
    fn pw_check(
        principal: *const c_char,
        password: *const c_char,
        err: *mut c_char,
        errlen: usize,
    ) -> c_int;
}

pub struct Krb5Verifier {
    realm: String,
}

impl Krb5Verifier {
    pub fn new(realm: impl Into<String>) -> Self {
        Self {
            realm: realm.into(),
        }
    }
}

impl CredentialVerifier for Krb5Verifier {
    fn verify(&self, username: &str, password: &str) -> Result<bool, AuthError> {
        let principal = CString::new(format!("{username}@{}", self.realm))
            .map_err(|error| AuthError::DirectoryUnavailable(error.to_string()))?;
        let password = CString::new(password)
            .map_err(|_| AuthError::InvalidCredentials)?;
        let mut buffer = [0 as c_char; 512];

        let result = unsafe {
            pw_check(
                principal.as_ptr(),
                password.as_ptr(),
                buffer.as_mut_ptr(),
                buffer.len(),
            )
        };
        match result {
            0 => Ok(true),
            1 => Ok(false),
            _ => {
                let message = unsafe { CStr::from_ptr(buffer.as_ptr()) }
                    .to_string_lossy()
                    .into_owned();
                Err(AuthError::DirectoryUnavailable(message))
            }
        }
    }
}
