# FAQ and troubleshooting

## Does PCSearch upload my files?

No. Normal application use makes no network requests. Selected files are read
locally, and metadata or derived text/vectors are stored under the current
Windows account. Review [PRIVACY.md](../PRIVACY.md) before sharing a database or
log because both can contain file paths.

## Does search use temporary files or only the database?

Interactive search uses the durable local SQLite/vector indexes. Temporary files
are bounded worker intermediates, such as the local audio stream used during an
enabled media transcription job; they are not the authoritative search source
and are removed after the job. A missing derived vector index can be rebuilt from
SQLite.

## How do I know indexing is finished?

The index strip changes from scanning/recovery progress to **Up to date** and
shows the indexed item count. Advanced analysis may continue quietly after basic
metadata indexing, so OCR, semantic, visual, face, or media status can finish at
different times. Search remains usable during that work.

## Can I pause and continue later?

Yes. PCSearch checkpoints completed work and persists the complete selected
location set before scanning. Pause stops admission of new background work; the
next run resumes from durable state. After a crash or power loss, PCSearch
validates the checkpoint and replays filesystem changes instead of blindly
starting from zero.

## Why can the index become large?

Filename/path metadata is small relative to extracted content and AI-derived
data. OCR text, document text, semantic chunks, image/face vectors, media
transcripts, and SQLite WAL activity increase storage. Disable features you do
not need and index only intentional locations. Removing a location cleans its
searchable and derived records; SQLite may reuse freed pages before its physical
file immediately becomes smaller.

## Why does the first index use CPU and disk heavily?

PCSearch must enumerate files and may read supported content once. OCR, semantic,
visual, face, media, and duplicate workers add heavier CPU/read work. Workers use
bounded queues, below-normal priority, cancellation, and idle exit, but a very
large collection can still be demanding. Start with a smaller folder and enable
advanced features gradually.

## Can I search by describing an image?

Yes, when Visual search is enabled and the image has completed visual indexing.
You can type an Arabic or English description, choose/drop/paste an image, or use
**Find similar images** on an indexed result. Visual matching is approximate and
does not depend on OCR text or the filename.

## What happens when I remove an indexed location?

PCSearch removes that location's local search and derived records and rebuilds
affected vector indexes. It never deletes or changes the original folder or
files. Overlapping parent/child roots are rejected to keep ownership clear.

## Windows warns that the publisher is unknown

The current Beta installer is not Authenticode-signed. Download only from the
official GitHub release and verify its SHA-256 checksum. Production-ready status
is blocked on signing and clean-machine release validation.

## Build says a model is missing or invalid

Install Git LFS, run `git lfs pull`, and retry. Publish verifies each required
model against its manifest hash and intentionally fails if an object is a pointer,
missing, or modified.
