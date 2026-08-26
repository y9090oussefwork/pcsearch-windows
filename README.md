<div align="center">

<img src="docs/images/pcsearch-hero.png" alt="PCSearch — private, offline file search for Windows" width="100%" />

# PCSearch — Private, Offline File Search for Windows

**Find files by name, words, meaning, or image — privately, locally, and quickly.**

[![Status: active development](https://img.shields.io/badge/status-active%20development-orange)](ROADMAP.md)
[![Build and test](https://github.com/y9090oussefwork/pcsearch-windows/actions/workflows/build-and-test.yml/badge.svg?branch=main)](https://github.com/y9090oussefwork/pcsearch-windows/actions/workflows/build-and-test.yml)
[![Version 1.3.0](https://img.shields.io/badge/version-1.3.0-2f6fed)](INSTALLER.md)
[![Windows 10/11](https://img.shields.io/badge/platform-Windows%2010%2F11-0078d4)](BUILDING.md)
[![License: MIT](https://img.shields.io/badge/license-MIT-2b8a5a)](LICENSE)
[![Arabic + English](https://img.shields.io/badge/languages-Arabic%20%2B%20English-7c5cff)](docs/README.ar.md)

[Download the Windows Beta](https://github.com/y9090oussefwork/pcsearch-windows/releases) ·
[Read the feature guide](docs/FEATURES.md) ·
[اقرأ بالعربية](docs/README.ar.md)

</div>

PCSearch is a **local-first Windows file search application** for people who
want the speed of an indexed search tool without sending their files to a
cloud service. It combines instant filename/path search with optional full-text
indexing, Arabic/English OCR, semantic search, visual search, duplicate
detection, media transcripts, and a safety-focused Organizer. The WPF desktop
interface is bilingual and keeps working while indexing continues in the
background.

> **Project status — Beta / actively under development**
>
> Version 1.3.0 is ready for hands-on testing. Core filename/path search and
> resumable indexing are the most mature parts. UI details, database schema,
> model quality, and advanced features may change. Do not use PCSearch as your
> only backup or as a guarantee of file recovery.

## Why PCSearch?

- **Private by design:** normal use makes no network requests; source files,
  extracted text, OCR, and embeddings stay on the local Windows account.
- **Useful early:** metadata and filename results appear before slower optional
  workers finish.
- **Arabic and English:** RTL Arabic UI, readable LTR Windows paths, bilingual
  OCR, and cross-language semantic retrieval.
- **Resumable indexing:** choose multiple folders or partitions, see real
  progress, pause and resume, and recover safely after a crash or power loss.
- **Controlled scope:** a visible index-location inventory makes it clear what
  is searchable. Removing a location removes index data only — never originals.
- **Open source:** the application code, tests, design notes, model manifests,
  and safety boundaries are published under the MIT license.

## Screenshots

### Search shell and local-index status

![PCSearch Windows search window with local indexing status](docs/images/pcsearch-main-en.png)

### Search results with a highlighted document match

![PCSearch full-text search result for a document](docs/images/pcsearch-results-en.png)

### Clear index-location management

**English**

![PCSearch index locations in English](docs/images/pcsearch-index-locations-en.png)

**العربية**

![إدارة مواقع الفهرسة في PCSearch](docs/images/pcsearch-index-locations-ar.png)

More captures and captions are in [docs/SCREENSHOTS.md](docs/SCREENSHOTS.md).

## Feature overview

| Capability | What it does | Availability |
| --- | --- | --- |
| Filename and path search | Finds names, folders, extensions, Unicode, Arabic, English, and emoji | Always on |
| Full-text search | Reads TXT, Markdown, CSV, JSON, XML, HTML, source/config files, DOCX, XLSX, PPTX, and PDF | Optional worker, enabled by default when available |
| Local OCR | Searches text visible in PNG, JPEG, BMP, TIFF, and image-only PDF files | Arabic + English; bounded and optional |
| Semantic search | Finds related ideas across Arabic and English wording | Optional CPU worker |
| Visual search | Search by an image, a text description, or “find similar images” | Optional CPU worker |
| Face / People | Groups approximate possible matches in folders you explicitly enable | Off until explicitly enabled |
| Media transcripts | Searches spoken words in supported audio/video streams with timestamps | Off by default |
| Duplicate finder | Finds exact duplicate candidates and reports reclaimable bytes | On demand |
| Smart Organizer | Suggests safe folders with dry run, explicit apply, and undo | On demand |
| Index manager | Adds/removes non-overlapping folders and partitions in one reviewed change | Core feature |

See the [complete feature and safety guide](docs/FEATURES.md) for defaults,
resource limits, and storage behavior.

## How indexing survives interruptions

~~~mermaid
flowchart LR
    A[Select folders / partitions] --> B[Commit complete root set]
    B --> C[Scan metadata first]
    C --> D[SQLite checkpoint]
    D --> E[Optional content and model workers]
    E --> F[USN journal or FileSystemWatcher]
    F --> G[Replay changes after restart]
~~~

The selected root set is persisted before scanning starts. Checkpoints advance
with their index mutations, and the next launch validates the checkpoint before
continuing. NTFS volumes use the narrow journal reader when possible; other
volumes use a safe watcher/reconciliation path. Advanced workers are isolated,
cancellable, rate-bounded, and run as the signed-in user.

## Download and install

1. Download the **Windows x64** installer from the
   [GitHub releases page](https://github.com/y9090oussefwork/pcsearch-windows/releases).
2. Install and choose the folders or partitions you want to search.
3. Let the initial index run; basic filename search becomes useful while work
   continues.
4. Use **Manage index / إدارة الفهرسة** to review locations at any time.
5. Enable semantic, visual, face, or media processing only when you need it.

The 1.3.0 installer is self-contained and works offline after download. It is
currently an unsigned development artifact, so Windows SmartScreen may show a
warning. Verify the checksum published with the release before installing.

## Build from source

Requirements:

- Windows 10 or 11, x64
- .NET 10 SDK (the repository pins the SDK in global.json)
- PowerShell 5.1+ or PowerShell 7
- Git LFS for the large semantic and visual model files

~~~powershell
git clone https://github.com/y9090oussefwork/pcsearch-windows.git
cd pcsearch-windows
git lfs pull
.\scripts\bootstrap-dotnet.ps1
.\scripts\build.ps1
.\scripts\test.ps1
~~~

To create a self-contained publish and offline installer:

~~~powershell
.\scripts\publish.ps1
.\scripts\build-installer.ps1
~~~

The detailed [build guide](BUILDING.md) explains model manifests, native
dependencies, elevated service acceptance, and reproducible benchmarks.

## Privacy and safety

- PCSearch does not upload or copy original file bytes into the index.
- Index workers open selected sources read-only and store metadata or bounded
  derived text/vectors locally.
- Face search is approximate matching, not identity verification or demographic
  inference. It is opt-in, folder-scoped, and erasable.
- Media transcription is disabled by default and stores bounded timed text only.
- Organizer actions never delete or overwrite files; Apply and Undo recheck
  file identity and collisions.
- The journal service is limited to authenticated local NTFS journal operations
  and opens no TCP port.

Read the full [privacy statement](PRIVACY.md), [security policy](SECURITY.md),
and [third-party notices](THIRD-PARTY-NOTICES.txt) before distributing a build.

## Verification snapshot

The current working tree has a warning-free Release build and **123 automated
tests** covering storage migrations, indexing recovery, multi-root management,
OCR, semantic/visual/face/media workers, duplicate hashing, Organizer safety,
and English/Arabic UI acceptance. A 2026-08-26 audit found no known vulnerable
NuGet package across all 54 solution projects. Performance figures in the phase
reports are measurements from controlled Windows test environments, not
promises for every machine. Start with
[the Phase 10 report](docs/PHASE10_REPORT.md) and the
[benchmark index](BENCHMARKS.md).

## Roadmap and known limits

PCSearch is Windows x64 only today. There is no cloud sync, multi-user shared
index, or macOS/Linux build. Removable-drive coverage still needs dedicated
physical hardware validation. The installer needs Authenticode signing and a
clean-machine release audit before it should be called production-ready.

Follow [ROADMAP.md](ROADMAP.md) for planned work and open questions.

## Contributing

Bug reports, documentation improvements, test cases, and focused performance
work are welcome. Please read [CONTRIBUTING.md](CONTRIBUTING.md), redact private
paths/logs/index databases, and include both English and Arabic screenshots for
localization changes.

## Project documentation

- [Arabic guide](docs/README.ar.md)
- [Feature guide](docs/FEATURES.md)
- [Screenshots](docs/SCREENSHOTS.md)
- [Architecture](ARCHITECTURE.md)
- [Building and acceptance](BUILDING.md)
- [Benchmarks](BENCHMARKS.md)
- [Design decisions](DESIGN.md)
- [Privacy](PRIVACY.md)
- [Release checklist](docs/RELEASE_CHECKLIST.md)
- [FAQ and troubleshooting](docs/FAQ.md)
- [Changelog](CHANGELOG.md)

## License

PCSearch source code is released under the [MIT License](LICENSE). Bundled
models, runtimes, and native dependencies retain their own licenses; see
[licenses/](licenses/) and [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)
before redistributing an installer.
