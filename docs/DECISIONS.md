# Architecture Decisions

## ADR-001 — Metadata search remains independent from deep indexing

- Problem: OCR/AI work could delay basic file discovery.
- Options: one combined pipeline; or independent metadata and derived-content stages.
- Selected: metadata is committed first and searched independently.
- Reason: filename/path correctness is the product's reliability floor.
- Tradeoff: later ranking must merge results from multiple stores/stages.

## ADR-002 — SQLite with one asynchronous writer and concurrent readers

- Problem: scans and filesystem events can write while the UI searches.
- Options: shared long-lived connection; unrestricted connections; or serialized writes with short pooled connections.
- Selected: serialized transactional writes, WAL, and separate pooled read connections.
- Reason: predictable lock behavior without a server process.
- Tradeoff: write throughput is intentionally bounded; batching carries most of the performance load.

## ADR-003 — Successful-scan versioning for reconciliation

- Problem: deleting unseen rows during a cancelled/failed scan can corrupt the index.
- Options: clear and rebuild; delete while enumerating; or mark rows with a scan generation and sweep only after success.
- Selected: monotonically increasing `scan_version` with a post-success stale-row sweep. Every upsert atomically uses at least the root's current generation, preventing a watcher event captured before a scan from lowering an already-current row and making the sweep remove it.
- Reason: the previous usable index survives cancellation and per-directory failures.
- Tradeoff: interrupted scans may temporarily leave stale results until the next reconciliation.

## ADR-004 — FileSystemWatcher now, USN Journal next

- Problem: the first milestone needs automatic create/delete/rename updates, while complete NTFS missed-event recovery is substantially larger and elevated/native work.
- Options: block the milestone on USN; poll; or use watcher events plus reconciliation and add USN behind an interface.
- Selected: debounced watcher events, overflow-triggered reconciliation, and a periodic safety scan behind `IFileChangeMonitor`.
- Reason: proves the user-visible loop without continuous polling and preserves the replacement boundary.
- Tradeoff: changes made while the app is closed currently require startup reconciliation rather than USN replay.

## ADR-005 — Per-user, self-contained application

- Problem: the target PC must not understand or install .NET/SQLite components.
- Options: framework-dependent install, machine-wide service, or per-user self-contained WPF app.
- Selected: self-contained win-x64 publish and per-user installation/data.
- Reason: no elevation, no manual runtime, and no cross-user index leakage in v0.1.
- Tradeoff: larger installer size and no indexing while the user process is stopped.

ADR-004 and ADR-005 describe the Phase 1 boundary and are superseded for NTFS recovery by the decisions below. Per-user data isolation remains unchanged.

## ADR-006 — Privileged journal reader, unprivileged UI

- Problem: direct NTFS volume access required by `FSCTL_READ_USN_JOURNAL` is denied to a standard-user process, while elevating the entire WPF application would expand risk unnecessarily.
- Options: elevate the UI; prompt through a transient helper; abandon USN; or install a narrow service.
- Selected: a self-contained LocalSystem service performs journal query/read, final-path resolution, and bounded one-time journal activation when NTFS reports that no journal is active. The UI remains a standard-user process.
- Security boundary: local named pipe only; no TCP; protocol v1; two whitelisted operations; 64 KiB request/8 MiB response limits; 2-second connect, 10-second client-request, and 5-second service-request bounds; four concurrent clients maximum; remote-network SID denied. The client fails closed unless the pipe owner is LocalSystem. The service impersonates the caller for accessible-root validation and resolved-path ACL filtering, requires a stable-volume match, and is installed under protected Program Files. Activation uses `FSCTL_CREATE_USN_JOURNAL` with a 64 MiB target/8 MiB delta, never deletes a journal, and never resizes an existing journal.
- Tradeoff: installation requires elevation and service lifecycle/upgrade testing.

## ADR-007 — Atomic journal checkpoint in SQLite

- Problem: persisting `LastProcessedUsn` before index updates can permanently skip changes after a crash.
- Selected: apply a coalesced journal batch and update its checkpoint in the same serialized SQLite transaction.
- Guarantee: mutations and checkpoint both commit, or neither does. Duplicate replay is supported by identity upserts and idempotent deletes.
- Evidence: exception injection and a separate process `FailFast` test both leave the old checkpoint intact and replay successfully.

## ADR-008 — Cached full paths plus stable identity

- Problem: path-only identity loses continuity across rename/move; a fully hierarchical reconstruction model would complicate fast Phase 1 search.
- Selected: retain cached full paths, add volume/file/parent identity, and update a directory subtree with one SQL prefix rewrite.
- Tradeoff: descendant path caches still change, but future derived state is preserved and no extraction work is triggered.

## ADR-009 — Full reconciliation is a correctness fallback

- Problem: journal reset, wrap, malformed data, or non-NTFS volumes cannot prove incremental continuity.
- Selected: valid journal replay first; otherwise selected-root reconciliation. `full_scan_count` instruments every checkpointed full scan.
- Tradeoff: exceptional discontinuity can cost a full scan, while routine valid NTFS restart does not.

## ADR-010 — Expensive processing runs in bounded user-level workers

- Status: implemented for Full Text in Phase 3, OCR in Phase 4, text-semantic embeddings in Phase 5, duplicate hashing in Phase 6, and visual-semantic embeddings in Phase 8; binding for later expensive processors.
- Problem: future document parsers, OCR engines, native model runtimes, and media decoders can leak memory, hang, or crash on malformed input.
- Options: run inside WPF; run inside the LocalSystem journal service; or dispatch bounded batches to separate ordinary-user worker processes.
- Selected: the per-user coordinator owns independent bounded queues and launches versioned workers under the interactive user's token. Content and OCR workers stay alive to amortize startup; the model-heavy semantic worker exits after two idle minutes. All run below normal priority, process one request at a time, and are killed/restarted by the parent on per-file timeout or cancellation. The OCR engine is additionally limited to one OpenMP thread; semantic ONNX inference uses two CPU threads. Every worker uses validated bounded input/output and idempotent fingerprint-checked result commit.
- Privilege rule: extraction, OCR, embeddings, transcription, and image analysis must never execute as LocalSystem. The privileged journal service remains limited to volume/USN operations.
- Crash boundary: worker failure marks/retries that job within policy; it cannot kill the WPF coordinator, corrupt the metadata checkpoint, or affect the journal service.
- Backpressure rule: every ingress is bounded. Queue-full behavior is observable and explicit; an unbounded staging channel in front of a bounded queue is not acceptable.
- Tradeoff: persistent IPC retains a small ordinary-user process while content remains queued, but measured throughput is 3,488 small text files/s versus repeated process startup. The worker is disposed with the app and never crosses the LocalSystem boundary.

## ADR-011 — Hard links are paths sharing identity

- Problem: NTFS permits multiple directory entries for one file reference. A unique volume/file-identity row silently loses valid searchable paths.
- Selected: `normalized_path` remains unique, while `(volume_id, file_reference)` is a non-unique lookup index. Full scans and watcher upserts commit every path.
- Incremental rule: ordinary single-path rename preserves identity and derived flags. A hard-link-set change or rename on an already multi-path identity requests selected-root reconciliation because one USN record does not prove the complete link set.
- Future option: enumerate the live link set with Windows link-name APIs if measurements show reconciliation cost matters.

## ADR-012 — Reparse entries are indexed but directory targets are not traversed

- Problem: following junctions, symbolic links, or mount points can create loops, duplicate paths, cross volume boundaries, and unexpected indexing outside the selected root.
- Selected: index the reparse entry's own metadata and never push a directory reparse point onto either full-scan or targeted-scan traversal stacks. File placeholders remain metadata-only and are not hydrated.
- Tradeoff: files reachable only through a link require selection of their real location as an index root.

## ADR-013 — OCR is reversible, local, isolated, and independently searchable

- Problem: screenshots and scanned documents contain searchable text, but native image/PDF decoders and OCR engines are expensive and process untrusted bytes. Running them on every image would also waste resources on photographs.
- Selected engine: Tesseract 5 through the MIT-licensed .NET wrapper, with pinned `tessdata_fast` Arabic and English models. Models are hash-verified during publish. PDFtoImage/SkiaSharp/PDFium render image-only PDF pages inside the same ordinary-user worker. Redistribution notices and upstream licenses ship with the installer.
- Admission: OCR is enabled on first run and remains reversible in the main window. When enabled, supported raster files are considered; JPEG preflight rejects likely photographs unless the filename suggests a document or screenshot. PDFs enter OCR only when ordinary PDF extraction succeeded but produced fewer than 32 characters.
- Resource boundary: one bounded job, 250 ms admission interval, interactive-search deferral, one engine thread, below-normal priority, 50 MiB/20 MP/25-page/2,000,000-character limits, 60-second timeout, cancellation kill, and five-minute idle exit. LocalSystem execution is rejected by both parent and worker.
- Storage: schema 5 gives FTS independent `content_body` and `ocr_body` columns plus separate `ocr_documents` fingerprints/state. One processor can fail or refresh without destroying the other's valid text. Stale results are rejected; stable-identity rename reuses them; content modification invalidates them.
- Privacy and source integrity: processing is offline, has no telemetry/network path, and sources are opened read-only. Acceptance hashes source files before and after real OCR.
- Tradeoff: the offline installer is materially larger, and conservative photo/PDF admission can produce false negatives. Explicit document/screenshot naming and later user controls are safer than unbounded background OCR.

## ADR-014 — Semantic search uses pinned E5 ONNX plus rebuildable local HNSW

- Problem: natural-language Arabic/English queries need meaning-based retrieval without weakening literal search, uploading private text, installing Python, or introducing a vector database server.
- Model/runtime: pinned `intfloat/multilingual-e5-small` revision `0e60b8d9d2166d80387f86e3b48ec9ced55f4d15`, quantized INT8 ONNX graph, Microsoft.ML.OnnxRuntime CPU 1.29.0, and Microsoft.ML.Tokenizers 2.0.0. Upstream metadata declares MIT; exact hashes and notices ship with the installer.
- Tokenization: SentencePiece ids are remapped to the XLM-R reserved-token layout, sequences are wrapped in `<s> … </s>`, and the required E5 `query: ` / `passage: ` prefixes are applied. Mean-pooled 384-dimensional vectors are L2 normalized.
- Storage/index: schema 6 transactionally stores source/model fingerprints, bounded chunks, and vectors. Hnsw.Net 0.1.4 provides an embedded cosine ANN file. SQLite is authoritative; missing, stale, or corrupt HNSW is rebuilt and atomically persisted. A reader/writer guard prevents search/rebuild disposal races.
- Ranking: metadata/FTS results render first and keep their order; accepted semantic file results append after de-duplication with their best chunk snippet. A calibrated absolute floor rejects unrelated nearest-only results. If AI fails, exact and full-text results remain visible.
- Resource/privacy boundary: one below-normal ordinary-user worker, sequential CPU execution, two inference threads, 45-second timeout, one-candidate background queue, 75 ms rate limit, one-second interactive deferral, and two-minute idle process exit. The parent verifies model/tokenizer hashes. No cloud, telemetry, GPU requirement, network listener, Python, or LocalSystem execution exists.
- Tradeoff: the offline payload grows by roughly 124 MB of model/tokenizer data, cold query/model load is about 1.1 seconds on the acceptance machine, and the worker peaks near 341 MB before releasing memory after idle. This remains compatible with the 4 GB minimum target while exact search stays independent.

## ADR-015 — Smart collections are virtual; exact duplicates use tiered hashing

- Problem: useful file categories and storage views must stay current without moving files or rescanning the disk, while hashing every byte of every file would waste I/O and hard links would inflate savings.
- Collections: schema 8 stores indexed parent paths. Extension/name/time/size/volume predicates produce the standard virtual collections, and a recursive SQLite rollup derives folder sizes from indexed metadata. The UI exposes one compact selector in the existing search hierarchy; it introduces no organizer action or technical dashboard.
- Duplicate identity: schema 7 stores hashes by stable `content_key`. All hard-link paths remain visible, but the physical identity counts once for candidate grouping and reclaimable bytes.
- Tiering: group by size first; compute a versioned SHA-256 quick fingerprint from size plus at most three 64 KiB samples; compute full streaming SHA-256 only for matching size+quick groups. Zero-byte files are omitted because their reclaimable storage is zero.
- Safety: a below-normal ordinary-user worker opens sources read-only, validates size/modification before and after work, refuses LocalSystem, and is killed on timeout/cancellation. SQLite rejects stale commits. PCSearch reports locations and potential savings but has no automatic delete path.
- Tradeoff: exact groups appear progressively while background hashing completes, a quick fingerprint is only a filter rather than proof, and recursive large-folder queries cost more than a flat extension query. Full SHA-256 remains the only equality proof.

## ADR-016 — Organizer is explicit, contextual, no-overwrite, and identity-reversible

- Problem: useful organization must reduce loose-file clutter without guessing from extension, touching application/repository data, overwriting collisions, or offering a false Undo after a user edits a moved file.
- Analysis boundary: only immediate non-directory children of the explicitly selected indexed root are considered, capped at 5,000. At least two filenames must share a meaningful context/project token or year-month; extension-only grouping is forbidden. Nested folders are not reorganized.
- Protected scope: drive roots, Windows/Program Files/ProgramData/AppData, repository markers/ancestors, package/build/cache/game segments, linked roots, and application-like directories are refused. Executables, scripts, shortcuts, hidden/system/reparse entries, and directories are excluded.
- Workflow: Analyze is index-only; Dry Run is read-only and proves source metadata/full SHA-256, path containment, unique plan paths, and empty destinations. Selection becomes available only after proof. Apply requires a separate explicit confirmation and revalidates immediately before each move.
- Mutation rule: approved files move only into `Organized files\<Context>` under the selected root with `overwrite: false`. No Organizer delete operation exists. Filename collisions receive a previewed suffix, and any collision that appears after preview isolates that item without changing either file.
- Durable log/Undo: schema 9 writes operation and ordered item rows before mutation, including operation id, original/new paths, timestamp, full SHA-256, source fingerprint, status, and error. Undo runs in reverse and requires an unchanged destination plus an empty original path, then verifies the restored identity. Interrupted state is reconciled from logged identity and both paths.
- Isolation: content identity reuses the below-normal ordinary-user duplicate worker; both hashing and mutation reject LocalSystem. Successful moves enter the normal watcher/USN path rather than editing index rows directly.
- Tradeoff: full identity proof makes foreground Dry Run/Apply/Undo slower, conservative policy omits weak suggestions, and empty generated context folders may remain after Undo. These costs are preferable to destructive ambiguity.

## ADR-017 — Visual retrieval is optional, multilingual, and independent from OCR

- Problem: users should be able to find an image from an Arabic or English scene description without uploading private files, requiring a GPU/Python service, confusing detected text with pictured content, or degrading exact search.
- Model/runtime: pinned `google/siglip2-base-patch32-256` revision `7efccb86b5b6601bfe9e14326e1c11b40b68d44c` through the `onnx-community` export, Apache-2.0, using INT8 text and vision graphs plus the pinned Gemma SentencePiece tokenizer. Inputs are 64 text tokens or a downscaled 256×256 image; outputs are normalized 768-dimensional vectors.
- Isolation/resource rule: text and image graphs use separate persistent below-normal ordinary-user workers, sequential CPU execution, two inference threads, one request per channel, timeout/cancellation kill, idle exit, explicit UTF-8 transport, asset hashes, and LocalSystem refusal. This avoids retaining both models in one process and needs no dedicated GPU, Python, network listener, or cloud service.
- Storage/invalidation: schema 10 stores one versioned visual vector per stable `content_key`; a separate cosine HNSW file is a rebuildable acceleration cache. Source size/modification and model version reject stale commits. Rename reuse, modification replacement, deletion cleanup, corruption rebuild, and disable/re-enable behavior are automatic.
- Ranking/UI: metadata/FTS remains immediate and authoritative, then text-semantic, then relative-score visual additions after file-id de-duplication. OCR and visual state/results stay separate. One quiet reversible **Visual** footer control exposes only local ready/working/off state; the primary field says “what appears in images,” not model terminology.
- Privacy/source integrity: supported images are opened read-only, decoded directly to bounded inference resolution, checked before and after, and never copied into the database. Acceptance verifies source and bundled model/tokenizer SHA-256 before and after inference.
- Tradeoff: the installer grows from roughly 305 MB to 574 MB, cold model load takes hundreds of milliseconds, and the isolated text worker peaks near 611 MB on the acceptance machine. Separate processes, idle exit, optional disable, background rate limiting, and lexical-first rendering keep the 4 GB minimum target and foreground search usable.
