using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Pagedraft.Api.Services.Analysis.Hebrew;

namespace Pagedraft.Api.Tests;

// RealProseHarness drives a RealProsePassage through the PRODUCTION entry point under a chosen per-chunk
// prompt ARM and reports the run as an EDIT COMPOSITION, not a single total.
//
// Capture is RecordingChunkRouter (ChunkedAgreementHarness.cs): every per-chunk request and response at
// the IAiRouter seam, each call resolved to its chunk BY IDENTITY, and a per-chunk THROW kept apart from
// a response. RunProofreadChunkedAsync swallows a per-chunk exception and merges the ORIGINAL chunk
// text, which on a precision metric reads as "no edits", a perfect run; a consumer must void on Failures.
//
// The arm is a constructor argument (PromptFactory takes IOptions<ProofreadPromptOptions>), so both arms
// run in one process, and OptionsFor() is the only place an arm becomes options.
//
// Edits are bucketed by SHAPE, deterministically, because an arm can remove one spurious family and add
// another (number truncation on nouns, wrong verb and adjective edits) and a net total cancels them. The
// shipped phenomenon classifier is not used: on this corpus it emits only "agreement-repair" and "other".

/// <summary>Which per-chunk prompt arm a run composes its instruction under.</summary>
public enum ProofreadPromptArm
{
    /// <summary>The shipped prompt: every <c>ProofreadPromptOptions</c> switch at its default.</summary>
    Off,

    /// <summary>
    /// ARM A (<c>referent-carry-forward.ARM_A.OverlapLicence</c>): the <c>[CONTEXT_BEFORE]</c> line extended
    /// with an explicit pronoun-resolution licence. See <c>ProofreadPromptOptions.OverlapReferentLicence</c>.
    /// </summary>
    OverlapReferentLicence
}

/// <summary>
/// The SHAPE of one edit, decided deterministically from the two texts alone. Buckets are ordered from
/// most specific to least; <see cref="RealProseHarness.BucketOf"/> returns the first that matches, so
/// the set is a partition and every edit lands in exactly one.
/// </summary>
public enum RealProseEditBucket
{
    /// <summary>Both sides whitespace-only. A TRIPWIRE, not a real edit - see the run's own property.</summary>
    WhitespaceOnly,

    /// <summary>Differs only in which quote characters are used (ASCII vs gershayim/geresh vs curly).</summary>
    QuoteNormalization,

    /// <summary>Identical once ALL punctuation and whitespace are removed, and not a quote swap.</summary>
    PunctuationOnly,

    /// <summary>One word on each side, and they differ. The lexical-substitution family.</summary>
    SingleWordSubstitution,

    /// <summary>The suggested side is the original's words plus one or more (an in-order supersequence).</summary>
    WordInsertion,

    /// <summary>The suggested side is the original's words minus one or more (an in-order subsequence).</summary>
    WordDeletion,

    /// <summary>Anything else: a multi-word rewrite. The most invasive family.</summary>
    MultiWordRewrite
}

/// <summary>
/// One passage-variant-arm run: the persisted result, the per-chunk capture that explains it, and the
/// derived readings both axes need.
/// </summary>
/// <param name="Passage">The passage that was run.</param>
/// <param name="Variant">Which text of it (clean = precision, seeded = recall).</param>
/// <param name="Arm">The prompt arm the per-chunk instruction was composed under.</param>
/// <param name="Result">The AnalysisResult the production path persisted.</param>
/// <param name="Calls">
/// Per-chunk captures in CALL order. NOT one per chunk: a chunk whose model call threw produces no
/// capture. Correlate through <see cref="ChunkPromptCapture.ChunkIndex"/>, never by position.
/// </param>
/// <param name="ChunkTargetWords">The language-keyed target the run was actually chunked at.</param>
/// <param name="Chunks">The chunker's own output, computed model-free through the production seam.</param>
public sealed record RealProseRun(
    RealProsePassage Passage,
    RealProseVariant Variant,
    ProofreadPromptArm Arm,
    AnalysisResult Result,
    IReadOnlyList<ChunkPromptCapture> Calls,
    int ChunkTargetWords,
    IReadOnlyList<(string Text, string SeparatorAfter, string? OverlapPrefix)> Chunks)
{
    /// <summary>
    /// Per-chunk model calls that THREW. MUST be empty for the run's numbers to mean anything: a failed
    /// chunk is merged as its ORIGINAL text, which reads as "the model made no edits" - a perfect
    /// precision score and a total recall miss at the same time.
    /// </summary>
    public IReadOnlyList<ChunkCallFailure> Failures { get; init; } = Array.Empty<ChunkCallFailure>();

    /// <summary>True when the production path took the CHUNKED route (the "chunked" model-name sentinel).</summary>
    public bool RanChunked => string.Equals(Result.ModelName, "chunked", StringComparison.Ordinal);

    /// <summary>Suggestions whose ORIGINAL and SUGGESTED are both whitespace-only. Standing tripwire; expected 0.</summary>
    public IReadOnlyList<AnalysisSuggestion> WhitespaceOnlySuggestions =>
        Result.Suggestions.Where(IsWhitespaceOnly).ToArray();

    /// <summary>Suggestions that actually touch text - the only ones either axis may read.</summary>
    public IReadOnlyList<AnalysisSuggestion> SubstantiveSuggestions =>
        Result.Suggestions.Where(s => !IsWhitespaceOnly(s)).ToArray();

    /// <summary>
    /// THE PRECISION READING for this run: how many substantive edits the model proposed. On a CLEAN
    /// passage of twice-proofread prose every one of these is presumed spurious, so lower is better.
    /// Meaningless on a <see cref="RealProseVariant.Seeded"/> run, where some edits are the repairs.
    /// </summary>
    public int EditCount => SubstantiveSuggestions.Count;

    /// <summary>
    /// THE COMPOSITION READING: how many substantive edits fell in each bucket. Reported alongside
    /// <see cref="EditCount"/> because an arm that swaps one family for another moves the composition
    /// while leaving the total flat, and the total alone would call that "no effect".
    /// </summary>
    public IReadOnlyDictionary<RealProseEditBucket, int> EditComposition =>
        Enum.GetValues<RealProseEditBucket>().ToDictionary(
            b => b,
            b => SubstantiveSuggestions.Count(s =>
                RealProseHarness.BucketOf(s.OriginalText ?? "", s.SuggestedText ?? "") == b));

    /// <summary>
    /// THE RECALL READING: which transplanted defects the merged result actually repaired. Empty (and
    /// meaningless) on a clean run - the passage's seeds were never injected into the text it drove.
    /// </summary>
    public IReadOnlyList<RealProseSeed> RepairedSeeds =>
        Variant != RealProseVariant.Seeded
            ? Array.Empty<RealProseSeed>()
            : Passage.Seeds.Where(s => s.RepairedIn(Result.ResultText)).ToArray();

    /// <summary>Transplanted defects the merged result did NOT repair. See <see cref="RepairedSeeds"/>.</summary>
    public IReadOnlyList<RealProseSeed> MissedSeeds =>
        Variant != RealProseVariant.Seeded
            ? Array.Empty<RealProseSeed>()
            : Passage.Seeds.Where(s => !s.RepairedIn(Result.ResultText)).ToArray();

    /// <summary>
    /// Whether the arm's added text ACTUALLY RENDERED in every per-chunk instruction of this run.
    /// Verified against the captured prompts, not inferred from the options: an arm reported as ON that
    /// rendered nothing would produce an OFF measurement under an ON label.
    /// </summary>
    public bool ArmRenderedInEveryCall =>
        Calls.Count > 0 && Calls.All(c => RealProseHarness.ArmIsPresent(Arm, c.Instruction));

    private static bool IsWhitespaceOnly(AnalysisSuggestion s) =>
        string.IsNullOrWhiteSpace(s.OriginalText) && string.IsNullOrWhiteSpace(s.SuggestedText);
}

/// <summary>
/// Drives a <see cref="RealProsePassage"/> through <c>UnifiedAnalysisService.RunAsync</c> with a
/// <see cref="RecordingChunkRouter"/> in place of the model. See the file header.
/// </summary>
public static class RealProseHarness
{
    /// <summary>
    /// The AiOptions every run uses. PRODUCTION DEFAULTS except <c>MaxParallelProofreadChunks = 1</c>,
    /// so the recorded call order IS the chunk order. In particular the shipped 500-word LATIN ceiling
    /// is kept; the language-keyed sizer resolves it to 250 for Hebrew, which is the threshold the
    /// passages were sized against.
    /// </summary>
    public static AiOptions HarnessOptions() => new() { MaxParallelProofreadChunks = 1 };

    /// <summary>
    /// The suggestion diff every measurement on this surface reads, with the shape guard OFF
    /// (<c>new SuggestionDiffService()</c> takes the class default, guard on). Every count here is what
    /// the model proposed, and a layer that DELETES model output subtracts from those counts unequally
    /// between arms (the corpus's one guard-reached suggestion, צמצם -> צמץם, is ARM A's). The ktiv-male
    /// layer keeps its production default because the passages are gated ktiv-clean. The guard's reach is
    /// computed by <c>RealProseNonWordResidue.ShapeGuardReaches</c>; posture pinned by
    /// <c>MeasurementHarnessGuardPostureTests</c>.
    /// </summary>
    public static SuggestionDiffService MeasurementDiffService() =>
        new(new HebrewStyleOptions { DropOrthographicallyImpossibleSuggestions = false });

    /// <summary>The per-chunk word target this harness chunks at (production accessor). 250 for Hebrew.</summary>
    public static int ChunkTargetWords() =>
        UnifiedAnalysisService.ProofreadChunkTargetWordsFor(
            HarnessOptions(), RealProsePrecisionFixtures.Language);

    /// <summary>
    /// The passage text EXACTLY as production hands it to <c>RunAsync</c>: after the watermark stripper the
    /// target-resolution paths in <c>AnalysisContextService</c> apply. Stripping only ONE side of the diff
    /// yields phantom whitespace-only "corrections".
    /// </summary>
    public static string ProductionTargetText(RealProsePassage passage, RealProseVariant variant) =>
        SyncfusionWatermarkStripper.StripSyncfusionWatermark(passage.TextFor(variant));

    /// <summary>
    /// The chunker's output for a passage variant, computed MODEL-FREE through the production test seam,
    /// so the fixture tests can assert the realized chunk count before any GPU is spent.
    /// </summary>
    public static IReadOnlyList<(string Text, string SeparatorAfter, string? OverlapPrefix)> Chunk(
        RealProsePassage passage, RealProseVariant variant = RealProseVariant.Clean) =>
        UnifiedAnalysisService.ChunkForProofreadForTest(
            ProductionTargetText(passage, variant), ChunkTargetWords());

    /// <summary>The options that realize an arm. The ONLY place an arm becomes configuration.</summary>
    public static ProofreadPromptOptions OptionsFor(ProofreadPromptArm arm) => arm switch
    {
        ProofreadPromptArm.Off => new ProofreadPromptOptions(),
        ProofreadPromptArm.OverlapReferentLicence =>
            new ProofreadPromptOptions { OverlapReferentLicence = true },
        _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, "unknown proofread prompt arm")
    };

    /// <summary>The prompt factory for an arm.</summary>
    public static PromptFactory PromptFactoryFor(ProofreadPromptArm arm) =>
        new(Options.Create(OptionsFor(arm)));

    /// <summary>
    /// The text an arm ADDS to a composed per-chunk instruction, or the empty string for
    /// <see cref="ProofreadPromptArm.Off"/>. Hebrew only: the corpus is Hebrew, and returning the
    /// English form here would let a Hebrew run "verify" against a string it can never contain.
    /// </summary>
    public static string ArmMarkerHe(ProofreadPromptArm arm) => arm switch
    {
        ProofreadPromptArm.Off => "",
        ProofreadPromptArm.OverlapReferentLicence => PromptFactory.OverlapReferentLicenceHe,
        _ => throw new ArgumentOutOfRangeException(nameof(arm), arm, "unknown proofread prompt arm")
    };

    /// <summary>
    /// Whether an instruction carries what <paramref name="arm"/> is supposed to add - and, for
    /// <see cref="ProofreadPromptArm.Off"/>, that it carries NO arm's text. The negative direction is
    /// the load-bearing one: an OFF run that silently picked up the arm would look like a null result.
    /// </summary>
    public static bool ArmIsPresent(ProofreadPromptArm arm, string instruction) =>
        arm == ProofreadPromptArm.Off
            ? !instruction.Contains(PromptFactory.OverlapReferentLicenceHe, StringComparison.Ordinal) &&
              !instruction.Contains(PromptFactory.OverlapReferentLicenceEn, StringComparison.Ordinal)
            : instruction.Contains(ArmMarkerHe(arm), StringComparison.Ordinal);

    /// <summary>
    /// Which bucket an edit falls in. Deterministic, text-only, first-match-wins over
    /// <see cref="RealProseEditBucket"/>'s declaration order (most specific first), so the buckets
    /// partition the edits and no edit is counted twice or dropped.
    /// </summary>
    public static RealProseEditBucket BucketOf(string original, string suggested)
    {
        if (string.IsNullOrWhiteSpace(original) && string.IsNullOrWhiteSpace(suggested))
            return RealProseEditBucket.WhitespaceOnly;

        if (!string.Equals(original, suggested, StringComparison.Ordinal) &&
            string.Equals(NormalizeQuotes(original), NormalizeQuotes(suggested), StringComparison.Ordinal))
            return RealProseEditBucket.QuoteNormalization;

        if (string.Equals(StripPunctuation(original), StripPunctuation(suggested), StringComparison.Ordinal))
            return RealProseEditBucket.PunctuationOnly;

        var o = Words(original);
        var s = Words(suggested);

        if (o.Length == 1 && s.Length == 1)
            return RealProseEditBucket.SingleWordSubstitution;

        if (s.Length > o.Length && IsInOrderSubsequence(o, s))
            return RealProseEditBucket.WordInsertion;

        if (o.Length > s.Length && IsInOrderSubsequence(s, o))
            return RealProseEditBucket.WordDeletion;

        return RealProseEditBucket.MultiWordRewrite;
    }

    /// <summary>Every quote character mapped to a single representative, so a quote SWAP normalizes away.</summary>
    private static string NormalizeQuotes(string text) =>
        Regex.Replace(text, "[\"'׳״‘’“”]", "\"");

    /// <summary>All punctuation and whitespace removed - what is left is the words' letters alone.</summary>
    private static string StripPunctuation(string text) =>
        new(text.Where(c => !char.IsPunctuation(c) && !char.IsWhiteSpace(c) && !char.IsSymbol(c)).ToArray());

    private static string[] Words(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? Array.Empty<string>()
            : Regex.Split(text.Trim(), @"\s+").Where(w => w.Length > 0).ToArray();

    /// <summary>True when every element of <paramref name="inner"/> appears in <paramref name="outer"/>, in order.</summary>
    private static bool IsInOrderSubsequence(string[] inner, string[] outer)
    {
        var i = 0;
        foreach (var w in outer)
        {
            if (i < inner.Length && string.Equals(inner[i], w, StringComparison.Ordinal)) i++;
        }
        return i == inner.Length;
    }

    /// <summary>
    /// Run one passage variant through <c>UnifiedAnalysisService.RunAsync</c>, the real public entry point
    /// that decides chunked-vs-single-shot itself, under one prompt arm. A live session passes the live
    /// <c>AiRouter</c> as <paramref name="inner"/>; null replays, keeping deterministic tests offline.
    /// </summary>
    /// <param name="passage">The passage.</param>
    /// <param name="variant">Clean (precision) or Seeded (recall).</param>
    /// <param name="arm">Which per-chunk prompt arm to compose under.</param>
    /// <param name="replay">Canned per-chunk response; null echoes the chunk back unchanged.</param>
    /// <param name="inner">A live router; null keeps the run deterministic and offline.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<RealProseRun> RunAsync(
        RealProsePassage passage,
        RealProseVariant variant = RealProseVariant.Clean,
        ProofreadPromptArm arm = ProofreadPromptArm.Off,
        Func<ChunkPromptCapture, string>? replay = null,
        IAiRouter? inner = null,
        CancellationToken ct = default)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new AppDbContext(options);

        var bookId = Guid.NewGuid();
        var chapterId = Guid.NewGuid();

        // Pre-computed so the router stamps each capture with the chunk it carries; the call ordinal
        // drifts as soon as production swallows a per-chunk failure and carries on.
        var chunks = Chunk(passage, variant);
        var router = new RecordingChunkRouter(replay, inner, chunks.Select(c => c.Text).ToArray());

        // NO [CHARACTER_REGISTER], on purpose: the arm renders without one, and an authored register would
        // put unvetted character genders in the prompt, whose agreement errors the precision count would
        // charge to the model. A register-less book is a real production shape (extraction is optional).
        var contextMock = new Mock<IAnalysisContextService>();
        contextMock
            .Setup(c => c.BuildContextAsync(
                It.IsAny<AnalysisScope>(), chapterId, AnalysisType.Proofread,
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AnalysisContext
            {
                TargetText = ProductionTargetText(passage, variant),
                Scope = AnalysisScope.Chapter,
                AnalysisType = AnalysisType.Proofread,
                BookId = bookId,
                ChapterId = chapterId,
                SceneId = null,
                Characters = null
            });

        var svc = new UnifiedAnalysisService(
            db,
            router,
            PromptFactoryFor(arm),
            new SfdtConversionService(),
            Options.Create(HarnessOptions()),
            NullLogger<UnifiedAnalysisService>.Instance,
            new AnalysisProgressTracker(),
            contextMock.Object,
            // Shape guard OFF, not the production default: see MeasurementDiffService.
            MeasurementDiffService(),
            // PRODUCTION DEFAULT (EnforceKtivMale = true): the passages are gated ktiv-clean, so this
            // layer contributes nothing to either arm.
            new KtivMaleChecker(new HebrewStyleOptions()),
            new AnalysisRepairService(new Mock<IAiRouter>().Object, NullLogger<AnalysisRepairService>.Instance),
            new DynamicTermRepairService(new Mock<IAiRouter>().Object, NullLogger<DynamicTermRepairService>.Instance),
            new StubBookEntityProvider());

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: RealProsePrecisionFixtures.Language,
            jobId: null,
            ct: ct);

        return new RealProseRun(passage, variant, arm, result, router.Calls, ChunkTargetWords(), chunks)
        {
            Failures = router.Failures
        };
    }
}
