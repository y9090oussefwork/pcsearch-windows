# Privacy

PCSearch makes no network requests during normal application use and exposes no network port. Filename/path metadata, extracted text, OCR text, text/visual embeddings, settings, and logs stay on the local machine under the current Windows user's local application-data directory.

The index contains filenames, full paths, timestamps, sizes, attributes, volume identity, and NTFS file references from locations the user chooses. Anyone with access to that Windows account may be able to inspect the database. The database remains per-user and is not shared between Windows accounts.

Version 1.0.0 installs a machine-wide Windows service solely for read-only NTFS journal recovery. The WPF UI and every document/OCR/text-semantic/visual-semantic/media/hash worker remain unprivileged. The service exposes no network port; its local named pipe rejects remote clients, verifies the LocalSystem server owner, impersonated caller, selected root, stable volume, protocol version, message bounds, and per-path access. File contents, transcripts, and embeddings never pass through that privileged pipe.

Selected documents and images are opened read-only by isolated ordinary-user workers. Extracted/OCR text and normalized embeddings may be persisted in the per-user SQLite/vector indexes so search remains offline and fast; original document/image bytes are not copied into the database. Visual search can be disabled from the main window, which stops its model workers and suppresses visual results while preserving the local vector cache for reversible re-enable.

Audio/video transcription is disabled by default. When explicitly enabled, the ordinary-user media worker opens the selected media source read-only, derives a temporary local 16 kHz audio stream, deletes that exact temporary file after processing, and stores only bounded transcript text and timestamps in the per-user SQLite index. No recording, source media, or transcript is uploaded. Disabling Media stops its worker and suppresses transcript results while retaining the local cache for reversible re-enable.

The service does not own or query the search database. Each Windows account has a separate database under its own LocalAppData. An authenticated local account can call only the narrow journal operations for a root it can itself enumerate; resolved paths it cannot access are removed from responses. Multi-user global indexing/search is intentionally not implemented.

Structured logs contain operational paths when a filesystem error occurs. Logs should be reviewed before sharing with support.

Uninstall preserves the current account's local index and settings by default so reinstall is non-destructive. The uninstall wizard offers a separate opt-in removal choice; unattended uninstall can use `/REMOVEUSERDATA`. That operation deletes only a validated PCSearch-owned data directory and bootstrap-settings file. It never deletes indexed source files, and it refuses drive roots, reparse directories, or a directory without the expected PCSearch leaf name.
