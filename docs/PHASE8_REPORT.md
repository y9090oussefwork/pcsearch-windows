# Phase 8 — Image Semantic Search Acceptance Report

Date: 2026-08-24  
Version: 0.8.0  
Status: complete

## Product scope

Phase 8 adds optional, fully local text-to-image retrieval while preserving the search-first product hierarchy. A user can describe a scene in Arabic or English, such as `صورة فيها عربية حمرا على البحر`, and receive indexed image files whose visual embedding matches that description. The same primary search field remains authoritative for filename, path, full text, OCR, and text-semantic retrieval. Visual-only rows append after stronger signals and use the plain snippet **Visual match**.

OCR and visual retrieval are intentionally independent. OCR contributes text read from pixels to its own FTS column; visual search contributes scene similarity through its own vector table/index. Enabling, disabling, refreshing, or failing one cannot erase the other's valid result.

## Model and offline runtime

The bundled model is Google SigLIP 2 Base/32 at 256 px, revision `7efccb86b5b6601bfe9e14326e1c11b40b68d44c`, using the Apache-2.0 `onnx-community/siglip2-base-patch32-256-ONNX` export:

- INT8 text graph: 283,438,275 bytes, SHA-256 `A65F51BA64196B88B58566DE1AC8DCC09437701C02094606DA70FAD27723FBB7`;
- INT8 vision graph: 95,915,855 bytes, SHA-256 `2E0AA5748E1A018696F6E088753DBDA1C5E596687D9B4193D18E32CB9E08B518`;
- Gemma SentencePiece tokenizer: 4,241,003 bytes, SHA-256 `61A7B147390C64585D6C3543DD6FC636906C9AF3865A5548F27F31AEE1D4C8E2`.

Publish stops if any pinned asset hash differs. Exact provenance, revision, configuration hashes, license, and redistribution decision are recorded in `models/visual/MANIFEST.md` and the installed third-party notices. Inference uses ONNX Runtime CPU only. No Python runtime, dedicated GPU, cloud call, telemetry, network listener, external database, or first-run download exists.

## Isolation and resource boundary

`PCSearch.VisualWorker` is published as a self-contained ordinary-user executable. The parent uses two independent persistent channels so the text and vision graphs are never required in one worker process. Both channels:

- reject LocalSystem execution;
- run below normal priority with sequential ONNX execution and two CPU threads;
- process one request at a time with bounded JSON input/output and explicit UTF-8 transport;
- have timeout/cancellation kill, restart, and idle-exit boundaries;
- verify model/tokenizer hashes before inference;
- never run in the privileged journal service.

Supported JPEG, PNG, BMP, GIF, and TIFF sources are opened read-only with shared filesystem semantics, limited to 100 MiB, checked before and after decoding, and requested from Windows Imaging Component at 256×256. Full-resolution images are not retained in memory or persisted in the index. Background admission is one image at a time, below normal priority, rate-limited, and deferred after interactive search.

Measured worker peaks were 610,660,352 bytes for the text graph and 267,116,544 bytes for the image graph. They were sampled in separate processes and are not summed as if simultaneously retained; idle exit releases them.

## Persistence and incremental correctness

Schema 10 adds `visual_documents`, one vector per stable `content_key`, with source size/modification, model version, state, and bounded error. SQLite is the durable source. `visual-v1.hnsw` is a separate persistent cosine graph; it validates ids, dimension, and metric on reopen and rebuilds from SQLite if missing or corrupt.

The background service indexes only pending supported images. Before commit SQLite rechecks the current metadata fingerprint, rejecting an embedding produced for a replaced file. Stable NTFS identity reuses a vector after path-only rename; modification replaces it; delete removes the orphan; failure remains terminal until source/model state changes. Disable stops both workers immediately, hides visual query results, and retains vectors for reversible re-enable.

End-to-end acceptance watched two generated images and proved off→on embedding, Arabic red-car/sea relevance, unchanged source bytes, vector replacement after modification, rename convergence, delete cleanup, and disable-with-persistence behavior. Every generated/destructive source was confined to the repository `test-data` tree.

## Automated acceptance and security

The complete Release suite contains 81 passing tests with zero failures. The solution builds with zero warnings and zero errors. Coverage adds:

- real pinned text and vision model inference and normalized 768-dimensional vectors;
- exact Arabic UTF-8 worker transport through the pinned tokenizer;
- red-car/sea ranking above a synthetic tree scene;
- before/after source/model integrity and stale-source rejection;
- schema 1→10 migration, persistence, version invalidation, OCR separation, and orphan cleanup;
- persistent visual HNSW reopen and settings persistence;
- live create/rename/modify/delete/disable convergence.

All Phase 2–7 tests remain green. A current transitive vulnerability audit of all 38 projects reported no known vulnerable NuGet packages. License/provenance review accepted the pinned Apache-2.0 model/export and existing ONNX/tokenizer/HNSW runtimes.

## Performance acceptance

The CPU benchmark generated one 2048×1536 PNG under `test-data`, verified its SHA-256 was unchanged, and measured the real isolated workers:

| Visual measurement | Result |
|---|---:|
| Cold image inference | 748.87 ms |
| Warm image P50 / P95 | 29.44 / 31.44 ms |
| Cold Arabic text inference | 455.46 ms |
| Warm Arabic text P50 / P95 | 12.47 / 13.77 ms |
| Persistent vectors / dimensions | 2,000 / 768 |
| SQLite vector store | 3,346.75 ms |
| HNSW build | 1,665.63 ms |
| HNSW query P50 / P95 | 0.110 / 0.123 ms |
| HNSW reopen | 15.42 ms |
| HNSW file | 6,451,417 bytes |

The unchanged Phase 6 collection benchmark reran on schema 10: 100,000-row ingest was 15,371 rows/s; ordinary collection P95 remained roughly 28–43 ms, recursive Recent/Large/Old Large/Unsorted views stayed below 474 ms, quick fingerprint read only 192 KiB, and full SHA-256 remained 1,988 MiB/s. No order-of-magnitude storage, query, or hashing regression occurred.

## UI and live-index regression

The Impeccable harden/polish pass kept Visual as one quiet reversible footer control next to OCR. The field's accessible name and tooltip now cover “what appears in images.” No AI dashboard, mode tab, thumbnail grid, confidence meter, model terminology, or extra primary action was introduced. Native controls, High Contrast mappings, stable keyboard focus, result virtualization, and the 760×520 minimum remain intact.

| Real WPF mode | Operations | P50 | P95 | Maximum | Longest pump delay |
|---|---:|---:|---:|---:|---:|
| Idle | 0 | 124.91 ms | 138.76 ms | 139.47 ms | 0.77 ms |
| Stress, accepted rerun | 14,500 | 132.03 ms | 279.67 ms | 283.32 ms | 277.87 ms |

Both samples completed 40/40 searches, rapid replacement, final create/delete checks, visible/enabled accessible OCR/Visual/Organizer controls, no 600 ms timeout, no message-pump delay above 500 ms, and graceful exit. Accepted stress UI peak working set was 236,326,912 bytes.

The accepted post-stress incremental verifier examined 4,128 entries in 44.47 ms, kept `full_scan_count` at 1→1, consumed six journal batches, and reported zero missing, extra, wrong-metadata, or duplicate paths. A bounded watcher-queue burst requested USN reconciliation twice; journal continuity recovered it without a full scan.

## Self-contained publish and installer acceptance

The final x64 publish contains version-matched app, content worker, OCR worker, text-semantic worker, visual worker, duplicate/Organizer identity worker, and journal service. Every PCSearch executable reports:

```text
0.8.0+d7f9f6d61d02cfd07a1302cd688271b8fa9bcebc
```

The full offline installer passed the elevated lifecycle: upgrade, installed UI launch, OCR source-integrity smoke, E5 384-vector/model-integrity smoke, SigLIP 2 Arabic-text and image 768-vector/source/model-integrity smoke, duplicate exact-hash/source-integrity smoke, uninstall payload/service removal, per-user data preservation, clean reinstall, delayed-auto LocalSystem journal-service validation, and repeated installed smokes.

Final Phase 8 artifact built from implementation commit `d7f9f6d`:

- Path: `D:\Projects\PCSearch\artifacts\installer\PCSearch-Setup.exe`
- Build completion: 2026-08-24 20:28 UTC
- Size: 573,721,064 bytes
- SHA-256: `FD0BE145A445CE1E96BAB4F7584A8E9323ECD5D7885561AAEFABE9FE2F037665`

Machine-readable evidence is under `artifacts/benchmarks`, the Phase 8 WPF result files, and `artifacts/installer-lifecycle/result.json`. The installer remains unsigned. Clean Windows 10/11 VM, physical removable media, long-duration idle, million-row scale, code signing, and direct hard-link-set enumeration remain later hardening work and are not claimed here.
