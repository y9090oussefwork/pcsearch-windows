# File Integrity Report

Date: 2026-08-25  
Version: 1.1.0

PCSearch acceptance observed **zero unintended modifications to indexed source files**.

Coverage includes read-only metadata scans; TXT/HTML/source/Open XML/PDF extraction; Arabic, English, and mixed OCR; E5 text embeddings; SigLIP 2 background and explicit image-as-query embeddings; YuNet/Intel detection, alignment, and face embeddings; Whisper audio/video transcription; quick/full duplicate SHA-256; and Organizer Dry Run/Apply/Undo. Tests compare source size, timestamps where relevant, and SHA-256 before and after worker processing. The authorized fictional face fixtures and Arabic-path near-duplicate image query retain exact SHA-256. Stale-source fingerprint checks reject results if a source changes during processing.

Organizer is the only feature permitted to move a source file. It operates only after explicit Apply, never overwrites, logs every move durably, and Undo revalidates the destination's full SHA-256 before restoring it. Acceptance moved and restored generated files only under repository `test-data`; all final hashes matched.

Corrupt PDF, raster, visual, face, and media inputs fail per file. A subsequent valid job succeeds and model-heavy workers exit after idle. Denied ACL subtrees and directory reparse points are skipped without traversal. Long paths beyond 260 characters with Arabic and emoji were indexed and searched successfully.

Pinned OCR/model/runtime assets are hash-checked during publish or worker startup. The final installer build also verified required assets and notices before packaging. Exact model hashes and redistribution records are in `THIRD-PARTY-NOTICES.txt` and the model manifests.
