# Phase 5 — Local Semantic AI Acceptance Report

Date: 2026-08-24
Version: 0.5.0
Status: complete

## Product scope

Phase 5 adds fully offline, CPU-only meaning-based search without weakening exact filename/path or FTS behavior. Arabic queries, English queries, and Arabic↔English queries retrieve the best relevant document passage through the existing WPF result stream. Literal metadata and BM25 results render first, keep their order, and de-duplicate later semantic additions by file id. A missing/crashed model worker or corrupt vector cache degrades to those authoritative results instead of clearing them.

Normal operation requires no cloud, telemetry, subscription, Python, Ollama, Docker, GPU, external database, or network listener. Original source files are opened only by the existing read-only extraction/OCR stages; embeddings are produced from their durable derived text.

## Model, tokenizer, and redistribution

The selected baseline is `intfloat/multilingual-e5-small`, pinned at repository revision `0e60b8d9d2166d80387f86e3b48ec9ced55f4d15`. Upstream metadata declares MIT and support for 94 languages. PCSearch ships:

| Asset | Bytes | SHA-256 |
|---|---:|---|
| `model_qint8_avx512_vnni.onnx` | 118,346,824 | `DD476DD0C2514E9B9BE83AEB3853FAC0763E0BDF4A71645407587D77C48A2D88` |
| `sentencepiece.bpe.model` | 5,069,051 | `CFC8146ABE2A0488E9E2A0C56DE7952F7C11AB059ECA145A0A727AFCE0DB2865` |
| `config.json` | 653 | `BBB7C1333FC4B3E27FBC9CD5D2070AABCC1D4DFB99917C3633E772F97545A6B6` |
| `tokenizer_config.json` | 443 | `A1D6BC8734A6F635DC158508BEF000F8E2E5A759C7D92F984B2C86E5FF53425B` |
| `special_tokens_map.json` | 167 | `D05497F1DA52C5E09554C0CD874037A083E1DC1B9CFD48034D1C717F1AFC07A7` |

Publish refuses a hash mismatch. Microsoft.ML.OnnxRuntime 1.29.0 and Microsoft.ML.Tokenizers 2.0.0 are MIT. Hnsw.Net 0.1.4 is pure managed, MIT, and pinned through NuGet; its HNSW paper/reference notice is included. Exact upstream notices for ONNX Runtime and Tokenizers, the model notice, and all prior licenses ship under `Licenses`.

## Correct embedding behavior

The worker uses Microsoft.ML.Tokenizers' SentencePiece implementation without automatic BOS/EOS. It then performs the XLM-R mapping required by this model: `<s>` = 0, `</s>` = 2, raw SentencePiece unknown = 3, and every normal raw id shifts by one. It prepends E5 `query: ` or `passage: ` as appropriate, caps a request at 512 tokens/64,000 characters, mean-pools the final hidden state, and L2-normalizes the 384-dimensional vector.

Real model acceptance verifies Arabic relevance, English relevance, cross-language relevance, unit norm, bounded tokens, and separation from an unrelated football passage. A calibrated 0.80 absolute floor prevents an unrelated single document from being returned merely because it is the nearest available item.

## Isolation and resource controls

- `PCSearch.SemanticWorker` is a separate self-contained x64 process running under the interactive user. Both parent and worker refuse LocalSystem.
- ONNX Runtime uses the CPU execution provider, sequential graph execution, one inter-op thread, and two intra-op threads. The process runs below normal priority.
- One request is in flight at a time. The parent enforces a 45-second timeout, cancellation kill, bounded JSON response validation, and exact 384-dimension validation.
- The parent verifies model and tokenizer SHA-256 before the first launch. An integrity failure produces no semantic result and does not affect exact/FTS search.
- The background stage processes one candidate at a time, waits 75 ms between chunks/items, and yields for one second after interactive typing.
- The persistent worker exits after two idle minutes so model/native memory is released. An acceptance override proved a clean one-second idle exit and restart behavior.

Measured model-worker peak working set was 340,922,368 bytes on the 32 GB acceptance machine. This is below the 4 GB minimum-system target and is not retained at idle.

## Chunking, durable state, and ANN recovery

Schema 6 adds `semantic_documents` and `semantic_chunks`. Source text is the current normal extracted text plus OCR text. Documents are split at paragraph/sentence/whitespace boundaries into at most 256 chunks, normally 1,200 characters with 160-character overlap. Each durable state records source size/modification, source-text SHA-256, model version, status/error, chunk range/text, and vector bytes.

Commits recheck the current metadata fingerprint. Late results are rejected, content/OCR changes mark only the affected identity dirty, failure does not retry an unchanged source forever, and a model-version change schedules re-embedding. Stable NTFS identity reuses semantic state across path-only rename; delete/orphan cleanup removes it.

SQLite is authoritative. HNSW is an atomically saved cosine cache with `M=16`, construction EF 200, query EF 120, deterministic seed, soft delete, and bounded compaction. Startup validates metric/dimension/active ids; a missing, mismatched, or corrupt file rebuilds from SQLite. A reader/writer guard protects concurrent search, mutation, save, and rebuild/disposal. Acceptance ran 400 concurrent reads while rebuilding ten times without failure.

## Automated and integration acceptance

The complete Release suite contains 61 passing tests with zero failures. New coverage includes:

- schema 1→6 and 4→6 migration with FTS preservation and semantic dirty scheduling;
- semantic round-trip, best passage per file, stale-result rejection, replacement/removal, model-version retry, and failure containment;
- intelligent Unicode/Arabic chunking and unbroken/CRLF bounds;
- real pinned worker Arabic/English/cross-language inference, vector norm, source/model hash preservation, missing-worker failure, and idle exit;
- empty/persisted/corrupt HNSW recovery plus concurrent query/rebuild;
- a real watched folder flowing metadata → content worker → semantic worker, then rename, content modification, delete, and unrelated-query rejection.

All Phase 2–4 regression tests still pass. The solution builds in Release with zero warnings and zero errors. A NuGet audit of all 27 projects and transitive packages reported no known vulnerabilities from the configured source.

## Performance acceptance

| Measurement | Result |
|---|---:|
| Cold query including hash/process/model load | 1,081.11 ms |
| Warm query P50/P95 | 1.865 / 3.195 ms |
| Warm throughput | 461.09 queries/s |
| HNSW 1,000-vector build | 590.27 ms |
| HNSW query P50/P95 | 0.0719 / 0.0878 ms |
| HNSW recall@10 vs brute force | 1.000 |
| 10,000-row metadata P50/P95 | 2.3535 / 2.5963 ms |
| 10,000-row FTS P50/P95 | 2.0794 / 2.2924 ms |
| Real WPF idle P50/P95 | 124.99 / 140.46 ms |
| Real WPF 14,500-op stress P50/P95 | 133.83 / 282.91 ms |

Stress P95 is 0.8% above the Phase 2 baseline and 1.2% above Phase 4. No 600 ms timeout or message-pump delay above 500 ms occurred; all rapid searches and final create/delete state were correct, and shutdown was graceful. The UI peak working set was 226,144,256 bytes idle and 238,665,728 bytes during stress. Raw evidence is under `artifacts/benchmarks`.

## UI finish pass

The Phase 5 UI deliberately adds no AI dashboard, badge, mode switch, or technical terminology. The search field's accessibility name/tooltip now says it covers file names, paths, document text, or related ideas. Semantic passages reuse the existing optional snippet line. Literal results appear first; a model failure is a local log event rather than a destructive UI error. The Impeccable detector returned no findings, and the real WPF automation exercised search, rapid replacement, result visibility, accessibility lookup, and graceful exit.

## Self-contained publish and installer acceptance

The 0.5.0 publish contains version-matched app, content worker, OCR worker, semantic worker, and journal service. The direct published semantic executable returned a normalized 384-dimensional Arabic query vector with no SDK/Python dependency and unchanged model/tokenizer hashes. The semantic model/tokenizer/configuration files and complete notices are present under the publish tree.

The full offline installer passed elevated upgrade, UI launch/exit, OCR smoke with unchanged source, semantic 384-vector/norm/model-integrity smoke, uninstall, payload/service removal, per-user data preservation, clean reinstall, delayed-auto LocalSystem journal-service validation, and repeated UI/OCR/semantic smoke. All installed executables report `0.5.0+97ad8d6739b4b7849279cc95b1468fbf438af0bb`. Machine-readable evidence is `artifacts/installer-lifecycle/result.json`.

Final Phase 5 artifact built from implementation commit `97ad8d6`:

- Path: `D:\Projects\PCSearch\artifacts\installer\PCSearch-Setup.exe`
- Size: 304,873,564 bytes
- SHA-256: `B96F7AC7A281E64B600DBCD4FA47765FD8835C42172C76A308EBD92CEEF87D4B`

The artifact remains unsigned. Clean Windows 10/11 VM, physical removable media, long-duration idle, and million-row acceptance remain later hardening work and are not claimed here.
