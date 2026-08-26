# Phase 2 Final Acceptance Report — 0.2.1

Date: 2026-08-24. Phase 2 technical implementation and every acceptance activity possible on this machine are complete. The final 0.2.1 installer lifecycle passes. Physical removable-drive acceptance still needs real hardware; no VHD, `subst`, fixed internal partition, or simulated removable device is represented as a pass.

Full Text, OCR, ONNX, embeddings, AI, image search, media processing, and future workers were not implemented.

## Source-control and baseline

- Audit baseline commit: `64052702df24f110b4272915ebe0104fd2970078` (`Phase 2 real USN acceptance baseline`).
- Baseline tag: `phase2-usn-acceptance-baseline`.
- Baseline validation before audit changes: clean Release build, 0 warnings/0 errors, 29/29 tests.
- Generated databases, logs, private test data, cloned audit sources, build outputs, and installers remain ignored.
- Reference revisions/licenses and the comparison matrix are in `docs/ARCHITECTURE_AUDIT_PHASE2.md`.

## Final architecture

- Native USN V2 query/read remains isolated in `PCSearch.Windows/Ntfs` and hosted by `PCSearch.JournalService` as LocalSystem.
- The unprivileged WPF application owns its per-user SQLite search database. The service cannot query it.
- Journal mutations and `JournalId + LastProcessedUsn` commit atomically in one SQLite writer transaction.
- Volume identity is volume GUID plus formatted filesystem serial; drive letter/current mount is mutable and roots retain a volume-relative path.
- Schema 3 permits several unique paths to share one NTFS volume/file identity. Ambiguous hard-link journal changes force a truthful selected-root reconciliation.
- Full and targeted scans index directory reparse entries but never traverse junction/symlink/mount-point targets. File placeholders remain metadata-only.
- The watcher channel is bounded at 8,192; one consumer coalesces work; SQLite has one serialized writer. Overflow requests USN recovery.

## Real NTFS acceptance

Latest 0.2.1 source regression run through the installed LocalSystem journal service on real NTFS `D:`:

| Stage | Entries | Elapsed | CPU | Peak working set | Full scans | Result |
|---|---:|---:|---:|---:|---:|---|
| Initial checkpoint | 10,001 | 625.68 ms | 750.00 ms | 72,093,696 B | 0→1 | clean |
| Offline recovery | 11,004 | 426.09 ms | 343.75 ms | 75,382,784 B | 1→1 | clean |

The offline workload used 1,000 creates, 200 modifications, 200 renames, 200 moves, 200 deletes, nested directory/child creation, and a directory rename. Recovery used the journal, ended at five verifier-zero dimensions (missing, extra/stale, wrong metadata/path, duplicate path), and did not add a full scan. It is within natural variance of the established pre-audit 436.97 ms catch-up baseline.

## Service failure/restart acceptance

A separate installed-WPF run indexed a controlled 502-entry root. The service was stopped while the WPF window remained open. While stopped, the workload applied creates, modifications, renames, deletes, child creation, and a directory rename. The UI survived. After service start, recovery completed in 78.38 ms with 603 indexed entries, one journal batch, `full_scan_count` 1→1, and 0 missing/extra/wrong/duplicate paths.

Intended v1 lifecycle:

- UI closes, service remains running: normal; the service is idle and owns no user search DB.
- Service stops, UI remains open: watcher/search remain usable; journal work degrades to safe fallback until service returns; no UI crash.
- Both stop: NTFS continues recording changes; the next UI start replays from its durable checkpoint if the journal is valid.

## Real hard-link and reparse acceptance

- A real NTFS original plus `New-Item -ItemType HardLink` produced two searchable rows, one shared file reference, verifier consistency `true`, and 0 duplicate paths. The old schema-2 behavior reproduced one missing path before the fix.
- Schema migration drops the unique identity index and creates a non-unique lookup index without losing existing rows.
- A real Windows junction test proves targeted upsert indexes the junction entry only and does not index the external target child.
- Integration coverage already passes case/cross-directory rename, directory-tree move, atomic-save replacement, deleted-before-resolution, Unicode/Arabic/emoji, exclusions, and watcher overflow.

## WPF interactive acceptance

The actual WPF window was operated through Windows UI Automation while a dedicated test root received 14,500 operations: burst create/modify, rename, cross-directory move, delete, nested directory create/rename/delete, mass checkout/restore-style work, and 500 atomic-save replacements.

- 40 stress search samples: P50 131.86 ms, P95 280.67 ms, P99/max 297.70 ms.
- 40 idle samples: P50 125.04 ms, P95 151.05 ms, P99/max 259.27 ms.
- Search timings include the intentional 110 ms debounce.
- Path-only, few-result, many-result, fast partial/backspace, and completely replaced queries passed.
- Older work never overwrote the final query; create appeared; deleted result remained absent.
- Message-pump stress samples: 190; maximum 147.34 ms; >100 ms: 6; >250 ms: 0; >500 ms: 0; 600 ms timeouts: 0.
- UI peak working set: 238,354,432 B; service peak: 97,632,256 B; combined observed: 334,757,888 B.
- Queue capacity/peak: 8,192/8,192; 22,754 accepted watcher events; 5,259 rejected at saturation; 2 explicit USN recoveries; 0 pending at shutdown.
- Post-stress disk/index: 4,128/4,128; full scans 1→1; missing/extra/wrong/duplicate paths all 0.

The first final rerun exposed and retained evidence for a real scan-generation race: a stale watcher upsert could lower a row's generation during reconciliation and the sweep could remove it. SQLite now clamps each upsert to the current root generation in the same writer transaction. The focused regression test passes and the complete stress rerun converged without a full scan. Overflow logging is edge-triggered (15 total log lines, two overflow warnings) while counters still retain all 5,259 rejected notifications. Query filters and thumbnails/icons are not Phase 2 features and are documented as not applicable rather than claimed.

## Privileged service and IPC security

The service exposes only `query` and `read`; there is no arbitrary command/file operation and no TCP/UDP listener. Version 1 hardening includes:

- network/remote-principal deny and local authenticated-user read/write;
- caller impersonation and root enumeration check;
- rediscovered stable-volume match and per-resolved-path access filtering;
- WPF-side LocalSystem pipe-owner verification to prevent name squatting;
- 64 KiB request and 8 MiB response bounds;
- five-second silent-request timeout and at most four concurrent clients;
- explicit protocol version and safe JSON length-prefix parsing.

Tests cover accepted/rejected root identity, fake non-LocalSystem server, silent client alongside a valid client, oversized length, malformed JSON, version mismatch, unexpected disconnect behavior, and 40 rapid reconnects. The service remains alive.

## Multi-user, ACL, privacy, and dependencies

- Per-user DB/logs remain under `%LOCALAPPDATA%\PCSearch`; the LocalSystem service never reads or returns search rows.
- Another account can request only journal metadata for a root it can enumerate while impersonated; inaccessible resolved paths are removed. Global cross-user search is not implemented.
- Program Files payload ACL is protected/read-only for ordinary users. This development profile's LocalAppData inherits read/execute for a local Codex sandbox group; this is environment-specific and must be rechecked on a clean VM.
- Runtime inspection found no application network client, TCP listener, UDP listener, cloud call, or telemetry path.
- `dotnet list PCSearch.sln package --vulnerable --include-transitive` reported no known direct or transitive vulnerability from the configured NuGet source.
- Production runtime packages were current. Newer versions found were test tooling only and were not upgraded during hardening.
- No native/model/OCR/AI payload was added. Third-party notices remain dependency-derived.

## Removable-media acceptance — BLOCKED

Enumerated disks/volumes showed only the internal Samsung SSD 990 PRO NVMe and fixed NTFS volumes. No USB/removable disk was attached. Therefore the following are unclaimed and BLOCKED:

- physical disconnect/offline UI state;
- reconnect at another drive letter;
- stable volume identity before/after letter change;
- offline mutation convergence on a physical NTFS/exFAT/FAT32 device;
- hardware result table and full-scan comparison.

Automated volume rebinding/offline retention and non-NTFS fallback tests pass, but they do not replace physical acceptance.

## Performance regression and reusable entry points

- Synthetic 10,000 journal mutations: 657.58 ms / 15,207 per second versus 605.19 ms before the hard-link correctness fix (8.7% difference, not an order-of-magnitude regression).
- Real 10,001→11,004 catch-up: 426.09 ms versus the established 436.97 ms baseline.
- Reusable entry points: `PCSearch.BenchmarkHarness`, `PCSearch.UiStressHarness`, `PCSearch.AcceptanceHarness`, crash harness, and `scripts/test-usn-large-offline.ps1`.

Future phases must detect 2× RAM, 10× startup, query-latency, extra-full-scan, or verifier regressions before acceptance.

## Installer

Version 0.2.1 is the material patch version for schema-3 hard-link correctness, reconciliation-generation safety, reparse safety, and IPC security. The final artifact is:

`D:\Projects\PCSearch\artifacts\installer\PCSearch-Setup.exe`

- Payload source commit: `4583369bf36bf2b17cfeeb3c3d91c4a52fdcbc37`.
- Size: 61,704,978 bytes.
- SHA-256: `03D5EF11CC4741E1B59108E65D7A01A7BE458E522D3C106D06ADB29DCFB8E6B4`.
- Built: 2026-08-24 17:24:44 +03:00 with Inno Setup 6.7.3 after the 36/36 clean regression.
- Offline payload: one self-contained 0.2.1 WPF executable and one self-contained 0.2.1 service executable. The published WPF payload passed a real 2,628-entry/40-query UI Automation smoke test and exited cleanly without an external .NET runtime.
- Signature: `NotSigned`; production public distribution requires code signing.

The final 0.2.1 artifact passed the elevated lifecycle on 2026-08-24. `scripts\verify-installer-lifecycle.ps1` recorded:

- upgrade to app/service `0.2.1+4583369...`;
- running LocalSystem service with delayed automatic start;
- successful installed-UI smoke after upgrade;
- uninstall removed both machine payload and service;
- the per-user preservation sentinel survived uninstall;
- reinstall restored the same version/service state;
- successful installed-UI smoke after reinstall.

Machine-readable evidence is `artifacts\installer-lifecycle\result.json` and its installer hash matches the value above.

## Final status

- Technical Phase 2 source and offline artifact: complete.
- Phase 2.5 audit and required Critical/High fixes: complete; no Critical issue remains.
- Final Phase 2 release sign-off: **BLOCKED only on physical removable hardware availability**; every other gate passes.
- Phase 3 may proceed. Physical removable-media acceptance remains an explicit later hardware gate.
