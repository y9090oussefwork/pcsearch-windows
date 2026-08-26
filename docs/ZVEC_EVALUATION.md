# Zvec evaluation and backend decision

## Decision

Zvec is implemented as an additional Windows x64 vector backend behind
`IVectorSearchEngine`. PCSearch 1.1 keeps the established `Hnsw.Net` engine as
the default and controlled fallback. An advanced launch can opt into the
separate Zvec-derived indexes with `--vector-backend zvec`; the original HNSW
files remain untouched, so switching back is immediate and does not migrate or
rewrite authoritative SQLite metadata.

This is intentionally not an automatic replacement. Initial scale evidence
shows substantially faster ingest and true updates in Zvec, while the existing
engine remains competitive or better for some query-latency/recall workloads.
The default changes only after recall is tuned and an upgrade soak passes.

## Pinned supply chain

- Canonical upstream: Alibaba `zvec`, Apache-2.0.
- Native core: release `v0.6.0`, commit
  `ec8a78ee08b14a0b8c94158ffc1de42cd3f97f6d`.
- .NET binding: `ZVec.NET 1.0.0-beta.5+zvec.0.6.0`, repository commit recorded
  in its NuGet manifest as `308d485e4b12fc70722cbc50c568a4e9d34a3be4`.
- NuGet SHA-256:
  `5DF4DE7978589B9246116B50ADA5CCBBB8547B5A6B0E2C4E3465ED200A8BF6E7`.
- Windows native DLL SHA-256:
  `F3CF4FF7B88A2AD0AC424AD1058F21A5F3A9E14892B63E19165ABB7D76178DB1`.
- The NuGet repository signature was verified with `dotnet nuget verify --all`.
  The native DLL imports only Windows system libraries in the local audit.

Alibaba's official repository builds on Windows with MSVC, but the v0.6.0
release does not publish a standalone Windows C-API binary. The selected .NET
package is a community binding discussed in Alibaba's public issue tracker, not
an Alibaba-authored .NET SDK. That provenance and its beta status are the main
reasons for keeping it opt-in.

## Supported algorithm scope

PCSearch exposes HNSW, Flat, and IVF for Zvec. The shipping comparison uses
cosine HNSW with identical `M=16`, `efConstruction=200`, and `efSearch=120` for
both backends. Flat is useful for small exact validation sets; IVF is available
for controlled future experiments. DiskANN/RaBitQ are not enabled or claimed:
the reviewed v0.6.0 build gates those paths to Linux x86-64.

The upstream native API supports richer grouping, but the pinned .NET binding's
group-by entry point is not implemented. PCSearch therefore performs stable
managed group-by after over-fetching; this is covered by cross-backend tests.

## FTS and hybrid decision

A separate 100,000-document Arabic/English comparison used identical synthetic
content. SQLite FTS5 built in 0.320 seconds, occupied 10.93 MB, and queried at
0.195 ms P95 with 100% recall@10. Zvec FTS built in 4.291 seconds, occupied
45.38 MB, and queried at 0.225 ms P95 with 100% recall@10. Zvec FTS+dense RRF
queried at 0.329 ms P95 with 100% recall@10 on the same probes. These results do
not justify duplicate production storage or migration risk: SQLite FTS5 remains
authoritative for filenames, extracted text, Arabic/English OCR, and transcripts.

## Durability and recovery

- SQLite remains the source of truth for vector IDs, embeddings, and grouping.
- Each backend has a versioned manifest containing backend, collection version,
  dimensions, algorithm, and durable count.
- Missing, corrupt, mismatched, or partially written derived indexes rebuild
  from SQLite through a staging path and atomic directory replacement.
- Zvec native access allows concurrent managed readers and one writer. HNSW
  retains its existing serialized safety contract.
- Delete/recreate operations are restricted to explicit derived `.zvec` paths;
  drive roots and reparse-point collection paths are rejected.

## Acceptance evidence

`PCSearch.VectorSearch.Tests` runs create, search, true update, delete, reopen,
group-by, corrupt-manifest rebuild, and concurrent writer coverage against both
backends. Semantic, visual, and face vector wrappers run through the same
abstraction while their default file paths and behavior remain compatible with
1.0.

Machine-readable measurements are stored under `artifacts/benchmarks` and the
final comparison is summarized in `BENCHMARKS.md`.

## Final measured comparison

The deterministic harness uses normalized 384-D text and 768-D image vectors.
Exact indexed query vectors give an unambiguous brute-force ground truth (the
source vector has cosine similarity 1). All reported query-only tuning runs
reuse the original stored index rather than rebuilding it.

| Workload | HNSW | Zvec | Decision-relevant observation |
|---|---|---|---|
| 100k text, `ef=120` | build 155.68 s; P95 1.01 ms; recall 1.0 | build 16.93 s; P95 1.34 ms; recall 1.0 | Zvec ingests/reopens much faster; common-setting query tails are mixed. |
| 500k text, `ef=400` | P95 6.44 ms; recall 0.985 | P95 5.24 ms; recall 0.995 | Zvec wins recall and P95; HNSW has the lower P99. |
| 1M text, `ef=1600` | build 2,330.18 s; P95 15.66 ms; recall 1.0 | build 320.85 s; P95 5.64 ms; recall 0.995 | Zvec is materially faster to build, reopen, and query at near-exact recall. |
| 100k image, `ef=120`, after mutation | P95 2.73 ms; recall 0.995 | P95 6.61 ms; recall 0.990 | Existing HNSW has the better image-query tail at the common setting. |
| 500k image Zvec | `not run` | `ef=400`: P95 10.17 ms, recall 0.97 | Practical Zvec scale evidence exists; a comparable HNSW build exceeded the available window. |
| 499k image Zvec tuned | `not run` | `ef=1600`: P95 269.08 ms, P99 886.36 ms, recall 1.0 | Exact-recall tuning creates an unacceptable tail; no global `ef` increase. |

At 100k text, Zvec handled 40,062 deletes/s and 2,246 true updates/s,
versus 2,230 deletes/s and 6.41 rebuild-based updates/s on the current HNSW
path. Zvec used slightly more disk but usually less working memory during the
100k comparison. At 1M, both build processes peaked near 5.3 GB on this host.

The evidence supports keeping the adapter and opt-in path, but not switching
the default in 1.1. A future default change requires production-shaped image
and text corpora, per-collection tuning, an upgrade/rollback soak, and a stable
officially supported .NET/native distribution story.
