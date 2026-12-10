using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;

namespace Pagedraft.Api.Services.Analysis;

/// <summary>
/// Read-only coverage status for a book's cached whole-book review (BookFinding rows). Surfaced by the
/// GET status endpoint so the FE can decide whether a (re)build is needed and render
/// progress. MIRRORS <see cref="BookSummaryStatus"/> so the FE reuses the same status/progress UI shape.
/// </summary>
public sealed class BookReviewStatus
{
    public Guid BookId { get; init; }
    public string Language { get; init; } = "he";

    /// <summary>True when at least one BookFinding row exists for (BookId, Language).</summary>
    public bool HasReview { get; init; }

    /// <summary>Total persisted findings for (BookId, Language).</summary>
    public int FindingCount { get; init; }

    /// <summary>
    /// Findings still at status <c>open</c> - never touched by the author. NOT derivable from
    /// <see cref="FindingCount"/> minus <see cref="ResolvedFindingCount"/>, because <c>acknowledged</c> is a
    /// third bucket that is neither.
    /// </summary>
    public int OpenFindingCount { get; init; }

    /// <summary>
    /// Findings at status <c>dismissed</c> or <c>done</c> - the same partition the shipped
    /// findings ledger calls "resolved" (its active group is open + acknowledged). Working-through progress is
    /// this over <see cref="FindingCount"/>, so the stage spine can render it WITHOUT downloading the whole
    /// findings list. Read the split from <see cref="FindingStatusPartition"/>; do not re-spell the status
    /// strings at a second call site.
    /// </summary>
    public int ResolvedFindingCount { get; init; }

    /// <summary>When the review was last (re)built (max UpdatedAt over the findings); null when none.</summary>
    public DateTimeOffset? LastUpdatedAt { get; init; }

    /// <summary>BookReview model id that produced the cached findings; null when none exist.</summary>
    public string? BuiltWithModel { get; init; }

    /// <summary>The resolved active BookReview model id (same resolution AiRouter uses). Surfaced so the FE
    /// can warn the review was built with a different model and show which model is now active.</summary>
    public string? ActiveModel { get; init; }

    /// <summary>True when cached findings exist AND their model differs from <see cref="ActiveModel"/>.</summary>
    public bool BuiltWithDifferentModel { get; init; }

    /// <summary>
    /// True when the review is STALE versus the briefs it was built over: the book summary (the L2 BookBrief
    /// + L1 ChapterBriefs the review reads) has been (re)built MORE RECENTLY than the newest finding, so the
    /// review reflects an older view of the book. Computed by comparing the latest finding UpdatedAt to the
    /// cached BookSummaryBaseline.UpdatedAt for (BookId, Language). False when no review or no summary.
    /// </summary>
    public bool StaleVsBriefs { get; init; }

    /// <summary>True when the book has usable structured briefs to review at all (BookBrief or ChapterBriefs).
    /// When false, a build cannot produce findings and the FE should prompt to build the summary first.</summary>
    public bool HasBriefs { get; init; }

    // Honest end-to-end coverage of the multi-pass (windowed MAP + reduce passes) build, so the FE can show
    // "N of M chapters" rather than trusting a silent-truncation-prone single call. The STATUS probe reads
    // ChaptersReviewed / ChaptersTotal from the persisted BookReviewCoverage row, so a partial build reports
    // reviewed < total after a reload; the build-time-only shape (WindowCount / RanSynthesis /
    // RanContinuityReduce / FailedWindows) is not persisted, so the status probe reports those as 0/false
    // and only the BUILD RESULT carries the precise counts.

    /// <summary>Chapters the last persisting build reviewed, from the BookReviewCoverage row; 0 when no
    /// coverage row exists.</summary>
    public int ChaptersReviewed { get; init; }

    /// <summary>The coverage denominator: the coverage row's total, else the book's reviewable (non-empty)
    /// chapter count.</summary>
    public int ChaptersTotal { get; init; }

    /// <summary>Number of windows the last build mapped over. Known only at build time; 0 on the status probe.</summary>
    public int WindowCount { get; init; }

    /// <summary>True when the synthesis reduce pass ran in the last build. Known only at build time; false on
    /// the status probe. Note: this flag means the pass was ATTEMPTED (a full BookBrief existed), not that it
    /// produced findings -- a synthesis call that errored or returned empty still reports RanSynthesis=true.</summary>
    public bool RanSynthesis { get; init; }

    /// <summary>True when the continuity reduce pass ran in the last build. Known only at build time; false on
    /// the status probe. Note: this flag means the pass was ATTEMPTED (the deterministic continuity plan was
    /// non-null), not that it produced findings -- an errored or empty continuity call still reports true.</summary>
    public bool RanContinuityReduce { get; init; }

    /// <summary>Windows that failed to produce findings in the last build. Known only at build time; 0 on the
    /// status probe.</summary>
    public int FailedWindows { get; init; }

    /// <summary>The jobId of an in-progress review build for (BookId, Language), or null when none.</summary>
    public Guid? ActiveBuildJobId { get; init; }

    /// <summary>
    /// True when a build would be a genuine no-op: usable structured briefs exist (<see cref="HasBriefs"/>), a
    /// usable review exists (<see cref="HasReview"/>), it was built under the ACTIVE model, and it is not stale
    /// versus the briefs. Mirrors the no-op gate in <see cref="BookReviewService.BuildBookReviewAsync"/> exactly.
    ///
    /// HasBriefs is REQUIRED so this never reports ready while the briefs are gone or degraded: in that state a
    /// build would NOT be a no-op — it would hit the briefs-absent guard and return BriefsMissing — so a caller
    /// that trusts IsReady (or the DTO's `ready`) must not treat the cached review as current when
    /// <see cref="HasBriefs"/> is false.
    /// </summary>
    public bool IsReady => HasBriefs && HasReview && !BuiltWithDifferentModel && !StaleVsBriefs;
}

/// <summary>Result of a whole-book review build job.</summary>
public sealed class BookReviewBuildResult
{
    /// <summary>True when the build (or a no-op fresh build) ended with a usable cached review. FALSE on a
    /// TOTAL failure (every dimension failed to produce findings): no fresh review was produced, the job is
    /// surfaced as Failed, and the FE must not treat it as a successful (re)build.</summary>
    public bool Ready { get; init; }

    /// <summary>True when nothing needed (re)building — the review was already fresh.</summary>
    public bool NoOp { get; init; }

    /// <summary>
    /// True when the build could NOT run because the book has no usable structured briefs yet (the book
    /// summary has not been built). NO model calls are spent; the controller turns this into "build the
    /// book summary first" guidance.
    /// </summary>
    public bool BriefsMissing { get; init; }

    /// <summary>Findings persisted after this build (the full current set for the book+language).</summary>
    public int FindingCount { get; init; }

    /// <summary>Units that failed to parse / errored and contributed ZERO findings — WINDOWS on the default
    /// windowed path, or dimensions on the legacy per-dimension path. The job is never aborted by these; the
    /// other units still persist. RETAINED for back-compat; on the windowed path it equals
    /// <see cref="FailedWindows"/>. New code should prefer the clearly-named window/pass fields below.</summary>
    public int FailedDimensions { get; init; }

    // The multi-pass shape of THIS build, so the FE shows N/N chapters across the actual window count instead
    // of trusting a single call that may have been truncated.

    /// <summary>Distinct PRIMARY chapters covered across all windows this build (union of each window's
    /// IncludedChapterOrders minus its OverlapChapterOrders). With windowing this equals
    /// <see cref="ChaptersTotal"/> — that equality is the honest-coverage claim.</summary>
    public int ChaptersReviewed { get; init; }

    /// <summary>Total chapters in the book (the coverage denominator: the composed ChapterBriefs count).</summary>
    public int ChaptersTotal { get; init; }

    /// <summary>Number of windows this build mapped over (the windowed MAP fan-out; 1 for a small book).</summary>
    public int WindowCount { get; init; }

    /// <summary>True when the synthesis reduce pass executed (a full BookBrief existed). Means the pass
    /// was ATTEMPTED, not that it produced findings -- a synthesis call that errored or returned empty still
    /// reports RanSynthesis=true.</summary>
    public bool RanSynthesis { get; init; }

    /// <summary>True when the continuity reduce pass executed (a full BookBrief AND ordered chapter
    /// briefs existed). Means the pass was ATTEMPTED (the deterministic continuity plan was non-null), not that
    /// it produced findings -- an errored or empty continuity call still reports RanContinuityReduce=true.</summary>
    public bool RanContinuityReduce { get; init; }

    /// <summary>Windows that failed to produce findings (model error / unparseable). Never aborts the build;
    /// equals <see cref="FailedDimensions"/> on the windowed path (kept for the clearer name).</summary>
    public int FailedWindows { get; init; }

    public string Message { get; init; } = string.Empty;
}

/// <summary>Per-dimension rollup score for the FE, mirroring <see cref="DimensionScore"/> (DTO-ready).</summary>
public sealed class BookReviewDimensionScore
{
    public string Dimension { get; init; } = string.Empty;
    public string Score { get; init; } = "mixed";
    public int KeepCount { get; init; }
    public int ImproveCount { get; init; }
    public int CutCount { get; init; }
}

/// <summary>The findings + per-dimension scores read surface (wrapped in a REST DTO).</summary>
public sealed class BookReviewFindings
{
    public Guid BookId { get; init; }
    public string Language { get; init; } = "he";
    public IReadOnlyList<BookFinding> Findings { get; init; } = Array.Empty<BookFinding>();
    public IReadOnlyList<BookReviewDimensionScore> Scores { get; init; } = Array.Empty<BookReviewDimensionScore>();
}

/// <summary>
/// Whole-book developmental REVIEW orchestrator. Assembles the book context into windows via
/// <see cref="BookContextAssembler"/>, then produces findings by one of two strategies selected by
/// <see cref="AiOptions.BookReviewSingleCombined"/>: DEFAULT (true) reviews all six dimensions in one combined
/// call per window (<see cref="PromptFactory.BuildBookReviewCombinedPrompt"/>), the only path that survives the
/// 8 GB dev GPU on big books; FALSE fans out the six per-dimension prompts
/// (<see cref="PromptFactory.BuildBookReviewPrompt"/>) through <see cref="IAiRouter"/> with a parallel cap. Either
/// way it unions + dedups the findings, rolls up per-dimension scores, and persists <see cref="BookFinding"/> rows
/// PRESERVING any user-set Status across rebuilds. Shares <see cref="BookSummaryService"/>'s async-job and
/// progress contract (<see cref="BookReviewBuildRegistry"/>, skip-when-fresh, <see cref="AnalysisProgressTracker"/>)
/// so the FE reuses the same progress UI; do not fork a divergent job pattern.
/// File-size waiver: over the ~700-line ceiling. Every member is a step of the one build pipeline (or a status
/// probe) sharing this class's injected state, so a split would cut the pipeline mid-flow. Next cut if it grows:
/// the public result/status DTOs above, then the continuity-reduce planning.
/// </summary>
public class BookReviewService
{
    /// <summary>The six editorial dimensions the review fans out over. Order is stable for deterministic
    /// progress reporting and dedup-iteration; the model is instructed to stamp each finding's dimension.
    ///
    /// <para>INTERNAL, not private: <c>BookArtifactSelector</c>'s dimension-word key
    /// resolves against THIS array rather than re-declaring the vocabulary, so a chat question can never name
    /// a seventh dimension that exists nowhere else in the product.</para></summary>
    internal static readonly string[] Dimensions =
        { "plot", "character", "pacing", "tone", "theme", "continuity" };

    // Internal so SynthesisMergeMap.cs, which round-trips the same BookFinding.ChapterAnchorsJson shape, uses
    // these instead of declaring its own pair: two option sets for one wire shape drift apart.
    internal static readonly JsonSerializerOptions DeserializeOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    internal static readonly JsonSerializerOptions SerializeOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AppDbContext _db;
    private readonly BookContextAssembler _contextAssembler;
    private readonly PromptFactory _promptFactory;
    private readonly IAiRouter _router;
    private readonly AnalysisProgressTracker _progress;
    private readonly BookReviewBuildRegistry _buildRegistry;
    private readonly IOptions<AiOptions> _aiOptions;
    private readonly ILogger<BookReviewService> _logger;
    private readonly DynamicTermRepairService _dynamicTermRepair;
    private readonly IBookEntityProvider _bookEntityProvider;

    public BookReviewService(
        AppDbContext db,
        BookContextAssembler contextAssembler,
        PromptFactory promptFactory,
        IAiRouter router,
        AnalysisProgressTracker progress,
        BookReviewBuildRegistry buildRegistry,
        IOptions<AiOptions> aiOptions,
        ILogger<BookReviewService> logger,
        DynamicTermRepairService dynamicTermRepair,
        IBookEntityProvider bookEntityProvider)
    {
        _db = db;
        _contextAssembler = contextAssembler;
        _promptFactory = promptFactory;
        _router = router;
        _progress = progress;
        _buildRegistry = buildRegistry;
        _aiOptions = aiOptions;
        _logger = logger;
        _dynamicTermRepair = dynamicTermRepair;
        _bookEntityProvider = bookEntityProvider;
    }

    /// <summary>The resolved active BookReview model id — the cross-model staleness target and the row's
    /// BuiltWithModel stamp. Until Ai:FeatureModels:BookReview is set this resolves to the default
    /// model (same fallback the router applies).</summary>
    internal string? ActiveBookReviewModel =>
        LinguisticModelResolver.ResolveModelForTask(_aiOptions.Value, AiTaskType.BookReview);

    /// <summary>
    /// Read-only review status for (bookId, language): coverage (HasReview/FindingCount), lastUpdatedAt,
    /// the cross-model warning, and staleness versus the briefs the review was built over (the book summary
    /// rebuilt more recently than the newest finding). Surfaces the in-progress build jobId and whether the
    /// book has any usable briefs to review at all.
    /// </summary>
    public async Task<BookReviewStatus> GetStatusAsync(
        Guid bookId,
        string language,
        CancellationToken ct = default)
    {
        var lang = BaselineLanguageResolver.Normalize(language);

        // Status rides along on the SAME projection: the working-through counts cost one more
        // column on a query that already runs, not a second request and not the full findings payload.
        var findings = await _db.BookFindings
            .AsNoTracking()
            .Where(f => f.BookId == bookId && f.Language == lang)
            .Select(f => new { f.UpdatedAt, f.BuiltWithModel, f.Status })
            .ToListAsync(ct);

        var hasReview = findings.Count > 0;
        var lastUpdatedAt = hasReview ? findings.Max(f => f.UpdatedAt) : (DateTimeOffset?)null;
        // The model that built the review: the most recent finding's stamp (all rows in one build share it).
        var builtWithModel = hasReview
            ? findings.OrderByDescending(f => f.UpdatedAt).First().BuiltWithModel
            : null;

        var activeModel = ActiveBookReviewModel;

        // Staleness vs briefs: the cached book summary (the briefs the review reads) was (re)built after the
        // newest finding → the review reflects an older view of the book.
        var summary = await _db.BookSummaryBaselines
            .AsNoTracking()
            .Where(b => b.BookId == bookId && b.Language == lang)
            .Select(b => new { b.UpdatedAt, b.BookBriefJson })
            .FirstOrDefaultAsync(ct);

        var staleVsBriefs = hasReview
            && summary != null
            && lastUpdatedAt is { } lastFinding
            && summary.UpdatedAt > lastFinding;

        // Does the book have usable structured briefs to review at all? Cheap composition probe (no LLM).
        var hasBriefs = await HasUsableBriefsAsync(bookId, lang, ct);

        // Coverage comes from PERSISTED state so a reload never claims N/N after a partial build: the
        // BookReviewCoverage row's counts when one exists, else (0, reviewable-chapter count). The fallback
        // denominator is the REVIEWABLE (non-empty) count, not the raw Chapters count, because a build persists
        // only reviewable primaries; the raw count would make the denominator jump after the first build.
        // The build-time-only shape (WindowCount, RanSynthesis, ...) is not persisted and stays 0/false here.
        var coverage = await _db.BookReviewCoverages
            .AsNoTracking()
            .Where(c => c.BookId == bookId && c.Language == lang)
            .Select(c => new { c.ChaptersReviewed, c.ChaptersTotal })
            .FirstOrDefaultAsync(ct);
        int chaptersReviewed;
        int chaptersTotal;
        if (coverage != null)
        {
            chaptersReviewed = coverage.ChaptersReviewed;
            chaptersTotal = coverage.ChaptersTotal;
        }
        else
        {
            chaptersReviewed = 0;
            chaptersTotal = await _contextAssembler.CountReviewableChaptersAsync(bookId, lang, ct);
        }

        return new BookReviewStatus
        {
            BookId = bookId,
            Language = lang,
            HasReview = hasReview,
            FindingCount = findings.Count,
            OpenFindingCount = findings.Count(f => FindingStatusPartition.IsOpen(f.Status)),
            ResolvedFindingCount = findings.Count(f => FindingStatusPartition.IsResolved(f.Status)),
            LastUpdatedAt = lastUpdatedAt,
            BuiltWithModel = builtWithModel,
            ActiveModel = activeModel,
            BuiltWithDifferentModel = hasReview
                && !string.Equals(builtWithModel, activeModel, StringComparison.Ordinal),
            StaleVsBriefs = staleVsBriefs,
            HasBriefs = hasBriefs,
            ChaptersReviewed = chaptersReviewed,
            ChaptersTotal = chaptersTotal,
            ActiveBuildJobId = ResolveActiveBuildJobId(bookId, lang)
        };
    }

    /// <summary>
    /// Resolves the in-progress review build jobId for (bookId, lang), but NEVER reports a finished job.
    /// Mirrors <see cref="BookSummaryService.ResolveActiveBuildJobId"/>: a lingering registry entry whose
    /// progress is terminal/unknown is self-healed (cleared) and reported as null, so the FE never
    /// reattaches to a dead job.
    /// </summary>
    private Guid? ResolveActiveBuildJobId(Guid bookId, string lang)
    {
        var jobId = _buildRegistry.TryGetActive(bookId, lang);
        if (jobId == null)
            return null;

        var present = _progress.TryGet(jobId.Value, out var snapshot);
        if (!present || snapshot == null || IsTerminal(snapshot.Status))
        {
            _buildRegistry.Complete(bookId, lang);
            return null;
        }

        return jobId;
    }

    private static bool IsTerminal(AnalysisProgressStatus status) =>
        status is AnalysisProgressStatus.Succeeded
            or AnalysisProgressStatus.Failed
            or AnalysisProgressStatus.Canceled;

    /// <summary>
    /// Reads the persisted findings for (bookId, language) ordered by severity desc then dimension, and
    /// rolls up the per-dimension keep/improve/cut scores from those rows (so the read surface is consistent
    /// with what was persisted, not a re-derived model field). DTO-ready.
    /// </summary>
    public async Task<BookReviewFindings> GetFindingsAsync(
        Guid bookId,
        string language,
        CancellationToken ct = default)
    {
        var lang = BaselineLanguageResolver.Normalize(language);

        var findings = await _db.BookFindings
            .AsNoTracking()
            .Where(f => f.BookId == bookId && f.Language == lang)
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Dimension)
            .ToListAsync(ct);

        var scores = RollUpScoresFromFindings(findings);

        return new BookReviewFindings
        {
            BookId = bookId,
            Language = lang,
            Findings = findings,
            Scores = scores
        };
    }

    /// <summary>
    /// Build (or refresh) the whole-book review for (bookId, language). Assembles the budgeted book context
    /// ONCE, GUARDS on briefs being present (no model calls otherwise), fans out the six per-dimension
    /// prompts with a parallel cap (one bad dimension never aborts the job), unions + dedups the findings,
    /// rolls up scores, and persists the BookFinding rows PRESERVING user-set Status. Reports per-dimension
    /// progress through <paramref name="jobId"/> when supplied.
    ///
    /// IDEMPOTENT: when a usable review exists that was built under the active model AND is not stale versus
    /// the briefs, this is a no-op returning ready with no LLM call.
    /// </summary>
    public async Task<BookReviewBuildResult> BuildBookReviewAsync(
        Guid bookId,
        string language,
        Guid? jobId = null,
        CancellationToken ct = default)
    {
        var lang = BaselineLanguageResolver.Normalize(language);

        var preStatus = await GetStatusAsync(bookId, lang, ct);

        if (jobId.HasValue)
            _progress.StartJob(jobId.Value, AnalysisScope.Book, AnalysisType.BookReview,
                bookId, null, null, "Starting whole-book review…");

        // IDEMPOTENT no-op: a usable review exists, built under the active model, not stale vs briefs.
        if (preStatus.IsReady)
        {
            if (jobId.HasValue)
                _progress.SetStatus(jobId.Value, AnalysisProgressStatus.Succeeded,
                    "Whole-book review already up to date.");

            return new BookReviewBuildResult
            {
                Ready = true,
                NoOp = true,
                FindingCount = preStatus.FindingCount,
                FailedDimensions = 0,
                // A no-op did not re-run the passes, so the build-time shape (windows / reduce passes /
                // failed windows) is unknown here (0/false); carry the persisted coverage (N/N) from the probe.
                ChaptersReviewed = preStatus.ChaptersReviewed,
                ChaptersTotal = preStatus.ChaptersTotal,
                FailedWindows = 0,
                Message = "Whole-book review already up to date."
            };
        }

        // Register this REAL build so a reload/second tab can reattach. Only the async job path carries a
        // jobId; a jobId-less synchronous call is not reattachable so it is not registered. Wrapped in
        // try/finally so a crash still clears the registration.
        var registered = jobId.HasValue && _buildRegistry.TryStart(bookId, lang, jobId.Value);

        // Dedup the residual controller-guard race: if this is the async path but TryStart lost to a
        // concurrent build already holding the slot, BAIL (do not re-issue the same paid LLM calls) and
        // drive THIS jobId to a terminal status so the losing tab's poll resolves and reattaches to the
        // winner. The jobId == null synchronous path is never registered and must STILL run.
        if (jobId.HasValue && !registered)
        {
            _logger.LogInformation(
                "Book review build {JobId} for book {BookId} ({Lang}) skipped: a build is already in progress.",
                jobId, bookId, lang);
            _progress.SetStatus(jobId.Value, AnalysisProgressStatus.Canceled,
                "A whole-book review build is already in progress for this book; reattaching.");
            return new BookReviewBuildResult
            {
                // Report Ready with the SAME IsReady gate as the intentional no-op above (briefs present, a
                // usable review built under the active model, not stale), NOT HasReview alone: a stale,
                // wrong-model, or briefs-gone review must not surface Ready=true while another build is still
                // running, or callers treat an outdated/un-rebuildable cache as fresh.
                Ready = preStatus.IsReady,
                NoOp = true,
                FindingCount = preStatus.FindingCount,
                Message = "A whole-book review build is already in progress for this book and language."
            };
        }

        try
        {
            return await RunBuildAsync(bookId, lang, jobId, ct);
        }
        finally
        {
            if (registered)
                _buildRegistry.Complete(bookId, lang);
        }
    }

    /// <summary>
    /// The real build body, extracted so <see cref="BuildBookReviewAsync"/> can wrap it in a try/finally
    /// that clears the in-progress registry even on a crash. Assembles the book context into WINDOWS
    /// (<see cref="BookContextAssembler.AssembleWindowsAsync"/>; a small book is one window) then, on the
    /// DEFAULT path (<see cref="AiOptions.BookReviewSingleCombined"/> true), reviews each window SEQUENTIALLY by
    /// one combined call, ACCUMULATES every window's findings in memory, lets the reduce passes append to that
    /// list, and unions/dedups and persists ONCE (persisting per window would let the delete-vanished-open loop
    /// wipe prior windows). The per-dimension fan-out (toggle false) runs over the whole-book context
    /// concatenated from the windows via <see cref="RunPerDimensionFanOutAsync"/>. Both feed the SAME
    /// union/dedup/persist/rollup/reporting tail.
    /// </summary>
    private async Task<BookReviewBuildResult> RunBuildAsync(
        Guid bookId,
        string lang,
        Guid? jobId,
        CancellationToken ct)
    {
        // 1. Assemble the book context into WINDOWS, one BookContextAssembly per window in narrative order,
        //    each sized to fit the model (trimmed BookBrief + that window's chapters, plus IncludedChapterOrders
        //    and OverlapChapterOrders). The CHARACTER REGISTER is read first (one row, no LLM call) and handed to
        //    the assembler, which charges its block against every window's budget.
        var characterRegister = await LoadCharacterRegisterForReviewAsync(bookId, ct);

        var windows = await _contextAssembler.AssembleWindowsAsync(
            bookId, lang, consumingTasks: new[] { AiTaskType.BookReview },
            characterRegister: characterRegister, ct: ct);

        // 2. BRIEFS-ABSENT GUARD (before spending any model calls). The review reads the dense structured
        //    briefs; producing findings from the degraded flat-text fallback would be unanchored noise. We
        //    gate on whether ANY window has usable structured briefs (each window carries the same BookBrief +
        //    its own included chapter briefs, so if no window passes HasUsableBriefs the whole book has none).
        //    No windows at all (an empty/degenerate book) is likewise briefs-absent. In either case surface a
        //    clear "build the book summary first" outcome and spend NO model calls.
        var briefsAbsent = windows.Count == 0 || !windows.Any(BookContextAssembly.HasUsableBriefs);
        if (briefsAbsent)
        {
            const string guidance = "Build the book summary first; the whole-book review reads the chapter briefs.";
            _logger.LogInformation(
                "Book review build for book {BookId} ({Lang}) skipped: no usable structured briefs across any of " +
                "{WindowCount} window(s).",
                bookId, lang, windows.Count);

            // No review was produced (an unmet precondition: the briefs are gone), so this job must NOT report
            // Succeeded — that lets progress polling show a green finish for a build that produced nothing. Use
            // a benign non-success terminal (Canceled), mirroring the registry-race bail above: the FE then
            // shows no error banner and refreshes to the "needs summary" row that carries this guidance. (The
            // controller guards briefs-missing before starting a job; this path only fires when the briefs
            // vanish AFTER that check, mid-flight.)
            if (jobId.HasValue)
                _progress.SetStatus(jobId.Value, AnalysisProgressStatus.Canceled, guidance);

            var existingCount = await _db.BookFindings.CountAsync(
                f => f.BookId == bookId && f.Language == lang, ct);

            // Briefs are gone → no review was produced this build. Coverage is zero-of-total: the book
            // still has chapters (the denominator) but none were reviewed; the windowed shape never ran.
            var briefsMissingChapterTotal = await _db.Chapters.CountAsync(c => c.BookId == bookId, ct);

            return new BookReviewBuildResult
            {
                Ready = false,
                NoOp = false,
                BriefsMissing = true,
                FindingCount = existingCount,
                FailedDimensions = 0,
                ChaptersReviewed = 0,
                ChaptersTotal = briefsMissingChapterTotal,
                FailedWindows = 0,
                Message = guidance
            };
        }

        // Chapter Order → (Id, Title) for backfilling anchors/evidence chapterId (navigation).
        var chaptersByOrder = await LoadChaptersByOrderAsync(bookId, ct);

        var singleCombined = _aiOptions.Value.BookReviewSingleCombined;
        var builtWithModel = ActiveBookReviewModel;

        // 3. PRODUCE the findings: the windowed MAP by default, or the per-dimension fan-out (toggle OFF) over
        //    the whole-book context concatenated from the windows. Both fill the Dimensions-length buckets that
        //    UnionAndDedup consumes, so the union/dedup/persist/rollup tail is shared.
        List<BookFindingItem>?[] perDimension;
        int failedUnits;   // failed windows (windowed path) or failed dimensions (per-dimension path)
        int totalUnits;    // windows (windowed path) or dimensions (per-dimension path) — for the warning text

        // Coverage for THIS build, returned on BookReviewBuildResult. The per-dimension path sets reviewed and
        // total to the chapter count and leaves the window shape at 0/false.
        var chaptersReviewedCount = 0;     // distinct PRIMARY chapter orders SUCCESSFULLY reviewed across windows
        var chaptersTotalCount = 0;        // distinct PRIMARY chapter orders across ALL windows (the reviewable set)
        var windowCountForResult = 0;      // number of windows mapped over
        // Windows that PARSED but returned ZERO findings — a SUSPECTED TRUNCATION (see WindowOutcome).
        // Kept SEPARATE from failedUnits on purpose: a failed window is an OBSERVED failure (error/unparseable) and
        // the FE renders it as "N window(s) failed"; an empty window is an UNPROVEN one. It is surfaced instead
        // where it is honest and already first-class — the coverage claim (reviewed < total) — plus a WARNING log.
        var emptyWindowCount = 0;
        var ranSynthesis = false;          // synthesis reduce pass executed
        var ranContinuityReduce = false;   // continuity reduce pass executed

        // The synthesis MERGE MAP, declared out here because it is PRODUCED by the synthesis pass inside the
        // windowed block and CONSUMED by UnionAndDedup below it. NULL means "the synthesis pass did not run"
        // (the legacy per-dimension path, or a book with no BookBrief): there is then no merge channel and nothing
        // to report, which is a different thing from "it ran and proposed no merges" (an instance with 0 groups).
        SynthesisMergeMap.Resolution? synthesisMerges = null;

        // HONEST COVERAGE — the REVIEWED set, and the licence for the DESTRUCTIVE delete. Declared in the
        // OUTER scope (not inside the windowed block) for two reasons: (1) it is populated ONLY by a window whose
        // call produced findings (WindowOutcome.Reviewed), so neither a FAILED window nor an EMPTY (suspected
        // truncation) one inflates the numerator; (2) a downstream persist step reuses this exact set at
        // the PersistPreservingStatusAsync call site below, which lives outside the windowed block, where it scopes
        // the delete-vanished-open pass. Keep it in scope there — do not collapse it to a local count.
        var reviewedPrimaryOrders = new HashSet<int>();

        // THE REVIEWABLE ORDER SET, the middle of the three sets the destructive delete reads:
        // reviewed ⊆ reviewable ⊆ real. It holds the orders this build put in front of the model (windowed: every
        // window's PRIMARY orders; per-dimension: every chapter). It is NOT chaptersByOrder.Keys: an empty chapter
        // (a title-only divider) is skipped by the windower and can never be reviewed, so judging the book-wide
        // (no-anchor) delete against the raw set would preserve every vanished book-wide finding forever.
        // Keep it SEPARATE from realChapterOrders: BookFindingReconciler.IsVanishedOpenDeletable needs the real set
        // to tell a phantom anchor (no preservation weight) from a real chapter not reviewed this build (preserve).
        var totalReviewableOrders = new HashSet<int>();

        // THE DIGEST ANCHOR GATE. Both REDUCE passes take their anchor allowlist and shown-set from the orders
        // their digest prints, so a digest of the windows' RAW anchors would turn the windows' hallucinations into
        // an allowlist. The gate resolves each finding's anchors against the REAL chapters AND the finding's OWN
        // shown-set first. It uses its own ChapterAnchorResolver on purpose: it only previews, and must not add to
        // the drop counters the build warns on.
        var digestAnchorGate = new DigestAnchorGate(chaptersByOrder);

        if (singleCombined)
        {
            // WINDOWED MAP; the reduce passes run after this loop, before UnionAndDedup. Progress reserves one
            // chunk per reduce CALL up front so it reaches 100%: synthesis is one call, continuity a deterministic
            // count planned below from the composed ChapterBriefs (one call, or group calls + a final reduce).
            var windowCount = windows.Count;
            totalUnits = windowCount;
            windowCountForResult = windowCount;

            // COVERAGE DENOMINATOR (totalReviewableOrders): every window's PRIMARY orders, added before the
            // window's model call whether or not it succeeds. Not orderedChapterBriefs.Count, which misses
            // flat-fallback chapters. The numerator (reviewedPrimaryOrders) draws on the same primaries, so
            // reviewed <= total always holds.

            // The FULL (untrimmed) BookBrief is shared by every window (each charges a TRIMMED copy to its own
            // budget but keeps the untrimmed object). Both reduce passes read it for their [BOOK_CONTEXT].
            var fullBookBrief = windows.Count > 0 ? windows[0].BookBrief : null;

            // Reconstruct the FULL ordered chapter-brief list from the windows: union each window's included
            // briefs and dedup by Order (an overlap chapter appears in two windows). This is the same set
            // ComposeChapterBriefsAsync produced, without a second DB round-trip. Empty when no window carried
            // structured briefs (then the continuity pass is a no-op).
            var chapterBriefsByOrder = new Dictionary<int, ChapterBrief>();
            foreach (var w in windows)
                foreach (var b in w.IncludedChapterBriefs)
                    chapterBriefsByOrder[b.Order] = b;
            var orderedChapterBriefs = chapterBriefsByOrder.Values.OrderBy(b => b.Order).ToList();

            // Plan the continuity reduce DETERMINISTICALLY (no model call) so its call count is known before we
            // reserve progress chunks. A null plan (no brief / no chapter briefs) means the continuity pass is
            // skipped entirely and contributes ZERO reserved chunks.
            var continuityPlan = fullBookBrief != null && orderedChapterBriefs.Count > 0
                ? PlanContinuityReduce(orderedChapterBriefs, fullBookBrief, lang)
                : null;
            var continuityCallCount = continuityPlan?.TotalCallCount ?? 0;

            // reducePassCount = 1 (synthesis) + the deterministic continuity call count.
            var reducePassCount = 1 + continuityCallCount;
            var totalChunks = windowCount + reducePassCount;

            if (jobId.HasValue)
                _progress.SetTotalChunks(jobId.Value, totalChunks,
                    $"Reviewing {windowCount} window(s) across the book");

            // ACCUMULATE every window's findings in ONE in-memory list. We do NOT persist per window: the
            // persist step DELETES existing still-open findings whose DedupKey is not in `incoming`, so a
            // per-window persist would wipe the PRIOR windows' findings. We accumulate the whole set and
            // persist ONCE below.
            var accumulated = new List<BookFindingItem>();
            var failedWindows = 0;

            // SEQUENTIAL window loop — deliberate. Do NOT Task.WhenAll the windows: on the 8 GB dev GPU each
            // combined call carries a full model context, and running them concurrently doubles the KV cache
            // and wedges the runner on the OOM edge (see the Ollama-8GB tuning breadcrumb). One window at a
            // time keeps memory bounded; a per-window try/catch means one bad window never aborts the build.
            for (var wi = 0; wi < windowCount; wi++)
            {
                ct.ThrowIfCancellationRequested();
                var window = windows[wi];
                var windowIndex1Based = wi + 1;

                if (jobId.HasValue)
                    _progress.ChunkStarted(jobId.Value, windowIndex1Based, totalChunks);

                // firstOrder/lastOrder frame the PRIMARY chapters this window is responsible for (overlap
                // chapters excluded), so the model is told exactly which chapters to report on.
                var primaryOrders = window.IncludedChapterOrders.Except(window.OverlapChapterOrders).ToList();
                var firstOrder = primaryOrders.Count > 0 ? primaryOrders.Min() : 0;
                var lastOrder = primaryOrders.Count > 0 ? primaryOrders.Max() : 0;

                // DENOMINATOR: every window's primaries join the reviewable-total set UNCONDITIONALLY,
                // BEFORE the model call — a window is RESPONSIBLE for its chapters whether or not its call later
                // succeeds. A failed window is reported separately via FailedWindows; it does NOT shrink the
                // denominator. (The reviewed-numerator add is on the SUCCESS branch below, so a failed window
                // lowers reviewed relative to total, never the reverse.)
                foreach (var order in primaryOrders)
                    totalReviewableOrders.Add(order);

                var windowContext = BuildBookContextSection(window.Text);
                var frame = new WindowFrame(windowIndex1Based, windowCount, firstOrder, lastOrder);

                // SHOWN-SET for this window: every chapter whose block its [BOOK_CONTEXT] actually prints —
                // its PRIMARIES *plus* the leading OVERLAP chapters repeated from the previous window. The overlap
                // belongs in here even though the window is not RESPONSIBLE for reporting on it (that is what the
                // firstOrder..lastOrder frame says): the overlap exists precisely so a boundary-straddling issue is
                // visible to one window intact, so an anchor onto it is grounded in text the model was given, not a
                // guess. Coverage (reviewedPrimaryOrders) stays primaries-only — the two sets answer different
                // questions ("what did it SEE" vs "what is it ACCOUNTABLE for") and must not be conflated.
                var shownOrders = window.IncludedChapterOrders.Distinct().OrderBy(o => o).ToArray();

                var windowFindings = await RunCombinedCallAsync(lang, windowContext, ct, frame, shownOrders);
                var outcome = WindowOutcomes.Classify(windowFindings);

                // The DESTRUCTIVE licence (joining reviewedPrimaryOrders, which lets the delete-vanished-open pass
                // fire) is asked of ONE predicate, WindowOutcomes.CountsAsReviewed, never of the switch arm below,
                // so a new WindowOutcome member stays NOT-reviewed until it is deliberately added there.
                var countsAsReviewed = outcome.CountsAsReviewed();

                switch (outcome)
                {
                    case WindowOutcome.Failed:
                        // A null return is a window-level failure (model error / unparseable). It does NOT abort
                        // the build — the other windows still contribute. Overall total failure is decided below
                        // on the fully accumulated + reduced + deduped set.
                        failedWindows++;
                        break;

                    case WindowOutcome.EmptySuspectedTruncation:
                        // DATA LOSS guard. The call parsed but carried ZERO findings, which is indistinguishable from
                        // a truncated response (the schema has no "clean" verdict; see WindowOutcome). Counting it
                        // as reviewed would license the delete rule to wipe still-open findings in these chapters,
                        // so they are NOT reviewed. Not counted as a failed window either: no failure was observed.
                        // It surfaces as the coverage gap (reviewed < total) and the warning below.
                        emptyWindowCount++;
                        _logger.LogWarning(
                            "Book review (window {Index}/{Count}, chapters {First}-{Last}): the model returned ZERO " +
                            "findings. An empty result is INDISTINGUISHABLE from a silent truncation (the schema has " +
                            "no 'clean' verdict), so these chapters are NOT counted as reviewed and NO still-open " +
                            "finding anchored in them will be deleted by this build. Book {BookId} ({Lang}).",
                            windowIndex1Based, windowCount, firstOrder, lastOrder, bookId, lang);
                        break;

                    case WindowOutcome.Reviewed:
                        // NUMERATOR: only a window that actually PRODUCED findings counts
                        // its primaries as REVIEWED — the one outcome that proves the model really reviewed them.
                        // reviewedPrimaryOrders stays a subset of totalReviewableOrders by construction (same
                        // primaryOrders source), so reviewed <= total holds always. Gated on CountsAsReviewed, not on
                        // reaching this arm, so the licence and the predicate that documents it cannot drift apart.
                        if (countsAsReviewed)
                        {
                            foreach (var order in primaryOrders)
                                reviewedPrimaryOrders.Add(order);
                        }

                        foreach (var item in windowFindings!)
                            item.Dimension = NormalizeDimension(item.Dimension);
                        accumulated.AddRange(windowFindings!);
                        break;

                    default:
                        // FAIL-CLOSED. An unknown WindowOutcome is not shown to be a review: its chapters do NOT join
                        // reviewedPrimaryOrders, and it counts as a failed window, never as a success.
                        failedWindows++;
                        _logger.LogWarning(
                            "Book review (window {Index}/{Count}): unhandled WindowOutcome '{Outcome}'. Treating it as " +
                            "NOT reviewed (fail-closed): its chapters are excluded from the reviewed set and no " +
                            "still-open finding anchored in them will be deleted. Book {BookId} ({Lang}).",
                            windowIndex1Based, windowCount, outcome, bookId, lang);
                        break;
                }

                if (jobId.HasValue)
                    _progress.ChunkCompleted(jobId.Value, windowIndex1Based, totalChunks);
            }

            // WINDOW COVERAGE — ONE UNCONDITIONAL line per build. A guard that logs only its POSITIVE count
            // is indistinguishable from a guard that never ran, and this one gates a DESTRUCTIVE pass, so its ZERO must be visible too. It states
            // the whole universe: every window is exactly one of produced / empty / failed, and reviewed+unreviewed
            // partition the reviewable chapters.
            _logger.LogInformation(
                "Book review (window coverage): book {BookId} ({Lang}) - {WindowCount} window(s): {Produced} produced " +
                "findings, {Empty} returned ZERO findings (suspected truncation, NOT counted as reviewed), {Failed} " +
                "failed (error/unparseable). Chapters reviewed {Reviewed}/{Total}. Only reviewed chapters can have a " +
                "vanished still-open finding deleted this build.",
                bookId, lang, windowCount, windowCount - emptyWindowCount - failedWindows, emptyWindowCount,
                failedWindows, reviewedPrimaryOrders.Count, totalReviewableOrders.Count);

            // The reduce passes APPEND to `accumulated` and must stay BEFORE the bucketing below, so their
            // findings flow through the same dedup/rollup.

            // SYNTHESIS reduce pass: ONE call over the whole accumulated set that adds book-level findings no
            // window could see and proposes merges; one progress chunk, right after the last window. Its failure
            // appends nothing and must NOT fail a build the windows already carried. Skipped when the book has no
            // BookBrief (its [BOOK_CONTEXT]).
            var synthesisChunkIndex = windowCount + 1; // 1-based: the chunk right after the last window
            if (fullBookBrief != null)
            {
                if (jobId.HasValue)
                    _progress.ChunkStarted(jobId.Value, synthesisChunkIndex, totalChunks);

                try
                {
                    var synthesis = await RunSynthesisAsync(
                        fullBookBrief, accumulated, lang, jobId, digestAnchorGate, characterRegister, ct);
                    if (synthesis != null)
                    {
                        // THE MERGE MAP — the reduce's DELETE channel. Captured here and applied as PASS 0 of
                        // UnionAndDedup (SynthesisMergeMap.Apply), before the near-duplicate collapser's passes. It
                        // names findings in `accumulated` BY REFERENCE, so it must be resolved against the list as it
                        // stood when the digest was built — which is exactly now, before anything is appended below.
                        synthesisMerges = synthesis.Merges;

                        if (synthesis.Findings is { Count: > 0 })
                        {
                            foreach (var item in synthesis.Findings)
                                item.Dimension = NormalizeDimension(item.Dimension);

                            // Appending does NOT reconcile a synthesis finding with the window findings it restates:
                            // the dedup key hashes the exact prose and the primary chapter order, so a merged
                            // restatement never matches either original. Only the merge map above removes originals.
                            accumulated.AddRange(synthesis.Findings);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) // a timeout is a failed call, not a cancel
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Non-fatal: a synthesis exception must not sink a build the windows already carried.
                    _logger.LogWarning(ex,
                        "Book review (synthesis): reduce pass threw; continuing with the window findings only.");
                }

                if (jobId.HasValue)
                    _progress.ChunkCompleted(jobId.Value, synthesisChunkIndex, totalChunks);
            }
            else if (jobId.HasValue)
            {
                // No BookBrief → synthesis skipped, but the chunk was RESERVED in SetTotalChunks. Report it
                // started+completed so progress still reaches 100% (no orphaned reserved chunk).
                _progress.ChunkStarted(jobId.Value, synthesisChunkIndex, totalChunks);
                _progress.ChunkCompleted(jobId.Value, synthesisChunkIndex, totalChunks);
            }

            // HIERARCHICAL CONTINUITY reduce pass, after synthesis, over the plan built above: its
            // `continuityCallCount` calls occupy chunks windowCount + 2 .. windowCount + 1 + continuityCallCount.
            // A failure is non-fatal. Its findings are FORCED to dimension 'continuity'.
            var continuityBaseChunkIndex = synthesisChunkIndex; // continuity chunks start at +1 from here
            if (continuityPlan != null)
            {
                try
                {
                    var continuityFindings = await RunContinuityReduceAsync(
                        fullBookBrief!, continuityPlan, lang, jobId, continuityBaseChunkIndex, totalChunks,
                        digestAnchorGate, ct);
                    if (continuityFindings.Count > 0)
                    {
                        foreach (var item in continuityFindings)
                            item.Dimension = "continuity"; // continuity pass findings are continuity by construction
                        accumulated.AddRange(continuityFindings);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) // a timeout is a failed call, not a cancel
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Non-fatal: a continuity-pass exception must not sink a build the windows already carried.
                    // Drain the chunks the throwing pass left unreported so the job still reaches 100%. Use
                    // MarkAllChunksCompleted, not ChunkCompleted(total, total): ChunkCompleted counts ONE chunk.
                    if (jobId.HasValue)
                        _progress.MarkAllChunksCompleted(jobId.Value, totalChunks);
                    _logger.LogWarning(ex,
                        "Book review (continuity): reduce pass threw; continuing with the window/synthesis findings only.");
                }
            }

            ct.ThrowIfCancellationRequested();

            // Bucket the accumulated (windows + reduces) findings into the Dimensions-length slots
            // UnionAndDedup consumes.
            perDimension = BucketByDimension(accumulated);
            failedUnits = failedWindows;

            // Coverage for the returned result: total = primaries of ALL windows, reviewed = primaries of the
            // windows that PRODUCED findings, so reviewed <= total. reviewed < total does NOT imply
            // failedWindows > 0: an empty window lowers coverage without an observed failure. RanSynthesis and
            // RanContinuityReduce are the gates the passes ran under, true even when a call errored.
            chaptersTotalCount = totalReviewableOrders.Count;
            chaptersReviewedCount = reviewedPrimaryOrders.Count;
            ranSynthesis = fullBookBrief != null;           // "attempted" gate: true even if the call errored or returned empty
            ranContinuityReduce = continuityPlan != null;  // "attempted" gate: true even if the call errored or returned empty
        }
        else
        {
            // Per-dimension fan-out (toggle OFF), over the whole-book context concatenated from the windows.
            var bookContextSection = BuildBookContextSection(
                string.Join("\n\n", windows.Select(w => w.Text)));
            var (fanned, failedDimensions) = await RunPerDimensionFanOutAsync(
                lang, bookContextSection, jobId, ct);
            perDimension = fanned;
            failedUnits = failedDimensions;
            totalUnits = Dimensions.Length;

            // SHOWN-SET on this path: every rendered chapter. The visibility gate is then a no-op, but it is
            // STAMPED, not left null, so "every persisted anchor was seen by its author" holds on both paths. Taken
            // from what the windows printed, not chaptersByOrder: an empty chapter is never rendered.
            var legacyShownOrders = windows
                .SelectMany(w => w.IncludedChapterOrders)
                .Distinct().OrderBy(o => o).ToArray();
            foreach (var bucket in perDimension)
            {
                if (bucket != null)
                    StampShownSet(bucket, legacyShownOrders);
            }

            // This path reviews the whole book in ONE context, so every chapter is both reviewed and reviewable.
            // Seed BOTH sets from the same source in one loop: without the seed the delete-vanished-open pass
            // would never fire here, and seeding them from different sources (rendered vs raw chapters) re-opens
            // the hole where vanished book-wide findings are never deleted.
            foreach (var order in chaptersByOrder.Keys)
            {
                reviewedPrimaryOrders.Add(order);
                totalReviewableOrders.Add(order);
            }

            // The returned coverage must equal what the persist step stores (reviewed == total == chapter count).
            // windowCountForResult stays 0: this path's message uses the dimensions wording, so it never shows.
            chaptersReviewedCount = reviewedPrimaryOrders.Count;
            chaptersTotalCount = chaptersByOrder.Count;
        }

        ct.ThrowIfCancellationRequested();

        // 4 + 5. UNION across dimensions and DEDUP by BookFinding.ComputeDedupKey(dimension, primaryOrder,
        //         rationale), first occurrence wins, ONCE over the whole accumulated set. The model's chapter
        //         references are UNTRUSTED (it invents orders, even reads one out of a chapter title such as
        //         "פרק 16"): ChapterAnchorResolver resolves each against the REAL chapters (order, then title,
        //         else DROP) and LogResolution reports the drops. The NEAR-DUPLICATE COLLAPSE then absorbs the
        //         model's re-wordings the exact-prose key cannot; it is build-time only and moves no stored key.
        var anchorResolver = new ChapterAnchorResolver(chaptersByOrder);

        // Gate coverage, measured BEFORE the dedup collapses anything: how many of the findings this build
        // produced carry the shown-set of the pass that wrote them. Every production pass stamps one, so this
        // should equal the total — and when it does not, the log below says so instead of silently degrading.
        var allItems = perDimension.Where(d => d != null).SelectMany(d => d!).ToList();
        var gatedFindings = allItems.Count(i => i.VisibleChapterOrders != null);

        var deduped = UnionAndDedup(perDimension, anchorResolver, builtWithModel, lang, synthesisMerges, _logger);
        anchorResolver.LogResolution(_logger, bookId, lang, gatedFindings, allItems.Count);

        // Shared repair config + Mode for both the glossary (5b) and dynamic (5c) stages, as in
        // UnifiedAnalysisService.ApplyAnalysisRepairAsync: Mode selects which stage runs under the Enabled/PerType
        // gate. A null block means Mode Off (a full no-op, like Enabled=false).
        var repairCfg = _aiOptions.Value.AnalysisRepair;
        var repairMode = repairCfg?.Mode ?? Ai.AnalysisRepairMode.Off;

        // 5a. The LAYER gate (Enabled + PerType allows "BookReview"), evaluated and logged ONCE for both stages:
        //     when it closes NEITHER stage runs, whatever Mode says, and one line names both, so no Mode hides a
        //     stage's skip or logs it twice. Debug only: a gated-out BookReview is a normal steady state.
        //     ApplyGlossaryToFindings keeps its own identical gate for callers and tests that drive it directly.
        var repairLayerGateReason = Ai.AnalysisRepairGate.Evaluate(repairCfg, AnalysisType.BookReview.ToString());
        var repairLayerGateOpen = repairLayerGateReason == Ai.AnalysisRepairGateReason.Allowed;
        if (!repairLayerGateOpen)
        {
            _logger.LogDebug(
                "AnalysisRepair: type={Type} gate closed ({Reason}); skipping the ENTIRE repair layer for book " +
                "{BookId} ({Lang}): BOTH the glossary stage and the dynamic (span-scoped) stage are skipped, " +
                "regardless of Mode={Mode}",
                AnalysisType.BookReview, repairLayerGateReason, bookId, lang, repairMode);
        }

        // 5b. DETERMINISTIC GLOSSARY repair of English-term leaks in each finding's Rationale + SuggestedAction,
        //     in place. This engine never passes through UnifiedAnalysisService.ApplyAnalysisRepairAsync, so the
        //     hook lives here. Runs when the layer gate is open, Mode selects it (the shared
        //     AnalysisRepairModeExtensions.RunsGlossary) and the book is Hebrew; no LLM call; a fault persists the
        //     un-repaired findings.
        //     Keep it AFTER UnionAndDedup: DedupKey hashes the RAW rationale, so a display-only repair here keeps
        //     the key, and with it Status preservation, stable across rebuilds.
        if (repairLayerGateOpen && repairMode.RunsGlossary())
        {
            try
            {
                var repairedFindings = ApplyGlossaryToFindings(
                    deduped, lang, repairCfg, _logger);
                if (repairedFindings > 0)
                    _logger.LogInformation(
                        "Book review glossary repair: cleaned English leaks in {Count} of {Total} finding(s) for book {BookId} ({Lang}).",
                        repairedFindings, deduped.Count, bookId, lang);
            }
            catch (Exception ex)
            {
                // Belt-and-braces: a repair fault must NOT fail persistence (the layer's "can never throw into the
                // engine" invariant). ApplyGlossaryToFindings already guards per-finding; this also covers the gate.
                _logger.LogWarning(ex,
                    "Book review glossary repair threw for book {BookId} ({Lang}); persisting un-repaired findings (fail-safe).",
                    bookId, lang);
            }
        }

        // 5c. DYNAMIC span-scoped repair (DynamicTermRepairService.RepairFindingsAsync, bidirectional, unlike the
        //     Hebrew-only glossary), after the glossary, on the same fields in place. Mode (the shared
        //     AnalysisRepairModeExtensions.RunsDynamic) only selects the stage UNDER the layer gate, never
        //     replaces it. Mode=Glossary/Off is the rollback that skips it; a Mode that does not select a stage is
        //     not logged. A fault persists the un-repaired (or glossary-only) findings.
        var dynamicGateOpen = repairLayerGateOpen && repairMode.RunsDynamic();
        if (dynamicGateOpen)
        {
            try
            {
                // Fetch the per-book proper-noun LEAVE set only inside this gate, so the rollback Modes never hit
                // the DbContext. It returns an empty set on any fault or a missing book.
                // Pass the SAME `lang` as RepairFindingsAsync below: the provider's harvest direction and the
                // repair layer's expected script both derive from it, so they must agree.
                var bookEntities = await _bookEntityProvider.GetEntitiesAsync(bookId, lang, ct).ConfigureAwait(false);
                var dynamicRepairedFindings = await _dynamicTermRepair.RepairFindingsAsync(deduped, lang, bookEntities, ct)
                    .ConfigureAwait(false);
                if (dynamicRepairedFindings > 0)
                    _logger.LogInformation(
                        "Book review dynamic repair: cleaned foreign-script leaks in {Count} of {Total} finding(s) for book {BookId} ({Lang}).",
                        dynamicRepairedFindings, deduped.Count, bookId, lang);
            }
            catch (Exception ex)
            {
                // Belt-and-braces: mirrors the glossary catch above — a dynamic-repair fault must NOT fail
                // persistence. RepairFindingsAsync already guards per-finding; this also covers the gate.
                _logger.LogWarning(ex,
                    "Book review dynamic repair threw for book {BookId} ({Lang}); persisting un-repaired findings (fail-safe).",
                    bookId, lang);
            }
        }

        // 6. TOTAL FAILURE: the whole accumulated + reduced set deduped to ZERO findings. Keying on the deduped
        //    count catches errored, empty and rationale-filtered output alike. A total failure must NOT persist.
        var totalFailure = deduped.Count == 0;

        // 7. PERSIST preserving user-set Status, ONCE over the full set and ONLY when findings were produced:
        //    an empty incoming set would delete every still-open cached finding, so a total failure skips it and
        //    the cached review survives. Coverage is persisted with the findings so the status probe survives a
        //    reload: reviewed = reviewedPrimaryOrders, total = the reviewable denominator.
        var persistedReviewed = reviewedPrimaryOrders.Count;
        var persistedTotal = singleCombined ? chaptersTotalCount : chaptersByOrder.Count;
        // The book's REAL chapter orders let the scoped delete tell a real chapter not reviewed this build
        // (PRESERVE) from an anchor order that is no chapter of this book (a phantom, which must not block
        // deletion forever).
        var realChapterOrders = chaptersByOrder.Keys.ToHashSet();
        // The three sets travel together: reviewed ⊆ reviewable ⊆ real on both paths, and
        // totalReviewableOrders.Count equals persistedTotal, so the denominator the user reads is the set the
        // book-wide delete rule measures against.
        if (!totalFailure)
            await PersistPreservingStatusAsync(
                bookId, lang, deduped, reviewedPrimaryOrders, totalReviewableOrders, realChapterOrders,
                persistedReviewed, persistedTotal, ct);

        var totalNow = await _db.BookFindings.CountAsync(
            f => f.BookId == bookId && f.Language == lang, ct);

        // The windowed path's message leads with the "Reviewed N/N chapters across W windows" coverage prefix;
        // the per-dimension path keeps its dimensions wording. No em-dash (U+2014) in these strings. An EMPTY
        // window is named in the shared prefix because it is not in failedUnits, so "N window(s) failed" never
        // mentions it.
        var coverage = $"Reviewed {chaptersReviewedCount}/{chaptersTotalCount} chapters across " +
                       $"{windowCountForResult} window(s)" +
                       (ranContinuityReduce ? " + continuity pass" : string.Empty) +
                       (emptyWindowCount > 0
                           ? $", {emptyWindowCount} window(s) returned no findings (possible truncation; their " +
                             "chapters were not counted as reviewed)"
                           : string.Empty);

        string msg;
        if (totalFailure)
        {
            msg = singleCombined
                ? "Whole-book review failed: no findings were produced across any window. " +
                  "Try again; if it persists the book may be too large for the model context."
                : $"Whole-book review failed: no findings were produced across any of the {Dimensions.Length} dimensions. " +
                  "Try again; if it persists the book may be too large for the model context.";
        }
        else if (failedUnits > 0)
        {
            // PARTIAL: some windows (or dimensions) failed but others produced findings. Succeeded with a
            // warning; keep the "warning" token and the failed count, which the FE warn logic keys on.
            msg = singleCombined
                ? $"Whole-book review built with warnings: {coverage}, {failedUnits} window(s) failed " +
                  $"({deduped.Count} findings)."
                : $"Whole-book review built with warnings: {deduped.Count} findings across " +
                  $"{Dimensions.Length - failedUnits}/{Dimensions.Length} dimensions ({failedUnits} failed).";
        }
        else
        {
            msg = singleCombined
                ? $"Whole-book review built: {coverage} ({deduped.Count} findings)."
                : $"Whole-book review built: {deduped.Count} findings across {Dimensions.Length} dimensions.";
        }

        if (jobId.HasValue)
        {
            // Stamp the build-time-only shape BEFORE the terminal status, so the poll that sees Succeeded/Failed
            // also carries it: the status probe reports 0/false, so this is the FE's only channel for the window
            // detail and the failed-window warning. Values equal the returned result's.
            _progress.SetBookReviewShape(jobId.Value, windowCountForResult, ranContinuityReduce, failedUnits);
            _progress.SetStatus(
                jobId.Value,
                totalFailure ? AnalysisProgressStatus.Failed : AnalysisProgressStatus.Succeeded,
                msg);
        }

        return new BookReviewBuildResult
        {
            // A total failure is NOT a ready review — even if stale acted-on rows linger, no fresh review
            // was produced this build, so the FE must not treat it as a successful (re)build.
            Ready = !totalFailure,
            NoOp = false,
            BriefsMissing = false,
            FindingCount = totalNow,
            FailedDimensions = failedUnits,   // failed WINDOW count on the windowed path
            // Per-build counts; the status probe reports only the persisted subset.
            ChaptersReviewed = chaptersReviewedCount,
            ChaptersTotal = chaptersTotalCount,
            WindowCount = windowCountForResult,
            RanSynthesis = ranSynthesis,
            RanContinuityReduce = ranContinuityReduce,
            FailedWindows = failedUnits,
            Message = msg
        };
    }

    /// <summary>
    /// PER-DIMENSION strategy (toggle OFF): fans out the six single-dimension prompts with a PARALLEL CAP,
    /// reporting per-dimension progress. One bad dimension (parse failure / model error) must NOT abort the
    /// whole build: it is logged and treated as zero findings (a null array slot). Returns the
    /// Dimensions-length array of per-dimension findings plus the count of dimensions that produced none.
    /// </summary>
    private async Task<(List<BookFindingItem>?[] PerDimension, int FailedDimensions)> RunPerDimensionFanOutAsync(
        string lang,
        string bookContextSection,
        Guid? jobId,
        CancellationToken ct)
    {
        if (jobId.HasValue)
            _progress.SetTotalChunks(jobId.Value, Dimensions.Length,
                $"Reviewing {Dimensions.Length} dimensions");

        var maxParallel = Math.Max(1, _aiOptions.Value.MaxParallelBookReviewDimensions);
        var semaphore = new SemaphoreSlim(maxParallel, maxParallel);
        var perDimension = new List<BookFindingItem>?[Dimensions.Length];

        async Task ProcessDimension(int index)
        {
            await semaphore.WaitAsync(ct);
            try
            {
                if (jobId.HasValue)
                    _progress.ChunkStarted(jobId.Value, index + 1, Dimensions.Length);

                perDimension[index] = await RunDimensionAsync(
                    Dimensions[index], lang, bookContextSection, ct);

                // The tracker owns the completion COUNT — it increments per call under the entry lock —
                // so pass this dimension's 1-based INDEX, matching the ChunkStarted above.
                if (jobId.HasValue)
                    _progress.ChunkCompleted(jobId.Value, index + 1, Dimensions.Length);
            }
            finally
            {
                semaphore.Release();
            }
        }

        var tasks = new List<Task>(Dimensions.Length);
        for (var i = 0; i < Dimensions.Length; i++)
            tasks.Add(ProcessDimension(i));
        await Task.WhenAll(tasks);

        var failedDimensions = perDimension.Count(d => d == null);
        return (perDimension, failedDimensions);
    }

    /// <summary>
    /// Buckets a flat list of combined-shape findings (accumulated across every window + the future reduce
    /// passes) into the Dimensions-length array the shared <see cref="UnionAndDedup"/> consumes, so the whole
    /// windowed set flows through the SAME union/dedup/persist/rollup the single-combined path used. Each
    /// finding's self-labelled dimension is normalised to one of the six (an unknown/blank value falls back to
    /// "plot", the per-dimension prompt's own unknown fallback) so a bad self-label never poisons the dedup
    /// key or score rollup. The caller has already normalised each item's Dimension, but this re-normalises
    /// defensively so it is safe to call on any combined-shape list.
    /// </summary>
    private static List<BookFindingItem>?[] BucketByDimension(IReadOnlyList<BookFindingItem> findings)
    {
        var perDimension = new List<BookFindingItem>?[Dimensions.Length];
        var dimensionIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < Dimensions.Length; i++)
            dimensionIndex[Dimensions[i]] = i;

        foreach (var item in findings)
        {
            var normalized = NormalizeDimension(item.Dimension);
            item.Dimension = normalized;
            var slot = dimensionIndex[normalized];
            (perDimension[slot] ??= new List<BookFindingItem>()).Add(item);
        }

        return perDimension;
    }

    /// <summary>
    /// Window framing passed to <see cref="RunCombinedCallAsync"/> to select the WINDOWED prompt
    /// (<see cref="PromptFactory.BuildBookReviewWindowPrompt"/>). <see cref="WindowIndex"/> is 1-BASED
    /// (the frame says "window X of N"); <see cref="FirstOrder"/> / <see cref="LastOrder"/> are the min/max
    /// PRIMARY chapter orders the window is responsible for, so the frame names exactly the chapters shown
    /// (overlap chapters excluded).
    /// </summary>
    private readonly record struct WindowFrame(int WindowIndex, int WindowCount, int FirstOrder, int LastOrder);

    /// <summary>
    /// Runs ONE combined review call for one window: [BOOK_CONTEXT] + <see cref="PromptFactory.BuildBookReviewWindowPrompt"/>,
    /// routed as <see cref="AiTaskType.BookReview"/>. Returns NULL on a model error or unparseable output (a
    /// window failure), and an EMPTY list for parsed-but-zero findings, which the caller classifies
    /// (<see cref="WindowOutcomes.Classify"/>) as a suspected truncation: do not collapse empty into null.
    /// <paramref name="shownOrders"/> (the orders this call displays, primaries + overlap) become the anchor
    /// ALLOWLIST and are STAMPED on every finding (<see cref="BookFindingItem.VisibleChapterOrders"/>) so
    /// <see cref="ChapterAnchorResolver"/> drops an anchor to a real chapter this call never saw; null leaves both off.
    /// </summary>
    private async Task<List<BookFindingItem>?> RunCombinedCallAsync(
        string lang,
        string bookContextSection,
        CancellationToken ct,
        WindowFrame window,
        IReadOnlyCollection<int>? shownOrders = null)
    {
        try
        {
            var promptBody = _promptFactory.BuildBookReviewWindowPrompt(
                lang, window.WindowIndex, window.WindowCount, window.FirstOrder, window.LastOrder);
            var instruction = bookContextSection + promptBody + AllowlistSuffix(lang, shownOrders);

            var request = new AiRequest
            {
                InputText = string.Empty, // the whole-book context lives in the instruction's [BOOK_CONTEXT]
                Instruction = instruction,
                TaskType = AiTaskType.BookReview,
                Language = lang,
                JsonMode = true
            };

            var scope = $"window {window.WindowIndex}/{window.WindowCount}";

            var response = await _router.CompleteAsync(request, ct);
            var raw = response.Content;
            if (string.IsNullOrWhiteSpace(raw))
            {
                _logger.LogWarning("Book review ({Scope}): model returned empty output; treating as failure.", scope);
                return null;
            }

            var json = UnifiedAnalysisService.ExtractJson(raw);
            if (string.IsNullOrWhiteSpace(json))
            {
                _logger.LogWarning("Book review ({Scope}): output had no extractable JSON; treating as failure.", scope);
                return null;
            }

            // The two-stage parser keeps a malformed `merges` key from sinking a window's findings. The findings
            // tri-state is load-bearing: `"findings": null` is a FAILURE (null), while an ABSENT key or `[]` is an
            // EMPTY list the caller classifies as a suspected truncation. Do not collapse them.
            var parsed = BookReviewResponseParser.Parse(json, DeserializeOpts, scope, _logger);
            if (parsed.Findings == null)
            {
                _logger.LogWarning("Book review ({Scope}): JSON had no findings array; treating as failure.", scope);
                return null;
            }

            StampShownSet(parsed.Findings, shownOrders);
            return parsed.Findings;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) // a timeout is a failed call, not a cancel
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Book review: threw during the model call/parse; treating as failure.");
            return null;
        }
    }

    /// <summary>
    /// Renders the anchor ALLOWLIST clause for a pass, ready to append to its instruction (with the blank-line
    /// separator every block in these prompts uses). A NULL shown-set means the caller declared no visibility, so
    /// nothing is appended; an EMPTY set is a real statement
    /// ("this pass shows you no chapter orders") and DOES emit a clause. Single-sourced through
    /// <see cref="PromptFactory.BuildChapterAnchorAllowlistRule"/> so the sentence the model reads and the set the
    /// resolver enforces are rendered from the SAME collection.
    /// </summary>
    private string AllowlistSuffix(string lang, IReadOnlyCollection<int>? shownOrders) =>
        shownOrders == null
            ? string.Empty
            : "\n\n" + _promptFactory.BuildChapterAnchorAllowlistRule(lang, shownOrders);

    /// <summary>
    /// Stamps the emitting pass's shown-set onto every finding it produced, which is what lets
    /// <see cref="ChapterAnchorResolver"/> — running LATER, once, over the whole accumulated set in
    /// <see cref="UnionAndDedup"/> — still know WHICH chapters each individual finding's author could see. Without
    /// this the resolver only knows the book's chapters, and a window-2 finding anchored to a window-1 chapter is
    /// indistinguishable from a correct anchor.
    /// </summary>
    private static void StampShownSet(List<BookFindingItem> findings, IReadOnlyCollection<int>? shownOrders)
    {
        if (shownOrders == null)
            return; // unconstrained: leave VisibleChapterOrders null (no gate)
        foreach (var f in findings)
            f.VisibleChapterOrders = shownOrders;
    }

    /// <summary>
    /// SYNTHESIS reduce pass, ONCE after the window MAP: the full <paramref name="bookBrief"/> plus a terse digest
    /// line per accumulated finding go to <see cref="PromptFactory.BuildBookReviewSynthesisPrompt"/>, which adds
    /// book-level findings no window could see and proposes merges. The digest is capped to the assembler's budget minus the brief block, dropping the
    /// LOWEST-severity lines first and logging the cap. NULL on a model error or unparseable output (zero synthesis
    /// findings, not a build failure). The <c>merges</c> map is validated against the ids the digest printed (<see cref="SynthesisMergeMap.Resolve"/>)
    /// whether or not the kill-switch is on; OFF measures and logs it, never applies it. The prompt asks for merges
    /// in both states, so an OFF build is NOT the build without merge support. See <see cref="SynthesisMergeMap"/>.
    /// </summary>
    /// <param name="characterRegister">Rendered once into <c>[BOOK_CHARACTERS]</c>, the pass's only view of the
    /// cast (it sees no chapter text); its cost comes out of the digest's budget.</param>
    private async Task<SynthesisOutcome?> RunSynthesisAsync(
        BookBrief bookBrief,
        IReadOnlyList<BookFindingItem> accumulatedFindings,
        string lang,
        Guid? jobId,
        DigestAnchorGate anchorGate,
        CharacterRegister? characterRegister,
        CancellationToken ct)
    {
        try
        {
            var briefBlock = BookContextAssembler.FormatBookBrief(bookBrief);
            // The register block occupies the SAME window as the digest, so the digest's budget must be
            // reduced by it exactly as it already is by the brief block. Passed in rather than re-rendered
            // inside the digest builder so the block that is CHARGED is provably the block that is EMITTED.
            var registerBlock = BookContextAssembler.FormatCharacterRegisterBlock(characterRegister);
            var (digestBlock, shownOrders, idMap) =
                BookReviewDigests.BuildSynthesisDigest(
                    accumulatedFindings, lang, briefBlock, registerBlock, anchorGate, _contextAssembler, _logger);

            // SHOWN-SET. Synthesis sees no chapter text or headings (its [BOOK_CONTEXT] is the BookBrief), so the
            // only orders in front of it are those the digest prints: that is its shown-set and allowlist. The
            // prompt's generic ChapterOrderRule points at chapter headings this pass never gets; the allowlist
            // names the orders that are there. The digest prints an order only if DigestAnchorGate says its
            // finding will keep it through resolution, so a window's hallucinated anchor never becomes allowed.
            var bookContextSection = briefBlock + "\n\n"
                + (registerBlock.Length > 0 ? registerBlock + "\n\n" : string.Empty)
                + digestBlock + "\n\n";
            var instruction = bookContextSection + _promptFactory.BuildBookReviewSynthesisPrompt(lang)
                + AllowlistSuffix(lang, shownOrders);

            var request = new AiRequest
            {
                InputText = string.Empty, // the whole-book context + digest live in the instruction
                Instruction = instruction,
                TaskType = AiTaskType.BookReview,
                Language = lang,
                JsonMode = true
            };

            var response = await _router.CompleteAsync(request, ct);
            var raw = response.Content;
            if (string.IsNullOrWhiteSpace(raw))
            {
                _logger.LogWarning("Book review (synthesis): model returned empty output; treating as zero synthesis findings.");
                return null;
            }

            var json = UnifiedAnalysisService.ExtractJson(raw);
            if (string.IsNullOrWhiteSpace(json))
            {
                _logger.LogWarning("Book review (synthesis): output had no extractable JSON; treating as zero synthesis findings.");
                return null;
            }

            // The two channels are parsed SEPARATELY: a malformed `merges` value (an object for the array, ids as
            // "W3,W7" or numbers) must cost at most the merge map, never the book-level findings. The kill-switch
            // cannot guard this, because the prompt asks for `merges` either way.
            var parsed = BookReviewResponseParser.Parse(json, DeserializeOpts, "synthesis", _logger);

            // `"findings": null` is NOT a failure here: System.Text.Json writes the explicit null over the
            // `= new()` initialiser, and the synthesis prompt allows a merges-only answer
            // ({"findings": null, "merges": [...]}). Zero findings must not discard the merge map.
            var findings = parsed.Findings;
            if (findings == null)
            {
                _logger.LogWarning(
                    "Book review (synthesis): the JSON carried an explicit `\"findings\": null`; treating it as ZERO " +
                    "synthesis findings. The `merges` map in the SAME response is still honoured — a merges-only " +
                    "answer is a shape the synthesis prompt explicitly allows (be-c05).");
                findings = new List<BookFindingItem>();
            }

            // Self-labelled dimension (plot/pacing/theme for arc-level notes) — normalise defensively so a bad
            // self-label never poisons the dedup key or score rollup, exactly as the window path does.
            foreach (var f in findings)
                f.Dimension = NormalizeDimension(f.Dimension);

            StampShownSet(findings, shownOrders);

            // Resolve the merge map against the ids THIS digest printed. Validation is fail-closed, all-or-nothing
            // per group, and runs regardless of the kill-switch; only the APPLY step (SynthesisMergeMap.Apply, pass 0
            // of UnionAndDedup) honours the switch, so the OFF state still measures what the model proposed.
            var mergeMapEnabled = _aiOptions.Value.BookReview.SynthesisMergeMap;
            var merges = SynthesisMergeMap.Resolve(mergeMapEnabled, parsed.Merges, idMap, _logger);

            return new SynthesisOutcome(findings, merges);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) // a timeout is a failed call, not a cancel
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Book review (synthesis): threw during the model call/parse; treating as zero synthesis findings.");
            return null;
        }
    }

    /// <summary>What the synthesis reduce produced: the findings it ADDS and the validated
    /// MERGE MAP it wants applied to the accumulated set (the channel that lets a reduce REMOVE, not only add).
    /// A null <see cref="SynthesisOutcome"/> from <see cref="RunSynthesisAsync"/> still means "the pass failed";
    /// an outcome with zero findings and zero merge groups means "it ran and had nothing to say".</summary>
    private sealed record SynthesisOutcome(
        List<BookFindingItem> Findings,
        SynthesisMergeMap.Resolution Merges);

    /// <summary>Cap on the continuity plan's fan-in level count, so a pathological book still terminates. The
    /// level is diagnostic (logged); the final reduce caps its own digest to the budget.</summary>
    private const int MaxContinuityReduceDepth = 3;

    /// <summary>A deterministic plan for the continuity reduce, computed from the already-composed ChapterBriefs
    /// BEFORE any model call so <see cref="RunBuildAsync"/> can reserve exactly the right number of progress
    /// chunks. A SINGLE group (the whole skeleton fits one budget window) collapses to ONE call and NO final
    /// reduce — the auto-collapse a bigger window / cloud model gets for free. More than one group means a
    /// group call each PLUS one final reduce over the union of their findings. <see cref="LevelCount"/> records
    /// how many rounds of deterministic regrouping the plan needed (logged; bounded by
    /// <see cref="MaxContinuityReduceDepth"/>).</summary>
    private sealed record ContinuityPlan(IReadOnlyList<ContinuityGroup> Groups, int LevelCount)
    {
        /// <summary>True when the whole skeleton fits one budget window → exactly ONE continuity call, no final
        /// reduce (this is what a larger window / cloud model auto-collapses to).</summary>
        public bool FitsOneWindow => Groups.Count == 1;

        /// <summary>The DETERMINISTIC number of continuity model calls this plan makes: ONE when it fits one
        /// window, else one per group PLUS the single final reduce that merges the groups' findings.</summary>
        public int TotalCallCount => FitsOneWindow ? 1 : Groups.Count + 1;
    }

    /// <summary>One budget-sized continuity group: a CONTIGUOUS run of chapter briefs (narrative order) whose
    /// skeleton + the full BookBrief fit one budget window, WITH a small leading chapter overlap repeated from
    /// the previous group so a continuity break that straddles a group boundary is visible on both sides.</summary>
    private sealed record ContinuityGroup(IReadOnlyList<ChapterBrief> Briefs);

    /// <summary>
    /// DETERMINISTIC planner (no model call), run once up front so <see cref="ContinuityPlan.TotalCallCount"/> is
    /// the exact call count progress reserves. When the full BookBrief + whole skeleton fit the SAME budget the
    /// windows use (<see cref="BookContextAssembler.ResolveBudgetTokens"/> over [BookReview]), the plan is ONE group.
    /// Otherwise it greedily packs CONTIGUOUS briefs into groups that fit, repeating the previous group's last K
    /// chapters as overlap (K = <see cref="AiOptions.BookReviewWindowOverlapChapters"/>, the windows' knob). The
    /// level count (bounded by <see cref="MaxContinuityReduceDepth"/>) is logged and never changes the call count.
    /// </summary>
    private ContinuityPlan PlanContinuityReduce(IReadOnlyList<ChapterBrief> orderedBriefs, BookBrief bookBrief, string lang)
    {
        var charsPerToken = BookContextAssembler.CharsPerTokenForLanguage(lang);
        var budget = _contextAssembler.ResolveBudgetTokens(new[] { AiTaskType.BookReview });

        // The full BookBrief block is charged to EVERY group (repeated in each group's [BOOK_CONTEXT]), so the
        // room left for a group's skeleton lines is budget - briefTokens. Estimate it once from the same
        // renderer the run path uses so planning and execution agree. A non-positive remainder floors so at
        // least one chapter always fits (never an empty/looping group).
        var briefTokens = BookContextAssembler.EstimateTokens(
            BookContextAssembler.FormatBookBrief(bookBrief), charsPerToken);

        // Whole-skeleton fits-one-window probe: full brief + the ENTIRE skeleton within the budget → auto-collapse.
        var wholeSkeletonTokens = BookContextAssembler.EstimateTokens(
            BookContextAssembler.FormatContinuitySkeleton(orderedBriefs), charsPerToken);
        if (briefTokens + wholeSkeletonTokens <= budget)
            return new ContinuityPlan(new[] { new ContinuityGroup(orderedBriefs) }, LevelCount: 0);

        // Does NOT fit → HIERARCHY. Greedily pack contiguous briefs into budget-sized groups.
        var perGroupSkeletonBudget = Math.Max(1, budget - briefTokens);
        var overlapK = Math.Max(0, _aiOptions.Value.BookReviewWindowOverlapChapters);
        var markerTokens = BookContextAssembler.EstimateTokens(
            BookContextAssembler.ContinuitySkeletonOpen + "\n" + BookContextAssembler.ContinuitySkeletonClose,
            charsPerToken);

        var groups = PackContiguous(orderedBriefs, perGroupSkeletonBudget, markerTokens, overlapK, charsPerToken);

        // Bounded-depth accounting: with many groups, the final reduce's union digest (one dense line per group
        // finding) can itself exceed one window, which conceptually needs another round of budget-sized fan-in.
        // How many rounds = how many times you must divide the group count by the lines-that-fit-one-window fan-
        // in factor before it collapses to a single window. We cannot know the true finding volume up front, so
        // we bound on the GROUP COUNT with a worst-case (one full-length digest line per group). The final reduce
        // itself CAPS its digest to the budget, so this depth is diagnostic — it never changes the call count —
        // but it is LOGGED (never silent) and bounded by MaxContinuityReduceDepth so a pathological book still
        // terminates. Level 1 = the one flat group→final-reduce round (the common case).
        var digestBudget = Math.Max(256, budget - briefTokens);
        var perGroupDigestLineTokens = Math.Max(1, BookContextAssembler.EstimateTokens(
            "continuity | 0,0 | " + new string('x', BookReviewDigests.ContinuityRationaleDigestChars) + "\n",
            charsPerToken));
        var linesPerWindow = Math.Max(2, (digestBudget - markerTokens) / perGroupDigestLineTokens); // fan-in factor
        var level = 1;
        var remaining = (long)groups.Count;
        while (remaining > linesPerWindow && level < MaxContinuityReduceDepth)
        {
            remaining = (remaining + linesPerWindow - 1) / linesPerWindow; // ceil-divide by the fan-in factor
            level++;
        }
        if (level > 1)
            _logger.LogInformation(
                "Book review (continuity): {GroupCount} skeleton groups imply {LevelCount} fan-in level(s) " +
                "(bounded at {MaxDepth}) for book-scale continuity reduce; the final reduce caps its union digest.",
                groups.Count, level, MaxContinuityReduceDepth);

        return new ContinuityPlan(groups, LevelCount: level);
    }

    /// <summary>Greedily packs <paramref name="orderedBriefs"/> into CONTIGUOUS budget-sized groups: fill a
    /// group's skeleton until the next chapter would exceed <paramref name="perGroupSkeletonBudget"/>, then
    /// close it and start the next with a leading overlap of the previous group's last
    /// <paramref name="overlapK"/> PRIMARY chapters. Always takes at least one primary per group so it never
    /// loops. Deterministic — the same briefs always yield the same groups.</summary>
    private static List<ContinuityGroup> PackContiguous(
        IReadOnlyList<ChapterBrief> orderedBriefs,
        int perGroupSkeletonBudget,
        int markerTokens,
        int overlapK,
        double charsPerToken)
    {
        var groups = new List<ContinuityGroup>();
        var primaryOfPrevGroup = new List<ChapterBrief>();
        var i = 0;
        while (i < orderedBriefs.Count)
        {
            var current = new List<ChapterBrief>();

            // Leading overlap: repeat the last K PRIMARY chapters of the previous group so a break at the group
            // boundary is visible on both sides. Charged to this group's skeleton budget like any chapter.
            if (groups.Count > 0 && overlapK > 0)
            {
                var take = Math.Min(overlapK, primaryOfPrevGroup.Count);
                for (var k = primaryOfPrevGroup.Count - take; k < primaryOfPrevGroup.Count; k++)
                    current.Add(primaryOfPrevGroup[k]);
            }

            var used = markerTokens + current.Sum(b => BookContextAssembler.EstimateTokens(
                BookContextAssembler.FormatContinuitySkeletonLine(b) + "\n", charsPerToken));

            var primaryThisGroup = new List<ChapterBrief>();
            while (i < orderedBriefs.Count)
            {
                var lineTokens = BookContextAssembler.EstimateTokens(
                    BookContextAssembler.FormatContinuitySkeletonLine(orderedBriefs[i]) + "\n", charsPerToken);
                if (used + lineTokens > perGroupSkeletonBudget && primaryThisGroup.Count > 0)
                    break; // close this group, start a new one with the next chapter (never drop)
                current.Add(orderedBriefs[i]);
                primaryThisGroup.Add(orderedBriefs[i]);
                used += lineTokens;
                i++;
            }

            groups.Add(new ContinuityGroup(current));
            primaryOfPrevGroup = primaryThisGroup;
        }
        return groups;
    }

    /// <summary>
    /// Runs the CONTINUITY reduce over <paramref name="plan"/>: ONE call over the whole skeleton when it fits one
    /// window; otherwise each group SEQUENTIALLY, then ONE final reduce over a digest of the group findings. That
    /// digest is CAPPED to the budget (lowest severity dropped first, logged) rather than recursing, so the call
    /// count stays the <see cref="ContinuityPlan.TotalCallCount"/> progress reserved. A failed group contributes
    /// zero findings and is non-fatal; every reserved chunk is reported started and completed, so progress
    /// reaches 100%.
    /// </summary>
    private async Task<List<BookFindingItem>> RunContinuityReduceAsync(
        BookBrief bookBrief,
        ContinuityPlan plan,
        string lang,
        Guid? jobId,
        int baseChunkIndex,
        int totalChunks,
        DigestAnchorGate anchorGate,
        CancellationToken ct)
    {
        var briefBlock = BookContextAssembler.FormatBookBrief(bookBrief);
        var nextChunk = baseChunkIndex; // continuity chunks start at baseChunkIndex + 1

        // Single group: the whole skeleton fits one window → ONE call, no final reduce (auto-collapse).
        if (plan.FitsOneWindow)
        {
            nextChunk++;
            if (jobId.HasValue)
                _progress.ChunkStarted(jobId.Value, nextChunk, totalChunks);

            var skeleton = BookContextAssembler.FormatContinuitySkeleton(plan.Groups[0].Briefs);
            // A continuity group's shown-set is exactly the chapters whose skeleton LINES it prints. When the
            // whole book fits one group that is every chapter (so the gate costs a legitimate cross-book continuity
            // finding nothing); when it does not, a group sees only its slice and must not anchor outside it.
            var findings = await RunContinuityCallAsync(
                briefBlock, skeleton, lang, ct, SkeletonOrders(plan.Groups[0].Briefs))
                ?? new List<BookFindingItem>();

            if (jobId.HasValue)
                _progress.ChunkCompleted(jobId.Value, nextChunk, totalChunks);
            return findings;
        }

        // Hierarchy: SEQUENTIAL group calls, then ONE final reduce over their findings union.
        // SEQUENTIAL on purpose: on the 8 GB dev GPU each continuity call carries the full model context;
        // running groups concurrently doubles the KV cache and wedges the runner (Ollama-8GB tuning breadcrumb).
        var groupFindings = new List<BookFindingItem>();
        foreach (var group in plan.Groups)
        {
            ct.ThrowIfCancellationRequested();
            nextChunk++;
            if (jobId.HasValue)
                _progress.ChunkStarted(jobId.Value, nextChunk, totalChunks);

            var skeleton = BookContextAssembler.FormatContinuitySkeleton(group.Briefs);
            var found = await RunContinuityCallAsync(briefBlock, skeleton, lang, ct, SkeletonOrders(group.Briefs));
            if (found is { Count: > 0 })
            {
                foreach (var f in found) f.Dimension = "continuity";
                groupFindings.AddRange(found);
            }
            // A null/empty group contributes nothing (non-fatal); its chunk is still reported complete.

            if (jobId.HasValue)
                _progress.ChunkCompleted(jobId.Value, nextChunk, totalChunks);
        }

        // FINAL reduce: full BookBrief + a compact digest of the group findings, back through the continuity
        // prompt so it merges/dedups cross-group continuity issues into the final continuity set. Always ONE
        // call (the deterministic +1 in TotalCallCount), even when the groups produced nothing.
        nextChunk++;
        if (jobId.HasValue)
            _progress.ChunkStarted(jobId.Value, nextChunk, totalChunks);

        List<BookFindingItem> finalFindings;
        if (groupFindings.Count == 0)
        {
            // No group produced anything → nothing to merge; skip a pointless model call but still report the
            // reserved final chunk complete so progress reaches 100%.
            finalFindings = new List<BookFindingItem>();
        }
        else
        {
            // The final reduce reuses the CONTINUITY skeleton marker so the same prompt/parse path applies: the
            // digest of group findings is rendered as skeleton-shaped lines the continuity prompt already reads.
            // Like synthesis, this pass sees NO chapter content — only the orders its digest lines print — so
            // that is its shown-set.
            var (digestSkeleton, digestOrders) =
                BookReviewDigests.BuildContinuityFindingsDigest(
                    groupFindings, lang, briefBlock, anchorGate, _contextAssembler, _logger);
            finalFindings = await RunContinuityCallAsync(briefBlock, digestSkeleton, lang, ct, digestOrders)
                ?? new List<BookFindingItem>();
        }

        if (jobId.HasValue)
            _progress.ChunkCompleted(jobId.Value, nextChunk, totalChunks);

        // The final reduce is the authoritative merged set when it produced findings; otherwise fall back to
        // the raw group findings so a final-reduce failure never DROPS the continuity issues the groups found.
        return finalFindings.Count > 0 ? finalFindings : groupFindings;
    }

    /// <summary>
    /// One continuity model call: prepends the full BookBrief [BOOK_CONTEXT] to the
    /// <c>[CONTINUITY_SKELETON]…[/CONTINUITY_SKELETON]</c> block, then the
    /// <see cref="PromptFactory.BuildBookReviewContinuityReducePrompt"/> body, tags the request
    /// <see cref="AiTaskType.BookReview"/>, and parses the findings[] via the shared extractor. Mirrors
    /// <see cref="RunSynthesisAsync"/>'s request/parse/null-on-failure template. Returns NULL on a model error
    /// / unparseable output (the caller treats null as ZERO findings for that group — non-fatal).
    /// </summary>
    private async Task<List<BookFindingItem>?> RunContinuityCallAsync(
        string briefBlock,
        string skeletonBlock,
        string lang,
        CancellationToken ct,
        IReadOnlyCollection<int>? shownOrders = null)
    {
        try
        {
            var bookContextSection = briefBlock + "\n\n" + skeletonBlock + "\n\n";
            var instruction = bookContextSection + _promptFactory.BuildBookReviewContinuityReducePrompt(lang)
                + AllowlistSuffix(lang, shownOrders);

            var request = new AiRequest
            {
                InputText = string.Empty, // the full brief + skeleton live in the instruction
                Instruction = instruction,
                TaskType = AiTaskType.BookReview,
                Language = lang,
                JsonMode = true
            };

            var response = await _router.CompleteAsync(request, ct);
            var raw = response.Content;
            if (string.IsNullOrWhiteSpace(raw))
            {
                _logger.LogWarning("Book review (continuity): model returned empty output; treating as zero continuity findings.");
                return null;
            }

            var json = UnifiedAnalysisService.ExtractJson(raw);
            if (string.IsNullOrWhiteSpace(json))
            {
                _logger.LogWarning("Book review (continuity): output had no extractable JSON; treating as zero continuity findings.");
                return null;
            }

            // Same defensive parse as the window and synthesis passes: a stray `merges` key must not cost a
            // continuity group its findings.
            var parsed = BookReviewResponseParser.Parse(json, DeserializeOpts, "continuity", _logger);
            if (parsed.Findings == null)
            {
                _logger.LogWarning("Book review (continuity): JSON had no findings array; treating as zero continuity findings.");
                return null;
            }

            StampShownSet(parsed.Findings, shownOrders);
            return parsed.Findings;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) // a timeout is a failed call, not a cancel
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Book review (continuity): threw during the model call/parse; treating as zero continuity findings.");
            return null;
        }
    }

    /// <summary>The chapter orders a continuity SKELETON block prints — one line per brief, so the shown-set is
    /// exactly those briefs' Orders. Single-sourced here so the group call, the plan and the allowlist all read the
    /// same set the skeleton renderer emits.</summary>
    private static IReadOnlyCollection<int> SkeletonOrders(IReadOnlyList<ChapterBrief> briefs) =>
        briefs.Select(b => b.Order).Distinct().OrderBy(o => o).ToArray();

    /// <summary>Normalises a model-supplied dimension to one of the six known dimensions (case-insensitive,
    /// trimmed). An unknown or blank value falls back to "plot" — the same unknown-dimension fallback the
    /// per-dimension prompt uses — so a bad self-label never poisons the dedup key or score rollup.
    /// Internal (not private) so <see cref="BookReviewDigests"/> — which prints this exact normalised
    /// dimension in every digest line — calls the ONE implementation rather than growing a second copy of it
    /// (the same single-sourcing applied to <see cref="DeserializeOpts"/>).</summary>
    internal static string NormalizeDimension(string? dimension)
    {
        var d = (dimension ?? string.Empty).Trim().ToLowerInvariant();
        return Array.IndexOf(Dimensions, d) >= 0 ? d : "plot";
    }

    /// <summary>
    /// Runs ONE dimension's review ([BOOK_CONTEXT] + the dimension prompt, routed as
    /// <see cref="AiTaskType.BookReview"/>). NULL on a model error or unparseable output: zero findings, the build
    /// goes on. NO ALLOWLIST on this call, unlike the windowed-path calls: the caller only STAMPS the shown-set (every
    /// rendered chapter) afterwards. Known gap: a big book's concatenated context can exceed num_ctx and the
    /// provider silently truncates it, so the visibility gate then treats an anchor into the unseen tail as seen.
    /// Left ungated because this path is off by default (<see cref="AiOptions.BookReviewSingleCombined"/> = true)
    /// and an allowlist would not fix the truncation; only windowing bounds the per-call context.
    /// </summary>
    private async Task<List<BookFindingItem>?> RunDimensionAsync(
        string dimension,
        string lang,
        string bookContextSection,
        CancellationToken ct)
    {
        try
        {
            var instruction = bookContextSection + _promptFactory.BuildBookReviewPrompt(dimension, lang);

            var request = new AiRequest
            {
                InputText = string.Empty, // the whole-book context lives in the instruction's [BOOK_CONTEXT]
                Instruction = instruction,
                // AnalysisType.BookReview maps to AiTaskType.BookReview in AnalysisTaskMapping
                // and the Ai:FeatureModels:BookReview key; tagging the request here labels/caps the call.
                TaskType = AiTaskType.BookReview,
                Language = lang,
                JsonMode = true
            };

            var response = await _router.CompleteAsync(request, ct);
            var raw = response.Content;
            if (string.IsNullOrWhiteSpace(raw))
            {
                _logger.LogWarning("Book review: dimension '{Dimension}' returned empty output; treating as zero findings.", dimension);
                return null;
            }

            var json = UnifiedAnalysisService.ExtractJson(raw);
            if (string.IsNullOrWhiteSpace(json))
            {
                _logger.LogWarning("Book review: dimension '{Dimension}' output had no extractable JSON; treating as zero findings.", dimension);
                return null;
            }

            var parsed = JsonSerializer.Deserialize<BookReviewResult>(json, DeserializeOpts);
            if (parsed?.Findings == null)
            {
                _logger.LogWarning("Book review: dimension '{Dimension}' JSON had no findings array; treating as zero findings.", dimension);
                return null;
            }

            // The model is single-dimension-scoped, but defensively stamp the dimension on every finding so
            // the dedup key + score rollup never key on a mislabelled or blank dimension from the model.
            foreach (var f in parsed.Findings)
                f.Dimension = dimension;

            return parsed.Findings;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) // a timeout is a failed call, not a cancel
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Book review: dimension '{Dimension}' threw during the model call/parse; treating as zero findings.",
                dimension);
            return null;
        }
    }

    /// <summary>
    /// DETERMINISTIC English -> Hebrew glossary repair for the review engine, which never passes through
    /// <c>UnifiedAnalysisService.ApplyAnalysisRepairAsync</c>. Hebraises each finding's Rationale + (non-null)
    /// SuggestedAction IN PLACE via <see cref="RepairableFields.For(BookFinding)"/> +
    /// <see cref="GlossaryRepairPass.RepairFields"/>; no other field is exposed, and no LLM is called. Runs only
    /// when <see cref="Ai.AnalysisRepairGate.Evaluate"/> is Allowed for "BookReview" and the book is Hebrew (checked
    /// inside RepairFields). Glossary-only: it ignores <see cref="Ai.AnalysisRepairOptions.GuardOnly"/>, since
    /// BookReview never runs the value-scoped LLM stage. Never throws: a fault leaves that finding un-repaired.
    /// Static so tests drive it without the engine. Returns the count of findings whose prose changed.
    /// </summary>
    internal static int ApplyGlossaryToFindings(
        IReadOnlyList<BookFinding> findings,
        string language,
        Ai.AnalysisRepairOptions? cfg,
        ILogger? logger = null)
    {
        // Null-collection guard: a null/empty incoming set is a no-op (never throws).
        if (findings is null || findings.Count == 0)
            return 0;

        // Layer gate: a null block, Enabled=false, or a PerType map that excludes "BookReview" is a no-op. The
        // log names which reason closed it; Debug only, since BookReview is routinely gated out.
        var gateReason = Ai.AnalysisRepairGate.Evaluate(cfg, AnalysisType.BookReview.ToString());
        if (gateReason != Ai.AnalysisRepairGateReason.Allowed)
        {
            logger?.LogDebug(
                "AnalysisRepair: type={Type} gate closed ({Reason}); skipping glossary repair",
                AnalysisType.BookReview, gateReason);
            return 0;
        }

        var changedFindings = 0;

        // OUTER FAIL-SAFE: the whole walk is wrapped so the method itself can NEVER throw — even an
        // unexpected enumerator/gate fault swallows to a warning and returns the count-so-far. This makes the
        // static method the self-contained "can never throw into the engine" unit (the call site adds one more
        // belt-and-braces catch). On any fault the already-repaired findings stand and the rest are left as-is.
        try
        {
            foreach (var finding in findings)
            {
                if (finding is null) continue; // NULL-GUARD: never walk a null element.
                try
                {
                    // RepairableFields.For(BookFinding) exposes ONLY Rationale + (non-null) SuggestedAction, so
                    // the glossary can touch nothing else. RepairFields is itself Hebrew-gated + guard-gated (a
                    // clean field is byte-identical at zero cost; a null SuggestedAction is never exposed).
                    var changed = GlossaryRepairPass.RepairFields(RepairableFields.For(finding), language);
                    if (changed > 0)
                        changedFindings++;
                }
                catch (Exception ex)
                {
                    // FAIL-SAFE per finding: a fault on ONE finding must not abort the others. Keep this finding
                    // un-repaired and continue (GlossaryRepairResult.Fault observability idiom).
                    logger?.LogWarning(ex,
                        "Book review glossary repair threw for a finding (dimension={Dimension}); keeping it un-repaired (fail-safe).",
                        finding.Dimension);
                }
            }
        }
        catch (Exception ex)
        {
            // Belt-and-braces: any fault OUTSIDE a single finding's body (e.g. a throwing enumerator) is
            // swallowed too, so persistence proceeds with whatever was repaired before the fault.
            logger?.LogWarning(ex,
                "Book review glossary repair pass faulted; persisting with {Count} finding(s) repaired so far (fail-safe).",
                changedFindings);
        }

        return changedFindings;
    }

    /// <summary>
    /// Projects every item to a <see cref="BookFinding"/> and dedups by <see cref="BookFinding.ComputeDedupKey"/>,
    /// first occurrence wins. PROJECT FIRST: the key's primary order is the first RESOLVED anchor (NULL for a
    /// book-wide finding), so guessed orders resolving to one chapter share a key. The rationale half is the RAW
    /// item's, so the later term repairs (steps 5b and 5c) never move a key. This exact key is PERSISTED and re-matches
    /// cached rows: do not change it. Then pass 0, the SYNTHESIS MERGE MAP (<see cref="SynthesisMergeMap.Apply"/>,
    /// ships OFF), then the NEAR-DUPLICATE COLLAPSE (<see cref="NearDuplicateCollapser"/>) for re-worded copies;
    /// neither changes a key. Why the merge map runs first: docs/BOOK_REVIEW_DECISIONS.md.
    /// </summary>
    private static List<BookFinding> UnionAndDedup(
        IReadOnlyList<List<BookFindingItem>?> perDimension,
        ChapterAnchorResolver anchors,
        string? builtWithModel,
        string lang,
        SynthesisMergeMap.Resolution? synthesisMerges = null,
        ILogger? logger = null)
    {
        var byKey = new Dictionary<string, BookFinding>(StringComparer.Ordinal);

        // The collapse pass buckets on the RESOLVED primary chapter order ProjectToEntity hands back, the same
        // value that fed the dedup key; do not re-derive it from the serialized anchors.
        var candidates = new List<NearDuplicateCollapser.Candidate>();

        // The RAW model item each candidate was projected from, index-aligned with `candidates`: the merge map
        // names ITEMS (what the digest listed) while the collapse works on ENTITIES.
        var candidateItems = new List<BookFindingItem>();

        foreach (var dimensionFindings in perDimension)
        {
            if (dimensionFindings == null)
                continue;

            foreach (var item in dimensionFindings)
            {
                if (string.IsNullOrWhiteSpace(item.Rationale))
                    continue; // a finding with no rationale is not actionable and cannot dedup stably

                var entity = ProjectToEntity(item, anchors, builtWithModel, lang, out var primaryOrder);

                // First occurrence wins and the duplicate's whole entity is dropped, including extra anchors
                // ([3,5] vs [3,7] share primary order 3, so the "7" is lost; SynthesisMergeMap.Apply cannot recover
                // it). Known and left as is: see docs/BOOK_REVIEW_DECISIONS.md.
                if (byKey.ContainsKey(entity.DedupKey))
                    continue; // first occurrence wins

                byKey[entity.DedupKey] = entity;
                candidates.Add(new NearDuplicateCollapser.Candidate(entity, primaryOrder));
                candidateItems.Add(item);
            }
        }

        // PASS 0: the synthesis MERGE MAP — the model's own "these are one finding" call.
        var merged = SynthesisMergeMap.Apply(candidates, candidateItems, synthesisMerges, logger);

        return NearDuplicateCollapser.Collapse(merged, logger);
    }

    /// <summary>
    /// Projects a model <see cref="BookFindingItem"/> into a <see cref="BookFinding"/>. Chapter-level anchors and
    /// evidence are RESOLVED by <see cref="ChapterAnchorResolver"/> (order, then title, else DROPPED): an empty
    /// <c>ChapterId</c> cannot navigate and a phantom order would make the row undeletable. A finding whose anchors
    /// are ALL dropped is KEPT as a book-wide finding. Stamps the DEDUP KEY and the transient legacy-V1 key here,
    /// since the key's primary order is the first RESOLVED anchor.
    /// </summary>
    /// <param name="primaryChapterOrder">OUT: the primary order that fed the dedup key (NULL for a book-wide
    /// finding), so the collapse buckets on the same value.</param>
    private static BookFinding ProjectToEntity(
        BookFindingItem item,
        ChapterAnchorResolver resolver,
        string? builtWithModel,
        string lang,
        out int? primaryChapterOrder)
    {
        // The shown-set of the PASS that produced this finding (null = the producer declared no visibility →
        // unconstrained). Threaded per-ITEM, not per-build, because the whole point is that different findings in
        // the SAME accumulated set were written by passes that saw DIFFERENT chapters.
        var shownOrders = item.VisibleChapterOrders;

        // RESOLVE the anchors (order → title → shown? → drop). Null-safe: the model can emit "chapterAnchors": null,
        // which the deserializer leaves null; a finding with only rationale/verdict is still valid, so a null
        // list projects to no anchors (not a crash).
        var anchors = new List<FindingChapterAnchor>();
        if (item.ChapterAnchors != null)
        {
            foreach (var a in item.ChapterAnchors)
            {
                if (resolver.TryResolveAnchor(a, out var resolved, shownOrders))
                    anchors.Add(resolved);
                // else: unresolvable (no such chapter) OR real-but-UNSEEN by this pass → DROPPED. Both are counted
                // by the resolver, separately, and the build logs a warning for each class.
            }
        }

        // RESOLVE the evidence by chapterOrder (evidence carries no title). An order that is not a real chapter
        // order is a phantom nav target, so the item is dropped rather than pinned to a chapter it is not in.
        // So is an order naming a real chapter this pass never saw — the model cannot have excerpted it.
        // Null-safe for the same reason as anchors above: "evidence": null projects to no evidence.
        var evidence = new List<FindingEvidence>();
        if (item.Evidence != null)
        {
            foreach (var e in item.Evidence)
            {
                if (resolver.TryResolveEvidence(e, out var resolved, shownOrders))
                    evidence.Add(resolved);
            }
        }

        var severity = Math.Clamp(item.Severity, 1, 3);

        // DEDUP KEY. The primary chapter order is the first RESOLVED anchor's Order, or NULL when the finding
        // anchors NO chapter (none emitted, or all dropped above). NULL, not 0: chapter 0 is a REAL chapter in
        // every (0-based) book, so 0 would make a book-wide finding hash like a first-chapter one.
        int? primaryOrder = anchors.Count > 0 ? anchors[0].Order : null;
        primaryChapterOrder = primaryOrder; // same value, handed to the near-duplicate collapse bucketing.
        var dedupKey = BookFinding.ComputeDedupKey(item.Dimension, primaryOrder, item.Rationale);

        // MIGRATION SHIM (transient, never persisted). The key this finding WOULD have had under the legacy
        // derivation — RAW (unresolved) first anchor order, 0 when the model emitted none. The persist step uses it
        // to re-match a cached row that was written under V1 so the user's Status survives the derivation change,
        // then upgrades that row's stored key. Derived from the SAME raw model item V1 hashed, which is why this
        // works where a recompute-from-the-persisted-row could not (see BookFinding.ComputeLegacyDedupKeyV1).
        var rawPrimaryOrder = item.ChapterAnchors is { Count: > 0 } rawAnchors ? rawAnchors[0].Order : 0;
        var legacyKey = BookFinding.ComputeLegacyDedupKeyV1(item.Dimension, rawPrimaryOrder, item.Rationale);

        return new BookFinding
        {
            // Id stamped by the entity default; BookId set by the persist step.
            Language = lang,
            Dimension = item.Dimension,
            Verdict = NormalizeVerdict(item.Verdict),
            Severity = severity,
            Rationale = item.Rationale,
            EvidenceJson = JsonSerializer.Serialize(evidence, SerializeOpts),
            ChapterAnchorsJson = JsonSerializer.Serialize(anchors, SerializeOpts),
            SuggestedAction = string.IsNullOrWhiteSpace(item.SuggestedAction) ? null : item.SuggestedAction,
            Status = FindingStatusPartition.Open,
            DedupKey = dedupKey,
            LegacyDedupKeyV1 = legacyKey,
            BuiltWithModel = builtWithModel
            // CreatedAt/UpdatedAt stamped by the SaveChanges override.
        };
    }

    private static string NormalizeVerdict(string? verdict)
    {
        var v = (verdict ?? string.Empty).Trim().ToLowerInvariant();
        return v is "keep" or "improve" or "cut" ? v : "improve";
    }

    /// <summary>
    /// Persists the freshly-built findings PRESERVING any user-set Status. A fresh finding is matched to its
    /// cached row by the current dedup key, then the legacy-V1 key, then a RE-WORDING match, run TIER-MAJOR so a
    /// fuzzy guess never steals a row an exact key matched (<see cref="BookFindingReconciler.MatchIncomingToExistingRows"/>).
    /// A match keeps Status and refreshes content; an unmatched finding is inserted "open". A vanished row is
    /// deleted only while still "open" and only when <see cref="BookFindingReconciler.IsVanishedOpenDeletable"/>
    /// says this build re-reviewed its whole scope, judged on <paramref name="reviewedChapterOrders"/> (windows that
    /// PRODUCED findings), <paramref name="reviewableChapterOrders"/> (no empty chapters) and
    /// <paramref name="realChapterOrders"/> (phantom anchors ignored). Why not a superseded status:
    /// docs/BOOK_REVIEW_DECISIONS.md. <paramref name="chaptersReviewed"/>/<paramref name="chaptersTotal"/> upsert
    /// the <see cref="BookReviewCoverage"/> row in the same save.
    /// </summary>
    private async Task PersistPreservingStatusAsync(
        Guid bookId,
        string lang,
        IReadOnlyList<BookFinding> incoming,
        IReadOnlySet<int> reviewedChapterOrders,
        IReadOnlySet<int> reviewableChapterOrders,
        IReadOnlySet<int> realChapterOrders,
        int chaptersReviewed,
        int chaptersTotal,
        CancellationToken ct)
    {
        var existing = await _db.BookFindings
            .Where(f => f.BookId == bookId && f.Language == lang)
            .ToListAsync(ct);

        var existingByKey = existing
            .GroupBy(f => f.DedupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // KEY MIGRATION. Rows cached under the legacy derivation carry a stale key; matching on the current key
        // alone would drop their user Status. A legacy-V1 hit (BookFinding.LegacyDedupKeyV1) keeps the row and
        // UPGRADES its stored key in place, so the fallback fires once per row.
        // Matched rows are tracked BY ID: a legacy-matched row's stored key is in no incoming key set until it is
        // rewritten. A row is claimed at most once, by the strongest tier that wants it.
        var matchedExistingIds = new HashSet<Guid>();

        // TIER 3, the RE-WORDING match: the key tiers are hashes, so a rephrased finding would otherwise land as a
        // new open card next to the (never-deleted, user-acted) row it rewords. Every existing row is offered to the
        // collapser with the chapter it is compared on; a match behaves like an exact-key match
        // (see NearDuplicateCollapser.FindPersistedNearDuplicate).
        var persistedCandidates = new List<NearDuplicateCollapser.PersistedCandidate>(existing.Count);
        foreach (var row in existing)
        {
            var anchorOrders = BookFindingReconciler.ChapterOrdersOf(row);
            if (anchorOrders is null)
                continue; // UNKNOWN scope (unparseable anchors) → never fuzzy-matched, just as it is never deleted.
            persistedCandidates.Add(
                NearDuplicateCollapser.Prepare(
                    row, BookFindingReconciler.ComparisonOrderOf(anchorOrders, realChapterOrders)));
        }

        // The three tiers run TIER-MAJOR (every incoming finding through tier 1, then the leftovers through
        // tier 2, then the leftovers through tier 3) rather than FINDING-major, so an EXACT-key match can never lose
        // its row to an earlier finding's 0.45-similarity guess. See BookFindingReconciler.MatchIncomingToExistingRows.
        var matches = BookFindingReconciler.MatchIncomingToExistingRows(
            incoming, existingByKey, persistedCandidates, realChapterOrders, matchedExistingIds,
            out var legacyMatches, _logger);

        var rewordFolds = 0;
        var rewordFoldsOntoUserActed = 0;
        var keyUpgrades = 0;

        for (var i = 0; i < incoming.Count; i++)
        {
            var fresh = incoming[i];
            fresh.BookId = bookId;

            if (matches[i] is not { } match)
            {
                // NEW: insert as "open" (already defaulted on the projected entity).
                _db.BookFindings.Add(fresh);
                continue;
            }

            var prior = match.Row;
            var priorIsUserActed = FindingStatusPartition.IsUserActed(prior.Status);
            if (match.ViaReword)
            {
                rewordFolds++;
                if (priorIsUserActed)
                {
                    rewordFoldsOntoUserActed++;

                    // AUDIT TRAIL: this fuzzy fold is the only path that rewrites a USER-ACTED row's prose, and a
                    // wrong guess attaches the user's decision to text they never read while the old text is lost.
                    // Log the before/after snippets and the score against the bar it had to clear.
                    _logger.LogInformation(
                        "Book review (dedup): book {BookId} ({Lang}) — fuzzy re-wording fold onto USER-ACTED row " +
                        "{RowId} (status '{Status}', score {Score} >= required {Required}). OLD: [{OldDim}] \"{Old}\". " +
                        "NEW: [{NewDim}] \"{New}\".",
                        bookId, lang, prior.Id, prior.Status,
                        match.Score.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                        match.RequiredThreshold.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                        prior.Dimension, SynthesisMergeMap.Snippet(prior.Rationale),
                        fresh.Dimension, SynthesisMergeMap.Snippet(fresh.Rationale));
                }
            }

            // MATCH (any tier — all three mean "this fresh finding IS that row"): preserve the user's Status,
            // refresh content + model + UpdatedAt. The row was already claimed (BY ID) by the matcher, so it is
            // neither offered to another fresh finding nor seen as VANISHED by the delete pass below.
            prior.Dimension = fresh.Dimension;
            prior.Verdict = fresh.Verdict;
            prior.Severity = fresh.Severity;
            prior.Rationale = fresh.Rationale;
            prior.EvidenceJson = fresh.EvidenceJson;

            // A fold whose fresh copy anchors NO chapter onto a row anchoring a REAL one keeps the row's anchors (the
            // anchored side keeps the chapter link) but never its evidence: pairing one copy's quotes with the
            // other's prose would fabricate a finding. The row ALSO keeps its own key, because the primary order is
            // a key input; writing the anchor-less key blanks the anchors on the next build. It cannot collide on
            // the unique index (BookId, Language, DedupKey): tier-major matching leaves such a row a key no incoming
            // finding writes. Full case: docs/BOOK_REVIEW_DECISIONS.md.
            if (match.KeepPriorAnchors)
            {
                // Neither the key nor the anchors move. The key's rationale input goes stale, as on every repaired
                // row; its PRIMARY-ORDER input must not, since BookFindingReconciler.ComparisonOrderOf and the
                // collapser bucket on it.
            }
            else
            {
                // A row's STORED key changes here (every legacy hit, every non-anchor-preserving fuzzy fold).
                // Counted on the write itself, not inferred from the tier.
                if (!string.Equals(prior.DedupKey, fresh.DedupKey, StringComparison.Ordinal))
                    keyUpgrades++;
                prior.DedupKey = fresh.DedupKey; // a no-op on a current-key match; the UPGRADE on a legacy one.
                prior.ChapterAnchorsJson = fresh.ChapterAnchorsJson;
            }

            prior.SuggestedAction = fresh.SuggestedAction;
            prior.BuiltWithModel = fresh.BuiltWithModel;
            // prior.Status intentionally untouched (user decision preserved; "open" stays "open").
            _db.Entry(prior).State = EntityState.Modified; // force UpdatedAt refresh via the override
        }

        // Observability for a pass that SUPPRESSES rows: a silent suppressor is indistinguishable from a bug.
        // UNCONDITIONAL — it must fire when nothing was folded too, so "0 folds" is distinguishable
        // from "this pass never ran".
        _logger.LogInformation(
            "Book review (dedup): book {BookId} ({Lang}) — {Folds} freshly built finding(s) were RE-WORDINGS of an " +
            "existing row and were folded onto it instead of being inserted as duplicate cards; {UserActed} of those " +
            "rows carry a user Status (acknowledged/dismissed/done), which is PRESERVED (the finding is not re-opened).",
            bookId, lang, rewordFolds, rewordFoldsOntoUserActed);

        // UNCONDITIONAL, because it is the migration shim's RETIREMENT CRITERION: once legacyMatches (tier-2 hits)
        // stays 0 across rebuilds, the legacy key can go, and a zero must not look like an unwired counter.
        _logger.LogInformation(
            "Book review (dedup-key migration): book {BookId} ({Lang}) — {LegacyMatches} finding(s) matched via the " +
            "LEGACY (pre-b3) dedup key this build; {KeyUpgrades} existing row(s) had their stored key rewritten in " +
            "place as a result (legacy matches plus fuzzy re-wording folds). Zero legacy matches, sustained across " +
            "rebuilds, is the signal that no row still carries the pre-b3 key and the shim can be retired.",
            bookId, lang, legacyMatches, keyUpgrades);

        // VANISHED rows: delete only those still "open" whose every REAL anchored chapter was reviewed this build;
        // an absence from `incoming` for an unreviewed chapter is a failure artifact, not a retraction. Phantom
        // anchor orders are ignored. Anchor orders are read in memory from ChapterAnchorsJson (not SQL-queryable):
        // EMPTY for a book-wide finding, null when it does not parse (BookFindingReconciler.ChapterOrdersOf).
        foreach (var stale in existing)
        {
            if (matchedExistingIds.Contains(stale.Id))
                continue; // still present (matched on the current OR the legacy key) → handled above
            if (FindingStatusPartition.IsUserActed(stale.Status))
                continue; // acknowledged/dismissed/done (or an unknown member) → preserve the user's decision.
            // Multi-anchor scope, invalid-anchor exclusion and no-anchor rule (measured against
            // the REVIEWABLE set, not the raw chapter set) — see BookFindingReconciler.IsVanishedOpenDeletable.
            if (!BookFindingReconciler.IsVanishedOpenDeletable(
                    BookFindingReconciler.ChapterOrdersOf(stale),
                    reviewedChapterOrders, reviewableChapterOrders, realChapterOrders))
                continue; // a REAL anchored chapter was NOT re-reviewed this build → preserve.
            _db.BookFindings.Remove(stale);
        }

        // UPSERT the HONEST coverage (reviewed/total) into the (BookId, Language) BookReviewCoverage
        // row inside THIS persist step, so both the findings and the coverage commit atomically on the same
        // SaveChanges — and the same detach-on-DbUpdateException hygiene below covers this row too. Reaching here
        // means the build PERSISTED (the caller skips this method on total-failure / no-op / briefs-missing), so
        // a bad build never overwrites a good prior coverage row (the cache-preservation contract).
        var coverage = await _db.BookReviewCoverages
            .FirstOrDefaultAsync(c => c.BookId == bookId && c.Language == lang, ct);
        if (coverage == null)
        {
            _db.BookReviewCoverages.Add(new BookReviewCoverage
            {
                BookId = bookId,
                Language = lang,
                ChaptersReviewed = chaptersReviewed,
                ChaptersTotal = chaptersTotal
            });
        }
        else
        {
            coverage.ChaptersReviewed = chaptersReviewed;
            coverage.ChaptersTotal = chaptersTotal;
            // UpdatedAt is bumped by the SaveChanges override when the entity is Modified.
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // A failed batch (a unique-index violation, a concurrent build racing the same key) must not leave this
            // SCOPED DbContext dirty: the caller reads CountAsync off it and a later SaveChanges would retry the
            // batch. As in BookSummaryService.RunBuildAsync: log, DETACH every queued BookFinding and coverage row,
            // then throw a clean failure. InvalidOperationException is caught too: when rows swap DedupKeys in one
            // SaveChanges (the fuzzy tier's key rewrites can) EF throws "a circular dependency was detected" before
            // any SQL. OperationCanceledException is NOT caught: that would turn a cancellation into a persist failure.
            _logger.LogWarning(ex,
                "Failed to persist BookFinding rows for book {BookId} ({Lang}); detaching the dirty batch", bookId, lang);

            foreach (var entry in _db.ChangeTracker.Entries<BookFinding>().ToList())
            {
                if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                    entry.State = EntityState.Detached;
            }

            foreach (var entry in _db.ChangeTracker.Entries<BookReviewCoverage>().ToList())
            {
                if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                    entry.State = EntityState.Detached;
            }

            throw new InvalidOperationException(
                $"Failed to persist whole-book review findings for book {bookId} ({lang}).", ex);
        }
    }

    /// <summary>
    /// Rolls up the per-dimension keep/improve/cut counts from a set of persisted findings and assigns a
    /// holistic Score label per dimension by a simple, documented rule:
    ///   • "weak"   when cut findings outnumber keep findings (more to remove than to preserve), OR there is
    ///              at least one severity-3 (major) improve/cut finding;
    ///   • "strong" when there are keep findings AND no improve/cut findings (only strengths surfaced);
    ///   • "mixed"  otherwise (the common case: some strengths, some fixable weaknesses).
    /// Only dimensions that produced at least one finding get a score row.
    /// </summary>
    private static List<BookReviewDimensionScore> RollUpScoresFromFindings(IReadOnlyList<BookFinding> findings)
    {
        var scores = new List<BookReviewDimensionScore>();

        foreach (var dimension in Dimensions)
        {
            var inDim = findings.Where(f =>
                string.Equals(f.Dimension, dimension, StringComparison.OrdinalIgnoreCase)).ToList();
            if (inDim.Count == 0)
                continue;

            var keep = inDim.Count(f => string.Equals(f.Verdict, "keep", StringComparison.OrdinalIgnoreCase));
            var improve = inDim.Count(f => string.Equals(f.Verdict, "improve", StringComparison.OrdinalIgnoreCase));
            var cut = inDim.Count(f => string.Equals(f.Verdict, "cut", StringComparison.OrdinalIgnoreCase));

            var hasMajorProblem = inDim.Any(f =>
                f.Severity >= 3 &&
                (string.Equals(f.Verdict, "improve", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(f.Verdict, "cut", StringComparison.OrdinalIgnoreCase)));

            string label;
            if (cut > keep || hasMajorProblem)
                label = "weak";
            else if (keep > 0 && improve == 0 && cut == 0)
                label = "strong";
            else
                label = "mixed";

            scores.Add(new BookReviewDimensionScore
            {
                Dimension = dimension,
                Score = label,
                KeepCount = keep,
                ImproveCount = improve,
                CutCount = cut
            });
        }

        return scores;
    }

    /// <summary>
    /// Reads the book's persisted CHARACTER REGISTER for the review: one <c>AsNoTracking</c> row, ZERO model calls.
    /// Not <c>AnalysisContextService.LoadCharacterRegisterAsync</c>: that method can run the extraction pre-pass,
    /// and a whole-book review must trigger no extraction; it uses the register only if one exists.
    /// <see cref="CharacterRegisterMerge.ForAnalysis"/> applies the same suppression + normalization as the
    /// per-analysis path, so an entry the author struck out is not shown to the model; do not re-derive it here.
    /// A missing bible, blank column or unparseable JSON returns NULL and the review runs without it; the fault is
    /// logged, never the register's content (character names are the author's manuscript).
    /// </summary>
    private async Task<CharacterRegister?> LoadCharacterRegisterForReviewAsync(Guid bookId, CancellationToken ct)
    {
        var json = await _db.BookBibles.AsNoTracking()
            .Where(b => b.BookId == bookId)
            .Select(b => b.CharacterRegisterJson)
            .FirstOrDefaultAsync(ct);

        if (!CharacterRegisterService.TryDeserialize(json, out var stored, out var fault) || stored is null)
        {
            if (fault != null)
                _logger.LogError(
                    fault,
                    "Book review: the character register for book {BookId} could not be parsed; the review runs " +
                    "without character context (it is not failed for this).",
                    bookId);
            return null;
        }

        return CharacterRegisterMerge.ForAnalysis(stored);
    }

    /// <summary>
    /// Returns the assembled book context as the prompt-prefix section, EXACTLY as <see cref="BookContextAssembler"/>
    /// produced it. The assembler's FormatBookBrief already emits the [BOOK_CONTEXT]…[/BOOK_CONTEXT] markers, so do
    /// NOT add a second wrapper: nested markers strand every chapter brief outside the inner block, and only the
    /// model would see it, since the eval harness reads assembly.Text raw. The <c>[BOOK_CHARACTERS]</c> block is
    /// already inside <c>assembledText</c> too.
    /// </summary>
    private static string BuildBookContextSection(string assembledText)
    {
        if (string.IsNullOrWhiteSpace(assembledText))
            return string.Empty;
        return assembledText.Trim() + "\n\n";
    }

    private async Task<Dictionary<int, (Guid Id, string Title)>> LoadChaptersByOrderAsync(
        Guid bookId, CancellationToken ct)
    {
        var chapters = await _db.Chapters
            .AsNoTracking()
            .Where(c => c.BookId == bookId)
            .Select(c => new { c.Id, c.Order, c.Title })
            .ToListAsync(ct);

        // A book should have unique chapter Orders; if two share an Order, the first wins (deterministic).
        var map = new Dictionary<int, (Guid Id, string Title)>();
        foreach (var c in chapters.OrderBy(c => c.Order))
            map.TryAdd(c.Order, (c.Id, c.Title ?? string.Empty));
        return map;
    }

    /// <summary>Cheap probe: does (bookId, lang) have any usable structured briefs (the dense path the
    /// review reads)? Composes the L1 briefs through the SAME freshness gate the assembler uses, without
    /// running any LLM call, so status agrees with what a build would actually find.</summary>
    private async Task<bool> HasUsableBriefsAsync(Guid bookId, string lang, CancellationToken ct)
    {
        // The assembler routes through BookContextAssembler, which itself composes briefs via
        // BookSummaryService. Rather than couple to that internal here, run the same cheap composition probe
        // the assembler uses: a structured assembly with at least one included brief OR a BookBrief.
        var assembly = await _contextAssembler.AssembleAsync(
            bookId, lang, consumingTasks: new[] { AiTaskType.BookReview }, ct);
        return BookContextAssembly.HasUsableBriefs(assembly);
    }
}
