# PCSearch 1.3.0 Beta 1

PCSearch is a private, local-first Windows file search application with a full
Arabic/English desktop interface. Version 1.3 focuses on making long initial
indexing understandable, controllable, resumable, and safer.

## Highlights

- Manage indexed folders and partitions from one clear inventory.
- See real indexing/recovery status and pause or continue later.
- Keep every selected location durable even if the first scan is interrupted.
- Remove local index/AI-derived data for a location without deleting originals.
- Search names, paths, supported document text, Arabic/English OCR, related
  meaning, images, optional faces, and optional audio/video transcripts locally.
- Use exact duplicate detection and a review-first Organizer with undo.

## Before installing

This is an **unsigned Beta build**. Windows SmartScreen may warn because the
installer does not yet have an Authenticode certificate. Verify the SHA-256
shown on this release. Installation needs elevation for Program Files and the
read-only NTFS journal service; the desktop app and content/AI workers run as
the signed-in user.

## Known limitations

- Advanced indexing can use noticeable CPU, disk, and storage on large file
  collections; actual time depends on enabled features and hardware.
- The final v1.3 elevated lifecycle, clean Windows 10/11, and physical removable
  drive release gates remain outstanding.
- Face/People results are approximate local matches, not identity verification.
- Windows x64 only; no macOS, Linux, cloud sync, or shared multi-user index.

## Integrity

The release contains `PCSearch-Setup.exe` and `PCSearch-Setup.exe.sha256`.
Compare the checksum before running the installer.

- Source commit: `615f65d9a643c76a8896816eeb75a2e2a4d77c59`
- Installer size: 791,531,237 bytes (754.86 MiB)
- SHA-256: `6366D3E37672BDEA64615BD5F8BFC348040D0413494DBFBB3C28822AE690CED6`
