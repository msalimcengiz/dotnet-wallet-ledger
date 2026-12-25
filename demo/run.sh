#!/usr/bin/env bash
# Guided demo: builds and starts two API instances, the gateway and SQL Server, walks through
# the main behaviours and checks each one. Needs only Docker. The first run builds the image
# and pulls SQL Server (a few minutes); later runs take about a minute.
set -euo pipefail
cd "$(dirname "$0")/.."

STATE="$PWD/.demo-state"   # inside the project: Docker Desktop/Colima only share the home directory
rm -rf "$STATE" && mkdir -p "$STATE" && echo 1 > "$STATE/next_step"
py() {
  docker run --rm --network ledger_default -v "$PWD/demo:/demo:ro" -v "$STATE:/tmp" -w /demo \
    -e DEMO_STEP="$(cat "$STATE/next_step")" python:3.13-alpine python -u demo.py "$1"
}
quiet() { "$@" >/dev/null 2>&1; }

echo "Building and starting 2× API, the gateway and SQL Server (fresh data)…"
quiet docker compose down -v
quiet docker compose up -d --build --wait
py basics
echo 8 > "$STATE/next_step"

victim=$(docker compose ps -q api | head -1)
quiet docker kill -s KILL "$victim"
py after_kill
quiet docker start "$victim"
rm -rf "$STATE"
echo "Explore: API docs http://localhost:8095/scalar · requests.http · stop → make down"
