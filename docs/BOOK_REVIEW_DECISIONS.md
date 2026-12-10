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
