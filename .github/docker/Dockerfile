# Fork image: hotio runtime (s6, PUID/PGID, alpine/musl) with /app/bin replaced
# by our own linux-musl-x64 build from this repo's homelab branch.
FROM ghcr.io/hotio/lidarr:latest

ARG VERSION=dev

RUN rm -rf /app/bin
COPY Lidarr/ /app/bin/
RUN printf 'PackageVersion=%s\nPackageAuthor=[hardstylejunkie](https://github.com/hardstylejunkie/lidarr-fork)\nUpdateMethod=Docker\nBranch=homelab\n' "$VERSION" > /app/package_info && \
    chmod -R u=rwX,go=rX /app/bin && \
    chmod +x /app/bin/Lidarr
