# Feature guide

This page explains what each search and indexing capability does, when it runs,
and what it stores locally.

## Search modes

| Mode | What it finds | Default |
| --- | --- | --- |
| Filename and path | Names, folders, extensions, and literal path text | On |
| Full text | Text in supported documents and source/config files | On when content indexing is available |
| OCR | Text visible in images and scanned PDFs, Arabic and English | On, bounded worker |
| Semantic text | Related meaning across Arabic and English wording | Optional |
| Visual/image query | Similar indexed images or an image described by text | Optional |
| Face/People | Approximate matches for enabled folders | Off until explicitly enabled |
| Media transcript | Spoken words in supported audio/video streams with timestamps | Off by default |
| Duplicates | Exact duplicate candidates and reclaimable bytes | On-demand |
| Organizer | Safe suggestions for loose files, with dry run/apply/undo | On-demand |

Advanced workers are isolated, cancellable, rate-bounded, and run as the signed-
in user. A slow or unavailable worker does not hide authoritative filename/path
results.

## Index lifecycle

1. Choose one or more non-overlapping folders or partitions.
2. PCSearch commits the complete root set before scanning begins.
3. Metadata is indexed first, so basic search becomes useful early.
4. Optional workers add content, OCR, semantic, visual, face, or media data.
5. SQLite checkpoints and the NTFS journal/FileSystemWatcher keep changes in
   sync after restart.

The index can be paused and resumed. If the process or power stops unexpectedly,
the next start verifies the checkpoint and continues safely; it does not delete
or rewrite source files. Removing a location atomically removes its local index
records and derived data only.

## Resource behavior

The UI remains responsive while indexing. Background workers use below-normal
priority, bounded queues, cancellation, timeouts, and idle exit. Optional model
workers are not retained after their idle timeout. Actual speed and database
size depend on file count, file types, storage, and enabled features.

## Safety boundaries

- No normal-use network requests or cloud upload.
- Original files are opened read-only by index workers.
- Face results are approximate and are not identity verification.
- Organizer never deletes or overwrites files and requires explicit Apply.
- Reparse points are recorded as entries but are not traversed.
- A LocalSystem service is limited to authenticated, read-only NTFS journal
  operations; all content and model processing remains unprivileged.
