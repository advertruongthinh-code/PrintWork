#!/bin/sh
set -eu

: "${PRINTWORK_REALM:=ADVER-TT.LOCAL}"
: "${PRINTWORK_KDC:=nas.adver-tt.local}"
: "${PRINTWORK_PRINCIPAL:=printwork-svc}"
: "${PRINTWORK_KEYTAB:=/config/printwork.keytab}"
: "${PRINTWORK_CONFIG:=/config/printwork.toml}"

PRINCIPAL="$PRINTWORK_PRINCIPAL@$PRINTWORK_REALM"
LOWER_REALM=$(printf '%s' "$PRINTWORK_REALM" | tr '[:upper:]' '[:lower:]')

# The container carries no site krb5.conf: derive it from the environment so
# the image stays portable between the NAS and a test machine.
cat > /etc/krb5.conf <<EOF
[libdefaults]
    default_realm = $PRINTWORK_REALM
    dns_lookup_realm = false
    dns_lookup_kdc = false
    rdns = false
    forwardable = true
[realms]
    $PRINTWORK_REALM = {
        kdc = $PRINTWORK_KDC
        admin_server = $PRINTWORK_KDC
    }
[domain_realm]
    .$LOWER_REALM = $PRINTWORK_REALM
EOF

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
