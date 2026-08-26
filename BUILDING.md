# Building

## Requirements

- Windows 10 or 11 x64.
- PowerShell 7 or Windows PowerShell 5.1.
- Git LFS for the pinned model payloads.
- Internet access once for development restore/bootstrap.
- Administrator rights only for installing/testing the journal service, not for running the WPF UI.

## Commands

After cloning, download the model objects referenced by the repository's LFS
pointers:

```powershell
git lfs install
git lfs pull
```

Model manifests contain expected hashes and licenses. Publish stops if a
required model is missing or differs from the pinned SHA-256.

```powershell
.\scripts\bootstrap-dotnet.ps1
.\scripts\build.ps1
.\scripts\test.ps1
.\scripts\publish.ps1
.\scripts\build-installer.ps1
```

After building the installer, open PowerShell as Administrator and run the combined service-restart plus upgrade/uninstall/data-preservation/reinstall/installed-component acceptance once:

```powershell
.\scripts\verify-v1-admin.ps1
```

Summary evidence is written to `artifacts\v1-admin-acceptance.json`; detailed results are under `artifacts\service-restart` and `artifacts\installer-lifecycle`.

The SDK is pinned by `global.json`. Publish output contains the self-contained app with Smart Organizer, ordinary-user content/OCR/text-semantic/visual-semantic/face/media/hash workers, pinned Arabic/English OCR data, pinned E5, SigLIP 2, YuNet, and Intel face ONNX assets, pinned Whisper model plus optimized/NoAVX CPU runtimes, the optional Zvec Windows x64 payload, license/model notices, and journal service under `artifacts\publish\win-x64`. The installer also embeds the signed Microsoft Visual C++ x64 runtime required by native dependencies. The offline installer is `artifacts\installer\PCSearch-Setup.exe`.

## OCR verification

The regular test command runs real Arabic, English, mixed-language, raster-image, and scanned-PDF OCR tests plus automatic create/modify/rename/delete convergence. The reproducible throughput harness is:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\PCSearch.OcrBenchmarkHarness -c Release -- --output artifacts\benchmarks\phase4-ocr.json
```

Publish verifies the pinned tessdata hashes before copying either model. Installer construction also verifies the bundled Visual C++ redistributable hash and Microsoft Authenticode signature; a mismatch stops the build.

## Semantic verification

The regular test command runs the real pinned ONNX model for Arabic, English, cross-language relevance, worker idle exit, HNSW persistence/recovery/concurrency, and automatic semantic convergence. The reproducible CPU/vector benchmark is:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\PCSearch.SemanticBenchmarkHarness -c Release
```

Publish refuses to copy any semantic graph, tokenizer, or configuration asset whose SHA-256 differs from the pinned manifest in `scripts\publish.ps1`. The app, workers, journal service, runtimes, OCR data, and models are self-contained; direct worker smoke tests need no SDK, Python, network, or external service.

## Visual-search verification

The regular test command exercises real Arabic text-to-image retrieval, normalized text/image vectors, source/model integrity, stale-fingerprint rejection, persistent HNSW recovery, settings persistence, and watched create/rename/modify/delete/disable convergence. The reproducible CPU/vector benchmark is:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\PCSearch.VisualBenchmarkHarness `
  -c Release --no-build -- artifacts\benchmarks\phase8-visual.json
```

Publish verifies the pinned SigLIP 2 text graph, vision graph, tokenizer, and configuration assets before copying them. Text and image graphs run in separate ordinary-user CPU workers so they can unload independently; no GPU, Python, network service, or external vector database is required.

Image-as-query acceptance is part of `PCSearch.Visual.Tests`: it embeds authorized generated image bytes directly, searches without OCR/name assistance, excludes the source image, proves an Arabic path remains valid, and rechecks source SHA-256. Choose/drop/paste and the indexed-result **Find similar images** entry are covered by the WPF automation/UI gate.

## Zvec and face verification

The regular test command exercises both vector backends for create/open/reopen, update/delete, group-by, corruption/version rebuild, one-writer ownership, killed-writer recovery, and HNSW fallback. Reproducible scale commands use `PCSearch.VectorBenchmarkHarness`; for example:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\PCSearch.VectorBenchmarkHarness -c Release -- `
  --backend zvec --kind text --count 1000000 --queries 200 --mutations 0 `
  --ef-search 1600 --output artifacts\benchmarks\vector-zvec-text-1000000.json
```

The face suite runs the real pinned detector/recognizer on fictional AI-generated fixtures, including two authorized views of the same fictional person and one three-person image. It checks multiple detection, alignment/embedding determinism, same/different behavior, thresholding, persistence across both vector backends, clustering/local Arabic labels, exclusions, stable deletion, corrupt input/worker recovery, Unicode paths, source/model SHA-256, and idle exit. The CPU benchmark is:

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\PCSearch.FaceBenchmarkHarness `
  -c Release --no-build -- artifacts\benchmarks\face-v1.1.json
```

Publish independently verifies both face-model hashes and copies their exact source/license/conversion manifest into `FaceWorker\MODEL-MANIFEST.md`. No Python runtime or runtime download is shipped.

## Phase 6 collection and hashing benchmark

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\PCSearch.CollectionBenchmarkHarness `
  -c Release --no-build -- artifacts\benchmarks\phase6-collections.json
```

The harness creates 100,000 synthetic indexed rows without creating those source files, measures every virtual collection, exercises metadata-only recursive folder rollups and duplicate-candidate selection, then hashes a temporary 128 MiB source through both tiers and verifies its SHA-256 and bytes remain unchanged.

## Phase 7 Organizer benchmark

```powershell
.\.tools\dotnet\dotnet.exe run --project tests\PCSearch.OrganizerBenchmarkHarness `
  -c Release --no-build -- artifacts\benchmarks\phase7-organizer.json
```

The harness performs destructive operations only inside a unique folder under `test-data\organizer-benchmark`. It measures bounded contextual analysis over 100,000 indexed rows, then uses the real isolated hash worker for Dry Run, explicitly approved Apply, durable logging, and verified Undo of ten generated files. It requires every original SHA-256 to survive and removes only that generated test folder.

## Real USN acceptance

After installing the current installer and confirming `PCSearchJournal` is running:

```powershell
.\scripts\test-usn-large-offline.ps1
```

The script destructively operates only inside `test-data\usn-integration` and its isolated data directory under `artifacts`. It creates 10,000 files, closes the indexing harness, performs mixed offline mutations, restarts it, requires `full_scan_count` to remain unchanged, and runs the filesystem-vs-index verifier.

## Reusable WPF performance acceptance

Build the solution, create unique controlled root/data/output paths, then run:

```powershell
.\.tools\dotnet\dotnet.exe tests\PCSearch.UiStressHarness\bin\Release\net10.0-windows\PCSearch.UiStressHarness.dll `
  --app src\PCSearch.App\bin\Release\net10.0-windows\PCSearch.exe `
  --root <controlled-test-root> `
  --data-dir <isolated-app-data> `
  --output <result.json> `
  --app-metrics <app-metrics.json>
```

This drives the real WPF search box through Windows UI Automation while applying 14,500 controlled filesystem operations. Add `--idle` for the 40-query idle baseline. The harness records P50/P95/P99/max search latency, message-pump stalls, process resources, queue peak/drop/reconciliation, rapid-query correctness, and graceful exit. Run the acceptance harness afterward against `<isolated-app-data>\Data` to prove filesystem/index equality.

Physical removable-media acceptance cannot be emulated. Use a dedicated folder on a real USB flash/SSD/HDD and follow `docs/PHASE2_REPORT.md`; never count a VHD, `subst`, or fixed internal volume as a pass.
