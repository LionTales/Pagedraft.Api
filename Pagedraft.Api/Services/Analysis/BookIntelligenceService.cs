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
/// Book-level intelligence: summarize chapters, build a BookProfile
/// (genre, synopsis, characters, story structure), and answer Q&amp;A.
///
/// Invalidation: a chapter is re-summarized when its row is stale (Chapter.UpdatedAt > ChunkSummary.CreatedAt)
/// or its flat SummaryText is empty. CreatedAt is the flat surface's stamp (the structured surface has
/// StructuredBuiltAt); the structured writer creates the row with a fresh stamp and no flat text, so the stamp
/// alone never proves a flat summary exists. RefreshProfileAsync then rebuilds the whole BookProfile.
/// </summary>
public class BookIntelligenceService
{
    private readonly AppDbContext _db;
    private readonly UnifiedAnalysisService _analysis;
    private readonly BookContextAssembler _bookContextAssembler;
    private readonly IOptions<AiOptions> _aiOptions;
    private readonly IBookEntityProvider _bookEntities;
    private readonly DynamicTermRepairService _dynamicTermRepair;
    private readonly ILogger<BookIntelligenceService> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public BookIntelligenceService(
        AppDbContext db,
        UnifiedAnalysisService analysis,
        BookContextAssembler bookContextAssembler,
        IOptions<AiOptions> aiOptions,
        IBookEntityProvider bookEntities,
        DynamicTermRepairService dynamicTermRepair,
        ILogger<BookIntelligenceService> logger)
    {
        _db = db;
        _analysis = analysis;
        _bookContextAssembler = bookContextAssembler;
        _aiOptions = aiOptions;
        _bookEntities = bookEntities;
        _dynamicTermRepair = dynamicTermRepair;
        _logger = logger;
    }

    /// <summary>
    /// Summarize all chapters of the book. Skips chapters that already have
    /// a fresh (non-stale) ChunkSummary.
    /// </summary>
    public Task SummarizeChaptersAsync(Guid bookId, string language, CancellationToken ct = default)
        => SummarizeChaptersCoreAsync(bookId, language, ct);

    /// <summary>
    /// What one chapter's batched summarization produced. The pre-/post-repair pair lets a deterministic test
    /// assert that nothing outside the repaired spans changed. It is a return value and is never logged: the
    /// repair layer logs no run text.
    /// </summary>
    /// <param name="RepairFaulted">
    /// True when the repair pass threw for this chapter and the un-repaired text was persisted as the
    /// fail-safe; the other chapters are unaffected.
    /// </param>
    /// <param name="SummarizedAt">
    /// Captured in phase 1 just before this chapter's model call; written to <see cref="ChunkSummary.CreatedAt"/>
    /// in phase 3. Not the persist time, minutes later: a chapter edited during the pass would read fresh and
    /// keep its pre-edit summary forever. Before the call, so an edit landing mid-call still leaves it stale.
    /// </param>
    internal sealed record ChapterSummaryOutcome(
        Guid ChapterId,
        string PreRepairSummary,
        string PersistedSummary,
        bool RepairFaulted,
        DateTimeOffset SummarizedAt);

    /// <summary>Why a chapter was skipped in phase 1, before any model call. Three structurally different
    /// guards feed the same list, and a test asserting on the list alone cannot tell which one fired - this
    /// carries the reason so it can.</summary>
    internal enum ChapterSkipReason
    {
        /// <summary>The chapter's ContentText is empty or whitespace-only.</summary>
        NoContent,

        /// <summary>The existing summary row is fresh: it ALREADY CARRIES a flat SummaryText and its
        /// CreatedAt is at/after Chapter.UpdatedAt (both halves, because the row is shared with the
        /// structured writer, which creates it with a NOW stamp and an empty flat surface).</summary>
        Fresh,

        /// <summary>Clobber guard: the existing row's SummaryUserEdited is set.</summary>
        UserEdited,

        /// <summary>
        /// The clobber guard fired at the PHASE 3 RE-CHECK, not in phase 1 - the row was
        /// clean when this chapter was picked up and the user edited it (PUT .../summary) WHILE the batch was
        /// running. Deliberately a DISTINCT reason from <see cref="UserEdited"/>, because the two differ in
        /// cost and in what they say about the pass: a phase-1 skip paid for NO model call, whereas this
        /// chapter was fully summarized AND repaired and then deliberately not persisted. Folding them into
        /// one value would make "skipped == cost nothing" (asserted by the batching tests) ambiguous.
        /// </summary>
        UserEditedDuringPass
    }

    /// <summary>One chapter that this pass left alone, and why. Most reasons are decided in phase 1 before
    /// any model call; <see cref="ChapterSkipReason.UserEditedDuringPass"/> is decided at the phase 3
    /// re-check, after the work was already done.</summary>
    internal sealed record SkippedChapter(Guid ChapterId, ChapterSkipReason Reason);

    /// <summary>Outcome of one batched <see cref="SummarizeChaptersAsync"/> pass. Test seam; see
    /// <see cref="ChapterSummaryOutcome"/>.</summary>
    /// <param name="Summarized">
    /// The chapters whose summary this pass actually PERSISTED. A chapter that was summarized and repaired
    /// but then withheld by the phase 3 re-check is NOT here - it is in <paramref name="Skipped"/>
    /// as <see cref="ChapterSkipReason.UserEditedDuringPass"/>. Every member carries a
    /// <see cref="ChapterSummaryOutcome.PersistedSummary"/>, so listing a withheld chapter here would make
    /// that field a lie, and every consumer reads this list as "what this pass wrote".
    /// </param>
    internal sealed record ChapterSummaryBatchOutcome(
        IReadOnlyList<ChapterSummaryOutcome> Summarized,
        IReadOnlyList<SkippedChapter> Skipped);

    /// <summary>
    /// The body of <see cref="SummarizeChaptersAsync"/>. Chapters run in checkpoint windows of K
    /// (Ai:AnalysisRepair.SummaryBatchWindowChapters, default 10), each in three phases: summarize every eligible
    /// chapter with the repair deferred, one repair pass, one SaveChanges. Summarization (qwen3.5:9b) and
    /// TermRepair (gemma4:12b) are different models, so on an OLLAMA_MAX_LOADED_MODELS=1 host the repair model
    /// loads at most once per window, not once per leaking chapter (docs/ANALYSIS_OUTPUT_REPAIR.md section 19.3).
    /// Repair calls are deferred, never merged across chapters: each foreign run keeps its own span-scoped call.
    ///
    /// A window persists only after its own repair pass (un-repaired prose is never written), and each committed
    /// window is durable, so a retry after an abort makes progress. K at or above the chapter count is a single
    /// commit. Summaries return to their chapter by ChapterId, never by index or content (the repair rewrites it).
    /// </summary>
    internal async Task<ChapterSummaryBatchOutcome> SummarizeChaptersCoreAsync(
        Guid bookId, string language, CancellationToken ct = default)
    {
        // Persist the flat summary under the NORMALIZED locale (e.g. "en-US" → "en"), the SAME key the
        // structured path (ChapterBriefService) and the BookContextAssembler read by. Storing the raw request
        // value here is what let the assembler's exact-match selection skip the summary and degrade to raw
        // chapter text. Normalize is idempotent for already-normalized values (e.g. "he" → "he").
        var lang = BaselineLanguageResolver.Normalize(language);

        var chapters = await _db.Chapters
            .Where(c => c.BookId == bookId)
            .OrderBy(c => c.Order)
            .ToListAsync(ct);

        if (chapters.Count == 0)
            throw new InvalidOperationException("Book has no chapters.");

        var existingSummaries = await _db.Set<ChunkSummary>()
            .Where(cs => cs.BookId == bookId)
            .ToDictionaryAsync(cs => cs.ChapterId, ct);

        // Checkpoint windows.
        // The chapters are already ordered by Order, and Chunk PARTITIONS them, so no chapter appears in two
        // windows and the whole book is still covered exactly once. Each window is an independent
        // summarize -> repair -> persist unit, run in order; a fault in window N leaves windows 0..N-1
        // committed and the freshness guard then makes the retry skip them.
        var windowSize = ResolveSummaryBatchWindow();
        var persistedAll = new List<ChapterSummaryOutcome>(chapters.Count);
        var skipped = new List<SkippedChapter>();

        foreach (var window in chapters.Chunk(windowSize))
        {
            var windowPersisted = await SummarizeOneWindowAsync(
                bookId, lang, language, window, existingSummaries, skipped, ct);
            persistedAll.AddRange(windowPersisted);
        }

        return new ChapterSummaryBatchOutcome(persistedAll, skipped);
    }

    /// <summary>
    /// How many chapters form ONE checkpoint window. Reads
    /// <see cref="AnalysisRepairOptions.SummaryBatchWindowChapters"/>, falling back to the class default when
    /// the whole <c>Ai:AnalysisRepair</c> section is absent (which is the shape every programmatic/test
    /// construction takes). A non-positive configured value is CLAMPED to the default rather than treated as
    /// "no windowing" - mirroring the Ollama TimeoutMinutes idiom (ProviderTimeoutResolver, wired in Program.cs) - because "unwindowed" is
    /// expressible as a large number, whereas a stray 0 must not silently restore the all-or-nothing persist
    /// this setting exists to bound.
    /// </summary>
    private int ResolveSummaryBatchWindow()
    {
        var configured = _aiOptions.Value.AnalysisRepair?.SummaryBatchWindowChapters
                         ?? AnalysisRepairOptions.DefaultSummaryBatchWindowChapters;
        return configured > 0 ? configured : AnalysisRepairOptions.DefaultSummaryBatchWindowChapters;
    }

    /// <summary>
    /// The three phases for ONE checkpoint window. Its phase 3 persist runs only after its own phase 2
    /// repair, so un-repaired prose is never written, not even transiently.
    /// </summary>
    /// <param name="lang">The NORMALIZED locale actually written to the row.</param>
    /// <param name="language">The RAW caller-supplied locale, passed on to the analysis layer unchanged
    /// (it resolves the prompt/expected-script from it); do not substitute <paramref name="lang"/> here.</param>
    /// <param name="existingSummaries">The pass-wide phase-1 snapshot of the book's ChunkSummary rows, shared
    /// by every window. Windows PARTITION the chapters, so no two windows read the same entry.</param>
    /// <param name="skipped">The pass-wide skip list, appended to by every window.</param>
    /// <returns>The chapters this window actually PERSISTED.</returns>
    private async Task<List<ChapterSummaryOutcome>> SummarizeOneWindowAsync(
        Guid bookId,
        string lang,
        string language,
        IReadOnlyList<Chapter> chapters,
        Dictionary<Guid, ChunkSummary> existingSummaries,
        List<SkippedChapter> skipped,
        CancellationToken ct)
    {
        // Phase 1: summarize every eligible chapter in this window, repair DEFERRED.
        // Both skip guards are evaluated BEFORE the chapter is summarized, in the
        // same order, so a fresh or user-edited row still costs zero model calls.
        var pending = new List<(
            Guid ChapterId, UnifiedAnalysisService.DeferredRepairRawRun Raw, DateTimeOffset SummarizedAt)>();

        foreach (var chapter in chapters)
        {
            var text = chapter.ContentText?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                skipped.Add(new SkippedChapter(chapter.Id, ChapterSkipReason.NoContent));
                continue;
            }

            // Fresh needs a non-blank SummaryText as well as the stamp: CreatedAt is a row-level column and the
            // row has two writers. ChapterBriefService inserts it for the structured brief with SummaryText empty
            // (stamped now on save), and its language-flip guard blanks a stale-locale SummaryText for this path
            // to rebuild. Same rule as ChapterBriefService.IsFresh (IsUsable(StructuredJson)) and the blank filter
            // in BookContextAssembler. The clobber guard below is unaffected: a user-edited row is never blank
            // (UpdateChapterSummary rejects blank text; the flip resets the flag with the text).
            if (existingSummaries.TryGetValue(chapter.Id, out var existing) &&
                existing.CreatedAt >= chapter.UpdatedAt &&
                !string.IsNullOrWhiteSpace(existing.SummaryText))
            {
                _logger.LogDebug("Chapter {ChapterId} summary is fresh, skipping", chapter.Id);
                skipped.Add(new SkippedChapter(chapter.Id, ChapterSkipReason.Fresh));
                continue;
            }

            // Clobber guard: the user has manually edited THIS chapter's flat SummaryText, which is
            // their own authoritative understanding of the chapter. The automatic re-summary must NOT silently
            // overwrite it — even when the chapter text changed and the AI freshness check above would
            // otherwise re-run. Skip the row; a deliberate overwrite is only reachable through the explicit
            // re-derive action the user triggers (which consumes the edit rather than discarding it). This is
            // logged at WARN so a skipped re-summary is never silent.
            if (existing != null && existing.SummaryUserEdited)
            {
                _logger.LogWarning(
                    "Chapter {ChapterId} flat summary is user-edited; skipping automatic re-summary to " +
                    "preserve the user's manual edit (re-derive must be user-triggered).", chapter.Id);
                skipped.Add(new SkippedChapter(chapter.Id, ChapterSkipReason.UserEdited));
                continue;
            }

            _logger.LogInformation("Summarizing chapter {Title} ({Id})", chapter.Title, chapter.Id);

            // The FRESHNESS STAMP is taken HERE - anchored to this chapter's own summarize time, not
            // to the batch's persist time - and carried to phase 3 below. Taken BEFORE the model call on
            // purpose: an edit that lands while the call is in flight must leave the stamp STALE relative to
            // Chapter.UpdatedAt so the next pass re-summarizes. A stamp taken after the call (or, worse, at
            // persist time) would be NEWER than that edit and would silently classify the chapter fresh
            // forever, pinning it to a summary of text the user has already replaced.
            var summarizedAt = DateTimeOffset.UtcNow;

            // Pass the REAL bookId — the raw seam feeds it to the repair layer's per-book proper-noun
            // LEAVE set, so this book's own character/place names are spared in the summary we persist below.
            var raw = await _analysis.RunRawDeferredRepairAsync(
                text, AnalysisType.Summarization, null, language, bookId, ct);

            // Buffered in memory, keyed by the chapter's own id. Summaries are ~1 KB, so even an 80-chapter
            // book is trivial to hold.
            pending.Add((chapter.Id, raw, summarizedAt));
        }

        // Phase 2: ONE repair pass.
        var outcomes = new List<ChapterSummaryOutcome>(pending.Count);
        foreach (var (chapterId, raw, summarizedAt) in pending)
        {
            string repaired;
            var faulted = false;
            try
            {
                repaired = await _analysis.CompleteDeferredRepairAsync(raw, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Per-chapter fail-safe: a fault leaves THIS chapter un-repaired and must not cost the rest of
                // the window, which is still unpersisted. The repair layers below already swallow everything,
                // cancellation included, so only seams outside them reach here (the `_aiOptions.Value` read at
                // the top of ApplyAnalysisRepairAsync, and LineEdit's ResultText re-derivation).
                // The filter tests the token, not the type: HttpClient raises its own timeout as
                // TaskCanceledException, which must degrade one chapter, not abort the window. When OUR ct is
                // cancelled the exception propagates and this window's phase 3 never runs.
                // Known gap: a cancel inside a repair call is swallowed below, so the window runs on and aborts
                // only at phase 3's SaveChangesAsync(ct). Those catches stay: RunAsync, streaming and chunked
                // LineEdit rely on the repair layer never throwing.
                _logger.LogWarning(ex,
                    "Batched summary repair threw for chapter {ChapterId}; persisting the un-repaired " +
                    "summary for this chapter and continuing with the rest (fail-safe).", chapterId);
                repaired = raw.UnrepairedText;
                faulted = true;
            }

            outcomes.Add(new ChapterSummaryOutcome(
                chapterId, raw.UnrepairedText, repaired, faulted, summarizedAt));
        }

        // Phase 3: persist this window. The row is shared with the structured writer (ChapterBriefService owns
        // StructuredJson / StructuredBuiltAt / BuiltWithModel) and the user-edit writer (SummaryUserEdited /
        // SummaryUserEditedAt); this path writes only SummaryText, Language and CreatedAt.
        //
        // CreatedAt is the chapter's own summarize time (outcome.SummarizedAt), never now: a chapter edited during
        // the pass would otherwise get CreatedAt > UpdatedAt and read fresh forever. The earlier stamp costs at most
        // one redundant re-summary; the structured surfaces gate on StructuredBuiltAt, not CreatedAt.
        //
        // The clobber guard is re-checked against the DB: the phase-1 read is minutes old and ChunkSummary has no
        // concurrency token, so writing over a mid-pass UpdateChapterSummary would lose the user's text and leave
        // SummaryUserEdited true over machine text. AsNoTracking, because a tracking query returns the stale
        // tracked instances. Preferring the DB loses nothing of ours: the tracked entities carry no pending change
        // yet, and EF updates only the three modified flat columns.
        var persisted = new List<ChapterSummaryOutcome>(outcomes.Count);
        if (outcomes.Count > 0)
        {
            var outcomeChapterIds = outcomes.Select(o => o.ChapterId).ToList();
            var liveRows = await _db.Set<ChunkSummary>()
                .AsNoTracking()
                .Where(cs => cs.BookId == bookId && outcomeChapterIds.Contains(cs.ChapterId))
                .ToDictionaryAsync(cs => cs.ChapterId, ct);

            foreach (var outcome in outcomes)
            {
                // Correlation by ENTITY IDENTITY: the buffered ChapterId keys the existing-row lookup. No
                // index, no ordering, no content match.
                liveRows.TryGetValue(outcome.ChapterId, out var live);

                if (live is { SummaryUserEdited: true })
                {
                    // Same guard, same WARN as phase 1 - the user edited this chapter DURING the pass. The
                    // summary + repair are discarded: they describe text the user has since spoken for, and
                    // their cost is already sunk. Never silent.
                    _logger.LogWarning(
                        "Chapter {ChapterId} flat summary was user-edited WHILE this batch was running; " +
                        "discarding the batch's summary for it to preserve the user's manual edit " +
                        "(re-derive must be user-triggered).", outcome.ChapterId);
                    skipped.Add(new SkippedChapter(outcome.ChapterId, ChapterSkipReason.UserEditedDuringPass));
                    continue;
                }

                // THE INSERT-BRANCH MIRROR. A chapter with no row in phase 1 can have one by now: the
                // PUT-summary path INSERTS a row (BooksController.UpdateChapterSummary, the row == null
                // branch) for a chapter that was never summarized. ChunkSummary has a UNIQUE index on
                // (BookId, ChapterId) - AppDbContext.cs, modelBuilder.Entity<ChunkSummary> - so a blind Add
                // here would fail the whole SaveChanges and lose the ENTIRE batch, not just this chapter.
                // A user-created row is caught by the guard above; a row created by the STRUCTURED writer
                // (ChapterBriefService) is not user-edited and correctly takes the update branch below, since
                // the flat surface it left empty is exactly what this pass produces.
                var existing = existingSummaries.GetValueOrDefault(outcome.ChapterId);
                if (existing == null && live != null)
                    existing = await _db.Set<ChunkSummary>().FindAsync(new object?[] { live.Id }, ct);

                if (existing != null)
                {
                    existing.SummaryText = outcome.PersistedSummary;
                    existing.Language = lang;
                    existing.CreatedAt = outcome.SummarizedAt;
                }
                else
                {
                    _db.Set<ChunkSummary>().Add(new ChunkSummary
                    {
                        BookId = bookId,
                        ChapterId = outcome.ChapterId,
                        SummaryText = outcome.PersistedSummary,
                        Language = lang,
                        // EXPLICIT on the insert too. Left unset, AppDbContext.SaveChangesAsync stamps an
                        // Added ChunkSummary with UtcNow at PERSIST time, the persist-time stamp phase 3
                        // must avoid. The override defers to a caller-supplied value, so a brand-new row
                        // gets the same summarize-time anchor an updated row does.
                        CreatedAt = outcome.SummarizedAt
                    });
                }

                persisted.Add(outcome);
            }
        }

        // Gated on what was actually WRITTEN, not on what was summarized: a window whose every outcome was
        // withheld by the re-check above must issue no SaveChanges at all, exactly like an all-skipped window.
        //
        // THIS IS THE CHECKPOINT. It runs per window, AFTER the window's own phase 2, so the two
        // properties hold together: nothing un-repaired is ever persisted, AND the chapters completed so far
        // survive an abort of a later window. Deliberately NOT deferred to a single save at the end of the
        // pass.
        if (persisted.Count > 0)
            await _db.SaveChangesAsync(ct);

        return persisted;
    }

    /// <summary>
    /// Build a complete BookProfile from chapter summaries.
    /// Runs BookOverview, Synopsis, CharacterAnalysis, and StoryAnalysis prompts
    /// against the concatenated summaries.
    /// </summary>
    public async Task<BookProfile> BuildBookProfileAsync(Guid bookId, string language, CancellationToken ct = default)
    {
        // Route through the SHARED budget-aware assembler. The assembler prefers the dense structured BookBrief +
        // ChapterBriefs and degrades to a budget-guarded flat-summary concat when no briefs are built yet;
        // either way it stays within the NumCtx-derived budget and logs anything it drops.
        // Budget the assembly to the SMALLEST window across the tasks that consume this SAME text below:
        // BookOverview / CharacterAnalysis / StoryAnalysis route to LinguisticAnalysis and Synopsis to
        // Summarization, so the context must fit whichever has the tighter num_ctx (budgeting against
        // Summarization alone could overflow the LinguisticAnalysis window when it is configured smaller).
        var assembly = await _bookContextAssembler.AssembleAsync(
            bookId, language,
            new[] { AiTaskType.LinguisticAnalysis, AiTaskType.Summarization }, ct);
        var concatenated = assembly.Text;
        if (string.IsNullOrWhiteSpace(concatenated))
            throw new InvalidOperationException("No chapter summaries found. Run SummarizeChaptersAsync first.");

        _logger.LogInformation(
            "Building book profile for {BookId} (structuredBriefs={Used}, dropped={Dropped}/{Budget}t)",
            bookId, assembly.UsedStructuredBriefs, assembly.DroppedCount, assembly.BudgetTokens);

        // Pass the REAL bookId on every raw run (same seam parity as SummarizeChaptersAsync above).
        var overviewTask = _analysis.RunRawAsync(concatenated, AnalysisType.BookOverview, null, language, bookId, ct);
        var synopsisTask = _analysis.RunRawAsync(concatenated, AnalysisType.Synopsis, null, language, bookId, ct);
        var charsTask = _analysis.RunRawAsync(concatenated, AnalysisType.CharacterAnalysis, null, language, bookId, ct);
        var storyTask = _analysis.RunRawAsync(concatenated, AnalysisType.StoryAnalysis, null, language, bookId, ct);

        await Task.WhenAll(overviewTask, synopsisTask, charsTask, storyTask);

        var overview = TryDeserialize<BookOverviewResult>(overviewTask.Result);
        var profile = await GetOrCreateProfile(bookId, ct);

        profile.Genre = overview?.Genre;
        profile.SubGenre = overview?.SubGenre;
        profile.TargetAudience = overview?.TargetAudience;
        profile.LiteratureLevel = overview?.LiteratureLevel;
        profile.LanguageRegister = overview?.LanguageRegister;
        profile.Synopsis = synopsisTask.Result;

        // RunRawAsync's repair layer is a no-op for CharacterAnalysis / StoryAnalysis, so their JSON is repaired
        // here (RepairStructuredProfileJsonAsync). Only these two need it: Synopsis is repaired on the RunRawAsync
        // seam, and BookOverview.Summary is never persisted (only the five label fields above are). Awaited in
        // sequence, not Task.WhenAll: the dynamic stage's model calls are served one at a time on a single GPU.
        var repairCfg = _aiOptions.Value.AnalysisRepair;
        profile.CharactersJson = await RepairStructuredProfileJsonAsync<CharacterAnalysisResult>(
            charsTask.Result, language, AnalysisType.CharacterAnalysis, repairCfg, RepairableFields.For,
            bookId, _logger, ct);
        profile.StoryStructureJson = await RepairStructuredProfileJsonAsync<StoryAnalysisResult>(
            storyTask.Result, language, AnalysisType.StoryAnalysis, repairCfg, RepairableFields.For,
            bookId, _logger, ct);

        profile.Language = language;
        profile.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(ct);

        // This build just PRODUCED a harvest source for the per-book proper-noun LEAVE set —
        // BookProfile.CharactersJson (a serialized CharacterAnalysisResult). Without this invalidation the
        // ordinary production sequence defeats that source outright: the first chapter analysis on a fresh book
        // builds the entity set from the manuscript alone (no character names exist yet), and the names this
        // build persists would never enter the set. Drop the cached set so the NEXT analysis rebuilds it with
        // this book's character names in it — a name the set fails to spare is a name the repair model rewrites.
        // Invalidate is non-throwing by contract, so it can never break the profile persist above.
        _bookEntities.Invalidate(bookId);

        _logger.LogInformation("Book profile built for {BookId}", bookId);
        return profile;
    }

    /// <summary>
    /// Re-summarize stale chapters, then rebuild the profile. Safe to call twice, never free: the summarize
    /// step skips fresh chapters, but <see cref="BuildBookProfileAsync"/> has no freshness gate and re-issues
    /// its four whole-book model calls every time.
    ///
    /// Not safe to run concurrently with itself for one book: ChunkSummary (BookId, ChapterId) and BookProfile
    /// (BookId) are unique-indexed and written read-then-add with no transaction, so overlapping passes collide
    /// and one loses a checkpoint window of work. Callers serialize; the HTTP path uses
    /// <see cref="BookProfileBuildCoordinator"/>.
    /// </summary>
    public async Task<BookProfile> RefreshProfileAsync(Guid bookId, string language, CancellationToken ct = default)
    {
        await SummarizeChaptersAsync(bookId, language, ct);
        return await BuildBookProfileAsync(bookId, language, ct);
    }

    /// <summary>
    /// Answer a question about the book using chapter summaries as context.
    /// Persists the result as an AnalysisResult with Scope=Book, Type=QA.
    /// </summary>
    public async Task<AnalysisResult> AskAsync(Guid bookId, string question, string language, CancellationToken ct = default)
    {
        // Budget-aware assembly (shared path). The question
        // is appended AFTER the budgeted context, so the context can never push total input past the model
        // window on its own (the assembler already capped it). Anything dropped is logged in the assembler.
        // Budget to the QA route's task (GenericChat), whose window can be smaller than Summarization's
        // — and the appended question + the generated answer must still fit alongside the context.
        var assembly = await _bookContextAssembler.AssembleAsync(
            bookId, language, new[] { AiTaskType.GenericChat }, ct);
        var summaries = assembly.Text;
        if (string.IsNullOrWhiteSpace(summaries))
            throw new InvalidOperationException("No chapter summaries found. Run SummarizeChaptersAsync first.");

        var inputText = $"{summaries}\n\n---\nשאלה / Question:\n{question}";

        return await _analysis.RunWithInputAsync(
            AnalysisScope.Book,
            AnalysisType.QA,
            bookId,
            chapterId: null,
            sceneId: null,
            inputText,
            language,
            ct);
    }

    private async Task<BookProfile> GetOrCreateProfile(Guid bookId, CancellationToken ct)
    {
        var existing = await _db.Set<BookProfile>().FirstOrDefaultAsync(p => p.BookId == bookId, ct);
        if (existing != null) return existing;

        var profile = new BookProfile { BookId = bookId };
        _db.Set<BookProfile>().Add(profile);
        return profile;
    }

    private static T? TryDeserialize<T>(string content) where T : class
    {
        try
        {
            var json = ExtractJson(content);
            if (json == null) return null;
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Two-stage repair (glossary, then dynamic span-scoped) of the profile's CharacterAnalysis /
    /// StoryAnalysis JSON. Both are generated through <see cref="UnifiedAnalysisService.RunRawAsync"/> with
    /// <c>structuredJson: null</c>, where the shared repair layer is a no-op, so this hook applies both stages to
    /// the persisted JSON in the shape of <c>BookReviewService</c>'s engine hook (<c>ApplyGlossaryToFindings</c>,
    /// then <c>GetEntitiesAsync</c> + <c>RepairFindingsAsync</c>) rather than a third shape.
    ///
    /// It adds no GPU-swap surface: both types route to <see cref="AiTaskType.LinguisticAnalysis"/> (gemma4:12b),
    /// the model <c>Ai:FeatureModels:TermRepair</c> resolves, so a repair costs no cross-model load on an
    /// <c>OLLAMA_MAX_LOADED_MODELS=1</c> host. Synopsis is repaired upstream on the RunRawAsync seam, where the
    /// swap is the accepted cost in <c>docs/ANALYSIS_OUTPUT_REPAIR.md</c> sections 4.2 and 19.4.
    ///
    /// Gates: <see cref="AnalysisRepairGate.Evaluate"/> for the layer, then the shared
    /// <see cref="AnalysisRepairModeExtensions.RunsGlossary"/> / <see cref="AnalysisRepairModeExtensions.RunsDynamic"/>
    /// predicates for the mode, never a longhand copy. Fail-safe: a closed gate, an unparseable payload or any
    /// fault returns the raw string, so this never breaks the profile build.
    /// </summary>
    private async Task<string> RepairStructuredProfileJsonAsync<T>(
        string rawResult,
        string language,
        AnalysisType type,
        AnalysisRepairOptions? cfg,
        Func<T, IReadOnlyList<RepairableField>> accessorsOf,
        Guid bookId,
        ILogger logger,
        CancellationToken ct) where T : class
    {
        // Layer gate: a null block, Enabled=false, or a non-empty PerType map that excludes this type stores
        // the raw model output verbatim. Logged at Debug (a gated-out type is a normal steady state), as ONE
        // line naming both stages so a closed gate never reads as "only the dynamic stage was skipped".
        var gateReason = AnalysisRepairGate.Evaluate(cfg, type.ToString());
        if (gateReason != AnalysisRepairGateReason.Allowed)
        {
            logger.LogDebug(
                "AnalysisRepair: type={Type} gate closed ({Reason}); skipping BOTH the glossary and the dynamic " +
                "(span-scoped) stage for book {BookId} ({Lang}) and storing un-repaired raw JSON",
                type, gateReason, bookId, language);
            return rawResult;
        }

        // repairMode defaults to Off when the block is null (unreachable here — a null block already closed the
        // gate above — but kept identical to BookReviewService so the two hooks read the same).
        var repairMode = cfg?.Mode ?? AnalysisRepairMode.Off;

        try
        {
            // Fence-tolerant deserialize (ExtractJson skips a leading ```json fence). Unparseable -> keep raw.
            var parsed = TryDeserialize<T>(rawResult);
            if (parsed is null)
                return rawResult;

            // The whitelisted prose accessors, built ONCE and shared by both stages: every RepairableField
            // Get/Set closes over `parsed`, so the dynamic stage below reads whatever the glossary wrote.
            var fields = accessorsOf(parsed);

            // STAGE 1: deterministic glossary.
            // Mirrors BookReviewService 5b. RepairFields is itself Hebrew-gated + guard-gated (a clean field is
            // byte-identical at zero cost; a null collection/element is never walked). NO model call.
            if (repairMode.RunsGlossary())
            {
                GlossaryRepairPass.RepairFields(fields, language);
            }

            // STAGE 2: dynamic span-scoped repair.
            // Mirrors BookReviewService 5c. The per-book proper-noun LEAVE set is fetched LAZILY, ONLY inside
            // this gate, so the rollback Mode=Glossary/Off never touches the provider. Passing the analysis
            // `language` (not the book's stored language) keeps harvest direction and classifier script in
            // agreement BY CONSTRUCTION — the same property BookReviewService relies on.
            if (repairMode.RunsDynamic())
            {
                var bookEntities = await _bookEntities.GetEntitiesAsync(bookId, language, ct).ConfigureAwait(false);
                var dynamicResult = await _dynamicTermRepair.RepairFieldsAsync(
                    fields,
                    DynamicTermRepairService.ExpectedScriptForLanguage(language),
                    language,
                    bookEntities,
                    ct).ConfigureAwait(false);

                // SURFACE the fault instead of discarding it: RepairFieldsAsync is non-throwing by contract and
                // reports what it swallowed through Fault, so dropping it here would make an always-on layer ship
                // failures silently (the fail-safe-swallow defect class). The prose it returned is already the
                // fail-safe original, so this is observability only — never a reason to abandon the repaired JSON.
                if (dynamicResult.Fault is not null)
                {
                    logger.LogWarning(dynamicResult.Fault,
                        "Book profile dynamic repair reported a fault for type={Type} book {BookId} ({Lang}); " +
                        "the affected span(s) kept their ORIGINAL text (fail-safe). fieldsScanned={Scanned} " +
                        "fieldsChanged={Changed} runsFlagged={Flagged} runsRepaired={Repaired} runsReverted={Reverted}",
                        type, bookId, language, dynamicResult.FieldsScanned, dynamicResult.FieldsChanged,
                        dynamicResult.RunsFlagged, dynamicResult.RunsRepaired, dynamicResult.RunsReverted);
                }

                if (dynamicResult.FieldsChanged > 0)
                {
                    logger.LogInformation(
                        "Book profile dynamic repair: cleaned foreign-script leaks in {Changed} of {Scanned} " +
                        "prose field(s) for type={Type} book {BookId} ({Lang}).",
                        dynamicResult.FieldsChanged, dynamicResult.FieldsScanned, type, bookId, language);
                }
            }

            // Reserialize to CLEAN JSON (also strips the model's markdown fence so the FE JSON.parse succeeds).
            // Done whenever the LAYER gate is open, including under Mode=Off — the fence strip is what keeps the
            // FE's bare JSON.parse working, and making it conditional on a stage having run would turn the
            // documented Mode=Off kill-switch into an FE-breaking change.
            return JsonSerializer.Serialize(parsed, JsonOpts);
        }
        catch (Exception ex)
        {
            // FAIL-SAFE: a repair/serialize fault must NEVER break the profile build. Keep the raw string.
            // Covers the glossary stage, the entity fetch, the reserialize — and, belt-and-braces, an
            // unforeseen throw out of the dynamic stage (which is non-throwing by contract).
            logger.LogWarning(ex,
                "Book profile repair threw for type={Type} ({Lang}); storing un-repaired raw JSON (fail-safe).",
                type, language);
            return rawResult;
        }
    }

    private static string? ExtractJson(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var start = content.IndexOf('{');
        if (start < 0) return null;
        int depth = 0;
        bool inString = false, escape = false;
        for (int i = start; i < content.Length; i++)
        {
            char c = content[i];
            if (escape) { escape = false; continue; }
            if (c == '\\' && inString) { escape = true; continue; }
            if (c == '"') { inString = !inString; continue; }
            if (inString) continue;
            if (c == '{') depth++;
            else if (c == '}') depth--;
            if (depth == 0) return content[start..(i + 1)];
        }
        return null;
    }
}
