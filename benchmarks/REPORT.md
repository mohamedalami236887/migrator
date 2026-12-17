# MIGRATOR benchmark report

[Project overview](../README.md) · [Reproduction instructions](README.md)

On this local synthetic workload, the 5,000-row batch gave the highest median throughput at each dataset size. For one million orders, I measured **13.63 seconds to transfer** and **5.77 seconds to verify**. All 27 measured trials passed the full comparison.

## Results

Each row summarizes three measured trials. Times are in seconds. The range shows the shortest and longest transfer for that configuration. Both memory columns are medians of the sampled peak working set of the corresponding MIGRATOR process, in MiB.

| Rows | Batch | Transfer | Transfer range | Rows/s | Verify | Transfer peak | Verify peak | Passed |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 100,000 | 500 | 6.90 | 6.42–7.00 | 14,483 | 4.06 | 67.1 | 65.1 | 3/3 |
| 100,000 | 1,000 | 5.58 | 5.39–5.85 | 17,917 | 4.08 | 73.9 | 65.0 | 3/3 |
| 100,000 | 5,000 | 5.23 | 5.20–5.34 | 19,122 | 4.10 | 72.6 | 64.9 | 3/3 |
| 500,000 | 500 | 13.35 | 12.71–13.68 | 37,445 | 4.50 | 68.4 | 65.5 | 3/3 |
| 500,000 | 1,000 | 10.08 | 9.72–10.32 | 49,579 | 4.27 | 72.4 | 65.4 | 3/3 |
| 500,000 | 5,000 | 8.73 | 8.58–8.76 | 57,257 | 4.72 | 72.6 | 65.4 | 3/3 |
| 1,000,000 | 500 | 20.52 | 20.27–22.06 | 48,743 | 5.87 | 67.3 | 65.6 | 3/3 |
| 1,000,000 | 1,000 | 16.73 | 16.71–16.98 | 59,778 | 5.90 | 72.4 | 65.5 | 3/3 |
| 1,000,000 | 5,000 | 13.63 | 13.45–13.86 | 73,366 | 5.77 | 71.6 | 65.5 | 3/3 |

## What changed with batch size

For one million rows, moving from 500 to 5,000 rows per batch reduced the number of data transactions from 2,000 to 200. Median transfer time fell by about 34%, while median peak working set rose by about 4.3 MiB. Fewer commits are one plausible contributor. The experiment didn't isolate commit latency from bulk copy or other costs.

At a fixed batch size of 5,000, the transfer peaks were 72.6, 72.6 and 71.6 MiB as the dataset grew tenfold. The reader reuses a bounded batch, so a larger row count needn't increase the number of rows held at once. Wider rows could give very different results.

Verification reads both tables independently of the transfer batch size. Its median peak working set stayed between 64.9 and 65.6 MiB across these configurations. Small timing differences between verification runs should be interpreted cautiously with only three repetitions.

## Measurement method

- **Fixture.** [orders.sql](orders.sql) generates a deterministic sequence of integer keys, customer references, regions, nullable variable-length Unicode descriptions, fixed-point amounts, booleans and timestamps with and without time zones. Larger datasets extend the same sequence. The runner checks the row count and runs discovery and preview once per size.
- **Isolation.** [Run.ps1](Run.ps1) creates a PostgreSQL database per size and a fresh LocalDB database for every trial. It applies the schema, starts with `init` and runs `verify --max-errors 0`. Suppressing details leaves the full comparison enabled. Each trial must start from an empty checkpoint and finish with the expected committed rows, batch count and final key. Verification must match the migration ID and expected counts.
- **Warm-up.** Each of the nine configurations gets one excluded warm-up. The three measured rounds rotate the order of batch sizes. Server caches stay enabled and each CLI invocation starts a fresh process.
- **Timing.** [Measurements.ps1](Measurements.ps1) times the Release CLI from launch to exit. Transfer includes startup, rediscovery, connections, checkpoint initialization, bulk writes and completion. Verification has a separate timer. Fixture setup, standalone discovery, preview, schema creation, cleanup and CSV output fall outside both timings. Fixed startup costs weigh more heavily on smaller datasets.
- **Memory.** The runner polls Windows `PeakWorkingSet64` about every 10 ms. A peak immediately before exit can be missed. Resident runtime and shared pages count toward the process working set. The measurements exclude PowerShell and both database servers. They do not measure managed heap allocations.
- **Aggregation.** Throughput is confirmed rows divided by transfer seconds for each trial. The runner takes each metric's median independently before rounding for display.

## Recorded environment and evidence

Run `06228b1158424a4f855a19393480718d` was recorded on 2026-12-17 UTC with .NET 10.0.16, Windows NT 10.0.26300.0, PostgreSQL 18.4 and SQL Server LocalDB 17.00.4025. The local run's `results.csv` contains 27 distinct migration IDs. All 45 metric medians in `medians.csv` agree with the corresponding groups of three raw measurements.

Generated run directories are excluded from Git. The [tracked CSV](results.csv) documents the column names only. The runner writes new measurements under `benchmarks/runs/<run-id>/`.

The files don't record CPU, RAM, disk configuration, source revision, server durability settings or background load. They also can't establish whether there were earlier aborted attempts. These results describe one local setup and workload. They don't predict production throughput.
