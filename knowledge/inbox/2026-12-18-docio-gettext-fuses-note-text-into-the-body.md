---
id: TBD
title: "DocIO GetText() fuses footnote and endnote text into the body at the reference"
type: lesson
status: candidate
severity: medium
applies_to: [dotnet, angular]
areas: [docx]
origin:
  repo: Pagedraft.Api
  ref: "feature-review of Pagedraft.Api #78 (carry footnotes and endnotes through chapter import), report docs/reviews/import-footnotes-review-2026-12-18.md"
  date: 2026-12-18
last_confirmed: 2026-12-18
confirmed_in: []
related: [L-0011, L-0023]
---
- **Incident.** PageDraft #78 made chapters with footnotes importable. A probe of the result showed that
  Syncfusion DocIO `WordDocument.GetText()` writes each note's text inline, immediately after the word
  that carries the reference, with no separator, then a paragraph break, then the rest of the sentence:
  the body word and the note's first word become one token. Both server text paths used `GetText()` (the
  import preview and the stored chapter text written on every save), while the client's text walk of the
  same SFDT reads only each inline's `text`/`tlp`, and a note inline (`fnt` with its own `b` blocks) has
  none. So from the first note on, server offsets and client text disagree, a suggestion over the fused
  token cannot anchor, and every analysis reads note text as body prose. Endnotes behave the same way.
- **Rule.** Text that must line up with the editor's text (offsets, anchors, diffs, word counts) is never
  taken from a bare `GetText()` on a document that can hold notes: remove the `WFootnote` items (footnotes
  and endnotes alike) first, in one helper that every text path calls. Check the other DocIO text sources
  the same way (comments, text boxes) before trusting them. A change that makes notes reachable for the
  first time (an import that used to fail on them) makes this reachable everywhere at once.
