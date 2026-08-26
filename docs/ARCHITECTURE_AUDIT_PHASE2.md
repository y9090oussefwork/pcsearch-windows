# Phase 2.5 Architecture Audit

Reviewed 2026-08-24 against the Phase 2.1 implementation. This was a read-only architectural comparison: no source, binary, dependency, or asset from the reviewed projects was copied into, built with, or distributed by PCSearch.

## Revisions and licenses

| Repository | Revision reviewed | Declared license observed | Reuse decision |
|---|---|---|---|
| [mustafaahci/goz](https://github.com/mustafaahci/goz/tree/ab1d22f1ec66564c8cc683fc706ee646cf938ec7) | `ab1d22f1ec66564c8cc683fc706ee646cf938ec7` | MIT | Architecture only; no code reused. |
| [Lertaro/Lertaro](https://github.com/Lertaro/Lertaro/tree/4ebb808214987e3b12d2ff1ce11ee99cb80144a1) | `4ebb808214987e3b12d2ff1ce11ee99cb80144a1` | MIT | Architecture only; no code reused. |
| [Dicklesworthstone/ultrasearch](https://github.com/Dicklesworthstone/ultrasearch/tree/8bab80bfaaeea0d69b260d9a0086e1dfa2481122) | `8bab80bfaaeea0d69b260d9a0086e1dfa2481122` | Root `LICENSE`: modified MIT with an OpenAI/Anthropic restriction; `LICENSE-MIT` is MIT; Cargo metadata says `MIT OR Apache-2.0` | Inconsistent/non-standard for this purpose. Treat as unavailable for source reuse; no code reused. |

The UltraSearch repository's root license controls this review's conservative reuse decision even though its Cargo metadata and secondary license file differ. PCSearch carries no attribution entry for these projects because none is a runtime or build dependency and no source was incorporated.

## Evidence-based comparison

| Capability | PCSearch 0.2.1 | goz | Lertaro | UltraSearch | PCSearch action |
|---|---|---|---|---|---|
| Stable volume identity | GUID + filesystem serial; mutable mount | NTFS volume-oriented index | Drive/service-oriented; multiple local filesystem paths | Volume IDs are present in job/index contracts | Keep; physical letter-change acceptance remains blocked. |
| Durable USN checkpoint | SQLite mutation + checkpoint transaction | Per-volume cursor and explicit state; different in-memory daemon model | Cache/snapshot catch-up metadata | USN watcher/status pipeline | Keep PCSearch atomic transaction. |
| Journal reset/wrap | Validates ID and range; safe reconciliation | Explicit offline/rescan states | Catch-up failure falls back to rebuild | Watcher/rescan path | Keep. |
| Crash replay | Commit both mutation and cursor or neither | Supervisor/rescan model | Snapshot + delta recovery | Service/worker status and retry paths | Keep PCSearch process-crash test. |
| Directory rename | Identity upsert + one SQL descendant prefix rewrite | FRN hierarchy reconstruction | Delta overlay path application | Metadata watcher | Keep. |
| Hard links | Multiple paths may share one volume/file ID; ambiguous USN link changes force safe selected-root reconciliation | Enumerates the live link set with `FindFirstFileNameW`/`FindNextFileNameW` and surfaces dropped reconciliations | Snapshot/delta stores multiple rows per ID and canonical-link logic | Not relied upon here | Fixed High data-loss bug; direct link-set reconciliation is Medium future work. |
| Removable drives | Stable identity/offline retention designed; physical test unavailable | Fixed NTFS volumes are the documented focus | NTFS/ReFS plus direct-walk fallback for other local filesystems | Volume-configured | Keep PCSearch design; do not claim hardware pass. |
| Privilege separation | LocalSystem reads only USN metadata; per-user WPF owns DB/search | Elevated daemon owns global metadata index and search | LocalSystem service owns indexing and search | Service plus worker processes | Keep narrower PCSearch boundary. |
| IPC security | Local-only/remote-denied pipe, AU read/write, caller impersonation, root/volume checks, LocalSystem owner verification, version, bounds and timeouts | AU query pipe; client verifies SYSTEM/Administrators owner | Service pipe explicitly grants World and Authenticated Users; per-user pipes exist elsewhere | Secure pipe DACL, remote rejection, frame bounds, retries/timeouts | Adopted server-owner verification and request hardening; rejected broader access. |
| Backpressure | 8,192-event bounded channel; one reader; one SQLite writer; overflow requests USN recovery | Compact index and visible dropped/reconciliation state | Snapshot + delta/compaction | Inner content queue capped at 100,000 and surfaced, but ingress uses an unbounded Tokio channel | Keep bounded PCSearch ingress. Never copy the unbounded-ingress pattern. |
| Low-memory design | SQLite on disk, pooled short reads, virtualized UI results | Compact interned in-memory index | Memory-mapped columnar snapshot + in-memory delta | Separate metadata/content stores and workers | Measure million-row scale before changing storage. |
| Worker isolation | ADR only; no content workers exist | Not the relevant focus | Hook process isolates hooks/adapters, plugins live mainly in App | Short-lived index worker, background priority, Windows Job Object CPU cap | Adopt the boundary in ADR-010 for future phases only. |
| Full-scan fallback | Selected-root scan generation and post-success sweep | MFT rescan | Full/cache rebuild | Rescan path | Keep filesystem enumeration; direct MFT is deferred. |

## Repository findings

### goz

Useful evidence: its [design](https://github.com/mustafaahci/goz/blob/ab1d22f1ec66564c8cc683fc706ee646cf938ec7/docs/DESIGN.md) treats a hard-linked file as one record with several names; its [security model](https://github.com/mustafaahci/goz/blob/ab1d22f1ec66564c8cc683fc706ee646cf938ec7/docs/SECURITY.md) explicitly authenticates the pipe server and explicitly accepts global filename visibility; its daemon separates pure parsing/index logic from a thin unsafe Win32 layer and exposes offline/rescan state.

- Adopted: pipe-server owner authentication; visible, correctness-first handling of ambiguous hard-link changes; explicit reparse/link policy.
- Rejected: global elevated search index and Authenticated-Users visibility of all filename metadata. PCSearch's per-user database is the safer v1 policy.
- Deferred: direct MFT bootstrap and live Win32 link-set enumeration. PCSearch selected-root enumeration measured 10,001 entries in 969.97 ms, so an MFT parser is not justified now.

### Lertaro

Useful evidence: the [process split](https://github.com/Lertaro/Lertaro/blob/4ebb808214987e3b12d2ff1ce11ee99cb80144a1/Site/dev-guide/architecture.md) separates LocalSystem service, WPF app, and hook host; `IndexV2` uses a memory-mapped columnar snapshot with an in-memory delta; shared serializers keep IPC contracts consistent.

- Retained as future measurement candidates: columnar snapshot/delta compaction for million-row scale and explicit per-process status.
- Rejected for PCSearch Phase 2: service-owned global search, a service pipe granting World/AU create-instance rights, and non-admin service start/stop permissions. The journal service must remain administratively controlled and unable to return another user's search database.
- Rejected as premature: plugin/hook/runtime breadth. It does not improve the Phase 2 filename/path reliability floor.

### UltraSearch

Observed architectural ideas include a length-bounded pipe with retry/timeout logic, surfaced queue/worker metrics, low-priority content workers, per-batch worker processes, and a Windows Job Object CPU cap. The [worker dispatcher](https://github.com/Dicklesworthstone/ultrasearch/blob/8bab80bfaaeea0d69b260d9a0086e1dfa2481122/ultrasearch/crates/service/src/dispatcher/job_dispatch.rs) is relevant to future crash containment.

- Adopted now: only the architectural decision that future extraction/OCR/AI runs out of process as the ordinary user.
- Rejected now: all Full Text/OCR implementation and code reuse.
- Important caveat: the observed scheduler caps its inner queue but receives through an unbounded channel. PCSearch will require a bounded ingress and explicit drop/retry policy end to end.
- License: because the root license is restrictive and conflicts with Cargo/secondary license declarations, no source reuse is permitted without a separate legal resolution.

## PCSearch findings and disposition

| ID | Severity | Finding | Disposition |
|---|---|---|---|
| H-01 | High | Unique `(volume_id, file_reference)` collapsed valid NTFS hard-link paths. | Fixed in schema 3. Identity index is non-unique; path remains unique; real NTFS two-link acceptance is clean. |
| H-02 | High | Targeted live upsert could recurse into a newly created directory reparse point. | Fixed. Index the reparse entry itself and never descend into a directory reparse target. Junction test passes. |
| H-03 | High | Client did not authenticate the journal pipe server, allowing pipe-name squatting while the service was absent. | Fixed. Production client requires a LocalSystem-owned server and fails closed. |
| H-04 | High | One silent/slow pipe client could monopolize the service; protocol version and request-specific size limit were absent. | Fixed. Four bounded clients, five-second server request timeout, 64 KiB request/8 MiB response caps, version 1, remote deny, malformed/oversized/version/reconnect tests. |
| H-05 | High | A watcher upsert carrying an older scan generation could race an active reconciliation and make its final sweep remove a path the scanner had already observed. | Fixed. Every upsert clamps to the root's current scan generation inside the serialized SQLite transaction. A focused regression test and repeated 14,500-operation WPF run end at 4,128/4,128 with no extra full scan. |
| M-01 | Medium | Hard-link USN changes use full selected-root reconciliation rather than direct link-set enumeration. | Correct but potentially expensive; schedule direct Win32 link-set reconciliation only after measurement. |
| M-02 | Medium | Million-row memory/startup behavior is not measured. | Add a million-row benchmark before considering MFT or memory-mapped snapshots. |
| M-03 | Medium | Service unavailability is detected when journal access is needed rather than continuously polled. | Keep watcher fallback; consider a low-rate health/status surface after Phase 2. |
| L-01 | Low | This development machine grants a local Codex sandbox group inherited read access under the current user's LocalAppData. | Environment-specific; production installer does not grant World/Users write access. Recheck on clean VM. |

No Critical findings remain. No Full Text, OCR, AI, media, model, or worker implementation was started.

## Explicit special-file policy

- Directory junctions, symbolic links, and mount-point reparse entries are indexed as entries and never recursively followed.
- File reparse points/placeholders are metadata-indexed without hydration. PCSearch does not open file contents in Phase 2.
- Hard-link paths are separate searchable directory entries sharing the same NTFS identity.
- Sparse-file allocated ranges are irrelevant to metadata search; logical length and normal metadata are indexed.
- Access-denied and deleted-before-resolution entries are skipped without advancing an unsafe inferred mutation; periodic/USN reconciliation restores truth.
- Case-only rename, cross-directory move, atomic replacement, Unicode names, directory rename, and watcher overflow are covered by integration or real stress acceptance.

## MFT decision

Direct MFT enumeration is **deferred**. The current selected-folder scope avoids global metadata disclosure, needs no parser maintenance, works on non-NTFS fallbacks, and indexed the real 10,001-entry dataset in 969.97 ms. Reconsider only after a repeatable million-entry/startup benchmark proves the filesystem enumerator is the dominant product bottleneck.
