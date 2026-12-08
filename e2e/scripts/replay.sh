#!/usr/bin/env bash
# Replay from offset 0 (ADR-0003), steps 2-4: A = cache now, B = after re-consuming over it,
# C = after rebuilding from an empty cache. Requires A = B and A = C. Every failed check prints its name.
set -euo pipefail
. "$(dirname "$0")/lib.sh"
dir=$(dirname "$0")
out=$(mktemp -d)
trap 'start_worker || true; rm -rf "$out"' EXIT

check() { echo "FAILED: $1" >&2; exit 1; }

reset_offsets() {
  for _ in $(seq 1 40); do
    state=$(kafka kafka-consumer-groups.sh --describe --group "$GROUP" --state 2>/dev/null | awk 'NR > 1 && $0 != "" { print $(NF-1) }' | tail -1) || state=""
    [ "$state" = Empty ] && break
    sleep 3
  done
  [ "$state" = Empty ] || check "consumer group empty before reset (state: ${state:-unknown})"
  local args=""; for t in $TOPICS; do args="$args --topic $t"; done
  kafka kafka-consumer-groups.sh --group "$GROUP" --reset-offsets --to-earliest $args --execute >/dev/null
  group_at -2 || check "offsets at the start of the log after reset"
}

bash "$dir/wait-converged.sh"
stop_worker
bash "$dir/export-cache.sh" > "$out/A"
[ -s "$out/A" ] || check "cache not empty before replay"

echo "replay: re-consume over the existing cache"
reset_offsets
start_worker
bash "$dir/wait-converged.sh"
stop_worker
bash "$dir/export-cache.sh" > "$out/B"
diff "$out/A" "$out/B" || check "A = B (re-consume over the existing cache)"

echo "replay: rebuild from an empty cache"
kubectl -n "$NS" exec statefulset/valkey -- sh -c 'valkey-cli --scan --pattern "vehicle:*" | xargs -r valkey-cli DEL' >/dev/null
[ -z "$(valkey --scan --pattern 'vehicle:*')" ] || check "cache empty after deleting vehicle:*"
reset_offsets
start_worker
bash "$dir/wait-converged.sh"
stop_worker
bash "$dir/export-cache.sh" > "$out/C"
diff "$out/A" "$out/C" || check "A = C (rebuild from offset 0)"

echo "replay: A = B = C ($(wc -l < "$out/A") lines)"
