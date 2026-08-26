# Semantic model manifest

## Selected model

- Model: `intfloat/multilingual-e5-small`
- Upstream revision: `0e60b8d9d2166d80387f86e3b48ec9ced55f4d15`
- Source: https://huggingface.co/intfloat/multilingual-e5-small/tree/0e60b8d9d2166d80387f86e3b48ec9ced55f4d15
- Upstream license metadata: MIT
- Runtime: Microsoft.ML.OnnxRuntime CPU 1.29.0
- Tokenizer: Microsoft.ML.Tokenizers SentencePiece 2.0.0
- Output: 384-dimensional L2-normalized embedding
- Maximum sequence: 512 tokens

## Bundled assets

| Path under `multilingual-e5-small` | Bytes | SHA-256 |
|---|---:|---|
| `model_qint8_avx512_vnni.onnx` | 118,346,824 | `DD476DD0C2514E9B9BE83AEB3853FAC0763E0BDF4A71645407587D77C48A2D88` |
| `sentencepiece.bpe.model` | 5,069,051 | `CFC8146ABE2A0488E9E2A0C56DE7952F7C11AB059ECA145A0A727AFCE0DB2865` |
| `config.json` | 653 | `BBB7C1333FC4B3E27FBC9CD5D2070AABCC1D4DFB99917C3633E772F97545A6B6` |
| `tokenizer_config.json` | 443 | `A1D6BC8734A6F635DC158508BEF000F8E2E5A759C7D92F984B2C86E5FF53425B` |
| `special_tokens_map.json` | 167 | `D05497F1DA52C5E09554C0CD874037A083E1DC1B9CFD48034D1C717F1AFC07A7` |

The ONNX filename reflects the upstream export name. ONNX Runtime CPU selects supported kernels at runtime; PCSearch does not emit or execute a custom AVX-512-only binary. Windows x64 compatibility still requires clean-machine coverage in the final Windows 10/11 matrix.

## Tokenizer contract

The raw SentencePiece ids are not passed directly to the graph. PCSearch applies the XLM-R reserved-token mapping: prepend `<s>` id 0, append `</s>` id 2, map raw unknown 0 to id 3, and shift every other raw piece id by one. It also prepends `query: ` for search queries and `passage: ` for document chunks as required by E5.

## Acceptance and redistribution decision

The pinned payload passed real Arabic, English, and Arabic↔English relevance tests, unrelated-query rejection, unit-vector validation, source/model hash preservation, CPU-only self-contained publish smoke, and installer hash checks. The repository declares MIT; its notice and all runtime/index notices are installed under `Licenses` and summarized in `THIRD-PARTY-NOTICES.txt`. Commercial redistribution is accepted under those permissive terms.

Publish and installer construction must fail if any bundled asset hash differs from this manifest. Runtime never downloads or updates the model.
