# Phase 7 — Smart Organizer Acceptance Report

Date: 2026-08-24  
Version: 0.7.0  
Status: complete

## Product scope

Phase 7 adds a separate Smart Organizer workflow without weakening search or turning PCSearch into a cleanup utility. The main window keeps one compact **Organize…** entry beside the virtual collection selector. The secondary native window presents the required sequence:

```text
Analyze
→ Suggestions
→ Dry Run
→ Preview
→ User selects
→ Explicit Apply
→ Operation log
→ Undo
```

Analysis, Dry Run, and Preview are read-only. Apply is unavailable until Dry Run proves an item and the user selects it, then a separate confirmation explains the exact mutation and no-overwrite guarantee. There is no delete action.

## Contextual suggestions

Organizer queries indexed metadata rather than walking the selected tree. It considers at most 5,000 non-directory rows whose indexed parent is exactly the selected root; nested content and existing directory structures remain untouched. Meaningful normalized filename tokens and year-month patterns become contexts only when at least two loose files share them. Generic terms such as copy, document, image, report, screenshot, invoice, and their common Arabic equivalents are ignored.

Suggestions target:

```text
<selected root>\Organized files\<Context>\<original filename>
```

An extension never creates a group by itself. If the previewed name already exists, analysis chooses a visible numbered suffix. Apply still rechecks the path and refuses any collision that appears after preview.

## Protected scope

The safety policy rejects:

- entire drive roots;
- Windows, Program Files, Program Files (x86), ProgramData, roaming/local AppData;
- source repositories and their ancestors/markers, including Git, solution/project, Node, Rust, Go, Python, and Composer markers;
- package, build, cache, Steam/Epic/Xbox, and game paths;
- linked/reparse roots and linked destination directories;
- application-like folders containing executable plus library payloads.

Directories, executables, DLLs, installers, scripts, shortcuts, registry files, hidden/system entries, dotfiles, temporary files, and reparse entries are excluded from suggestions. The normal app has no bypass. The automated destructive tests receive a narrowly constructed allow-root only for the repository's `test-data` directory, while all other policy checks remain active.

## Dry Run and identity proof

Dry Run creates no destination directory and performs no move. For every proposed item it validates:

1. the source remains directly inside the selected root;
2. the destination remains inside the dedicated Organizer directory;
3. source and destination paths are unique within the plan;
4. no file or directory occupies the destination;
5. size and last-write time match indexed metadata;
6. file attributes remain ordinary and safe;
7. full SHA-256 identity is available for the current source.

Existing exact-duplicate hashes may be reused only when their stored size/modification fingerprint matches. Otherwise `PCSearch.DuplicateWorker` computes the full identity in its ordinary-user, below-normal, read-only, timeout-bounded process. The worker and Organizer both refuse LocalSystem execution.

## Apply, collisions, and crash state

Explicit Apply first writes a schema-9 operation header and ordered item rows, then marks the operation Applying. Each item records:

- `OperationId` and ordinal;
- `OriginalPath` and `NewPath`;
- UTC timestamp;
- full SHA-256 identity;
- source size and last-write timestamp;
- Prepared/Applied/Failed/Undone status;
- bounded isolated error code when applicable.

Immediately before each mutation, Apply repeats containment, current source metadata/full-hash, destination reparse, and collision checks. It creates only the approved destination directory and calls `File.Move` with overwrite disabled. The destination is hashed again; failed proof attempts a safe move-back and records failure. One inaccessible, changed, or colliding item does not overwrite anything and does not hide already completed rows.

If the process ends between durable intent and status completion, the next Organizer open reconciles Prepared/Applying/Undoing operations. It considers only unambiguous original/destination states and accepts them only when the recorded metadata and full identity still match.

## Verified Undo

Undo requires a second explicit confirmation. Applied items are processed in reverse order. Before restoring, PCSearch requires the original path to be absent and the current destination to retain recorded size, modification time, ordinary attributes, and full SHA-256. The restore uses no-overwrite move semantics and hashes the restored source again. A changed destination, missing file, linked directory, occupied original path, access failure, or ambiguous crash state remains untouched and is reported as a partial undo. Empty Organizer-created directories may remain; PCSearch does not delete them automatically.

Successful moves and restores are observed by the ordinary FileSystemWatcher/USN synchronization path. Organizer never edits file index rows to pretend a filesystem move completed.

## Automated and integration acceptance

The complete Release suite contains 77 passing tests with zero failures. The solution builds with zero warnings and zero errors. Phase 7 coverage includes:

- context grouping and proof that same-extension files alone produce no suggestion;
- root/repository/cache/application/reparse/attribute admission policy;
- read-only Dry Run and API-level explicit-approval refusal;
- collision suffix preview and apply-time collision recheck with no overwrite;
- source change and original-path collision isolation;
- complete operation fields/status persistence and schema 1→9/4→9 migration;
- apply/undo byte preservation and full identity verification;
- interrupted Applying operation reconciliation;
- real isolated ordinary-user worker identity;
- real watched-folder Apply and Undo convergence with unchanged Arabic/English source bytes.

Every Phase 7 destructive test and benchmark uses a unique descendant of `D:\Projects\PCSearch\test-data`; cleanup verifies that exact containment before removal. All Phase 2–6 regression tests remain green. A current transitive NuGet vulnerability audit of all 34 projects reported no known vulnerable packages. Phase 7 added no third-party library or model.

## Performance acceptance

The Organizer benchmark inserted 100,000 synthetic indexed rows and returned its bounded 5,000-item contextual preview in 158.59 ms. A separate real operation used ten generated files and the real isolated full-hash worker:

| Measurement | Result |
|---|---:|
| Context analysis, 100,000 indexed rows | 158.59 ms |
| Isolated full-hash Dry Run, 10 files | 911.91 ms |
| Revalidated Apply, 10 files | 1,659.34 ms |
| Revalidated Undo, 10 files | 1,580.57 ms |
| Source integrity | 10/10 unchanged SHA-256 |
| Durable final state | operation Undone; all items Undone |

The Phase 7 harness database lived on the project/test-data volume and ingested at 6,648 rows/s, so it is not used as a Phase 6 storage comparison. The unchanged Phase 6 harness rerun on schema 9 ingested 100,000 rows at 14,284 rows/s versus 15,722 rows/s on schema 8, a 9.1% difference. Full SHA-256 remained 1,937 MiB/s. No order-of-magnitude query, database-size, or throughput regression occurred.

## UI and live-index regression

The Impeccable shape/harden/polish pass kept search visually dominant. Organizer is one explicit secondary window, not a sidebar, storage dashboard, card grid, or automatic cleanup mode. Native controls, virtualized rows, flat surfaces, semantic dynamic brushes, High Contrast mappings, keyboard focus, accessible names, plain safety copy, and an 820×560 minimum size are preserved. Selection remains disabled until Dry Run proof; Apply uses the only primary-blue action in that window.

| Real WPF mode | Operations | P50 | P95 | Maximum | Longest pump delay |
|---|---:|---:|---:|---:|---:|
| Idle | 0 | 137.41 ms | 141.27 ms | 143.04 ms | 2.66 ms |
| Stress accepted rerun | 14,500 | 139.51 ms | 278.83 ms | 310.05 ms | 152.82 ms |

The first stress sample passed every gate but recorded a transient 432.43 ms P95 after the heavy benchmark sequence. The immediate independent rerun returned to the established 279 ms envelope. Both runs completed 40/40 searches, correct rapid replacement, final create/delete state, visible/enabled accessible Organizer entry, no 600 ms timeout, no delay above 500 ms, and graceful exit. Accepted UI peak working set was 247,394,304 bytes.

Post-stress incremental acceptance completed in 391.33 ms, kept `full_scan_count` at 1→1, retained journal recovery, and verified 4,128/4,128 entries with zero missing, extra, wrong-metadata, or duplicate paths.

## Self-contained publish and installer acceptance

The self-contained x64 publish contains version-matched app, content worker, OCR worker, semantic worker, duplicate/Organizer identity worker, and journal service. Every executable reports:

```text
0.7.0+6498e02c6a0f92e599515cacbf224341ddc3d90c
```

The full offline installer passed elevated upgrade, installed UI launch, OCR source-integrity smoke, semantic 384-vector/model-integrity smoke, duplicate exact-hash/source-integrity smoke, uninstall payload/service removal, per-user data preservation, clean reinstall, delayed-auto LocalSystem journal-service validation, and repeated installed smokes. Organizer itself needs no new runtime, model, network access, service, or elevated worker; it is included in the single-file WPF app and uses the already accepted ordinary-user hash worker.

Final Phase 7 artifact built from implementation commit `6498e02`:

- Path: `D:\Projects\PCSearch\artifacts\installer\PCSearch-Setup.exe`
- Build completion: 2026-08-24 19:33 UTC
- Size: 304,835,678 bytes
- SHA-256: `A9803FAE730355B3E621E2D9915B434B53081E51B3850BDBE82D9D378D4623CF`

Machine-readable evidence is under `artifacts/benchmarks` and `artifacts/installer-lifecycle/result.json`. The installer remains unsigned. Clean Windows 10/11 VM, physical removable media, long-duration idle, million-row scale, code signing, and direct hard-link-set enumeration remain later hardening work and are not claimed here.
