#!/usr/bin/env bash
# Usage: export-cache.sh [--without-position-id]
# Reads the cache as an outside reader would: SCAN vehicle:*, one HGETALL per key.
# Output: key<TAB>field<TAB>value lines, sorted byte-wise so the order does not depend on the locale.
set -euo pipefail
. "$(dirname "$0")/lib.sh"
kubectl -n "$NS" exec statefulset/valkey -- sh -c '
  valkey-cli --scan --pattern "vehicle:*" | sort -u | while IFS= read -r key; do
    valkey-cli HGETALL "$key" | while IFS= read -r field && IFS= read -r value; do
      printf "%s\t%s\t%s\n" "$key" "$field" "$value"
    done
  done' \
  | if [ "${1:-}" = --without-position-id ]; then awk -F '\t' '$2 != "position_id"'; else cat; fi \
  | LC_ALL=C sort -u
