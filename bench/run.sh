#!/usr/bin/env bash
# Compares the three ways this service takes its locks, on the same data and the same load:
#
#   low contention:   VUS clients, transfers between random pairs of LOW_ACCOUNTS accounts
#   high contention:  the same clients on only HOT_ACCOUNTS accounts, so most requests collide
#
# After every run the trial balance is checked: a strategy that is fast but loses money fails here.
set -euo pipefail
cd "$(dirname "$0")/.."

VUS=${VUS:-32}
DURATION=${DURATION:-30}
LOW_ACCOUNTS=${LOW_ACCOUNTS:-2000}
HOT_ACCOUNTS=${HOT_ACCOUNTS:-8}
STRATEGIES=${STRATEGIES:-"Optimistic Pessimistic StoredProcedure"}
RESULTS="$PWD/bench/results"
mkdir -p "$RESULTS"
SA_PASSWORD=${MSSQL_SA_PASSWORD:-Local-demo-only-1}

sql() { docker compose exec -T sqlserver /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$SA_PASSWORD" -d Ledger -h -1 -W -s ' ' -Q "set nocount on; $1"; }
k6() {  # name strategy accounts duration
  docker run --rm --network ledger_default -v "$PWD/bench:/scripts:ro" -v "$RESULTS:/results" \
    -e NAME="$1" -e STRATEGY="$2" -e ACCOUNTS="$3" -e DURATION="${4}s" -e VUS="$VUS" \
    grafana/k6:1.2.3 run --quiet /scripts/load.js >/dev/null
}
books() {  # prints "ok" when the ledger is consistent
  sql "select case when (select coalesce(sum(Amount),0) from LedgerEntries) = 0
         and (select coalesce(sum(Balance),0) from Accounts) = 0
         and not exists (select 1 from Accounts where IsSystem = 0 and Balance < 0)
         and not exists (select 1 from LedgerEntries group by TransferId having sum(Amount) <> 0 or count(*) <> 2)
         and not exists (select 1 from Accounts a where a.Balance <> coalesce((select sum(e.Amount) from LedgerEntries e where e.AccountId = a.Id), 0))
       then 'ok' else 'BROKEN' end" | tr -d '[:space:]'
}
row() {  # label json-name
  python3 - "$RESULTS/$2.json" "$1" <<'PY'
import json, sys
m = json.load(open(sys.argv[1]))["metrics"]
d, n = m["http_req_duration"]["values"], m["iterations"]["values"]
ok = m["checks"]["values"]["passes"]
retries = m.get("transfer_retries", {}).get("values", {}).get("count", 0)
busy = m.get("transfer_busy", {}).get("values", {}).get("rate", 0)
print(f'| {sys.argv[2]} | {ok / n["count"] * n["rate"]:.0f} | {d["med"]:.1f} | {d["p(95)"]:.1f} | {d["p(99)"]:.1f} | {retries / max(ok, 1):.2f} | {busy * 100:.2f}% |', end="")
PY
}

docker compose down -v --remove-orphans >/dev/null 2>&1 || true
docker compose up -d --build --wait >/dev/null
echo "stack up; warming up"
for s in $STRATEGIES; do k6 warmup "$s" 50 5; done

table() {  # title accounts prefix
  echo "### $1"
  echo
  echo "| Strategy | Transfers/s | p50 ms | p95 ms | p99 ms | Retries per transfer | 503 (gave up) | Books |"
  echo "|---|---:|---:|---:|---:|---:|---:|---|"
  for s in $STRATEGIES; do
    echo "  $3 $s: $VUS clients, $2 accounts, ${DURATION}s" >&2
    k6 "$3-$s" "$s" "$2" "$DURATION"
    echo "$(row "$s" "$3-$s") $(books) |"
  done
  echo
}

{
  echo "# Benchmark"
  echo
  echo "$VUS concurrent clients, ${DURATION} s per run, 2 API instances behind nginx, one SQL Server. $(date -u +%Y-%m-%d), $(uname -sm)."
  echo
  table "Low contention: random pairs out of $LOW_ACCOUNTS accounts" "$LOW_ACCOUNTS" low
  table "High contention: random pairs out of $HOT_ACCOUNTS accounts" "$HOT_ACCOUNTS" hot
  echo "Rows written during the benchmark: $(sql "select format(count(*), 'N0') from Transfers" | tr -d '[:space:]') transfers, $(sql "select format(count(*), 'N0') from LedgerEntries" | tr -d '[:space:]') ledger entries."
} > "$RESULTS/summary.md"

cat "$RESULTS/summary.md"
grep -q BROKEN "$RESULTS/summary.md" && { echo "the books do not balance" >&2; exit 1; }
exit 0
