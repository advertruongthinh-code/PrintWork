#include <krb5.h>
#include <stdio.h>
#include <string.h>

/*
 * Returns 0 when the KDC issues a ticket for the password, 1 when the
 * credential is rejected (wrong password or unknown principal), and 2 for any
 * other failure. Keeping the classification in C avoids depending on numeric
 * error codes from Rust.
 */
int pw_check(const char *principal, const char *password, char *err, size_t errlen) {
    krb5_context ctx = NULL;
    krb5_principal princ = NULL;
    krb5_creds creds;
    krb5_get_init_creds_opt *opt = NULL;
    krb5_error_code rc;
    int result;

    if (errlen > 0) {
        err[0] = '\0';
    }

    rc = krb5_init_context(&ctx);
    if (rc != 0) {
        snprintf(err, errlen, "krb5_init_context rc=%d", (int)rc);
        return 2;
    }
    rc = krb5_parse_name(ctx, principal, &princ);
    if (rc != 0) {
        snprintf(err, errlen, "krb5_parse_name rc=%d", (int)rc);
        krb5_free_context(ctx);
        return 2;
    }
    memset(&creds, 0, sizeof(creds));
    rc = krb5_get_init_creds_opt_alloc(ctx, &opt);
    if (rc != 0) {
        snprintf(err, errlen, "krb5_get_init_creds_opt_alloc rc=%d", (int)rc);
        krb5_free_principal(ctx, princ);
        krb5_free_context(ctx);
        return 2;
    }

    rc = krb5_get_init_creds_password(ctx, &creds, princ, password, NULL, NULL, 0, NULL, opt);
    if (rc == 0) {
        result = 0;
        /* creds lives on the stack: free its contents, not the struct. */
        krb5_free_cred_contents(ctx, &creds);
    } else if (rc == KRB5KDC_ERR_PREAUTH_FAILED || rc == KRB5KDC_ERR_C_PRINCIPAL_UNKNOWN) {
        result = 1;
    } else {
        const char *message = krb5_get_error_message(ctx, rc);
        snprintf(err, errlen, "%s", message != NULL ? message : "kerberos error");
        if (message != NULL) {
            krb5_free_error_message(ctx, message);
        }
        result = 2;
    }

    krb5_get_init_creds_opt_free(ctx, opt);
    krb5_free_principal(ctx, princ);
    krb5_free_context(ctx);
    return result;
}
