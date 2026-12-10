using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Xunit;
using Xunit.Abstractions;

namespace Pagedraft.Api.Tests.LanguageEngine;

/// <summary>
/// Runs the REAL proofread path over each gold case in proofread-gold.json and reports correction
/// precision, recall and false-positive rate. TestData/README.md holds the id-prefix convention and
/// "How to add a character-agreement case".
/// Drives PromptFactory + IAiRouter + the production SuggestionDiffService directly, because
/// UnifiedAnalysisService.RunAsync needs a DbContext and a persisted target; only persistence is skipped.
/// Prompt surfaces (see BuildGoldRequest): a register-less case sends the SHORT pipeline instruction
/// alone, which no production call site does (production always sends [context preamble] +
/// ProofreadHe/En + short); a case with a characterRegister rides that production long+short shape.
/// The two subsets are not comparable: report them separately.
/// Needs a live Ollama: when the endpoint is unreachable it logs and returns, so CI stays green.
/// </summary>
public class ProofreadQualityTests
{
    private readonly ITestOutputHelper _output;

    public ProofreadQualityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private const string OllamaBaseUrl = "http://localhost:11434";

    // OpenRouter base URL used when PROOFREAD_BAKEOFF_PROVIDER=OpenRouter. The OpenAiCompatibleProvider
    // reads it from Ai:Providers:OpenRouter:BaseUrl (we set it in the test DI). The API key comes from
    // config OR env AI_OPENROUTER_APIKEY — we set NO key here, so a cloud run with no env key is gated.
    // Mirrors LinguisticQualityTests.OpenRouterBaseUrl (the reference cloud bake-off implementation).
    private const string OpenRouterBaseUrl = "https://openrouter.ai/api/v1";

    // The single-model scorer's model: must equal Ai:FeatureModels:Proofread:Model in appsettings.json
    // (the harness wires its own config so a sweep can drive any model). HarnessConfigParityTests reads
    // this constant, hence `internal`, and goes red when a swap touches one side. It partly CPU-spills on
    // 8 GB VRAM, so the single-model Fact is slow.
    internal const string ProofreadModel = "gemma4:12b";

    // Env var (comma-separated) to override the bake-off model list WITHOUT recompiling.
    private const string BakeoffModelsEnvVar = "PROOFREAD_BAKEOFF_MODELS";

    // Env var to select the provider for the bake-off (default Ollama). Set to "OpenRouter" to test
    // cloud models — that route gates on the OpenRouter API key being present. Mirrors
    // LinguisticQualityTests.BakeoffProviderEnvVar. Un-prefixed entries in PROOFREAD_BAKEOFF_MODELS use
    // this provider as their default (a per-entry "anthropic:"/"openai:"/"openrouter:" prefix still wins).
    private const string BakeoffProviderEnvVar = "PROOFREAD_BAKEOFF_PROVIDER";

    // Cost control (cloud runs cost money, keep them small).
    // PROOFREAD_BAKEOFF_CASE_IDS: comma-separated gold ids. When set, the bake-off scores ONLY those
    // cases (file order preserved, unknown ids logged + ignored) so a CLOUD sweep runs a small,
    // representative subset instead of the whole gold file. PROOFREAD_BAKEOFF_MAX_CASES: an additional numeric
    // cap applied AFTER the id filter (0/unset = unlimited). Both apply to the bake-off ONLY; the
    // single-model local Fact still runs the full gold. Subsetting is always logged (no silent caps).
    private const string BakeoffCaseIdsEnvVar = "PROOFREAD_BAKEOFF_CASE_IDS";
    private const string BakeoffMaxCasesEnvVar = "PROOFREAD_BAKEOFF_MAX_CASES";

    // Env var to select WHICH gold file the bake-off scores (default the Hebrew gold). Set to
    // "proofread-gold-en.json" to score the English gold through the SAME scorer/columns
    // (precision/recall/fp-rate/overreach/F0.5) — no scoring-logic fork. Resolved + logged at the
    // call site (no silent default), mirroring the other PROOFREAD_BAKEOFF_* knobs.
    private const string BakeoffGoldEnvVar = "PROOFREAD_BAKEOFF_GOLD";
    private const string DefaultGoldFile = "proofread-gold.json";

    // Default bake-off shortlist: models actually pulled on the RTX 4070 laptop (~8 GB VRAM).
    // gemma4:12b (see ProofreadModel above) is the production default. DictaLM-3.0-12B
    // (hf.co/dicta-il/DictaLM-3.0-Nemotron-12B-Instruct-GGUF:latest) is neither the Proofread nor the
    // LineEdit model; it stays in the shortlist as the comparator. DictaLM tag is :latest
    // (the locally pulled tag). 24B models are intentionally EXCLUDED because they won't fit in 8 GB VRAM.
    private static readonly string[] DefaultBakeoffModels =
    {
        "gemma4:12b",
        "qwen3.5:9b",
        "qwen3.5:4b",
        "hf.co/dicta-il/DictaLM-3.0-Nemotron-12B-Instruct-GGUF:latest",
        "qwen2.5:14b"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    [Trait("Category", "LiveModel")]
    public async Task ProofreadQuality_RunGoldCases_ReportPrecisionRecallFalsePositive()
    {
        if (!await IsOllamaReachableAsync())
        {
            _output.WriteLine($"SKIPPED: Ollama not reachable at {OllamaBaseUrl}. " +
                              "This quality benchmark needs a live model; skipping so CI stays green.");
            return;
        }

        var goldFile = ResolveGoldFileName();
        _output.WriteLine($"Loading proofread gold: {goldFile} ({BakeoffGoldEnvVar} env)");
        var cases = LoadProofreadGold(goldFile);
        if (cases.Length == 0)
        {
            _output.WriteLine($"No gold cases in {goldFile}.");
            return;
        }

        // The provider/model this run ACTUALLY used, resolved through the same parser CreateRouter uses
        // rather than restated. ReportAndGateTheStandingFloor keys its assert-vs-report decision off
        // these two locals, so if this Fact ever gains a model override the gate follows it instead of
        // silently continuing to compare a different model's numbers against the standing bar.
        var model = ProofreadModel;
        var (provider, _) = ParseCandidate(model);
        var router = CreateRouter(model);
        // GUARD OFF, not the class default: this Fact measures the MODEL and gates against bars
        // measured before the shape guard existed. Argued in full on GoldScoringDiffService.
        var diff = GoldScoringDiffService();

        var records = await ScoreModelAsync(router, diff, cases, perCaseOutput: true);

        // ONE model pass, reported per PROMPT SURFACE. The gold file mixes two surfaces whose numbers
        // are not comparable (see GoldPromptSurface), so a single blended aggregate cannot be read as a
        // model figure and cannot be reproduced by a later run against a differently-composed file.
        var split = GoldPromptSurfaces.Split(records);

        if (split.ShortOnlyCases > 0)
        {
            WriteAggregateBlock(
                $"Aggregate: {GoldPromptSurfaces.Describe(GoldPromptSurface.ShortPipelineOnly)}",
                split.ShortOnlyCases, split.ShortOnly);
        }

        if (split.ProductionCases > 0)
        {
            WriteAggregateBlock(
                $"Aggregate: {GoldPromptSurfaces.Describe(GoldPromptSurface.ProductionLongPlusShort)}",
                split.ProductionCases, split.Production);
        }

        // The THIRD surface. No HebrewRegressionCase can ride it today - GoldPromptSurfaces.SurfaceOf
        // derives only the two single-shot surfaces from a gold row - so this block is unreachable from
        // this Fact. It is emitted anyway, unconditionally structured like its siblings, so that "every
        // aggregate states its surface" is true of the REPORT rather than of today's data: a chunked
        // record reaching this scorer later prints its own block instead of vanishing into ALL.
        if (split.ChunkedCases > 0)
        {
            WriteAggregateBlock(
                $"Aggregate: {GoldPromptSurfaces.Describe(GoldPromptSurface.ChunkedPerChunk)}",
                split.ChunkedCases, split.Chunked);
        }

        if (split.IsSingleSurface)
        {
            // Only one surface is populated, so the mixed block would be a duplicate of the block above
            // carrying a "mixed" label it does not deserve. Say why it is absent instead of printing it.
            _output.WriteLine("");
            _output.WriteLine($"(All {split.AllCases} scored cases ride ONE prompt surface, so there is no " +
                              "mixed-surface block: the aggregate above IS the whole run.)");
        }
        else
        {
            WriteAggregateBlock(
                "Aggregate: ALL cases, MIXED SURFACES - NOT a comparable figure (kept only for continuity " +
                "with older runs; read the two per-surface blocks above instead)",
                split.AllCases, split.All);
        }

        // THE STANDING FLOOR. Up to here this Fact is a reporting benchmark; from here it is also the
        // gold-surface half of ProofreadStandingFloor's gate. It still cannot fail for a
        // generic "model regression": it asserts ONLY when the run is on the provider/model the floor
        // was measured on AND on the gold file the bars were measured over, and reports otherwise.
        ReportAndGateTheStandingFloor(records, split, provider, model, goldFile);

        // Non-vacuity for everything above: the run scored the gold set at all.
        Assert.True(cases.Length > 0);
    }


    /// <summary>
    /// Report, and gate, the gold-surface half of <see cref="ProofreadStandingFloor"/>: plain aggregates
    /// over the records this Fact already produced, so no extra GPU time.
    /// Asserts only on the floor's measured provider/model AND the default gold file; otherwise reports.
    /// A model swap VOIDS the floor (<c>TheFloor_NamesTheShippedProofreadModel_*</c> goes red instead), and
    /// <c>PROOFREAD_BAKEOFF_GOLD</c> can point this at a gold with no <c>agree-*</c> cases. The bake-off
    /// Fact never reaches this. An errored case VOIDS its subset: <c>ScoreModelAsync</c> records a
    /// timeout as zero corrections, which reads exactly like "the model declined to correct".
    /// Unreached in CI, where the Fact skips on Ollama reachability (the local standing filter also excludes
    /// this namespace); the deterministic half that holds in CI is <c>ProofreadStandingFloorTests</c>.
    /// </summary>
    private void ReportAndGateTheStandingFloor(
        IReadOnlyList<GoldCaseScore> records, SurfaceSplitScores split,
        string provider, string model, string goldFile)
    {
        const string namePrefix = "agree-name-";
        const string registerPrefix = "agree-register-";
        const string preservePrefix = "agree-preserve-";

        var onMeasuredModel =
            string.Equals(provider, ProofreadStandingFloor.MeasuredOnProvider, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(model, ProofreadStandingFloor.MeasuredOnModel, StringComparison.Ordinal);
        var onMeasuredGold = string.Equals(goldFile, DefaultGoldFile, StringComparison.OrdinalIgnoreCase);
        var gating = onMeasuredModel && onMeasuredGold;

        _output.WriteLine("");
        _output.WriteLine($"=== STANDING FLOOR, gold surfaces (measured {ProofreadStandingFloor.MeasuredOn} on " +
                          $"{ProofreadStandingFloor.MeasuredOnProvider} / {ProofreadStandingFloor.MeasuredOnModel}) ===");
        _output.WriteLine($"this run: {provider} / {model} over {goldFile}");
        if (!gating)
        {
            _output.WriteLine(
                "REPORT ONLY - the floor is not in force for this run" +
                (onMeasuredModel ? "" : $" (model differs from {ProofreadStandingFloor.MeasuredOnModel}: " +
                                        "a swap VOIDS the floor, it does not regress it - re-measure)") +
                (onMeasuredGold ? "" : $" (gold file differs from {DefaultGoldFile}: the bars are shares " +
                                       "and counts over THAT corpus and mean nothing over another)") +
                ". Verdicts below are still printed, because a number nobody prints is a number nobody checks.");
        }

        var failures = new List<string>();
        var evaluated = 0;

        // Observations, one per wired bar. Every one is an aggregate over the records above.
        var observations = new Dictionary<string, double>(StringComparer.Ordinal);

        var name = Subset(records, namePrefix);
        var register = Subset(records, registerPrefix);
        var preserve = Subset(records, preservePrefix);

        if (Usable(name, namePrefix, failures) is ModelScore nameScore)
        {
            observations["agree-name.recall"] = nameScore.Recall;
            observations["agree-name.precision"] = nameScore.Precision;
            // SPURIOUS, by the scorer's own construction: it removes forbidden hits from the produced
            // pool first, then removes the expected matches, and calls whatever is left spurious. So
            // produced - matched - overreach is that leftover count exactly, not an approximation of it.
            observations["agree-name.spuriousEdits"] =
                nameScore.TotalProduced - nameScore.TotalMatched - nameScore.OverreachEdits;
        }

        if (Usable(register, registerPrefix, failures) is ModelScore registerScore)
            observations["agree-register.recall"] = registerScore.Recall;

        if (Usable(preserve, preservePrefix, failures) is ModelScore preserveScore)
        {
            // THE CASE RATE, not the edit count: the bar is "share of preservation cases producing >= 1
            // spurious edit". Deliberately NOT ModelScore.FalsePositiveRate, which counts cases that
            // produced ANY correction - a case whose only correction hit a forbidden span is an
            // overreach (its own bar, below) and must not also be booked as the punctuation tax.
            observations["agree-preserve.overCorrectionRate"] =
                preserve.Count(SpuriousEdits) / (double)preserve.Count;
            observations["agree-preserve.overreach"] = preserveScore.OverreachCaseHits;
            _output.WriteLine(
                $"    agree-preserve: {preserveScore.OverreachCaseHits} overreach case(s) of " +
                $"{preserveScore.OverreachCases} declaring a forbidden edit, over {preserve.Count} case(s)");
        }

        // legacy93 is a recall SHARE over a named corpus, so a corpus that changed size voids it even
        // though the bar's own number is untouched. Report the observation either way; refuse to
        // EVALUATE it against a bar it no longer describes.
        if (split.ShortOnlyCases != ProofreadStandingFloor.LegacyShortOnlyGoldCases)
        {
            var voided =
                $"BAR VOID legacy93.recall: measured over {split.ShortOnlyCases} register-less case(s), " +
                $"but the bar is a recall share over {ProofreadStandingFloor.LegacyShortOnlyGoldCases}. " +
                $"Observed recall {split.ShortOnly.Recall:P1} is not comparable to the 65.0% floor. " +
                "Re-measure and re-pin both, or restore the corpus.";
            _output.WriteLine(voided);
            if (gating) failures.Add(voided);
        }
        else
        {
            observations["legacy93.recall"] = split.ShortOnly.Recall;
        }

        // Every bar this harness OWNS is reported; a missing observation is itself a finding.
        foreach (var id in ProofreadStandingFloor.MetricEvaluators.GoldHarnessEvaluatedMetricIds)
        {
            var bar = ProofreadStandingFloor.Metric(id);
            if (!observations.TryGetValue(id, out var observed))
            {
                // Either a subset was unusable (already reported above with its cause) or a future
                // author added an id to the owner list without wiring an observation for it.
                _output.WriteLine($"  {id}: NO OBSERVATION this run - not evaluated.");
                continue;
            }

            var verdict = ProofreadStandingFloor.EvaluateMetric(bar, observed);
            evaluated++;
            var line =
                $"  {id} [{bar.Surface}] {bar.Subset}: observed {observed:F4} against " +
                $"{bar.Bound} {bar.Value:F4} {bar.Unit} -> {verdict}. {bar.Meaning}";
            _output.WriteLine(line);

            if (verdict == MetricVerdict.Regressed && gating) failures.Add("REGRESSED. " + line);
            if (verdict == MetricVerdict.ImprovedUpdateTheFloor)
                _output.WriteLine($"    ^ IMPROVED - the floor is now stale on {id}. Re-measure and re-pin " +
                                  "it, rather than leaving slack a later regression can hide inside.");
        }

        // The bars nothing can observe are named rather than omitted.
        foreach (var id in ProofreadStandingFloor.MetricEvaluators.UnevaluatedMetricIds)
        {
            var bar = ProofreadStandingFloor.Metric(id);
            _output.WriteLine(
                $"  {id} [{bar.Surface}] {bar.Subset}: NOT EVALUATED - recorded figure " +
                $"({bar.Bound} {bar.Value:F4} {bar.Unit}), no automated evaluator exists. {bar.Meaning}");
        }

        // The punctuation split: subset totals are observable, its per-phenomenon rows are not.
        foreach (var subset in new[] { namePrefix, registerPrefix, preservePrefix })
        {
            // The subset TOTAL, summed through PhenomenonEditsPerRun over the distinct phenomena the
            // split names for it. That total IS observable without a classifier (it is just the
            // subset's spurious-edit count), which is why it is reported while the rows are not.
            var recorded = ProofreadStandingFloor.PunctuationPhenomena
                .Where(p => string.Equals(p.Subset, subset, StringComparison.Ordinal))
                .Select(p => p.Phenomenon)
                .Distinct(StringComparer.Ordinal)
                .Sum(phenomenon => ProofreadStandingFloor.PhenomenonEditsPerRun(phenomenon, subset));
            var rows = Subset(records, subset);
            if (rows.Count == 0) continue;
            var observedSpurious = rows.Sum(SpuriousEditCount);
            var offendersObserved = rows.Where(SpuriousEdits).Select(r => r.Id)
                .OrderBy(s => s, StringComparer.Ordinal).ToArray();
            var offendersRecorded = ProofreadStandingFloor.OffendingGoldCaseIds(subset)
                .OrderBy(s => s, StringComparer.Ordinal).ToArray();
            _output.WriteLine(
                $"  punctuation split {subset}: observed {observedSpurious} spurious edit(s) this run " +
                $"against {recorded} recorded; offending rows observed [{string.Join(", ", offendersObserved)}] " +
                $"vs recorded [{string.Join(", ", offendersRecorded)}]. CHARACTERIZATION - the " +
                "per-phenomenon rows (gershayim-swap vs comma-insertion) have no classifier on this " +
                "surface and are NOT evaluated; see PunctuationPhenomena's remarks.");
        }

        Assert.True(failures.Count == 0,
            $"THE STANDING FLOOR DID NOT HOLD on the gold surfaces ({failures.Count} finding(s)). Each one " +
            "is a bar g1 measured on " + ProofreadStandingFloor.MeasuredOnProvider + " / " +
            ProofreadStandingFloor.MeasuredOnModel + " that this run no longer meets:\n\n  " +
            string.Join("\n\n  ", failures));

        // NON-VACUITY, and it is the assertion that matters most here: a gating run that evaluated
        // nothing must not read as a clean floor. Without this, an empty gold, a renamed id prefix or a
        // wholly errored pass would all produce "no failures" and look exactly like a green bar.
        if (gating)
        {
            Assert.True(evaluated > 0,
                "No gold-surface bar was evaluated against the standing floor, so 'no failures' above " +
                "means nothing. Either every agree-* subset was empty or errored, or the id prefixes the " +
                "bars name no longer match any gold row.");
            // The case this catches that `failures` cannot: an id sitting in the owner list with NO
            // observation wired for it. A void subset already produced a finding above, so reaching
            // here with failures empty and a short count means the harness CLAIMS a bar it never reads.
            Assert.True(evaluated == ProofreadStandingFloor.MetricEvaluators.GoldHarnessEvaluatedMetricIds.Count,
                $"Only {evaluated} of " +
                $"{ProofreadStandingFloor.MetricEvaluators.GoldHarnessEvaluatedMetricIds.Count} bars this " +
                "harness OWNS were evaluated, with nothing reported as void. Some bar is listed in " +
                "GoldHarnessEvaluatedMetricIds without an observation being computed for it above, so " +
                "the floor claims a consumer it does not have. A partial gate must not report as a whole one.");
        }


        static IReadOnlyList<GoldCaseScore> Subset(IEnumerable<GoldCaseScore> all, string prefix) =>
            all.Where(r => r.Id.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

        // produced - matched - overreach: see the agree-name.spuriousEdits comment above.
        static int SpuriousEditCount(GoldCaseScore r) => r.Produced - r.Matched - r.OverreachEdits;
        static bool SpuriousEdits(GoldCaseScore r) => SpuriousEditCount(r) > 0;

        // A subset is usable only if it is POPULATED and CLEAN. Empty means the bar's id prefix matches
        // nothing (a renamed corpus, or the English gold); errored means at least one case produced
        // nothing for transport reasons, which is indistinguishable from the model declining and so
        // voids precision and recall alike. Both are reported as findings rather than skipped quietly.
        ModelScore? Usable(IReadOnlyList<GoldCaseScore> subset, string prefix, List<string> into)
        {
            if (subset.Count == 0)
            {
                var msg = $"BARS VOID for '{prefix}': the gold file being scored ({goldFile}) has no case " +
                          "with that id prefix, so every bar over that subset is unmeasurable. On the " +
                          "English gold this is expected and the floor is not in force.";
                _output.WriteLine(msg);
                if (gating) into.Add(msg);
                return null;
            }

            var score = GoldPromptSurfaces.Aggregate(subset);
            if (score.Errors > 0)
            {
                var msg = $"BARS VOID for '{prefix}': {score.Errors} of {subset.Count} case(s) errored or " +
                          "timed out. A failed case is scored as zero produced corrections, which is " +
                          "byte-identical to 'the model declined to correct', so no precision or recall " +
                          "verdict may be drawn from this subset. Fix the transport and re-measure.";
                _output.WriteLine(msg);
                if (gating) into.Add(msg);
                return null;
            }

            return score;
        }
    }

    /// <summary>
    /// Bake-off runner: score the gold set against EACH model in a configurable list and emit a
    /// per-model quality+latency table. Models come from the <c>PROOFREAD_BAKEOFF_MODELS</c> env var
    /// (comma-separated) or a sensible default shortlist when unset, so the list can change WITHOUT
    /// recompiling. Modeled on HebrewRegressionTests.BenchmarkRegression_RunAllCases_ReportLatency.
    ///
    /// SKIP-BY-DEFAULT: if Ollama is unreachable the test returns (passes). RESILIENT: if a single
    /// model errors or isn't pulled, its row is recorded as NA and the loop CONTINUES — one missing
    /// model never aborts the whole run. Run with:
    ///   dotnet test --filter "FullyQualifiedName~ProofreadQuality_ModelBakeoff"
    /// </summary>
    [Fact]
    [Trait("Category", "LiveModel")]
    public async Task ProofreadQuality_ModelBakeoff_ReportTable()
    {
        var defaultProvider = ResolveBakeoffProvider();
        var models = ResolveBakeoffModels();
        var parsed = models.Select(m => ParseCandidate(m, defaultProvider)).ToArray();

        // Skip-gate by provider mix:
        //  - OpenRouter (cloud): needs an API key. Skip the whole sweep ONLY when EVERY candidate is
        //    OpenRouter and no key is present (nothing else to run). A MIXED list still runs its local Ollama
        //    / other-cloud rows and records NA for the unkeyed OpenRouter ones - same as a missing
        //    Anthropic/OpenAI key, which yields an NA row rather than blocking the sweep.
        //  - Ollama (local): needs a live server. If EVERY candidate is Ollama and Ollama is down there is
        //    nothing to run -> skip. If a cloud candidate is present, proceed even with Ollama down.
        if (ShouldSkipForMissingOpenRouterKey(parsed, OpenRouterKeyPresent()))
        {
            _output.WriteLine("SKIPPED: every candidate is OpenRouter but no API key found " +
                              "(env AI_OPENROUTER_APIKEY or config Ai:Providers:OpenRouter:ApiKey). " +
                              "Skipping the cloud bake-off so CI stays green.");
            return;
        }
        var allOllama = parsed.All(p => p.Provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase));
        if (allOllama && !await IsOllamaReachableAsync())
        {
            _output.WriteLine($"SKIPPED: Ollama not reachable at {OllamaBaseUrl} and all candidates are Ollama. " +
                              "This bake-off needs a live model; skipping so CI stays green.");
            return;
        }

        var goldFile = ResolveGoldFileName();
        _output.WriteLine($"Loading proofread gold: {goldFile} ({BakeoffGoldEnvVar} env)");
        var cases = LoadProofreadGold(goldFile);
        if (cases.Length == 0)
        {
            _output.WriteLine($"No gold cases in {goldFile}.");
            return;
        }
        // COST CONTROL: subset the gold for cloud runs (PROOFREAD_BAKEOFF_CASE_IDS / _MAX_CASES). Always
        // logged inside ApplyCaseSubset so a capped run never silently reads as full coverage.
        cases = ApplyCaseSubset(cases);
        if (cases.Length == 0)
        {
            _output.WriteLine("No gold cases left after applying PROOFREAD_BAKEOFF_CASE_IDS / " +
                              "PROOFREAD_BAKEOFF_MAX_CASES. Nothing to run.");
            return;
        }

        // GUARD OFF, not the class default: a bake-off compares MODELS, so it must see each model's raw
        // output. Argued in full on GoldScoringDiffService.
        var diff = GoldScoringDiffService();

        _output.WriteLine($"=== Proofread model bake-off ({cases.Length} gold cases, {models.Length} models, default provider={defaultProvider}) ===");
        _output.WriteLine($"Model list source: {(Environment.GetEnvironmentVariable(BakeoffModelsEnvVar) is { Length: > 0 } ? BakeoffModelsEnvVar + " env var" : "built-in default shortlist")}");
        if (Environment.GetEnvironmentVariable(BakeoffCaseIdsEnvVar) is { Length: > 0 } ids)
            _output.WriteLine($"Case subset ({BakeoffCaseIdsEnvVar}): {ids}");
        var clean = cases.Count(c => c.ShouldHaveNoChanges == true);
        var overreach = cases.Count(c => (c.ForbiddenCorrections?.Length ?? 0) > 0);
        // Prompt-surface composition of the scored set, derived from the same condition BuildGoldRequest
        // branches on. The table columns aggregate BOTH surfaces (they are the mixed figure), so the
        // split has to be on the same line an operator reads the composition off.
        var shortOnlyCases = GoldPromptSurfaces.OnSurface(cases, GoldPromptSurface.ShortPipelineOnly).Length;
        var productionCases = cases.Length - shortOnlyCases;
        _output.WriteLine($"Gold composition: {clean} no-change, {overreach} overreach-guarded, {cases.Length - clean} with expected corrections; " +
                          $"prompt surfaces {shortOnlyCases} short-pipeline-only + {productionCases} production long+short " +
                          "(NOT comparable to each other - see TestData/README.md, \"The prompt-surface split\").");
        _output.WriteLine("");

        const int modelCol = 64;
        // 'overreach' = forbidden-edit cases tripped / cases that declare a forbidden edit (the PRECISION
        // GATE signal: a meaning-changing rewrite of the right word). Lower is better; 0/N is ideal.
        _output.WriteLine($"{"model".PadRight(modelCol)} {"prec",7} {"recall",7} {"fp-rate",8} {"overreach",10} {"f0.5",7} {"errors",7} {"total ms",10} {"ms/case",9} {"$cost",9}  status");
        _output.WriteLine(new string('-', modelCol + 7 + 7 + 8 + 10 + 7 + 7 + 10 + 9 + 9 + 14));

        var rows = new List<BakeoffRow>();
        foreach (var (provider, model) in parsed)
        {
            // Label: "provider:model" for cloud candidates, bare model tag for Ollama.
            var label = CandidateLabel(provider, model);
            string status = "ok";
            SurfaceSplitScores? split = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // Set BOTH Ai:DefaultModel and Ai:FeatureModels:Proofread so the router resolves to
                // this provider/model. Critically, DefaultModel == the model under test means
                // OllamaProvider's 404-retry-with-default cannot silently substitute a working model
                // for a missing one, so a missing model surfaces as an error (recorded NA) instead of
                // a false success. For cloud providers a missing API key throws and is recorded NA too.
                var router = CreateRouter(provider, model);
                // ONE pass per model; the per-surface aggregates come from partitioning its per-case
                // records, so ranking on a subset costs nothing extra in GPU time.
                var records = await ScoreModelAsync(router, diff, cases, perCaseOutput: false);
                split = GoldPromptSurfaces.Split(records);
            }
            catch (Exception ex)
            {
                // One model failing (not pulled, OOM, missing key, etc.) must NOT abort the bake-off.
                status = "NA: " + FirstLine(ex.Message);
            }
            sw.Stop();

            if (split is { } sp)
            {
                // Table columns keep reporting the WHOLE scored set (the mixed figure, unchanged), while
                // the row also carries the ranking corpus the Winner hint is computed on: the short-only
                // subset, the surface every prior model verdict for this file was measured on. When that
                // subset is empty (an id-subset run, or the English gold) the hint falls back to the whole
                // set, which is then a single surface anyway.
                var s = sp.All;
                var rank = shortOnlyCases > 0 ? sp.ShortOnly : sp.All;
                var cost = EstimateBakeoffCost(model, s.InputTokens, s.OutputTokens);
                rows.Add(new BakeoffRow(label, s.Precision, s.Recall, s.FalsePositiveRate,
                    sw.ElapsedMilliseconds, sw.ElapsedMilliseconds * 1.0 / cases.Length, status, Ok: true,
                    RankPrecision: rank.Precision, RankRecall: rank.Recall));
                // A model that completed every gold case but had some cases time out is flagged so
                // its precision/recall is read with the right caveat. Cloud rows also surface token
                // totals (Ollama reports none) so the $cost column can be sanity-checked.
                var rowStatus = s.Errors > 0 ? $"ok ({s.Errors} case(s) timed out/errored)" : status;
                if (s.InputTokens > 0 || s.OutputTokens > 0)
                    rowStatus += $" [in {s.InputTokens} / out {s.OutputTokens} tok]";
                var overreachCol = s.OverreachCases > 0
                    ? $"{s.OverreachCaseHits}/{s.OverreachCases}"
                    : "-";
                _output.WriteLine(
                    $"{Truncate(label, modelCol).PadRight(modelCol)} " +
                    $"{s.PrecisionDisplay("P0"),7} " +
                    $"{s.Recall.ToString("P0", CultureInfo.InvariantCulture),7} " +
                    $"{s.FalsePositiveRate.ToString("P0", CultureInfo.InvariantCulture),8} " +
                    $"{overreachCol,10} " +
                    $"{s.F0Point5.ToString("F3", CultureInfo.InvariantCulture),7} " +
                    $"{s.Errors,7} " +
                    $"{sw.ElapsedMilliseconds,10} " +
                    $"{sw.ElapsedMilliseconds * 1.0 / cases.Length,9:F0} " +
                    $"{(cost > 0 ? "$" + cost.ToString("F4", CultureInfo.InvariantCulture) : "-"),9}  {rowStatus}");
            }
            else
            {
                rows.Add(new BakeoffRow(label, 0, 0, 0, sw.ElapsedMilliseconds,
                    sw.ElapsedMilliseconds * 1.0 / cases.Length, status, Ok: false,
                    RankPrecision: 0, RankRecall: 0));
                _output.WriteLine(
                    $"{Truncate(label, modelCol).PadRight(modelCol)} " +
                    $"{"-",7} {"-",7} {"-",8} {"-",10} {"-",7} {"-",7} {sw.ElapsedMilliseconds,10} {"-",9} {"-",9}  {status}");
            }
        }

        // Winner hint (INFORMATIONAL only, not a pass/fail gate): highest recall among models that
        // produced any matches; ties broken by higher precision then lower latency.
        //
        // RANKED ON ONE SURFACE, NOT ON THE MIXED SET. The table's columns aggregate both prompt
        // surfaces, but a ranking read off a mixed corpus is not reproducible by a later run against a
        // differently-composed file, and every historical Proofread verdict for this gold was taken on
        // the SHORT-only surface. So the hint ranks on the short-only subset whenever it is populated,
        // and says so. When it is empty (an id-subset run selecting only register-carrying cases, or the
        // English gold, where no case carries a register) there is only one surface present and the hint
        // ranks on the whole scored set, again saying so.
        var rankCorpus = shortOnlyCases > 0
            ? $"{shortOnlyCases}-case short-pipeline-only subset"
            : $"{cases.Length}-case {(productionCases > 0 ? "production long+short" : "scored")} set";
        var winner = rows
            .Where(r => r.Ok && r.RankRecall > 0)
            .OrderByDescending(r => r.RankRecall)
            .ThenByDescending(r => r.RankPrecision)
            .ThenBy(r => r.TotalMs)
            .FirstOrDefault();

        _output.WriteLine("");
        if (winner is not null)
        {
            _output.WriteLine($"[informational] Winner hint (highest recall on the {rankCorpus}): {winner.Model} " +
                              $"- recall {winner.RankRecall.ToString("P0", CultureInfo.InvariantCulture)}, " +
                              $"precision {winner.RankPrecision.ToString("P0", CultureInfo.InvariantCulture)}, " +
                              $"{winner.MsPerCase:F0} ms/case. Those two figures are for the ranking corpus; the " +
                              "table's columns are the MIXED all-cases aggregate. Verify against the full table; not a gate.");
        }
        else
        {
            _output.WriteLine($"[informational] No model produced a non-zero recall on the {rankCorpus} " +
                              "(or all models were NA). No winner hint; inspect the table and ensure the models are pulled.");
        }

        // Reporting benchmark, not a quality gate — assert only that the run iterated the model list.
        Assert.True(models.Length > 0);
    }

    /// <summary>
    /// Build the <see cref="AiRequest"/> for one gold case, in one of two shapes:
    /// (1) no <c>characterRegister</c>: <c>Instruction</c> stays NULL, so the router sends the short
    /// <c>PromptFactory.GetPrompt(Proofread, lang)</c> instruction ALONE. Keep it: every number on those
    /// cases was measured this way, though production never sends it (see the class summary).
    /// (2) with a register (<c>agree-*</c>): the production <c>BuildProofreadChunkPrompt</c>, which
    /// <c>UnifiedAnalysisService.RunProofreadChunkedAsync</c> also calls, so the register block and the
    /// ProofreadHe/En body that explains it cannot drift; a register block without that body would score
    /// zero regardless of the model. The router appends the short instruction (Proofread is not in
    /// <c>ShouldUseUnifiedInstructionVerbatim</c>). Pinned by ProofreadAgreementGoldTests.
    /// </summary>
    internal static AiRequest BuildGoldRequest(HebrewRegressionCase c)
    {
        string? instruction = null;
        if (c.CharacterRegister is { Length: > 0 } entries)
        {
            instruction = new PromptFactory().BuildProofreadChunkPrompt(
                c.Language,
                new CharacterRegister { Characters = entries },
                overlapPrefix: null);
        }

        return new AiRequest
        {
            InputText = c.Input,
            Instruction = instruction,
            TaskType = AiTaskType.Proofread,
            Language = c.Language,
            SourceId = c.Id
        };
    }

    /// <summary>
    /// Score one model over the gold set: drives the real proofread path (prompt + router + production
    /// diff) per case. Shared by the single-model scorer and the bake-off. When
    /// <paramref name="perCaseOutput"/> is true, prints a per-case line.
    /// Returns one <see cref="GoldCaseScore"/> per case, not an aggregate: the gold mixes prompt surfaces
    /// (<see cref="GoldPromptSurface"/>) whose numbers are not comparable, and <c>GoldPromptSurfaces.Split</c>
    /// derives every per-surface aggregate from this ONE model pass instead of one GPU pass per subset.
    /// </summary>
    private async Task<List<GoldCaseScore>> ScoreModelAsync(
        IAiRouter router, SuggestionDiffService diff, HebrewRegressionCase[] cases, bool perCaseOutput)
    {
        // One record per case. Overreach: a case may declare forbiddenCorrections, meaning-changing
        // rewrites the model must NOT make. GoldCaseScore.OverreachEdits counts every produced
        // correction that hit a forbidden edit; DeclaresForbidden / OverreachHit distinguish cases that
        // declared a forbidden edit from those that tripped at least one. This is the
        // precision/false-positive term that captures changing the RIGHT word to a WRONG
        // (meaning-changing) replacement, which the loose location-only matcher alone would otherwise
        // credit as a correct fix.
        var records = new List<GoldCaseScore>(cases.Length);

        if (perCaseOutput)
        {
            _output.WriteLine("=== Proofread quality per-case ===");
            _output.WriteLine($"{"id",-12} {"expected",8} {"produced",8} {"matched",8}  note");
        }

        foreach (var c in cases)
        {
            var expected = c.ExpectedCorrections ?? Array.Empty<ProofreadCorrection>();
            var forbidden = c.ForbiddenCorrections ?? Array.Empty<ProofreadCorrection>();
            var expectsNoChanges = c.ShouldHaveNoChanges == true;
            var surface = GoldPromptSurfaces.SurfaceOf(c);

            int produced;
            int matched;
            var caseInputTokens = 0;   // counted even on a later failure: the call already happened
            var caseOutputTokens = 0;  // and the provider already billed it
            var caseOverreach = 0;                    // produced corrections that hit a forbidden edit
            var missedDetail = new List<string>();   // expected corrections with no produced match
            var spuriousDetail = new List<string>();  // produced corrections matching no expected one
            var overreachDetail = new List<string>(); // produced corrections that are forbidden (overreach)
            try
            {
                var request = BuildGoldRequest(c);

                var response = await router.CompleteAsync(request);
                caseInputTokens = response.InputTokens ?? 0;
                caseOutputTokens = response.OutputTokens ?? 0;
                // Use the PRODUCTION sanitizer so the eval measures the exact corrected text
                // UnifiedAnalysisService feeds to the diff (UnifiedAnalysisService.RunAsync calls
                // SanitizeResponse(response.Content ?? "") for the non-chunked Proofread path).
                var correctedText = UnifiedAnalysisService.SanitizeResponse(response.Content ?? string.Empty);
                if (string.IsNullOrWhiteSpace(correctedText))
                    correctedText = c.Input; // production falls back to input when the model echoes/empties

                // Extract corrections using the production proofread diff.
                var producedSuggestions = diff.ComputeProofreadSuggestions(c.Input, correctedText);
                produced = producedSuggestions.Count;

                // Match a produced correction to an expected one when they describe the SAME edit.
                // A correction is identified by BOTH its erroneous span (original) and its replacement
                // (suggested). Matching on suggested-text alone is too strict: word-level diffs and
                // whole-phrase gold spans differ in granularity (e.g. doubled-word "בה בה"→"בה",
                // stray-space-before-period "מסמיקה ."→"מסמיקה."), so a real correction is counted as
                // a miss. We accept a match when EITHER the normalized original OR the normalized
                // suggested span lines up (niqqud-/whitespace-tolerant), which credits the same edit
                // regardless of where the diff drew the word boundary.
                var producedUnmatched = producedSuggestions.ToList();

                // OVERREACH FIRST: pull out any produced correction that hits a forbidden edit BEFORE
                // matching expected. This is what makes the scorer penalize a meaning-changing rewrite of
                // the RIGHT word: case (b) עתון→עתונות produces the right ORIGINAL span (עתון) but a wrong,
                // meaning-changing replacement (עתונות, the press) instead of the ktiv fix (עיתון). The
                // loose location-only matcher (CorrectionsMatch: origP == origE) would otherwise credit
                // that as a correct fix. By removing forbidden edits from the pool first, the wrong edit
                // is NOT eligible to satisfy the expected ktiv correction (so recall is not falsely
                // inflated) AND it is counted as an overreach (a precision/false-positive signal). A
                // forbidden entry with an empty Suggested matches ANY replacement at that span ("must not
                // touch this span at all"), covering case (a)'s רגשית→<anything>.
                foreach (var f in forbidden)
                {
                    var fOrig = NormalizeForMatch(f.Original);
                    var fSug = NormalizeForMatch(f.Suggested);
                    var fIdx = producedUnmatched.FindIndex(s => ForbiddenMatch(
                        NormalizeForMatch(s.OriginalText), NormalizeForMatch(s.SuggestedText), fOrig, fSug));
                    if (fIdx >= 0)
                    {
                        var hit = producedUnmatched[fIdx];
                        caseOverreach++;
                        overreachDetail.Add($"[{hit.OriginalText} → {hit.SuggestedText}]");
                        producedUnmatched.RemoveAt(fIdx);
                    }
                }

                matched = 0;
                foreach (var e in expected)
                {
                    var expOrig = NormalizeForMatch(e.Original);
                    var expSug = NormalizeForMatch(e.Suggested);
                    var idx = producedUnmatched.FindIndex(s => CorrectionsMatch(
                        NormalizeForMatch(s.OriginalText), NormalizeForMatch(s.SuggestedText), expOrig, expSug));
                    if (idx >= 0)
                    {
                        matched++;
                        producedUnmatched.RemoveAt(idx);
                    }
                    else
                    {
                        missedDetail.Add($"[{e.Original} → {e.Suggested}]");
                    }
                }
                foreach (var s in producedUnmatched)
                    spuriousDetail.Add($"[{s.OriginalText} → {s.SuggestedText}]");
            }
            catch (Exception ex)
            {
                // PER-CASE RESILIENCE: one slow/cold-start case hitting HttpClient.Timeout (or any
                // other failure) must NOT abort the whole model. Count it as an error, treat it as
                // zero produced corrections, and CONTINUE so the model still gets a full row.
                if (perCaseOutput)
                    _output.WriteLine($"{c.Id,-12} {expected.Length,8} {"ERR",8} {"-",8}  ERROR: {FirstLine(ex.Message)}");
                // Expected corrections still count toward recall denominator (a timed-out case is a
                // miss, not an exclusion), so record them but produce nothing. A no-change case that
                // produced nothing is NOT a false positive.
                records.Add(new GoldCaseScore(
                    c.Id, surface,
                    Expected: expected.Length,
                    Produced: 0,
                    Matched: 0,
                    NoChangeCase: expectsNoChanges,
                    NoChangeWithCorrection: false,
                    Errored: true,
                    InputTokens: caseInputTokens,
                    OutputTokens: caseOutputTokens,
                    OverreachEdits: 0,
                    DeclaresForbidden: forbidden.Length > 0,
                    OverreachHit: false));
                continue;
            }

            records.Add(new GoldCaseScore(
                c.Id, surface,
                Expected: expected.Length,
                Produced: produced,
                Matched: matched,
                NoChangeCase: expectsNoChanges,
                NoChangeWithCorrection: expectsNoChanges && produced > 0,
                Errored: false,
                InputTokens: caseInputTokens,
                OutputTokens: caseOutputTokens,
                OverreachEdits: caseOverreach,
                DeclaresForbidden: forbidden.Length > 0,
                OverreachHit: caseOverreach > 0));

            if (perCaseOutput)
            {
                var note = expectsNoChanges
                    ? (produced > 0 ? "shouldHaveNoChanges → FALSE POSITIVE" : "shouldHaveNoChanges → clean")
                    : "";
                if (missedDetail.Count > 0)
                    note += (note.Length > 0 ? " " : "") + "MISSED " + string.Join(",", missedDetail);
                if (spuriousDetail.Count > 0)
                    note += (note.Length > 0 ? " " : "") + "SPURIOUS " + string.Join(",", spuriousDetail);
                if (overreachDetail.Count > 0)
                    note += (note.Length > 0 ? " " : "") + "OVERREACH " + string.Join(",", overreachDetail);
                _output.WriteLine($"{c.Id,-12} {expected.Length,8} {produced,8} {matched,8}  {note}");
            }
        }

        return records;
    }

    /// <summary>
    /// Print one aggregate block. Every metric line is printed in EACH block, so a per-surface block
    /// is a full report rather than a summary of one. <paramref name="title"/> states which corpus the numbers came from.
    /// </summary>
    private void WriteAggregateBlock(string title, int caseCount, ModelScore score)
    {
        _output.WriteLine("");
        _output.WriteLine($"=== {title} ===");
        _output.WriteLine($"Cases:                 {caseCount}");
        _output.WriteLine($"Expected corrections:  {score.TotalExpected}");
        _output.WriteLine($"Produced corrections:  {score.TotalProduced}");
        _output.WriteLine($"Matched corrections:   {score.TotalMatched}");
        _output.WriteLine($"Errored/timed-out:     {score.Errors}");
        _output.WriteLine($"Precision:             {score.PrecisionDisplay("P1")}");
        _output.WriteLine($"Recall:                {score.Recall.ToString("P1", CultureInfo.InvariantCulture)}");
        _output.WriteLine($"No-change cases:       {score.NoChangeCases}");
        _output.WriteLine($"  with a correction:   {score.NoChangeWithCorrection}");
        _output.WriteLine($"False-positive rate:   {score.FalsePositiveRate.ToString("P1", CultureInfo.InvariantCulture)}");
        _output.WriteLine($"Overreach edits:       {score.OverreachEdits} (meaning-changing rewrites the model must NOT make)");
        _output.WriteLine($"Overreach cases:       {score.OverreachCaseHits} of {score.OverreachCases} cases that declare a forbidden edit");
        _output.WriteLine($"Overreach rate:        {score.OverreachRate.ToString("P1", CultureInfo.InvariantCulture)}");
    }

    /// <summary>Resolve the bake-off model list from the env var (comma-separated) or the default shortlist.</summary>
    private static string[] ResolveBakeoffModels()
    {
        var raw = Environment.GetEnvironmentVariable(BakeoffModelsEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultBakeoffModels;
        var models = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return models.Length > 0 ? models : DefaultBakeoffModels;
    }

    /// <summary>Resolve the bake-off default provider from the env var; defaults to Ollama.</summary>
    private static string ResolveBakeoffProvider()
    {
        var raw = Environment.GetEnvironmentVariable(BakeoffProviderEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? "Ollama" : raw.Trim();
    }

    /// <summary>
    /// Resolve WHICH gold file the bake-off scores from <c>PROOFREAD_BAKEOFF_GOLD</c>; defaults to the
    /// Hebrew gold (<c>proofread-gold.json</c>). Set to <c>proofread-gold-en.json</c> to score the
    /// English gold through the same scorer. The resolved name is logged at the call site (no silent default).
    /// </summary>
    private static string ResolveGoldFileName()
    {
        var raw = Environment.GetEnvironmentVariable(BakeoffGoldEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? DefaultGoldFile : raw.Trim();
    }

    /// <summary>True when an OpenRouter API key is reachable (env AI_OPENROUTER_APIKEY).</summary>
    private static bool OpenRouterKeyPresent()
        => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AI_OPENROUTER_APIKEY"));

    /// <summary>
    /// Whether the WHOLE bake-off must be skipped for a missing OpenRouter key. Only when EVERY candidate is
    /// OpenRouter (so there is genuinely nothing else to run). A MIXED list is NOT skipped: its non-OpenRouter
    /// rows (local Ollama, other cloud) still run while the unkeyed OpenRouter rows record NA via the
    /// per-candidate try/catch.
    /// </summary>
    internal static bool ShouldSkipForMissingOpenRouterKey(
        IReadOnlyList<(string Provider, string Model)> parsed, bool openRouterKeyPresent)
    {
        if (openRouterKeyPresent || parsed.Count == 0) return false;
        return parsed.All(p => p.Provider.Equals("OpenRouter", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Cost-control subset for the bake-off: when PROOFREAD_BAKEOFF_CASE_IDS is set, keep only those gold
    /// ids (file order preserved; unknown ids logged + ignored). Then, if PROOFREAD_BAKEOFF_MAX_CASES &gt; 0,
    /// cap the result to that many cases. Both are logged so a capped CLOUD run never silently reads as
    /// full coverage. With neither set, returns the full set unchanged.
    /// </summary>
    private HebrewRegressionCase[] ApplyCaseSubset(HebrewRegressionCase[] cases)
    {
        var selected = cases;

        var idsRaw = Environment.GetEnvironmentVariable(BakeoffCaseIdsEnvVar);
        if (!string.IsNullOrWhiteSpace(idsRaw))
        {
            var wanted = idsRaw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            selected = cases.Where(c => wanted.Contains(c.Id)).ToArray();
            var missing = wanted
                .Where(w => !cases.Any(c => string.Equals(c.Id, w, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            _output.WriteLine($"[subset] {BakeoffCaseIdsEnvVar} -> {selected.Length}/{cases.Length} cases selected by id." +
                              (missing.Count > 0 ? $" Unknown ids ignored: {string.Join(", ", missing)}." : ""));
        }

        var maxRaw = Environment.GetEnvironmentVariable(BakeoffMaxCasesEnvVar);
        if (int.TryParse(maxRaw, out var max) && max > 0 && selected.Length > max)
        {
            _output.WriteLine($"[subset] {BakeoffMaxCasesEnvVar}={max} caps {selected.Length} -> {max} cases " +
                              $"(cost control; the remaining {selected.Length - max} are NOT run).");
            selected = selected.Take(max).ToArray();
        }

        return selected;
    }

    private static string FirstLine(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var i = s.IndexOfAny(new[] { '\r', '\n' });
        return i >= 0 ? s[..i] : s;
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "…";

    /// <summary>
    /// Aggregated per-model score; derived rates are computed lazily.
    /// <c>GoldPromptSurfaces.Aggregate</c> over the FULL per-case record set
    /// produces exactly the scorer's running totals. It is <c>internal</c> (not private)
    /// only so the surface aggregation, and its deterministic tests, can build and read one.
    /// Every derived rate guards its denominator, so an EMPTY subset yields 0.0 / "n/a", never NaN.
    /// </summary>
    internal readonly record struct ModelScore(
        int TotalExpected, int TotalProduced, int TotalMatched, int NoChangeCases, int NoChangeWithCorrection,
        int Errors, int InputTokens, int OutputTokens,
        int OverreachEdits, int OverreachCases, int OverreachCaseHits)
    {
        public double Precision => TotalProduced > 0 ? (double)TotalMatched / TotalProduced : 0.0;
        public double Recall => TotalExpected > 0 ? (double)TotalMatched / TotalExpected : 0.0;
        public double FalsePositiveRate => NoChangeCases > 0 ? (double)NoChangeWithCorrection / NoChangeCases : 0.0;
        /// <summary>Fraction of forbidden-edit cases on which the model made the meaning-changing rewrite.</summary>
        public double OverreachRate => OverreachCases > 0 ? (double)OverreachCaseHits / OverreachCases : 0.0;
        // F-beta with beta=0.5 — weights precision 2x over recall; 0 when both are 0. This is the precision-gate ranking metric.
        public double F0Point5 => (0.25 * Precision + Recall) > 0 ? (1.25 * Precision * Recall) / (0.25 * Precision + Recall) : 0.0;
        /// <summary>Precision formatted for display; "n/a" when nothing was produced (rate is undefined).</summary>
        public string PrecisionDisplay(string format) =>
            TotalProduced > 0 ? Precision.ToString(format, CultureInfo.InvariantCulture) : "n/a";
    }

    /// <summary>
    /// One printed table row. <c>Precision</c>/<c>Recall</c>/<c>FalsePositiveRate</c> are the MIXED
    /// all-cases figures the table columns show; <c>RankPrecision</c>/<c>RankRecall</c> are the same
    /// metrics restricted to the single-surface corpus the Winner hint ranks on (see the hint's
    /// comment). They are equal whenever the scored set rides one surface.
    /// </summary>
    private sealed record BakeoffRow(
        string Model, double Precision, double Recall, double FalsePositiveRate,
        long TotalMs, double MsPerCase, string Status, bool Ok,
        double RankPrecision, double RankRecall);

    // Cloud-model pricing (USD per 1M tokens, input/output) for the bake-off $cost column.
    // Ollama (local) and unknown models have no entry -> cost prints blank/0. OpenRouter ids are keyed by
    // their full id (provider/model). The gemma-4-31b-it rate is an APPROXIMATE OpenRouter list price for
    // a sanity-check magnitude only (the subset run is ~13 short cases, so the true spend is sub-cent
    // regardless) — verify against the live OpenRouter pricing page before relying on the figure.
    private static readonly Dictionary<string, (decimal InputPerM, decimal OutputPerM)> ModelPricing =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-opus-4-8"] = (5m, 25m),
            ["claude-sonnet-4-6"] = (3m, 15m),
            ["claude-haiku-4-5"] = (1m, 5m),
            ["claude-fable-5"] = (10m, 50m),
            ["gpt-5.5"] = (5m, 30m),
            ["gpt-5.4"] = (2.5m, 15m),
            ["gpt-5"] = (0.625m, 5m),
            ["gpt-5.4-nano"] = (0.20m, 1.25m),
            // From the OpenRouter catalog (GET /api/v1/models): google/gemma-4-31b-it prices
            // prompt 0.00000014 and completion 0.0000004 per token, i.e. $0.14 / $0.40 per 1M.
            // Re-verify if the sweep ever ranks models on cost: list prices move.
            ["google/gemma-4-31b-it"] = (0.14m, 0.40m)
        };

    /// <summary>Approx USD cost for a model's token totals; 0 when the model has no price entry (Ollama/unknown).</summary>
    private static decimal EstimateBakeoffCost(string model, int inputTokens, int outputTokens)
    {
        if (!ModelPricing.TryGetValue(model, out var price)) return 0m;
        return (inputTokens / 1_000_000m) * price.InputPerM + (outputTokens / 1_000_000m) * price.OutputPerM;
    }


    internal static string NormalizeForMatch(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        // Trim, collapse whitespace, and strip Hebrew cantillation te'amim (U+0591–U+05AF) and niqqud
        // points (U+05B0–U+05BD, U+05BF rafe, U+05C1 shin dot, U+05C2 sin dot, U+05C4 upper dot,
        // U+05C5 lower dot, U+05C7 qamats qatan) so a model that returns vocalized text still matches
        // an unvocalized gold span and vice versa.  Hebrew PUNCTUATION code points are intentionally
        // excluded so punctuation corrections are not normalized away: U+05BE maqaf, U+05C0 paseq,
        // U+05C3 sof pasuq, U+05C6 nun hafukha.
        var stripped = Regex.Replace(s, "[\u0591-\u05AF\u05B0-\u05BD\u05BF\u05C1\u05C2\u05C4\u05C5\u05C7]", string.Empty);
        return Regex.Replace(stripped.Trim(), @"\s+", " ");
    }

    /// <summary>
    /// True when a produced correction (origP→sugP) describes the same edit as an expected one
    /// (origE→sugE). We credit a match when EITHER endpoint aligns: the suggested replacements are
    /// equal, OR the original erroneous spans are equal, OR one original span contains the other
    /// (the word-level diff may emit a sub-span of the gold's whole-phrase original, or vice versa).
    /// Endpoint comparisons use the niqqud-/whitespace-normalized strings already passed in.
    /// </summary>
    private static bool CorrectionsMatch(string origP, string sugP, string origE, string sugE)
    {
        if (sugP.Length > 0 && sugP == sugE) return true;
        if (origP.Length > 0 && origP == origE) return true;
        // Span-granularity tolerance: a single-word produced original inside the gold's multi-word
        // original (e.g. produced "בה"→"" inside gold "בה בה"→"בה"), or the reverse.
        if (origP.Length > 0 && origE.Length > 0 &&
            (origE.Contains(origP, StringComparison.Ordinal) || origP.Contains(origE, StringComparison.Ordinal)))
            return true;
        return false;
    }

    /// <summary>
    /// True when a produced correction (origP→sugP) is the forbidden/overreach edit (origF→sugF). The
    /// original spans must align as in CorrectionsMatch (equal OR one contains the other). A non-empty
    /// forbidden SUGGESTED must also line up with the replacement (only that rewrite trips, e.g.
    /// עתון→עתונות); an empty one trips on ANY edit at the span.
    /// </summary>
    /// <remarks>
    /// Substring tolerance lets a badly chosen forbidden span fire on a legitimate edit elsewhere in the
    /// input and silently under-count recall. The span rules that prevent it are in TestData/README.md
    /// ("The forbidden-span rules"), enforced over every gold file by
    /// <c>ProofreadAgreementGoldTests.ForbiddenSpans*</c>. They hold only while produced spans stay
    /// token-scoped: if a model emits clause-level spans, tighten this to token-boundary comparison,
    /// knowing it invalidates every overreach figure recorded under the substring semantics.
    /// </remarks>
    internal static bool ForbiddenMatch(string origP, string sugP, string origF, string sugF)
    {
        // Must be the same erroneous location.
        var originAligns = (origP.Length > 0 && origP == origF) ||
            (origP.Length > 0 && origF.Length > 0 &&
             (origF.Contains(origP, StringComparison.Ordinal) || origP.Contains(origF, StringComparison.Ordinal)));
        if (!originAligns)
            return false;

        // Empty forbidden suggested → forbid ANY edit at this span.
        if (sugF.Length == 0)
            return true;

        // Otherwise the produced replacement must be the specific forbidden (meaning-changing) one.
        return sugP.Length > 0 &&
            (sugP == sugF || sugF.Contains(sugP, StringComparison.Ordinal) || sugP.Contains(sugF, StringComparison.Ordinal));
    }


    /// <summary>
    /// Load + deserialize a proofread gold file from <c>TestData/{fileName}</c>. Defaults to the Hebrew
    /// gold (<c>proofread-gold.json</c>) so the regression/quality callers are unchanged; the bake-off
    /// passes a name resolved from <c>PROOFREAD_BAKEOFF_GOLD</c> (e.g. <c>proofread-gold-en.json</c>).
    /// <c>internal static</c> so the deterministic English-gold smoke test can reuse this exact loader
    /// (same path + deserializer) instead of duplicating the JSON config.
    /// </summary>
    internal static HebrewRegressionCase[] LoadProofreadGold(string fileName = DefaultGoldFile)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", fileName);
        if (!File.Exists(path))
            return Array.Empty<HebrewRegressionCase>();
        var json = File.ReadAllText(path);
        var cases = JsonSerializer.Deserialize<HebrewRegressionCase[]>(json, JsonOptions);
        return cases ?? Array.Empty<HebrewRegressionCase>();
    }


    /// <summary>
    /// The reachability skip-gate, shared with the other live harnesses in this namespace (
    /// <c>ChunkedAgreementLiveTests</c>) so every live test skips on the SAME probe rather than on a
    /// look-alike that could disagree about whether the server is up.
    /// </summary>
    internal static async Task<bool> IsOllamaReachableAsync()
    {
        // Probe both the configured host and the explicit IPv4 loopback: .NET's "localhost"
        // can resolve to ::1 (IPv6) while Ollama binds 127.0.0.1, which would otherwise make a
        // reachable server look down and skip the run unnecessarily.
        if (await ProbeAsync(OllamaBaseUrl)) return true;
        if (!OllamaBaseUrl.Contains("127.0.0.1") &&
            await ProbeAsync(OllamaBaseUrl.Replace("localhost", "127.0.0.1")))
            return true;
        return false;
    }

    private static async Task<bool> ProbeAsync(string baseUrl)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var resp = await client.GetAsync($"{baseUrl}/api/tags", cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // Known provider prefixes. We only treat a candidate as provider-prefixed when it begins with one
    // of these (case-insensitive) so Ollama tags that contain a colon (e.g. "qwen3.5:9b") are NEVER
    // misread as "qwen3.5" provider + "9b" model. Maps the lowercased prefix to its canonical name.
    private static readonly Dictionary<string, string> KnownProviderPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["anthropic"] = "Anthropic",
        ["openai"] = "OpenAI",
        ["openrouter"] = "OpenRouter",
        ["ollama"] = "Ollama"
    };

    /// <summary>
    /// Split a bake-off candidate entry into (provider, model). An entry is only treated as
    /// provider-prefixed when it starts with a KNOWN provider prefix followed by a colon
    /// ("anthropic:", "openai:", "openrouter:", "ollama:"), in which case we split on the FIRST colon.
    /// Otherwise the whole entry is a model tag for <paramref name="defaultProvider"/> (default Ollama).
    /// A bare Ollama tag may itself contain a colon (e.g. "qwen3.5:9b"); an OpenRouter id uses slashes
    /// and may carry a variant suffix (e.g. "google/gemma-4-31b-it", "...:free") — both stay intact
    /// because neither leading token is a known provider prefix.
    /// </summary>
    private static (string Provider, string Model) ParseCandidate(string entry, string defaultProvider = "Ollama")
    {
        var trimmed = entry.Trim();
        var colon = trimmed.IndexOf(':');
        if (colon > 0)
        {
            var prefix = trimmed[..colon];
            if (KnownProviderPrefixes.TryGetValue(prefix, out var canonical))
            {
                var model = trimmed[(colon + 1)..].Trim();
                return (canonical, model);
            }
        }
        return (defaultProvider, trimmed);
    }

    /// <summary>Human-readable bake-off row label: "provider:model" for cloud, bare model for Ollama.</summary>
    private static string CandidateLabel(string provider, string model)
        => provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase) ? model : $"{provider}:{model}";

    /// <summary>
    /// The suggestion diff every gold score is extracted with, and the one place its shape-guard posture
    /// is decided. Not <c>new SuggestionDiffService()</c>: the <c>HebrewStyleOptions</c> class default
    /// ships <c>DropOrthographicallyImpossibleSuggestions = true</c>.
    /// Guard OFF on purpose: this harness measures the MODEL. Every score is read off what the model
    /// proposed and compared across models and against bars set before the guard existed; a layer that
    /// deletes a model's most impossible output would invisibly flatter the worst candidate.
    /// <c>HebrewOrthographyShapeGuardTests</c> prove the guard inert only on the gold's IDEAL outputs,
    /// never on a live response. Posture pinned by <c>MeasurementHarnessGuardPostureTests</c>.
    /// </summary>
    internal static SuggestionDiffService GoldScoringDiffService() =>
        new(new Pagedraft.Api.Services.Analysis.Hebrew.HebrewStyleOptions
        {
            DropOrthographicallyImpossibleSuggestions = false
        });


    private static IAiRouter CreateRouter(string entry)
    {
        var (provider, model) = ParseCandidate(entry);
        return CreateRouter(provider, model);
    }

    /// <summary>
    /// The <c>Ai:ProviderSettings</c> map the bake-off DI installs: the shipped <c>Ollama_Proofread</c> /
    /// <c>OpenRouter_Proofread</c> values, each family on its own output knob (NumPredict for Ollama,
    /// MaxTokens for the OpenAI-compatible families). <c>internal</c> so <c>HarnessConfigParityTests</c>
    /// pins this very dictionary against appsettings instead of a restated copy that could drift.
    /// Keep the output cap at production's 4096: num_predict is a stop condition, and a repetition loop
    /// runs to 4096 in production, so a lower cap would under-report that instability.
    /// </summary>
    internal static Dictionary<string, ProviderTuningOptions> BuildHarnessProviderSettings(string provider)
    {
        var proofreadTuning = new ProviderTuningOptions { Temperature = 0.2, NumPredict = 4096 };
        var settings = new Dictionary<string, ProviderTuningOptions>(StringComparer.OrdinalIgnoreCase)
        {
            ["Ollama_Proofread"] = proofreadTuning
        };
        if (!provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase))
        {
            // Shipped OpenRouter_Proofread is { Temperature 0.2, MaxTokens 4096, NumCtx 4096 } —
            // byte-identical to what is written here, so this is production fidelity, not a thumb on
            // the scale. RepeatPenalty is deliberately NOT mirrored: the OpenAI-compatible payload has
            // no such field, so writing one would be dead config that reads as configured. Both
            // halves of that claim — the identity AND the deliberate omission — are pinned by
            // HarnessConfigParityTests.
            settings[$"{provider}_Proofread"] = new ProviderTuningOptions
            {
                Temperature = proofreadTuning.Temperature,
                MaxTokens = proofreadTuning.NumPredict,
                NumCtx = proofreadTuning.NumCtx
            };
        }
        return settings;
    }

    /// <summary>
    /// The live router wiring, shared with <c>ChunkedAgreementLiveTests</c>. It is
    /// <c>internal</c> for the same reason <see cref="BuildHarnessProviderSettings"/> is: a second
    /// harness that re-wired its own DI would be measuring a DIFFERENT provider tuning than the gold
    /// numbers it is being compared against, and the divergence would be invisible. One wiring, one
    /// tuning.
    /// </summary>
    internal static IAiRouter CreateRouter(string provider, string model)
    {
        // Override Ai:DefaultProvider/DefaultModel AND Ai:FeatureModels:Proofread in the SAME in-memory
        // builder the router resolves through, so the proofread task routes to `provider`/`model`.
        // DefaultModel is also set (in both IConfiguration and AiOptions) so OllamaProvider's
        // 404-retry-with-default can't silently fall back to a different, working model when `model`
        // isn't pulled. Cloud providers read their API key from config OR env var (AI_ANTHROPIC_APIKEY /
        // AI_OPENAI_APIKEY / AI_OPENROUTER_APIKEY) — we deliberately set NO key here, so a cloud run with
        // no env key throws InvalidOperationException, which the bake-off records as an NA row. The
        // OpenRouter BaseUrl is wired so OpenAiCompatibleProvider can resolve its endpoint in the test DI.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:DefaultProvider"] = provider,
                ["Ai:Providers:Ollama:BaseUrl"] = OllamaBaseUrl,
                ["Ai:Providers:OpenRouter:BaseUrl"] = OpenRouterBaseUrl,
                ["Ai:DefaultModel"] = model,
                ["Ai:FeatureModels:Proofread:Provider"] = provider,
                ["Ai:FeatureModels:Proofread:Model"] = model
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging(b => b.AddProvider(NullLoggerProvider.Instance));
        // Bake-off timeout: the production OllamaProvider resolves its HttpClient via
        // _httpFactory.CreateClient("Ollama") and uses whatever Timeout this named client carries.
        // Production reads it from Ai:Providers:Ollama:TimeoutMinutes (Program.cs), but this harness builds
        // its own ServiceCollection and does NOT bind that key, so the timeout must be set here directly.
        // The default 2-minute timeout lets a single slow cold-start/CPU-spill case fail the whole model
        // row. Raise to 10 minutes
        // for the test harness ONLY (production wiring in Program.cs is untouched).
        services.AddHarnessHttpClients(TimeSpan.FromMinutes(10));
        services.Configure<AiOptions>(opts =>
        {
            opts.DefaultProvider = provider;
            opts.DefaultModel = model;
            opts.FeatureModels = new Dictionary<string, FeatureModelOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["Proofread"] = new FeatureModelOptions { Provider = provider, Model = model }
            };
            opts.ProviderSettings = BuildHarnessProviderSettings(provider);
        });
        services.AddSingleton<PromptFactory>();
        services.AddSingleton<IReadOnlyDictionary<string, IAiAnalysisProvider>>(sp =>
        {
            var c = sp.GetRequiredService<IConfiguration>();
            var opts = sp.GetRequiredService<IOptions<AiOptions>>();
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            // Register ALL providers (keyed case-insensitively) so the bake-off can drive any of them;
            // the router selects by the Proofread feature provider. Cloud providers throw at call time
            // if their API key is absent — that surfaces as an NA row, not a registration failure.
            // OpenRouter uses the generic OpenAiCompatibleProvider with provider name "OpenRouter"
            // (mirrors LinguisticQualityTests so the cloud bake-off path is identical across harnesses).
            var dict = new Dictionary<string, IAiAnalysisProvider>(StringComparer.OrdinalIgnoreCase)
            {
                ["Ollama"] = new OllamaProvider(factory, c, opts),
                ["Anthropic"] = new AnthropicProvider(factory, c, opts),
                ["OpenAI"] = new OpenAiProvider(factory, c, opts),
                ["OpenRouter"] = new OpenAiCompatibleProvider("OpenRouter", factory, c, opts)
            };
            return dict;
        });
        services.AddSingleton<IAiRouter, AiRouter>();

        var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<IAiRouter>();
    }
}
