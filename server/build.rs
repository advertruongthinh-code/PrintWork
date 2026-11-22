#[cfg(target_os = "linux")]
fn main() {
    println!("cargo:rerun-if-changed=src/krb5_shim.c");
    cc::Build::new().file("src/krb5_shim.c").compile("krb5shim");
    println!("cargo:rustc-link-lib=krb5");
    println!("cargo:rustc-link-lib=gssapi_krb5");
}

#[cfg(not(target_os = "linux"))]
fn main() {}
