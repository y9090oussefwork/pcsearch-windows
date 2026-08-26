# Phase 6 — Smart Collections and Exact Duplicates Acceptance Report

Date: 2026-08-24
Version: 0.6.0
Status: complete

## Product scope

Phase 6 adds virtual Documents, Images, Screenshots, Videos, Audio, Code, Archives, Installers, Recent, Large Files, Old Large Files, Duplicates, Offline Drives, and Unsorted views. They use the existing local index and never move files. The compact selector sits beneath the primary search field, shows current indexed counts, searches by name/path inside the selected view, and reuses the existing virtualized result stream and keyboard actions.

Duplicates show every known path, the number of physical copies, and reclaimable bytes. No automatic or manual delete function was added. PCSearch does not describe a candidate as exact until a full cryptographic hash matches.

## Collection definitions and storage views

- Documents, images, video, audio, code, archives, and installers use explicit uppercase extension sets.
- Screenshots require an image extension plus a `screenshot`, `screen shot`, `screen-shot`, `capture`, or `لقطة` filename hint.
- Recent means modified during the last 30 days.
- Large Files means at least 1 GiB. Old Large Files means at least 500 MiB and modified more than 365 days ago.
- Offline Drives returns cached entries whose stable volume is currently marked offline.
- Unsorted means an absent or unknown extension.

Schema 8 adds an indexed normalized parent path. File sizes roll upward through indexed directory rows with a recursive SQLite query, so large folder views do not enumerate the filesystem. The WPF view runs these heavier queries away from the dispatcher and labels folder sizes as index-derived. Folder and child sizes can overlap in a view; the total is a navigation aid, not a claim about unique allocated bytes.

## Exact duplicate pipeline

Schema 7 adds `duplicate_hashes`, keyed by stable `content_key`. On NTFS this is volume plus file reference, so several hard-link paths remain visible but count as one physical copy. Non-NTFS roots safely use normalized-path identity. The pipeline is:

1. Group online, non-directory, non-empty physical identities by indexed size.
2. For sizes with more than one candidate, hash the size and either the whole file up to 192 KiB or 64 KiB samples from its start, middle, and end.
3. Group by size plus that versioned quick SHA-256 fingerprint.
4. Stream full SHA-256 only for groups still containing more than one physical identity.
5. Publish exact groups only when current size/modification metadata still matches. Reclaimable bytes are `size × (physical copies − 1)`.

Zero-byte files are omitted because they cannot reclaim storage. The quick fingerprint is only an I/O filter and is never treated as equality proof.

## Worker isolation and source integrity

`PCSearch.DuplicateWorker` is a self-contained x64 ordinary-user process. Both client and worker reject LocalSystem. One candidate is processed at a time; the process is below normal priority, the parent enforces a ten-minute timeout and cancellation kill, and interactive search defers new hash work for two seconds.

The worker opens the source for read access with shared read/write/delete semantics, uses a 1 MiB streaming buffer for full SHA-256, and compares size and last-write ticks before and after hashing. A concurrent change produces `source_changed`; SQLite independently rechecks the indexed fingerprint before commit. Access, I/O, missing-file, timeout, and malformed-response failures are isolated to that unchanged candidate. No worker code can move, write, or delete a source.

## Automated and integration acceptance

The complete Release suite contains 68 passing tests with zero failures and the solution builds with zero warnings and zero errors. New coverage includes:

- schema 1→8 and 4→8 migration while preserving full-text content;
- collection classification, Arabic screenshot hints, time/size thresholds, query filtering, indexed folder rollup, and offline cached paths;
- size→quick→full candidate gating, stale-result rejection, modification invalidation, exact groups, reclaimable bytes, and hard-link physical accounting;
- quick sample byte bounds, independent full SHA-256 equality, changed-source rejection, source byte preservation, and real isolated-worker execution;
- a real watched folder converging after duplicate creation, rename, content modification, new exact copy, and deletion.

All Phase 2–5 regression tests still pass. A NuGet audit of all 31 projects and transitive packages reported no known vulnerabilities from the configured source.

## Performance acceptance

The Phase 6 harness inserted 100,000 synthetic file rows plus 100 directories into schema 8 in 6,360.38 ms, or 15,722 rows/s. The synthetic source paths did not exist, proving collection and folder results came from the database.

| Measurement | Result |
|---|---:|
| Ordinary type collection P95 range | 29.77–46.17 ms |
| Recent P50/P95 | 242.55 / 254.25 ms |
| Large file/folder P50/P95 | 445.06 / 461.05 ms |
| Old large file/folder P50/P95 | 447.85 / 456.36 ms |
| 64 duplicate candidates from 100,000 rows | 440.47 ms |
| 128 MiB quick fingerprint | 4.50 ms / 192 KiB read |
| 128 MiB full SHA-256 | 65.64 ms / 1,950 MiB/s |
| Real WPF idle P50/P95 | 124.54 / 138.36 ms |
| Real WPF 14,500-op stress P50/P95 | 141.95 / 286.18 ms |

The hash matched an independent SHA-256 and the source hash remained unchanged. The idle WPF run had no delay above 100 ms. Stress completed every correctness check, had no 600 ms timeout or delay above 500 ms, peaked at 248,516,608 bytes for the UI process, and exited gracefully. Post-stress USN verification kept `full_scan_count` at 1→1 and found 0 missing, extra, wrong-metadata, or duplicate paths among 4,128 entries. Raw evidence is under `artifacts/benchmarks`.

## UI finish pass

The Impeccable shape review kept PCSearch in Operate mode: search remains the focal control, and collections are one native selector rather than a sidebar, card grid, storage dashboard, or cleanup mode. The selector has an accessible name and tooltip, uses native keyboard behavior, survives the 760×520 minimum layout, and leaves result opening/reveal-in-folder behavior unchanged.

Duplicate rows explain proof and savings in the existing optional snippet line. The empty state says no exact duplicates were found and explicitly states that PCSearch never deletes files automatically. Large directory rows disclose that their size came from the index. No model, hash-table, worker, or SQLite terminology is exposed in the normal UI.

## Self-contained publish and installer acceptance

The 0.6.0 publish contains version-matched app, content worker, OCR worker, semantic worker, duplicate worker, and journal service. A direct published duplicate-worker smoke returned the independent full SHA-256 and left the source unchanged without an SDK, network, or external runtime.

The full offline installer passed elevated upgrade, UI launch/exit, OCR source-integrity smoke, semantic 384-vector/norm/model-integrity smoke, duplicate exact-hash/source-integrity smoke, uninstall, payload/service removal, per-user data preservation, clean reinstall, delayed-auto LocalSystem journal-service validation, and repeated UI/OCR/semantic/hash smoke. All installed executables report `0.6.0+29b2cb72453b7ab2427fb776c67caacd0012eebc`. Machine-readable evidence is `artifacts/installer-lifecycle/result.json`.

Final Phase 6 artifact built from implementation commit `29b2cb7`:

- Path: `D:\Projects\PCSearch\artifacts\installer\PCSearch-Setup.exe`
- Size: 304,780,080 bytes
- SHA-256: `BECE9D5038E1ED9A8BAD725D903A6DAFFABF0846C8C91A0A6C878B99C5010D2B`

The artifact remains unsigned. Clean Windows 10/11 VM, physical removable media, long-duration idle, million-row scale, code signing, and direct hard-link-set enumeration remain later hardening work and are not claimed here.
