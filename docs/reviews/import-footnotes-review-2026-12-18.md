# Code Review Report - Carry footnotes and endnotes through chapter import

## Scope reviewed
- Plans: none. The change predates any plan; intent read from the commit messages and the body of `LionTales/Pagedraft.Api#78`.
- Pending files: 5 modified, 0 untracked, committed on `api-import-footnotes` (ahead of `origin/master` @ 5bebb90 by `ad2898f`, `c8fe0a7`): `DocumentController.cs`, `DocxParserService.cs`, `RawChapterSegment.cs`, `SfdtConversionService.cs`, `SfdtRoundTripAndSceneSplitTests.cs`. 147 insertions, 8 deletions. No client change.
- Feature purpose: a manuscript whose chapters hold footnote or endnote references failed import, because the per-chapter package handed to Syncfusion had no notes part. The parser now passes the source's notes parts to every segment and the conversion adds them to each package.
- Lenses: `crud-billing-concurrency` and `be-heuristic-classifier` matched by the `Services/**` glob and were read: loaded, not applicable: `crud-billing-concurrency` (no billing, persistence or concurrency surface in this diff), `be-heuristic-classifier` (no classifier or threshold is added). Skipped: `ai-llm` (force row matched no changed path), `android-compose`, `build-release-packaging`, `catalog-config`, `fe-optimistic-async`, `fe-rendered-output`, `tooling-cli`. Overlay lenses: `Pagedraft.Api-repo` items 3 (two document paths) and 9 (render-driven acceptance) apply; the rest do not touch this surface.
- Knowledge: areas `docx`, `pdf-epub`, `billing`. Notes opened: L-0023, L-0038, L-0054, L-0088. Listed by INDEX line: the `review` checklist (L-0001, L-0002, L-0006, L-0011, L-0035, L-0036, L-0042, L-0127, L-0128, L-0132, L-0134 among them). Inbox candidates listed: 5; opened by title: `2026-10-26-rebuild-from-buckets-must-not-drop-unclassified` (bears on P2-1).
- Instrument: a throwaway xUnit probe (deleted after use) built multi-chapter sources with footnotes, an endnote, and a footnote holding an image, then read the preview text, the stored text (`GetTextFromSfdt`), the decompressed SFDT, the chapter export and the book assembly. Results are quoted below as OBSERVED.
- Hebrew-script lines: 0

## P0 - Bugs that ship broken behavior

None.

## P1 - Code-quality issues

1. **A note's text is glued into the chapter's plain text at its reference, and the client's text does not have it** ([SfdtConversionService.cs:124](../../Pagedraft.Api/Services/SfdtConversionService.cs#L124), [SfdtConversionService.cs:199](../../Pagedraft.Api/Services/SfdtConversionService.cs#L199))
   OBSERVED: DocIO `GetText()` emits a footnote's or an endnote's text inline, immediately after the word that carries the reference and with no separator, followed by a paragraph break, so one sentence of the body becomes "word" + "first word of the note" fused into one token, the rest of the note, a line break, then the rest of the sentence. Both server text paths call it: the preview text and word count (line 124) and `GetTextFromSfdt` (line 199), which writes `Chapter.ContentText` and `WordCount` at import confirm and on every editor save ([ChapterService.cs:260](../../Pagedraft.Api/Services/ChapterService.cs#L260)). OBSERVED in the decompressed SFDT: a note is an inline object carrying its own blocks and no `tlp` text, and the client's text walk reads only `text`/`tlp` ([sfdt-text.ts:22](../../../pagedraft-client/src/app/core/utils/sfdt-text.ts#L22)), so the client's text of the same chapter has no note text at all. From the first note on, the server's offsets and the client's text disagree. INFERRED consequences: a suggestion whose original spans the fused token can never anchor in the editor ([suggestion-anchor.service.ts:29](../../../pagedraft-client/src/app/core/services/suggestion-anchor.service.ts#L29) falls back to a text search that finds nothing, and the card goes stale); proofread receives a fused non-word and a mid-sentence break, the shape the workspace already measured as a cause of over-correction; every analysis that reads `ContentText` (16 service files) reads note text as body prose; word counts include notes. Before this PR the state was unreachable at import (a chapter with notes failed), and reachable only for a note an author inserted in the editor, so the PR is what makes it common.

## P2 - Design / structural concerns

1. **Auto scene split drops a chapter's notes** ([SceneService.cs:146](../../Pagedraft.Api/Services/SceneService.cs#L146), [SceneService.cs:159](../../Pagedraft.Api/Services/SceneService.cs#L159))
   INFERRED from the code and the probe: the split rebuilds every scene from `ContentText` through `CreateMinimalSfdtFromText`. With P1-1 as it is, the note text lands in the scene's body as ordinary prose, fused to the word before it; with P1-1 fixed, the notes vanish. Either way the split loses every note of the chapter, and nothing tells the author. A rebuild that keeps only what it classified drops the rest (inbox candidate `rebuild-from-buckets-must-not-drop-unclassified`). Newly reachable through this PR for imported chapters.
2. **Half of the feature has no test** ([SfdtRoundTripAndSceneSplitTests.cs:237](../../Pagedraft.Api.Tests/SfdtRoundTripAndSceneSplitTests.cs#L237))
   The PR carries endnotes as well as footnotes ([SfdtConversionService.cs:171](../../Pagedraft.Api/Services/SfdtConversionService.cs#L171)), and the probe OBSERVED an endnote surviving into the export, but no test imports an endnote, so removing the endnote half of the change keeps the suite green.

## P3 - Nit / polish

1. **The comment's claim that a chapter keeps only its own notes is unpinned** ([SfdtConversionService.cs:163](../../Pagedraft.Api/Services/SfdtConversionService.cs#L163))
   OBSERVED true: in a two-chapter source each chapter's export held only the note it references, renumbered from 1, and the book assembly mapped each reference to the right note. No test holds it, so the sentence is an asserted invariant (L-0038) rather than a pinned one.
2. **Every chapter clones and walks the whole notes part** ([DocxParserService.cs:23](../../Pagedraft.Api/Services/DocxParserService.cs#L23), [SfdtConversionService.cs:165](../../Pagedraft.Api/Services/SfdtConversionService.cs#L165))
   The work per import grows with chapters times notes (one full clone and one font-name walk of every note per chapter, then a DocIO parse of all of them). Not measured; a book of 60 chapters and several hundred notes is a realistic size.
3. **The notes parameters are optional** ([SfdtConversionService.cs:33](../../Pagedraft.Api/Services/SfdtConversionService.cs#L33))
   A future caller that passes reference-bearing body elements and omits the notes compiles and fails at runtime with the generic "could not be parsed" message. Today the controller is the only production caller, and the doc comment states the rule.

## Cross-stack contract check
| Aspect | Backend | Frontend | OK? |
|---|---|---|---|
| Import preview DTO (`ImportPreviewChapterDto`) | unchanged | unchanged | ✓ |
| Confirm request (`ImportConfirmationRequest`) | unchanged; confirm reuses the preview's SFDT | unchanged | ✓ |
| Chapter plain text: server `ContentText` vs client text of the same SFDT | includes note text inline, fused | excludes note text | ⚠ P1-1 |
| Word count shown for a chapter | counts note words | n/a (server value) | ⚠ P1-1 |

## Shared-set enrollment
| New member | Set it joined | Passes over that set | Enrolled? |
|---|---|---|---|
| Footnotes and endnotes parts | content of the per-chapter package (`BuildMinimalDocx`) | pseudo bidi font-name strip | ✓ applied to both parts |
| same | same | relationship targets of links and images | ⚠ not carried, as for the body; answered on the PR, deferred to the import-fidelity work |
| same | text extraction (`GetText` at lines 124 and 199) | plain text and word count | ⚠ P1-1 |
| same | export (`ConvertSfdtToDocx`, `ExportBidiFontNormalizer`) | font and locale walk | ✓ the walker already enters `WFootnote` text bodies |
| same | book assembly (`BookAssemblyService.AssembleDocx`) | reference to note mapping across chapters | ✓ OBSERVED correct |
| same | auto scene split (`SceneService.SplitScenesFromChapterAsync`) | rebuild from text | ⚠ P2-1 |
| same | proofread annotation (`ProofreadDocxAnnotator`) | anchoring into body paragraph text | ✓ a reference run carries no text; follows P1-1 for suggestion anchoring |

## CI-only exposure
| New test class or committed CI input | What differs on the CI host | Driven through it locally? | Verdict |
|---|---|---|---|
| Two new facts in `SfdtRoundTripAndSceneSplitTests` | nothing render-dependent: they read OpenXml text and element counts, no font family is resolved | yes, and `Backend tests` passed on CI for `ad2898f` and `c8fe0a7` | ✓ |

## Plan deviations / outstanding manual work
- No plan exists for this change; the review is plan-less (lower fidelity on intent).
- RULE 0 is not done: no real manuscript with footnotes has been imported, opened in the editor and proofread.
- Stored chapters that already hold an editor-inserted note keep the fused text until their next save once P1-1 is fixed.

## Recommended fix order
**Must-fix (P0):** none.
**Should-fix (P1):** P1-1, one helper for both text paths.
**Worth scheduling (P2):** P2-2 (tests, cheap), P2-1 (investigate, then an owner decision on the split's behavior).
**Nit (P3):** P3-1 (a test), P3-2 (measure first), P3-3 (confirm the caller set).
