# Build stage: the GSSAPI client needs Krb5 headers, a C compiler and libclang
# for bindgen. These do not ship in the runtime image.
FROM rust:slim AS build

RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        libkrb5-dev gcc libc6-dev pkg-config clang libclang-dev \
    && rm -rf /var/lib/apt/lists/*

ENV LIBGSSAPI_IMPL=mit
ENV LIBGSSAPI_PREFIX=/usr
ENV LIBCLANG_PATH=/usr/lib/llvm-19/lib

WORKDIR /src
COPY server ./server
RUN cargo build --release --manifest-path server/Cargo.toml --bins

FROM debian:trixie-slim

RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        libkrb5-3 krb5-user libsasl2-modules-gssapi-mit ca-certificates curl tzdata \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /src/server/target/release/printwork-server /usr/local/bin/printwork-server
COPY container/entrypoint.sh /usr/local/bin/entrypoint.sh
RUN chmod 755 /usr/local/bin/entrypoint.sh

EXPOSE 8080
HEALTHCHECK --interval=60s --timeout=5s --start-period=30s \
    CMD curl -fsS http://127.0.0.1:8080/healthz || exit 1

ENTRYPOINT ["/usr/local/bin/entrypoint.sh"]
