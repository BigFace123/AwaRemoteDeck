# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
ARG TARGETARCH
WORKDIR /src

RUN apk add --no-cache clang build-base zlib-dev

COPY RemoteDeck.slnx Directory.Build.props Directory.Packages.props ./
COPY src/RemoteDeck.Protocol/ ./src/RemoteDeck.Protocol/
COPY src/RemoteDeck.RelayServer/ ./src/RemoteDeck.RelayServer/

RUN case "${TARGETARCH}" in \
      amd64) RID="linux-musl-x64" ;; \
      arm64) RID="linux-musl-arm64" ;; \
      *) echo "Unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac && \
    dotnet publish src/RemoteDeck.RelayServer/RemoteDeck.RelayServer.csproj \
      -c Release \
      -r "${RID}" \
      -p:PublishAot=true \
      -p:StripSymbols=true \
      -p:InvariantGlobalization=true \
      -o /out

FROM alpine:3.21 AS runtime
RUN apk add --no-cache ca-certificates-bundle libssl3 zlib && \
    addgroup -g 10001 -S remotedeck && \
    adduser -u 10001 -S -G remotedeck -H -s /sbin/nologin remotedeck && \
    mkdir -p /app /data && \
    chown -R 10001:10001 /app /data

WORKDIR /data
COPY --from=build --chown=10001:10001 /out/RemoteDeck.RelayServer /app/RemoteDeck.RelayServer

ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=true \
    REMOTEDECK_CONFIG=/data/server.json \
    ASPNETCORE_URLS=http://0.0.0.0:9444

USER 10001:10001
VOLUME ["/data"]
EXPOSE 9444

HEALTHCHECK --interval=30s --timeout=5s --start-period=5s --retries=3 \
  CMD wget -qO- http://127.0.0.1:9444/healthz >/dev/null || exit 1

ENTRYPOINT ["/app/RemoteDeck.RelayServer"]
