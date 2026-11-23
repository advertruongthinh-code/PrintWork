#include <gssapi/gssapi_krb5.h>
#include <krb5.h>
#include <stdio.h>
#include <string.h>

/*
 * Acquire a Kerberos TGT into an isolated MEMORY:<uuid> ccache and bind it to
 * the calling OS thread for GSSAPI/LDAP.
 *
 * Returns:
 *   0 = success (caller must call pw_krb5_release_memory_ccache on the same thread)
 *   1 = invalid credentials / unknown principal / expired key
 *   2 = account revoked or locked in AD KDC
 *   3 = KDC or library failure (details written to err)
 */
int pw_krb5_acquire_memory_ccache(
    const char *principal,
    const char *password,
    const char *ccache_name,
    char *err,
    size_t errlen
) {
    krb5_context ctx = NULL;
    krb5_principal princ = NULL;
    krb5_creds creds;
    krb5_get_init_creds_opt *opt = NULL;
    krb5_ccache ccache = NULL;
    krb5_error_code rc;
    OM_uint32 minor = 0;
    OM_uint32 major = 0;
    int result = 3;

    if (errlen > 0) {
        err[0] = '\0';
    }
    memset(&creds, 0, sizeof(creds));

    rc = krb5_init_context(&ctx);
    if (rc != 0) {
        if (errlen > 0) {
            snprintf(err, errlen, "krb5_init_context rc=%d", (int)rc);
        }
        return 3;
    }

    rc = krb5_parse_name(ctx, principal, &princ);
    if (rc != 0) {
        if (errlen > 0) {
            snprintf(err, errlen, "krb5_parse_name rc=%d", (int)rc);
        }
        krb5_free_context(ctx);
        return 3;
    }

    rc = krb5_get_init_creds_opt_alloc(ctx, &opt);
    if (rc != 0) {
        if (errlen > 0) {
            snprintf(err, errlen, "krb5_get_init_creds_opt_alloc rc=%d", (int)rc);
        }
        krb5_free_principal(ctx, princ);
        krb5_free_context(ctx);
        return 3;
    }

    rc = krb5_get_init_creds_password(ctx, &creds, princ, password, NULL, NULL, 0, NULL, opt);
    if (rc == 0) {
        rc = krb5_cc_resolve(ctx, ccache_name, &ccache);
        if (rc == 0) {
            rc = krb5_cc_initialize(ctx, ccache, princ);
        }
        if (rc == 0) {
            rc = krb5_cc_store_cred(ctx, ccache, &creds);
        }
        if (rc == 0) {
            if (ccache != NULL) {
                krb5_cc_close(ctx, ccache);
                ccache = NULL;
            }
            major = gss_krb5_ccache_name(&minor, ccache_name, NULL);
            if (GSS_ERROR(major)) {
                if (errlen > 0) {
                    snprintf(err, errlen, "gss_krb5_ccache_name failed major=%u minor=%u", major, minor);
                }
                gss_krb5_ccache_name(&minor, NULL, NULL);
                if (krb5_cc_resolve(ctx, ccache_name, &ccache) == 0 && ccache != NULL) {
                    krb5_cc_destroy(ctx, ccache);
                    ccache = NULL;
                }
                result = 3;
            } else {
                result = 0;
            }
        } else {
            const char *message = krb5_get_error_message(ctx, rc);
            if (errlen > 0) {
                snprintf(err, errlen, "%s", message != NULL ? message : "ccache error");
            }
            if (message != NULL) {
                krb5_free_error_message(ctx, message);
            }
            if (ccache != NULL) {
                krb5_cc_destroy(ctx, ccache);
                ccache = NULL;
            }
            result = 3;
        }
        krb5_free_cred_contents(ctx, &creds);
    } else if (
        rc == KRB5KDC_ERR_PREAUTH_FAILED
        || rc == KRB5KDC_ERR_C_PRINCIPAL_UNKNOWN
        || rc == KRB5KDC_ERR_KEY_EXP
    ) {
        result = 1;
    } else if (rc == KRB5KDC_ERR_CLIENT_REVOKED) {
        result = 2;
    } else {
        const char *message = krb5_get_error_message(ctx, rc);
        if (errlen > 0) {
            snprintf(err, errlen, "%s", message != NULL ? message : "kerberos error");
        }
        if (message != NULL) {
            krb5_free_error_message(ctx, message);
        }
        result = 3;
    }

    if (opt != NULL) {
        krb5_get_init_creds_opt_free(ctx, opt);
    }
    if (princ != NULL) {
        krb5_free_principal(ctx, princ);
    }
    krb5_free_context(ctx);
    return result;
}

void pw_krb5_release_memory_ccache(const char *ccache_name) {
    OM_uint32 minor = 0;
    krb5_context ctx = NULL;
    krb5_ccache ccache = NULL;

    gss_krb5_ccache_name(&minor, NULL, NULL);

    if (ccache_name != NULL && krb5_init_context(&ctx) == 0) {
        if (krb5_cc_resolve(ctx, ccache_name, &ccache) == 0 && ccache != NULL) {
            krb5_cc_destroy(ctx, ccache);
        }
        krb5_free_context(ctx);
    }
}
