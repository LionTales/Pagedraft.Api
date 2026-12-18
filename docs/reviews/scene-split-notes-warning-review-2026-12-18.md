# Code Review Report - Scene split warns before it drops notes

## Scope reviewed
- Plans: none (plan-less review, lower fidelity). Background read: the archived `import-footnotes-fixes-2026-12-18.plan.md`, todo `be-c02-scene-split-notes` and its Investigation findings (options a/b/c; the owner chose c, warn then allow).
- Pending files: 8 modified + 1 untracked across 2 repos, nothing committed on either branch since `origin/master`.
  - `Pagedraft.Api-repo` (`api-scene-split-notes-warning` @ 18d8be0): `Controllers/ScenesController.cs`, `Models/Dtos/BookDto.cs`, `Services/SceneService.cs`, `Services/SfdtConversionService.cs` (+65/-3), new `Pagedraft.Api.Tests/SceneSplitNotesWarningTests.cs` (167 lines).
  - `pagedraft-client` (`scene-split-notes-warning` @ 325c213): `core/models/book.ts`, `core/services/scene.service.ts`, `features/editor/editor-page.component.ts`, `features/editor/editor-page.component.spec.ts` (+136/-8).
  - Docs outside git (read, not diffed): `src/docs/PAGEDRAFT_DESIGN.md` paragraph "A split asks before it drops notes", `src/docs/HEBREW_NATIVE_REVIEW.md` group 11.
- Feature purpose: splitting a chapter into scenes rebuilds the scenes from plain text, so its footnotes and endnotes are lost (and, once any scene is edited, lost from the export too). The split now answers 409 `chapterHasNotes` with the note count; the client asks with a native `confirm()` and repeats with `?acceptNotesLoss=true` only on yes.
- Lenses: fe-optimistic-async (matched), crud-billing-concurrency (matched), be-heuristic-classifier (matched), fe-rendered-output (matched; the Phase 4f browser pass was run by the author, facts below), ai-llm (forced by the client overlay's `core/models/**` row); loaded, not applicable: ai-llm (no model call, prompt or AI result is touched). Skipped: android-compose, build-release-packaging, catalog-config, tooling-cli. Overlay lenses: both PageDraft overlays applied (client items 4, 5, 6, 9; API items 1, 3); client force row `ai-llm` selected, API force row matched nothing.
- Knowledge: areas llm, pdf-epub, docx, billing, frontend-async, bidi (from the loaded lenses); no repo areas mapped. Notes selected by the budget: L-0025, L-0023, L-0011, L-0048, L-0056, L-0046, L-0059, L-0018, L-0017, L-0064, L-0016, L-0063, L-0060, L-0157, L-0058, L-0053, L-0054, L-0084; opened and applied: L-0023, L-0054, L-0060, L-0064 (the rest are LLM, billing or bidi-render notes with no surface in this diff, read by INDEX line). Listed by INDEX line: L-0146, L-0088, L-0009, L-0136, L-0086, L-0149, L-0087. Inbox candidates listed: 17 kit + 1 API (`docio-gettext-fuses-note-text-into-the-body`) + 0 client; opened: `a-message-sent-from-a-new-exit-makes-the-claims-of-the-exit-it-was-written-for` (P3-1).
- Hebrew-script lines: 0
- Author-verified, not repeated: API suite 3568 passed / 0 failed (GPU-safe filter); client full suite 3172 SUCCESS; revert-verify both sides (note check off: 2 API tests fail; confirm branch off: 4 client specs fail). Phase 4f browser pass at :4201 against the running API with a real imported DOCX holding one footnote: the endpoint answered 409 `{"code":"chapterHasNotes","noteCount":1}`, the Hebrew confirm showed the count, Cancel left 0 scenes and no alert, Accept created 2 scenes, an English book showed the English text (OBSERVED by the author, browser + network panel).

## P0 - Bugs that ship broken behavior

None.

## P1 - Code-quality issues

None.

## P2 - Design / structural concerns

1. **The confirm and its retry read the page's LIVE context, not the context the split was asked in** ([editor-page.component.ts:1555](../../../pagedraft-client/src/app/features/editor/editor-page.component.ts#L1555), [:1565](../../../pagedraft-client/src/app/features/editor/editor-page.component.ts#L1565))
   The first request's `error` handler opens the confirm and calls `this.onSplitScenes(ch, true)`, which re-reads `this.bookId` at retry time, and the subscription has no `takeUntil(this.destroy$)`. The editor is reused in place on a book switch (`route.params` at :1204), so a 409 that lands after the author switched book pops "This chapter has footnotes..." over book B and a yes POSTs book B's id with book A's chapter id (server 404, then the "Save the chapter first" alert); a 409 that lands after leaving the editor pops the confirm on another page and a yes splits a chapter the author can no longer see. INFERRED from the code (fe-optimistic-async item 13, captured origin: what the RETRY re-sends; crud item 5, teardown); the window is one split request, so it is rare, and the server's book/chapter check keeps any write off the wrong book, which is why this is P2 and not the lens's default P1. The sibling `onClearScenes` already captures `const bookId = this.bookId` (:1626); the specs use synchronous `of`/`throwError`, so no spec holds the window open.

## P3 - Nit / polish

1. **The fallback alert makes a false claim on the two 409 exits the change adds** ([editor-page.component.ts:1568](../../../pagedraft-client/src/app/features/editor/editor-page.component.ts#L1568), spec [:534](../../../pagedraft-client/src/app/features/editor/editor-page.component.spec.ts#L534))
   A 409 whose body is not a parseable `chapterHasNotes` answer, and an accepted split refused again, both fall through to "Split scenes failed. Save the chapter first so it has content to split", which is untrue for a saved chapter full of text; the spec at :534 pins that exit as "reports a failure" by alert count only. Both exits are unreachable from today's server, but the client's own docblock treats them as live (inbox candidate: a message sent from a new exit carries the claims of the exit it was written for).
2. **The new confirm does not name the chapter, unlike its three sibling confirms** ([editor-page.component.ts:1582](../../../pagedraft-client/src/app/features/editor/editor-page.component.ts#L1582))
   `deleteChapter` (:1439), `onDeleteScene` (:1591) and `onClearScenes` (:1628) all quote `"${title}"`; this one says "This chapter", which is also what makes the P2 wrong-context dialog ambiguous.
3. **`CountNotes` swallows a parse failure silently and fails open** ([SfdtConversionService.cs:264](../../Pagedraft.Api/Services/SfdtConversionService.cs#L264), [:273](../../Pagedraft.Api/Services/SfdtConversionService.cs#L273))
   A DocIO failure returns 0, so the split proceeds without asking and drops whatever notes the chapter had, with no log line; its sibling `GetTextFromSfdt` (:301) logs the same failure precisely because a silent empty result hid a defect before. The comment's justification ("the same parse failure already reads as an empty chapter elsewhere") holds for an editor-saved chapter, whose `ContentText` comes from `GetTextFromSfdt`, but not for an imported chapter, whose `ContentText` comes from the DOCX parse in `BuildSfdtFromBodyElements` (:124). INFERRED; no failing SFDT is known.
4. **The `chapterHasNotes` code is an inline literal on both sides of the wire** ([ScenesController.cs:99](../../Pagedraft.Api/Controllers/ScenesController.cs#L99), [book.ts:272](../../../pagedraft-client/src/app/core/models/book.ts#L272), [editor-page.component.ts:1577](../../../pagedraft-client/src/app/features/editor/editor-page.component.ts#L1577))
   The sibling 409 DTO `ExportUnavailableDto` carries `public const` codes (`DocumentDto.cs:54`) and the client mirrors them (`EXPORT_REASON_NOTHING_WRITTEN`, `export.ts:47`); this one repeats the string in the controller, the test, the client type, and twice in `splitBlockedByNotes`.
5. **No spec pins the wire name `acceptNotesLoss` on either side** ([scene.service.ts:56](../../../pagedraft-client/src/app/core/services/scene.service.ts#L56), [SceneSplitNotesWarningTests.cs:84](../../Pagedraft.Api.Tests/SceneSplitNotesWarningTests.cs#L84))
   There is no `scene.service.spec.ts`, the component spec replaces `splitScenes` with a spy, and the controller test calls the action method directly, so a typo in the query string or the parameter name is caught only by a live pass (L-0134: a test through a door the real caller does not have).
6. **`CountNotes` is pinned only on SFDT the import path builds, never on SFDT the editor serialized** ([SceneSplitNotesWarningTests.cs:123](../../Pagedraft.Api.Tests/SceneSplitNotesWarningTests.cs#L123))
   Every chapter the author has saved holds the client's `documentEditor.serialize()` output (`editor-page.component.ts:1809`), and the fixture builds only the server's `WordDocument.Load` output; the author's live pass also used a freshly imported chapter. If DocIO did not read a note out of the client's shape, every edited chapter would split without asking. INFERRED, likely fine (the export reads the same shape through the same `WordDocument.Save`), but the cell is unseeded (client overlay lens 4, seed space).

**NIT**

1. **The 3-argument overload is production-dead and its summary omits the refusal it now inherits** ([SceneService.cs:135](../../Pagedraft.Api/Services/SceneService.cs#L135))
   Only five test call sites use it; its summary still reads "Auto-split chapter content ... replace existing scenes", word for word the first line of the new overload's, and says nothing about the 409 path.
2. **The note set is enumerated by two separate calls** ([SfdtConversionService.cs:240](../../Pagedraft.Api/Services/SfdtConversionService.cs#L240), [:271](../../Pagedraft.Api/Services/SfdtConversionService.cs#L271))
   `GetBodyTextWithoutNotes` and `CountNotes` each call `FindAllItemsByProperty(EntityType.Footnote, null, null)`; they agree today, but "what counts as a note" is one predicate with two definitions (L-0054).

## Cross-stack contract check
| Aspect | Backend | Frontend | OK? |
|---|---|---|---|
| Route + verb | `POST api/books/{bookId}/chapters/{chapterId}/scenes/split-scenes` (`ScenesController.cs:88`) | `POST ${base}/split-scenes` (`scene.service.ts:58`) | ✓ |
| Query parameter | `[FromQuery] bool acceptNotesLoss`, absent = false (`:90`) | `?acceptNotesLoss=true` only when accepted, else none (`:57`) | ✓ (live pass; unpinned, P3-5) |
| 200 body | `List<SceneSummaryDto>` unchanged | `SceneSummaryDto[]` | ✓ |
| 409 body | `SplitScenesBlockedDto(string Code, int NoteCount)` (`BookDto.cs:261`), camelCase | `{ code: 'chapterHasNotes'; noteCount: number }` (`book.ts:271`) | ✓ (observed `{"code":"chapterHasNotes","noteCount":1}`) |
| Code value | literal `"chapterHasNotes"` (`ScenesController.cs:99`) | literal union + two literals (`editor-page.component.ts:1577-1578`) | ⚠ P3-4 |
| Other errors | 404 for a chapter not in the book (`:101`), 500 otherwise | one fixed alert for every non-notes error | ⚠ P3-1 (wrong claim on the 409 fall-through) |
| Silent fallback | n/a | a 409 with an unknown body shows the "save first" alert | ⚠ P3-1 |
| Docs | `PAGEDRAFT_DESIGN.md` paragraph names route, 409 body, query, client behaviour | same | ✓ |

## Shared-set enrollment
| New member | Set it joined | Passes over that set | Enrolled? |
|---|---|---|---|
| `SceneSplitWouldDropNotesException` | exceptions escaping `SplitScenesFromChapterAsync` | `ScenesController.SplitScenes` catch (`:97`) | ✓ |
| same | callers of the 3-arg overload (now refusing) | grep: 0 production callers; 5 test callers on note-free chapters (`BookExportSceneCompositionTests.cs:287`, `BookExportProofreadTests.cs:167`, `:375`, `SfdtRoundTripAndSceneSplitTests.cs:127`, `:615`) | ✓ (NIT-1 on its summary) |
| refusal branch (`!acceptNotesLoss && CountNotes > 0`, `SceneService.cs:161`) | input domain of `CountNotes` | null / blank / `{}` / unparseable (tested, 0); import SFDT with footnote, endnote (tested); note in a table cell or inline content control (same `FindAllItemsByProperty` call, pinned by be-c01's tests on the text helper); editor-serialized SFDT (unseeded) | ⚠ P3-6 |
| same | the method's other exits | not-found throw (before), empty-text early return (before: a chapter with notes and no text returns its scenes unasked, correct, nothing is split), the split itself (after) | ✓ |
| same | plain-text rebuild paths that lose notes | grep `CreateMinimalSfdtFromText(` = 1 caller (`SceneService.cs:177`) | ✓ |
| `CountNotes` (a new reader of "the chapter's notes") | every reader of the note set | `GetBodyTextWithoutNotes` (`SfdtConversionService.cs:240`): same call, same meaning | ✓ (NIT-2 on the duplication) |
| new 409 emit site | the client's split error arms | `splitBlockedByNotes` (parsed), fallback alert (P3-1) | ⚠ P3-1 |
| `?acceptNotesLoss` | consumers of the split route | client `SceneService.splitScenes` (sole caller via `EditorPageComponent.onSplitScenes`, wired from `chapter-tree` `(splitScenes)` at `editor-page.component.html:29`), design doc | ✓ |
| new `confirm()` | the editor's confirm dialogs | `deleteChapter`, `onDeleteScene`, `onClearScenes` name the entity | ⚠ P3-2 |
| retry `this.onSplitScenes(ch, true)` | response handlers that issue a write | `onClearScenes` captures `bookId` (`:1626`); this one reads it live | ⚠ P2-1 |
| he/en string `splitNotesLossMessage` | editor inline he/en strings + `HEBREW_NATIVE_REVIEW.md` | group 11 lists it as DRAFT he; no em-dash in either text | ✓ |

## CI-only exposure
| New test class or committed CI input | What differs on the CI host | Driven through it locally? | Verdict |
|---|---|---|---|
| `SceneSplitNotesWarningTests` | no rendered output; DocIO + OpenXml + EF InMemory in process, the same stack `SfdtRoundTripAndSceneSplitTests` already runs in CI's `Backend tests` job | author: GPU-safe suite 3568 passed | ✓ |
| `describe('onSplitScenes')` specs | no rendering; spies on `window.confirm` / `alert` | author: full client suite SUCCESS | ✓ |

## Plan deviations / outstanding manual work
- Plan-less: no plan or ticket to diff against. Against the owner's recorded decision (be-c02 option c, "warn then allow", with the delayed loss "said plainly"): met; the confirm names the delayed export loss. It does not mention that the whole-book proofread also switches to the scenes once one is edited (`ChapterTextSource`), which is accurate by omission.
- `HEBREW_NATIVE_REVIEW.md` group 11 is PENDING: the Hebrew confirm is a DRAFT until the owner reads it.
- Pre-existing, outside this diff, recorded so they are not lost: `onSplitScenes` has no in-flight guard (a second split from the context menu while one is in flight would now raise two confirms); the split deletes the old scenes with no `SceneDeleted`/`ScenesCleared` broadcast and does not move the editor off a scene of that chapter that is open; the split also replaces existing (possibly edited) scenes without its own confirm.
- Phase 4f: done by the author with the facts in Scope reviewed; any fix touching the confirm text (P3-2) or the error arms (P2-1, P3-1) needs the pass repeated in he and en.

## Recommended fix order
**Must-fix (P0):** none.
**Should-fix (P1):** none.
**Worth scheduling (P2):** P2-1 captured origin and teardown for the confirm and retry.
**Nit (P3):** P3-2 name the chapter; P3-5 pin the wire name; P3-4 code constants; P3-1 truthful fallback; P3-6 editor-SFDT seed; P3-3 parse-failure observability; NIT-1 overload summary; NIT-2 one note enumeration.
