# Phase 4 — Offline OCR Acceptance Report

Date: 2026-08-24
Version: 0.4.0
Status: complete

## Product scope

Phase 4 adds locally switchable OCR without weakening the filename/path reliability floor or Phase 3 full-text search. Arabic, English, and mixed text can be indexed from PNG, JPEG, BMP, TIFF, and image-only PDFs. Results are searchable immediately through the same WPF window and are labeled as OCR matches with snippets/highlights.

OCR is enabled on first run and remains reversible from the main window. Likely photographs are skipped unless their filenames identify them as documents or screenshots, and PDFs with useful ordinary extracted text do not enter the OCR pipeline. All normal operation remains offline with no cloud service, telemetry, external database, Python, or separate runtime setup.

## Isolation and resource controls

- `PCSearch.OcrWorker` is a separate self-contained ordinary-user process. Both coordinator and worker refuse LocalSystem.
- It processes one item at a time at below-normal priority with one OpenMP OCR thread and exits after five idle minutes.
- The coordinator uses a bounded one-item queue, 250 ms rate limit, one-second interactive-search deferral, cancellation, and a 60-second timeout/kill boundary.
- Input is read-only and bounded to 50 MiB, 20 megapixels per image, 25 PDF pages, and 2,000,000 output characters.
- Image/PDF decoding and Tesseract execute outside WPF. A corrupt file or native worker failure cannot terminate the UI, change a journal checkpoint, or modify the source.

## Index behavior

Schema 5 separates ordinary extracted text (`content_body`) from OCR text (`ocr_body`) and adds independent `ocr_documents` fingerprint/status/error state. Search selects the matching column for snippets and marks OCR results distinctly. A failure in one processor preserves valid text from the other.

The coordinator rechecks source size and modification time before committing a result. Stable NTFS identity preserves valid OCR across rename, content changes invalidate it, late/stale results are rejected, and delete removes orphaned state. Enable/disable state is stored in per-user JSON; invalid settings fail safely to disabled.

## Runtime and redistribution

The installer contains Tesseract wrapper 5.2.0, engine/native dependencies, PDFtoImage/SkiaSharp/PDFium, and pinned `tessdata_fast` models:

| Model | SHA-256 |
|---|---|
| `ara.traineddata` | `E3206D3DC87FD50C24A0FB9F01838615911D25168F4E64415244B67D2BB3E729` |
| `eng.traineddata` | `7D4322BD2A7749724879683FC3912CB542F19906C83BCC1A52132556427170B2` |

Publish refuses a model hash mismatch. The installer also bundles Microsoft's signed x64 Visual C++ redistributable version 14.44.35211.0 with SHA-256 `CC0FF0EB1DC3F5188AE6300FAEF32BF5BEEBA4BDD6E8E445A9184072096B713B`; installer construction verifies both hash and Microsoft Authenticode signature. Complete notices and upstream licenses ship in the application payload.

## Automated and real-input acceptance

The final automated suite contains 52 tests. OCR coverage includes real generated Arabic, English, mixed text, raster images, image-only PDF, likely-photo skipping, corrupt-input recovery, settings persistence, source-hash preservation, and automatic disabled/enabled/create/modify/rename/delete convergence. Database coverage includes schema 1→5 and 4→5 migration, Phase 3 text preservation, independent bodies, stale-result rejection, rename reuse, OCR ranking/snippets, and failure isolation.

The published self-contained OCR worker passed a direct mixed-language smoke test with unchanged source hashes. Dependency vulnerability audit reported no known vulnerable NuGet packages.

## Performance acceptance

| Measurement | Result |
|---|---:|
| OCR workload | 16/16 pages |
| OCR elapsed / throughput | 1,624.64 ms / 9.85 pages/s |
| OCR CPU | 94.25% of one logical core |
| OCR peak working set | 78,409,728 bytes |
| 10,000-row metadata P50/P95 | 2.3775 / 2.5769 ms |
| 10,000-row FTS P50/P95 | 2.1212 / 2.3187 ms |
| Real WPF idle P50/P95 | 124.65 / 140.72 ms |
| Real WPF 14,500-op stress P50/P95 | 139.35 / 279.54 ms |

Foreground latency remains inside the Phase 2/3 envelope. Idle had no UI delay above 100 ms. Stress had five above 100 ms, one above 250 ms, none above 500 ms, correct final state, no timeout, and graceful shutdown.

## UI finish pass

The OCR control and footer were inspected in the native WPF application at 1080×720 and 760×520. The final review passed after binding the live accessibility name to the actual OCR state, making retry/fallback/progress text truthful, and bounding long filenames with ellipsis plus full tooltip. Search and result hierarchy remain dominant and the narrow layout remains usable.

## Installer acceptance

The full offline `PCSearch-Setup.exe` passed elevated upgrade, uninstall, per-user data preservation, clean reinstall, delayed-auto LocalSystem journal-service checks, OCR worker/model hash checks, direct installed-worker OCR with unchanged source, and installed-UI launch/exit. Evidence is `artifacts/installer-lifecycle/result.json`.

Final acceptance artifact built from Phase 4 commit `8a8035e`:

- Size: 182,974,031 bytes
- SHA-256: `628E404C393BF1E6F92CEE70E378788EF39DBC5D1265D2F424AB6FFE2A956226`

The artifact remains unsigned. Clean Windows 10/11 VM, physical removable media, long-duration, million-row, and public code-signing acceptance remain product hardening work rather than Phase 4 implementation claims.
