# Architecture

```text
PCSearch.App (WPF, standard user)
        │
        ├── FileSystemWatcher ── low-latency live notification
        ├── SQLite metadata + FTS5 index
        ├── bounded content queue
        │          │
        │          ▼
        │   PCSearch.ContentWorker (standard user, below-normal priority)
        │          │
        │          └── read-only TXT / Open XML / PDF extraction
        ├── bounded OCR queue
        │          │
        │          ▼
        │   PCSearch.OcrWorker (standard user, below-normal priority)
        │          │
        │          ├── Tesseract Arabic + English language data
        │          └── read-only image / scanned-PDF rendering
        ├── bounded semantic queue + versioned vector collection
        │          │
        │          ▼
        │   PCSearch.SemanticWorker (standard user, below-normal priority)
        │          │
        │          └── CPU-only ONNX multilingual text embeddings
        ├── bounded visual queue + separate versioned vector collection
        │          │
        │          ├── PCSearch.VisualWorker[text] (standard user, below-normal)
        │          └── PCSearch.VisualWorker[image] (standard user, below-normal)
        │                     └── CPU-only SigLIP 2 text/image embeddings
        ├── explicit face scope + separate versioned vector collection
        │          │
        │          ▼
        │   PCSearch.FaceWorker (standard user, below-normal priority)
        │          │
        │          └── YuNet detection → five-point alignment → 256-D embedding
        ├── bounded optional media queue + timed FTS5
        │          │
        │          ▼
        │   PCSearch.MediaWorker (standard user, below-normal priority)
        │          │
        │          └── Media Foundation decode → 16 kHz PCM → Whisper CPU
        ├── bounded duplicate hash queue
        │          │
        │          ▼
        │   PCSearch.DuplicateWorker (standard user, below-normal priority)
        │          │
        │          └── quick sample fingerprint → full SHA-256 candidates
        ├── Smart Organizer (standard user, explicit foreground action)
        │          │
        │          ├── indexed context analysis → dry run → preview
        │          ├── full identity verification through DuplicateWorker
        │          └── no-overwrite move → durable log → verified undo
        │
        └── authenticated named pipe
                    │
                    ▼
       PCSearch.JournalService (LocalSystem)
                    │
                    ▼
          Native NTFS USN reader
                    │
                    ▼
       normalization / coalescing
                    │
                    ▼
       one serialized SQLite writer
```

`PCSearch.Core` owns records and contracts. `PCSearch.Database` owns schema migration through schema 14, filename/path candidate FTS, content FTS5, ranking, smart-collection queries, duplicate state, durable organizer logs, timed transcripts, text/visual/face semantic persistence, local People clusters/labels, and transactions. `PCSearch.Indexer` owns scans, watcher coalescing, journal normalization, recovery, and verification. `PCSearch.Content` owns extraction contracts, queue policy, and the document-worker client; `PCSearch.ContentWorker` loads document parsers outside WPF. `PCSearch.Ocr` owns OCR selection, limits, settings, queue policy, and the OCR-worker client; `PCSearch.OcrWorker` contains raster/PDF decoding and Tesseract. `PCSearch.VectorSearch` owns the narrow vector-engine contract, the established HNSW adapter, the optional Zvec adapter, collection manifests, writer ownership, and derived-index recovery. `PCSearch.Semantic` owns chunking, text embedding, worker lifecycle, and its versioned vector collection; `PCSearch.SemanticWorker` owns E5 tokenization and ONNX inference. `PCSearch.Visual` owns visual settings, background admission, image-as-query, two worker channels, result fusion, and its independent vector collection; `PCSearch.VisualWorker` owns SigLIP 2 tokenization, downscaled decoding, and ONNX inference. `PCSearch.Face` owns explicit scope/settings, admission, possible-match search, People clustering/labels, and the face vector collection; `PCSearch.FaceWorker` owns safe decoding, YuNet detection, five-landmark alignment, and Intel face embedding. `PCSearch.Media` owns opt-in settings, bounded admission, worker lifecycle, and timed result search; `PCSearch.MediaWorker` owns Media Foundation decode/resampling and Whisper CPU inference. `PCSearch.Duplicates` owns tiering, queue policy, hashing, and the worker client; `PCSearch.DuplicateWorker` is the isolated hashing executable. `PCSearch.Organizer` owns conservative admission, contextual suggestions, dry-run/apply/undo orchestration, and crash reconciliation; it reuses the ordinary-user hash worker for content identity. `PCSearch.Windows/Ntfs` is the only privileged native interoperability boundary.

## Filename/path scale boundary

Schema 12 maintains a contentless FTS5 trigram table over normalized filenames and paths. Queries obtain a bounded candidate set from that table and then apply the existing exact/prefix/path authority and deterministic ranking to canonical metadata rows. Content, OCR, and transcript FTS tables remain independent. Inserts, deletes, path changes, and relevant name/path updates maintain candidates in the same serialized writer transaction; metadata-only changes do not rewrite trigram rows.

SQLite readers use independent private caches with WAL snapshot isolation. Shared cache is intentionally disabled because real concurrent WPF/FTS pressure exposed table-lock behavior. The one-million-row acceptance therefore trades additional database space and slower initial bulk ingest for foreground query latency that does not scan every metadata row.

## First-run and hardware policy

Bootstrap settings are a small per-user JSON document separate from the SQLite data directory. First run detects logical processors, available memory, and usable drives; recommends Eco, Balanced, or Performance; requires an explicit indexed root and index-data location; writes settings atomically; and starts with progressive metadata results. A completed bootstrap skips onboarding on restart and reuses the existing database.

Profiles control bounded background pacing, one or two inference threads, and model idle timeouts. They do not change index correctness, search semantics, privilege boundaries, or source-file access. The user can later change optional OCR/semantic/visual/media features without reinstalling.

## Full-text boundary

The metadata row carries a stable `content_key`. On NTFS it derives from volume/file identity, so a path-only rename immediately rejoins existing derived text without reopening the source. Other filesystems use normalized path identity and safely re-extract after a rename. `content_documents` records source size, modification time, extractor version, state, and error code; schema-5 `ocr_documents` independently records the equivalent OCR fingerprint/state. `content_fts` stores derived document text and OCR text in separate columns.

The coordinator launches one persistent below-normal worker through redirected standard input/output. Requests contain only an absolute source path and fixed process-level limits. The worker is never installed as a service, refuses LocalSystem, opens sources read-only, and returns one bounded JSON response. The parent serializes requests, cancels or kills a hung worker after 30 seconds, restarts after failure, and commits text only if the current metadata fingerprint still matches. One malformed document therefore cannot crash WPF, advance a journal checkpoint, or publish stale text.

Interactive search defers the content queue for one second. Filename/path SQL runs first and retains exact/prefix/path authority; FTS5 BM25 results, type tie-breaking, recency, and snippets fill the remaining result budget. Content completion notifications are throttled so background progress cannot repeatedly cancel a live query.

## OCR boundary

OCR is a fully local derived-content stage enabled on first run with a persistent user control to disable it. The coordinator admits only PNG/JPEG/BMP/TIFF files and PDFs whose ordinary extraction produced fewer than 32 characters. JPEG preflight skips images that resemble photographs unless a document/screenshot filename hint is present. Selection and queue capacity are therefore decided before the expensive native runtime is invoked.

One persistent OCR worker handles one request at a time, runs below normal priority with one OpenMP engine thread, and exits after five idle minutes. It refuses LocalSystem and reads source files without modifying them. Requests enforce a 50 MiB source limit, 20-megapixel image limit, 25-page PDF limit, 2,000,000-character response limit, and 60-second parent timeout. Cancellation or timeout kills the process; the next job starts a clean worker. PDF pages are rasterized in that same unprivileged process.

The bundled `ara` and `eng` tessdata files are pinned and hash-verified at publish time. Result commit rechecks the current size/modification fingerprint, so a late result for a replaced file is rejected. Rename on stable NTFS identity reuses valid OCR; modification invalidates it; deletion cleans both state and FTS text. OCR failure clears only `ocr_body`, while normal extraction failure clears only `content_body`. Search marks OCR matches separately and derives its snippet from the matching column.

## Semantic AI boundary

Schema 6 adds `semantic_documents` and ordered `semantic_chunks`. The source for an embedding is the current ordinary extracted text plus OCR text. A SHA-256 text fingerprint, source size/modification fingerprint, and model version make re-embedding incremental and race-safe: a late result is rejected, path-only rename preserves a stable NTFS `content_key`, and content/OCR modification marks only that identity dirty.

`SemanticChunker` prefers paragraph and sentence boundaries, caps chunks at 1,200 characters with 160-character overlap, and limits one document to 256 chunks. The isolated worker uses the pinned quantized `intfloat/multilingual-e5-small` ONNX graph, Microsoft.ML.Tokenizers SentencePiece support, the required XLM-R vocabulary-id remapping, and E5 `query: ` / `passage: ` prefixes. Mean-pooled 384-dimensional vectors are normalized before they cross the JSON-line process boundary. The parent verifies model/tokenizer SHA-256, enforces a 45-second request limit, and kills/restarts a disconnected or timed-out worker.

The worker refuses LocalSystem, runs below normal priority with sequential ONNX execution and two intra-op CPU threads, and exits after two idle minutes so native model memory is released. There is no GPU requirement, Python runtime, network listener, cloud request, or vector database server.

SQLite remains the durable source of semantic chunks and vectors. A versioned vector collection accelerates cosine search through the default HNSW adapter or the opt-in Zvec adapter; it is validated against current durable records and rebuilt when missing, corrupt, or version-incompatible. Search applies an absolute multilingual-E5 relevance floor, maps the best accepted chunk back to each file, and returns that passage as the snippet.

Hybrid execution is lexical first: exact/prefix/path and FTS/BM25 results are rendered before query embedding completes, retain their order, and de-duplicate semantic additions by file id. Any semantic worker/index failure is logged locally and preserves those authoritative results. Typing defers background embedding for one second, and the semantic stage processes only one bounded candidate at a time.

## Visual semantic boundary

Schema 10 adds one `visual_documents` row per stable content identity. It stores the indexed source size/modification fingerprint, model version, state/error, and one normalized 768-dimensional embedding. It deliberately does not reuse OCR text, `semantic_chunks`, or the text-semantic HNSW. OCR answers “what text was read from this image”; visual retrieval answers “which image resembles this description.” Either stage may be disabled or fail without erasing the other's valid state.

The pinned model is `google/siglip2-base-patch32-256` at revision `7efccb86b5b6601bfe9e14326e1c11b40b68d44c`, exported as separate INT8 text and vision ONNX graphs. Gemma SentencePiece tokenization accepts Arabic and English descriptions. Image inference uses Windows Imaging Component inside the worker, requests a 256×256 decode, converts directly to bounded NCHW input, and does not retain full-resolution images. Supported admission is JPEG, PNG, BMP, GIF, and TIFF, with a 100 MiB source limit and before/after size/modification validation.

Text and image inference use separate persistent process channels. Each refuses LocalSystem, runs below normal priority with CPU-only sequential ONNX execution and two bounded inference threads, serves one request at a time, and exits after idle. This prevents the 283 MB text graph and 96 MB vision graph from needing to coexist in one worker. The parent hash-verifies both graphs and tokenizer, enforces request timeout/cancellation kill, defers background images after interactive search, and commits only while the current SQLite fingerprint still matches.

SQLite is authoritative for visual vectors. The independent visual collection validates durable ids/dimensions/version on reopen and rebuilds from SQLite when missing or corrupt. Path-only NTFS rename retains the vector through `content_key`; modification schedules replacement; deletion removes orphan rows and compacts/rebuilds the derived collection while idle. Disabling visual search immediately stops both model workers and suppresses visual query results but preserves stored vectors for reversible re-enable.

Search starts text-semantic and visual query work in parallel only after a non-empty query, while authoritative metadata/FTS results render immediately. Final fusion retains lexical order, then adds accepted text-semantic rows, then relative-score visual rows, de-duplicating by file id. A visual-only row uses the plain snippet `Visual match`; model/index failure never clears filename, path, FTS, OCR, or text-semantic results.

An explicit choose/drop/paste or indexed-result action may use the existing vision graph as the query encoder. This path does not require OCR or a related filename, excludes the query file when it is already indexed, and returns one top-level row per source identity. Background image indexing never changes the active user query.

## Vector backend boundary

`IVectorSearchEngine` is the only contract visible to semantic, visual, and face orchestration. `ExistingHnswVectorEngine` preserves the v1 on-disk Hnsw.Net behavior and remains the product default. `ZvecVectorEngine` pins Alibaba Zvec 0.6.0 behind the community `ZVec.NET` binding and is enabled only by the advanced `--vector-backend zvec` launch option. Each vector type has its own backend-specific path, collection version, dimensions, algorithm parameters, and manifest; changing backends does not rewrite SQLite or the other backend's derived file.

The Zvec adapter supports cosine HNSW, Flat, and IVF on the pinned Windows x64 build. DiskANN and RaBitQ are not exposed because those implementations are gated to Linux x86-64 in the reviewed release. The pinned managed binding does not implement native group-by, so PCSearch over-fetchs a bounded result set and groups by stable FileId in managed code.

One cross-process lease owns a Zvec collection writer. Native calls use a managed reader/writer guard; updates and deletes are serialized, while allowed reads can proceed concurrently. Rebuild writes a uniquely named staging collection, verifies the durable count, swaps directories atomically, and removes its backup only after the replacement opens. A killed writer, abandoned staging path, invalid manifest, incompatible version, corrupt collection, or count mismatch triggers cleanup/rebuild from SQLite without reading or changing source files. Derived recursive deletion is restricted to explicit `.zvec` collection paths and rejects drive roots and reparse points.

SQLite FTS5 remains the authoritative Arabic/English lexical engine. The separate 100,000-document Zvec FTS/hybrid experiment did not justify a second production text store or migration risk.

## Face search boundary

Schema 13 adds `face_documents`, multiple `face_embeddings` per stable source identity, `people_clusters`, and cluster membership/optional local label storage. A photo may own zero, one, or many FaceIds. The face vector collection stores FaceId with source FileId grouping, and search returns source images rather than duplicate top-level rows for every face.

Face scope is effectively off until the user enables the selected indexed folder. Optional settings support selected folders, all indexed images, exclusions, and an adjustable conservative search threshold. Deleting face data first turns the scope off, stops the worker, removes embeddings/clusters/labels, and rebuilds an empty derived vector collection; original photos and metadata/USN state are never changed.

The isolated worker refuses LocalSystem, runs below normal priority with one or two bounded OpenCV threads, accepts one UTF-8 JSON-line request at a time, and exits after idle. It verifies the pinned MIT YuNet detector and Apache-2.0 Intel `face-reidentification-retail-0095` ONNX model before launch. Safe WIC decoding caps file size and decode dimensions; detection operates on a bounded copy, five landmarks produce a 128×128 affine-aligned crop, and the normalized output is 256 dimensions. Source metadata is checked before and after processing, and timeout/cancellation kills only the worker.

Reference photos are explicit foreground queries. When several faces are detected the user selects one before comparison. Results are called possible matches, remain thresholded and grouped by source, and never assert identity. People clustering is an optional local connected-components pass over thresholded neighbors; it infers no names or attributes, preserves a user's label across overlapping reclusters, and exposes clear-label/delete controls.

## Media transcript boundary

Schema 11 adds `media_documents`, ordered `media_segments`, and an independent `media_fts` table. Each document records stable `content_key`, source size/modification, pinned model version, duration, state, and bounded error; each segment stores ordinal, start/end milliseconds, and transcript text. Search returns the best FTS5/BM25 segment with a formatted timestamp and never mixes transcript storage with OCR/document FTS columns or semantic vectors.

Media is opt-in and disabled on first run. When enabled, the background service admits one supported audio/video file at a time, waits behind interactive search, rate-limits jobs, and asks one persistent ordinary-user worker to process it. Path-only NTFS rename keeps the transcript through stable identity; modification schedules replacement; delete removes the searchable mapping and later orphan state; a source/model fingerprint mismatch rejects stale output transactionally.

The pinned multilingual OpenAI Whisper tiny `q5_1` model is loaded through Whisper.net 1.7.4/whisper.cpp with optimized and NoAVX Windows x64 CPU backends. The worker refuses LocalSystem, runs below normal priority with two threads, serves one JSON-line request at a time, and exits after idle. Windows Media Foundation opens the source read-only, extracts only its audio stream, and resamples it to a unique temporary 16 kHz mono WAV that is deleted in `finally`. Video frames are not decoded or sampled.

Parent and worker enforce a 4 GiB source limit, four-hour duration limit, 20,000-segment/two-million-character response limits, a 30-minute timeout with cancellation kill, explicit UTF-8 transport, and model SHA-256 verification. Source size/modification is checked before decode, after decode, after transcription, and once more inside the SQLite commit. Failure stays isolated to that identity and never affects metadata, documents, OCR, semantic, visual, duplicate, or journal operation.

## Smart collections and duplicate boundary

Smart collections are virtual SQLite queries over indexed path, extension, size, modification time, volume state, and duplicate state. Selecting a collection never moves, renames, or deletes a file. Recent means modified within 30 days; Large Files means at least 1 GiB; Old Large Files means at least 500 MiB and older than 365 days. Screenshot detection combines an image extension with filename hints. Unsorted means an unknown or absent extension. Offline Drives returns cached paths from volumes currently marked offline.

Schema 8 stores each entry's normalized parent path. A recursive CTE rolls indexed file sizes through indexed directory parents, so large-folder views do not enumerate the filesystem. Folder rollup queries run away from the WPF dispatcher and return a bounded result page. A directory result explicitly labels its size as index-derived.

Schema 7 stores one duplicate fingerprint per stable `content_key`, not per path. Candidate selection groups physical identities by size; hard-link paths sharing that key remain visible but count once. The quick tier hashes the file size plus either the entire file up to 192 KiB or 64 KiB samples from the start, middle, and end. Only size+quick groups with more than one physical identity enter the full streaming SHA-256 tier. Exact groups report `size × (physical copies − 1)` reclaimable bytes. Zero-byte files are skipped because they reclaim no storage.

Each hash request starts a self-contained below-normal ordinary-user worker. The parent permits one request at a time, enforces a ten-minute timeout/cancellation kill, pauses for two seconds after interactive search, and records a bounded terminal failure for an unchanged source. Both parent and worker reject LocalSystem. The worker opens the source read-only with shared read/write/delete access, validates size and modification time before and after hashing, uses a 1 MiB streaming buffer for the full tier, and never changes or deletes the source. A stale result is committed only while current indexed metadata still matches.

## Smart Organizer boundary

Organizer analysis is a foreground, explicitly opened secondary workflow. It reads at most 5,000 indexed non-directory rows whose normalized parent is the selected root and produces suggestions only when at least two filenames share a meaningful context/project token or year-month. It never groups by extension alone and never scans nested directories. The safety policy refuses drive roots; Windows, Program Files, ProgramData, and AppData; any repository ancestor or marker; package/build/cache/game paths; reparse roots; and application-like directories. Executables, scripts, shortcuts, hidden/system entries, and reparse files are excluded.

Dry Run performs no filesystem write. It rechecks direct-root containment, unique sources/destinations, the dedicated `Organized files\<Context>` destination boundary, collision state, source size/modification, and full SHA-256 identity. Full identity computation reuses the isolated below-normal `PCSearch.DuplicateWorker`, which refuses LocalSystem. The UI enables row selection only after this proof and calls Apply only after a separate confirmation dialog.

Schema 9 stores an operation header plus ordered item rows before the first move. Each item records operation id, original path, new path, timestamp, full SHA-256, source size/modification, status, and bounded error code. Apply revalidates identity and collision state, creates only the approved destination directory, and uses `File.Move(..., overwrite: false)`. It validates the destination hash after the same-volume rename and rolls back when possible if proof fails. Failures are isolated per item; no delete path exists.

Undo processes applied items in reverse order. It requires the original path to remain empty and the current destination metadata/full SHA-256 to match the log before moving it back without overwrite, then verifies the restored identity again. Changed, missing, linked, ambiguous, or colliding paths remain untouched. An interrupted Prepared/Applying/Undoing log is reconciled from the two paths plus the recorded identity the next time Organizer opens. The normal watcher/USN pipeline observes successful moves; Organizer never edits index rows directly.

## Identity

- Volume identity is `Volume GUID + formatted-volume serial`; a drive letter is only the current mount.
- A root stores its volume-relative path. Reconnecting the same volume at another mount updates the root and descendant path cache without creating a second index.
- An NTFS file is identified by `volume_id + file reference number`, but that pair is intentionally non-unique in the path table because a hard-linked file can have several valid directory entries. `normalized_path` remains unique.
- Directory rename/move updates descendant cached paths and indexed parent paths with one SQL statement. No content/OCR/embedding/hash work is performed for a stable unchanged identity.
- A hard-link-set USN event, or a rename on an identity already known to have several paths, requests selected-root reconciliation. This is correctness-first until direct link-set enumeration is justified.
- Directory junctions, symbolic links, and mount-point reparse entries are indexed as entries and never traversed. File placeholders are metadata-only and are not hydrated.

## Initial index race strategy

1. Start `FileSystemWatcher`.
2. Query the current journal `NextUsn`. If NTFS reports that no journal exists, the privileged service creates one with a 64 MiB target and 8 MiB allocation delta, then queries it again. Existing journals are not resized.
3. Enumerate the selected root in bounded batches.
4. Atomically sweep stale rows and store that pre-scan USN as the checkpoint.
5. Replay from the checkpoint to catch every change that raced the scan.

If the scan fails, stale rows are not swept and no new checkpoint is committed.

## Startup and crash recovery

With a matching journal ID and a checkpoint inside `[FirstUsn, NextUsn]`, startup reads only journal records after the stored USN. `full_scan_count` remains unchanged. Records are coalesced by file identity and final filesystem state is resolved when possible.

Each batch uses one SQLite transaction:

```text
BEGIN
  apply upserts/deletes/path moves
  save JournalId + LastProcessedUsn
  increment journal_batch_count
COMMIT
```

A forced process termination before commit leaves both mutations and checkpoint uncommitted. Re-reading the batch is expected and idempotent.

Journal ID change, deleted/wrapped history, an invalid checkpoint, malformed/no-progress data, or service loss never advances the checkpoint. The fallback hierarchy is journal replay → reconciliation → complete selected-root scan.

## Service and IPC security

Opening an NTFS volume for `FSCTL_READ_USN_JOURNAL` requires administrative access on supported Windows systems, so the WPF process is not elevated. The installer places the service under protected Program Files and runs it as LocalSystem.

The service accepts only version-1 `query` and `read` messages on a local named pipe. A `query` may perform the bounded, one-time activation described above when Windows reports `ERROR_JOURNAL_NOT_ACTIVE`; it cannot delete a journal or resize an existing one. The pipe denies remote/network principals, limits requests to 64 KiB and responses to 8 MiB, times out silent requests after five seconds, and admits at most four concurrent clients. The service verifies the requested root is locally accessible while impersonating the caller, rediscovers and matches the stable volume identity, bounds journal reads, and suppresses resolved paths the caller cannot access. The WPF client verifies that the pipe owner is LocalSystem before sending a request. The service exposes no general filesystem command and no network listener.

## Durability and fallbacks

SQLite uses WAL, foreign keys, a five-second busy timeout, `synchronous=FULL`, and `wal_autocheckpoint=1000`. Writes are serialized; reads use pooled independent connections. An upsert clamps its supplied scan generation to at least the root's current generation inside that writer transaction, so a watcher event captured before reconciliation cannot make the final sweep delete a freshly observed row. Non-NTFS roots retain watcher + reconciliation behavior. Missing removable volumes are marked offline rather than deleted.

The watcher ingress is a bounded 8,192-event channel with one reader. A full channel or native watcher overflow requests USN recovery; it never creates an unbounded task or transaction stream. Performance counters for queue depth/drop/reconciliation are enabled only by the acceptance harness.

Content, OCR, text-semantic, visual-semantic, face, media, and duplicate processing implement ADR-010 with independent bounded per-user queues and ordinary-user workers. Content/OCR lifetimes are amortized for throughput; model-heavy semantic/visual/face/media workers exit after idle; visual text and image graphs use separate channels; duplicate hashing uses one short-lived process per candidate. Every file retains a timeout/kill boundary. JSON-line channels explicitly use UTF-8 so Arabic paths and queries cannot depend on the machine's legacy console code page. No heavy processor is loaded into WPF or the LocalSystem journal service.
