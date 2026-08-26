# Changelog

Notable user-facing changes are recorded here. PCSearch is still in active
development; versions before a stable 2.0 may change storage, UI, and advanced
search behavior.

## [1.3.0] - 2026-08-26

### Added

- Dedicated bilingual **Manage index / إدارة الفهرسة** inventory for adding
  and removing folders or partitions with availability and item counts.
- Atomic persistence of every selected root before the first scan begins.
- Safe removal of a location's searchable and derived records without touching
  original files.
- Real resumable indexing progress, pause/resume behavior, and bounded
  background work across content, OCR, semantic, visual, face, media, and hash
  processing.
- English and Arabic first-run/index-management UI acceptance coverage.

### Changed

- Clearer Windows search shell, empty states, and indexing language.
- Periodic/final SQLite WAL checkpoints and cleanup of orphaned derived data.
- Project documentation, privacy guidance, screenshots, contribution files,
  and open-source packaging.

### Known limitations

- The public installer is a Beta artifact and is not Authenticode-signed.
- Clean Windows 10/11, physical removable-drive, and final elevated 1.3.0
  lifecycle validation remain release-hardening work.
- Advanced local AI features can take substantial time and disk space on very
  large collections.

## [1.2.0] - 2026-08-26

- Added bilingual RTL/LTR UI, first-run multi-disk selection, multi-root live
  indexing, and responsive database/indexing progress.

## [1.1.0] - 2026-08-25

- Added opt-in Zvec, image-as-query search, and privacy-controlled face/People
  processing.

## [1.0.0] - 2026-08-25

- Completed the first offline installer, hardware-aware performance profiles,
  first-run index/data selection, and uninstall data controls.
