using System;
using System.Collections.Generic;
using System.Linq;

namespace Pagedraft.Api.Tests.LanguageEngine;

/// <summary>
/// Which of the THREE proofread prompt surfaces a standing case is measured on: the one surface
/// vocabulary for the whole corpus. Their numbers are not comparable to each other, so every aggregate
/// reported against the corpus has to say which surface it measured.
///
/// PUBLIC, unlike the rest of this file, because <c>ChunkedAgreementFixture</c> is a public record that
/// carries this enum as a property, and C# forbids a public member typed by an internal enum.
/// </summary>
public enum GoldPromptSurface
{
    /// <summary>
    /// The caller leaves <c>AiRequest.Instruction</c> null and the router sends the SHORT legacy
    /// pipeline instruction (<c>PromptFactory.GetPrompt(Proofread, lang)</c>) ALONE: the legacy harness
    /// surface.
    /// </summary>
    ShortPipelineOnly,

    /// <summary>
    /// The production long+short shape: <c>[CHARACTER_REGISTER]</c> block + <c>ProofreadHe/En</c> body
    /// (both built by <c>PromptFactory.BuildProofreadChunkPrompt</c>) + the short pipeline instruction
    /// the router appends after them. ONE model call over the whole input, which is NOT wrapped.
    /// </summary>
    ProductionLongPlusShort,

    /// <summary>
    /// The PER-CHUNK production surface: ONE call per chunk, each instruction built by
    /// <c>PromptFactory.BuildProofreadChunkPrompt(language, characters, overlapPrefix)</c> (a
    /// <c>[CONTEXT_BEFORE]</c> overlap on every chunk after the first), each input wrapped in
    /// <c>[TEXT_TO_CORRECT]...[/TEXT_TO_CORRECT]</c>. Reached only when the input's word count EXCEEDS
    /// the language-keyed chunk target, so a case rides it by its LENGTH. Not comparable to
    /// <see cref="ProductionLongPlusShort"/>: the model sees a wrapped fragment plus an overlap it is
    /// told not to correct, not a whole passage.
    /// </summary>
    ChunkedPerChunk
}

/// <summary>One gold case's scoring outcome, tagged with its prompt surface so one model pass can be
/// aggregated per surface and in total without re-running the model.</summary>
/// <param name="Id">Gold case id (diagnostics only; not read by the aggregation).</param>
/// <param name="Expected">Expected corrections declared by the case (recall denominator).</param>
/// <param name="Produced">Corrections the production diff extracted from the model output.</param>
/// <param name="Matched">Produced corrections that matched an expected one.</param>
/// <param name="NoChangeCase">The case declares <c>shouldHaveNoChanges</c>.</param>
/// <param name="NoChangeWithCorrection">A <c>shouldHaveNoChanges</c> case that produced a correction.</param>
/// <param name="Errored">The case threw (timeout/OOM/etc.) and produced nothing.</param>
/// <param name="InputTokens">Provider-reported input tokens (cloud providers only).</param>
/// <param name="OutputTokens">Provider-reported output tokens (cloud providers only).</param>
/// <param name="OverreachEdits">Produced corrections that hit one of the case's forbidden edits.</param>
/// <param name="OverreachHit">The case tripped at least one forbidden edit.</param>
internal readonly record struct GoldCaseScore(
    string Id,
    GoldPromptSurface Surface,
    int Expected,
    int Produced,
    int Matched,
    bool NoChangeCase,
    bool NoChangeWithCorrection,
    bool Errored,
    int InputTokens,
    int OutputTokens,
    int OverreachEdits,
    bool DeclaresForbidden,
    bool OverreachHit);

/// <summary>
/// The four aggregates one scoring pass yields: each of the THREE surfaces on its own, plus the MIXED
/// total over everything. <see cref="All"/> blends non-comparable prompt surfaces, so no model
/// comparison may be read off it; callers must label it as such.
/// </summary>
internal readonly record struct SurfaceSplitScores(
    ProofreadQualityTests.ModelScore ShortOnly, int ShortOnlyCases,
    ProofreadQualityTests.ModelScore Production, int ProductionCases,
    ProofreadQualityTests.ModelScore Chunked, int ChunkedCases,
    ProofreadQualityTests.ModelScore All, int AllCases)
{
    /// <summary>How many of the three surfaces contributed at least one scored case.</summary>
    public int PopulatedSurfaces =>
        (ShortOnlyCases > 0 ? 1 : 0) + (ProductionCases > 0 ? 1 : 0) + (ChunkedCases > 0 ? 1 : 0);

    /// <summary>
    /// True when the scored set rides ONE surface only (an id-subsetted bake-off, or the English gold,
    /// where no case carries a character register); <see cref="All"/> then equals the populated subset.
    /// An EMPTY record set also reports true. Both consumers return early on zero cases and the scorer
    /// emits one record per case, error path included, so a caller without that guarantee must check
    /// the case count itself rather than read this as "one surface is populated".
    /// </summary>
    public bool IsSingleSurface => PopulatedSurfaces <= 1;

    /// <summary>The aggregate and case count for one surface, so a report can loop rather than branch.</summary>
    public (ProofreadQualityTests.ModelScore Score, int Cases) On(GoldPromptSurface surface) => surface switch
    {
        GoldPromptSurface.ShortPipelineOnly => (ShortOnly, ShortOnlyCases),
        GoldPromptSurface.ProductionLongPlusShort => (Production, ProductionCases),
        GoldPromptSurface.ChunkedPerChunk => (Chunked, ChunkedCases),
        _ => throw new ArgumentOutOfRangeException(nameof(surface), surface, "unknown prompt surface")
    };
}

/// <summary>
/// Partitions the proofread gold by prompt surface and aggregates a scored pass per surface.
/// <c>proofread-gold.json</c> holds cases on two prompt surfaces (see <see cref="GoldPromptSurface"/>),
/// and one blended aggregate over both makes the headline number unreproducible and silently changes
/// the corpus a model-ship decision is read off, so both consumers (the single-model Fact and the
/// bake-off table) report per surface.
///
/// <see cref="SurfaceOf"/> reads the SAME condition <c>ProofreadQualityTests.BuildGoldRequest</c>
/// branches on (<c>CharacterRegister is { Length: &gt; 0 }</c>). Never replace it with an id-prefix
/// allowlist, a substring match on "agree-" or a positional split: those encode today's population
/// and drift from the request builder. <c>ProofreadAgreementGoldTests</c> pins the agreement by calling
/// BOTH functions for every gold case.
/// </summary>
internal static class GoldPromptSurfaces
{
    /// <summary>
    /// The prompt surface a gold case is sent on, derived from the same condition
    /// <c>ProofreadQualityTests.BuildGoldRequest</c> uses to decide whether to build an instruction.
    /// </summary>
    internal static GoldPromptSurface SurfaceOf(HebrewRegressionCase c) =>
        c.CharacterRegister is { Length: > 0 }
            ? GoldPromptSurface.ProductionLongPlusShort
            : GoldPromptSurface.ShortPipelineOnly;

    /// <summary>
    /// The surface a CHUNKED-AGREEMENT fixture is sent on, DERIVED from the routing rule, not read off its
    /// <c>Surface</c> tag: <c>UnifiedAnalysisService.RunAsync</c> chunks a proofread whose word count
    /// EXCEEDS <c>ProofreadChunkTargetWordsFor</c> (<see cref="GoldPromptSurface.ChunkedPerChunk"/>) and
    /// sends one at or below it in ONE call (<see cref="GoldPromptSurface.ProductionLongPlusShort"/>).
    /// The declared tag is checked against this because a fixture that grows or shrinks past the
    /// threshold changes surface silently, and its floor stops meaning what it says.
    /// </summary>
    internal static GoldPromptSurface DerivedSurfaceOf(ChunkedAgreementFixture fixture) =>
        ChunkedAgreementHarness.WordCount(ChunkedAgreementHarness.ProductionTargetText(fixture)) >
        ChunkedAgreementHarness.ChunkTargetWordsFor(fixture)
            ? GoldPromptSurface.ChunkedPerChunk
            : GoldPromptSurface.ProductionLongPlusShort;

    /// <summary>Gold cases riding <paramref name="surface"/>, file order preserved.</summary>
    internal static HebrewRegressionCase[] OnSurface(
        IEnumerable<HebrewRegressionCase> cases, GoldPromptSurface surface) =>
        cases.Where(c => SurfaceOf(c) == surface).ToArray();

    /// <summary>
    /// Sum per-case records into the aggregate the harness reports; every field is a plain sum or count.
    /// An EMPTY record set aggregates to all-zero, and every derived rate on <c>ModelScore</c> guards
    /// its denominator, so an empty subset yields 0.0 rates and "n/a" precision rather than NaN.
    /// </summary>
    internal static ProofreadQualityTests.ModelScore Aggregate(IEnumerable<GoldCaseScore> records)
    {
        var list = records as IReadOnlyCollection<GoldCaseScore> ?? records.ToArray();
        return new ProofreadQualityTests.ModelScore(
            TotalExpected: list.Sum(r => r.Expected),
            TotalProduced: list.Sum(r => r.Produced),
            TotalMatched: list.Sum(r => r.Matched),
            NoChangeCases: list.Count(r => r.NoChangeCase),
            NoChangeWithCorrection: list.Count(r => r.NoChangeWithCorrection),
            Errors: list.Count(r => r.Errored),
            InputTokens: list.Sum(r => r.InputTokens),
            OutputTokens: list.Sum(r => r.OutputTokens),
            OverreachEdits: list.Sum(r => r.OverreachEdits),
            OverreachCases: list.Count(r => r.DeclaresForbidden),
            OverreachCaseHits: list.Count(r => r.OverreachHit));
    }

    /// <summary>
    /// Every surface, in report order, derived from the enum so a new surface reaches every caller that
    /// loops over this.
    ///
    /// IMMUTABLE on purpose: xUnit runs test classes in parallel and several of them read this, so a test
    /// that widened it, even restored in a <c>finally</c>, breaks them mid-run. Exercise an unbucketed
    /// surface through <see cref="OrphanLabels"/> instead.
    /// </summary>
    internal static IReadOnlyList<GoldPromptSurface> AllSurfaces { get; } =
        Enum.GetValues<GoldPromptSurface>();

    /// <summary>
    /// The surfaces <see cref="Split"/> buckets, kept EXPLICIT rather than derived from
    /// <see cref="AllSurfaces"/>. When a surface is added to <c>GoldPromptSurface</c> without a bucket,
    /// the orphan check must name it; filtering on <c>AllSurfaces</c> would let that declared member
    /// through and the throw would report an empty offender list.
    /// </summary>
    private static readonly HashSet<GoldPromptSurface> BucketedSurfaces = new()
    {
        GoldPromptSurface.ShortPipelineOnly,
        GoldPromptSurface.ProductionLongPlusShort,
        GoldPromptSurface.ChunkedPerChunk
    };

    /// <summary>
    /// The offenders <see cref="Split"/> names when its bucket count and its record count disagree:
    /// every record whose surface is in NONE of <paramref name="bucketed"/>, labelled
    /// <c>{id} [{numeric surface}]</c> and de-duplicated. The bucket set is a parameter so a test can
    /// omit a REAL declared surface (a member added to the enum but not to Split) without mutating
    /// <see cref="AllSurfaces"/>.
    /// </summary>
    internal static string[] OrphanLabels(
        IEnumerable<GoldCaseScore> records, IReadOnlySet<GoldPromptSurface> bucketed) =>
        records
            .Where(r => !bucketed.Contains(r.Surface))
            .Select(r => $"{r.Id} [{(int)r.Surface}]")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Partition ONE scored pass into its per-surface aggregates plus the mixed total; the records are
    /// only grouped, never re-scored.
    ///
    /// THROWS on a record whose surface matches no bucket: such a record still lands in
    /// <see cref="SurfaceSplitScores.All"/>, so the mixed block would grow while no per-surface block
    /// moves, a corpus change that looks like a model change.
    /// </summary>
    internal static SurfaceSplitScores Split(IEnumerable<GoldCaseScore> records)
    {
        var all = records as IReadOnlyList<GoldCaseScore> ?? records.ToArray();
        var shortOnly = all.Where(r => r.Surface == GoldPromptSurface.ShortPipelineOnly).ToArray();
        var production = all.Where(r => r.Surface == GoldPromptSurface.ProductionLongPlusShort).ToArray();
        var chunked = all.Where(r => r.Surface == GoldPromptSurface.ChunkedPerChunk).ToArray();

        var bucketed = shortOnly.Length + production.Length + chunked.Length;
        if (bucketed != all.Count)
        {
            var orphans = OrphanLabels(all, BucketedSurfaces);
            throw new InvalidOperationException(
                $"{all.Count - bucketed} scored record(s) belong to NO per-surface bucket, so they would " +
                "be counted only in the mixed ALL aggregate - the silent surface-mixing this split exists " +
                "to prevent. Add the surface to GoldPromptSurface AND to Split's buckets, or stop tagging " +
                "records with it. Offenders: " + string.Join(", ", orphans));
        }

        return new SurfaceSplitScores(
            Aggregate(shortOnly), shortOnly.Length,
            Aggregate(production), production.Length,
            Aggregate(chunked), chunked.Length,
            Aggregate(all), all.Count);
    }

    /// <summary>
    /// Human-readable name of a surface, used in report headings so an operator reading the output
    /// knows which prompt the numbers came from without consulting the source.
    /// </summary>
    internal static string Describe(GoldPromptSurface surface) => surface switch
    {
        GoldPromptSurface.ShortPipelineOnly => "short pipeline instruction ALONE (legacy harness surface)",
        GoldPromptSurface.ProductionLongPlusShort =>
            "PRODUCTION long+short ([CHARACTER_REGISTER] + ProofreadHe/En + short pipeline)",
        GoldPromptSurface.ChunkedPerChunk =>
            "PRODUCTION per-chunk ([CHARACTER_REGISTER] + [CONTEXT_BEFORE] overlap + ProofreadHe/En, " +
            "one call per chunk, input wrapped in [TEXT_TO_CORRECT])",
        _ => throw new ArgumentOutOfRangeException(nameof(surface), surface, "unknown prompt surface")
    };
}
