# Phase 3 — Full Text acceptance report

Date: 2026-08-24
Version: 0.3.0
Platform: Windows 11 Pro x64, .NET 10.0.11, SQLite FTS5

## Shipped scope

- Read-only extraction: TXT/Markdown, CSV/TSV, JSON/JSONL, XML/YAML, HTML/XHTML, common source/configuration formats, DOCX, XLSX, PPTX, and PDF.
- `IContentExtractor` plus a versioned isolated `PCSearch.ContentWorker` running under the interactive account at below-normal priority. The worker refuses LocalSystem.
- One bounded request at a time, 32 MiB source limit, 2,000,000-character result limit, 30-second per-file timeout, cancellation/kill/restart, and per-file error state.
- SQLite schema 4 migration, `content_documents` fingerprints, FTS5 `unicode61`, BM25, phrase/prefix search, highlighted snippets, type/recency tie-breaking, and metadata-first merging.
- Race-safe result commit: extraction is discarded when size or modification time changed before commit. Deletes cannot surface orphan text, and orphan derived rows are cleaned.
- Stable NTFS identity keys preserve extracted text across path-only rename/move. A full scan marks files for validation, then clears matching fingerprints without reopening unchanged content.
- Interactive foreground protection: one worker, below-normal priority, one-second search deferral, and throttled completion notifications.

Original files are opened with read access and `FileShare.ReadWrite | FileShare.Delete`; no extractor has a write path. SHA-256 checks before/after real DOCX/XLSX/PPTX/PDF extraction remained identical.

## Dependency and redistribution decision

| Component | Version | Package/source license | Decision |
|---|---:|---|---|
| Open XML SDK | 3.5.1 | MIT | Approved for DOCX/XLSX/PPTX binary redistribution. |
| PdfPig | 0.1.16 | Apache-2.0 plus bundled PDFBox/Adobe notices | Approved for commercial/offline binary redistribution with installed notices. |

Versions and license metadata were checked against the official NuGet registry and upstream repositories on 2026-08-24. `THIRD-PARTY-NOTICES.txt` and exact license/attribution files are copied into every publish and installer. The complete solution vulnerability scan reported no known direct or transitive vulnerable packages from NuGet.org.

## Automated acceptance

Release suite: 43/43 passed, 0 failed.

The new coverage proves:

- Unicode TXT and safe HTML text extraction with bounded output.
- Real generated DOCX/XLSX/PPTX/PDF extraction and unchanged source SHA-256.
- Corrupt PDF containment and file-size rejection through the real worker process.
- Phrase, prefix, snippet, metadata authority, and FTS result merging.
- Stale extraction rejection after a modification race.
- NTFS stable-identity rename reuse with no pending re-extraction.
- Real-folder initial content, modification invalidation, and delete convergence.
- Every previous Phase 2 Core/Database/Indexer/Windows/Integration regression.

## Performance acceptance

Phase 2 direct-search baseline was reproduced from the final Phase 2 tag with the same loop. At 10,000 rows, Phase 3 metadata P50/P95 was 2.475/2.914 ms versus 2.398/2.615 ms (+3.2%/+11.4%), inside the 15% gate.

Final real WPF idle P50/P95 was 125.36/140.43 ms versus 125.04/151.05 ms. Under 14,500 simultaneous filesystem operations it was 137.35/278.49 ms versus 131.86/280.67 ms. The final idle run followed the accessibility/live-region finish pass and completed 40/40 queries with no message-pump stall or timeout, correct rapid-query replacement, graceful app exit, and a written app-metrics artifact. The stress run had no message-pump delay above 250 ms, no 600 ms timeout, correct final create/delete state, and graceful app exit.

The persistent worker processed 1,000 UTF-8 documents / 1,147,000 characters in 286.70 ms (3,488 files/s; 0.470 ms per-file P95). Direct 10,000-row FTS P50/P95 was 2.246/2.521 ms.

## Installer and privilege acceptance

The 0.3.0 self-contained publish contains `PCSearch.exe`, `ContentWorker/PCSearch.ContentWorker.exe`, `JournalService/PCSearch.JournalService.exe`, notices, parsers, and the .NET runtime. The final `PCSearch-Setup.exe` is 123,724,135 bytes with SHA-256 `28828132D36FF48142974CFC67BC7B6C230FF15C9EE1B16EA267B826FACE1A9D`. Its elevated lifecycle validates upgrade from the installed 0.2.1 payload, application/service/worker version, user-data preservation, installed UI launch, uninstall payload/service removal, clean reinstall, and installed notices/licenses.

The journal service remains LocalSystem and contains no document parser. The content worker is started only by the WPF process, runs under the interactive user, exposes no network listener, and exits with the app.

## Deferred items

- Physical removable-volume sign-off remains blocked because no removable USB device is attached. This is the only Phase 2 hardware item and does not invalidate Phase 3.
- OCR, semantic models, collections, organizer actions, image AI, and media processing are not part of 0.3.0.
