# PCSearch 1.1 security and supply-chain audit

Date: 2026-08-25

Platform: Windows 10/11 x64, .NET 10.0.11

Scope: 54 solution projects, installer payload, optional Zvec backend, image
query, and local face search

## Result

The solution-wide NuGet advisory query completed against NuGet.org with
`--vulnerable --include-transitive` and returned no vulnerable package entries.
Release builds and the final package gate remain separate required checks.

The final Administrator acceptance passed on 2026-08-25. It validated the
delayed-auto LocalSystem service account/state, incremental journal recovery
across a real stop/start, installer upgrade, installed ordinary-user workers,
uninstall service/payload removal, user-data preservation, and clean reinstall.

The newly introduced native/runtime boundary is limited to the ordinary-user
face worker and the optional in-process Zvec vector backend. The privileged NTFS
journal service did not gain model, image-decoding, vector-database, or user-file
content processing capabilities.

## Zvec

- Canonical upstream is Alibaba Zvec 0.6.0 at commit
  `ec8a78ee08b14a0b8c94158ffc1de42cd3f97f6d`, Apache-2.0.
- The pinned community binding package is `ZVec.NET 1.0.0-beta.5`, SHA-256
  `5DF4DE7978589B9246116B50ADA5CCBBB8547B5A6B0E2C4E3465ED200A8BF6E7`.
- `dotnet nuget verify --all` validated its NuGet.org repository signature.
- The Windows native payload SHA-256 is
  `F3CF4FF7B88A2AD0AC424AD1058F21A5F3A9E14892B63E19165ABB7D76178DB1`.
- A local import-table review found only Windows system DLL dependencies.
- Zvec is opt-in; Hnsw.Net remains the default. Indexes have separate paths,
  versioned manifests, count/version validation, and SQLite-backed rebuild.
- Derived recursive mutations reject drive roots, unexpected non-`.zvec` paths,
  and reparse-point collection directories.

## Face processing

- YuNet and Intel recognizer SHA-256 values are verified before the worker is
  launched. The publish script independently verifies the same values.
- The signed OpenCvSharp NuGet aggregate package is pinned to
  `4.13.0.20260627`; its manifest pins managed source commit
  `b161e7e012f5101f6d5dc68a835c59db6cc88b18`.
- `dotnet nuget verify --all` validated its NuGet.org repository signature.
- The worker refuses LocalSystem, starts hidden as the interactive user, runs at
  below-normal priority with bounded native threads, and exits after idle.
- Input is limited to supported local image types, 100 MiB, a bounded decode
  dimension, and no reparse-point reference file. Requests have a timeout and a
  single serialized native-inference gate. A worker failure cannot terminate the
  main index/search process.
- Face scope is off until the user enables the selected folder. No attribute
  inference exists. Labels are user-supplied, local, and deletable. Original
  photos are never changed by the face-data deletion control.

## Test-data provenance

Face acceptance images are fictional AI-generated fixtures created specifically
for PCSearch. Hash assertions cover the two authorized same-person views and the
fictional three-person group. No scraped, real-user, or public-person photograph
enters the repository or installer.

## Residual release limitations

- The community Zvec binding is beta and does not have Alibaba's official SDK
  status. It remains opt-in pending a longer soak and recall tuning.
- The installer is not Authenticode code-signed unless the release operator
  supplies a trusted certificate after this build.
