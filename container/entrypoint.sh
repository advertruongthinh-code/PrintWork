#!/bin/sh
set -eu

: "${PRINTWORK_REALM:=ADVER-TT.LOCAL}"
: "${PRINTWORK_PRINCIPAL:=printwork-svc}"
: "${PRINTWORK_KEYTAB:=/config/printwork.keytab}"
: "${PRINTWORK_CONFIG:=/config/printwork.toml}"

PRINCIPAL="$PRINTWORK_PRINCIPAL@$PRINTWORK_REALM"

# The AD adapter binds LDAP with the default credential cache, so the ticket
# must exist before the server starts.
kinit -k -t "$PRINTWORK_KEYTAB" "$PRINCIPAL"

# Renew in the background; a failed renewal falls back to a fresh kinit.
(
    while sleep 21600; do
        kinit -R "$PRINCIPAL" 2>/dev/null || kinit -k -t "$PRINTWORK_KEYTAB" "$PRINCIPAL" || exit 1
    done
) &

exec printwork-server "$PRINTWORK_CONFIG"
