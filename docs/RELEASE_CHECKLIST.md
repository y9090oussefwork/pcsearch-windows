# Release checklist

Use this checklist before publishing a build. An unsigned build may be shared
only as an explicitly labeled **Beta / prerelease** with a SHA-256 checksum and
SmartScreen guidance. A production release must satisfy every item below.

- [ ] Release build completes with zero warnings.
- [ ] Full test suite passes on a clean Windows x64 environment.
- [ ] English and Arabic first-run/search/index-management acceptance passes.
- [ ] Upgrade, uninstall, reinstall, and data-preservation behavior is tested.
- [ ] Installer SHA-256 is recorded and published beside the artifact.
- [ ] Production release only: installer is Authenticode-signed.
- [ ] Model manifests, third-party notices, and source licenses are current.
- [ ] No private databases, logs, credentials, or personal screenshots are
      committed.
- [ ] Release notes identify known limitations and the under-development status.
- [ ] A GitHub release includes the installer and checksums.
