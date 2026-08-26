# SigLIP 2 visual-search assets

PCSearch Phase 8 pins the CPU-only ONNX export of Google's multilingual
`siglip2-base-patch32-256` image/text encoder.

- Base model: `google/siglip2-base-patch32-256`
- ONNX export: `onnx-community/siglip2-base-patch32-256-ONNX`
- Pinned revision: `7efccb86b5b6601bfe9e14326e1c11b40b68d44c`
- License: Apache License 2.0
- Input image: RGB, exactly 256 x 256, `(value / 255 - 0.5) / 0.5`
- Text input: lower-cased Gemma SentencePiece ids, EOS terminated and padded to 64
- Embedding dimensions: 768, L2-normalized by PCSearch before persistence/search

| File | SHA-256 |
|---|---|
| `siglip2-base-patch32-256/text_model_int8.onnx` | `A65F51BA64196B88B58566DE1AC8DCC09437701C02094606DA70FAD27723FBB7` |
| `siglip2-base-patch32-256/vision_model_int8.onnx` | `2E0AA5748E1A018696F6E088753DBDA1C5E596687D9B4193D18E32CB9E08B518` |
| `siglip2-base-patch32-256/tokenizer.model` | `61A7B147390C64585D6C3543DD6FC636906C9AF3865A5548F27F31AEE1D4C8E2` |
| `siglip2-base-patch32-256/config.json` | `9B84493FCC18F5EA0BB6B763EE0E740EA77E4323C431072834A1A8F80A1A21A4` |
| `siglip2-base-patch32-256/preprocessor_config.json` | `D14BA2EE3FD816F3DE8ABADDC31953565128EAF37C73AD4BED32101A98465AFF` |
| `siglip2-base-patch32-256/tokenizer_config.json` | `7C3A247599E741BCEBA1A3FE0285AEA88D1044DC1FAD2CAA1E48CDD9FD25F630` |
| `siglip2-base-patch32-256/special_tokens_map.json` | `BAEC30EA10906F16ADB8C18AF7A34023002C1746542612B8B41C9F09E1351351` |

The upstream graph is an int8 CPU export. PCSearch does not require a GPU,
does not download assets at runtime, and refuses startup if a required hash
differs. Full-resolution source images are never retained in the app process;
the isolated worker asks Windows Imaging Component to decode at inference size.
