# Product

<!-- impeccable:product-schema 1 -->

## Platform

Windows desktop (native WPF). This value comes directly from the supplied implementation brief; the design helper's web/iOS/Android platform taxonomy does not include Windows desktop.

## Stack

C# on .NET 10 LTS, WPF, SQLite, dependency injection, async operations, and a self-contained Windows x64 distribution. This is explicitly required by the supplied brief.

## Users

Windows users who need to find local files immediately by name or path without sending private data to a cloud service. The first milestone is intentionally limited to a controlled indexed folder.

## Product Purpose

PCSearch is a private, offline-first search utility for local files. Its proven foundation launches, indexes a chosen folder, returns filename/path matches while the user types, and reflects create, delete, and rename operations automatically. Version 1.1 extends that foundation with image-as-query and explicitly enabled local face matching without weakening the literal search path.

## Positioning

The durable mechanism is a local staged index: cheap filesystem metadata becomes searchable first, while full text, OCR, and local AI remain independent later stages.

## Operating Context

The product runs on Windows 10/11 x64, remains quiet while idle, uses no network service, and lets the user choose an indexed folder. Keyboard-first search and Arabic/English filenames are part of normal use.

## Capabilities and Constraints

- Current: filename/path, full-text, Arabic/English OCR, local text-semantic and image-semantic search, choose/drop/paste image queries, similar-image search, multilingual media transcripts, reliable USN recovery, index-backed smart collections, large-file/folder views, exact duplicate reporting, and contextual organization with preview, explicit apply, durable log, and verified undo.
- Current privacy-sensitive capability: face search is off until explicitly enabled for selected folders; multiple faces, conservative possible-match results, adjustable threshold, local People clusters, optional local labels, exclusions, rebuild, label clearing, and complete derived-face-data deletion are available without identity or attribute inference.
- Current vector architecture: SQLite remains authoritative, the original HNSW engine remains the default, and pinned Zvec 0.6.0 is an opt-in Windows x64 backend behind the same narrow abstraction.
- Current delivery: a fully offline self-contained installer containing every approved runtime/model and isolated ordinary-user worker.
- Required later: recall/soak work before considering Zvec as default, hardening, signing, and the external clean-machine/removable-drive matrix.
- No Electron, Docker, Python runtime, cloud API, subscription, or network server.
- Mutable data belongs under the current user's local application-data directory, never Program Files.

## Brand Commitments

The confirmed product name is PCSearch. Reliability, search speed, index correctness, and resource efficiency outrank visual novelty.

## Evidence on Hand

Phase reports and machine-readable local artifacts record build, test, benchmark, WPF stress, source-integrity, and elevated installer-lifecycle acceptance. No logo or commercial brand assets were supplied; future work must not fabricate them.

## Product Principles

- Make filesystem truth boringly reliable before adding intelligence.
- Keep exact filename/path search authoritative and immediately available.
- Stay local, private, offline, and quiet at idle.
- Isolate expensive stages so each can be disabled or recovered independently.
- Ship a self-contained experience that hides infrastructure from the user.

## Accessibility & Inclusion

Keyboard navigation, visible focus, DPI scaling, screen-reader-friendly control names, and Arabic/English text are explicit requirements.
