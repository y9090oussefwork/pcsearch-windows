# Installer

The current local Windows x64 build output is:

`artifacts\installer\PCSearch-Setup.exe`

Public Beta downloads are attached to the
[GitHub releases page](https://github.com/y9090oussefwork/pcsearch-windows/releases).

| Property | Value |
|---|---|
| Version | 1.3.0 |
| Size | 791,531,237 bytes (754.86 MiB) |
| SHA-256 | `6366D3E37672BDEA64615BD5F8BFC348040D0413494DBFBB3C28822AE690CED6` |
| Runtime | Self-contained Windows x64 |
| Network needed at install/run time | No |
| Authenticode | Not signed |

The immutable v1.0.0 artifact remains at
`artifacts\installer\v1.0.0\PCSearch-Setup.exe` (649,661,120 bytes; SHA-256
`0676CD2B3F50DD969BBD5E5151563C2ECA8E5A002DB08B5BC6F4E1D45E9C3B74`).
The preserved v1.1.0 artifact remains at
`artifacts\installer\v1.1.0\PCSearch-Setup.exe` (791,255,226 bytes; SHA-256
`915AD77537A99DA632C34918DAF437CAC3BE5D5960DB20FAA76819E35E9AA418`).

`scripts\build-installer.ps1` publishes the WPF application, LocalSystem
journal service, and ordinary-user content/OCR/text-semantic/visual-semantic/
face/media/hash workers. The installer embeds .NET, SQLite, Tesseract Arabic
and English data, PDF rasterization dependencies, pinned E5, SigLIP 2, YuNet,
Intel face re-identification and Whisper models, ONNX/Whisper CPU runtimes
including NoAVX, the optional Zvec Windows x64 runtime, the signed Microsoft
Visual C++ x64 runtime, model manifests, and redistribution notices. Required
model/runtime hashes are checked before compilation.

No SDK, Python, model server, model download, SQLite administration, or ONNX
knowledge is required on the destination PC. The face recognizer was converted
during development from Intel's pinned official FP16 OpenVINO IR; the installer
ships only the resulting pinned ONNX and its provenance manifest, not Python or
the intermediate XML/BIN files.

Installation requests elevation only to place immutable binaries under Program
Files and register `PCSearchJournal`. The UI and every content/model/hash worker
run as the signed-in user. The delayed-auto LocalSystem service is limited to
the authenticated local named-pipe NTFS journal protocol and opens no network
port.

Upgrade stops the service before replacing files and starts it afterward.
Normal uninstall removes the machine payload and service but preserves each
user's index/settings. The wizard separately asks whether to remove the current
account's local PCSearch data, defaulting to **No**. Silent removal can opt in
with `/REMOVEUSERDATA`; purge validation never targets indexed source files.

The current 1.3.0 payload was built from public source commit
`615f65d9a643c76a8896816eeb75a2e2a4d77c59`. Every PCSearch executable reports
that version and revision. A warning-free Release build, 123 automated tests,
and English and Arabic first-run/restart/search/index-management/purge acceptance
passed. The 1.3.0 indexing changes also have dedicated coverage for durable
pause/resume, process interruption, atomic multi-location persistence, safe
location removal without source-file deletion, unchanged-file reconciliation,
and derived-work deferral.
The database now uses periodic and final SQLite WAL checkpoints with a 256 MiB
journal-size limit.

The 1.3.0 artifact has not yet been installed over the live user copy or run
through the elevated upgrade/uninstall lifecycle. That destructive validation
must be performed deliberately on the intended test installation.

The previous 1.2.0 elevated lifecycle passed on 2026-08-26. Incremental NTFS
recovery kept `full_scan_count` at 1→1 with zero missing, extra, wrong-metadata,
or duplicate paths. Upgrade and clean reinstall both passed installed UI, OCR,
text-semantic, visual-semantic, face, media, and duplicate-worker smokes. Normal
uninstall removed the payload and service while preserving the user's local
database and settings; PCSearch 1.2.0 and its delayed-auto LocalSystem journal
service were left installed and running.

The previous 1.1.0 elevated lifecycle passed on 2026-08-25. The LocalSystem service
stopped and restarted, replayed offline create/rename/delete mutations through
one incremental journal batch, kept `full_scan_count` at 1→1, and reported zero
missing, extra, wrong-metadata, or duplicate paths. The installer then passed
upgrade, installed UI/OCR/text-semantic/visual-semantic/face/media/hash smokes,
uninstall payload and service removal, per-user data preservation, clean
reinstall, and all repeated installed smokes. Every installed executable reports
`1.1.0+a4bcb635514508029307d1f1e3217454e1efc9c8`; PCSearch was left installed.

Machine-readable evidence is in `artifacts\v1-admin-acceptance.json`,
`artifacts\service-restart\result.json`, and
`artifacts\installer-lifecycle\result.json`.

Production distribution of 1.3.0 still requires Authenticode signing, clean
Windows 10/11 validation, a physical network-disconnect run, and completion of
the release checklist. The GitHub artifact is explicitly labeled **Beta** while
these gates remain open.
