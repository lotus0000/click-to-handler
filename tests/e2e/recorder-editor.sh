#!/usr/bin/env bash
# Stands in for code-server in the E2E suite: records the arguments the collector passes, opens nothing.
mkdir -p "$(dirname "${CLICK_TO_HANDLER_RECORDER_FILE:?}")"
printf '%s\n' "$@" > "$CLICK_TO_HANDLER_RECORDER_FILE"
