using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

// Aliases, not an import of Pagedraft.Api.Tests.LanguageEngine (the namespace the standing filter
// excludes): this file sits outside it on purpose. Same convention as ProofreadAgreementGoldTests.
using ProofreadQualityTests = Pagedraft.Api.Tests.LanguageEngine.ProofreadQualityTests;
using HebrewRegressionCase = Pagedraft.Api.Tests.LanguageEngine.HebrewRegressionCase;
using GoldPromptSurface = Pagedraft.Api.Tests.LanguageEngine.GoldPromptSurface;
using GoldPromptSurfaces = Pagedraft.Api.Tests.LanguageEngine.GoldPromptSurfaces;
using GoldCaseScore = Pagedraft.Api.Tests.LanguageEngine.GoldCaseScore;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Deterministic, model-free gate on the standing proofread floor. The floor's other consumers are
/// live-GPU tests that skip by default, so this class (with ProofreadStandingFloorRetiredInterventionTests)
/// is what notices the floor going stale, losing a fixture, naming a gold row that no longer exists, or
/// following a model swap. It pins the floor's data validity, the three-surface partition of the corpus
/// (each chunked fixture's declared surface against the routing rule), each surface's composed-prompt
/// features, the floor's arithmetic ties to the gold, and the decision function in both directions.
///
/// Every "no offenders" assertion first proves its population non-empty: <c>LoadProofreadGold</c>
/// returns an EMPTY array, not a throw, when the JSON is missing from the output directory.
///
/// Past the ~700-line ceiling on purpose, like <see cref="ProofreadAgreementGoldTests"/>: everything
/// guards one artifact through one gold loader, and splitting data validity from the decision function
/// would separate the proof that the numbers are real from the proof that they are acted on.
/// </summary>
public class ProofreadStandingFloorTests
{
    private const string NamePrefix = "agree-name-";
    private const string RegisterPrefix = "agree-register-";
    private const string PreservePrefix = "agree-preserve-";

    private static HebrewRegressionCase[] LoadGold()
    {
        var gold = ProofreadQualityTests.LoadProofreadGold();
        Assert.True(gold.Length > 0,
            "proofread-gold.json loaded as an EMPTY array. LoadProofreadGold returns Array.Empty rather " +
            "than throwing when the file is missing from the output directory, so every gold-keyed " +
            "assertion in this class would pass by iterating nothing.");
        return gold;
    }

    private static HebrewRegressionCase[] Bucket(string prefix) =>
        LoadGold().Where(c => c.Id.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

    /// <summary>
    /// THE FLOOR COVERS THE CORPUS, IN BOTH DIRECTIONS. A fixture with no floor entry is measured
    /// against nothing; a floor entry naming no fixture is a bar nobody can cross. Both are silent.
    /// </summary>
    [Fact]
    public void TheFloor_CoversEveryChunkedFixture_AndNamesNoFixtureThatDoesNotExist()
    {
        var fixtures = ChunkedAgreementFixtures.All;
        Assert.NotEmpty(fixtures);
        Assert.NotEmpty(ProofreadStandingFloor.ChunkedAgreement);

        var fixtureIds = fixtures.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var floorIds = ProofreadStandingFloor.ChunkedAgreement.Select(e => e.FixtureId).ToArray();

        Assert.Equal(floorIds.Length, floorIds.Distinct(StringComparer.Ordinal).Count());

        var unmeasured = fixtureIds.Except(floorIds, StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        Assert.True(unmeasured.Length == 0,
            "These chunked fixtures have NO standing floor entry, so a run of them is measured against " +
            "nothing and neither a regression nor a fix would be visible: " + string.Join(", ", unmeasured));

        var orphans = floorIds.Except(fixtureIds, StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        Assert.True(orphans.Length == 0,
            "These floor entries name a fixture that no longer exists, so the bar they set can never be " +
            "measured: " + string.Join(", ", orphans));

        // ...and ForFixture resolves every one of them (it throws rather than returning null).
        Assert.All(fixtures, f => Assert.Equal(f.Id, ProofreadStandingFloor.ForFixture(f.Id).FixtureId));
    }

    /// <summary>
    /// Both outcome classes must be populated, or the KnownDefect semantics go untested against real
    /// data. The outcome must also match the measured numbers: every fixture measured with zero spread
    /// (0/15 or 15/15), so a partial floor such as 9/15 is not a shape this corpus has, and allowing one
    /// would turn "passes" into "passes often enough", which n=15 on one case cannot support.
    /// </summary>
    [Fact]
    public void EveryFloorEntry_IsWellFormed_AndBothOutcomeClassesArePopulated()
    {
        var entries = ProofreadStandingFloor.ChunkedAgreement;
        Assert.NotEmpty(entries);

        var defects = new List<string>();
        foreach (var e in entries)
        {
            if (e.MeasuredRuns < ProofreadStandingFloor.SingleCaseMinimumRuns)
                defects.Add($"{e.FixtureId}: measured over {e.MeasuredRuns} run(s), below the " +
                            $"n>={ProofreadStandingFloor.SingleCaseMinimumRuns} single-case rule this corpus " +
                            "inherits (each fixture IS one case)");
            if (e.MeasuredHits < 0 || e.MeasuredHits > e.MeasuredRuns)
                defects.Add($"{e.FixtureId}: {e.MeasuredHits} hits over {e.MeasuredRuns} runs is outside " +
                            "its own denominator");
            if (e.Outcome == FloorOutcome.ExpectedPass && e.MeasuredHits != e.MeasuredRuns)
                defects.Add($"{e.FixtureId}: tagged ExpectedPass but measured {e.MeasuredHits}/{e.MeasuredRuns}");
            if (e.Outcome == FloorOutcome.KnownDefect && e.MeasuredHits != 0)
                defects.Add($"{e.FixtureId}: tagged KnownDefect but measured {e.MeasuredHits}/{e.MeasuredRuns}");
            if (e.OverCorrectionsPerRunMean < 0)
                defects.Add($"{e.FixtureId}: negative over-correction mean");
            if (e.Meaning.Trim().Length < 60)
                defects.Add($"{e.FixtureId}: the Meaning is too short to say what a movement would mean; " +
                            "a bar without a reason is a number nobody can act on");
        }

        Assert.True(defects.Count == 0, string.Join("\n  ", defects));

        // NON-VACUITY for the two-sided semantics: the corpus holds both classes.
        Assert.Contains(entries, e => e.Outcome == FloorOutcome.ExpectedPass);
        Assert.Contains(entries, e => e.Outcome == FloorOutcome.KnownDefect);
        Assert.Equal(2, entries.Count(e => e.Outcome == FloorOutcome.KnownDefect));
        Assert.Equal(2, entries.Count(e => e.Outcome == FloorOutcome.ExpectedPass));
    }

    /// <summary>
    /// The floor records its model as a LITERAL rather than aliasing the shipped constant, so this fails
    /// when they diverge: a model swap does not regress the floor, it VOIDS it. The fix is to re-measure
    /// and rewrite the floor with the new model's numbers, never to edit the literal to turn this green.
    /// </summary>
    [Fact]
    public void TheFloor_NamesTheShippedProofreadModel_AndItsProviderAndDate()
    {
        Assert.Equal(ProofreadQualityTests.ProofreadModel, ProofreadStandingFloor.MeasuredOnModel);
        Assert.Equal("Ollama", ProofreadStandingFloor.MeasuredOnProvider);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", ProofreadStandingFloor.MeasuredOn);
        Assert.Equal(15, ProofreadStandingFloor.SingleCaseMinimumRuns);
        Assert.Equal(5, ProofreadStandingFloor.PunctuationMeasuredRuns);
    }

    /// <summary>
    /// The published per-chunk prompt count is sum(realized chunk count) x n, recomputed through the REAL
    /// chunker: a fixture that changes length, and so chunk count, makes the published figure wrong.
    /// </summary>
    [Fact]
    public void ThePublishedPerChunkPromptCount_IsWhatTheRealChunkerImplies()
    {
        var chunksPerRepetition = ChunkedAgreementFixtures.All
            .Sum(f => ChunkedAgreementHarness.Chunk(f).Count);
        Assert.True(chunksPerRepetition > 0, "the chunker produced no chunks at all");

        Assert.Equal(
            ProofreadStandingFloor.PerChunkPromptsCaptured,
            chunksPerRepetition * ProofreadStandingFloor.SingleCaseMinimumRuns);
    }

    /// <summary>
    /// One standing case: its id, the surface it rides, and which corpus it came from. The two corpora
    /// are stored separately (gold rows are single-shot cases in JSON; chunked cases are multi-chunk
    /// chapters driven through <c>RunAsync</c>, which <c>BuildGoldRequest</c> cannot compose), but they
    /// are tagged from ONE surface vocabulary, so they can be partitioned together.
    /// </summary>
    private static IReadOnlyList<(string Id, GoldPromptSurface Surface, string Corpus)> StandingCorpus() =>
        LoadGold()
            .Select(c => (c.Id, GoldPromptSurfaces.SurfaceOf(c), "proofread-gold.json"))
            .Concat(ChunkedAgreementFixtures.All
                .Select(f => (f.Id, f.Surface, "ChunkedAgreementFixtures")))
            .ToArray();

    /// <summary>
    /// The three surfaces are not comparable, so every case is tagged with one, all three are
    /// populated, and ids stay unique ACROSS the two corpora so an id-keyed report cannot conflate them.
    /// Aggregating through the real <c>Split</c> must put every record in exactly one per-surface
    /// bucket: a surface added to the enum but not to the split would show up only in the mixed ALL
    /// block, the silent mixing the split exists to prevent.
    /// </summary>
    [Fact]
    public void TheStandingCorpus_SpansAllThreeSurfaces_AndEveryCaseLandsInExactlyOneBucket()
    {
        var corpus = StandingCorpus();
        Assert.NotEmpty(corpus);

        // Ids unique across BOTH corpora (the chunked ids mirror the gold's agree-* naming on purpose).
        var ids = corpus.Select(c => c.Id).ToArray();
        var collisions = ids.GroupBy(i => i, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToArray();
        Assert.True(collisions.Length == 0,
            "An id occurs in BOTH standing corpora, so any id-keyed report would conflate a gold row " +
            "with a chunked fixture: " + string.Join(", ", collisions));

        // All three surfaces populated - otherwise "three non-comparable surfaces" is aspirational.
        foreach (var surface in GoldPromptSurfaces.AllSurfaces)
        {
            Assert.True(corpus.Any(c => c.Surface == surface),
                $"NO standing case rides {surface}, so every per-surface claim about it is vacuous " +
                $"({GoldPromptSurfaces.Describe(surface)})");
        }
        Assert.Equal(3, GoldPromptSurfaces.AllSurfaces.Count);

        // A PARTITION: the per-surface counts sum to the whole corpus, so nothing is double-counted and
        // nothing falls out of every bucket.
        Assert.Equal(corpus.Count, GoldPromptSurfaces.AllSurfaces.Sum(s => corpus.Count(c => c.Surface == s)));

        // ...and the REAL aggregator agrees, which is what an actual report would read.
        var split = GoldPromptSurfaces.Split(corpus.Select(c => SurfaceOnlyRecord(c.Id, c.Surface)).ToArray());
        Assert.Equal(corpus.Count, split.AllCases);
        Assert.Equal(corpus.Count, split.ShortOnlyCases + split.ProductionCases + split.ChunkedCases);
        Assert.Equal(3, split.PopulatedSurfaces);
        Assert.False(split.IsSingleSurface);
        foreach (var surface in GoldPromptSurfaces.AllSurfaces)
            Assert.Equal(corpus.Count(c => c.Surface == surface), split.On(surface).Cases);
    }

    /// <summary>
    /// A chunked fixture's surface is DECLARED, so it is checked against the ROUTING RULE (word count
    /// against the language-keyed chunk target), the chunked counterpart of
    /// <c>ProofreadAgreementGoldTests.PromptSurfacePredicate_AgreesWithBuildGoldRequest_ForEveryGoldCase</c>.
    /// A fixture that crosses the threshold fails here instead of changing regime under its old label
    /// and its old floor.
    /// </summary>
    [Fact]
    public void EveryChunkedFixture_DeclaresTheSurfaceTheRoutingRuleActuallyGivesIt()
    {
        var disagreements = new List<string>();
        var checkedFixtures = 0;

        foreach (var f in ChunkedAgreementFixtures.All)
        {
            checkedFixtures++;
            var derived = GoldPromptSurfaces.DerivedSurfaceOf(f);
            if (derived != f.Surface)
            {
                disagreements.Add(
                    $"{f.Id}: declares {f.Surface} but the routing rule gives {derived} " +
                    $"({ChunkedAgreementHarness.WordCount(ChunkedAgreementHarness.ProductionTargetText(f))} " +
                    $"words against a {ChunkedAgreementHarness.ChunkTargetWordsFor(f)}-word target)");
            }
        }

        Assert.True(checkedFixtures > 0, "no fixture was checked");
        Assert.True(disagreements.Count == 0,
            "A chunked fixture's DECLARED prompt surface has drifted from the surface the routing rule " +
            "actually gives it, so its standing floor is a bar for a regime it no longer rides:\n  " +
            string.Join("\n  ", disagreements));

        // BOTH derived values occur, otherwise the derivation is only exercised in one direction.
        Assert.Contains(ChunkedAgreementFixtures.All, f => GoldPromptSurfaces.DerivedSurfaceOf(f) == GoldPromptSurface.ChunkedPerChunk);
        Assert.Contains(ChunkedAgreementFixtures.All, f => GoldPromptSurfaces.DerivedSurfaceOf(f) == GoldPromptSurface.ProductionLongPlusShort);

        // ...and every floor entry inherits its fixture's surface rather than restating one.
        Assert.All(ProofreadStandingFloor.ChunkedAgreement,
            e => Assert.Equal(ChunkedAgreementFixtures.ById(e.FixtureId).Surface, e.Surface));
    }

    /// <summary>
    /// Each surface's distinguishing feature, on real composed requests:
    ///  - SHORT PIPELINE ONLY: <c>Instruction</c> is null, so the router sends the short instruction alone.
    ///  - PRODUCTION LONG+SHORT: one call, a <c>[CHARACTER_REGISTER]</c> block, no
    ///    <c>[CONTEXT_BEFORE]</c>, input not wrapped.
    ///  - CHUNKED PER-CHUNK: several calls, a register block on each, a <c>[CONTEXT_BEFORE]</c> overlap
    ///    on every call after the first, input wrapped in <c>[TEXT_TO_CORRECT]</c>. The overlap and the
    ///    wrapping are what make chunked numbers non-comparable to single-shot ones.
    /// </summary>
    [Fact]
    public async Task TheThreeSurfaces_ComposeThreeDistinguishablePrompts()
    {
        // --- short pipeline only (a gold row with no register) ---
        var shortOnly = LoadGold()
            .Where(c => GoldPromptSurfaces.SurfaceOf(c) == GoldPromptSurface.ShortPipelineOnly)
            .ToArray();
        Assert.NotEmpty(shortOnly);
        Assert.All(shortOnly, c => Assert.Null(ProofreadQualityTests.BuildGoldRequest(c).Instruction));

        // --- production long+short (a gold row with a register, and the chunked corpus's control) ---
        var production = LoadGold()
            .Where(c => GoldPromptSurfaces.SurfaceOf(c) == GoldPromptSurface.ProductionLongPlusShort)
            .ToArray();
        Assert.NotEmpty(production);
        Assert.All(production, c =>
        {
            var request = ProofreadQualityTests.BuildGoldRequest(c);
            Assert.NotNull(request.Instruction);
            Assert.Contains("[CHARACTER_REGISTER]", request.Instruction!, StringComparison.Ordinal);
            // Checked on the INPUT, never the instruction: the ProofreadHe body names [TEXT_TO_CORRECT]
            // in its own prose, so its absence there is not what marks an unwrapped input.
            Assert.Equal(c.Input, request.InputText);
            Assert.DoesNotContain(RecordingChunkRouter.TextToCorrectOpen, request.InputText, StringComparison.Ordinal);
        });

        var control = ChunkedAgreementFixtures.Control;
        Assert.Equal(GoldPromptSurface.ProductionLongPlusShort, control.Surface);
        var controlRun = await ChunkedAgreementHarness.RunAsync(control);
        Assert.False(controlRun.RanChunked);
        var controlCall = Assert.Single(controlRun.Calls);
        Assert.True(controlCall.HasCharacterRegisterBlock);
        Assert.Null(controlCall.OverlapPrefix);
        Assert.DoesNotContain(RecordingChunkRouter.TextToCorrectOpen, controlCall.WrappedInputText,
            StringComparison.Ordinal);

        // --- chunked per-chunk ---
        var chunkedFixtures = ChunkedAgreementFixtures.All
            .Where(f => f.Surface == GoldPromptSurface.ChunkedPerChunk)
            .ToArray();
        Assert.NotEmpty(chunkedFixtures);

        var overlapCarryingCalls = 0;
        foreach (var f in chunkedFixtures)
        {
            var run = await ChunkedAgreementHarness.RunAsync(f);
            Assert.True(run.RanChunked, $"{f.Id}: did not take the chunked route");
            Assert.True(run.Calls.Count > 1, $"{f.Id}: a one-call run is not the chunked surface");

            for (var i = 0; i < run.Calls.Count; i++)
            {
                var call = run.Calls[i];
                Assert.True(call.HasCharacterRegisterBlock, $"{f.Id} chunk {i}: no register block");
                Assert.Contains(RecordingChunkRouter.TextToCorrectOpen, call.WrappedInputText,
                    StringComparison.Ordinal);

                // The overlap is what a first chunk cannot have and every later chunk does.
                if (i == 0)
                    Assert.Null(call.OverlapPrefix);
                else
                {
                    Assert.NotNull(call.OverlapPrefix);
                    overlapCarryingCalls++;
                }
            }
        }

        // NON-VACUITY: "every later chunk has an overlap" is not satisfied by there being no later chunks.
        Assert.True(overlapCarryingCalls > 0, "no chunk carried a [CONTEXT_BEFORE] overlap");
    }

    /// <summary>
    /// A phenomenon row with edits names at least one gold row, a row with zero edits names none, and
    /// every preservation-subset offender is a <c>shouldHaveNoChanges</c> case, which is what makes an
    /// edit there spurious by definition rather than by judgement.
    /// </summary>
    [Fact]
    public void ThePunctuationSplit_NamesOnlyRealGoldRows_AndItsZeroRowsNameNone()
    {
        var gold = LoadGold();
        var byId = gold.ToDictionary(c => c.Id, StringComparer.Ordinal);
        Assert.NotEmpty(ProofreadStandingFloor.PunctuationPhenomena);

        var defects = new List<string>();
        var namedRows = 0;

        foreach (var p in ProofreadStandingFloor.PunctuationPhenomena)
        {
            if (p.EditsPerRun < 0)
                defects.Add($"{p.Subset}/{p.Phenomenon}: negative edits per run");
            if (p.EditsPerRun == 0 && p.GoldCaseIds.Count > 0)
                defects.Add($"{p.Subset}/{p.Phenomenon}: measured 0 edits per run but names " +
                            $"{p.GoldCaseIds.Count} gold row(s); a zero row must name none");
            if (p.EditsPerRun > 0 && p.GoldCaseIds.Count == 0)
                defects.Add($"{p.Subset}/{p.Phenomenon}: measured {p.EditsPerRun} edit(s) per run but " +
                            "names no gold row, so the claim cannot be audited or re-measured");
            if (p.Surface != GoldPromptSurface.ProductionLongPlusShort)
                defects.Add($"{p.Subset}/{p.Phenomenon}: the punctuation split was measured on the " +
                            $"production long+short surface, not on {p.Surface}");

            foreach (var id in p.GoldCaseIds)
            {
                namedRows++;
                if (!byId.TryGetValue(id, out var c))
                {
                    defects.Add($"{p.Subset}/{p.Phenomenon}: names gold row '{id}', which no longer exists");
                    continue;
                }
                if (!c.Id.StartsWith(p.Subset, StringComparison.Ordinal))
                    defects.Add($"{p.Subset}/{p.Phenomenon}: names '{id}', which is not in that subset");
                if (p.Subset == PreservePrefix && c.ShouldHaveNoChanges != true)
                    defects.Add($"'{id}' is named as a preservation-subset offender but is not a " +
                                "shouldHaveNoChanges case, so an edit there is not spurious by definition");
            }
        }

        Assert.True(namedRows > 0,
            "the punctuation split names NO gold row at all, so every check above iterated nothing");
        Assert.True(defects.Count == 0, string.Join("\n  ", defects));
    }

    /// <summary>
    /// Binds in both directions: a named offender that lost its gershayim can no longer produce the
    /// swap (the floor overstates the tax), and a gold row that gains one is a swap site nobody measured
    /// (the floor understates it). Either way the 37.5% and 70% figures stop meaning what they say. Both
    /// sets are proved non-empty first, so two empties cannot compare equal.
    /// </summary>
    [Fact]
    public void TheGershayimOffenders_AreExactlyTheGoldRowsThatCarryAGershayim()
    {
        const string gershayim = "״";

        var bearing = LoadGold()
            .Where(c => c.Input.Contains(gershayim, StringComparison.Ordinal))
            .Select(c => c.Id)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(bearing);

        var named = ProofreadStandingFloor.PunctuationPhenomena
            .Where(p => p.Phenomenon == "gershayim-swap")
            .SelectMany(p => p.GoldCaseIds)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();
        Assert.NotEmpty(named);

        Assert.Equal(bearing, named);

        // The corpus also asks for the OPPOSITE conversion (" to ״), which is why the swap cannot be read
        // as "the model normalizes quotes".
        var opposite = LoadGold().Single(c => c.Id == ProofreadStandingFloor.AsciiToGershayimGoldCaseId);
        Assert.NotNull(opposite.ExpectedCorrections);
        Assert.Contains(opposite.ExpectedCorrections!, e =>
            e.Original.Contains('"') && e.Suggested.Contains(gershayim, StringComparison.Ordinal));
    }

    /// <summary>
    /// Both identities derive a bar from the phenomenon split PLUS the gold, so editing either side
    /// alone breaks them.
    ///  (1) <c>agree-preserve.overCorrectionRate</c> = distinct offending rows / preservation cases =
    ///      3 of 8 = 37.5%.
    ///  (2) <c>agree-name.precision</c> = expected / (expected + spurious). The subset declares 7
    ///      expected corrections, all matched because recall is floored at 100%; the split attributes 3
    ///      spurious edits per run, all gershayim; 7/10 = 70%.
    /// </summary>
    [Fact]
    public void TheMetricFloors_ReproduceFromTheCorpusAndThePhenomenonSplit()
    {
        // (1) the preservation over-correction case rate
        var preserve = Bucket(PreservePrefix);
        Assert.NotEmpty(preserve);
        var offenders = ProofreadStandingFloor.OffendingGoldCaseIds(PreservePrefix);
        Assert.NotEmpty(offenders);
        Assert.All(offenders, id => Assert.Contains(preserve, c => c.Id == id));

        var impliedRate = offenders.Count / (double)preserve.Length;
        Assert.Equal(ProofreadStandingFloor.Metric("agree-preserve.overCorrectionRate").Value, impliedRate, 9);

        // (2) the agree-name precision ceiling
        var name = Bucket(NamePrefix);
        Assert.NotEmpty(name);
        var expectedCorrections = name.Sum(c => c.ExpectedCorrections?.Length ?? 0);
        Assert.True(expectedCorrections > 0, "the agree-name subset declares no expected correction");

        // The derivation assumes saturated recall, which the floor itself asserts.
        Assert.Equal(1.00, ProofreadStandingFloor.Metric("agree-name.recall").Value, 9);

        var spurious = ProofreadStandingFloor.PhenomenonEditsPerRun("gershayim-swap", NamePrefix);
        Assert.True(spurious > 0, "the split attributes no spurious edit to agree-name, so the precision " +
                                  "ceiling would be 100% and there would be nothing to floor");
        Assert.Equal(ProofreadStandingFloor.Metric("agree-name.spuriousEdits").Value, (double)spurious, 9);

        // Nothing but the gershayim swap contributes to that subset's spurious edits, which is what
        // "remove the swap and this subset is 100% precise" rests on.
        Assert.Equal(spurious, ProofreadStandingFloor.PunctuationPhenomena
            .Where(p => p.Subset == NamePrefix).Sum(p => p.EditsPerRun));

        var impliedPrecision = expectedCorrections / (double)(expectedCorrections + spurious);
        Assert.Equal(ProofreadStandingFloor.Metric("agree-name.precision").Value, impliedPrecision, 9);
    }

    /// <summary>
    /// Ids unique, meanings written, gold-prefixed subsets resolving to a non-empty bucket, and at least
    /// one bar on each surface: a floor whose bars all sit on one surface leaves the others unmeasured
    /// while looking complete.
    /// </summary>
    [Fact]
    public void EveryMetricFloor_StatesItsSurfaceAndSubset_AndAllThreeSurfacesAreFloored()
    {
        var metrics = ProofreadStandingFloor.Metrics;
        Assert.NotEmpty(metrics);

        var ids = metrics.Select(m => m.Id).ToArray();
        Assert.Equal(ids.Length, ids.Distinct(StringComparer.Ordinal).Count());

        var defects = new List<string>();
        var goldSubsetsChecked = 0;
        foreach (var m in metrics)
        {
            if (string.IsNullOrWhiteSpace(m.Subset)) defects.Add($"{m.Id}: no subset");
            if (string.IsNullOrWhiteSpace(m.Unit)) defects.Add($"{m.Id}: no unit");
            if (m.Meaning.Trim().Length < 60) defects.Add($"{m.Id}: the Meaning is too short to act on");
            if (!GoldPromptSurfaces.AllSurfaces.Contains(m.Surface)) defects.Add($"{m.Id}: unknown surface");
            if (double.IsNaN(m.Value) || double.IsInfinity(m.Value)) defects.Add($"{m.Id}: non-finite value");

            if (m.Subset.StartsWith("agree-", StringComparison.Ordinal))
            {
                goldSubsetsChecked++;
                if (Bucket(m.Subset).Length == 0)
                    defects.Add($"{m.Id}: subset '{m.Subset}' matches no gold row, so the bar is unmeasurable");
            }
        }

        Assert.True(goldSubsetsChecked > 0, "no metric floor named a gold subset");
        Assert.True(defects.Count == 0, string.Join("\n  ", defects));

        foreach (var surface in GoldPromptSurfaces.AllSurfaces)
        {
            Assert.True(metrics.Any(m => m.Surface == surface),
                $"NO standing metric bar sits on {surface}, so that surface is unfloored while the floor " +
                "as a whole looks complete");
        }

        // The two instrument tripwires stay at zero: they keep the over-correction column the model's
        // alone (whitespace) and stop a transport failure reading as a model result.
        Assert.Equal(0d, ProofreadStandingFloor.Metric("chunked.whitespaceOnlySuggestions").Value, 9);
        Assert.Equal(0d, ProofreadStandingFloor.Metric("chunked.transportFailures").Value, 9);
        Assert.Equal(FloorBound.Exactly, ProofreadStandingFloor.Metric("chunked.whitespaceOnlySuggestions").Bound);
        Assert.Equal(FloorBound.Exactly, ProofreadStandingFloor.Metric("chunked.transportFailures").Bound);
    }

    /// <summary>
    /// A band is the gap between what a bar MEASURED and what it TOLERATES: deliberate slack, here only
    /// <c>agree-preserve.agreementBearingOverCorrection</c> (measured 0, barred at an older baseline's 1).
    /// Widening a bar is the cheapest way to make a regression stop failing, and <c>MeasuredValue</c>
    /// defaults to <c>Value</c>, so the banded set is pinned by NAME. A band must also run from the
    /// measurement to the bar on the GOOD side, and an <c>Exactly</c> tripwire may not carry one.
    /// </summary>
    [Fact]
    public void ExactlyOneBar_DeclaresABand_AndEveryOtherMeasuresWhatItTolerates()
    {
        var metrics = ProofreadStandingFloor.Metrics;
        Assert.NotEmpty(metrics);

        var banded = metrics.Where(m => m.HasBand).Select(m => m.Id)
            .OrderBy(s => s, StringComparer.Ordinal).ToArray();

        Assert.True(
            banded.SequenceEqual(new[] { "agree-preserve.agreementBearingOverCorrection" }, StringComparer.Ordinal),
            "The set of bars that TOLERATE something other than what they MEASURED has changed. It is " +
            "supposed to be exactly agree-preserve.agreementBearingOverCorrection (measured 0, barred at " +
            "the 2026-08-02 baseline's 1); it is now [" + string.Join(", ", banded) + "]. Widening a bar " +
            "is how a regression stops failing without anyone deciding it should, so if the new band is " +
            "intended, say so HERE and in that row's Meaning - both numbers and why they differ.");

        var defects = new List<string>();
        foreach (var m in metrics)
        {
            if (double.IsNaN(m.MeasuredValue) || double.IsInfinity(m.MeasuredValue))
                defects.Add($"{m.Id}: non-finite MeasuredValue");

            if (!m.HasBand)
            {
                // Stated explicitly rather than left implied by HasBand: the rest of this file relies
                // on every unbanded bar measuring what it tolerates.
                if (m.MeasuredValue != m.Value)
                    defects.Add($"{m.Id}: measured {m.MeasuredValue} against a bar of {m.Value}");
                continue;
            }

            var coherent = m.Bound switch
            {
                FloorBound.AtMost => m.MeasuredValue < m.Value,
                FloorBound.AtLeast => m.MeasuredValue > m.Value,
                _ => false
            };
            if (!coherent)
                defects.Add($"{m.Id}: measured {m.MeasuredValue} but bounded {m.Bound} {m.Value}. A band " +
                            "runs from the measurement to the bar on the GOOD side, and an Exactly " +
                            "tripwire may not carry one at all.");
        }

        Assert.True(defects.Count == 0, string.Join("\n  ", defects));

        // The banded row's prose carries BOTH numbers, or a reader cannot tell the standing state from a gain.
        var bar = ProofreadStandingFloor.Metric("agree-preserve.agreementBearingOverCorrection");
        Assert.Equal(1d, bar.Value, 9);
        Assert.Equal(0d, bar.MeasuredValue, 9);
        Assert.Contains("MEASURED 0", bar.Meaning, StringComparison.Ordinal);
        Assert.Contains("TOLERATED 1", bar.Meaning, StringComparison.Ordinal);
    }

    /// <summary>
    /// Keeps "the floor is measured against" true per bar. Both live consumers skip by default and sit
    /// in the filter-excluded namespace, so this standing test is the only gate that sees:
    ///  (1) PARTITION: the three owner lists are disjoint and cover <c>Metrics</c> exactly, so a new bar
    ///      cannot join the unevaluated set without an owner;
    ///  (2) PROSE: every unevaluated bar's <c>Meaning</c> carries <c>UnevaluatedMarker</c> and no
    ///      evaluated bar's does, in both directions;
    ///  (3) NON-VACUITY: the owner lists are non-empty, and the unevaluated set is a PROPER subset;
    ///  (4) PIN: the chunked owner list equals its two named ids.
    /// </summary>
    [Fact]
    public void EveryMetricBar_HasExactlyOneOwner_AndUnevaluatedBarsSayThatInTheirMeaning()
    {
        var metrics = ProofreadStandingFloor.Metrics;
        Assert.NotEmpty(metrics);

        var gold = ProofreadStandingFloor.MetricEvaluators.GoldHarnessEvaluatedMetricIds;
        var chunked = ProofreadStandingFloor.MetricEvaluators.ChunkedHarnessEvaluatedMetricIds;
        var unevaluated = ProofreadStandingFloor.MetricEvaluators.UnevaluatedMetricIds;

        // NON-VACUITY first: an empty owner list would satisfy every set operation below.
        Assert.NotEmpty(gold);
        Assert.NotEmpty(chunked);
        Assert.NotEmpty(unevaluated);
        Assert.True(unevaluated.Count < metrics.Count,
            "EVERY bar is unevaluated, so the floor as a whole is a recorded figure and nothing " +
            "'measures against' it - which is precisely the claim this test exists to keep honest.");

        var owned = gold.Concat(chunked).Concat(unevaluated).ToArray();
        var duplicates = owned.GroupBy(id => id, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        Assert.True(duplicates.Length == 0,
            "These bars appear in more than one owner list, so 'who observes this' has two answers and " +
            "the partition proves nothing: " + string.Join(", ", duplicates));

        var barIds = metrics.Select(m => m.Id).ToArray();
        var unowned = barIds.Except(owned, StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        Assert.True(unowned.Length == 0,
            "These bars are assigned to NO harness, so nothing states whether anything can observe them. " +
            "Add each to GoldHarnessEvaluatedMetricIds / ChunkedHarnessEvaluatedMetricIds if a harness " +
            "supplies an observation, or to UnevaluatedMetricIds (and say so in its Meaning) if none " +
            "does: " + string.Join(", ", unowned));

        var phantom = owned.Except(barIds, StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        Assert.True(phantom.Length == 0,
            "These owner-list entries name no bar in Metrics, so a harness believes it is observing " +
            "something that does not exist: " + string.Join(", ", phantom));

        // ...and every named id really resolves through the accessor the harnesses call.
        Assert.All(owned, id => Assert.Equal(id, ProofreadStandingFloor.Metric(id).Id));

        // (2) the prose and the list agree, in BOTH directions.
        const string marker = ProofreadStandingFloor.MetricEvaluators.UnevaluatedMarker;
        var prose = new List<string>();
        foreach (var m in metrics)
        {
            var owns = ProofreadStandingFloor.MetricEvaluators.HasAutomatedEvaluator(m.Id);
            var says = m.Meaning.Contains(marker, StringComparison.Ordinal);
            if (!owns && !says)
                prose.Add($"{m.Id}: has no automated evaluator but its Meaning never says so. A reader " +
                          $"quoting this row as a gate would be quoting a number nobody measures; the " +
                          $"Meaning must carry '{marker}' and name what a future run has to build.");
            if (owns && says)
                prose.Add($"{m.Id}: its Meaning still claims '{marker}' but the bar IS owned by a " +
                          "harness now. Stale prose on a wired bar is the same defect pointing the " +
                          "other way - remove the marker.");
        }
        Assert.True(prose.Count == 0, string.Join("\n  ", prose));

        // NON-VACUITY for (2): the marker really occurs, so the loop above was not comparing two empties.
        Assert.Contains(metrics, m => m.Meaning.Contains(marker, StringComparison.Ordinal));

        // (4) The chunked owner list is pinned by NAME: ChunkedAgreementLiveTests.ReportAndGateTheStandingFloor
        // reads its two bars individually (transport VOIDS a fixture before whitespace is read), so a third
        // id added to the list would be claimed and never read.
        Assert.True(
            chunked.OrderBy(s => s, StringComparer.Ordinal).SequenceEqual(
                new[] { "chunked.transportFailures", "chunked.whitespaceOnlySuggestions" },
                StringComparer.Ordinal),
            "ChunkedHarnessEvaluatedMetricIds has changed. Its consumer, " +
            "ChunkedAgreementLiveTests.ReportAndGateTheStandingFloor, evaluates its two bars BY NAME " +
            "rather than by looping this list, so a bar added here is claimed but never observed - and " +
            "that consumer is skip-by-default and filter-excluded, so nothing else would notice. Wire " +
            "the new bar into that method (or move it to another owner list) and update this pin. It is " +
            "now [" + string.Join(", ", chunked) + "].");
    }

    /// <summary>
    /// <c>legacy93.recall</c> is a RATE over "the 93 register-less gold cases", so adding or removing
    /// such a row changes what 65.0% bounds while every test of the number stays green. The count is
    /// derived through the harness's own partition predicate, <c>GoldPromptSurfaces.SurfaceOf</c>.
    /// </summary>
    [Fact]
    public void TheLegacyRecallBar_StillDescribesTheCorpusItWasMeasuredOn()
    {
        var shortOnly = LoadGold()
            .Where(c => GoldPromptSurfaces.SurfaceOf(c) == GoldPromptSurface.ShortPipelineOnly)
            .ToArray();

        Assert.True(shortOnly.Length == ProofreadStandingFloor.LegacyShortOnlyGoldCases,
            $"legacy93.recall is a recall SHARE over the register-less gold rows, and there are now " +
            $"{shortOnly.Length} of them rather than {ProofreadStandingFloor.LegacyShortOnlyGoldCases}. " +
            "The bar's value has not changed but the corpus it bounds has, so 65.0% no longer means what " +
            "it meant when it was measured. Re-measure and re-pin both, or revert the corpus change.");

        // The bar is the one this corpus claim belongs to, and its subset string still names the count.
        var bar = ProofreadStandingFloor.Metric("legacy93.recall");
        Assert.Equal(GoldPromptSurface.ShortPipelineOnly, bar.Surface);
        Assert.Contains(
            ProofreadStandingFloor.LegacyShortOnlyGoldCases.ToString(System.Globalization.CultureInfo.InvariantCulture),
            bar.Subset, StringComparison.Ordinal);
    }

    /// <summary>
    /// Feeding each entry the very numbers it was set from must produce a non-failing verdict, and for
    /// the two pinned defects the verdict must be
    /// <see cref="FloorVerdict.KnownDefectReproduced"/> rather than <see cref="FloorVerdict.Held"/>, so
    /// a run report can never say "everything passed" while half the corpus is a pinned failure.
    /// </summary>
    [Fact]
    public void ReplayingTheFloorsOwnNumbers_HoldsEverywhere_AndNamesTheTwoPinnedDefectsAsDefects()
    {
        var evaluations = ProofreadStandingFloor.ChunkedAgreement
            .Select(e => ProofreadStandingFloor.Evaluate(e, e.MeasuredHits, e.MeasuredRuns))
            .ToArray();
        Assert.NotEmpty(evaluations);

        Assert.All(evaluations, ev => Assert.False(ev.IsFailure, ev.Message));
        Assert.All(evaluations, ev => Assert.True(ev.MeetsSingleCaseN, ev.Message));

        Assert.Equal(2, evaluations.Count(ev => ev.Verdict == FloorVerdict.Held));
        Assert.Equal(2, evaluations.Count(ev => ev.Verdict == FloorVerdict.KnownDefectReproduced));

        // The same verdicts by fixture name, not only by count.
        Assert.Equal(FloorVerdict.KnownDefectReproduced, Verdict(ChunkedAgreementFixtures.AntecedentInOverlapId, 0, 15));
        Assert.Equal(FloorVerdict.KnownDefectReproduced, Verdict(ChunkedAgreementFixtures.SeparatedAndDilutedId, 0, 15));
        Assert.Equal(FloorVerdict.Held, Verdict(ChunkedAgreementFixtures.DilutionOnlyId, 15, 15));
        Assert.Equal(FloorVerdict.Held, Verdict(ChunkedAgreementFixtures.SingleChunkControlId, 15, 15));
    }

    /// <summary>
    /// One miss is enough: the entries were measured at zero spread, so "14 of 15" is a movement, not
    /// noise, and rounding it away would hide the partial degradation a prompt change produces.
    /// </summary>
    [Fact]
    public void AnExpectedPassThatDrops_EvenByOneRun_IsAFailure()
    {
        var entry = ProofreadStandingFloor.ForFixture(ChunkedAgreementFixtures.DilutionOnlyId);
        Assert.Equal(FloorOutcome.ExpectedPass, entry.Outcome);

        var held = ProofreadStandingFloor.Evaluate(entry, 15, 15);
        Assert.Equal(FloorVerdict.Held, held.Verdict);
        Assert.False(held.IsFailure);

        foreach (var hits in new[] { 14, 8, 0 })
        {
            var ev = ProofreadStandingFloor.Evaluate(entry, hits, 15);
            Assert.Equal(FloorVerdict.Regressed, ev.Verdict);
            Assert.True(ev.IsFailure);
            Assert.Contains("FLOOR REGRESSED", ev.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A floor written as "this fixture is allowed to fail" would stay green whether a fix landed or
    /// nothing happened, so a hit on a pinned defect is a FAILURE with its own verdict and message: the
    /// defect moved, re-measure and rewrite the floor. Verdicts, failure flags AND messages must differ:
    /// the message, not the enum, is what a person reads.
    /// </summary>
    [Fact]
    public void AKnownDefectThatStartsPassing_IsAFailure_AndIsDistinguishableFromOneThatStillFails()
    {
        var entry = ProofreadStandingFloor.ForFixture(ChunkedAgreementFixtures.AntecedentInOverlapId);
        Assert.Equal(FloorOutcome.KnownDefect, entry.Outcome);

        var stillFailing = ProofreadStandingFloor.Evaluate(entry, 0, 15);
        var fullyFixed = ProofreadStandingFloor.Evaluate(entry, 15, 15);
        var partlyFixed = ProofreadStandingFloor.Evaluate(entry, 1, 15);

        Assert.Equal(FloorVerdict.KnownDefectReproduced, stillFailing.Verdict);
        Assert.Equal(FloorVerdict.KnownDefectMoved, fullyFixed.Verdict);
        Assert.Equal(FloorVerdict.KnownDefectMoved, partlyFixed.Verdict);

        // (i) distinct verdicts, (ii) distinct failure flags, (iii) distinct messages.
        Assert.NotEqual(stillFailing.Verdict, fullyFixed.Verdict);
        Assert.False(stillFailing.IsFailure);
        Assert.True(fullyFixed.IsFailure);
        Assert.True(partlyFixed.IsFailure);
        Assert.NotEqual(stillFailing.Message, fullyFixed.Message);
        Assert.Contains("UPDATE THE FLOOR", fullyFixed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("UPDATE THE FLOOR", stillFailing.Message, StringComparison.Ordinal);

        // ...and "reproduced" is not reported as a plain pass either, or a run summary would read as
        // green while the pinned defect is still there.
        Assert.NotEqual(FloorVerdict.Held, stillFailing.Verdict);
        Assert.Contains("NOT a pass", stillFailing.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A claim resting on one case needs n &gt;= 15, and every fixture IS one case. A short run still
    /// gets a verdict, since suppressing it would be a silent green, but it is flagged so nobody rewrites
    /// the floor off a single repetition.
    /// </summary>
    [Fact]
    public void AVerdictBelowTheSingleCaseN_IsStillGiven_ButIsFlaggedProvisional()
    {
        var entry = ProofreadStandingFloor.ForFixture(ChunkedAgreementFixtures.SeparatedAndDilutedId);

        var oneRun = ProofreadStandingFloor.Evaluate(entry, 1, 1);
        Assert.Equal(FloorVerdict.KnownDefectMoved, oneRun.Verdict);
        Assert.True(oneRun.IsFailure);
        Assert.False(oneRun.MeetsSingleCaseN);
        Assert.Contains("PROVISIONAL", oneRun.Message, StringComparison.Ordinal);

        var fullRun = ProofreadStandingFloor.Evaluate(entry, 0, ProofreadStandingFloor.SingleCaseMinimumRuns);
        Assert.True(fullRun.MeetsSingleCaseN);
        Assert.DoesNotContain("PROVISIONAL", fullRun.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Zero runs is what a skipped or aborted live run produces, and "held" for it would let an
    /// unmeasured bar green a gate. A count outside its own denominator is a scoring bug, refused alike.
    /// </summary>
    [Fact]
    public void AZeroRunOrOutOfRangeMeasurement_Throws_RatherThanReportingAVerdict()
    {
        var entry = ProofreadStandingFloor.ForFixture(ChunkedAgreementFixtures.DilutionOnlyId);

        Assert.Throws<ArgumentOutOfRangeException>(() => ProofreadStandingFloor.Evaluate(entry, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProofreadStandingFloor.Evaluate(entry, 0, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProofreadStandingFloor.Evaluate(entry, 16, 15));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProofreadStandingFloor.Evaluate(entry, -1, 15));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProofreadStandingFloor.ForFixture("no-such-fixture"));

        // NON-VACUITY: the same call shape with valid arguments does not throw.
        Assert.Equal(FloorVerdict.Held, ProofreadStandingFloor.Evaluate(entry, 15, 15).Verdict);
    }

    /// <summary>
    /// <see cref="MetricVerdict.ImprovedUpdateTheFloor"/> is the metric-side counterpart of "a known
    /// defect started passing": not a failure, but reported, because a bar that silently absorbs slack is
    /// one the next regression can hide inside.
    /// </summary>
    [Fact]
    public void TheMetricDecisionFunction_CoversBothDirectionsOfEveryBound()
    {
        var tax = ProofreadStandingFloor.Metric("agree-preserve.overCorrectionRate"); // AtMost 0.375
        Assert.Equal(FloorBound.AtMost, tax.Bound);
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(tax, 0.375));
        Assert.Equal(MetricVerdict.Regressed, ProofreadStandingFloor.EvaluateMetric(tax, 0.50));
        Assert.Equal(MetricVerdict.ImprovedUpdateTheFloor, ProofreadStandingFloor.EvaluateMetric(tax, 0.25));

        var recall = ProofreadStandingFloor.Metric("legacy93.recall"); // AtLeast 0.65
        Assert.Equal(FloorBound.AtLeast, recall.Bound);
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(recall, 0.65));
        Assert.Equal(MetricVerdict.Regressed, ProofreadStandingFloor.EvaluateMetric(recall, 0.60));
        Assert.Equal(MetricVerdict.ImprovedUpdateTheFloor, ProofreadStandingFloor.EvaluateMetric(recall, 0.70));

        var tripwire = ProofreadStandingFloor.Metric("chunked.whitespaceOnlySuggestions"); // Exactly 0
        Assert.Equal(FloorBound.Exactly, tripwire.Bound);
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(tripwire, 0));
        Assert.Equal(MetricVerdict.Regressed, ProofreadStandingFloor.EvaluateMetric(tripwire, 4));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => ProofreadStandingFloor.EvaluateMetric(recall, double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProofreadStandingFloor.Metric("no.such.metric"));

        // Every bar, not just the three above. At its own Value every bound returns Held, so a flipped
        // Bound stays green: the first helper checks each bound against the bar's separately authored
        // Direction, the second that each bound behaves as its enum says off its band.
        AssertEveryBoundEncodesItsMetricsDirection();
        AssertEveryBoundBehavesTheWayItsEnumSays();
    }

    /// <summary>
    /// Permitted encodings:
    ///  - <see cref="MetricDirection.HigherIsBetter"/> -> <see cref="FloorBound.AtLeast"/>; <c>AtMost</c>
    ///    would call an improvement a regression.
    ///  - <see cref="MetricDirection.LowerIsBetter"/> -> <see cref="FloorBound.AtMost"/>, or
    ///    <see cref="FloorBound.Exactly"/> ONLY at 0, where the two describe the same set (the three
    ///    tripwires use it). <c>Exactly</c> on a non-zero tax would report an improvement as
    ///    <see cref="MetricVerdict.Regressed"/>.
    /// </summary>
    private static void AssertEveryBoundEncodesItsMetricsDirection()
    {
        var metrics = ProofreadStandingFloor.Metrics;
        Assert.NotEmpty(metrics);

        var defects = new List<string>();
        foreach (var m in metrics)
        {
            var permitted = m.Direction switch
            {
                MetricDirection.HigherIsBetter => m.Bound == FloorBound.AtLeast,
                MetricDirection.LowerIsBetter => m.Bound == FloorBound.AtMost ||
                                                 (m.Bound == FloorBound.Exactly && m.Value == 0),
                _ => false
            };

            if (!permitted)
            {
                var expected = m.Direction == MetricDirection.HigherIsBetter
                    ? "AtLeast"
                    : m.Value == 0 ? "AtMost or Exactly" : "AtMost";
                defects.Add(
                    $"{m.Id} ({m.Metric}, {m.Unit}): declared {m.Direction} but bounded " +
                    $"{m.Bound} at {m.Value} - expected {expected}. The bar's bound contradicts the " +
                    "metric's own direction, so this floor would report a movement the wrong way round " +
                    "(an improvement as a regression, or a regression as slack to absorb). Fix whichever " +
                    "of the two columns is wrong; do NOT make them agree by copying one into the other.");
            }
        }

        Assert.True(defects.Count == 0, string.Join("\n  ", defects));

        // NON-VACUITY: both directions occur, so neither arm of the rule above is untested.
        Assert.Contains(metrics, m => m.Direction == MetricDirection.HigherIsBetter);
        Assert.Contains(metrics, m => m.Direction == MetricDirection.LowerIsBetter);
    }

    /// <summary>
    /// The BAD probe steps past the tolerated <c>Value</c> (Regressed); the GOOD probe steps past the
    /// <c>MeasuredValue</c> (ImprovedUpdateTheFloor), since on a banded bar the measured value is the
    /// standing state, not a gain; both band ends are Held. <c>Exactly</c> has no good side. Probes stay
    /// in the metric's domain (no count below 0, no share above 1), and at 0 an <c>Exactly</c> and an
    /// <c>AtMost</c> bar behave identically, which is why (1) permits <c>Exactly</c> only there.
    /// </summary>
    private static void AssertEveryBoundBehavesTheWayItsEnumSays()
    {
        var metrics = ProofreadStandingFloor.Metrics;
        Assert.NotEmpty(metrics);

        var defects = new List<string>();
        var badProbes = 0;
        var goodProbes = 0;
        var bandedBarsProbed = 0;

        foreach (var m in metrics)
        {
            // Both band ends are inside it; on an unbanded bar they coincide and this only checks the
            // boundary is inclusive.
            Check(m, m.Value, MetricVerdict.Held, "the tolerated bar (inclusive)");
            if (m.HasBand)
            {
                bandedBarsProbed++;
                Check(m, m.MeasuredValue, MetricVerdict.Held,
                    "the measured value (the standing state, NOT a gain)");
            }

            // A share lives in [0, 1]; every other unit here is non-negative. A probe past either limit
            // would assert a verdict for a measurement nobody can report.
            var isShare = m.Unit.StartsWith("share", StringComparison.Ordinal);
            var delta = isShare ? 0.05 : 1.0;

            bool InDomain(double x) => x >= 0.0 && (!isShare || x <= 1.0);

            // Past the tolerated bar: a regression under every bound. Exactly has two bad sides.
            var bad = m.Bound switch
            {
                FloorBound.AtMost => new[] { m.Value + delta },
                FloorBound.AtLeast => new[] { m.Value - delta },
                FloorBound.Exactly => new[] { m.Value + delta, m.Value - delta },
                _ => Array.Empty<double>()
            };

            // Past the measured value: the only place a gain exists, and only where a good side does.
            var good = m.Bound switch
            {
                FloorBound.AtMost => (double?)(m.MeasuredValue - delta),
                FloorBound.AtLeast => m.MeasuredValue + delta,
                _ => null
            };

            var exercised = false;
            foreach (var probe in bad.Where(InDomain))
            {
                badProbes++;
                exercised = true;
                Check(m, probe, MetricVerdict.Regressed, "past the tolerated bar");
            }

            if (good is { } g && InDomain(g))
            {
                goodProbes++;
                exercised = true;
                Check(m, g, MetricVerdict.ImprovedUpdateTheFloor, "past the measured value");
            }

            if (!exercised)
                defects.Add($"{m.Id}: no probe off this bar is an observation the metric can take, so its " +
                            "bound is never exercised anywhere except INSIDE its band, where all three " +
                            "bounds return Held and nothing is distinguished");
        }

        Assert.True(defects.Count == 0, string.Join("\n  ", defects));

        // NON-VACUITY: a corpus probed only one way would leave half of each bound's behaviour untested.
        Assert.True(badProbes > 0, "no bar was probed past its tolerated bar");
        Assert.True(goodProbes > 0, "no bar was probed past its measured value");
        Assert.True(bandedBarsProbed > 0,
            "no bar carries a band, so the Held-inside-the-band arm above was never exercised and this " +
            "helper is back to probing one number from both ends");

        void Check(ProofreadMetricFloor m, double observed, MetricVerdict expected, string where)
        {
            var actual = ProofreadStandingFloor.EvaluateMetric(m, observed);
            if (actual != expected)
                defects.Add($"{m.Id} [{m.Bound} {m.Value} {m.Unit}, measured {m.MeasuredValue}]: " +
                            $"{observed} ({where}) evaluated {actual}, expected {expected}");
        }
    }

    /// <summary>
    /// <c>agree-preserve.agreementBearingOverCorrection</c> is barred at 1 and measured 0. A run that
    /// reproduces the measured 0 is the standing state, not a gain, so it must be Held: an
    /// <see cref="MetricVerdict.ImprovedUpdateTheFloor"/> that fires on the standing state cannot tell
    /// it from a gain. The improvement arm is unreachable on this bar (nothing in a count's domain is
    /// below 0), so it is exercised on synthetic banded bars in both bound directions.
    /// </summary>
    [Fact]
    public void ABandedBar_HoldsAcrossItsBand_AndOnlyImprovesPastTheMeasuredValue()
    {
        var banded = ProofreadStandingFloor.Metric("agree-preserve.agreementBearingOverCorrection");
        Assert.Equal(FloorBound.AtMost, banded.Bound);
        Assert.True(banded.HasBand, "this bar no longer declares a band, so every case below is vacuous");

        // 0 is what was measured: the standing state, not news.
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(banded, 0));
        // 1 is the tolerated bar, the far end of the band, inclusive.
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(banded, 1));
        Assert.Equal(MetricVerdict.Regressed, ProofreadStandingFloor.EvaluateMetric(banded, 2));

        // The improvement arm, on bands whose good side is inside the domain.
        var syntheticAtMost = SyntheticBar(
            "synthetic.bandedAtMost", MetricDirection.LowerIsBetter, FloorBound.AtMost,
            value: 5, unit: "edits per run", measured: 2);
        Assert.Equal(MetricVerdict.Regressed, ProofreadStandingFloor.EvaluateMetric(syntheticAtMost, 6));
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(syntheticAtMost, 5));
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(syntheticAtMost, 3));
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(syntheticAtMost, 2));
        Assert.Equal(MetricVerdict.ImprovedUpdateTheFloor,
            ProofreadStandingFloor.EvaluateMetric(syntheticAtMost, 1));

        var syntheticAtLeast = SyntheticBar(
            "synthetic.bandedAtLeast", MetricDirection.HigherIsBetter, FloorBound.AtLeast,
            value: 0.60, unit: "share of expected corrections", measured: 0.80);
        Assert.Equal(MetricVerdict.Regressed, ProofreadStandingFloor.EvaluateMetric(syntheticAtLeast, 0.55));
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(syntheticAtLeast, 0.60));
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(syntheticAtLeast, 0.70));
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(syntheticAtLeast, 0.80));
        Assert.Equal(MetricVerdict.ImprovedUpdateTheFloor,
            ProofreadStandingFloor.EvaluateMetric(syntheticAtLeast, 0.85));

        // An incoherent band is refused, not silently resolved to one end:
        // (a) a tripwire cannot tolerate worse than it measured;
        var bandedTripwire = SyntheticBar(
            "synthetic.bandedExactly", MetricDirection.LowerIsBetter, FloorBound.Exactly,
            value: 0, unit: "failures per run", measured: 1);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ProofreadStandingFloor.EvaluateMetric(bandedTripwire, 0));

        // (b) nor can a band run to the BAD side of the bar - that is a broken bar, not slack.
        var invertedBand = SyntheticBar(
            "synthetic.invertedBand", MetricDirection.LowerIsBetter, FloorBound.AtMost,
            value: 1, unit: "edits per run", measured: 3);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => ProofreadStandingFloor.EvaluateMetric(invertedBand, 0));

        // NON-VACUITY: the tripwire shape without a band does not throw.
        Assert.Equal(MetricVerdict.Held, ProofreadStandingFloor.EvaluateMetric(
            SyntheticBar("synthetic.exactly", MetricDirection.LowerIsBetter, FloorBound.Exactly,
                value: 0, unit: "failures per run", measured: 0), 0));
    }

    /// <summary>
    /// A characterization, deliberately not gated on the model: the recorded real-word-to-non-word
    /// corruptions stay OBSERVABLE. The source word must still occur in a fixture, or the corruption can
    /// never appear again, and the corrupted form must not, or an observation would be the corpus's own
    /// text rather than the model's.
    /// </summary>
    [Fact]
    public void TheRecordedCorruptions_StayObservable_InTheFixtureCorpus()
    {
        Assert.NotEmpty(ProofreadStandingFloor.KnownCorruptions);
        var corpus = string.Join("\n", ChunkedAgreementFixtures.All.Select(f => f.Text));
        Assert.False(string.IsNullOrWhiteSpace(corpus), "the fixture corpus is empty");

        var defects = new List<string>();
        foreach (var k in ProofreadStandingFloor.KnownCorruptions)
        {
            if (!corpus.Contains(k.Source, StringComparison.Ordinal))
                defects.Add($"'{k.Source}' no longer occurs in any fixture, so the {k.Source}->{k.Corrupted} " +
                            "corruption can never be observed again and this record is dead");
            if (corpus.Contains(k.Corrupted, StringComparison.Ordinal))
                defects.Add($"'{k.Corrupted}' occurs in the fixture corpus itself, so an occurrence in a " +
                            "result would not be attributable to the model");
            if (string.Equals(k.Source, k.Corrupted, StringComparison.Ordinal))
                defects.Add($"'{k.Source}': source and corrupted form are identical");
        }

        Assert.True(defects.Count == 0, string.Join("\n  ", defects));
    }

    private static FloorVerdict Verdict(string fixtureId, int hits, int runs) =>
        ProofreadStandingFloor.Evaluate(ProofreadStandingFloor.ForFixture(fixtureId), hits, runs).Verdict;

    /// <summary>
    /// A bar that is NOT on the standing floor, for decision-function arms the real floor's domains
    /// cannot reach. Never add it to <c>Metrics</c>: that would put a number nobody measured on the floor.
    /// </summary>
    private static ProofreadMetricFloor SyntheticBar(
        string id, MetricDirection direction, FloorBound bound, double value, string unit, double measured) =>
        new(id, GoldPromptSurface.ProductionLongPlusShort, "(synthetic - not a standing bar)",
            "a test-only metric", direction, bound, value, unit,
            "SYNTHETIC. Exists only inside ProofreadStandingFloorTests to probe an EvaluateMetric arm the " +
            "real floor's domains cannot reach.")
        {
            MeasuredValue = measured
        };

    /// <summary>
    /// A model-free stand-in for one scored case: the SURFACE is real, every metric is zero, so only the
    /// bucketing is under test (the arithmetic is <c>ProofreadAgreementGoldTests.PerSurfaceAggregation_*</c>'s).
    /// </summary>
    private static GoldCaseScore SurfaceOnlyRecord(string id, GoldPromptSurface surface) =>
        new(id, surface, Expected: 0, Produced: 0, Matched: 0,
            NoChangeCase: false, NoChangeWithCorrection: false, Errored: false,
            InputTokens: 0, OutputTokens: 0,
            OverreachEdits: 0, DeclaresForbidden: false, OverreachHit: false);
}
