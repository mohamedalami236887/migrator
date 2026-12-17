# MIGRATOR benchmark report

**Status** — Pending a complete measured run.

Record the run date, code revision, CPU, RAM, storage, Windows build, .NET runtime, PostgreSQL and SQL Server versions, server locations, durability settings and background workload.

Link the raw results.csv and medians.csv. Record the number of measured repetitions and confirm one excluded warm-up per configuration. Report verification passes out of total trials and disclose any aborted attempts.

## Median results

| Rows | Batch | Init s | Rows/s | Verify s | Init peak MiB | Verify peak MiB | Verified runs |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100000 | 500 | | | | | | |
| 100000 | 1000 | | | | | | |
| 100000 | 5000 | | | | | | |
| 500000 | 500 | | | | | | |
| 500000 | 1000 | | | | | | |
| 500000 | 5000 | | | | | | |
| 1000000 | 500 | | | | | | |
| 1000000 | 1000 | | | | | | |
| 1000000 | 5000 | | | | | | |

## Interpretation

Describe the throughput and memory trade-off within each dataset. Include run-to-run variation from the raw CSV and explain anomalies. Timings include CLI startup. Memory is sampled MIGRATOR process peak working set only. These results apply to deterministic synthetic orders, warmed servers and the tested machine.
