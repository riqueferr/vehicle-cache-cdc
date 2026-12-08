#!/usr/bin/env bash
# Usage: wait-converged.sh [sentinel-vehicle-id]
# Converged (ADR-0003): the sentinel has state and position in Valkey, and the group's committed offset is
# the end of the log in every partition of both topics. Gives up after 180 s with a non-zero exit code.
set -euo pipefail
. "$(dirname "$0")/lib.sh"
sentinel=${1:-}
deadline=$((SECONDS + 180))
while [ "$SECONDS" -lt "$deadline" ]; do
  if [ -n "$sentinel" ]; then
    seen=$(valkey HMGET "vehicle:$sentinel" state recorded_at | grep -c . || true)
    if [ "$seen" != 2 ]; then sleep 3; continue; fi
  fi
  if group_at -1; then echo "converged${sentinel:+ ($sentinel)}"; exit 0; fi
  sleep 3
done
echo "FAILED: not converged after 180 s${sentinel:+ (sentinel $sentinel)}" >&2
exit 1
