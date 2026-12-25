# Chaos test

90 s of transfers from 20 clients, all three locking strategies mixed, while 13 API instances and SQL Server (once) were SIGKILLed. 2026-12-25, Darwin arm64.

| | |
|---|---:|
| Transfers acknowledged (201/200) | 17141 |
| Transfers refused for insufficient funds (422) | 2477 |
| Requests the client gave up on after 50 s of retries | 0 |
| Transfers in the database (incl. setup deposits) | 17181 |
| Money deposited / money in customer accounts at the end | 80000.00 / 80000.00 |
| Sum of all ledger entries / of all balances | 0.00 / 0.00 |

| Check | Violations |
|---|---:|
| Acknowledged transfers missing from the database | 0 |
| Acknowledged transfers stored under a different id | 0 |
| Refused transfers that were written anyway | 0 |
| Idempotency keys written more than once | 0 |
| Transfers whose entries do not sum to zero | 0 |
| Accounts whose balance differs from their entries | 0 |
| Customer accounts with a negative balance | 0 |
| Unexpected 4xx answers | 0 |

**Result: PASS**
