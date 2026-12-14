# Proofread + LineEdit — Cloud Model Bake-off (big-model / future-hosting ceiling)

Cost-efficient cloud evaluation of the **Proofread (הגהה)** and **LineEdit** tasks, mirroring the cloud
path the Linguistic harness already has (`docs/LINGUISTIC_MODEL_BAKEOFF.md`). The cloud model here is a
**proxy for the bigger models we cannot run on the 8 GB dev laptop but could host on a future GPU
server** for customers — i.e. it measures the quality ceiling beyond the local hardware budget, not a
model intended to replace the local-first default today.

> **[2026-07-29] RESOLVED - THE LOCAL HEBREW PROOFREAD MODEL IS NOW `gemma4:12b`, NOT `DictaLM-3.0`.**
> The 2026-07-27 banner (kept below for history) left the question OPEN pending an n>=3 re-run. That
> re-run is done at **n=5 per candidate**, all 93 gold cases (the count at that date), 0 errors, nothing capped, under
> production-faithful tuning (`Ollama_Proofread` NumPredict 4096). Results (min/median/max):
>
> | model | F0.5 | precision | recall | fp-rate | overreach |
> |---|---|---|---|---|---|
> | **gemma4:12b** | 0.332 / **0.353** / 0.387 | 30 / **32** / 35% | 65 / **65** / 65% | 15 / **18** / 22% | 0/4 all 5 |
> | DictaLM-3.0 | 0.261 / **0.287** / 0.337 | 23 / **25** / 29% | 70 / **70** / 85% | 31 / **32** / 33% | 0/4 all 5 |
>
> Precision and false-positive rate are FULLY DISJOINT in `gemma4:12b`'s favour; recall is FULLY
> DISJOINT in Dicta's favour. F0.5 - the pre-registered precision-weighted ranking metric - favours
> `gemma4:12b` 24/25 pairwise. Stability also favours it: recall spread 0 vs Dicta's 15 points.
> **VERDICT: SWITCHED to `gemma4:12b` for Hebrew Proofread.** Honest limits, the recall regression and
> the chunking caveat are recorded in the section "Limits of the 2026-07-29 switch to
> gemma4:12b" of this document and in the `## p2 measurement results` -> `p2-3` section of
> `src/.cursor/plans/_todo/model-tier-fast-thinking-2026-07-28.plan.md`. **LineEdit routed to
> DictaLM-3.0 at the time and is NOT covered by this gold** - it needs its own bake-off. It has run on
> `gemma4:12b` since 2026-10-13 (owner-authorized after the 2026-09-10 spot-check, where the owner kept 0 of
> Dicta's 8 suggestions); that move is a judgment on one passage, still not a gold score.

> **[2026-07-27, SUPERSEDED BY THE 2026-07-29 BANNER ABOVE] STABILITY EVIDENCE SINCE THIS BAKE-OFF.**
> Two identical full-gold runs (93 cases, same prompt/settings/
> machine, production temp 0.2, no seed, 2026-07-27) gave local `gemma4:12b` a STABLE F0.5 (0.353 ->
> 0.361, recall 65% both) but the then-wired local `DictaLM-3.0` a WIDE swing (F0.5 0.262 -> 0.360,
> recall 65% -> 85%, precision 23% -> 31%). Run 1 alone reads "gemma4 beats Dicta by 35% on F0.5"; run
> 2 reads a dead tie with Dicta 20 points BETTER on recall. Full methodology warning:
> the section "Limits of the 2026-07-29 switch to gemma4:12b" of this document.
>
> VERDICT AT THE TIME: KEEP DictaLM-3.0 for Hebrew Proofread pending an n>=3 re-run of both candidates.
> That re-run has now happened and reversed this - see the 2026-07-29 banner above.

## Run metadata

- **Date:** 2026-06-20.
- **Branch:** `api-proofread-lineedit-cloud-eval` (off master, builds on the unmerged
  `api-proofread-lineedit-model-quality` substrate: Dicta-3.0 switch, 90-case gold with overreach
  scoring, tightened ProofreadHe/En prompt). Review-ready, **not committed/merged**.
- **Cloud provider:** OpenRouter (generic `OpenAiCompatibleProvider`).
- **Cloud model:** `google/gemma-4-31b-it` — the Linguistic cloud winner; a ~31B model that does NOT
  fit 8 GB VRAM (heavy CPU offload locally), so it is only practical via cloud / a GPU server.
- **Proofread harness:** `Pagedraft.Api.Tests/LanguageEngine/ProofreadQualityTests.cs`
  (`ProofreadQuality_ModelBakeoff_ReportTable`), now with OpenRouter support
  (`PROOFREAD_BAKEOFF_PROVIDER=OpenRouter`, gated on `AI_OPENROUTER_APIKEY`) and a cost-control subset
  (`PROOFREAD_BAKEOFF_CASE_IDS` / `PROOFREAD_BAKEOFF_MAX_CASES`).
- **LineEdit harness:** `Pagedraft.Api.Tests/LanguageEngine/LineEditCloudSpotCheckTests.cs` — a
  qualitative rubric spot-check (no scored gold; building one stays deferred).
- **Cost discipline:** single run, 1 cloud model, a 13-case representative subset (NOT all 90), plus a
  3-passage LineEdit spot-check. **Total spend ≈ $0.0016** (Proofread $0.0010 + LineEdit ~$0.0006).
- **Secrets:** OpenRouter key lives in env `AI_OPENROUTER_APIKEY` only, never committed.

## Scoring formula (Proofread)

```
precision    = matchedCorrections / producedCorrections
recall       = matchedCorrections / expectedCorrections
fp-rate      = no-change cases that got >=1 correction / no-change cases
overreach    = forbidden-edit cases tripped / cases that declare a forbidden edit  (PRECISION GATE)
```

`overreach` is the precision gate: it counts a meaning-changing rewrite of the *right* word (e.g.
`עתון`→`עתונות` "the press" instead of the ktiv fix `עיתון`). Forbidden edits are pulled OUT before
expected-match, so a model that overreaches cannot have that edit silently credited as a correct fix.

## Local results (already recorded — full 90-case gold, RTX 4070 laptop ~8 GB VRAM, 2026-06-20)

Local numbers are NOT re-run here (per the no-local-rerun guidance). From the precision-gated bake-off
on the full 90-case `proofread-gold.json` (short `GetPrompt(Proofread)` prompt — see the harness-fidelity
note below):

| Model | precision | recall | fp-rate | overreach | Notes |
|---|---|---|---|---|---|
| qwen3.5:9b (prior live-failure model) | 13% | 75% | 70% | overreached | WORST; the live ktiv smoke test caught it meaning-changing (עצמה→עוצמת רגשות, עתון→עתונות) |
| gemma4:12b | 24% | 70% | 33% | — | |
| **DictaLM-3.0-Nemotron-12B (local default at the time)** | **26%** | **75%** | **33%** | 0 on forbidden cases (post prompt-tighten) | WINNER of the local set; fastest; wired as `Ai:FeatureModels:Proofread` |

> Post switch+tighten single-model verify (full gold, local Dicta-3.0): fp-rate 70%→29%, recall held
> 75%, 0 overreach on the forbidden-edit cases.

## Cloud bake-off findings (NEW — 2026-06-20)

Cloud run on a **13-case representative subset** (the 2 overreach-guarded cases + 1 clean-overreach +
5 real-error `inj-*` + 5 clean controls incl. the `עצמה` homograph trap `clean-ms-24`). Selected via
`PROOFREAD_BAKEOFF_CASE_IDS`. Composition: 6 no-change, 2 overreach-guarded, 7 with expected corrections.

| Model | precision | recall | fp-rate | overreach | latency | tokens (in/out) | $cost |
|---|---|---|---|---|---|---|---|
| **OpenRouter / google/gemma-4-31b-it** | **88%** | **100%** | **17%** | **0/2** | ~2–3 s/case | 4582 / 188 | **$0.0010** |

**Read.** On the subset the cloud big model is decisively stronger than every local model: precision
**88%** (vs local best 26%), recall **100%**, and — critically for the gate — **overreach 0/2**: it made
*neither* forbidden meaning-changing edit. Because the scorer removes forbidden edits before matching,
the perfect recall confirms both overreach cases (`עצמה`→`עוצמה`, `עתון`→`עיתון`) were fixed with the
*correct* ktiv edit, not a meaning change. fp-rate 17% = 1 of 6 no-change cases got a single correction.

**Methodology caveats (read before trusting exact deltas):**
1. **Different denominators.** Cloud is on 13 curated cases; local is on the full 90. So treat the
   precision/fp magnitudes as *indicative*, not a like-for-like delta. The subset deliberately
   over-weights the overreach/precision cases (the gate) — and the **overreach denominator is 2 for
   both** (the same 2 forbidden cases), so `overreach 0/2` IS directly comparable, and it is the
   metric the gate turns on.
2. **Harness-fidelity (relative, not absolute).** Both local and cloud Proofread scores reflect the
   SHORT `GetPrompt(Proofread)` prompt only (the scorer sends an empty `Instruction`); production
   concatenates the long `ProofreadHe`/`En` + short. So these are a faithful *relative* comparison
   across models on the same surface, not the exact production prompt. (Linguistic does not have this
   gap.) See the bake-off-prompt-fidelity note.

## LineEdit rubric spot-check (NEW — 2026-06-20, qualitative)

No scored gold (deferred). Ran the production LineEditHe prompt (sent verbatim via the router, as
`UnifiedAnalysisService` does for LineEdit) over 3 short clean Hebrew passages reused from
`linguistic-gold.json` (`clean-he-01/02/03`). Rubric: overreach / preserve-meaning / valid-Hebrew /
respect-voice. ~6 s/passage, ~$0.0006 total.

| Passage | Suggestion | Category | Rubric |
|---|---|---|---|
| clean-he-01 | `מסובכים` → `סבוכים` (complicated → intricate) | word-choice | meaning preserved, valid Hebrew, literary voice kept |
| clean-he-02 | `כמו כל ערב אחר` → `ככל ערב` (tighten) | redundancy | meaning preserved, natural Hebrew |
| clean-he-03 | `בסדר."` → `זה בסדר."` (soften the cut) | flow | minimal, natural dialogue, voice preserved |

**Verdict:** one minimal-span suggestion per passage, **no meaning change, no plot invention, valid and
natural Hebrew, author voice respected** — low overreach. This is on par with the recorded local
**Dicta-3.0** baseline (minimal, voice-preserving) and far better than the recorded local **qwen**
(plot hallucination + garbled Hebrew). The cloud big model is a **safe quality-ceiling** for LineEdit
with no regression vs local Dicta-3.0 — but it does not show a *clear win* over Dicta-3.0 that would
justify changing the local default.

> Re-run a live local side-by-side any time with `LINEEDIT_SPOTCHECK_PROVIDER=Ollama`; the model defaults
> to the shipped LineEdit model (`LineEditCloudSpotCheckTests.LocalBaselineModel`, pinned to
> `Ai:FeatureModels:LineEdit` by `HarnessConfigParityTests`) and `LINEEDIT_SPOTCHECK_MODEL` overrides it.
> It was not auto-run here at the time (no-local-rerun + ask-before-GPU; Dicta-12B CPU-spills to
> minutes/case locally).

## Recommendation (each tied to the precision gate)

> **Status as of 2026-10-13: both Dicta rows below are SUPERSEDED.** Local Hebrew Proofread runs
> `gemma4:12b` since 2026-07-29 (banner at the top) and local LineEdit runs `gemma4:12b` since
> 2026-10-13 (owner-authorized). No shipped route uses DictaLM-3.0 any more. The table is kept as the
> 2026-06-20 record.

| Task | Recommendation | Why |
|---|---|---|
| **Proofread (he)** | **KEEP local Dicta-3.0 active; document `OpenRouter/google/gemma-4-31b-it` as the cloud max-quality target** (the GPU-server ceiling). | Cloud is clearly better AND passes the gate (overreach 0/2, precision 88% vs 26%). But the active default stays local/free/offline — exactly the Linguistic precedent. Flip to cloud when GPU-server hosting exists. |
| **Proofread_en** | **KEEP `gemma4:12b`; now VALIDATED by an English gold (2026-06-21).** | **MEASURED** by `proofread-gold-en.json` (30 cases) - gemma4:12b vs qwen3.5:9b: precision **82% vs 31%**, recall **69% vs 69%** (tied), overreach **0/3 vs 1/3**, F0.5 **0.789 vs 0.349**. Passes the same precision gate as the Hebrew flow: far higher precision and lower overreach at equal recall (cost ~2.2x latency, acceptable for proofread). The cloud big model (`gemma-4-31b-it`) stays the future-GPU upgrade candidate. |
| **LineEdit** | **KEEP local Dicta-3.0; cloud validated as a safe future-hosting option (no regression).** | Cloud is on par with Dicta-3.0 on the rubric (minimal, meaning/voice-preserving), not a clear win. The gate is satisfied (no overreach), but parity ≠ switch. |

### Wiring done (config + test only, reversible)

Mirrors the `_comment_LinguisticAnalysis` pattern: the **active** Proofread value stayed
`Ollama / DictaLM-3.0-Nemotron-12B` at the time (it is `gemma4:12b` since 2026-07-29); the breadcrumb `Ai:FeatureModels:_comment_ProofreadCloud` in `appsettings.json` documents the cloud
max-quality target. **No model was switched**, so `ProofreadQualityTests.ProofreadModel` (the
keep-in-sync const) is unchanged. To ship the cloud winner later, set
`Ai:FeatureModels:Proofread = { Provider: "OpenRouter", Model: "google/gemma-4-31b-it" }` and update
that const to match.

## Deployment note

`gemma4:12b` (local Proofread, Proofread_en, LineEdit, LinguisticAnalysis, BookReview and the repair passes) must be pulled on every Ollama host before starting the API. If it is absent, OllamaProvider's 404-retry-with-default silently falls back to the `DefaultModel` (`qwen3.5:9b`) with no error surfaced. For Proofread, `qwen3.5:9b` is the overreaching model this work replaced (precision 13%, known meaning-changing edits such as `עצמה` to `עוצמת רגשות`). `qwen3.5:9b` is itself a shipped route (Summarization, chat), so pull both on every deployment host. DictaLM-3.0 is no longer needed by any shipped route (it was the Proofread model until 2026-07-29 and the LineEdit model until 2026-10-13):

```powershell
ollama pull gemma4:12b
ollama pull qwen3.5:9b
```

## How to reproduce

```powershell
# Cloud Proofread bake-off (subset) — needs env AI_OPENROUTER_APIKEY
$env:PAGEDRAFT_RUN_LIVE_MODEL = "1"
$env:PROOFREAD_BAKEOFF_PROVIDER = "OpenRouter"
$env:PROOFREAD_BAKEOFF_MODELS   = "google/gemma-4-31b-it"
$env:PROOFREAD_BAKEOFF_CASE_IDS = "overreach-ms-01,overreach-ms-02,clean-overreach-ms-03,inj-ms-01,inj-ms-03,inj-ms-04,inj-ms-09,inj-ms-10,clean-ms-02,clean-ms-24,clean-ms-36,norm-5,detect-1"
dotnet test --filter "FullyQualifiedName~ProofreadQuality_ModelBakeoff" --logger "console;verbosity=detailed"

# LineEdit cloud rubric spot-check (same opt-in, still set above)
dotnet test --filter "FullyQualifiedName~LineEditCloudSpotCheck" --logger "console;verbosity=detailed"

# The opt-in stays set for the rest of the session: clear it
Remove-Item Env:PAGEDRAFT_RUN_LIVE_MODEL
```

Both are **skip-by-default** and report Skipped, which CI counts as skipped: without
`PAGEDRAFT_RUN_LIVE_MODEL=1` they skip on the opt-in, and with it but no `AI_OPENROUTER_APIKEY` they skip
with that reason. The LineEdit spot-check needs the same opt-in.
`PROOFREAD_BAKEOFF_MAX_CASES=<n>` is an extra numeric cap on top of the id subset.

## Limits of the 2026-07-29 switch to gemma4:12b

Read with the n=5 table in the banner at the top.

- The F0.5 median gap (0.066) is smaller than Dicta's own within-model spread (0.076), so F0.5 alone does not
  settle it. What settles it is the false-positive rate, the only metric whose worst-case margin (9 points)
  exceeds both within-model spreads, plus fully disjoint precision.
- Model-only recall regresses from 70-85% to 65%. Production merges the deterministic `KtivMaleChecker`, which
  this gold harness does not run, so part of Hebrew spelling recall is supplied without the model (inferred,
  not measured).
- The gold harness drives `IAiRouter` single-shot and bypasses chunking, so the result does not automatically
  transfer to the chunked path of a long chapter.

**Methodology rule.** A single bake-off run cannot decide a model swap: two identical runs read "gemma4 beats
Dicta by 35%" and "a dead tie, Dicta 20 points better on recall". Run n>=5 per candidate and compare
distributions and spreads before changing any wired model. Most other model figures in these documents are
single-run point estimates.

## Cloud on the full gold and the tier decision (2026-07-29)

OpenRouter `google/gemma-4-31b-it` on the full `proofread-gold.json` (93 cases at that date), n=3 (min/median/max): F0.5
0.521/0.602/0.625, precision 48/59/61%, recall 65/70/75%, fp-rate 7/7/8%, overreach 0/4, $0.022 for the sweep.
This supersedes the 2026-06-20 subset figure above (precision 88%, recall 100%, overreach 0/2), which was a
small subset, not the full gold.

Against the local incumbent `gemma4:12b` (F0.5 0.332/0.353/0.387, precision 30/32/35%, recall 65/65/65%,
fp-rate 15/18/22%), F0.5, precision and false-positive rate each clear the bar (the margin matches or exceeds the
larger within-model spread) and recall is no loss. **Verdict: GO for a cloud tier on HEBREW Proofread**, shipped as
`Ai:FeatureModels:Proofread_thinking` for books that opt in; the bare `Proofread` key stays local for every
book. Caveats: the single-shot harness bypasses chunking and the `KtivMaleChecker` merge; cloud ran at the
harness's MaxTokens 2048 and local at NumPredict 4096, judged inert because realized cloud output was 24-61
tokens per case.

`Proofread_en` was never measured against cloud: NO-GO. That is why `Ai:FeatureModels:Proofread_en` must stay
fully configured even though it now equals the bare `Proofread` value: the language key outranks the tier key,
so it keeps English books local on the thinking tier.

## LineEdit RepeatPenalty 1.3 on gemma4:12b (2026-10-13)

1.3 was set for DictaLM-3.0, which looped for 335 s emitting ~10 identical suggestions plus `'לא,'` -> `'לא'`
punctuation noise before the JSON truncated mid-object. Re-measured on `gemma4:12b` through
`UnifiedAnalysisService.RunAsync` (shipped prompt, parse and anchoring, real router and Ollama), 1.3 vs 1.1,
n=16 runs each (4 passages x 4 reps: clean-he-01..03 from `linguistic-gold.json` plus one 142-word manuscript
excerpt), sequential on the 8 GB GPU: 0 repetition loops, 0 truncations (done_reason stop every run) and 0
wrapped-string replies at either value. Medians 1.3 vs 1.1: wall clock 13.6 s vs 13.4 s, generated tokens 142
vs 138, persisted suggestions 1 vs 1 (sums 32 vs 24), dropped by anchoring 0 vs 0 (sums 2 vs 1). The one
difference: at 1.1 the model emitted 7 echo suggestions (suggested equal to original, stripped by
`NormalizeLineEditSuggestions`) in 6 of 16 runs, against 0 at 1.3, and on the longest passage it persisted a
median 4.5 vs 5.5. So 1.3 stays, on modest evidence (n=4 per passage, counts not quality: no LineEdit gold
exists).

## Open question: the measured prompts are the CRLF form, Linux sends the LF form

The standing gold and gate numbers in this document and in `ANALYSIS_OUTPUT_REPAIR.md` were all measured on
Windows, against the CRLF form of the prompt templates, while a Linux build sends the LF form. A composed
prompt is mixed (the template contributes the source file's endings, the context preamble contributes bare
"\n"), so neither form is "the" prompt. `PromptFactoryByteIdentityPinTests` normalizes line endings before it
measures, so it cannot see a change that is purely line endings, and that is deliberate: git decides the
endings, not the prompt author. Whether the composed prompt should be normalized AT THE SOURCE, so the
deployed bytes match the measured ones, is unanswered. It is a behavior change that needs its own
re-measurement of the gold, not a cleanup edit.
