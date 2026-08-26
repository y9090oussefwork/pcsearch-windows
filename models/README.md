# Models

Offline model payloads bundled by the installer:

- `ocr/tessdata/ara.traineddata` and `eng.traineddata`: pinned Tesseract `tessdata_fast` models for Arabic and English OCR.
- `ocr/MANIFEST.md`: provenance, version, checksums, and redistribution decision.
- `semantic/multilingual-e5-small/`: pinned quantized ONNX graph, SentencePiece tokenizer, and required configuration for CPU-only Arabic/English semantic search.
- `semantic/MANIFEST.md`: model revision, exact checksums, tokenizer behavior, license, and redistribution decision.
- `visual/siglip2-base-patch32-256/`: pinned quantized SigLIP 2 text/vision ONNX graphs, tokenizer, preprocessing configuration, and upstream metadata for CPU-only multilingual image retrieval.
- `visual/MANIFEST.md`: revision, exact checksums, input/output contract, Apache-2.0 provenance, and redistribution decision.

The heavyweight ONNX and Whisper model binaries are stored through Git LFS so a
normal Git host is not asked to carry ordinary blobs larger than its file limit.
Run `git lfs install` and `git lfs pull` after cloning. The offline installer
contains the real graphs and tokenizers; there is no download-on-first-run stub.
Every bundled model has a provenance/license manifest and a pinned SHA-256.
Future video/audio models require their own license, integrity, resource, and
quality acceptance.
