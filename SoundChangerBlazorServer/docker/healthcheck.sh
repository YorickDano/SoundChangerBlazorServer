#!/usr/bin/env bash
# Docker HEALTHCHECK without curl: plain HTTP/1.1 over bash /dev/tcp to the loopback listener.
# Empty Host (RFC 9112 §3.2) passes HostFiltering for any AllowedHosts (AllowEmptyHosts defaults to true).
set -euo pipefail
port="${ASPNETCORE_HTTP_PORTS:-8080}"
exec 3<>"/dev/tcp/127.0.0.1/${port%%;*}"
printf 'GET /health HTTP/1.1\r\nHost:\r\nConnection: close\r\n\r\n' >&3
head -n 1 <&3 | grep -q ' 200 '
