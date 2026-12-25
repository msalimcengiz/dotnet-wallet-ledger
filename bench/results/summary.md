# Benchmark

32 concurrent clients, 30 s per run, 2 API instances behind nginx, one SQL Server. 2026-12-25, Darwin arm64.

### Low contention: random pairs out of 2000 accounts

| Strategy | Transfers/s | p50 ms | p95 ms | p99 ms | Retries per transfer | 503 (gave up) | Books |
|---|---:|---:|---:|---:|---:|---:|---|
| Optimistic | 813 | 31.1 | 57.2 | 81.8 | 0.03 | 0.00% | ok |
| Pessimistic | 1007 | 21.2 | 41.4 | 73.0 | 0.00 | 0.00% | ok |
| StoredProcedure | 1052 | 23.7 | 36.8 | 47.8 | 0.00 | 0.00% | ok |

### High contention: random pairs out of 8 accounts

| Strategy | Transfers/s | p50 ms | p95 ms | p99 ms | Retries per transfer | 503 (gave up) | Books |
|---|---:|---:|---:|---:|---:|---:|---|
| Optimistic | 320 | 26.9 | 420.7 | 537.3 | 1.85 | 9.11% | ok |
| Pessimistic | 678 | 11.3 | 176.8 | 285.4 | 0.00 | 0.00% | ok |
| StoredProcedure | 1116 | 10.0 | 98.1 | 150.3 | 0.00 | 0.00% | ok |

Rows written during the benchmark: 187,164 transfers, 374,328 ledger entries.
