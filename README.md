# dotnet-wallet-ledger

[![ci](https://github.com/msalimcengiz/dotnet-wallet-ledger/actions/workflows/ci.yml/badge.svg)](https://github.com/msalimcengiz/dotnet-wallet-ledger/actions/workflows/ci.yml)

A double-entry wallet ledger on **.NET 10 / ASP.NET Core** and **SQL Server**. Money moves between accounts through an HTTP API, and the books stay correct when requests race, are sent twice, or the process dies halfway:

- every transfer is two ledger entries that sum to zero, written in one transaction
- an `Idempotency-Key` makes retries safe, enforced by a unique index
- balances can never go negative, under any interleaving
- the same transfer is implemented three ways (EF Core optimistic, EF Core pessimistic, a T-SQL stored procedure) and the three are benchmarked against each other

The guarantees are checked by tests against a real SQL Server, and by a chaos run that kills the API and the database under load and then audits every row.

## Try it in 3 minutes

**You need:** Docker with Compose v2, and `make`. The .NET SDK runs in a container.

SQL Server has no arm64 image. On Apple Silicon it runs under Rosetta: Docker Desktop does this by default; with Colima start it with `colima start --vz-rosetta`.

```bash
git clone https://github.com/msalimcengiz/dotnet-wallet-ledger && cd dotnet-wallet-ledger
make demo    # fresh stack, 10 checked steps (below); the first run builds the image
make test    # 26 unit + 27 integration tests (real SQL Server via Testcontainers); or `dotnet test` with the .NET 10 SDK
make bench   # the three locking strategies, low and high contention (~5 min)
make chaos   # SIGKILL the API and SQL Server under load, then audit the books
make down
```

`make demo` prints each step and fails if something does not behave as described:

| # | Step | What is checked |
|---|---|---|
| 1 | Sign up and log in | no token → 401; login returns a signed JWT |
| 2 | Open accounts, deposit | a customer cannot deposit (403); a teller can |
| 3 | Transfer | debit and credit entries belong to one transfer and cancel out; other users get 404 / 403 |
| 4 | Send the same request twice | first 201, repeat 200 `Idempotent-Replayed: true`, money moved once; same key with another amount → 409 |
| 5 | Business rules | overdraft → 422 `insufficient_funds`; TRY → USD → 422 `currency_mismatch` |
| 6 | 30 withdrawals of 10 race for 100 | exactly 10 succeed and 20 get 422, with each of the three strategies |
| 7 | 300 transfers in both directions between 6 accounts | only 201 and 422; the accounts still hold 6000 |
| 8 | One API instance is SIGKILLed | 100 transfers sent during the outage all complete, exactly once |
| 9 | Trial balance | all entries sum to 0, every balance equals its entries, no negative balance |
| 10 | Metrics | `/metrics` has transfers by strategy and outcome, retries by reason |

After `make up`: API docs at http://localhost:8095/scalar, sample requests in [requests.http](requests.http).

## API

| | |
|---|---|
| `POST /auth/register`, `POST /auth/login` | ASP.NET Core Identity users; login returns a JWT (HS256, 60 min) |
| `POST /accounts`, `GET /accounts`, `GET /accounts/{id}` | accounts in TRY, USD or EUR |
| `GET /accounts/{id}/statement?before=&limit=` | ledger entries, newest first, keyset pagination |
| `POST /transfers` | needs `Idempotency-Key`; 201, or 200 for a replay |
| `GET /transfers/{id}` | visible to the sender and the owners of both accounts |
| `POST /deposits` | role `teller`; a transfer out of the currency's treasury account |
| `GET /admin/trial-balance` | role `teller`; the audit query |
| `/healthz`, `/readyz`, `/metrics`, `/openapi/v1.json`, `/scalar` | liveness, readiness (checks SQL Server), Prometheus, OpenAPI |

Errors are RFC 9457 problem documents with a stable `code` (`insufficient_funds`, `currency_mismatch`, `idempotency_key_reused`, `validation_failed`, `busy`, ...). A 503 means nothing was written and carries `Retry-After`; the client can send the same key again.

## Three ways to take the locks

The same request can be executed by any of the three; `Ledger__DefaultStrategy` picks one. They write identical rows.

| Strategy | How | Round trips | Locks held for |
|---|---|---:|---:|
| `Optimistic` | EF Core. Read both accounts without locks, then `UPDATE ... WHERE Id = @id AND RowVersion = @read`. If another transfer got there first no row matches, EF throws `DbUpdateConcurrencyException`, and the handler retries with fresh data (jittered backoff, 8 attempts, then 503). | 5 | 3 |
| `Pessimistic` | EF Core in an explicit transaction. `SELECT ... WITH (UPDLOCK, ROWLOCK)` on both rows first, smaller id first, so opposite transfers queue instead of deadlocking. | 5 | 4 |
| `StoredProcedure` | Dapper calls `dbo.usp_Transfer`: lock, check, update, insert, commit inside SQL Server. | 1 | less than 1 |

Round trips are counted after a pre-check that all three share (one query: has this key been used, do both accounts exist). "Locks held for" is how many of those round trips pass between the first row lock and the commit.

Reads (statements, balances, trial balance) are hand-written SQL through Dapper, straight into DTOs.

## Benchmark

`make bench`: 32 concurrent clients, 30 s per run, 2 API instances behind nginx, one SQL Server. Run on a MacBook (Apple M4) with SQL Server under Rosetta emulation, so read the numbers as a comparison between strategies, not as absolute capacity.

**Low contention** (random pairs out of 2000 accounts)

| Strategy | Transfers/s | p50 ms | p95 ms | p99 ms | Retries per transfer | 503 | Books |
|---|---:|---:|---:|---:|---:|---:|---|
| Optimistic | 813 | 31.1 | 57.2 | 81.8 | 0.03 | 0.00% | ok |
| Pessimistic | 1007 | 21.2 | 41.4 | 73.0 | 0.00 | 0.00% | ok |
| StoredProcedure | 1052 | 23.7 | 36.8 | 47.8 | 0.00 | 0.00% | ok |

**High contention** (the same clients on only 8 accounts)

| Strategy | Transfers/s | p50 ms | p95 ms | p99 ms | Retries per transfer | 503 | Books |
|---|---:|---:|---:|---:|---:|---:|---|
| Optimistic | 320 | 26.9 | 420.7 | 537.3 | 1.85 | 9.11% | ok |
| Pessimistic | 678 | 11.3 | 176.8 | 285.4 | 0.00 | 0.00% | ok |
| StoredProcedure | 1116 | 10.0 | 98.1 | 150.3 | 0.00 | 0.00% | ok |

What the numbers say:

- With little contention the three are within 25% of each other. Optimistic locking pays for its extra round trips, not for conflicts.
- On hot accounts optimistic locking collapses: each transfer is attempted almost three times and 9% of requests use up their retry budget. Queueing on a row lock is cheaper than redoing the work.
- The stored procedure takes and releases its locks inside one call, where the pessimistic path holds them across four round trips, so it is the only one that does not slow down when accounts are hot.
- "Books: ok" is the trial balance after each run. A strategy that was fast but lost money would fail the benchmark.

The service defaults to `Pessimistic`: it never returns 503 under contention and keeps the rules in C#, where they are unit-tested.

## Chaos test

`make chaos` sends transfers from 20 clients for 90 s, mixing all three strategies, while an API instance is SIGKILLed every 6 s and SQL Server itself once. Clients retry with the same `Idempotency-Key`. Then the script audits the database. Last run:

| | |
|---|---:|
| Transfers acknowledged | 17141 |
| Transfers refused for insufficient funds | 2477 |
| Requests the client gave up on | 0 |
| API instances SIGKILLed / SQL Server SIGKILLed | 13 / 1 |
| Money deposited / in customer accounts at the end | 80000.00 / 80000.00 |

| Check | Violations |
|---|---:|
| Acknowledged transfers missing from the database | 0 |
| Acknowledged transfers stored under a different id | 0 |
| Refused transfers that were written anyway | 0 |
| Idempotency keys written more than once | 0 |
| Transfers whose entries do not sum to zero | 0 |
| Accounts whose balance differs from their entries | 0 |
| Customer accounts with a negative balance | 0 |

## How each failure is handled

| Failure | What happens |
|---|---|
| Two transfers race for the same balance | rowversion check or row lock; the loser re-reads and is refused with 422 if the money is gone |
| Client retries after a timeout | the unique index on `(InitiatedBy, IdempotencyKey)` rejects the second insert; the API returns the first transfer |
| Two copies of the same request arrive at once | both may start; one commits, the other hits the unique index, rolls back and returns the winner's result |
| Same key, different body | 409 `idempotency_key_reused` |
| Process dies between commit and response | the client's retry finds the committed transfer by its key |
| Process dies mid-transaction | SQL Server rolls the open transaction back; nothing half-written |
| Deadlock (error 1205) or dropped connection | translated to a transient failure and retried with the same transfer id |
| SQL Server down | 503 + `Retry-After`; `/readyz` fails so the instance leaves the load balancer |
| A bug in every code path above | `CHECK ([IsSystem] = 1 OR [Balance] >= 0)` on the table still refuses an overdraft |

### Bugs the tests caught

- **Deadlock in the optimistic path.** The first version saved everything in one `SaveChanges`. EF Core sends that as one batch and checks the row counts afterwards, so a request that had already lost the rowversion race went on to run its INSERT. The INSERT's foreign-key check waited on the winner's account lock while the winner waited on the loser's index key. SQL Server's deadlock monitor can take 5 s to notice, so the concurrency test took 22 s. The deadlock graph from the `system_health` session showed the cycle. Saving the balances first and the transfer rows second, in one transaction, removed it: the same test now takes 1 s, and the benchmark shows zero deadlock retries.
- **EF Core wraps deadlocks twice.** Error 1205 arrives as `InvalidOperationException → DbUpdateException → SqlException`. Looking only at `InnerException` missed it and returned 500.
- **Replay returned a different timestamp.** Dapper sends `DateTime` as the legacy `datetime` type, which rounds to 3.33 ms, so the stored procedure path stored a slightly different `CreatedAt` than it returned. The parameter is now declared `datetime2`.
- **Two strategies, two lock orders.** `Guid.CompareTo` and SQL Server's `uniqueidentifier` ordering disagree, so the C# "smaller id first" and the procedure's "smaller id first" were different orders and could deadlock against each other. The C# side now compares with `SqlGuid`.

## Tests

| | |
|---|---|
| Unit (26) | domain rules (entries sum to zero, overdraft, currencies, amount precision); the handler's retry, replay and authorization logic against fakes |
| Integration (27) | the real API in-process against SQL Server in Testcontainers: auth, authorization, every business rule under each strategy, idempotent replay, statement pagination |
| Concurrency (part of integration) | racing withdrawals never overdraw; 20 copies of one request apply once; 300 opposite transfers keep the trial balance at zero. Each runs under all three strategies |

## Run it

```bash
make up                                  # gateway http://localhost:8095, SQL Server localhost:14331
docker compose --profile observability up -d prometheus   # http://localhost:9095
LEDGER_STRATEGY=Optimistic make up       # change the default strategy
make k8s-validate                        # render deploy/k8s with kustomize and validate it
```

Configuration is environment variables (`ConnectionStrings__Ledger`, `Jwt__SigningKey`, `Ledger__DefaultStrategy`, `Ledger__MaxAttempts`). The passwords and signing key in `docker-compose.yml` are throwaway demo values; `deploy/k8s` reads the real ones from a Secret. Migrations run as a one-shot container (`--migrate`): a compose service locally, a Job on Kubernetes.

## Layout

```
src/Ledger.Domain           Account, Transfer, LedgerEntry and the rules; no dependencies
src/Ledger.Application      commands, handlers, validators, ports (ITransferExecutor, ILedgerQueries)
src/Ledger.Infrastructure   EF Core model and migrations, the three executors, Dapper queries, SQL error mapping
src/Ledger.Api              minimal API endpoints, Identity + JWT, problem details, OpenTelemetry metrics
tests/                      xUnit unit tests; integration tests with Testcontainers
bench/ chaos/ demo/         k6 load scripts and the scripts behind make bench / chaos / demo
deploy/                     nginx gateway config, Prometheus config, Kubernetes manifests
```

Stack: .NET 10, C# 14, ASP.NET Core minimal APIs, EF Core 10, Dapper, SQL Server 2025, ASP.NET Core Identity, FluentValidation, Serilog, OpenTelemetry, xUnit, Testcontainers, k6, Docker, GitHub Actions.

## License

MIT
