# Offline face-model manifest

PCSearch ships these models as ordinary local files inside `FaceWorker`. The
worker verifies the SHA-256 values below before inference and never downloads a
model at runtime.

## YuNet face detector

- File: `yunet/face_detection_yunet_2023mar.onnx`
- SHA-256: `8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4`
- Size: 232,589 bytes
- Upstream: OpenCV Zoo `face_detection_yunet`, model repository revision
  `3cc26e7f1014a5ee5d74a42acee58bafc9d0a310`
- License: MIT, Copyright (c) 2020 Shiqi Yu
- Purpose: local face boxes, confidence, and five landmarks. PCSearch accepts
  detections at confidence 0.85 or higher and supports multiple faces per image.

## Intel face-reidentification-retail-0095

- File: `face-reidentification-retail-0095/face-reidentification-retail-0095.onnx`
- SHA-256: `FD81418F780D45D7AF042C9DE400CC49EE0225D277CD4604AC5593C2FEFEA5BE`
- Size: 2,433,687 bytes
- Upstream: Intel Open Model Zoo revision
  `4d4266fbbb7eb5ab80944c2800d7f304868d573d`
- License: Apache License 2.0
- Input/output: BGR NCHW `[1,3,128,128]` to a normalized 256-dimensional
  embedding. PCSearch aligns the detector landmarks before inference.

The shipped ONNX file is a deterministic conversion of the official Open Model
Zoo 2023.0 FP16 IR assets:

| Source | Size | SHA-384 | SHA-256 |
| --- | ---: | --- | --- |
| `face-reidentification-retail-0095.xml` | 350,427 | `689fb39e94bbd0d22cfeeb9292d0b91ac753424a7ee2c0555070e4038a00bfcaad473b47303012b9a393027dbad0dbce` | `CE53D2C9C08C0BD1C1660FB8A5B6D0E3E4EC19EB92F1036D2D83A85E83082DCE` |
| `face-reidentification-retail-0095.bin` | 2,213,628 | `6d51703e854509dafdab9dfc6b932136d301d95be6d52c9c23b5a4f5de1ffec80e8d38b87e0e9556ad36f0dded1588ed` | `241229CA3D206321868D46CE74A3C0B06C49CEA58DB7DC70B2E842FF287545D1` |

Development-only conversion environment: CPython 3.13, `openvino2onnx==1.1.0`,
and `onnx==1.17.0`. No Python runtime is shipped. The exact command was:

```text
openvino2onnx face-reidentification-retail-0095.xml face-reidentification-retail-0095.onnx --no-passes --infer-shapes
```

The resulting graph passed the ONNX checker. Converting the official IR is a
format transformation; PCSearch does not retrain or alter the model weights.

## Acceptance fixtures

`test-data/face-fixtures` contains three fictional, AI-generated images created
specifically for this repository: two authorized views of the same fictional
person and one fictional three-person group. They contain no real user photos.
Their hashes are asserted in the face-worker acceptance tests.
