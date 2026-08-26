# Phase 9 — Audio / Video Search Acceptance Report

Date: 2026-08-25  
Version: 0.9.0  
Status: complete

## Product scope

Phase 9 adds optional, fully local audio/video transcript search to the same primary field used for filename, path, document, OCR, semantic, and visual retrieval. A timed match renders as the media filename, a `mm:ss` or `hh:mm:ss` position, and the matching transcript passage. Metadata/FTS results remain authoritative and render first. Media is a quiet footer control, disabled by default, with no separate dashboard or mode.

Video processing extracts and transcribes its audio stream first. No code analyzes every frame. Container/codec availability follows Windows Media Foundation; unsupported or malformed files fail independently without crashing the UI, journal service, or another queue.

## Offline model, decode, and isolation

The installer bundles multilingual OpenAI Whisper tiny converted by whisper.cpp and quantized as `q5_1`, pinned to revision `5359861c739e955e79d9a303bcbc70fb988958b1`. The 32,152,673-byte model SHA-256 is `818710568DA3CA15689E31A743197B520007872FF9576237BDA97BD1B469C3D7`. Publish refuses a mismatched asset.

Whisper.net 1.7.4 plus optimized and NoAVX whisper.cpp x64 CPU runtimes keeps Windows 10 compatibility; NAudio 2.3.0 delegates audio/video decoding to Windows Media Foundation. All are MIT licensed and recorded in the installed notices. No Python, FFmpeg daemon, cloud API, telemetry, first-run download, paid service, external database, or GPU is required.

`PCSearch.MediaWorker` runs as the ordinary user, refuses LocalSystem, uses below-normal priority and two CPU threads, handles one request at a time, and exits after idle. The parent verifies model SHA-256, uses explicit UTF-8, kills a timed-out/canceled worker, and stops it immediately when Media is disabled. Decode streams to a unique temporary 16 kHz mono WAV; `finally` deletes that exact file. The source is opened read-only and rechecked before/after decode and transcription.

## Persistence and incremental correctness

Schema 11 adds durable `media_documents`, ordered timed `media_segments`, and independent `media_fts`. Work is bounded to 4 GiB, four hours, 20,000 segments, two million transcript characters, and one candidate at a time. A result commits only if current size/modification and stable content identity still match. Rename reuses a transcript, modification replaces it, delete removes its mapping/orphan, and model version change schedules reprocessing.

The live integration acceptance proved default-off behavior, enable, real transcription, timestamped search, rename mapping, transcript invalidation after source replacement, delete convergence, disable, and persisted preference. All generated/destructive operations stayed under repository `test-data`. Real source/model hashes were unchanged.

## Quality and performance

Release build: zero warnings and zero errors. Complete suite: 85/85 passing. A transitive vulnerability audit covered 42 solution projects and found no known vulnerable NuGet packages. The installed payload contains no xUnit test dependency; xUnit 2 is now upstream-marked legacy only in test projects and is tracked for Phase 10 migration.

| Measurement | Result |
|---|---:|
| Real source duration | 8.953 s |
| Cold transcription | 1,353.32 ms |
| Warm P50 / P95 | 1,787.66 / 1,874.35 ms |
| P95 real-time factor | 0.209× |
| Worker peak working set | 250,163,200 B |
| 1,000-transcript FTS P50 / P95 | 2.043 / 3.336 ms |
| WPF idle P95 | 148.78 ms |
| WPF 14,500-op stress P95 | 283.21 ms |
| Longest stress pump delay | 144.88 ms |

Post-stress verification found 4,128/4,128 entries, zero discrepancy, and `full_scan_count` 1→1.

## Offline installer acceptance

The 0.9.0 installer passed elevated upgrade, installed UI, OCR, E5, SigLIP 2, Whisper transcript, and exact-hash smokes; service start/account/delayed-auto checks; uninstall payload/service removal; per-user data preservation; clean reinstall; and repeated installed smokes. Both Whisper smokes returned three timed segments for an 8.953-second source and verified unchanged source/model hashes. Every executable reports `0.9.0+c34cc9e4f2bd92c464145b040604793e40555924`.

- Path: `D:\Projects\PCSearch\artifacts\installer\PCSearch-Setup.exe`
- Build completion: 2026-08-24 21:07 UTC
- Size: 649,645,575 bytes
- SHA-256: `67C80BEEF4E350C97D19F5EC0929EA4E42C0E3825CD67D71F017940DF03DE63E`

Physical removable-drive validation remains blocked because no device is attached. Clean Windows 10/11 VM matrix, long-duration idle, million-row scale, and code signing remain Phase 10/11 work and are not claimed here.
