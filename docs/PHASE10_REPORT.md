# Phase 10 — Hardening and Performance Report

Date: 2026-08-25  
Version: 0.9.1  
Status: code, local acceptance, and administrator-only service-restart rerun complete

## Scale and core search

The final harness created and committed one million synthetic metadata rows under repository `test-data`, added 1,000 searchable content rows, closed and reopened SQLite, captured resources, and removed the generated database. Schema 12 adds a contentless FTS5 trigram candidate index for normalized filenames and paths. Exact/prefix ranking remains authoritative, and content/OCR FTS remains independent.

The first million-row run exposed a linear table scan: exact-name P95 grew from 38.41 ms at 100k to 369.78 ms at one million. The accepted implementation removes that scan. The final run used private SQLite caches with WAL snapshot isolation; shared-cache was removed after real WPF pressure exposed FTS5 table locking. An update trigger now avoids rewriting trigram rows when only metadata changes.

| Measurement | Final result |
|---|---:|
| 100k exact-name P95 | 1.566 ms |
| 500k exact-name P95 | 2.595 ms |
| 1M exact-name P50 / P95 / P99 | 1.648 / 2.197 / 3.431 ms |
| Mixed filename/path P50 / P95 / P99 | 2.255 / 27.700 / 31.273 ms |
| Full-text P50 / P95 | 2.160 / 2.575 ms |
| Reopen / first query after reopen | 1.003 / 4.620 ms |
| Initial metadata ingest | 8,861 rows/s |
| Database at 1M + 1,000 content rows | 1,839,804,416 bytes |
| Harness peak working set / managed heap | 73,310,208 / 7,469,016 bytes |

Against the measured pre-fix million-row implementation, exact-name P95 improved 99.4%. This costs a 49.3% larger database and 34.1% lower bulk-ingest throughput. That trade is explicit and accepted: initial indexing still finishes in 112.9 seconds on the acceptance machine, while every foreground search avoids an O(n) filename/path scan.

## Responsiveness and idle behavior

The final WPF run performed 14,500 create/modify/rename/delete/move/atomic-replace operations while issuing 40 interactive searches. Every correctness probe converged. Search P50/P95 was 134.20/170.81 ms versus Phase 9's 154.13/283.21 ms. The message-pump P95/max was 0.27/2.24 ms, with zero 100/250/500 ms stalls and zero 600 ms timeouts. UI peak working set was 244,465,664 bytes; UI plus the separately sampled service was 348,610,560 bytes. Post-stress verification found 4,128/4,128 paths with zero missing, extra, wrong-metadata, or duplicate rows, and the later incremental reopen added no full scan.

A separate minimized five-minute soak began after a 30-second settling interval. It measured 0.0093% normalized CPU, zero disk reads, zero disk writes, zero database growth, no AI/OCR/media worker observed, no worker alive at the end, and a 151,408,640-byte UI peak. The app closed gracefully and wrote its metrics. This directly satisfies the idle CPU/disk/model-unload gate on the acceptance machine.

## Hardware profiles and isolation

PCSearch now recommends Eco, Balanced, or Performance from logical CPU and available-memory bounds. Eco uses one inference thread; Balanced and Performance stay at two so background AI cannot consume every core. Profiles change queue pacing and model idle timeout. Semantic, visual, and media clients pass the selected thread limit to ONNX/Whisper and OpenMP. LocalSystem refusal, one-request worker channels, bounded queues, cancellation/timeout kill, and foreground-search deferral remain intact.

Malformed PDF, OCR image, visual image, and media inputs now have explicit recovery coverage: each fails closed, a later valid request succeeds, and model-heavy visual/media workers exit after their configured idle interval. Long-path acceptance indexed and searched a path beyond 260 characters with Arabic and emoji. A real Windows ACL test denied a subtree to the current SID and proved the scanner skipped it while continuing with accessible files. Reparse, hard-link, Unicode, journal interruption, stale result, and process-crash tests remain passing.

## Source integrity, regression, and audit

The complete suite passed 96/96. Integrity assertions cover metadata scanning, full-text PDF/Office/text extraction, Arabic/English OCR, semantic embeddings, visual embeddings, media transcription, duplicate hashing, and Organizer dry-run/apply/undo. Source and pinned model hashes are checked before/after processing; observed unintended source modifications: **0**.

Release solution build completed with zero warnings and zero errors. The transitive NuGet vulnerability audit covered all 44 solution projects and reported no known vulnerable package from the configured source. Redistribution and commercial-use notices remain pinned in `THIRD_PARTY_NOTICES.md`, the installed text notice, and `licenses`.

## Administrator and remaining environment checks

`scripts/verify-service-restart.ps1` passed under an Administrator token on 2026-08-25. It stopped the installed delayed-auto LocalSystem service, mutated only `test-data` while stopped, restarted it, and recovered create/rename/delete changes through one incremental journal batch. `full_scan_count` stayed 1→1 and the verifier reported zero missing, extra, wrong-metadata, or duplicate paths. Evidence is `artifacts/service-restart/result.json` and the aggregate `artifacts/v1-admin-acceptance.json`.

A physical removable drive and clean Windows 10/11 VM matrix remain unavailable and are not claimed. Code signing remains a distribution step, not a development blocker.

Machine-readable evidence is under `artifacts/benchmarks`, including `phase10-scale-final.json`, `phase10-idle-soak.json`, `phase10-wpf-stress.json`, and `phase10-post-stress-verification.json`.
