#!/usr/bin/env bash
# Deploys an overlay of the generated AwesomeApp on an msa-infrastructure cluster and
# follows an example through the gateway, API, RabbitMQ, worker, PostgreSQL and Valkey.
# The images must already be in the cluster's registry. production has no secrets of its
# own, so test local first.
# Usage: e2e.sh <project folder> <overlay> <gateway ip>
set -euo pipefail

project=$1 overlay=$2 gateway_ip=$3
namespace=awesome-app
host=awesome-app.kube.internal

work=$(mktemp -d)
events_pid=
cleanup() {
  [[ -z $events_pid ]] || kill "$events_pid" 2>/dev/null || true
  rm -rf "$work"
}
trap cleanup EXIT

step() { printf '\033[36m==> %s\033[0m\n' "$*"; }

request() {
  curl -sS --max-time 10 --cacert "$work/ca.crt" --resolve "$host:443:$gateway_ip" "$@"
}

# eventually <description> <command...>: retries for two minutes.
eventually() {
  local description=$1 deadline=$((SECONDS + 120))
  shift
  until "$@" >"$work/attempt" 2>&1; do
    if ((SECONDS >= deadline)); then
      echo "Timed out: $description. Last attempt:" >&2
      tail -n 20 "$work/attempt" >&2
      return 1
    fi
    sleep 2
  done
  echo "ok: $description"
}

expect_status() {
  local expected=$1 status
  shift
  status=$(request -o "$work/body" -w '%{http_code}' "$@") || return 1
  if [[ $status != "$expected" ]]; then
    echo "Expected HTTP $expected, got $status: $(head -c 2000 "$work/body")" >&2
    return 1
  fi
}

find_example() {
  request -f "https://$host/api/example" >"$work/collection" || return 1
  cat "$work/collection"
  jq -er --arg name "$name" '[.[] | select(.name == $name)] | if length == 1 then .[0].id else null end' \
    "$work/collection" >"$work/id"
}

has_description() {
  request -f "https://$host/api/example/$id" >"$work/details" || return 1
  cat "$work/details"
  jq -e --arg description "$1" '.description == $description' "$work/details" >/dev/null
}

has_telemetry() {
  kubectl -n observability logs deployment/otel-collector --since-time="$started" >"$work/telemetry" || return 1
  grep -q "service.name=$1" "$work/telemetry"
}

step "Deploying overlays/$overlay"
started=$(date -u +%Y-%m-%dT%H:%M:%SZ)
kubectl kustomize "$project/k8s/overlays/$overlay" |
  sed -e 's/{{REGISTRY}}/registry:5000/g' -e 's/{{IMAGE_TAG}}/latest/g' |
  kubectl apply -f -
kubectl -n "$namespace" wait --for=condition=Ready --timeout=120s \
  user.rabbitmq.com/awesome-app-rabbitmq permission.rabbitmq.com/awesome-app-rabbitmq
for workload in $(kubectl -n "$namespace" get statefulsets,deployments -o name); do
  kubectl -n "$namespace" rollout status "$workload" --timeout=300s
done

step 'Testing through the gateway'
kubectl -n cert-manager get secret local-ca -o jsonpath='{.data.ca\.crt}' | base64 -d >"$work/ca.crt"
eventually 'the web app responds' expect_status 200 "https://$host/"
grep -q '<app-root>' "$work/body"
eventually 'the API responds' expect_status 200 "https://$host/api/example"

request -N --max-time 600 "https://$host/api/events" >"$work/events" 2>/dev/null &
events_pid=$!

correlation_id=$(cat /proc/sys/kernel/random/uuid)
name="e2e-$correlation_id"
expect_status 202 "https://$host/api/example" --json \
  "{\"correlationId\":\"$correlation_id\",\"name\":\"$name\",\"description\":\"created\",\"exampleValueObject\":{\"code\":\"E2E\",\"value\":1}}"
eventually 'the created example appears' find_example
id=$(<"$work/id")
eventually 'the created example has its details' has_description created
eventually 'the browser gets the created event' grep -q "$correlation_id" "$work/events"

update_id=$(cat /proc/sys/kernel/random/uuid)
expect_status 202 -X PUT "https://$host/api/example/$id" --json \
  "{\"correlationId\":\"$update_id\",\"description\":\"updated\",\"exampleValueObject\":{\"code\":\"E2E\",\"value\":2}}"
eventually 'the updated example has its new details' has_description updated
eventually 'the browser gets the updated event' grep -q "$update_id" "$work/events"

step 'Checking telemetry'
eventually 'the collector receives telemetry from the API' has_telemetry Awesome.App.Api
eventually 'the collector receives telemetry from the worker' has_telemetry Awesome.App.Worker

step "overlays/$overlay works"
