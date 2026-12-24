#!/usr/bin/env bash
# Sourced by the E2E scripts and harnesses that build: retry a build only when the .NET runtime itself crashed.
# shellcheck shell=bash

# build_retry DIR LOG COMMAND [ARG...]
#   Runs COMMAND from DIR, writing its output to LOG (overwriting it each attempt). When the runtime itself crashes
#   ("Internal CLR error", an abort exit at or above 128), it tries again, at most 3 retries. Any other failure returns
#   at once, leaving that attempt's output in LOG for the caller to show. Returns the last attempt's exit status.
build_retry() {
  local dir="$1" log="$2"
  shift 2
  local attempt=0 max=4 status
  while :; do
    attempt=$((attempt + 1))
    if (cd "$dir" && "$@") >"$log" 2>&1; then
      return 0
    else
      status=$?
    fi
    if (( attempt >= max )) || (( status < 128 )) || ! grep -q "Internal CLR error" "$log"; then
      return "$status"
    fi
    printf '  (the build crashed with an internal CLR error; attempt %d of %d, retrying)\n' "$attempt" "$((max - 1))" >&2
  done
}
