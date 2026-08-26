# Third-Party Notices

The authoritative distributable notice is [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt). The offline installer places it beside the application and installs every referenced license/notice file under `Licenses`.

Version 1.3.0 includes the approved .NET/SQLite stack, document parsers, Tesseract Arabic/English OCR and PDF rasterization dependencies, ONNX Runtime and tokenizer support, pinned multilingual E5 and SigLIP 2 assets, embedded HNSW, pinned multilingual Whisper/whisper.cpp assets, and the signed Microsoft Visual C++ x64 redistributable. Exact versions, upstream sources, revisions, hashes, license expressions, and redistribution notes are recorded in the distributable notice and model manifests.

The 2026-08-26 transitive NuGet audit reported no known vulnerable package for
all 54 .NET solution projects using the current NuGet advisory source. Repeat
that audit for every public release; a dated result is evidence for that build,
not a permanent guarantee. No cloud OCR/AI API, telemetry service, paid runtime
component, or download-on-first-run model is used.

The goz, Lertaro, and UltraSearch repositories were reviewed as architectural references only. They are not dependencies and no source or assets were copied. UltraSearch's root license contains a non-standard restrictive rider and conflicts with its secondary license/Cargo declarations; PCSearch therefore permits no source reuse from that review without separate legal resolution.
