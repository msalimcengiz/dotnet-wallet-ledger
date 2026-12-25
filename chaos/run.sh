#!/usr/bin/env bash
# Chaos test for the ledger.
#
# Sends transfers for DURATION seconds (all three locking strategies mixed) while SIGKILLing
# an API instance every few seconds and SQL Server itself once. Clients retry with the same
# Idempotency-Key. Afterwards the script audits the database:
#   - every acknowledged transfer exists, exactly once, under the id the client was given
#   - no refused transfer was written
#   - no idempotency key was written twice
#   - every transfer has exactly two entries that sum to zero
#   - every balance equals the sum of that account's entries, and no customer balance is negative
#   - the whole ledger sums to zero (no money created or lost)
set -euo pipefail
cd "$(dirname "$0")/.."

DURATION=${DURATION:-90}
RESULTS="$PWD/chaos/results"
mkdir -p "$RESULTS"
SA_PASSWORD=${MSSQL_SA_PASSWORD:-Local-demo-only-1}

sql() { docker compose exec -T sqlserver /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P "$SA_PASSWORD" -d Ledger -h -1 -W -s ' ' -Q "set nocount on; $1"; }
num() { sql "$1" | tr -d '[:space:]'; }

docker compose down -v --remove-orphans >/dev/null 2>&1 || true
docker compose up -d --build --wait >/dev/null
echo "stack up; load for ${DURATION}s"

docker run --rm --network ledger_default -v "$PWD/chaos:/scripts:ro" \
  -e DURATION="${DURATION}s" grafana/k6:1.2.3 run --quiet /scripts/load.js \
  2> >(grep -oE '(READY|ACK|REJECT|GAVEUP|UNEXPECTED) [0-9a-f-]+( [0-9a-f-]+)?' > "$RESULTS/log.txt") &
K6=$!
for _ in $(seq 1 60); do grep -q '^READY' "$RESULTS/log.txt" 2>/dev/null && break; sleep 1; done

kills=0
db_killed=no
end=$((SECONDS + DURATION - 10))
while [ $SECONDS -lt $end ]; do
  sleep 6
  ids=($(docker compose ps -q api))
  if [ ${#ids[@]} -gt 0 ]; then
    victim=${ids[$((RANDOM % ${#ids[@]}))]}
    docker kill -s KILL "$victim" >/dev/null 2>&1 && kills=$((kills + 1))
    ( sleep 2; docker start "$victim" >/dev/null 2>&1 || true ) &
  fi
  if [ "$db_killed" = no ] && [ $SECONDS -gt $((end - DURATION / 2)) ]; then
    echo "killing SQL Server"
    docker compose kill -s KILL sqlserver >/dev/null
    sleep 4
    docker compose start sqlserver >/dev/null
    db_killed=yes
  fi
done
wait $K6 || true
wait
echo "load finished; SIGKILLed $kills API instances and SQL Server once"
docker compose up -d --wait >/dev/null 2>&1

sql "select IdempotencyKey, lower(convert(char(36), Id)) from Transfers" > "$RESULTS/transfers.txt"
unbalanced=$(num "select count(*) from (select TransferId from LedgerEntries group by TransferId having sum(Amount) <> 0 or count(*) <> 2) x")
out_of_sync=$(num "select count(*) from Accounts a where a.Balance <> coalesce((select sum(e.Amount) from LedgerEntries e where e.AccountId = a.Id), 0)")
negative=$(num "select count(*) from Accounts where IsSystem = 0 and Balance < 0")
ledger_sum=$(num "select cast(coalesce(sum(Amount), 0) as decimal(19,2)) from LedgerEntries")
balance_sum=$(num "select cast(coalesce(sum(Balance), 0) as decimal(19,2)) from Accounts")
customer_money=$(num "select cast(sum(Balance) as decimal(19,2)) from Accounts where IsSystem = 0")
deposited=$(num "select cast(-sum(Balance) as decimal(19,2)) from Accounts where IsSystem = 1")

python3 - "$RESULTS" "$DURATION" "$kills" "$unbalanced" "$out_of_sync" "$negative" "$ledger_sum" "$balance_sum" "$customer_money" "$deposited" <<'PY'
import collections, datetime, platform, sys
results, duration, kills, unbalanced, out_of_sync, negative, ledger_sum, balance_sum, customer_money, deposited = sys.argv[1:]
log = collections.defaultdict(list)
for line in open(f"{results}/log.txt"):
    kind, *rest = line.split()
    log[kind].append(rest)
written = collections.Counter()
ids = {}
for line in open(f"{results}/transfers.txt"):
    parts = line.split()
    if len(parts) == 2:
        written[parts[0]] += 1
        ids[parts[0]] = parts[1]
acked = {k: i for k, i in log["ACK"]}
rejected = {r[0] for r in log["REJECT"]}
checks = [
    ("Acknowledged transfers missing from the database", sum(1 for k in acked if k not in written)),
    ("Acknowledged transfers stored under a different id", sum(1 for k, i in acked.items() if k in ids and ids[k] != i)),
    ("Refused transfers that were written anyway", sum(1 for k in rejected if k in written)),
    ("Idempotency keys written more than once", sum(1 for c in written.values() if c > 1)),
    ("Transfers whose entries do not sum to zero", int(unbalanced)),
    ("Accounts whose balance differs from their entries", int(out_of_sync)),
    ("Customer accounts with a negative balance", int(negative)),
    ("Unexpected 4xx answers", len(log["UNEXPECTED"])),
]
money_ok = float(ledger_sum) == 0 and float(balance_sum) == 0 and float(customer_money) == float(deposited)
ok = all(v == 0 for _, v in checks) and money_ok and len(acked) > 0
gave_up = len(log["GAVEUP"])
lines = [
    "# Chaos test", "",
    f"{duration} s of transfers from 20 clients, all three locking strategies mixed, while {kills} API instances "
    f"and SQL Server (once) were SIGKILLed. {datetime.datetime.now(datetime.timezone.utc):%Y-%m-%d}, {platform.system()} {platform.machine()}.", "",
    "| | |", "|---|---:|",
    f"| Transfers acknowledged (201/200) | {len(acked)} |",
    f"| Transfers refused for insufficient funds (422) | {len(rejected)} |",
    f"| Requests the client gave up on after 50 s of retries | {gave_up} |",
    f"| Transfers in the database (incl. setup deposits) | {sum(written.values())} |",
    f"| Money deposited / money in customer accounts at the end | {float(deposited):.2f} / {float(customer_money):.2f} |",
    f"| Sum of all ledger entries / of all balances | {float(ledger_sum):.2f} / {float(balance_sum):.2f} |", "",
    "| Check | Violations |", "|---|---:|",
    *[f"| {name} | {value} |" for name, value in checks], "",
    f"**Result: {'PASS' if ok else 'FAIL'}**", "",
]
open(f"{results}/chaos.md", "w").write("\n".join(lines))
print("\n".join(lines))
sys.exit(0 if ok else 1)
PY
