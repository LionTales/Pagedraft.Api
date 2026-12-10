using Pagedraft.Api.Models;

namespace Pagedraft.Api.Models.Dtos;

/// <summary>Response for async analysis job start. The jobId can be used with analysis-progress and analysis-jobs endpoints.</summary>
public record StartAnalysisJobResponse(
    Guid JobId,
    string AnalysisType,
    string Scope);

/// <summary>
/// One in-flight (non-terminal) chapter/scene analysis job for a book, returned by
/// <c>GET api/books/{bookId}/active-analysis-jobs</c>. Covers Proofread and LineEdit jobs started via
/// <c>POST .../analysis-jobs</c>; book-level jobs (style-baseline, summary, review) are excluded.
///
/// JSON casing is the System.Text.Json default (camelCase): jobId, analysisType, scope, chapterId,
/// sceneId, status, estimatedCompletionPercent, message, lastUpdatedUtc.
///
/// Semantics: survives a BROWSER refresh (the API process keeps running) but NOT an API restart
/// (in-memory singleton, 30-min TTL) — identical to how book-level builds already behave.
/// </summary>
public record AnalysisJobSummaryDto(
    Guid JobId,
    string AnalysisType,
    string Scope,
    Guid? ChapterId,
    Guid? SceneId,
    string Status,
    int EstimatedCompletionPercent,
    string Message,
    DateTimeOffset LastUpdatedUtc);

/// <summary>
/// Response for POST .../style-baseline/build. The jobId is pollable via the existing
/// analysis-progress endpoint so the FE reuses analysis-progress.service. NoOp is true when the
/// baseline was already up to date (nothing rebuilt).
/// </summary>
public record StartStyleBaselineBuildResponse(
    Guid? JobId,
    string Language,
    bool NoOp,
    bool Ready,
    int BuiltChapters,
    int TotalChapters,
    int StaleCount);

/// <summary>
/// Response for GET .../style-baseline — coverage + freshness of the cached book style baseline.
/// JSON casing follows the System.Text.Json default (camelCase) used across the analysis DTOs:
/// totalChapters, builtChapters, staleCount, hasBaseline, ready, lastUpdatedAt,
/// builtWithDifferentModel, activeBuildJobId, chaptersToBuild, estimatedSeconds, estimatedUsd.
/// </summary>
public record BookStyleBaselineStatusDto(
    Guid BookId,
    string Language,
    int TotalChapters,
    int BuiltChapters,
    int StaleCount,
    bool HasBaseline,
    bool Ready,
    DateTimeOffset? LastUpdatedAt,
    // Cross-model cache-safety signal for the FE warning. The server compares the model the cached
    // baseline was built with against the one now configured for LinguisticAnalysis and sends only the
    // VERDICT: true when a baseline exists and the two differ (rebuild advisable). The two model names
    // themselves stay server-side - model identity is internal IP, and the FE warning names no model.
    bool BuiltWithDifferentModel,
    // jobId of an in-progress build for (bookId, language), so a reload / second tab can reattach
    // to its progress; null when no build is running.
    Guid? ActiveBuildJobId,
    // Build estimate fields consumed by the FE consent prompt.
    int ChaptersToBuild,
    int EstimatedSeconds,
    decimal? EstimatedUsd);

/// <summary>POST .../style-baseline/build request body.</summary>
public record BuildStyleBaselineRequest(string? Language = "he");

/// <summary>
/// Response for POST .../summary/build. Mirrors <see cref="StartStyleBaselineBuildResponse"/> so the FE
/// reuses the same async-job handling. The jobId is pollable via GET summary/progress/{jobId}; NoOp is
/// true when the summary was already up to date (nothing rebuilt).
/// </summary>
public record StartBookSummaryBuildResponse(
    Guid? JobId,
    string Language,
    bool NoOp,
    bool Ready,
    int BuiltChapters,
    int TotalChapters,
    int StaleCount);

/// <summary>
/// Response for GET .../summary: coverage and freshness of the cached L2 book summary (BookBrief) rollup.
/// JSON casing is the System.Text.Json default (camelCase), as in <see cref="BookStyleBaselineStatusDto"/>:
/// totalChapters, builtChapters, staleCount, hasSummary, ready, lastUpdatedAt, builtWithDifferentModel,
/// activeBuildJobId, chaptersToBuild, estimatedSeconds, estimatedUsd, summaryCoversBuiltChapters. Carries no
/// model identity (see <see cref="BookStyleBaselineStatusDto"/>).
///
/// Stage-spine signal ("Book briefs"): not-started = <c>!hasSummary</c>; running =
/// <c>activeBuildJobId != null</c>; ready = <c>ready</c>; behind = <c>hasSummary &amp;&amp; !ready</c>, sized by
/// <c>staleCount</c>, for whichever of the three not-ready inputs is set (<c>staleCount &gt; 0</c>,
/// <c>builtWithDifferentModel</c>, <c>!summaryCoversBuiltChapters</c>).
/// </summary>
/// <param name="SummaryCoversBuiltChapters">
/// False when the cached rollup was composed over fewer chapters than are individually fresh now (a chapter
/// gained a brief after the last full build): the third reason a built summary is not <c>ready</c>. Also
/// false when no summary exists (see <see cref="Pagedraft.Api.Services.Analysis.BookSummaryStatus.SummaryCoversBuiltChapters"/>),
/// so read it only as a reason alongside <c>hasSummary</c>: with no summary the state is not-started, not behind.
/// </param>
public record BookSummaryStatusDto(
    Guid BookId,
    string Language,
    int TotalChapters,
    int BuiltChapters,
    int StaleCount,
    bool HasSummary,
    bool Ready,
    DateTimeOffset? LastUpdatedAt,
    bool BuiltWithDifferentModel,
    Guid? ActiveBuildJobId,
    int ChaptersToBuild,
    int EstimatedSeconds,
    decimal? EstimatedUsd,
    bool SummaryCoversBuiltChapters);

/// <summary>POST .../summary/build request body.</summary>
public record BuildBookSummaryRequest(string? Language = "he");

/// <summary>POST .../review request body.</summary>
public record BuildBookReviewRequest(string? Language = "he");

/// <summary>
/// Response for POST .../review. Mirrors <see cref="StartBookSummaryBuildResponse"/> so the FE reuses the
/// same async-job handling. The jobId is pollable via GET review/progress/{jobId}; NoOp is true when the
/// review was already up to date (nothing rebuilt). BriefsMissing is true when the book has no usable
/// structured briefs yet — the FE should prompt to build the book summary first (no model calls were
/// spent). FindingCount is the current persisted finding count for (bookId, language). JSON casing is the
/// System.Text.Json default (camelCase): jobId, language, noOp, ready, briefsMissing, findingCount, message.
/// </summary>
public record StartBookReviewBuildResponse(
    Guid? JobId,
    string Language,
    bool NoOp,
    bool Ready,
    bool BriefsMissing,
    int FindingCount,
    string Message);

/// <summary>
/// Response for GET .../review/status — coverage + freshness of the cached whole-book review (BookFinding
/// rows). JSON casing follows the System.Text.Json default (camelCase): bookId, language, hasReview,
/// findingCount, lastUpdatedAt, builtWithDifferentModel, staleVsBriefs,
/// hasBriefs, chaptersReviewed, chaptersTotal, windowCount, ranSynthesis, ranContinuityReduce, failedWindows,
/// activeBuildJobId, ready, openFindingCount, resolvedFindingCount. The client mirrors these exact names.
///
/// On this probe only the persisted coverage is real: chaptersReviewed / chaptersTotal come from the
/// BookReviewCoverage row, so a partial build reports reviewed &lt; total, and a review with no coverage row
/// reports 0 reviewed against the reviewable chapter count. windowCount / ranSynthesis / ranContinuityReduce /
/// failedWindows are not persisted and read 0/false here; per-build values exist only on
/// BookReviewBuildResult, which the background build discards (POST /review returns a start response).
///
/// Stage-spine signal ("Developmental review"): blocked = <c>!hasBriefs</c> (the one hard prerequisite,
/// named inline as the book briefs); running = <c>activeBuildJobId != null</c>; not-started =
/// <c>!hasReview</c>; behind = <c>hasReview &amp;&amp; (staleVsBriefs || builtWithDifferentModel)</c>;
/// ready = <c>ready</c>, which is <c>BookReviewStatus.IsReady</c>: the client trusts it and never re-derives
/// it. Progress through the findings is <c>resolvedFindingCount</c> over <c>findingCount</c>.
/// </summary>
/// <param name="OpenFindingCount">
/// Findings still at status <c>open</c>, never touched by the author. Narrower than "not resolved": an
/// <c>acknowledged</c> finding is neither, so this cannot be derived from the other two counts.
/// </param>
/// <param name="ResolvedFindingCount">
/// Findings at <c>dismissed</c> or <c>done</c>, the partition the findings ledger renders; both counts read
/// <see cref="FindingStatusPartition"/>. <c>acknowledged</c> is a third bucket neither field counts, so
/// <c>FindingCount - ResolvedFindingCount - OpenFindingCount</c> is its size, not zero: a progress sentence
/// must account for all three buckets or state only one (the client's <c>findingsProgress</c> in
/// <c>stage-spine.copy.ts</c> does). On the status probe so surfaces that never load the ledger can render
/// "7 of 23" without downloading every finding.
/// </param>
public record BookReviewStatusDto(
    Guid BookId,
    string Language,
    bool HasReview,
    int FindingCount,
    DateTimeOffset? LastUpdatedAt,
    bool BuiltWithDifferentModel,
    bool StaleVsBriefs,
    bool HasBriefs,
    int ChaptersReviewed,
    int ChaptersTotal,
    int WindowCount,
    bool RanSynthesis,
    bool RanContinuityReduce,
    int FailedWindows,
    Guid? ActiveBuildJobId,
    bool Ready,
    int OpenFindingCount,
    int ResolvedFindingCount);

/// <summary>
/// One chapter anchor a finding touches (DTO mirror of <see cref="Pagedraft.Api.Models.FindingChapterAnchor"/>).
/// JSON (camelCase): chapterId, order, title.
/// </summary>
public record FindingChapterAnchorDto(
    Guid ChapterId,
    int Order,
    string Title);

/// <summary>
/// One piece of textual evidence supporting a finding (DTO mirror of
/// <see cref="Pagedraft.Api.Models.FindingEvidence"/>). JSON (camelCase): chapterId, chapterOrder, excerpt.
/// </summary>
public record FindingEvidenceDto(
    Guid? ChapterId,
    int ChapterOrder,
    string Excerpt);

/// <summary>
/// A single persisted whole-book finding for the FE. JSON casing is the System.Text.Json default
/// (camelCase): id, dimension, verdict, severity, rationale, evidence, chapterAnchors, suggestedAction,
/// status, createdAt, updatedAt.
///   dimension: plot | character | pacing | tone | theme | continuity
///   verdict:   keep | improve | cut
///   severity:  1 (minor) | 2 (moderate) | 3 (major)
///   status:    open | acknowledged | dismissed | done
/// </summary>
public record BookFindingDto(
    Guid Id,
    string Dimension,
    string Verdict,
    int Severity,
    string Rationale,
    IReadOnlyList<FindingEvidenceDto> Evidence,
    IReadOnlyList<FindingChapterAnchorDto> ChapterAnchors,
    string? SuggestedAction,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Per-dimension rollup score for the FE. JSON (camelCase): dimension, score, keepCount, improveCount,
/// cutCount. score is a label: weak | mixed | strong.
/// </summary>
public record BookReviewDimensionScoreDto(
    string Dimension,
    string Score,
    int KeepCount,
    int ImproveCount,
    int CutCount);

/// <summary>
/// Response for GET .../review/findings — the persisted findings plus per-dimension rollup scores. JSON
/// (camelCase): bookId, language, findings, scores.
/// </summary>
public record BookReviewFindingsDto(
    Guid BookId,
    string Language,
    IReadOnlyList<BookFindingDto> Findings,
    IReadOnlyList<BookReviewDimensionScoreDto> Scores);

/// <summary>
/// PATCH .../review/findings/{id}/status request body. status: acknowledge | dismiss | done | open
/// (the imperative verbs map to the BookFinding.Status set acknowledged | dismissed | done | open).
/// </summary>
public record UpdateFindingStatusRequest(string? Status);

/// <summary>
/// Response for GET .../chapters/{chapterId}/summary: the dual-surface view of one chapter's cached
/// ChunkSummary (camelCase JSON). <c>summaryText</c> is the user's own authoritative, editable understanding;
/// <c>hasStructuredBrief</c> says whether the AI-derived structured surface (read by the whole-book review)
/// exists. Each surface has its OWN freshness stamp, and they share <c>language</c>:
///   - createdAt:           the flat re-summary stamp (AI), or the row create time;
///   - summaryUserEditedAt: when the user last edited the flat summary (null until edited);
///   - structuredBuiltAt:   when the structured brief was last (re)built (null when none).
/// summaryUserEdited is the clobber-guard flag; hasSummary is true when there is any non-blank flat summary.
/// <c>structuredBrief</c> is the parsed <see cref="StructuredChunkSummaryData"/> (plotEvents / characterStates /
/// thematicMarkers / toneNotes / openThreads), so the client can show a digest when <c>summaryText</c> is
/// empty; null when no brief exists or its StructuredJson does not parse. This GET never mutates either
/// surface or any stamp.
/// </summary>
public record ChapterSummaryViewDto(
    Guid BookId,
    Guid ChapterId,
    string Language,
    string SummaryText,
    bool HasSummary,
    bool HasStructuredBrief,
    bool SummaryUserEdited,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? SummaryUserEditedAt,
    DateTimeOffset? StructuredBuiltAt,
    StructuredChunkSummaryData? StructuredBrief);

/// <summary>
/// PUT .../chapters/{chapterId}/summary request body — the user's edited flat summary text. Saving sets
/// SummaryUserEdited = true and stamps SummaryUserEditedAt; it does NOT touch the structured surface
/// (dual-surface). language keys the row's shared locale (default "he").
/// </summary>
public record UpdateChapterSummaryRequest(string? SummaryText, string? Language = "he");

/// <summary>
/// Response for POST .../chapters/{chapterId}/summary/rederive — synchronous re-derive of the STRUCTURED
/// brief seeded with the user's edited flat summary, so the whole-book review reflects the edit. JSON
/// (camelCase): bookId, chapterId, language, rederived, hasStructuredBrief, structuredBuiltAt,
/// message. rederived is true when a fresh structured brief was produced; false (with a message) when the
/// model could not produce one (graceful — the edit is still saved and clobber-guarded).
/// </summary>
public record RederiveChapterSummaryResponse(
    Guid BookId,
    Guid ChapterId,
    string Language,
    bool Rederived,
    bool HasStructuredBrief,
    DateTimeOffset? StructuredBuiltAt,
    string Message);

/// <summary>POST .../chapters/{chapterId}/summary/rederive request body.</summary>
public record RederiveChapterSummaryRequest(string? Language = "he");

