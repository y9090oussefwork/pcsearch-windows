# PCSearch Roadmap

Status values are `TODO`, `IN PROGRESS`, `DONE`, and `BLOCKED`.

## Phase 0 — Foundation

- DONE — .NET 10 solution, project boundaries, DI, structured local logging, SQLite, WPF shell, and automated tests.

## Phase 1 — Instant filename/path search

- DONE — Controlled-folder scan, ranked filename/path queries, Unicode/Arabic normalization, search-as-you-type, virtualized results, and live create/rename/delete handling.
- TODO — Query filters, exclusions UI, and Shell icons.
- DONE — Persisted root recovery plus schema-12 million-row filename/path acceleration and scale acceptance.

## Phase 2 — Reliable incremental index

- DONE — Schema 1→2→3 migration, stable volume records, per-root journal checkpoint, explicit consistency states, file/parent identity, multi-path hard-link representation, offline retention, and mount-path rebinding.
- DONE — Narrow native USN V2 reader, safe handles, journal ID/range validation, bounded batch parsing, and no indexing shell-outs.
- DONE — Privileged one-time activation of an absent NTFS journal with bounded sizing; existing journals are never resized.
- DONE — Atomic index mutation + checkpoint commit, idempotent replay, directory path rebinding, future derived-state invalidation, and process-crash test harness.
- DONE — FileSystemWatcher low-latency path, overflow→USN recovery, non-NTFS fallback, exclusions, and index verification service.
- DONE — LocalSystem service packaging and hardened named-pipe protocol: LocalSystem server authentication, remote denial, explicit version, size/time limits, bounded concurrency, caller/root/volume/access validation, and hostile-client tests.
- DONE — Automated simulated recovery suite, 1,000-change test, real Windows volume/file-identity tests, schema upgrade test, and installer compilation.
- DONE — Real elevated NTFS service test and 10,000-file offline acceptance: incremental recovery passed with no extra full scan and no verifier discrepancies.
- DONE — Final 0.2.1 upgrade, uninstall, reinstall, LocalSystem delayed-auto service lifecycle, user-data preservation, and installed-UI launch smoke tests.
- DONE — Real WPF interactive acceptance with idle and 14,500-operation stress latency percentiles, UI stall detection, resource/queue metrics, cancellation replacement checks, and post-stress filesystem verification.
- DONE — Hard-link and reparse audit fixes: multiple paths per NTFS identity, conservative link-set recovery, and no traversal through directory reparse points.
- DONE — Phase 2.5 architecture/security/dependency audit and future user-level worker ADR. No Full Text/OCR/AI implementation was started.
- BLOCKED — Final physical removable-volume acceptance: disconnect/reconnect, another drive letter, stable identity, and offline-change convergence. No physical removable device was available.
- BLOCKED — Final physical-hardware sign-off only; no removable device is available. All other Phase 2 acceptance gates pass.

## Phase 3 — Full text

- DONE — Bounded read-only content queue, persistent ordinary-user worker with timeout/kill isolation, low priority, interactive deferral, file-size/character limits, cancellation, and corrupt-file containment.
- DONE — Schema 4 FTS5/BM25, race-safe content fingerprints, phrase/prefix queries, snippets, metadata-first hybrid ranking, orphan cleanup, modification invalidation, and stable-identity rename reuse.
- DONE — TXT/Markdown, CSV, JSON, XML, HTML, source/configuration, DOCX, XLSX, PPTX, and PDF extraction with current redistribution review and installed license notices.
- DONE — Phase 3 acceptance: 43 tests, source-hash preservation, end-to-end create/modify/delete, real WPF idle/stress regression, direct search benchmark, extraction throughput, vulnerability scan, and offline 0.3.0 installer lifecycle.

## Phase 4 — OCR

- DONE — Local Arabic/English/mixed OCR for raster images and scanned PDFs, separate bounded ordinary-user worker, reversible UI control, independent FTS column, automatic invalidation/reuse, photograph preflight, pinned redistribution-approved models/runtime, and end-to-end tests.

## Phase 5 — Local semantic AI

- DONE — Pinned MIT `multilingual-e5-small` INT8 ONNX model/tokenizer with correct XLM-R id mapping and E5 prefixes; CPU-only Arabic, English, and cross-language embeddings without Python or network services.
- DONE — Intelligent bounded chunking, schema-6 semantic fingerprints/chunks, transactional stale-result rejection, persistent HNSW with SQLite rebuild fallback, chunk-to-file snippets, content-only invalidation, and rename reuse.
- DONE — Ordinary-user below-normal worker, two CPU threads, model/tokenizer hash verification, timeout/cancellation kill, two-minute idle unload, foreground-search deferral, and lexical-first graceful degradation.
- DONE — Phase 5 acceptance: 61 tests, source/model integrity, end-to-end create/rename/modify/delete, concurrent search/rebuild, relevance floor, direct CPU benchmark, full WPF regression, vulnerability/license review, and self-contained publish smoke.

## Phase 6 — Smart collections and exact duplicates

- DONE — Index-backed Documents, Images, Screenshots, Videos, Audio, Code, Archives, Installers, Recent, Large Files, Old Large Files, Duplicates, Offline Drives, and Unsorted collections with a compact accessible selector in the primary search flow.
- DONE — Schema 7 tiered duplicate state: same-size physical identities receive a bounded quick sample fingerprint; only matching size+quick candidates receive full SHA-256. Stable identity avoids double-counting hard links, every path remains visible, and no delete action exists.
- DONE — Schema 8 indexed parent paths and recursive metadata-only folder rollups for large/old-large views; no filesystem rescan occurs when opening or searching a collection.
- DONE — Ordinary-user below-normal isolated hash worker with read-only access, source-change rejection, timeout/cancellation kill, foreground-search deferral, failure containment, and LocalSystem refusal.
- DONE — Phase 6 acceptance: 68 tests, live create/rename/modify/delete duplicate convergence, hard-link accounting, 100,000-row collection benchmark, 128 MiB hash throughput/source-integrity benchmark, WPF idle/stress regression, vulnerability scan, self-contained publish, and elevated 0.6.0 installer lifecycle.

## Phase 7 — Smart Organizer

- DONE — Context/project-first analysis of loose files in the explicitly selected indexed root; extension-only grouping is intentionally omitted and analysis is bounded to 5,000 suggestions.
- DONE — Conservative root/file policy refuses drive roots, Windows, Program Files, AppData, repositories, package/build caches, games, application-like folders, reparse points, executables/scripts, and hidden/system entries.
- DONE — Read-only Dry Run verifies current metadata, isolated full SHA-256 identity, destination containment, and collision state before enabling selection and explicit Apply. Apply never overwrites or deletes.
- DONE — Schema 9 durable operation/item log records operation id, original/new path, timestamp, full identity hash, source fingerprint, status, and isolated errors; interrupted operations reconcile from verified path state.
- DONE — Identity-verified Undo requires an unchanged destination and empty original path, restores in reverse order, and leaves changed/colliding files untouched.
- DONE — Phase 7 acceptance: 77 tests, real watched-folder apply/undo convergence, source-integrity and collision tests under `test-data`, 100,000-row analysis benchmark, real isolated-worker operation benchmark, WPF idle/stress regression, vulnerability scan, self-contained publish, and elevated 0.7.0 installer lifecycle.

## Phase 8 — Image semantic search

- DONE — Optional CPU-only Arabic/English text-to-image retrieval using pinned Apache-2.0 SigLIP 2 INT8 ONNX text and vision graphs, Gemma SentencePiece tokenization, 256×256 downscaled decoding, and normalized 768-dimensional embeddings.
- DONE — Schema 10 persistent visual-document state plus a separate local cosine HNSW index; source/model fingerprints reject stale results, stable identity survives rename, modification replaces vectors, deletion removes orphans, and a missing/corrupt graph rebuilds from SQLite.
- DONE — Separate below-normal ordinary-user text/image workers, explicit UTF-8 JSON transport, source/model hash verification, CPU thread bounds, timeout/cancellation kill, idle exit, interactive-search deferral, reversible UI enable/disable, and LocalSystem refusal.
- DONE — OCR text and visual similarity remain independent signals. Metadata/FTS results render first, text-semantic results append next, and visual-only results append last without overriding an authoritative row for the same file.
- DONE — Phase 8 acceptance: 81 tests, Arabic relevance/source/model integrity, live create/rename/modify/delete/disable convergence, 2,000-vector benchmark, WPF idle/stress regression, vulnerability scan, self-contained publish, and elevated 0.8.0 installer lifecycle.

## Phase 9 — Audio and video transcript search

- DONE — Optional local multilingual transcription with pinned MIT Whisper tiny `q5_1`, Whisper.net/whisper.cpp CPU and NoAVX runtimes, and Windows Media Foundation audio extraction for audio/video containers; no Python, cloud, daemon, or frame scanning.
- DONE — Schema 11 persistent transcript documents/segments plus independent FTS5 timed search. Stable identity survives rename, source/model changes invalidate results, delete removes mappings/orphans, and stale worker output cannot commit.
- DONE — Ordinary-user below-normal worker, two CPU threads, one job at a time, source/model integrity checks, duration/file/text/segment bounds, timeout/cancellation kill, idle exit, interactive deferral, and a default-off reversible Media control.
- DONE — Phase 9 acceptance: 85 tests, real transcript/timestamp/source-model integrity, watched create/rename/modify/delete/disable convergence, 1,000-transcript benchmark, WPF idle/stress regression, 42-project vulnerability audit, self-contained publish, and elevated 0.9.0 installer lifecycle.

## Phase 10 — Hardening and performance

- DONE — One-million-row progressive scale harness, schema-12 contentless trigram filename/path candidates, O(n) search removal, startup/throughput/database/resource measurements, and explicit storage/ingest tradeoff analysis.
- DONE — SQLite WAL/private-cache concurrency correction and selective FTS trigger maintenance; final 14,500-operation WPF P95 was 170.81 ms with zero message-pump stalls/timeouts and exact post-stress verification.
- DONE — Five-minute idle soak: 0.0093% normalized CPU, zero disk read/write and database growth, no AI worker/model retained, and graceful metrics-producing shutdown.
- DONE — Eco/Balanced/Performance hardware policy with one-to-two inference threads, bounded pacing, and automatic model unload.
- DONE — Long path, Arabic/Unicode/emoji, real denied-ACL subtree, corrupt document/image/media recovery, reparse, hard-link, database interruption, and source/model-integrity regression coverage; 96/96 tests pass.
- DONE — Release build has zero warnings/errors; all 44 solution projects report no known vulnerable NuGet dependency.
- DONE — Administrator-only service stop/start rerun passed: offline create/rename/delete mutations recovered through one journal batch, `full_scan_count` stayed 1→1, and the verifier found zero discrepancies. Physical removable hardware remains unavailable.

## Phase 11 — First run and v1 release

- DONE — First-run hardware/drive detection, recommended Eco/Balanced/Performance selection, explicit indexed-root and index-data location, progressive results, durable bootstrap settings, and restart-safe onboarding.
- DONE — Explicit uninstall choice for per-user index/settings removal, default-preserve behavior, `/REMOVEUSERDATA` unattended opt-in, target-containment/reparse/root safety checks, and isolated preserve/purge acceptance.
- DONE — Version 1.0.0 final self-contained publish and denied-proxy offline acceptance: 40 correct searches at 124.25/140.69 ms P50/P95, zero UI stalls/timeouts, and graceful exit without an SDK, Python, model download, or remote service.
- DONE — Full offline 649,661,120-byte installer compiled with every runtime/model/notice; SHA-256 `0676CD2B3F50DD969BBD5E5151563C2ECA8E5A002DB08B5BC6F4E1D45E9C3B74`.
- DONE — The final machine-level product lifecycle passed with the superseding 1.1.0 installer: upgrade, service validation, installed smokes, uninstall, user-data preservation, and clean reinstall all succeeded.
- BLOCKED — Clean Windows 10/11 VM, physical network-disconnect, physical removable-drive/reletter, and Authenticode distribution sign-off require unavailable external environments/credentials.

## Phase 12 — Zvec, image-as-query, and local face search (v1.1)

- DONE — A backend-neutral `IVectorSearchEngine` now isolates the established HNSW engine from the optional pinned Alibaba Zvec 0.6.0 Windows x64 backend; text, image, and face collections remain independent and versioned.
- DONE — HNSW stays the product default/fallback. Zvec is opt-in because its selected .NET binding is community beta and scale results favor it for ingest/update/reopen more consistently than for every latency/recall point.
- DONE — Zvec one-writer ownership, concurrent managed reads, staged atomic rebuild, stale-staging cleanup, corrupt/version-mismatched index recovery, group-by over-fetch fallback, and SQLite-authoritative rebuild paths are covered by cross-backend tests.
- DONE — Existing SigLIP 2 image inference now supports choose, drop, paste, an indexed image as query, **Find similar images**, source exclusion, and image-pixel similarity independent of OCR text and filename.
- DONE — A separate CPU face pipeline uses pinned YuNet detection, five-landmark alignment, and a 256-dimensional Intel face re-identification embedding; it supports multiple faces, explicit face selection, conservative possible-match wording, adjustable threshold, and source-image grouping.
- DONE — Face search defaults to selected-folder scope but remains effectively off until explicitly enabled. Local People clustering/labels, exclusions, rebuild, clear-label, and delete-all-derived-face-data controls are implemented without identity or attribute inference.
- DONE — Face/image/model work runs read-only in bounded below-normal ordinary-user workers with cancellation, timeout, safe downscaling, source/model hash validation, idle exit, and no network dependency.
- DONE — SQLite FTS5 remains authoritative after a separate 100,000-document Arabic/English comparison; Zvec FTS/hybrid did not justify the additional disk/build/migration cost.
- DONE — 100k/500k/1M identical-vector measurements, 100k image measurements, real face inference/vector benchmarks, source integrity, Release tests, WPF stress, self-contained offline publish, and installer payload validation are recorded in `BENCHMARKS.md` and `FINAL_REPORT.md`.
- DONE — The 791,255,226-byte v1.1 offline installer was built from `a4bcb635514508029307d1f1e3217454e1efc9c8`; SHA-256 `915AD77537A99DA632C34918DAF437CAC3BE5D5960DB20FAA76819E35E9AA418`. Fresh denied-proxy HNSW and Zvec payload runs and a 14,500-operation published stress run passed.
- BLOCKED — DiskANN/RaBitQ on Windows are deliberately not enabled: the reviewed pinned Zvec release gates those implementations to Linux x86-64, so no passing Windows experiment exists to claim.
- BLOCKED — Authenticode signing, clean Windows 10/11 VMs, and physical removable-drive/reletter tests still require external hardware, credentials, or environments.

## Phase 13 — Bilingual multi-location onboarding (v1.2)

- DONE — Complete Arabic/English UI switching with persisted preference, right-to-left Arabic layout, and left-to-right rendering for Windows paths.
- DONE — Clean first run discovers all ready fixed/removable disks and partitions, supports multiple selections and custom folders, and preserves the selected roots across restarts.
- DONE — Every selected non-overlapping root is indexed and watched independently; create, rename, and delete changes converge automatically across roots.
- DONE — Database opening/schema migration and initial indexing expose visible progress while storage work remains off the WPF UI thread.
- DONE — English and Arabic first-run automation, 17 indexer tests including multi-root convergence, 24 database tests including initialization progress, and a 14,500-operation offline UI stress run pass.

## Installer and hardening

- DONE — Self-contained app, content worker, and journal-service publish; offline 0.3.0 installer includes full-text dependencies and license notices.
- DONE — Offline 0.4.0 installer bundles the OCR worker, Arabic/English models, PDF rasterizer dependencies, Microsoft Visual C++ runtime, and license notices; elevated upgrade/uninstall/data-preservation/reinstall/service/OCR/UI acceptance passed.
- DONE — Offline 0.5.0 installer bundles the CPU semantic worker, pinned ONNX model/tokenizer, ONNX Runtime, and full notices; elevated upgrade/uninstall/data-preservation/reinstall/service/OCR/semantic/UI acceptance passed.
- DONE — Offline 0.6.0 installer bundles the exact-duplicate worker; elevated upgrade/uninstall/data-preservation/reinstall/service/UI/OCR/semantic/hash acceptance passed with version-matched components.
- DONE — Offline 0.7.0 installer includes the contextual Organizer and durable schema-9 migration; elevated upgrade/uninstall/data-preservation/reinstall/service/UI/OCR/semantic/hash acceptance passed with version-matched components.
- DONE — Offline 0.8.0 installer bundles the separate visual worker, pinned text/vision INT8 graphs and tokenizer, schema-10 migration, notices, and all prior runtimes; elevated upgrade/uninstall/data-preservation/reinstall/service/UI/OCR/text-semantic/visual-semantic/hash acceptance passed with version-matched components.
- DONE — Offline 0.9.0 installer bundles the media worker, pinned multilingual Whisper model, optimized and NoAVX x64 CPU runtimes, schema-11 migration, and MIT notices; elevated lifecycle and installed real-transcription integrity smokes passed twice.
- DONE — Offline 1.0.0 installer bundles schema-12 search acceleration, first-run hardware/profile/location selection, all prior models/runtimes/notices, and an explicit safe remove-data choice. Published offline payload acceptance passed.
- DONE — Final elevated v1.1 upgrade/service-stop-start/uninstall/data-preservation/reinstall lifecycle and installed UI/OCR/text/image/face/media/hash smokes passed; PCSearch was left installed.
- DONE — Full offline 1.2.0 installer bundles the bilingual multi-location UI and all prior runtimes/models; English/Arabic denied-proxy published first run and offline UI stress acceptance passed.
- DONE — The 1.2.0 elevated service-restart, upgrade, installed-worker smokes, uninstall, user-data preservation, clean reinstall, and repeated installed smokes all pass; PCSearch and its service were left installed and running.
- BLOCKED — Complete the clean Windows 10/11 VM matrix, code signing, physical removable-drive matrix, and direct physical hard-link-set reconciliation evaluation in the required external environments.
- DONE — Million-row benchmark, long-duration idle profiling, worker failure recovery, and high-rate UI/database concurrency hardening.
- DONE — Bundle the Phase 5 semantic AI payload only after pinned-license, hash, CPU, source-integrity, and self-contained publish acceptance.
