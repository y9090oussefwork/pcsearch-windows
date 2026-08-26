# Contributing to PCSearch

Thank you for helping improve PCSearch. The project is actively developed and
welcomes bug reports, documentation fixes, tests, performance investigations,
and focused code changes.

## Before opening an issue

- Search existing issues first.
- Include Windows version, PCSearch version/commit, language, enabled workers,
  and a short reproduction path.
- Never attach your private index database, logs, personal file names, faces,
  or document contents. Redact paths and remove sensitive files.

## Development setup

PCSearch is a Windows x64 WPF application targeting .NET 10. The repository
uses Git LFS for the large semantic and visual model files.

```powershell
git clone https://github.com/y9090oussefwork/pcsearch-windows.git
cd pcsearch-windows
git lfs pull
.\scripts\bootstrap-dotnet.ps1
.\scripts\build.ps1
.\scripts\test.ps1
```

Keep changes small and explain user-visible behavior in the pull request.
Run the Release test suite before submitting. Changes to indexing, storage,
workers, or the installer should include regression coverage and update the
relevant documentation.

## Pull requests

Please describe:

1. The problem and the chosen behavior.
2. Safety, privacy, and performance implications.
3. Tests run and any environment limitations.
4. Screenshots for UI changes (both English and Arabic when localization is
   affected).

The project is still under development; API, schema, and UI details may change
between releases.
