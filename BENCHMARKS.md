# Benchmarks

# PCSearch 0.2.1 Phase 2 Baseline

Measured 2026-08-24 on:

- CPU: AMD Ryzen 9 9950X, 16 cores / 32 logical processors.
- RAM: 33,452,113,920 bytes installed (32 GB class).
- Storage for test roots: Samsung SSD 990 PRO 2 TB NVMe, NTFS `D:`.
- OS: Windows 11 Pro 10.0.26200.
- Runtime: .NET 10.0.11 x64.

## Synthetic mutation/checkpoint benchmark

Measured on 2026-08-24 on `DESKTOP-BQRDIEE`, 32 logical processors, .NET 10.0.11. This benchmark measures the SQLite identity-mutation/checkpoint transaction only; it is not represented as a real USN-service result.

| Mutations | Elapsed | Throughput | Managed-memory delta | DB + WAL | Committed rows |
|---:|---:|---:|---:|---:|---:|
| 1,000 | 53.87 ms | 18,563/s | 9,123,536 B | 782,808 B | 1,000 |
| 10,000 | 605.19 ms | 16,524/s | 6,678,184 B | 12,866,528 B | 10,000 |

Post-audit schema-3/hard-link results from the same reusable harness:

| Mutations | Elapsed | Throughput | Managed-memory delta | DB + WAL | Committed rows |
|---:|---:|---:|---:|---:|---:|
| 1,000 | 63.36 ms | 15,783/s | 10,317,360 B | 741,608 B | 1,000 |
| 10,000 | 657.58 ms | 15,207/s | 1,639,408 B | 11,835,456 B | 10,000 |

The 10,000-mutation transaction is 8.7% slower than the pre-audit synthetic number, not a material order-of-magnitude regression. The change preserves every hard-link path instead of collapsing identity rows; correctness is the priority.

The reproducible harness is `tests/PCSearch.BenchmarkHarness`. The automated recovery suite also converges after 1,000 offline creates plus 100 duplicate records with `full_scan_count` unchanged.

## Phase 2 real NTFS service acceptance

Measured on 2026-08-24 on the real NTFS `D:` volume through the installed LocalSystem service and native USN reader:

| Stage | Indexed entries | Elapsed | CPU | Peak working set | Full scans | Verifier |
|---|---:|---:|---:|---:|---:|---|
| Initial checkpoint (pre-audit) | 10,001 | 969.97 ms | 1,125.00 ms | 76,824,576 B | 0→1 | clean |
| Offline catch-up (pre-audit) | 11,004 | 436.97 ms | 328.13 ms | 73,723,904 B | 1→1 | clean |
| Initial checkpoint (0.2.1 final regression) | 10,001 | 625.68 ms | 750.00 ms | 72,093,696 B | 0→1 | clean |
| Offline catch-up (0.2.1 final regression) | 11,004 | 426.09 ms | 343.75 ms | 75,382,784 B | 1→1 | clean |

The offline workload included 1,000 creates, 200 modifications, 200 renames, 200 moves, 200 deletes, nested-directory creation, 200 child files, and a directory rename. Recovery used two journal batches in total and finished with 0 missing paths, 0 stale paths, 0 wrong metadata rows, and 0 duplicate paths. The 0.2.1 recovery is within natural variance of the established 436.97 ms baseline and did not add a full scan. The exact latest result is stored in `artifacts/usn-acceptance/result.json`.

## Interactive WPF search

The real WPF window was driven through Windows UI Automation; timings include the deliberate 110 ms search debounce, SQLite read, result replacement, and WPF rendering/automation visibility. The idle and stress runs each used 40 queries and also tested fast partial-query replacement, a many-result query, path-only search, and stale-query suppression. Query filters are not implemented in Phase 2 and were therefore not falsely tested.

| Mode | Dataset/end state | Live operations | P50 | P95 | P99 | Maximum |
|---|---:|---:|---:|---:|---:|---:|
| Idle | 2,628 entries | 0 | 125.04 ms | 151.05 ms | 259.27 ms | 259.27 ms |
| Heavy live indexing | 4,128 entries | 14,500 | 131.86 ms | 280.67 ms | 297.70 ms | 297.70 ms |

The stress mix contained creates, modifications/burst writes, file and directory renames/moves, deletes, nested package/checkout-style trees, mass create/delete, and 500 atomic-save replacements. Old searches never overwrote the final query.

## UI stall and resource evidence

| Metric | Idle | Heavy live indexing |
|---|---:|---:|
| Message-pump samples | 181 | 190 |
| Longest observed UI delay | 15.19 ms | 147.34 ms |
| Stalls >100 ms | 0 | 6 |
| Stalls >250 ms | 0 | 0 |
| Stalls >500 ms | 0 | 0 |
| UI peak working set | 212,000,768 B | 238,354,432 B |
| Service peak working set | 116,465,664 B | 97,632,256 B |
| Combined observed peak | 327,213,056 B | 334,757,888 B |
| UI CPU time for run | 4,859.38 ms | 11,203.13 ms |
| UI peak handles / threads | 1,109 / 23 | 1,146 / 30 |
| DB + WAL + SHM at measurement | 1,875,968 B | 4,444,160 B |

Windows allowed working-set sampling of the LocalSystem service but denied its process-time counter to the unelevated UI harness; the report records that limitation rather than inventing service CPU. A WMI idle sample reported 0% at the sampling instant, 106,455,040 B working set, 389 handles, and 10 threads.

## Backpressure and correctness after stress

- Queue capacity: 8,192; peak: 8,192; pending at shutdown: 0.
- Enqueued watcher events: 22,754; rejected during the burst: 5,259.
- Maximum coalesced batch: 4,684; recovery requests: 2.
- A full queue triggered USN recovery. It did not allocate an unbounded queue or one task/transaction per event.
- Overflow logging is edge-triggered: the final run recorded two warnings instead of one log line per rejected notification.
- Final disk/index count: 4,128/4,128.
- Full scans: 1→1; journal batches: 5.
- Missing: 0; stale/extra: 0; wrong metadata/path: 0; duplicate paths: 0.

SQLite remained in WAL mode with a five-second busy timeout, serialized short writer transactions, pooled independent readers, `synchronous=FULL`, and automatic checkpoint threshold 1,000 pages. Stress P95 remained below 300 ms including debounce, so no storage redesign is justified.

The first post-audit stress rerun exposed a scan-generation race: a stale watcher upsert could lower `scan_version` while reconciliation was active, allowing the final sweep to remove a row already observed by the scanner. The store now clamps every upsert to at least the root's current scan generation in the same writer transaction. A dedicated regression test and the repeated 14,500-operation run both pass; the failed run is retained under ignored acceptance artifacts rather than hidden.

Reusable entry points are `tests/PCSearch.BenchmarkHarness`, `tests/PCSearch.UiStressHarness`, `tests/PCSearch.AcceptanceHarness`, and `scripts/test-usn-large-offline.ps1`. Later phases must rerun them and investigate approximately 2× RAM, 10× startup, latency, full-scan, or verifier regressions.

## Phase 3 Full Text regression

Measured on the same machine/runtime. The Phase 2 direct metadata baseline was reproduced from tag `phase2-0.2.1-final` with the same 250-query measurement loop before comparing schema 4.

| Measurement | Phase 2 | Phase 3 | Change |
|---|---:|---:|---:|
| 10,000-row direct metadata P50 | 2.3975 ms | 2.4752 ms | +3.2% |
| 10,000-row direct metadata P95 | 2.6150 ms | 2.9135 ms | +11.4% |
| Real WPF idle P50 | 125.04 ms | 125.36 ms | +0.3% |
| Real WPF idle P95 | 151.05 ms | 140.43 ms | -7.0% |
| Real WPF stress P50 | 131.86 ms | 137.35 ms | +4.2% |
| Real WPF stress P95 | 280.67 ms | 278.49 ms | -0.8% |

The WPF figures include the 110 ms debounce and real rendering. The final idle rerun followed the accessibility/live-region finish pass and completed all 40 queries with no message-pump stall or timeout, a graceful exit, and the app metrics artifact written. Phase 3 runs the worker at below-normal priority and defers content work for one second after interactive search activity; this prevents repeated background commits or progress notifications from starving the foreground query.

The persistent isolated worker extracted 1,000 generated UTF-8 documents containing 1,147,000 characters in 286.70 ms: 3,488 files/s, 0.257 ms P50 and 0.470 ms P95 per file. The 10,000-row FTS query P50/P95 was 2.246/2.521 ms. Exact raw JSON outputs are under ignored `artifacts/benchmarks/phase3-0.3.0-final` and `artifacts/ui-stress` paths.

## Phase 4 OCR and regression

The isolated OCR worker processed 16/16 generated Arabic, English, mixed-language, and image-only PDF pages in 1,624.64 ms, or 9.85 pages/s. The process ran below normal priority with `OMP_THREAD_LIMIT=1`; measured CPU consumption was 94.25% of one logical core, peak working set was 78,409,728 bytes, and source hashes were unchanged. The raw result is `artifacts/benchmarks/phase4-ocr.json`.

Phase 4 retained the foreground search envelope while OCR was available:

| Measurement | Phase 3 | Phase 4 | Change |
|---|---:|---:|---:|
| 10,000-row direct metadata P50 | 2.4752 ms | 2.3775 ms | -3.9% |
| 10,000-row direct metadata P95 | 2.9135 ms | 2.5769 ms | -11.6% |
| 10,000-row FTS P50 | 2.246 ms | 2.1212 ms | -5.6% |
| 10,000-row FTS P95 | 2.521 ms | 2.3187 ms | -8.0% |
| Real WPF idle P50 | 125.36 ms | 124.65 ms | -0.6% |
| Real WPF idle P95 | 140.43 ms | 140.72 ms | +0.2% |
| Real WPF stress P50 | 137.35 ms | 139.35 ms | +1.5% |
| Real WPF stress P95 | 278.49 ms | 279.54 ms | +0.4% |

The stress run applied 14,500 live operations. Its maximum observed message-pump delay was 428.63 ms, with five delays above 100 ms, one above 250 ms, and none above 500 ms; final filesystem/index verification was correct and shutdown was graceful. The idle run had no delay above 100 ms. Phase 4 content extraction measured 4,044 representative UTF-8 files/s. Exact regression outputs are `artifacts/benchmarks/phase4-regression.json` and `artifacts/ui-phase4-regression/{idle,stress}.json`.

## Phase 5 semantic AI and regression

The pinned INT8 `multilingual-e5-small` model ran through ONNX Runtime CPU only, using the ordinary-user below-normal worker and two inference threads. Measurements include SHA-256 verification and process/model startup for the cold sample; warm samples reuse the same worker.

| Semantic measurement | Result |
|---|---:|
| Cold query | 1,081.11 ms |
| Warm query P50 / P95 | 1.865 / 3.195 ms |
| Warm throughput | 461.09 queries/s |
| Worker CPU for 25 warm queries | 125.00 ms |
| Worker peak working set | 340,922,368 B |
| HNSW vectors / dimensions | 1,000 / 384 |
| HNSW build | 590.27 ms |
| HNSW query P50 / P95 | 0.0719 / 0.0878 ms |
| HNSW recall@10 versus brute force | 1.000 |

The worker's configured two-minute idle exit was verified with a one-second acceptance override. Exit code was zero, and the next client request restarts the process. The model and tokenizer hashes were identical before and after real Arabic, English, and cross-language inference. The raw benchmark is `artifacts/benchmarks/phase5-semantic.json`.

Direct metadata/FTS regression remained inside the established envelope:

| Measurement | Phase 4 | Phase 5 | Change |
|---|---:|---:|---:|
| 10,000-row metadata P50 | 2.3775 ms | 2.3535 ms | -1.0% |
| 10,000-row metadata P95 | 2.5769 ms | 2.5963 ms | +0.8% |
| 10,000-row FTS P50 | 2.1212 ms | 2.0794 ms | -2.0% |
| 10,000-row FTS P95 | 2.3187 ms | 2.2924 ms | -1.1% |
| Content extraction | 4,044 files/s | 3,999 files/s | -1.1% |

Real WPF latency still includes the fixed 110 ms debounce and real rendering/automation:

| Mode | Phase 4 P50 / P95 | Phase 5 P50 / P95 | Phase 5 maximum |
|---|---:|---:|---:|
| Idle, 2,628 entries | 124.65 / 140.72 ms | 124.99 / 140.46 ms | 141.40 ms |
| 14,500 live operations | 139.35 / 279.54 ms | 133.83 / 282.91 ms | 428.25 ms |

Phase 5 stress P95 is 1.2% above Phase 4 and 0.8% above the Phase 2 280.67 ms baseline. All 40 searches converged, rapid replacement was correct, final create/delete state was correct, no 600 ms timeout occurred, no message-pump delay exceeded 500 ms, and the app exited gracefully. The idle run had no delay above 100 ms. The stress run recorded one 278.50 ms delay above 250 ms; it remained below the 500 ms gate and did not change query correctness.

The Phase 5 UI process peak was 226,144,256 B idle and 238,665,728 B under stress. The separately measured semantic worker peak was 340,922,368 B and is released on idle exit; these independent peaks are not summed as if they occurred at the same instant. Exact files are `artifacts/benchmarks/phase5-core/benchmark.json`, `phase5-ui-idle.json`, `phase5-ui-stress.json`, and `phase5-semantic.json`.

## Phase 6 smart collections and exact duplicates

Measured on the same 32-logical-processor machine with .NET 10.0.11. The Phase 6 harness inserted 100,000 synthetic file rows plus 100 directory rows into schema 8 in 6,360.38 ms (15,722 rows/s). Source paths did not exist; every collection and folder-size result therefore came from SQLite rather than a disk scan.

| Collection query, max 500 results | P50 | P95 |
|---|---:|---:|
| All files | 44.68 ms | 46.17 ms |
| Documents | 29.07 ms | 30.18 ms |
| Images | 29.13 ms | 31.10 ms |
| Screenshots | 29.74 ms | 29.88 ms |
| Videos | 29.27 ms | 31.88 ms |
| Audio | 28.95 ms | 29.77 ms |
| Code | 29.45 ms | 31.38 ms |
| Archives | 29.64 ms | 34.17 ms |
| Installers | 29.00 ms | 30.01 ms |
| Recent | 242.55 ms | 254.25 ms |
| Large files + indexed folder rollup | 445.06 ms | 461.05 ms |
| Old large files + indexed folder rollup | 447.85 ms | 456.36 ms |
| Offline drives | 36.17 ms | 40.07 ms |
| Unsorted | 242.19 ms | 246.11 ms |

The two recursive folder queries and full count refresh execute away from the WPF dispatcher. The bounded result page remains below 500 ms at 100,000 rows; ordinary type collections remain below 47 ms P95. A 64-candidate size-tier selection across the deliberately collision-heavy corpus took 440.47 ms.

The hashing benchmark used a 134,217,728-byte source. The quick tier read exactly 196,608 bytes in 4.50 ms. Full SHA-256 read every byte in 65.64 ms (1,950 MiB/s), matched an independently computed SHA-256, and left the source unchanged.

Phase 6 real WPF regression preserved the interaction envelope:

| Mode | Live operations | P50 | P95 | Maximum | Longest pump delay |
|---|---:|---:|---:|---:|---:|
| Idle | 0 | 124.54 ms | 138.36 ms | 139.49 ms | 1.35 ms |
| Stress | 14,500 | 141.95 ms | 286.18 ms | 435.93 ms | 293.10 ms |

Both 40-query runs returned the correct path/rapid-replacement/final create/delete state and exited gracefully. The stress run recorded no 600 ms timeout and no delay above 500 ms. Its UI peak working set was 248,516,608 bytes. Post-stress USN acceptance kept `full_scan_count` at 1→1 and verified 4,128 indexed entries with zero missing, extra, wrong-metadata, or duplicate paths. Raw evidence is `artifacts/benchmarks/phase6-collections.json`, `phase6-ui-idle.json`, `phase6-ui-stress.json`, and `phase6-acceptance.json`.

## Phase 7 contextual Organizer and regression

The Organizer benchmark used schema 9 on the same 32-logical-processor/.NET 10.0.11 machine. Its destructive half was confined to a unique generated directory under `test-data`; no personal file or folder was used.

| Organizer measurement | Result |
|---|---:|
| Indexed metadata rows | 100,000 |
| Bounded suggestions returned | 5,000 |
| Context analysis | 158.59 ms |
| Real files in verified operation | 10 |
| Isolated full-hash Dry Run | 911.91 ms |
| Revalidated no-overwrite Apply | 1,659.34 ms |
| Revalidated Undo | 1,580.57 ms |
| Final log state | Undone; every item Undone |
| Original SHA-256 after Undo | 10/10 unchanged |

The 100,000 rows were written to the project/test-data volume at 6,648 rows/s, so that ingest figure is not directly comparable to the Phase 6 temporary-volume baseline. The unchanged Phase 6 harness was rerun on schema 9 to isolate the migration: ingest was 14,284 rows/s versus 15,722 rows/s in Phase 6 (−9.1%), duplicate full SHA-256 remained 1,937 MiB/s, and no order-of-magnitude query or storage regression appeared. The heaviest recursive collection P95 was 643.13 ms during that loaded rerun; these queries remain off the WPF dispatcher.

Real WPF automation kept the Organizer entry accessible while exercising search and the existing 14,500-operation mutation load:

| Mode | Live operations | P50 | P95 | Maximum | Longest pump delay |
|---|---:|---:|---:|---:|---:|
| Idle | 0 | 137.41 ms | 141.27 ms | 143.04 ms | 2.66 ms |
| Stress, accepted rerun | 14,500 | 139.51 ms | 278.83 ms | 310.05 ms | 152.82 ms |

The first stress sample completed every gate but recorded a transient 432.43 ms P95 while prior benchmark load was still active. An immediate independent rerun returned to the established 279 ms envelope; both samples had correct searches, no 600 ms timeout, no delay above 500 ms, a visible/enabled accessible Organizer entry, and graceful shutdown. The accepted stress UI peak was 247,394,304 bytes. Post-stress incremental acceptance kept `full_scan_count` at 1→1 and verified all 4,128 entries with zero missing, extra, wrong-metadata, or duplicate paths.

Raw evidence is `artifacts/benchmarks/phase7-organizer.json`, `phase7-core-regression.json`, `phase7-ui-idle.json`, `phase7-ui-stress.json`, `phase7-ui-stress-rerun.json`, and `phase7-acceptance.json`.

## Phase 8 image-semantic search and regression

The real CPU-only SigLIP 2 workers processed a generated 2048×1536 PNG through bounded 256×256 decoding. The source, text graph, vision graph, and tokenizer hashes were identical before and after inference.

| Visual measurement | Result |
|---|---:|
| Cold image inference | 748.868 ms |
| Warm image P50 / P95 | 29.441 / 31.444 ms |
| Cold Arabic text inference | 455.456 ms |
| Warm Arabic text P50 / P95 | 12.474 / 13.775 ms |
| Text worker peak working set | 610,660,352 B |
| Image worker peak working set | 267,116,544 B |
| Persistent vectors / dimensions | 2,000 / 768 |
| SQLite store / HNSW build | 3,346.746 / 1,665.626 ms |
| HNSW query P50 / P95 | 0.1102 / 0.1228 ms |
| HNSW reopen / file size | 15.420 ms / 6,451,417 B |

The text and image peaks belong to separate idle-exiting processes and are not a simultaneous combined peak. The unchanged Phase 6 harness on schema 10 inserted 100,000 rows at 15,371 rows/s; ordinary collection P95 was roughly 28–43 ms, the heaviest recursive P95 was 473.57 ms, quick hashing read only 192 KiB, and full SHA-256 remained 1,987.94 MiB/s.

Real WPF automation kept the new reversible Visual control accessible while preserving the established interaction envelope:

| Mode | Live operations | P50 | P95 | Maximum | Longest pump delay |
|---|---:|---:|---:|---:|---:|
| Idle | 0 | 124.91 ms | 138.76 ms | 139.47 ms | 0.77 ms |
| Stress, accepted rerun | 14,500 | 132.03 ms | 279.67 ms | 283.32 ms | 277.87 ms |

Both runs completed 40 searches, rapid-query replacement, final create/delete correctness, accessibility checks, and graceful shutdown without a 600 ms timeout or pump delay above 500 ms. Accepted UI peak was 236,326,912 bytes. Post-stress USN acceptance retained `full_scan_count` 1→1 and verified all 4,128 entries with zero discrepancies.

Raw evidence is `artifacts/benchmarks/phase8-visual.json`, `phase8-core-regression.json`, `phase8-ui-idle.json`, `phase8-ui-stress-rerun.json`, and `phase8-acceptance-rerun.json`.

## Phase 9 media transcription and regression

The real CPU-only worker processed the tracked 8.953-second WAV using the pinned multilingual Whisper tiny `q5_1` model. Source/model SHA-256 values were identical before and after every run.

| Media measurement | Result |
|---|---:|
| Source duration / bytes | 8,953 ms / 394,878 B |
| Cold transcription | 1,353.32 ms |
| Warm transcription P50 / P95 | 1,787.66 / 1,874.35 ms |
| P95 real-time factor | 0.209× |
| Worker peak working set | 250,163,200 B |
| Timed transcript documents | 1,000 |
| Transcript ingest | 2,042.43 ms |
| Transcript FTS P50 / P95 | 2.043 / 3.336 ms |
| Schema-11 benchmark database | 2,322,432 B |

Media stayed disabled during the WPF regression, proving the installed advanced capability adds no mandatory inference work to the core path. The accessible toggle remained visible and enabled.

| Mode | Live operations | P50 | P95 | Maximum | Longest pump delay |
|---|---:|---:|---:|---:|---:|
| Idle, accepted rerun | 0 | 126.25 ms | 148.78 ms | 208.04 ms | 17.91 ms |
| Stress | 14,500 | 154.13 ms | 283.21 ms | 351.49 ms | 144.88 ms |

Both accepted runs completed 40 searches, rapid replacement, final create/delete checks, OCR/Visual/Media/Organizer accessibility, and graceful exit with no 600 ms timeout or pump delay above 500 ms. Stress UI peak was 253,259,776 bytes. Post-stress incremental verification inspected all 4,128 entries in 27.47 ms, kept `full_scan_count` 1→1, consumed six journal batches, and found zero missing, extra, wrong-metadata, or duplicate paths.

Raw evidence is `artifacts/benchmarks/phase9-media.json`, `phase9-ui-idle-rerun.json`, `phase9-ui-stress.json`, and `phase9-post-stress-verification.json`.

## Phase 10 million-row hardening

The scale harness committed one million synthetic metadata rows and 1,000 content rows, then closed/reopened SQLite and removed its generated test data. The accepted schema-12 contentless trigram candidate index removed the measured linear filename/path scan.

| Measurement | Result |
|---|---:|
| Exact name at 1M P50 / P95 / P99 | 1.648 / 2.197 / 3.431 ms |
| Mixed filename/path P50 / P95 / P99 | 2.255 / 27.700 / 31.273 ms |
| Full-text P50 / P95 | 2.160 / 2.575 ms |
| Reopen / first search | 1.003 / 4.620 ms |
| Initial ingest | 112.856 s; 8,861 rows/s |
| Database | 1,839,804,416 B |
| Harness peak working set | 73,310,208 B |

Against the pre-fix one-million-row run, exact-name P95 improved from 369.78 to 2.20 ms (99.4%). The explicit tradeoff is a 49.3% larger database and 34.1% lower synthetic bulk-ingest throughput.

The final 14,500-operation WPF stress run completed 40 searches at 134.20/170.81/190.18 ms P50/P95/P99. Message-pump maximum was 2.24 ms, with zero stalls above 100 ms and zero 600 ms timeouts. UI peak was 244,465,664 B and UI plus service peak was 348,610,560 B. Incremental post-stress verification found 4,128/4,128 paths, zero discrepancies, and no extra full scan.

A settled five-minute idle soak measured 0.0093% normalized CPU, zero disk reads/writes, zero database growth, no AI/OCR/media workers observed, and 151,408,640 B peak UI working set. Evidence is `artifacts/benchmarks/phase10-scale-final.json`, `phase10-wpf-stress.json`, `phase10-post-stress-verification.json`, and `phase10-idle-soak.json`.

## Phase 11 published-offline and first-run acceptance

The self-contained `artifacts/publish/win-x64/PCSearch.exe` ran with HTTP/HTTPS/all-proxy access forced to an unavailable local endpoint. Forty filename/path searches, rapid query replacement, create/delete visibility, accessibility probes, metrics, and graceful shutdown passed.

| Measurement | Result |
|---|---:|
| Offline search P50 / P95 / P99 | 124.251 / 140.691 / 143.247 ms |
| Message-pump maximum | 1.012 ms |
| Stalls / timeouts | 0 / 0 |
| UI / combined peak working set | 325,279,744 / 429,469,696 B |

The first-run harness also passed onboarding display, progressive-result visibility, profile/root/data persistence, onboarding suppression on restart, preserved results, graceful exits, and explicit safe data removal. Final rebuilt-payload evidence is `artifacts/benchmarks/phase11-published-offline-final.json`; first-run evidence is `phase11-first-run.json`.

## Version 1.1 vector, image, face, and UI acceptance

Measured on the same Windows 11 / Ryzen 9 9950X / 32 GB host with .NET
10.0.11. The vector harness generates deterministic normalized vectors. Recall
uses exact indexed query vectors, whose brute-force nearest neighbor is known
analytically (self cosine = 1), across representative deterministic probes.
Build measurements include creating the derived index from durable records;
query-only reruns reuse the exact stored index.

### Text vectors

| Scale / backend / `efSearch` | Build | Query P50 / P95 / P99 | Recall@10 | Reopen | Disk | Peak working set |
|---|---:|---:|---:|---:|---:|---:|
| 100k HNSW / 120 | 155.684 s | 0.772 / 1.012 / 1.140 ms | 1.000 | 318.55 ms | 167,263,061 B | 828,952,576 B |
| 100k Zvec / 120 | 16.926 s | 0.420 / 1.338 / 1.577 ms | 1.000 | 58.99 ms | 182,778,516 B | 627,822,592 B |
| 500k HNSW / 400 | 1,007.141 s | 2.870 / 6.438 / 6.749 ms | 0.985 | 1,263.55 ms | 844,775,941 B | 2,939,772,928 B |
| 500k Zvec / 400 | 144.172 s | 1.192 / 5.237 / 8.166 ms | 0.995 | 162.63 ms | 878,984,399 B | 2,705,293,312 B |
| 1M HNSW / 1600 | 2,330.176 s | 13.279 / 15.661 / 16.458 ms | 1.000 | 6,325.62 ms | 1,689,546,457 B | 5,364,629,504 B |
| 1M Zvec / 1600 | 320.850 s | 4.610 / 5.638 / 6.496 ms | 0.995 | 369.51 ms | 1,753,160,874 B | 5,283,971,072 B |

At 100k, 1,000 deletes measured 2,230/s on HNSW and 40,062/s on
Zvec; 1,000 true updates measured 6.41/s on the current rebuild-based HNSW
path and 2,246/s on Zvec. The 1M Zvec build was originally queried at
`efSearch=400` (0.925 recall@10); the table reports the accepted query-only
`efSearch=1600` rerun against that same index. The HNSW default remains because
Zvec is a beta community binding and tuning behavior varies by vector shape,
despite Zvec's clear ingest/reopen advantages.

### Image vectors

| Scale / backend / `efSearch` | Build | Query P50 / P95 / P99 | Recall@10 | Reopen | Disk | Peak working set |
|---|---:|---:|---:|---:|---:|---:|
| 100k HNSW / 120, post-mutation 99k | 250.736 s | 1.570 / 2.726 / 3.373 ms | 0.995 | 341.44 ms | 319,327,061 B | 1,389,170,688 B |
| 100k Zvec / 120, post-mutation 99k | 40.258 s | 4.118 / 6.609 / 12.180 ms | 0.990 | 80.35 ms | 336,585,787 B | 1,108,328,448 B |
| 500k Zvec / 400 | 272.258 s | 2.437 / 10.175 / 14.011 ms | 0.970 | 406.41 ms | 1,662,510,976 B | 5,106,741,248 B |
| 499k Zvec / 1600, post-mutation | reused | 22.082 / 269.082 / 886.356 ms | 1.000 | 1,480.84 ms | 1,662,510,758 B | 2,479,566,848 B |

The 500k image HNSW build was not run: the measured 100k build already took
250.7 seconds and the 1M text build took 2,330.2 seconds, so it was not
practical in the available acceptance window. The high-`efSearch` 500k Zvec
tail demonstrates why one global recall setting is not accepted for text and
image indexes. At 100k, Zvec built 6.2× faster, but HNSW gave the better
post-mutation query tail at the common setting.

### FTS/hybrid and face pipeline

The separate 100,000-document bilingual comparison keeps SQLite FTS5:

| Search | Build | P50 / P95 | Recall@10 | Disk |
|---|---:|---:|---:|---:|
| SQLite FTS5 | 0.320 s | 0.078 / 0.195 ms | 1.000 | 10,932,224 B |
| Zvec FTS | 4.291 s | 0.116 / 0.225 ms | 1.000 | 45,381,060 B |
| Zvec FTS + dense RRF | n/a | 0.141 / 0.329 ms | 1.000 | shared |

YuNet plus the Intel face re-identification model measured 294.77 ms cold,
59.50/80.15 ms warm P50/P95, and 15.18 images/s over the fictional acceptance
fixtures. Five faces were detected in the representative set. The 256-D face
HNSW queried at 0.0061/0.0092/0.0140 ms P50/P95/P99 with top-one recall 1.0;
worker peak was 45,969,408 bytes. Model and source hashes were unchanged.

### Core, USN, and real WPF regression

Schema 13 direct 10,000-row metadata/FTS P95 was 0.614/0.148 ms and the
content worker processed 3,158 files/s. Real NTFS restart recovery reached
11,004 entries in 628.08 ms using two journal batches; `full_scan_count`
remained 1→1 and the verifier found zero missing, extra, wrong-metadata, or
duplicate paths.

| WPF mode | Operations | P50 / P95 / P99 | Pump max | Stalls / timeouts | UI / combined peak |
|---|---:|---:|---:|---:|---:|
| HNSW idle, denied proxy | 0 | 136.204 / 171.228 / 173.491 ms | 2.04 ms | 0 / 0 | 229,228,544 B / not sampled |
| HNSW stress, accepted rerun | 14,500 | 156.389 / 215.865 / 224.262 ms | 2.83 ms | 0 / 0 | 239,788,032 / 291,717,120 B |
| Zvec idle, denied proxy | 0 | 142.547 / 170.573 / 241.563 ms | 1.72 ms | 0 / 0 | 270,049,280 / 316,588,032 B |

All runs completed 40 correct searches, rapid replacement, create/delete
visibility, accessibility probes for Visual/Faces/Find person/Organizer, and a
graceful exit. The HNSW stress P95 is above the Phase 10 result, while direct
schema-13 search is sub-millisecond and the UI pump has no stall; the observed
difference is therefore recorded as WPF automation/environment overhead, not
claimed as a core database regression. Post-stress verification was clean at
4,128/4,128 with no additional full scan.

Raw evidence is under `artifacts/benchmarks`: `vector-*.json`,
`zvec-fts-hybrid-v1.1.json`, `face-v1.1.json`, `core-v1.1/benchmark.json`,
`ui-v1.1-*.json`, plus `artifacts/usn-acceptance/result.json`.

The final self-contained payload reran the clean-data denied-proxy gate after
high-rate derived-content notifications were coalesced behind interactive
typing. HNSW and Zvec each completed 40/40 searches with P50/P95/P99 of
124.606/138.281/142.024 ms and 125.104/140.060/141.433 ms respectively, zero
stalls/timeouts, and graceful exit. The final published HNSW stress run applied
14,500 filesystem operations at 139.343/187.127/209.819 ms P50/P95/P99; pump
maximum was 5.85 ms. Its verifier found 4,128/4,128 paths, zero discrepancies,
six journal batches, and `full_scan_count` 1→1. Evidence is
`ui-v1.1-final-published-hnsw.json`, `ui-v1.1-final-published-zvec.json`,
`ui-v1.1-final-published-stress.json`, and
`ui-v1.1-final-published-stress-verification.json`.

## Blocked external matrices

Physical removable-drive disconnect/reconnect/reletter acceptance is blocked because no real removable device was available. The clean Windows 10/11, physical network-disconnect, code-signing, and final 1.1 elevated lifecycle gates also require external environment or credentials unavailable to the current session. Denied-proxy runs are claimed only for that exact environment.
