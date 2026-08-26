# Local face search privacy and safety

Face search is optional and disabled until the user enables **Faces** for the
currently selected indexed folder. The default scope is selected folders, not
the whole machine. Include/exclude paths are persisted locally, and disabling
the feature stops the isolated worker without deleting existing derived data.

The worker reads local image bytes, detects every supported face, aligns it, and
stores only a 256-number comparison vector plus a normalized bounding box and
confidence. It does not infer identity, age, gender, emotion, ethnicity, or any
other sensitive attribute. No cloud call, telemetry, training, or runtime model
download exists.

Search output is deliberately labeled **Possible face matches** and asks the
user to verify visually. A photo containing multiple faces opens an explicit
face chooser. Results are grouped by source image so one photo cannot dominate
the list.

The People window clusters possible repeated faces locally. Labels are entered
by the user and are never inferred. It provides separate confirmed actions to:

- clear every user-entered person label while retaining derived matches;
- turn Face Search off and delete all face embeddings, clusters, and labels
  while leaving original photos untouched; and
- rebuild groups from the current local face index.

Corrupt and adversarial images are bounded by file size and decode dimensions,
processed in a low-priority ordinary-user worker, and isolated from the NTFS
journal service. The worker refuses LocalSystem, verifies both model hashes,
uses a request timeout, limits native threads, and exits after its idle timeout.
