# Shared by the e2e scripts. Runs inside the devenv shell (kubectl, KUBECONFIG).
NS=fleetcore
GROUP=vehicle-cache
TOPICS="fleet.public.vehicles fleet.public.positions"
KAFKA_BIN=/opt/kafka/bin

valkey() { kubectl -n "$NS" exec statefulset/valkey -- valkey-cli "$@"; }
kafka() { local tool=$1; shift; kubectl -n "$NS" exec kafka-0 -- "$KAFKA_BIN/$tool" --bootstrap-server localhost:9092 "$@"; }

# topic:partition:offset lines; $1 = -1 (end of log) or -2 (start of log).
log_offsets() { local t; for t in $TOPICS; do kafka kafka-get-offsets.sh --topic "$t" --time "$1" || return 1; done; }

# topic:partition:current lines for the group; "-" when the partition has no committed offset.
group_offsets() {
  kafka kafka-consumer-groups.sh --describe --group "$GROUP" 2>/dev/null \
    | awk -v topics=" $TOPICS " 'index(topics, " " $2 " ") { print $2 ":" $3 ":" $4 }'
}

# True when every partition's committed offset equals the given log offsets ($1 = -1 or -2).
# A partition whose end of log is 0 never gets a commit and is skipped (ADR-0003).
group_at() {
  local want have line t p o c
  want=$(log_offsets "$1") || return 1
  # Both topics must be listed: an empty or partial answer would pass the loop below without checking anything.
  for t in $TOPICS; do grep -q "^$t:" <<<"$want" || return 1; done
  have=$(group_offsets) || return 1
  for line in $want; do
    IFS=: read -r t p o <<<"$line"
    if [ "$1" = -1 ] && [ "$o" = 0 ]; then continue; fi
    c=$(grep -m1 "^$t:$p:" <<<"$have" | cut -d: -f3)
    [ "$c" = "$o" ] || return 1
  done
}

stop_worker() {
  kubectl -n "$NS" scale deployment/worker --replicas=0 >/dev/null
  kubectl -n "$NS" wait --for=delete pod -l app=worker --timeout=120s >/dev/null
}

start_worker() {
  kubectl -n "$NS" scale deployment/worker --replicas=1 >/dev/null
  kubectl -n "$NS" rollout status deployment/worker --timeout=120s >/dev/null
}
