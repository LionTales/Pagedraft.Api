# Book Review Decisions

Decisions in the whole-book review (`Pagedraft.Api/Services/Analysis/BookReviewService.cs` and its helpers)
whose reasons the code cannot show and the commit history does not hold. Read the section before changing the
behaviour it names.

## The synthesis merge map runs before the token near-duplicate collapse

`UnionAndDedup` applies `SynthesisMergeMap.Apply` (pass 0) before `NearDuplicateCollapser`. The collapser's
token-similarity metric cannot separate duplicates from distinct findings on the real corpus: a true duplicate
scored 0.455, BELOW a genuinely distinct pair at 0.462, so no threshold splits them. The synthesis model sees
every accumulated finding at once and judges meaning, so its merges run first and the deterministic passes work
on the already-merged set. Do not try to recover those merges by tuning the collapser's threshold. The merge map
ships behind a kill-switch that is OFF; see `SynthesisMergeMap`.

## Vanished open findings are deleted, not marked superseded

When a rebuild no longer produces a finding, the persist step deletes the cached row if it is still `open` and
keeps it if the author acted on it (acknowledged, dismissed, done). A `superseded` status was considered and
rejected: it needs a migration, a wider status set and FE handling, and gives the author nothing, because an
open finding the model no longer surfaces is regenerated noise. Keeping the author-acted rows already covers
the only case where deleting a row would lose information.

## The exact-key dedup keeps the first occurrence's anchors

The dedup key hashes (dimension, primary chapter order, rationale) only. Two items with the same rationale and
primary order but different anchor lists (`[3,5]` and `[3,7]`) share a key, and the second item's extra anchor
(`7`) is dropped with it; `SynthesisMergeMap.Apply` works on what the dedup kept and cannot recover it. This is
known and left as is: the two items are the same finding with slightly different chapter lists across windows,
and nothing but loop order says which list to prefer.

## An anchor-keeping re-wording fold also keeps the row's dedup key

When the persist step's fuzzy (re-wording) tier folds a fresh finding that anchors NO chapter onto a cached row
that anchors a real one, the row keeps its anchors and ALSO its own `DedupKey`. Writing the fresh, anchor-less
key onto the row does not hold across builds:

- build N: the anchored row is fuzzy-claimed by a book-wide copy; anchors kept, key overwritten with the
  copy's no-anchor key.
- build N+1: the model emits the same book-wide copy, whose key now equals the row's stored key, so the exact
  key tier claims it. An exact-key match does not keep prior anchors, so the row's chapter link is blanked.

Keeping the row's key makes the book-wide copy miss both key tiers again, so the fuzzy tier re-claims the row
and the anchors survive every rebuild. It cannot collide on the unique index (BookId, Language, DedupKey)
because matching is tier-major: the exact tier has already run over every incoming finding, so a row still
unclaimed at the fuzzy tier carries a key no incoming finding writes.

## Every provider carries an explicit BookReview window

`Ai:ProviderSettings:Ollama_BookReview` is NumCtx 16384 / NumPredict 6144, and OpenRouter, OpenAI, Azure and
Anthropic each carry a `{Provider}_BookReview` entry with NumCtx 16384. An entry that omits NumCtx binds the
`ProviderTuningOptions` class default 4096 and wins the lookup. Measured live (gemma4:12b, a 16-chapter
synthetic book): at 4096 the prompt was truncated and the model returned a one-character `{` in 6 of 6 calls,
so every dimension parsed to null and the job reported Succeeded with 0 findings; at 16384/6144 it returned
complete JSON whose findings parse. A cloud-routed BookReview reaching this through the flat
`OpenRouter` entry logs no warning from the entry itself, so `BookContextAssembler` warns on an unsized whole-book
window, and `CloudTuningCoverageConfigParityTests` fails for a registered provider without the entry.

## One combined call per window, not a per-dimension fan-out

`Ai:BookReviewSingleCombined` ships true. Measured: the per-dimension fan-out (six calls per book) tied a
single combined call on quality (same planted recall, same 0 clean false positives, identical composite) at
six times the model calls and more noise, and its parallel calls then crashed the 8 GB dev GPU on big books
while the combined call completed. The fan-out is kept behind the toggle only for a re-measure on a larger GPU.

## No cloud tier for BookReview until it is measured

The 2026-07-29 tier decision gave BookReview NO-GO because it is unmeasured, not because it lost:
`BookReviewQualityTests.CreateRouter` routes Ollama only, so no cloud-routed review has ever run. Do not borrow
the LinguisticAnalysis or Proofread GO: those measured different tasks. BookReview is not in
`AiTierPolicy.TieredTasks`, so `Provider=OpenRouter` on `Ai:FeatureModels:BookReview` would move every book's
review to the cloud with no consent step. Closing it: add a cloud provider to the harness, run at least one
cloud-routed review end to end, then add BookReview to the tier allowlist with its own thinking key.
