# Security Audit

Date: 2026-08-25  
Version: 1.0.0

## Result

The Release solution build completed with zero warnings/errors. The transitive vulnerability audit covered all 45 .NET solution projects and reported no known vulnerable NuGet package from the configured package source. Production source contains no HTTP client, socket listener, web request, or remote model call.

## Privilege boundary

The WPF app, index database, content/OCR/semantic/visual/media/hash workers, and Organizer run as the signed-in user. Only `PCSearch.JournalService` runs as LocalSystem. Its versioned local named pipe rejects remote clients, verifies client/root/volume/access context, bounds request/response sizes, times out silent clients, and exposes only NTFS journal query/read behavior. Content, transcript, embedding, and database bytes never cross that pipe.

Workers refuse LocalSystem, use bounded queues and one-request channels, run at reduced priority, accept explicit limits, and are canceled or killed on timeout. Model-heavy workers unload after idle. Search and SQLite correctness remain available if an optional processor fails.

## Filesystem safety

Directory reparse points are indexed but not followed. ACL-denied subtrees are skipped. Organizer refuses drive/system/application/repository/cache roots, executable/script/hidden/system/reparse entries, collisions, and stale identities. It provides no delete operation. Uninstall data purge validates a PCSearch-owned leaf and rejects drive roots and reparse directories.

## Open distribution risks

The final executable is not Authenticode-signed. The final v1 elevated installer lifecycle, clean Windows 10/11 matrix, physical network-disconnect check, and physical removable-drive matrix remain unexecuted due unavailable authority/hardware. These are release-process gates, not silently accepted risks; see `FINAL_REPORT.md` for the exact Administrator command.
