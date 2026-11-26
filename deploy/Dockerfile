# Build stage: Kerberos + GSSAPI C shim and bindgen require Krb5/Clang headers.
FROM rust:slim AS build

RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        libkrb5-dev gcc libc6-dev pkg-config clang libclang-dev libsasl2-dev \
    && rm -rf /var/lib/apt/lists/*

ENV LIBGSSAPI_IMPL=mit
ENV LIBGSSAPI_PREFIX=/usr

WORKDIR /src
COPY Cargo.toml Cargo.lock VERSION ./
COPY crates ./crates
COPY server ./server

RUN libclang_file="$(find /usr/lib -name 'libclang*.so*' 2>/dev/null | head -n 1)" \
    && test -n "$libclang_file" \
    && export LIBCLANG_PATH="$(dirname "$libclang_file")" \
    && cargo build --release --manifest-path server/Cargo.toml --bins

# Runtime stage: minimal Debian Trixie image with MIT Kerberos, GSSAPI, smbclient, and sqlite3.
FROM debian:trixie-slim

ARG PRINTWORK_UID=1026
ARG PRINTWORK_GID=100

ENV TZ=Asia/Ho_Chi_Minh

RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        libkrb5-3 krb5-user libsasl2-modules-gssapi-mit smbclient sqlite3 ca-certificates curl tzdata \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /etc/ldap /etc/printwork /data /backup /updates /secrets /thumbs/ipc /thumbs/tmp /thumbs/cache \
    && chown -R ${PRINTWORK_UID}:${PRINTWORK_GID} /data /backup /thumbs/ipc /thumbs/tmp /thumbs/cache \
    && chmod 750 /data \
    && chmod 755 /etc/printwork /updates \
    && printf 'SASL_NOCANON on\n' >> /etc/ldap/ldap.conf

COPY --from=build /src/target/release/printwork-server /usr/local/bin/printwork-server
COPY --from=build /src/VERSION /etc/printwork/VERSION
RUN chmod 755 /usr/local/bin/printwork-server && chmod 644 /etc/printwork/VERSION

USER ${PRINTWORK_UID}:${PRINTWORK_GID}

EXPOSE 8080
HEALTHCHECK --interval=60s --timeout=5s --start-period=30s \
    CMD curl -fsS --connect-timeout 2 http://127.0.0.1:8080/api/health || exit 1

ENTRYPOINT ["/usr/local/bin/printwork-server"]
