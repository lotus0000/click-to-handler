#!/usr/bin/env bash
# The "Create Order" demo with real processes: Postgres in Docker (a dependency of the sample only — click-to-handler needs
# no Docker), the collector, MinimalApiSample and its React app. Ctrl+C stops everything.
#
#   scripts/demo.sh
#   CLICK_TO_HANDLER_PUBLIC_BASE=https://code.example.com/absproxy scripts/demo.sh   # through code-server's /absproxy/<port>/
#   scripts/demo.sh --check                                                   # start, verify, stop
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
if ! command -v node > /dev/null 2>&1; then
  echo "demo: Node 22.12+ (22 or 24 LTS) is missing; install it from https://nodejs.org/" >&2
  exit 1
fi
exec node "$root/scripts/demo.mjs" "$@"
