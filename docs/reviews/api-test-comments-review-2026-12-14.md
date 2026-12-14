# Code Review Report - API test comments and config notes to the comments rule

## Scope reviewed
- Plan: `src/.cursor/plans/_todo/api-test-comments-2026-12-14.plan.md` (19 todos, `## Report` filled) and its
  findings file `api-test-comments-2026-12-14.findings.md`.
- Pending: worktree `src/Pagedraft.Api-comments`, branch `api-test-comments`, uncommitted against
  `origin/master` d95924b. 55 files, +3322 / -6447: 42 test files, 6 production `.cs` files (7 comment
  blocks), `appsettings.json` (33 notes) and `appsettings.Production.json` (5 notes), 5 docs.
- Rule: kit 1.25.2 `rules/code-comments.mdc`.
- Method: an independent sample read, not a re-read of every block. Every block the diff added was read
  against the code (each symbol it names grepped, universal claims enumerated) in:
  - 10 test files: `AiTierResolutionTests`, `BatchedChapterSummaryRepairTests`, `CloudTuningCoverageTests`,
    `ForeignRunClassifierTests`, `LanguageEngine/GoldPromptSurfaces`, `ProductChatBudgetTests`,
    `ProofreadStandingFloorTests`, `RealProseHarness`, `SuggestionDiffServiceTests`,
    `Wave3StageSignalContractTests`; plus `AnalysisRepairConfigParityTests` (the file outside the working list);
  - all 7 production blocks (`FeedbackController` x2, `FeedbackDtos`, `FeedbackOptions`, `AiOptions` x3,
    `ProductChatBudget.OrderForPrompt`, `ProductChatOptions.RoutingEnabled`);
  - 15 notes: `_comment_Ollama_BookReview`, `_comment_OpenRouterPerTask`, `_comment_ProofreadModel`,
    `_comment_ProofreadFallback`, `_comment_TermRepair`, `_comment_ProductChat` (both), `_comment_Tier`,
    `_comment_ProofreadPrompt`, `_comment_SummaryBatchWindowChapters`, `_comment_Feedback`,
    `_comment_AnalysisRepair` (all three), `_comment_PerTypeExclusions`, `_comment_ModelTier`,
    `_comment_HebrewStyle`, `_comment_BookReview` (both);
  - the additions to all 5 docs (every figure recomputed from the tables it cites).
- Notes were read only through `git diff -U0` and single-line greps; no file was parsed or printed whole.

## Gate checks (re-run for this review)
- `kit-comments.py verify --base origin/master`:
  `verify: 48 comment-only, 0 code-changed, 0 help-text, 2 unverified, 5 read-by-hand` (the 2 unverified are
  the appsettings files, the 5 read-by-hand are the docs).
- `kit-comments.py check --base origin/master`:
  `check: 0 history, 0 length (lines this change adds, against origin/master)`.
- JSON proof, as given: `... | grep '^[+-] ' | grep -vc '"_comment'` printed `0`. A stricter form over every
  `+`/`-` line except the file headers also printed `0`; 38 added and 38 removed lines, all `"_comment`.

## Tests that read note or doc text
- `ProofreadPromptArmTests` (`ProofreadPromptArmTests.cs:295-306`): raw-text key check plus
  `Contains("CLOSED")`, `Contains("DO NOT")`, `DoesNotContain("until that precision lead is confirmed")` on
  `Ai:_comment_ProofreadPrompt`. The new note contains `CLOSED` and `DO NOT` once each and not the banned
  phrase. PASSES.
- `BookProofreadRetryFailedTests.FaultSeam_NoShippedConfigurationCarriesTheKey` (`:361-369`): raw text of every
  `appsettings*.json` must not contain `FailChapterIdsOnce`; 0 hits in all three files. PASSES.
- `BookReviewServiceTests.Appsettings_HasOllamaBookReviewTuning...` (`:1102`): `JsonDocument` over the raw
  file, reads `Ai:ProviderSettings:Ollama_BookReview` values only; no value changed. Unaffected.
- `AiTierConfigParityTests` (`AiTierResolutionTests.cs:415`): skips every `_comment*` key by NAME; no key
  renamed. `AiTierDeidentifiedContractTests.ConfiguredIdentityStrings` reads `Provider`/`Model` children only,
  null on a string note. `AnalysisRepairConfigParityTests` binds values only. Unaffected.
- Source-text readers of PRODUCTION files (the 6 touched `.cs` files are in their scan sets):
  `AiTierStalenessTests` (`ModelName` outside its allowlist), `AnalysisSuggestionLoadQueryShapeTests`
  (`.Include(x => x.Suggestions`), `ProductChatComposedSystemSlotTests` (`SystemMessageOverride =` only in
  `ProductChatService.cs`), `AnalysisRepairConfigParityTests.ReadDispatchArms` (strips comment lines). No added
  production line carries any of those tokens. Unaffected.
- No test reads a `docs/*.md` file (grep of `docs` path reads: only `docs/test-text.txt`).

## P0 - Bugs that ship broken behavior
None.

## P1 - Ship-blocking correctness
None.

## P2 - Design / robustness
1. **A test comment still quotes the note text c11 removed** ([AnalysisRepairConfigParityTests.cs:16-17](../../Pagedraft.Api.Tests/AnalysisRepairConfigParityTests.cs#L16)).
   It says the Production block comment calls the block "MIRRORS base appsettings.json". That phrase was in
   `origin/master`'s Production note (1 hit) and is in neither file now (0 hits): the new note says "It
   repeats the base block". The same block was edited at c18, so the quote came out false in this change.
   FALSE. The c19 pointer sweep covered `docs/` and `CLAUDE.md`, not code comments that quote a note; a grep
   of `_comment_|block comment` over both projects found this one stale quote and no others.
2. **`ProductChatOptions.RoutingEnabled` was corrected but not brought to the rule** ([ProductChatOptions.cs:13-35](../../Pagedraft.Api/Services/Chat/ProductChatOptions.cs#L13)).
   - LENGTH: 21 text lines, against the 8-line member budget.
   - HISTORY: it keeps the dead plan ids `g1`, `g2` and `g3` (lines 14-15, 25, 29).
   - FALSE: "g3 measures them on the owner's real manuscript, and until it passes nothing here may be
     described as verified" is a status line, and stale: the doc this change points at records g3 as done
     (`PRODUCT_CHAT_PROMPT_ATTEMPTS.md`, "Union's byte-identity, retired (g3)").
   - INCOMPLETE: lines 25-26 say the risk posture rests on "the wording being revertable without a deploy",
     while the new lines 21-22 say the flag does not roll back the book refusal's wording.

   The plan's c18 checks history and budget over the WHOLE of every touched block. The findings file
   records one history fix ("F3") and nothing for the production blocks.

## P3 - Nit / polish
3. **The other touched production blocks still carry dead ids or run over budget.**
   - `FeedbackController.cs:87-98` (Availability, 12 text lines, member budget 8) keeps `d1` at :91 and :94.
   - `FeedbackDtos.cs:175,178` keep "ADDED BEYOND d1" and "d1 did not already accept".
   - `FeedbackOptions.cs:13-32` (TriageEnabled) is about 18 text lines.
   - `AiOptions.cs:234-243` (SynthesisMergeMap) is 10 text lines.

   The plan lists `d1` as no live tag, and there is no `.claude/kit/kit-comments.allow`. Each sentence the
   change wrote is TRUE: no Swagger exists in `Program.cs` or anywhere in the API, and `TriageHidden()`
   guards all three triage actions (`FeedbackController.cs:122,139,158`). The class headers
   (`FeedbackController.cs:15`, `FeedbackOptions.cs:4`) were not touched and are out of scope.
4. **`OrderForPrompt` overstates the budget loop** ([ProductChatBudget.cs:290-292](../../Pagedraft.Api/Services/Chat/ProductChatBudget.cs#L290)).
   "Only the budget loop, which never drops a status, keeps the prompt inside the window." The loop returns
   over budget when nothing is left to give up (`ProductChatBudget.cs:238-247`, surfaced as `StillOverBudget`,
   :145-148). The corrected truncation reason is TRUE (Ollama cuts from the start) and "never drops a
   status" is TRUE (`IsDroppable`, :303). INCOMPLETE. Suggested wording: "the budget loop is what keeps the
   prompt inside the window, and it reports `StillOverBudget` when it cannot".
5. **History phrase in a test comment** ([AiTierResolutionTests.cs:313-315](../../Pagedraft.Api.Tests/AiTierResolutionTests.cs#L313)):
   "so those call sites behave as they did before the tier existed". The caller list is TRUE (by grep the
   2-arg `ResolveModelForTask` callers are exactly `ChapterBriefService.cs:68`, `BookSummaryService.cs:168`
   and `BookReviewService.cs:273`). State the rule instead: "they resolve the Fast route".
6. **Joined lines left unwrapped by the edits.**
   - [CloudTuningCoverageTests.cs:184](../../Pagedraft.Api.Tests/CloudTuningCoverageTests.cs#L184): 186 characters.
   - [ProofreadStandingFloor.cs:354](../../Pagedraft.Api.Tests/ProofreadStandingFloor.cs#L354): 193 characters.
   - `CloudTuningCoverageTests.cs:47` (136) and `ProductChatSelectorTests.cs:568` (131) are long `cref` lines.
   - [ANALYSIS_OUTPUT_REPAIR.md:670](../ANALYSIS_OUTPUT_REPAIR.md#L670) and :676 run long after an inline insertion.

   Everything else the diff added is at or under about 120 characters (measured in characters, not bytes).
7. **Follow-up outside this branch's scope: the excluded `BookReviewServiceTests.cs`.** Lines 1095-1097 and
   the assertion message at :1108 still say a missing `Ollama_BookReview` falls back to NumCtx 4096.
   `ProviderTuningResolver` takes the flat `Ollama` entry next (`ProviderTuningResolver.cs:149-151`), and that
   entry is NumCtx 8192 (`appsettings.json:42`). This is the false claim c11 corrected in
   `_comment_Ollama_BookReview`. The file belongs to `api-test-suite-honest` and the message is code, so this
   is for that branch.

### Read and found TRUE (sample)
- **Production:**
  - `AiOptions.BookReviewSingleCombined`: the windowed map, one combined call per window
    (`BookReviewService.cs:583-588`).
  - `AiOptions.ConsentRequired`: key-by-key layering; base `true` at :103, Production `false` at :5.
  - `AiOptions.SynthesisMergeMap`: the `</summary>` close is restored.
  - The four Feedback Swagger removals.
- **Notes:**
  - `Ollama_BookReview`: flat entry 8192/2048; `{Provider}_BookReview` at 16384 for all five providers.
  - `ProofreadFallback`: the 404 retry with `Ai:Providers:Ollama:DefaultModel`, qwen3.5:9b, at
    `OllamaProvider.cs:69,84-91`.
  - `TermRepair`: TieredTasks is LinguisticAnalysis and Proofread only.
  - `ProductChat`: Production has no `ProductChat` section; the deterministic no-book answer is gated on
    `routingEnabled` (`ProductChatService.cs:205`).
  - `PerTypeExclusions`: `AnalysisRepairGate.Evaluate` treats false and absent alike; Synopsis has no
    `RepairAnalysisAsync` arm; the note is identical in both files.
  - `ProofreadPrompt`: `OverlapReferentLicence` is the only switch.
  - `Feedback`, `Tier`, `HebrewStyle`, `BookReview`, `ModelTier`: every test class named exists.
- **Docs:**
  - The n=5 limits section: F0.5 gap 0.066 against Dicta's spread 0.076; fp-rate worst-case margin 9, the
    only metric whose margin exceeds both spreads (checked against all four).
  - The cloud GO arithmetic: F0.5 margin 0.134, precision 13 against spreads 13/5, fp-rate 7 against 7/1.
  - The linguistic GO: 0.857 - 0.732 = 0.125 = 2.9 x 0.043.
  - The BookReview window and fan-out decisions.
- **Tests:**
  - The near-match budgets `ceil(0.12*52)=7` and `ceil(0.12*61)=8`; constants at `SuggestionDiffService.cs:119-120,942`.
  - `JsonMode` set only for LineEdit/LinguisticAnalysis in `UnifiedAnalysisService`; line 1918 is the
    LineEdit chunk path.
  - `ResolveBudgetTokens` callers all take `AiTier.Fast` (5 sites).
  - Three `Exactly` tripwires and one banded bar in `ProofreadStandingFloor`.
  - `OptionsFor` is the only place an arm becomes `ProofreadPromptOptions`.
  - `BooksController.Create` states 0/0 literally (:73-74).

## Plan deviations
- **The `## Report` miscounts the diff.** It says "41 test files, 7 production files (`AiOptions`,
  `ProductChatBudget`, `ProductChatOptions`, the four Feedback files)". The diff is 42 test files, the 41 plus
  `AnalysisRepairConfigParityTests.cs` from c18, and 6 production files with 3 Feedback files (4 Swagger sites).
  `verify`'s 48 is 42 + 6. "7" is the number of production comment BLOCKS.
- **The c11 note budget ("about 600 characters at most") is not met.** 26 of the 38 rewritten notes exceed
  600 characters and 13 exceed 700. The largest are `_comment_PerTypeExclusions` (869, both files),
  `_comment_AnalysisRepair` (852 base, 733 Production), `_comment_HebrewStyle` (829) and
  `_comment_OpenRouterPerTask` (806). Counted as the JSON string value, escapes included. The Report does
  not mention the budget.
- **c18 (whole-block pass) did not reach the production blocks.** See P2 #2 and P3 #3.
- **c19 (pointer re-pin) did not cover code comments that quote a note.** See P2 #1.

## CodeRabbit round 1 (head 0a2733b)
13 Minor findings, each checked against the code and fixed in comments only (`verify`: 0 code-changed).
- **False claims (8).** The flag-off triage `404` is not bodiless: `[ApiController]` maps `NotFound()` to a
  ProblemDetails body, so it is not identical to an unregistered route (controller header, `Availability`,
  `TriageHidden`, `FeedbackAvailabilityDto`, and `FeedbackTriageTests`' docblock). `HashSet.Contains(null)`
  returns false, it does not throw. PascalCase registers bind by exact name; only the lowercase fixture needs
  case-insensitivity. A `MinValue` stamp marks nothing stale (`CreatedAt < stamp`). The real corpus can put an
  English guide in a Hebrew selection (the synonym theory pins one), so both selector comments now scope to
  what their tests run. The tuning-default test does not pin `RepeatPenalty` or `NumCtx`. The router-agreement
  tests would not catch a re-inlined copy that returns the same values.
- **History or narrative (3).** "History:" pointer, the revert narration in the batched-summary checkpoint,
  the merge-map incident in `BookReviewOptions.SynthesisMergeMap`.
- **Banners (2).** Two DI-registration section banners deleted.
- **Not fixed here:** the client's `feedback.ts` and `feedback.service.ts` make the same "bodiless 404" claim
  (three comments); they are listed in the client follow-up plan.

## CodeRabbit round 2 (head 0bbcbf9)
2 Minor findings, both fixed in comments only. Round 1's replacement overstated the 404: a missing feedback
item's 404 carries `feedbackNotFound`, so the comments now say the status alone does not tell whether triage
is enabled (`Availability`, `FeedbackAvailabilityDto`). A "has bitten" history remark is gone from
`FeedbackTriageTests`, together with the same shape in its class header.
