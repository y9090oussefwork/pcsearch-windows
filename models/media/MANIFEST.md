# Whisper media-search asset

PCSearch Phase 9 pins the multilingual OpenAI Whisper `tiny` model converted
to the whisper.cpp GGML format and quantized as `q5_1`.

- Upstream model/code: `openai/whisper`
- Redistribution repository: `ggerganov/whisper.cpp`
- Pinned revision: `5359861c739e955e79d9a303bcbc70fb988958b1`
- License: MIT
- Runtime: Whisper.net 1.7.4 with whisper.cpp CPU and CPU-NoAVX backends
- Input: audio decoded locally through Windows Media Foundation, resampled to 16 kHz mono PCM
- Output: bounded UTF-8 transcript segments with start/end timestamps

| File | Bytes | SHA-1 | SHA-256 |
|---|---:|---|---|
| `whisper-tiny-q5_1/ggml-tiny-q5_1.bin` | 32,152,673 | `2827A03E495B1ED3048EF28A6A4620537DB4EE51` | `818710568DA3CA15689E31A743197B520007872FF9576237BDA97BD1B469C3D7` |

The worker refuses to run if the SHA-256 differs. It runs as the ordinary
interactive user at below-normal priority, uses two CPU threads, holds no
network listener, writes only a bounded temporary PCM file, and deletes that
exact temporary file after each request. Original audio/video sources are
opened read-only and checked before and after processing.
