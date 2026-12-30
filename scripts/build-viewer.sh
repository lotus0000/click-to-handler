#!/usr/bin/env bash
# Builds the viewer into the collector's wwwroot, which the collector serves. Nothing is downloaded at run time.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
exec node "$root/scripts/build-viewer.mjs" "$@"
