# `just` runs on the host; every recipe body runs inside the devenv environment (SPEC-0001).
# The `--` is required by devenv 2.4: without it, `-euo` is read as a devenv option.
set script-interpreter := ['devenv', 'shell', '--', 'bash', '-euo', 'pipefail']

cluster := "fleetcore"
ns := "fleetcore"
node_image := "kindest/node:v1.37.0@sha256:a1ed56cfb0e7b93589bdf97c8cd566405a265939e3620fc4f5de89adff580ae5"

# Create the cluster and start everything: data stores, Connect with the connector, worker.
up: _cluster _images _secrets _deploy _register-connector

# End-to-end check (SPEC-0001): fresh data namespace, the scenario in phases, the view against the golden,
# then the replay from offset 0. Exits non-zero, naming the failed check, at the first divergence.
[script]
e2e: _cluster _images _drop-data _secrets _deploy
    kubectl -n {{ns}} create configmap e2e-scenario --from-file=e2e/scenario/
    "{{just_executable()}}" _run-phase phase-0 >/dev/null
    "{{just_executable()}}" _register-connector
    bash e2e/scripts/wait-converged.sh s-0
    "{{just_executable()}}" _run-phase phase-1 >/dev/null
    bash e2e/scripts/wait-converged.sh s-1
    stats=$("{{just_executable()}}" _run-phase phase-2 | tail -1)
    bash e2e/scripts/wait-converged.sh s-2
    echo "phase-2 writer: $stats"
    [ "$(jq -r .refusedUpdates <<<"$stats")" -gt 0 ] || { echo "FAILED: refusedUpdates > 0 in phase 2" >&2; exit 1; }
    # The stale update that bypasses the guard must be in the database, or the worker had nothing old to ignore.
    row=$(kubectl -n {{ns}} exec postgres-0 -- psql -U postgres -d fleet -tAc "select state from vehicles where vehicle_id = 'v-05'")
    [ "$row" = MAINTENANCE ] || { echo "FAILED: stale update of v-05 written to the database in phase 2" >&2; exit 1; }
    bash e2e/scripts/export-cache.sh --without-position-id > .devenv/e2e-view.tsv
    diff e2e/expected-view.tsv .devenv/e2e-view.tsv || { echo "FAILED: view = golden (e2e/expected-view.tsv)" >&2; exit 1; }
    echo "view = golden"
    bash e2e/scripts/replay.sh
    echo "e2e passed"

# Replay from offset 0 over the running environment (ADR-0003): A = B (re-consume) and A = C (rebuild).
[script]
replay:
    bash e2e/scripts/replay.sh

# Position writer in `run` mode over the running environment (case §2.1): `just load 50 1000` inserts 1000
# positions at 50/s, with out-of-order and duplicate injection. Same seed, same sequence.
[script]
load rate="10" count="200" seed="1":
    kubectl -n {{ns}} delete job writers-load --ignore-not-found --wait=true >/dev/null
    sed -e 's/__PHASE__/load/g' \
      -e 's|args: .*|args: ["run", "--seed", "{{seed}}", "--positions-per-second", "{{rate}}", "--count", "{{count}}", "--out-of-order-positions", "--duplicate-positions"]|' \
      deploy/k8s/writers-job.yaml | kubectl apply -f -
    kubectl -n {{ns}} wait --for=condition=complete job/writers-load --timeout=600s \
      || { kubectl -n {{ns}} logs job/writers-load; exit 1; }
    kubectl -n {{ns}} logs job/writers-load | tail -1

# Delete the cluster (and every volume in it).
[script]
down:
    kind delete cluster --name {{cluster}} --kubeconfig "$KUBECONFIG"

# Unit and integration tests (integration tests need Docker).
[script]
test:
    dotnet test --solution NsTech.VehicleCache.slnx

[script]
_cluster:
    mkdir -p "$(dirname "$KUBECONFIG")"
    # grep without -q reads all of kind's output: with -q and pipefail, an early exit can fail kind with SIGPIPE.
    if ! kind get clusters | grep -x {{cluster}} >/dev/null; then
      kind create cluster --name {{cluster}} --image {{node_image}} --kubeconfig "$KUBECONFIG" --wait 120s
    fi
    kind export kubeconfig --name {{cluster}} --kubeconfig "$KUBECONFIG"

[script]
_images:
    devspace build --namespace {{ns}}

[script]
_secrets:
    kubectl apply -f deploy/k8s/namespace.yaml
    if ! kubectl -n {{ns}} get secret fleetcore-credentials >/dev/null 2>&1; then
      # Passwords go through stdin (printf is a shell builtin), never in a process argument list.
      printf 'postgres-password=%s\ndebezium-password=%s\nwriter-password=%s\n' \
        "$(openssl rand -hex 16)" "$(openssl rand -hex 16)" "$(openssl rand -hex 16)" \
        | kubectl -n {{ns}} create secret generic fleetcore-credentials --from-env-file=/dev/stdin
    fi

[script]
_deploy:
    kubectl -n {{ns}} create configmap postgres-init --from-file=init.sh=deploy/postgres/init.sh \
      --dry-run=client -o yaml | kubectl apply -f -
    devspace deploy --namespace {{ns}} --skip-build
    # Generous: the first run pulls about 1.3 GB of images (Connect alone is over 800 MB).
    kubectl -n {{ns}} rollout status statefulset/postgres --timeout=900s
    kubectl -n {{ns}} rollout status statefulset/kafka --timeout=900s
    kubectl -n {{ns}} rollout status statefulset/valkey --timeout=900s
    kubectl -n {{ns}} rollout status deployment/connect --timeout=900s
    kubectl -n {{ns}} rollout status deployment/worker --timeout=900s

[script]
_register-connector:
    kubectl -n {{ns}} exec -i deploy/connect -- curl -sS --fail-with-body -X PUT \
      -H 'Content-Type: application/json' --data @- \
      http://localhost:8083/connectors/fleet/config < deploy/connector/fleet.json
    echo
    for _ in $(seq 1 60); do
      s=$(kubectl -n {{ns}} exec deploy/connect -- curl -s http://localhost:8083/connectors/fleet/status \
        | jq -r '.connector.state + "/" + (.tasks[0].state // "none")')
      echo "connector fleet: $s"
      [ "$s" = "RUNNING/RUNNING" ] && exit 0
      sleep 2
    done
    echo "connector fleet did not reach RUNNING" >&2
    exit 1

# Every run starts with no rows, no slot, no offsets and an empty cache (SPEC-0001). Never TRUNCATE:
# Debezium skips truncates by default and the cache would not be cleared.
[script]
_drop-data:
    kubectl delete namespace {{ns}} --ignore-not-found --wait=true --timeout=300s

# One writers Job per phase (backoffLimit 0); a failed Job fails the caller. Prints the writer's stats line.
[script]
_run-phase phase:
    sed 's/__PHASE__/{{phase}}/g' deploy/k8s/writers-job.yaml | kubectl apply -f - >&2
    s=/
    for _ in $(seq 1 60); do
      s=$(kubectl -n {{ns}} get job writers-{{phase}} -o jsonpath='{.status.succeeded}/{.status.failed}')
      case "$s" in
        1/*) break ;;
        */1) kubectl -n {{ns}} logs job/writers-{{phase}} >&2; echo "FAILED: writers job {{phase}}" >&2; exit 1 ;;
      esac
      sleep 2
    done
    [ "${s%%/*}" = 1 ] || { echo "FAILED: writers job {{phase}} did not finish in 120 s" >&2; exit 1; }
    kubectl -n {{ns}} logs job/writers-{{phase}} | tail -1
