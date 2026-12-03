#!/usr/bin/env bash
set -Eeuo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.."

fixture=$(mktemp -d)
project="dataforge-gateway-test-$$"
export DATAFORGE_IMAGE_TAG=ci DATAFORGE_REGISTRY_PREFIX= DATAFORGE_GATEWAY_HOST=192.0.2.15
export POSTGRES_DB=fixture POSTGRES_USER=fixture POSTGRES_PASSWORD=fixture
export ADMIN_USERNAME=fixture ADMIN_PASSWORD=fixture INVITE_CODE=fixture DATAFORGE_SECRET=fixture
export DATAFORGE_POSTGRES_DIR="$fixture/postgres" DATAFORGE_RUNTIME_DIR_HOST="$fixture/runtime"
export DATAFORGE_MIGRATION_DIR="$fixture/migration"

# Exercise the production network model without a public listener, dependency containers, or ACME.
cat > "$fixture/isolated.yml" <<'YAML'
services:
  app:
    entrypoint: ["/bin/sleep"]
    command: ["infinity"]
    ports: !reset []
    volumes: !reset []
    depends_on: !reset {}
    healthcheck:
      disable: true
  gateway:
    entrypoint: ["/bin/sleep"]
    command: ["infinity"]
    ports: !reset []
    volumes: !reset []
networks:
  default:
    internal: true
  gateway-backend:
    internal: true
YAML

compose=(docker compose --project-name "$project" --env-file /dev/null
  -f compose.prod.yml -f deploy/compose.gateway.yml -f "$fixture/isolated.yml")
cleanup() {
  local result=$?
  if (( result != 0 )); then
    "${compose[@]}" ps -a >&2 || true
    docker network inspect "${project}_gateway-backend" >&2 || true
  fi
  "${compose[@]}" down -v >&2 || true
  rm -f -- "$fixture/isolated.yml"
  rmdir -- "$fixture"
}
trap cleanup EXIT

check_address() {
  local service=$1 expected=$2 id actual ports
  id=$("${compose[@]}" ps -q "$service")
  [[ -n "$id" ]] || { echo "$service did not start" >&2; return 1; }
  actual=$(docker inspect --format '{{with index .NetworkSettings.Networks "'"${project}_gateway-backend"'"}}{{.IPAddress}}{{end}}' "$id")
  [[ "$actual" == "$expected" ]] || { echo "$service backend IP is '$actual', wanted $expected" >&2; return 1; }
  ports=$(docker port "$id")
  [[ -z "$ports" ]] || { echo "$service unexpectedly published a host port" >&2; return 1; }
  echo "$service running at $actual on gateway-backend"
}

"${compose[@]}" config --format json | jq -e '
  (.networks | all(.internal == true)) and
  ([.services.app, .services.gateway] | all(
    .entrypoint == ["/bin/sleep"] and ((.ports // []) | length == 0)
  ))' >/dev/null
"${compose[@]}" up -d --no-build --pull never --no-deps app
"${compose[@]}" up -d --no-build --pull never --no-deps gateway
check_address app 172.30.73.3
check_address gateway 172.30.73.2
