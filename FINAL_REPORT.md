# PCSearch 1.1 Final Report

Date: 2026-08-25

Version: 1.1.0

Installer payload source commit: `a4bcb635514508029307d1f1e3217454e1efc9c8`

Status: release artifact and elevated machine lifecycle complete; external distribution gates are listed below

## Outcome

PCSearch preserves the product's dependency order: filename/path indexing and
automatic create/delete/rename convergence remain authoritative; full text and
OCR remain optional local layers; semantic, image, face, media, duplicate, and
Organizer features remain bounded additions that never displace literal search.

Version 1.1 adds:

- A narrow vector engine boundary with the original HNSW default and an opt-in
  Alibaba Zvec 0.6.0 Windows x64 path (`--vector-backend zvec`).
- Image-as-query from choose, drop, paste, or an indexed result, with direct
  image embeddings and source-image exclusion.
- Explicitly enabled, selected-folder local face processing; multi-face
  detection/selection; approximate person search; local People groups and
  optional names; scope, threshold, exclusions, rebuild, clear-name, and
  delete-all-derived-data controls.

SQLite schema 13 remains the durable source of truth. Vector indexes are
derived and recoverable. Deleting all face data first persists Face Search Off,
cancels the worker, removes embeddings/groups/names, and cannot immediately
repopulate them. PCSearch performs no identity, demographic, emotion, or
attribute inference.

## Offline payload

| Property | Result |
|---|---|
| Path | `D:\Projects\PCSearch\artifacts\installer\PCSearch-Setup.exe` |
| Product version | 1.1.0 |
| Payload source commit | `a4bcb635514508029307d1f1e3217454e1efc9c8` |
| Size | 791,255,226 bytes |
| SHA-256 | `915AD77537A99DA632C34918DAF437CAC3BE5D5960DB20FAA76819E35E9AA418` |
| Runtime target | Windows x64, self-contained |
| Authenticode | Not signed |

The installer contains the application, .NET runtime, SQLite, LocalSystem
journal service, ordinary-user workers, Arabic/English OCR, E5, SigLIP 2,
Whisper, YuNet, Intel face recognition, ONNX/Whisper CPU runtimes, optional
Zvec native runtime, Visual C++ runtime, and all manifests/notices. It requires
no Python, SDK, database/model tooling, download, or model service. The prior
v1.0.0 installer is preserved unchanged under `artifacts\installer\v1.0.0`.

## Verification summary

- Release solution build: zero warnings, zero errors.
- Automated suite: 113 passed, 0 failed across 15 test assemblies.
- Vector acceptance: HNSW/Zvec create, search, update, delete, grouped results,
  reopen, corrupt/version rebuild, one-writer enforcement, killed-writer
  recovery, and actual Windows Zvec Flat/IVF smoke.
- NuGet audit: all 54 solution projects; no known vulnerable dependency from
  the configured source. ZVec.NET and OpenCvSharp packages have valid repository
  signatures.
- Source integrity: zero unintended source/model changes across extraction,
  OCR, semantic/image/face/media inference, hashing, and Organizer acceptance.
- Real NTFS recovery: 11,004 entries; 628.08 ms; two journal batches;
  `full_scan_count` 1→1; zero verifier discrepancies.
- Real WPF: HNSW and opt-in Zvec denied-proxy runs passed search correctness,
  live create/delete, rapid query replacement, accessibility entries, no pump
  stall or timeout, and graceful exit.
- Fresh published-payload acceptance exposed and then verified the fix for a
  first-run race where high-rate derived-content notifications could repeatedly
  cancel an interactive filename query. Notifications are now coalesced behind
  foreground typing; the final fresh HNSW/Zvec payloads each passed 40/40.
- UI review: main window passed at 1080×720 and 760×520; People/privacy passed
  at 920×640 with local/approximate wording and direct deletion controls.
- Elevated machine acceptance: service stop/start replayed offline create/rename/
  delete changes incrementally with `full_scan_count` 1→1 and zero discrepancy.
  The 1.1.0 installer then passed upgrade, installed UI/OCR/text/image/face/media/
  hash smokes, uninstall payload/service removal, user-data preservation, clean
  reinstall, and repeated installed smokes. PCSearch was left installed.

## Performance and decision

| Measurement | Accepted result |
|---|---:|
| Schema-13 10k metadata / FTS P95 | 0.614 / 0.148 ms |
| Content extraction | 3,158 files/s |
| 100k text build, HNSW / Zvec | 155.684 / 16.926 s |
| 100k text P95, HNSW / Zvec (`ef=120`) | 1.012 / 1.338 ms; recall 1.0 / 1.0 |
| 500k text P95, HNSW / Zvec (`ef=400`) | 6.438 / 5.237 ms; recall 0.985 / 0.995 |
| 1M text P95, HNSW / Zvec (`ef=1600`) | 15.661 / 5.638 ms; recall 1.0 / 0.995 |
| 100k image post-mutation P95, HNSW / Zvec | 2.726 / 6.609 ms; recall 0.995 / 0.990 |
| Face worker cold / warm P50 / warm P95 | 294.77 / 59.50 / 80.15 ms |
| Face throughput / peak working set | 15.18 images/s / 45,969,408 B |
| WPF HNSW stress P50 / P95 / P99 | 156.389 / 215.865 / 224.262 ms |
| WPF pump max / stalls / timeouts | 2.83 ms / 0 / 0 |
| WPF Zvec offline P50 / P95 / P99 | 142.547 / 170.573 / 241.563 ms |
| Final published HNSW idle P50 / P95 / P99 | 124.606 / 138.281 / 142.024 ms |
| Final published Zvec idle P50 / P95 / P99 | 125.104 / 140.060 / 141.433 ms |
| Final published HNSW 14,500-op P50 / P95 / P99 | 139.343 / 187.127 / 209.819 ms |
| Final published stress verifier | 4,128/4,128; 0 discrepancies; full scans 1→1 |

Zvec is substantially faster to build, reopen, delete, and update, and is
strong at tuned large text indexes. The existing HNSW engine has the better
100k image-query tail at the common setting. Zvec's community .NET binding is
beta and high-`efSearch` image tuning produced an unacceptable 500k tail.
Therefore 1.1 keeps HNSW as the safe default and Zvec as an explicit opt-in.
SQLite FTS5 also remains authoritative: it was faster and about one quarter the
disk size of Zvec FTS in the 100k bilingual comparison.

Full methodology and raw-evidence paths are in `BENCHMARKS.md` and
`docs\ZVEC_EVALUATION.md`. Integrity and security findings are in
`FILE_INTEGRITY_REPORT.md` and `SECURITY_AUDIT_V1.1.md`.

## Remaining external gates

The final 1.1 elevated installer and service lifecycle passed on 2026-08-25.
Machine-readable summaries are `artifacts\v1-admin-acceptance.json`,
`artifacts\service-restart\result.json`, and
`artifacts\installer-lifecycle\result.json`.

Clean Windows 10/11 VM install/uninstall, physical network disconnection,
physical removable-drive disconnect/reconnect/reletter, Authenticode signing,
and Inno Setup commercial-license review also remain external and unclaimed.
Until signing and those distribution matrices are complete, this is a fully
built offline release candidate, not a signed public production release.
