# Phase 2 Baseline — 2026-08-24

The repository was inspected before Phase 2 changes.

- Git repository existed but had no commit and every project file was untracked.
- Build: succeeded with 0 warnings and 0 errors.
- Tests: 8 passed, 0 failed, 0 skipped.
- Storage: SQLite schema 1; roots and entries were identified by normalized full path only.
- Initial/startup behavior: every `IndexAndWatchAsync` call started `FileSystemWatcher` and then performed a complete selected-root scan.
- Live monitoring: `FileSystemWatcher` with an 8,192-item bounded channel, 175 ms debounce, targeted create/change/delete/rename operations, overflow-triggered full reconciliation, and a 15-minute full reconciliation timer.
- Offline recovery: no USN reader, journal ID, checkpoint, volume identity, or removable-volume state.
- Development volume: `D:` reported NTFS and healthy.
- Development token: standard user, not Administrator.
- Read-only native probe: a zero-access volume handle could be opened, but `FSCTL_QUERY_USN_JOURNAL` failed; opening the volume with `GENERIC_READ` returned access denied. This justified a narrow privileged service rather than elevating WPF.
