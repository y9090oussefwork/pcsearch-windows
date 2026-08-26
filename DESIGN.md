---
name: PCSearch
description: A focused native Windows instrument for fast, truthful local file search.
colors:
  accent: "#2F6FED"
  canvas: "#F3F5F7"
  surface: "#FFFFFF"
  ink: "#17212B"
  muted: "#5E6B78"
  line: "#D9E0E7"
  accent-soft: "#EAF0FF"
  hover: "#F2F5F9"
  file-badge: "#EEF2F6"
  status-ready: "#2B8A5A"
  status-busy: "#2F6FED"
  status-error: "#C23B3B"
  status-idle: "#7A8794"
typography:
  title:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "19px"
    fontWeight: 600
  search:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "21px"
    fontWeight: 400
  body:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "14px"
    fontWeight: 400
  label:
    fontFamily: "Segoe UI Variable Text, Segoe UI"
    fontSize: "12px"
    fontWeight: 400
rounded:
  row: "7px"
  control: "8px"
  surface: "10px"
spacing:
  compact: "8px"
  control: "14px"
  section: "28px"
components:
  action-button:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    rounded: "{rounded.control}"
    padding: "8px 14px"
    height: "36px"
  search-field:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    rounded: "{rounded.surface}"
    padding: "15px 16px"
  result-row:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.ink}"
    rounded: "{rounded.row}"
    padding: "9px 12px"
---

# Design System: PCSearch

## Overview

**Creative North Star: "The Local Index Instrument"**

PCSearch behaves like a precise Windows utility whose state is always readable. The interface is quiet, daylight-oriented, and dense enough for repeated keyboard use. Identity lives in exact alignment, the blue focus/action signal, and the live index state rather than decoration.

The system rejects dashboard theater. Search is the dominant control; folder scope, watcher health, results, and recovery sit in one direct reading order.

Phase 4 extends this instrument with fully local OCR without disturbing the established Phase 3 hierarchy. Phase 5 expands the search field to related ideas, and Phase 8 extends the same plain-language field to what appears in images. Version 1.1 adds explicit image-as-query actions and one separate face-privacy rail. Version 1.3 gives resumable indexing a visible progress surface and adds one explicit index-location inventory for folders and whole partitions. OCR, Visual, Media, and Faces remain quiet reversible controls; none adds an AI dashboard, thumbnail grid, badge language, or second result mode. Literal rows retain authority, semantic/image/possible-face matches reuse the established filename/path/snippet row, and a model failure preserves already-rendered results. Native WPF automation verifies both English LTR and Arabic RTL flows at the 1080×720 default window; the 760×520 minimum remains usable.

**Key Characteristics:**

- Native Windows typography and familiar keyboard behavior.
- Cool neutral surfaces with one precise blue signal.
- Thin structural dividers, flat surfaces, and compact file rows.
- Explicit focus, error, empty, indexing, and High Contrast states.
- A quiet, reversible local OCR control with live, accessible queue feedback.
- A quiet, reversible local visual-search control with independent truthful queue feedback.
- A separate face-privacy rail with explicit enablement, approximate wording, and a dedicated People/settings window.
- One bilingual index-location ledger with availability, indexed counts, staged changes, and an explicit original-file safety boundary.

## Colors

The palette uses cool daylight neutrals so the accent can communicate focus and selection without competing color. Small semantic status signals are the only exception.

### Primary

- **Index Blue:** The only chromatic accent outside semantic status; use it for focus rings, active geometry, selection emphasis, and busy state.

### Secondary

- **Ready Green:** A compact status-dot signal for an up-to-date, watched index.
- **Error Red:** A compact status-dot signal for a failed or stale index that needs action.
- **Busy Blue:** Reuses Index Blue for indexing, recovery, and reconciliation in progress.

### Neutral

- **Workspace Canvas:** The outer application field behind the search and result surfaces.
- **Search Surface:** The primary control and result-stream background.
- **Index Ink:** Primary names, headings, and actionable copy.
- **Path Gray:** Secondary paths, metadata, help text, and quiet status copy.
- **Structural Line:** One-pixel separators and resting control outlines.
- **Idle Gray:** The status-dot signal for neutral, offline, cancelled, or not-yet-active states.

**The Signal Rarity Rule.** Blue communicates focus or active/busy state; green and red are confined to status. None are ambient decoration.

**The Redundant Status Rule.** Status color is supplementary: adjacent copy must name the state, and High Contrast must map every tone to a semantic `SystemColors` brush.

**The System Override Rule.** When Windows High Contrast is enabled, semantic brushes switch to `SystemColors`; hard-coded state colors are not allowed.

## Typography

**Display Font:** Segoe UI Variable Text (with Segoe UI fallback)  
**Body Font:** Segoe UI Variable Text (with Segoe UI fallback)

**Character:** Workmanlike and native. Weight and scale establish hierarchy; tracking tricks and technical-costume monospace are absent.

### Hierarchy

- **Search** (400, 21px): The largest type on the screen because live query entry is the primary task.
- **Product Title** (600, 19px): Compact identity in the command rail.
- **Result Title** (600, 14px): Scannable filenames in dense rows.
- **Body** (400, 14px): Standard control and empty-state content.
- **Label** (400, 11–12px): Paths, dates, sizes, counts, shortcuts, and status.

**The Filename First Rule.** Filename weight leads; path, date, and size remain visibly secondary.

## Layout

The window uses a six-row vertical instrument layout: 72px identity/language rail, divider, one compact search/index/tools region, flexible result stream, a 38px face-privacy rail, and a 38px utility footer. Outer horizontal margins are 28px. Search remains dominant; a soft-blue index strip directly below it owns current location scope, real progress, pause/resume, and the single **Manage index** entry. Results use recycling virtualization and a single aligned row grid for kind, identity/path/snippet, modified date, and size. A content snippet adds a third identity line only when present; metadata-only results collapse it completely. Long identity text trims within its flexible column instead of creating horizontal scroll or shifting the date and size columns.

Minimum window size is 760×520. At that bound, the flexible result stream remains usable, the keyboard shortcut legend trims first, and the right-aligned OCR/offline cluster stays readable without changing the Phase 3 hierarchy. OCR status text is capped at 176px and trims with an ellipsis so filenames or error states cannot displace the footer. Dense metadata columns remain subordinate to the flexible filename/path column. Search keeps focus during typing; Down Arrow transfers focus into results without changing the query.

## Elevation & Depth

The system is flat by default and uses no shadows. Depth comes from a canvas/surface tonal change, one-pixel outlines, hover fill, selection fill, and a one-pixel accent focus outline.

**The Flat Instrument Rule.** Do not add decorative shadows or glass; state changes must carry the hierarchy.

## Shapes

Corners are gently curved and compact: result rows use 7px, buttons 8px, and primary search/result surfaces 10px. Focusable surfaces reserve their one-pixel border at rest and change its brush on focus; focus must never change border thickness or move nearby content. Pills are not part of the current language.

**The Stable Focus Geometry Rule.** Preallocate focus outlines in the resting layout, using a transparent row border where needed, so keyboard focus changes color rather than size.

## Components

### Buttons

- **Shape:** Compact rounded rectangle (8px) with 36px command-rail height.
- **Default:** Search Surface background, Index Ink text, and a one-pixel Structural Line.
- **Hover / Focus:** Semantic hover fill and border; keyboard focus uses Index Blue and maps to system highlight in High Contrast.

### Inputs / Fields

- **Style:** Full-width white search surface, 10px corners, leading authored search geometry, and a quiet shortcut label.
- **Focus:** One-pixel blue outline around the complete field, not the borderless inner text box; the outline replaces the resting border color without changing geometry.
- **Behavior:** Search-as-you-type covers file names, paths, indexed document text, related ideas, and what appears in images while preserving input focus; Enter opens, Ctrl+Enter reveals in folder, and Down Arrow enters results. The accessibility name and tooltip use this same plain-language scope.

### Result Stream

- **Rows:** 7px corners with 12px horizontal and 9px vertical padding.
- **Identity:** Compact extension badge, weighted filename, full path, then an optional one-line content snippet.
- **Match emphasis:** Snippets use the same quiet label scale and Path Gray as paths; matched terms switch to semibold Index Ink so emphasis remains legible without relying on color alone.
- **Semantic passages:** Meaning-based results reuse the optional snippet line without a novelty badge. Literal/FTS rows stay first; semantic rows append only when relevant, and failure of the local model never clears already-rendered results.
- **Visual matches:** Image-description results reuse the same row and show the plain snippet **Visual match** only when no stronger literal/text row already owns that file. OCR snippets remain a separate signal; no thumbnail or decorative confidence meter is introduced.
- **State:** Tonal hover; soft-blue selection; focused rows reveal the preallocated accent outline without changing row size.

### Smart Collections

- One native combo box shares the quiet scope line beneath search. It lists All files plus the standard virtual collections and their current indexed counts; Duplicates also shows reclaimable storage.
- A collection is a view, never an action. Selection filters the existing result stream and preserves its keyboard, open, reveal-in-folder, virtualization, offline, and empty-state behavior.
- Large directory rows label their size as index-derived. Duplicate rows state physical-copy count and reclaimable bytes; no delete, cleanup, move, warning badge, or destructive affordance appears.
- Collection and folder-rollup work runs away from the WPF dispatcher. Exact duplicate groups arrive progressively as the background worker proves them with full SHA-256.

**The Virtual View Rule.** Collections may change what the stream shows, but they never change where a file lives.

**The Proof Before Savings Rule.** Reclaimable bytes appear only after full cryptographic equality and physical-identity de-duplication; a quick fingerprint is never shown as proof.

### Index Location Management

- **Manage index** opens one 860×560 bilingual inventory window; add/remove controls do not appear as scattered folder pickers elsewhere in the shell.
- Each row names the folder or partition, keeps its Windows path left-to-right, states Available or Offline in text plus a status dot, and shows its current indexed-item count.
- Additions and removals remain staged until the single blue **Apply changes** action. Parent/child overlaps are refused so the same subtree cannot be indexed twice.
- While initial indexing or journal verification is active, the inventory remains viewable but all mutation controls are disabled and nearby copy explains when editing becomes available.
- Removing a location deletes only local searchable and derived index data. A confirmation repeats that the original files are never changed or deleted.
- The data layer commits the complete selected-location set before scanning begins. Closing, pausing, or losing power during the first location cannot forget later selected locations.

**The Configuration Before Work Rule.** Persist the complete folder/partition set atomically before the first scan; progress may be interrupted, user intent may not.

**The Source Files Are Out of Bounds Rule.** Index management can delete index records and rebuild derived search structures, but it never deletes, moves, renames, or writes to a selected source file.

### Smart Organizer

- A compact **Organize…** button sits beside the collection selector as a secondary action. It opens a separate native window so search remains the primary instrument and no cleanup dashboard enters the main flow.
- The window shows one linear sequence: Analyze → Suggestions → Dry Run & Preview → Choose & Apply. A five-column virtualized table compares use, file, context, proposed destination, and dry-check state.
- Checkboxes remain disabled until the read-only Dry Run verifies identity and collisions. The blue Apply action remains disabled until at least one verified row is selected and always opens a separate confirmation dialog.
- Status copy explicitly distinguishes read-only analysis, verification, approved movement, logged completion, partial safety isolation, and verified undo. It never exposes SHA, SQLite, worker, or exception language to the user.
- Undo is visible but subordinate. Its confirmation explains that changed destinations and occupied original paths remain untouched. No delete or cleanup action exists.
- The window keeps flat surfaces, thin dividers, native DataGrid virtualization, semantic dynamic brushes, High Contrast mappings, keyboard focus, and an 820×560 minimum layout.

**The Preview Is the Contract Rule.** Apply may move only selected rows whose exact source and destination appeared in the current successful Dry Run.

**The Empty Path Rule.** Neither Apply nor Undo may overwrite; a newly occupied path cancels that item and leaves both current files untouched.

**The Context Before Category Rule.** Shared project/context cues may earn a suggestion; a matching extension never does by itself.

### Status and Empty States

- Status names indexing or watcher state in adjacent copy; its 8px dot uses idle, ready, busy, or error tone only as a redundant signal.
- Status and result count are separate polite live regions. Coalesce rapid updates for 500ms and suppress blank, repeated, or superseded announcements.
- Result count is blank before a query and grammatically correct afterward.
- No-root, indexing, no-match, and error states use distinct copy; errors clear stale results and provide Retry indexing.

### Local OCR Control

- A compact native checkbox labeled **OCR** enables or disables local Arabic/English OCR; its automation name is **Enable local OCR**, and its tooltip explains that images and scanned PDFs are read locally.
- Adjacent queue copy reports the real state: off, reading (including the current filename when available), paused while searching, retrying after an error, ready, or ready with the completed-this-session count.
- The status is a polite live region. Its visible line is capped at 176px and uses character ellipsis, while the full current value remains available through the tooltip and accessibility name.
- Thin dividers separate the control, queue state, and **Offline by design** assurance; the group remains visually subordinate to the search and result stream.

**The Truthful OCR Queue Rule.** Never imply that OCR is ready while it is disabled, processing, paused, or retrying; show completed work as a session count only when the queue returns to ready.

**The Quiet Footer Rule.** OCR may extend the utility footer, but it must not become a settings panel, badge row, progress dashboard, or second status rail.

### Local Visual Search Control

- A compact native checkbox labeled **Visual** reversibly enables local image-description search; its automation name is **Enable local visual search**, and its tooltip says images are analyzed locally.
- Adjacent copy truthfully reports off, indexing, paused while searching, retrying, or ready. It remains visually equal to OCR—not a primary mode, card, or navigation destination.
- Disabling the control stops model workers promptly without deleting the persistent image index, so re-enable is cheap and user intent is reversible.

**The Separate Signals Rule.** OCR describes text read from pixels; Visual describes the pictured scene. The UI must never imply one is evidence for the other.

**The Invisible AI Rule.** Local text and visual semantic search expand what the primary field can find; they must not create an AI dashboard, decorative badge, thumbnail mode, or failure state that displaces exact results.

### Image-as-Query Actions

- **Search by image…** sits on the quiet scope/action line as a secondary 32px action. Choose, drop, and paste use the same command and keep processing-local copy in the tooltip.
- **Find similar images** and **Find this person** live in the result context menu so an indexed image remains a normal result until the user explicitly asks for a derived comparison.
- Similar-image results reuse the existing result stream; the selected source image is omitted and no decorative similarity gauge is shown.

**The Explicit Query Rule.** An external or indexed image becomes a query only through a deliberate choose, drop, paste, or context-menu action; background visual indexing never changes the user's active query.

### Local Face Search and People

- A separate 32px rail below results states that face matching is approximate, local, and folder-limited before it presents the **Faces** toggle, truthful live status, and **People…** action.
- **Find person…** is disabled until the selected-folder scope is operational. A multi-face reference opens a separate chooser with the real image, authored bounding-box overlay, confidence copy, and one explicit **Search this face** action.
- The 920×640 People window keeps the editable person table primary and puts scope, threshold, exclusions, and rebuild in a narrow settings column. Clear names and delete face data are separate secondary actions; **Save changes** is the only primary blue action.
- Copy consistently says **possible matches**, **similar faces**, **approximate**, and **verify**. No confidence is presented as identity and no names are inferred.

**The Consent Before Faces Rule.** Face work stays effectively off until the user enables a selected folder; the main search instrument must never imply that personal images were clustered automatically.

**The Approximation Is Visible Rule.** Every face-query or clustering surface carries plain-language uncertainty close to the action or result; threshold controls may tune results but never turn similarity into an identity claim.

**The Local Label Rule.** People names are optional user-entered labels. Their controls must always stay near clear-label and delete-derived-data exits.

## Do's and Don'ts

### Do:

- **Do** keep search, folder scope, watcher state, and results visible in one reading order.
- **Do** use semantic dynamic resources for every interactive state and preserve High Contrast behavior.
- **Do** show a visible keyboard focus ring and keep native button Enter semantics.
- **Do** keep focus geometry stable by changing a reserved border's brush rather than its thickness.
- **Do** collapse absent snippets and emphasize content matches with weight plus text contrast.
- **Do** prefer thin dividers and tonal state fills over shadows.
- **Do** keep the local OCR toggle reversible and pair it with truthful, accessible queue copy.
- **Do** cap OCR status at 176px, preserve its full tooltip and accessibility name, and verify the footer at 760×520.
- **Do** describe semantic search as “related ideas” and keep literal results authoritative and immediately usable.
- **Do** describe visual scope as “what appears in images,” keep Visual reversible, and keep OCR and visual matches visibly separate.
- **Do** keep image-as-query secondary, reuse the result stream, and omit the source image from its own similar-image results.
- **Do** keep face enablement, approximate wording, folder scope, threshold, exclusions, and deletion controls visible and understandable without model terminology.
- **Do** keep collections in one compact selector and use plain names, indexed counts, and truthful duplicate savings.
- **Do** state that duplicate files are never deleted automatically.
- **Do** keep Organizer in a separate linear preview window and disable selection until the dry check passes.
- **Do** repeat source/destination validation immediately before Apply and Undo and describe partial safety isolation plainly.
- **Do** keep indexed locations, availability, counts, and add/remove actions together in one inventory with one explicit Apply.
- **Do** keep the location inventory readable during indexing while disabling mutations until metadata work is safely stopped.

### Don't:

- **Don't** turn file categories or status metrics into a dashboard of decorative cards.
- **Don't** expose raw exception text or leave stale results visible during an error.
- **Don't** communicate ready, busy, error, or idle state by dot color alone.
- **Don't** announce every intermediate status or result-count update during rapid search/index changes.
- **Don't** use blue as background decoration; reserve it for focus, selection, and active/busy state.
- **Don't** add motion, thumbnails, or chrome that delays the result stream.
- **Don't** let OCR status, filenames, errors, or completed counts crowd out the keyboard shortcut legend or offline assurance.
- **Don't** move OCR ahead of search, index health, or results in the visual hierarchy.
- **Don't** expose model names, embeddings, vector indexes, or AI-worker failures in the main search flow.
- **Don't** add thumbnails, similarity meters, or a separate AI results tab for visual matches.
- **Don't** imply that a possible face match proves identity, infer names or attributes, or hide face-data deletion behind general settings.
- **Don't** turn collections into cards, a storage dashboard, or a second navigation shell.
- **Don't** label same-size or quick-fingerprint candidates as exact duplicates before full SHA-256 completes.
- **Don't** auto-apply, overwrite, delete, or silently expand Organizer beyond the exact selected-root preview.
- **Don't** suggest reorganizing system, application, repository, package/cache, game, linked, hidden, or unknown executable content.
- **Don't** hide indexed roots behind a one-way folder picker or let parent and child roots overlap.
- **Don't** imply that removing a location removes or changes the user's original files.
