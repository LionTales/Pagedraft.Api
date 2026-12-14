using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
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

// The attribution instrument for the chunked proofread path: a recording IAiRouter plus a runner that
// drives the REAL public entry point, UnifiedAnalysisService.RunAsync, which routes to the private
// RunProofreadChunkedAsync when
//     WordCount(inputText) > ProofreadChunkTargetWordsFor(opts, language, tier)   (~250 for Hebrew).
// Nothing reflects into the private method: the routing decision lives in RunAsync, and reflecting past
// it would measure a regime the product cannot enter.
//
// Per chunk and in order it captures the composed instruction, the [CHARACTER_REGISTER] block, the
// [CONTEXT_BEFORE] overlap, the unwrapped chunk text and the model's response; without that a failed run
// says only that it failed. RecordingChunkRouter replays (no GPU, no network) unless given an inner live
// router, which is the only change between the two runs.
//
// MaxParallelProofreadChunks is forced to 1 (HarnessOptions) so the recorded call order is the chunk
// order, and the harness tests check recorded chunk texts against the real chunker's in order, so a
// parallelism change fails loudly instead of silently permuting the matrix.

/// <summary>Everything one per-chunk model call carried, captured at the <see cref="IAiRouter"/> seam:
/// what <c>RunProofreadChunkedAsync</c> composed, before <c>AiRouter</c> appends its system message and
/// short pipeline instruction.</summary>
/// <param name="CallIndex">
/// Order in which the router was INVOKED (0-based), failed calls included. NOT the chunk index: production
/// catches a per-chunk exception and carries on, so a failed chunk leaves no capture and later captures sit
/// earlier in the list than their chunk index. Correlate on <paramref name="ChunkIndex"/>.
/// </param>
/// <param name="ChunkIndex">The chunk this call carried, resolved BY IDENTITY against the chunker's
/// output; <see cref="RecordingChunkRouter.UnknownChunkIndex"/> (-1) when the text matched no chunk.</param>
/// <param name="WrappedInputText">The request's InputText, verbatim (wrapped on the chunked path).</param>
/// <param name="ChunkText">The chunk text with the [TEXT_TO_CORRECT] markers removed.</param>
/// <param name="CharacterRegisterBlock">The [CHARACTER_REGISTER] content, or null when absent.</param>
/// <param name="OverlapPrefix">The [CONTEXT_BEFORE] content, or null when the chunk carried none.</param>
/// <param name="ResponseContent">What the router returned for this chunk (replayed or live).</param>
public sealed record ChunkPromptCapture(
    int CallIndex,
    int ChunkIndex,
    string Instruction,
    string WrappedInputText,
    string ChunkText,
    bool HasCharacterRegisterBlock,
    string? CharacterRegisterBlock,
    string? OverlapPrefix,
    string Language,
    AiTier? Tier,
    AiTaskType TaskType,
    string ResponseContent)
{
    // No "does the whole prompt mention this name" helper on purpose: the register always renders the
    // name, so separation is measured with the [CHARACTER_REGISTER] block REMOVED, which each consumer does
    // itself (ChunkedAgreementLiveTests.MentionsNameOutsideRegister, ChunkedAgreementHarnessTests.WithoutRegisterBlock).

    /// <summary>True when the chunk's own TEXT contains <paramref name="span"/>.</summary>
    public bool ChunkContains(string span) => ChunkText.Contains(span, StringComparison.Ordinal);

    /// <summary>True when the OVERLAP the chunk carried contains <paramref name="span"/>.</summary>
    public bool OverlapContains(string span) =>
        OverlapPrefix is not null && OverlapPrefix.Contains(span, StringComparison.Ordinal);
}

/// <summary>
/// A per-chunk model call that THREW instead of returning; see <see cref="RecordingChunkRouter.Failures"/>.
/// </summary>
/// <param name="CallIndex">Order in which the router was invoked (0-based, counting failed calls). NOT
/// the chunk index; correlate on <paramref name="ChunkIndex"/>.</param>
/// <param name="ChunkIndex">The chunk whose text the failed call carried, resolved by IDENTITY against the
/// chunker's output. <see cref="RecordingChunkRouter.UnknownChunkIndex"/> (-1) when unmatched.</param>
/// <param name="Message">The exception's message (first 400 chars).</param>
public sealed record ChunkCallFailure(
    int CallIndex, int ChunkIndex, string ChunkText, string ExceptionType, string Message);

/// <summary>
/// The capture instrument: an <see cref="IAiRouter"/> that records every request/response pair and
/// either REPLAYS a canned per-chunk response (deterministic) or DELEGATES to a real inner router (live).
/// </summary>
public sealed class RecordingChunkRouter : IAiRouter
{
    /// <summary>The markers <c>RunProofreadChunkedAsync</c> wraps each chunk's input in.</summary>
    public const string TextToCorrectOpen = "[TEXT_TO_CORRECT]";
    public const string TextToCorrectClose = "[/TEXT_TO_CORRECT]";

    /// <summary>Sentinel for "this call's text matched no chunk", stamped instead of guessing an index.</summary>
    public const int UnknownChunkIndex = -1;

    private readonly object _gate = new();
    private readonly List<ChunkPromptCapture> _calls = new();
    private readonly List<ChunkCallFailure> _failures = new();
    private readonly Func<ChunkPromptCapture, string>? _replay;
    private readonly IAiRouter? _inner;

    /// <summary>The chunker's chunk texts in order, or empty when the caller supplied none.</summary>
    private readonly string[] _chunkTexts;

    /// <summary>Which chunk indexes have already been claimed by a call. See <see cref="ResolveChunkIndex"/>.</summary>
    private readonly bool[] _claimed;

    /// <summary>Invocation counter for <see cref="ChunkPromptCapture.CallIndex"/>: every call, failed or not.</summary>
    private int _invocations;

    /// <param name="replay">Canned response for a chunk, given its capture with an empty
    /// <c>ResponseContent</c>. Null echoes the request's InputText, which the chunked path's marker
    /// stripping turns back into the untouched chunk.</param>
    /// <param name="inner">When non-null the call is DELEGATED to this router and the real response
    /// recorded; <paramref name="replay"/> is then ignored.</param>
    /// <param name="chunkTexts">The chunker's chunk texts IN ORDER (<c>ChunkedAgreementHarness.Chunk</c>),
    /// used to stamp each capture's chunk index. Omitted, every <c>ChunkIndex</c> is
    /// <see cref="UnknownChunkIndex"/>, never the call ordinal.</param>
    public RecordingChunkRouter(
        Func<ChunkPromptCapture, string>? replay = null,
        IAiRouter? inner = null,
        IReadOnlyList<string>? chunkTexts = null)
    {
        _replay = replay;
        _inner = inner;
        _chunkTexts = chunkTexts?.ToArray() ?? Array.Empty<string>();
        _claimed = new bool[_chunkTexts.Length];
    }

    /// <summary>
    /// WHICH CHUNK this call carries, by IDENTITY: production swallows a per-chunk throw and carries on,
    /// so the capture's list position drifts from the chunk index once any chunk fails. Exact match first, then
    /// trimmed (the single-shot control's input is the whole un-wrapped target text, which the chunker
    /// trims). A matched index is CLAIMED, so identical chunk texts are consumed in call order (chunk
    /// order, with <c>MaxParallelProofreadChunks = 1</c>); a call matching nothing left gets
    /// <see cref="UnknownChunkIndex"/>. Callers must hold <c>_gate</c>.
    /// </summary>
    private int ResolveChunkIndex(string chunkText)
    {
        for (var i = 0; i < _chunkTexts.Length; i++)
            if (!_claimed[i] && string.Equals(_chunkTexts[i], chunkText, StringComparison.Ordinal))
            {
                _claimed[i] = true;
                return i;
            }

        for (var i = 0; i < _chunkTexts.Length; i++)
            if (!_claimed[i] && string.Equals(_chunkTexts[i].Trim(), chunkText.Trim(), StringComparison.Ordinal))
            {
                _claimed[i] = true;
                return i;
            }

        return UnknownChunkIndex;
    }

    /// <summary>Every captured call, in the order the router was invoked.</summary>
    public IReadOnlyList<ChunkPromptCapture> Calls
    {
        get { lock (_gate) return _calls.ToArray(); }
    }

    /// <summary>
    /// Per-chunk calls that THREW. <c>RunProofreadChunkedAsync</c> catches every per-chunk exception but
    /// the caller's cancellation, records a <c>FallbackError</c> outcome and merges the ORIGINAL chunk
    /// text, so a chunk that 500s reads exactly like one the model declined to change, and
    /// <see cref="Calls"/> is just one shorter (a capture is appended only after a successful await).
    /// Capturing the throw here, then rethrowing it unchanged, lets a run tell a transport failure from a
    /// model result.
    /// </summary>
    public IReadOnlyList<ChunkCallFailure> Failures
    {
        get { lock (_gate) return _failures.ToArray(); }
    }

    public async Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        var instruction = request.Instruction ?? "";
        var registerBlock = Section(instruction, "CHARACTER_REGISTER");
        var overlap = Section(instruction, "CONTEXT_BEFORE");

        var chunkText = Unwrap(request.InputText);

        int index;
        int chunkIndex;
        lock (_gate)
        {
            // A dedicated counter, NOT _calls.Count: a failed call is never added to _calls, so sharing it
            // would give a failure the same index as the next successful call.
            index = _invocations++;
            chunkIndex = ResolveChunkIndex(chunkText);
        }

        var probe = new ChunkPromptCapture(
            CallIndex: index,
            ChunkIndex: chunkIndex,
            Instruction: instruction,
            WrappedInputText: request.InputText,
            ChunkText: chunkText,
            HasCharacterRegisterBlock: registerBlock is not null,
            CharacterRegisterBlock: registerBlock,
            OverlapPrefix: overlap,
            Language: request.Language,
            Tier: request.Tier,
            TaskType: request.TaskType,
            ResponseContent: "");

        string content;
        string provider;
        string model;
        if (_inner is not null)
        {
            AiResponse live;
            try
            {
                live = await _inner.CompleteAsync(request, cancellationToken);
            }
            catch (Exception ex)
            {
                // Record, then RETHROW unchanged: production's own per-chunk catch still runs and still
                // falls back to the original text, so the pipeline behaves exactly as it does in the
                // product. All this adds is that the failure is no longer silent. See Failures.
                lock (_gate)
                {
                    _failures.Add(new ChunkCallFailure(
                        index,
                        chunkIndex,
                        probe.ChunkText,
                        ex.GetType().Name,
                        ex.Message.Length > 400 ? ex.Message[..400] : ex.Message));
                }
                throw;
            }
            content = live.Content ?? "";
            provider = live.Provider;
            model = live.Model;
        }
        else
        {
            content = _replay?.Invoke(probe) ?? request.InputText;
            provider = "recording-chunk-router";
            model = "replay";
        }

        lock (_gate) _calls.Add(probe with { ResponseContent = content });

        return new AiResponse { Content = content, Provider = provider, Model = model };
    }

    /// <summary>
    /// Neither proofread path streams (both call <see cref="CompleteAsync"/>), so this exists only to
    /// satisfy the interface. It throws rather than returning empty: a silent empty stream would let a
    /// future caller believe it measured something.
    /// </summary>
    public async IAsyncEnumerable<string> StreamCompleteAsync(
        AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_inner is not null)
        {
            await foreach (var token in _inner.StreamCompleteAsync(request, cancellationToken))
                yield return token;
            yield break;
        }

        throw new NotSupportedException(
            "RecordingChunkRouter does not synthesize a stream. The proofread paths (single-shot and " +
            "chunked) both call CompleteAsync; a test reaching this has taken a different route than " +
            "the one this harness measures.");
    }

    /// <summary>The chunk text with the [TEXT_TO_CORRECT] wrapper removed (single-shot input is unwrapped).</summary>
    public static string Unwrap(string inputText)
    {
        var start = inputText.IndexOf(TextToCorrectOpen, StringComparison.Ordinal);
        if (start < 0) return inputText;
        start += TextToCorrectOpen.Length;
        var end = inputText.IndexOf(TextToCorrectClose, start, StringComparison.Ordinal);
        return end > start ? inputText.Substring(start, end - start) : inputText[start..];
    }

    /// <summary>
    /// The content of a <c>[NAME]...[/NAME]</c> section, or null when absent. Reads ONLY the LEADING
    /// section block: the ProofreadHe body names <c>[CONTEXT_BEFORE]...[/CONTEXT_BEFORE]</c> in its own
    /// prose, so a first-occurrence scan would report an overlap on a chunk that carried none.
    /// <c>PromptFactory.AppendSection</c> emits every section BEFORE the body as
    /// <c>[NAME]\n{content}\n[/NAME]\n\n</c>, so the parse walks that prefix and stops at the first
    /// thing that is not a section.
    /// </summary>
    public static string? Section(string instruction, string name) =>
        LeadingSections(instruction).TryGetValue(name, out var content) ? content : null;

    /// <summary>Every section in the instruction's leading section block, in order. See <see cref="Section"/>.</summary>
    public static IReadOnlyDictionary<string, string> LeadingSections(string instruction)
    {
        var sections = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(instruction)) return sections;

        var pos = 0;
        while (pos < instruction.Length && instruction[pos] == '[')
        {
            var nameEnd = instruction.IndexOf("]\n", pos, StringComparison.Ordinal);
            if (nameEnd < 0) break;

            var name = instruction[(pos + 1)..nameEnd];
            if (name.Length == 0 || name.Contains('\n') || name.StartsWith('/')) break;

            var close = $"\n[/{name}]\n\n";
            var closeAt = instruction.IndexOf(close, nameEnd, StringComparison.Ordinal);
            if (closeAt < 0) break;

            sections[name] = instruction[(nameEnd + 2)..closeAt];
            pos = closeAt + close.Length;
        }

        return sections;
    }
}

/// <summary>One harness run: the persisted result plus the per-chunk capture that explains it.</summary>
/// <param name="Result">The AnalysisResult the production path persisted.</param>
/// <param name="Calls">Per-chunk captures, in call order; one shorter per chunk whose model call threw,
/// so NOT positionally aligned with <paramref name="Chunks"/>. Correlate through
/// <see cref="ChunkPromptCapture.ChunkIndex"/>.</param>
/// <param name="ChunkTargetWords">The language-keyed target the run was actually chunked at.</param>
/// <param name="Chunks">The chunker's own output, computed MODEL-FREE through
/// <c>UnifiedAnalysisService.ChunkForProofreadForTest</c>, so a test can prove the captures line up with
/// the real chunking.</param>
public sealed record ChunkedAgreementRun(
    ChunkedAgreementFixture Fixture,
    AnalysisResult Result,
    IReadOnlyList<ChunkPromptCapture> Calls,
    int ChunkTargetWords,
    IReadOnlyList<(string Text, string SeparatorAfter, string? OverlapPrefix)> Chunks)
{
    /// <summary>
    /// Per-chunk model calls that threw (empty on every deterministic run). See
    /// <see cref="RecordingChunkRouter.Failures"/>: a non-empty list means the run's "not corrected"
    /// verdicts are TRANSPORT failures, not model results, and no agreement conclusion may be drawn
    /// from it.
    /// </summary>
    public IReadOnlyList<ChunkCallFailure> Failures { get; init; } = Array.Empty<ChunkCallFailure>();

    /// <summary>True when the production path took the CHUNKED route (the "chunked" model sentinel).</summary>
    public bool RanChunked => string.Equals(Result.ModelName, "chunked", StringComparison.Ordinal);

    /// <summary>
    /// The capture for the chunk that carries the fixture's error span, found BY
    /// <see cref="ChunkPromptCapture.ChunkIndex"/>, never by list position. NULL when that chunk's model
    /// call THREW: production swallows the throw and carries on, so <see cref="Calls"/> is one shorter
    /// and a positional read would throw or silently return a NEIGHBOUR chunk's capture.
    /// </summary>
    public ChunkPromptCapture? ErrorChunkCall =>
        Calls.FirstOrDefault(c => c.ChunkIndex == Fixture.ExpectedErrorChunkIndex);

    /// <summary>
    /// Suggestions whose ORIGINAL and SUGGESTED are both whitespace-only, i.e. an edit that changes no
    /// text. EMPTY for an untouched round trip on the production regime
    /// (<c>ChunkedAgreementSanitizerArtifactTests</c>). Kept as a TRIPWIRE: an asymmetric normalization
    /// (see <see cref="ChunkedAgreementHarness.ProductionTargetText"/>) would fill the over-correction
    /// column with edits no model made, and this split makes that visible.
    /// </summary>
    public IReadOnlyList<AnalysisSuggestion> WhitespaceOnlySuggestions =>
        Result.Suggestions.Where(IsWhitespaceOnly).ToArray();

    /// <summary>Suggestions that actually touch text - the only ones an agreement verdict may read.</summary>
    public IReadOnlyList<AnalysisSuggestion> SubstantiveSuggestions =>
        Result.Suggestions.Where(s => !IsWhitespaceOnly(s)).ToArray();

    private static bool IsWhitespaceOnly(AnalysisSuggestion s) =>
        string.IsNullOrWhiteSpace(s.OriginalText) && string.IsNullOrWhiteSpace(s.SuggestedText);

    /// <summary>
    /// What the merged result MUST be for a given per-chunk model output: each chunk's output with its
    /// blank lines collapsed (what the sanitizer does to every response), rejoined by the chunker's own
    /// <c>SeparatorAfter</c> - which is appended AFTER sanitization and therefore survives. Stated
    /// independently of the production sanitizer so it is a CLAIM about the pipeline rather than a
    /// restatement of it.
    /// </summary>
    public string ExpectedMergedResult(Func<string, string>? perChunkEdit = null)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < Chunks.Count; i++)
        {
            var text = perChunkEdit is null ? Chunks[i].Text : perChunkEdit(Chunks[i].Text);
            sb.Append(ChunkedAgreementHarness.CollapseBlankLines(text));
            if (i < Chunks.Count - 1)
                sb.Append(Chunks[i].SeparatorAfter);
        }
        return sb.ToString();
    }
}

/// <summary>
/// Drives a <see cref="ChunkedAgreementFixture"/> through the production entry point with a
/// <see cref="RecordingChunkRouter"/> in place of the model.
/// </summary>
public static class ChunkedAgreementHarness
{
    /// <summary>
    /// PRODUCTION DEFAULTS except <c>MaxParallelProofreadChunks = 1</c>, so the recorded call order IS the
    /// chunk order. <c>ProofreadChunkTargetWords</c> keeps its shipped 500 Latin ceiling (~250 for Hebrew
    /// after the language-keyed sizer); lowering it to force chunking on a short input would size the
    /// fixtures against a threshold the product never uses.
    /// </summary>
    public static AiOptions HarnessOptions() => new() { MaxParallelProofreadChunks = 1 };

    /// <summary>
    /// The suggestion diff every measurement on this surface reads, with the shape guard OFF (the
    /// <see cref="HebrewStyleOptions"/> class default ships <c>DropOrthographicallyImpossibleSuggestions = true</c>).
    /// This surface measures the MODEL: its over-correction column counts edits the model should not have
    /// made, and a guard that deletes the most obviously wrong of them flatters the model on that metric.
    /// The ktiv-male checker in <c>RunAsync</c> keeps the production default because it only ADDS
    /// suggestions and the fixtures are ktiv-clean. Pinned by <c>MeasurementHarnessGuardPostureTests</c>.
    /// </summary>
    public static SuggestionDiffService MeasurementDiffService() =>
        new(new HebrewStyleOptions { DropOrthographicallyImpossibleSuggestions = false });

    /// <summary>The per-chunk word target THIS harness will chunk a fixture at (production accessor).</summary>
    public static int ChunkTargetWordsFor(ChunkedAgreementFixture fixture) =>
        UnifiedAnalysisService.ProofreadChunkTargetWordsFor(HarnessOptions(), fixture.Language);

    /// <summary>
    /// The fixture text EXACTLY as production hands it to <c>RunAsync</c>: the chapter, scene and book
    /// resolvers run <c>SyncfusionWatermarkStripper.StripSyncfusionWatermark</c> first, and
    /// <c>SanitizeResponse</c> runs it again on the model's RESPONSE, collapsing <c>[\r\n]+</c> to one
    /// <c>\n</c>. Stripping only one side makes an echoing model return whitespace-only "corrections"
    /// nobody made (<c>ChunkedAgreementSanitizerArtifactTests</c>). The chunk texts do not move: the
    /// chunker splits on <c>(\n+)</c> and trims, so only each chunk's <c>SeparatorAfter</c> changes.
    /// </summary>
    public static string ProductionTargetText(ChunkedAgreementFixture fixture) =>
        SyncfusionWatermarkStripper.StripSyncfusionWatermark(fixture.Text);

    /// <summary>
    /// The chunker's output for a fixture, computed MODEL-FREE through the production test seam. This
    /// is the "assert the realized count by driving the chunker directly" step, and it is what the
    /// fixture tests gate on BEFORE any GPU is spent.
    /// </summary>
    public static IReadOnlyList<(string Text, string SeparatorAfter, string? OverlapPrefix)> Chunk(
        ChunkedAgreementFixture fixture) =>
        UnifiedAnalysisService.ChunkForProofreadForTest(
            ProductionTargetText(fixture), ChunkTargetWordsFor(fixture));

    /// <summary>
    /// Run one fixture through <c>UnifiedAnalysisService.RunAsync</c> - the real public entry point,
    /// which decides chunked-vs-single-shot itself - with the recording router standing in for the
    /// model.
    /// </summary>
    /// <param name="fixture">The fixture to run.</param>
    /// <param name="replay">Canned per-chunk response; null echoes the chunk back unchanged.</param>
    /// <param name="inner">A live router; null keeps the run deterministic and offline.</param>
    public static async Task<ChunkedAgreementRun> RunAsync(
        ChunkedAgreementFixture fixture,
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

        // Pre-computed (model-free) so the router can stamp each capture with the index of the chunk it
        // actually carries. Without this the only correlation available is the call ORDINAL, which drifts
        // the moment production swallows a per-chunk failure and carries on.
        var chunks = Chunk(fixture);

        var router = new RecordingChunkRouter(replay, inner, chunks.Select(c => c.Text).ToArray());

        // The register arrives through the context service, as in production. Only Characters is set (no
        // StyleProfile, no PrecedingContext), which keeps the single-shot control's instruction equal to a
        // first chunk's (TheSingleChunkControl_RidesTheSingleShotPath_*).
        var contextMock = new Mock<IAnalysisContextService>();
        contextMock
            .Setup(c => c.BuildContextAsync(
                It.IsAny<AnalysisScope>(), chapterId, AnalysisType.Proofread,
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AnalysisContext
            {
                // Production parity, not the raw fixture: see ProductionTargetText.
                TargetText = ProductionTargetText(fixture),
                Scope = AnalysisScope.Chapter,
                AnalysisType = AnalysisType.Proofread,
                BookId = bookId,
                ChapterId = chapterId,
                SceneId = null,
                Characters = new CharacterRegister { Characters = fixture.Register }
            });

        var svc = new UnifiedAnalysisService(
            db,
            router,
            new PromptFactory(),
            new SfdtConversionService(),
            Options.Create(HarnessOptions()),
            NullLogger<UnifiedAnalysisService>.Instance,
            new AnalysisProgressTracker(),
            contextMock.Object,
            // GUARD OFF, not the production default: see MeasurementDiffService.
            MeasurementDiffService(),
            // PRODUCTION DEFAULT (EnforceKtivMale = true). A ktiv-male suggestion it adds would read as
            // model overreach, so the fixtures are gated ktiv-clean instead
            // (ChunkedAgreementFixtureTests.NoFixture_TripsTheDeterministicKtivMaleChecker).
            new KtivMaleChecker(new HebrewStyleOptions()),
            new AnalysisRepairService(new Mock<IAiRouter>().Object, NullLogger<AnalysisRepairService>.Instance),
            new DynamicTermRepairService(new Mock<IAiRouter>().Object, NullLogger<DynamicTermRepairService>.Instance),
            new StubBookEntityProvider());

        var result = await svc.RunAsync(
            AnalysisScope.Chapter,
            AnalysisType.Proofread,
            chapterId,
            customPrompt: null,
            language: fixture.Language,
            jobId: null,
            ct: ct);

        return new ChunkedAgreementRun(
            fixture, result, router.Calls, ChunkTargetWordsFor(fixture), chunks)
        {
            Failures = router.Failures
        };
    }

    /// <summary>
    /// A replay that applies the fixture's expected fix INSIDE the chunk that carries the error and
    /// echoes every other chunk unchanged ("a model that got it right"), to prove the replay seam and the
    /// merge carry a per-chunk edit through to the persisted result a live run is scored off.
    /// </summary>
    public static Func<ChunkPromptCapture, string> ReplayCorrectFix(ChunkedAgreementFixture fixture) =>
        capture => capture.ChunkContains(fixture.ErrorSpan)
            ? capture.WrappedInputText.Replace(fixture.ErrorSpan, fixture.ExpectedFix, StringComparison.Ordinal)
            : capture.WrappedInputText;

    /// <summary>
    /// Every run of line breaks collapsed to ONE, plus the surrounding trim: what the production response
    /// sanitizer (<c>SyncfusionWatermarkStripper</c>) does to every proofread output. On
    /// <see cref="ProductionTargetText"/> chunks it is the identity; it stays so
    /// <c>ExpectedMergedResult</c> states the sanitizer independently rather than restating it.
    /// </summary>
    public static string CollapseBlankLines(string text) =>
        Regex.Replace(text, @"[\r\n]+", "\n").Trim();

    /// <summary>Word count on the same rule the chunker uses (whitespace runs), for fixture calibration.</summary>
    public static int WordCount(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? 0
            : Regex.Split(text.Trim(), @"\s+").Count(s => s.Length > 0);
}
