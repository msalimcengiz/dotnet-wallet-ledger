"""Guided demo of dotnet-wallet-ledger. Run with `make demo`; demo/run.sh kills an API
instance between the two phases."""

import sys
import uuid
from concurrent.futures import ThreadPoolExecutor

from lib import done, http, note, ok, show, step

API = "http://gateway:8080"
TELLER = ("teller@ledger.local", "Teller-demo-only-1")   # seeded by docker-compose for local demos
STRATEGIES = ("Optimistic", "Pessimistic", "StoredProcedure")
STATE = "/tmp/demo.txt"


def login(email: str, password: str) -> str:
    return http("POST", f"{API}/auth/login", {"email": email, "password": password}).json()["accessToken"]


def call(method: str, path: str, token: str | None, body=None, key: str | None = None, strategy: str | None = None):
    headers = {}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if key:
        headers["Idempotency-Key"] = key
    if strategy:
        headers["X-Ledger-Strategy"] = strategy
    return http(method, f"{API}{path}", body, headers)


def transfer(token: str, src: str, dst: str, amount, key: str | None = None, strategy: str | None = None):
    return call("POST", "/transfers", token, {"fromAccountId": src, "toAccountId": dst, "amount": amount},
                key or str(uuid.uuid4()), strategy)


def new_user() -> str:
    email, password = f"demo-{uuid.uuid4().hex[:10]}@ledger.local", f"Demo-{uuid.uuid4().hex}"
    http("POST", f"{API}/auth/register", {"email": email, "password": password})
    return login(email, password)


def account(token: str, teller: str, balance: int = 0, currency: str = "TRY") -> str:
    id_ = call("POST", "/accounts", token, {"name": "demo", "currency": currency}).json()["id"]
    if balance:
        call("POST", "/deposits", teller, {"accountId": id_, "amount": balance}, str(uuid.uuid4()))
    return id_


def balance(token: str, id_: str):
    return call("GET", f"/accounts/{id_}", token).json()["balance"]


def basics() -> None:
    step("Sign up, log in, and get a JWT; without it the API answers 401")
    r = http("GET", f"{API}/accounts")
    ok(r.status == 401, "GET /accounts without a token → 401")
    alice, bob = new_user(), new_user()
    ok(alice.count(".") == 2, "POST /auth/register + /auth/login → a signed JWT")
    teller = login(*TELLER)

    step("Open accounts; only a teller can put money in")
    a = call("POST", "/accounts", alice, {"name": "Alice main", "currency": "TRY"}).json()["id"]
    b = call("POST", "/accounts", bob, {"name": "Bob main", "currency": "TRY"}).json()["id"]
    r = call("POST", "/deposits", alice, {"accountId": a, "amount": 1000}, "self-service")
    ok(r.status == 403, "Alice depositing into her own account → 403")
    r = call("POST", "/deposits", teller, {"accountId": a, "amount": 1000}, str(uuid.uuid4()))
    show(r)
    ok(r.status == 201 and balance(alice, a) == 1000, "teller deposit → 201, balance 1000 (a transfer out of the TRY treasury account)")

    step("A transfer is two ledger entries that sum to zero")
    r = transfer(alice, a, b, 250.75)
    show(r)
    ok(r.status == 201, "POST /transfers → 201")
    mine = call("GET", f"/accounts/{a}/statement", alice).json()["items"][0]
    theirs = call("GET", f"/accounts/{b}/statement", bob).json()["items"][0]
    note(f"Alice's statement: {mine['amount']} (balance {mine['balanceAfter']}) · Bob's: +{theirs['amount']} (balance {theirs['balanceAfter']})")
    ok(mine["amount"] + theirs["amount"] == 0 and mine["transferId"] == theirs["transferId"], "debit and credit belong to the same transfer and cancel out")
    ok(call("GET", f"/accounts/{a}", bob).status == 404, "Bob cannot look into Alice's account → 404")
    ok(transfer(bob, a, b, 1).status == 403, "Bob cannot send money out of Alice's account → 403")

    step("Sending the same request twice moves the money once (Idempotency-Key)")
    key = str(uuid.uuid4())
    first, second = transfer(alice, a, b, 100, key), transfer(alice, a, b, 100, key)
    ok(first.status == 201 and second.status == 200 and second.headers.get("idempotent-replayed") == "true",
       "first → 201, repeat → 200 with Idempotent-Replayed: true")
    ok(first.json()["id"] == second.json()["id"] and balance(alice, a) == 649.25, "same transfer id, balance went down once (649.25)")
    ok(transfer(alice, a, b, 999, key).status == 409, "same key with a different amount → 409")

    step("Business rules: no overdraft, no cross-currency transfer")
    usd = account(alice, teller, currency="USD")
    r = transfer(alice, a, b, 5000)
    show(r)
    ok(r.status == 422 and r.json()["code"] == "insufficient_funds", "5000 out of 649.25 → 422 insufficient_funds")
    r = transfer(alice, a, usd, 10)
    ok(r.status == 422 and r.json()["code"] == "currency_mismatch", "TRY → USD → 422 currency_mismatch")
    ok(balance(alice, a) == 649.25, "balance unchanged")

    step("30 withdrawals of 10 race for a balance of 100: exactly 10 win, with every locking strategy")
    for strategy in STRATEGIES:
        src, dst = account(alice, teller, 100), account(alice, teller)
        with ThreadPoolExecutor(30) as pool:
            statuses = list(pool.map(lambda _: settle(alice, src, dst, 10, strategy), range(30)))
        ok(statuses.count(201) == 10 and statuses.count(422) == 20 and balance(alice, src) == 0,
           f"{strategy}: 10 × 201, 20 × 422, balance 0 (never negative)")

    step("300 transfers in both directions between 6 accounts, 24 at a time")
    accounts = [account(alice, teller, 1000) for _ in range(6)]
    jobs = [(accounts[i % 6], accounts[(i * 5 + 1 + i // 6) % 6], 1 + (i * 37) % 300, STRATEGIES[i % 3]) for i in range(300)]
    jobs = [j for j in jobs if j[0] != j[1]]
    with ThreadPoolExecutor(24) as pool:
        statuses = list(pool.map(lambda j: settle(alice, *j), jobs))
    total = sum(balance(alice, id_) for id_ in accounts)
    ok(set(statuses) <= {201, 422}, f"{statuses.count(201)} completed, {statuses.count(422)} refused for insufficient funds, nothing else")
    ok(total == 6000, "the 6 accounts still hold 6000 in total")

    with open(STATE, "w") as f:
        f.write(f"{a} {b}")


def settle(token: str, src: str, dst: str, amount, strategy: str) -> int:
    """What a real client does: on 502/503 send the same request again with the same key."""
    key = str(uuid.uuid4())
    for _ in range(40):
        r = transfer(token, src, dst, amount, key, strategy)
        if r.status == 200:
            return 201
        if r.status not in (502, 503, 504):
            return r.status
    return r.status


def after_kill() -> None:
    step("One of the two API instances was just SIGKILLed; clients retry with the same key")
    alice, teller = new_user(), login(*TELLER)
    src, dst = account(alice, teller, 500), account(alice, teller)
    with ThreadPoolExecutor(10) as pool:
        statuses = list(pool.map(lambda _: settle(alice, src, dst, 5, "Pessimistic"), range(100)))
    ok(statuses.count(201) == 100, "100 transfers sent during the outage → all 100 completed")
    ok(balance(alice, src) == 0 and balance(alice, dst) == 500, "500 moved, not a kuruş more or less")

    step("The books balance")
    r = call("GET", "/admin/trial-balance", teller)
    show(r)
    t = r.json()
    ok(t["entriesSum"] == 0 and t["balancesSum"] == 0, "all ledger entries sum to 0; all balances (treasury included) sum to 0")
    ok(t["unbalancedTransfers"] == 0 and t["accountsOutOfSync"] == 0 and t["negativeAccounts"] == 0,
       "every transfer has two entries that cancel out; every balance equals its entries; no negative customer balance")

    step("Metrics for Prometheus")
    lines = [l for l in http("GET", f"{API}/metrics").body.decode().splitlines() if l.startswith("ledger_")]
    for line in lines[:6]:
        note(line)
    ok(any(l.startswith("ledger_transfers_total") for l in lines), "/metrics exposes transfers by strategy and outcome, and retries by reason")
    done(f"{t['transfers']} transfers, {t['entries']} ledger entries, books balanced")


if __name__ == "__main__":
    {"basics": basics, "after_kill": after_kill}[sys.argv[1]]()
