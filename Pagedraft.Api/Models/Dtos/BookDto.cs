namespace Pagedraft.Api.Models.Dtos;

/// <summary>
/// <paramref name="AiTier"/> is the book's model tier (model-tier-fast-thinking plan, p3-4), NORMALIZED on
/// the way out: the column is a nullable free string so a legacy/hand-edited row degrades instead of
/// throwing, but the wire contract is always exactly "fast" or "thinking". A client must never have to
/// repeat the defensive parse (<c>AiTierPolicy.Parse</c>) that the server already owns, or the two will
/// eventually disagree about what an unrecognised value means.
/// </summary>
/// <param name="ChapterCount">
/// Wave 3 / M1. How many chapters the book has, so the BOOKS LIST can compute the Import stage instead of
/// hardcoding it. This is the whole point of the field: the list is the one surface where importing is the
/// next action, and until now it received no chapter signal at all, so the stage spine's first step was
/// uncomputable exactly where it mattered - which is how the retired stepper ended up asserting a hardcoded
/// "done" on a book with zero chapters.
///
/// A projection of the existing Chapters navigation. No new table, no new query per row: <c>GetAll</c>
/// computes it inside its single books query.
/// </param>
/// <param name="ChaptersWithTextCount">
/// Wave 3 / M1. Chapters that satisfy <see cref="Pagedraft.Api.Models.ChapterTextPredicate.HasText"/> - the
/// ONE definition of "has text", shared by every site that needs it so the definition cannot drift between
/// them. Present because "has chapter rows" and "has a manuscript" are DIFFERENT states and the spine has to
/// tell them apart: a book whose chapters were created empty (hand-added, or an import that produced titles
/// and no bodies) is not imported in any sense a user would recognise. The stage-1 derivation the audit
/// fixed on is: <c>ChapterCount == 0</c> → not-started; <c>ChaptersWithTextCount &gt; 0</c> → ready; in
/// between → the honest partial state (chapters exist but carry no text).
///
/// Deliberately NOT a "did the user check the split" flag - that signal was ruled out (M5) because the
/// product cannot verify it, and a checkbox the product cannot verify is the same class of lie as the
/// hardcoded stage.
/// </param>
public record BookDto(
    Guid Id,
    string Title,
    string? Author,
    string Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string AiTier,
    int ChapterCount,
    int ChaptersWithTextCount);

/// <summary>
/// The single-book payload. It carries the full <paramref name="Chapters"/> list, so the two M1 counts are
/// derivable here and are deliberately NOT duplicated onto it - one authority per fact. A client computing
/// the Import stage on a book surface counts <c>chapters</c>; on the books list it reads
/// <see cref="BookDto.ChapterCount"/> / <see cref="BookDto.ChaptersWithTextCount"/>.
/// </summary>
/// <param name="ExportableChapterCount">
/// w8 / F2. How many chapters THE EXPORTER could actually put in a file, straight from
/// <see cref="Pagedraft.Api.Services.BookExportService.CountExportableChaptersAsync"/>, scene rule included.
/// That method calls <see cref="Pagedraft.Api.Services.BookExportService.RenderableUnitsOf"/> directly - the
/// SAME rule the export endpoints apply through their own <c>ResolveUnitsFor</c> wrapper, which adds only a
/// same-chapter warning log on top of it. So the count and the file agree because a TEST says so
/// (<c>BookExportServiceTests</c>'s export-readiness fixtures), not because the two callers share one call.
///
/// IT IS NOT DERIVABLE FROM <see cref="ChapterSummaryDto"/>, which is why it is on the payload rather than
/// being counted client-side like the two M1 counts. "Has text" (<c>WordCount &gt; 0</c>) and "can be
/// rendered into a document" are different questions and a book can satisfy the first and fail the second -
/// which is exactly the state the stage spine used to render as <c>Export: Ready</c> while the export
/// endpoint answered 409 <c>nothingWritten</c>. The spine's Export stage reads THIS.
///
/// <c>ExportableChapterCount == 0</c> collapses two conditions the exporter itself keeps apart: no chapters at
/// all versus chapters that exist but hold nothing renderable (the book path's
/// <see cref="Pagedraft.Api.Services.BookExportOutcome.NothingToExport"/> and
/// <see cref="Pagedraft.Api.Services.BookExportOutcome.NothingWritten"/>, respectively). This is DELIBERATE,
/// not a defect: the client already has the chapter list's length on this same payload and disambiguates the
/// two cases with it, so a second field carrying "zero chapters" versus "zero exportable" would duplicate
/// information the client already has. Recorded here so nobody re-derives the collapse as a bug.
///
/// DELIBERATELY NOT ON <see cref="BookDto"/>, i.e. not on the books list. The two M1 counts are correlated
/// SQL COUNTs and the list touches no chapter content at all; this one cannot be expressed in SQL (it parses
/// the stored SFDT) and would turn the list into a per-row scene-and-manuscript read. On this book-scoped
/// payload the chapter rows are already materialized, so an UNSPLIT chapter costs one JSON parse over a row
/// already in memory; a SPLIT chapter costs a full read of its own scene layer (every scene's
/// <c>ContentSfdt</c>, not previously loaded here) plus one parse per scene - see
/// <see cref="Pagedraft.Api.Services.BookExportService.CountExportableChaptersAsync"/> for the shape in full.
/// Either way it is paid on every <c>GET /api/books/{id}</c>, which the editor, dashboard, import and export
/// pages all fetch, and the placement decision (book payload yes, list no) still stands: the list would pay
/// that same cost per row with nothing already materialized to offset it. The books list therefore keeps
/// reporting the Export stage as "not known here", which its compact spine already does honestly for stages 2
/// to 4.
/// </param>
public record BookDetailDto(Guid Id, string Title, string? Author, string Language, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string AiTier, List<ChapterSummaryDto> Chapters, int ExportableChapterCount);

public record ChapterSummaryDto(Guid Id, string Title, string? PartName, int Order, int WordCount, DateTimeOffset UpdatedAt);

public record ChapterDto(Guid Id, string Title, string? PartName, int Order, int WordCount, DateTimeOffset UpdatedAt, string ContentSfdt);

public record CreateBookRequest(string Title, string? Author, string? Language);

// ─── Model tier (model-tier-fast-thinking plan, p3-4) ────────────────────

/// <summary>
/// ONE USER-FACING TASK'S TIER (tier-ux-rework c1, de-identified by c2). The unit the toggle binds to.
///
/// THERE IS NO PROVIDER, MODEL OR VERSION FIELD HERE, AND THERE MAY NOT BE ONE. Model identity is internal
/// IP, it changes without notice, and the previous shape (a <c>routes</c> list carrying
/// <c>provider</c>/<c>model</c> per task) was rendered verbatim by the client. Stripping it client-side is
/// not enough - it has to be absent from the PAYLOAD, or the next consumer re-leaks it.
/// <c>AiTierDtoDeidentificationTests</c> serializes this DTO against the SHIPPED configuration and fails if
/// any configured provider/model string, or any of the vendor substrings, appears anywhere in the JSON.
/// </summary>
/// <param name="Task">
/// The <c>AiTaskType</c> name - the routing task, which is what the tier is stored per. A client may PUT
/// either this name or a user-facing <c>AnalysisType</c> name; the server normalizes (several analysis types
/// route to one task), and what comes back is always the normalized name.
/// </param>
/// <param name="StoredTier">
/// The task's own override, or null when it INHERITS the book default. Null is not the same as "fast": it is
/// what makes a later change to the book default apply to this task, and what the explicit clear restores.
/// </param>
/// <param name="EffectiveTier">
/// THE TIER THAT WILL ACTUALLY ROUTE for this task on this book, which is the value the toggle highlights.
/// It is deliberately NOT <c>BookAiTierResolver</c>'s answer: the resolver knows the three STORAGE rungs
/// (override, book default, fast) and nothing about task eligibility or the language rung, so
/// <c>AiTierStatusService.DescribeTask</c> clamps it against the route the run will really take. A task whose
/// readiness says it always stays fast - <c>taskNotEligible</c>, or <c>languageAlwaysFast</c> - therefore
/// reads "fast" here whatever the book default is, and so does a task whose <c>{task}_thinking</c> key an
/// operator has removed. That is also how the language-rung override stays visible without naming a model.
///
/// WHAT WAS ASKED FOR IS A DIFFERENT FIELD. <paramref name="StoredTier"/> carries this task's own choice and
/// <paramref name="FallbackActive"/> carries "asked for and not honoured", so clamping here loses nothing;
/// before be-c01 this field answered both questions at once and answered the rendering one wrongly, so a
/// single flip of the book default highlighted "thinking" on tasks whose own write path answers 409.
/// </param>
/// <param name="ThinkingReadiness">
/// Whether "thinking" can route FOR THIS TASK on this deployment (camelCase of <c>AiTierReadiness</c>), and a
/// TOKEN rather than a sentence - the client is he/en bilingual and owns the localized copy. Anything other
/// than "ready" means a PUT of "thinking" for this task is a 409. The three not-ready reasons a user can
/// actually hit are distinct on purpose: "taskNotEligible" (LineEdit / BookReview never move),
/// "languageAlwaysFast" (an English book's Proofread; the language rung outranks the tier rung) and
/// "routeNotConfigured" (the operator kill-switch). They are different sentences with different fixes.
/// </param>
/// <param name="FallbackActive">
/// "THINKING WAS ASKED FOR AND IT IS NOT BEING HONOURED" - the per-task form of the "fall back visibly, never
/// silently" flag, and a claim about the SETTING rather than about the run. Derived from the pre-clamp
/// resolved tier: derived from <paramref name="EffectiveTier"/> it could never be true at all, which would
/// replace be-c01's loud lie with a silent one. The state it exists for is a task stored as "thinking" whose
/// <c>{task}_thinking</c> key an operator then removed; there <paramref name="EffectiveTier"/> reads "fast",
/// <paramref name="StoredTier"/> still reads "thinking", and this flag is what tells the user why.
///
/// It is deliberately FALSE when the book default merely washed over a task that could never honour it
/// (<c>taskNotEligible</c> / <c>languageAlwaysFast</c> with no override of its own): nothing on that control
/// claims thinking, its readiness reason already explains the state, and warning there is what made the
/// pre-be-c01 toggle say three contradictory things at once. An explicit stored "thinking" re-opens it, so an
/// opt-in that a later language change left dormant is still reported.
/// </param>
public record BookAiTierTaskDto(
    string Task,
    string? StoredTier,
    string EffectiveTier,
    string ThinkingReadiness,
    bool FallbackActive);

/// <summary>
/// GET/PUT <c>/api/books/{bookId}/ai-tier</c>. Everything the tier control needs in order to describe the
/// book's tier WITHOUT overstating it.
/// </summary>
/// <param name="Tier">
/// The book-level DEFAULT tier, normalized to "fast" or "thinking". Since tier-ux-rework c1 it is a SEED, not
/// the answer: a task with its own override does not follow it. Per-task answers are in <paramref name="Tasks"/>.
/// </param>
/// <param name="ThinkingReadiness">
/// "ready" | "routeNotConfigured" | "providerNotRegistered" | "providerCredentialsMissing" - camelCase of
/// <c>Services.Ai.AiTierReadiness</c>. Anything other than "ready" means the option must not be offered as
/// if it worked.
/// </param>
/// <param name="FallbackActive">
/// The book stores "thinking" but NO route actually uses the tier, so it is running on the local models.
/// The surface MUST render this; a stored tier that quietly resolves to something else is precisely the
/// silent-fallback failure this endpoint exists to make visible.
/// </param>
/// <param name="ConsentRequired">
/// tier-ux-rework c2. Whether the client must render an explicit consent step before committing a task to
/// "thinking" (<c>Ai:Tier:ConsentRequired</c>; true in dev where fast is local, false in a hosted deployment
/// where both tiers are already off-machine). It is a RENDERING instruction, not an authorization gate: the
/// server's 409 on an unroutable "thinking" request is unchanged and independent of it, so a client that
/// ignores this flag cannot gain anything.
/// </param>
/// <param name="Tasks">
/// Every user-facing task's stored and effective tier (tier-ux-rework c1), so the per-type toggle renders the
/// server's answer rather than deriving one.
/// </param>
/// <remarks>
/// tier-ux-rework c2 REMOVED the <c>routes</c> array, which carried a provider and model string per task.
/// Nothing on this payload may name a provider, a model or a version, and since be-c03 NO routing-derived fact
/// survives at all: the last one was a per-task <c>processingLocation</c> token, kept on the stated grounds
/// that the consent copy could not be written without it, which no client ever read - the copy is a constant
/// and the token described the task's CURRENT tier, never the tier a consent prompt is about. Do not re-add a
/// "which model" field here for debugging - the server logs already carry it, and the payload is what the
/// browser holds. If the consent copy ever does need a routing fact, it needs the location of the THINKING
/// route expressed relative to the USER's machine, which is a different field from the one that was here.
/// </remarks>
public record BookAiTierDto(
    Guid BookId,
    string Tier,
    string ThinkingReadiness,
    bool FallbackActive,
    bool ConsentRequired,
    List<BookAiTierTaskDto> Tasks);

/// <summary>
/// PUT <c>/api/books/{bookId}/ai-tier</c> body. <paramref name="Tier"/> is "fast" | "thinking"; anything else
/// is rejected with a 400 rather than defensively parsed.
/// </summary>
/// <param name="Task">
/// tier-ux-rework c1. The task to set, as an <c>AiTaskType</c> or <c>AnalysisType</c> name. ABSENT (null or
/// blank) means "set the BOOK DEFAULT", which deliberately does NOT clear existing per-task overrides - a
/// default is a seed for tasks that have not been decided, and silently discarding an explicit choice because
/// the user touched an unrelated control is the kind of surprise no undo exists for. Clearing is the separate
/// DELETE.
/// </param>
public record UpdateBookAiTierRequest(string? Tier, string? Task = null);

public record CreateChapterRequest(string Title, string? PartName, int? Order);

public record UpdateChapterRequest(string? ContentSfdt, string? Title, string? PartName, int? Order);

public record ReorderChaptersRequest(List<ChapterOrderRequest> Chapters);

public record ChapterOrderRequest(Guid ChapterId, int Order);

// ─── Book intelligence (Phase 4 / 5) ─────────────────────────────────────

/// <summary>GET /api/books/{bookId}/profile response.</summary>
public record BookProfileDto(
    Guid Id,
    Guid BookId,
    string? Genre,
    string? SubGenre,
    string? Synopsis,
    string? TargetAudience,
    int? LiteratureLevel,
    string? LanguageRegister,
    string? CharactersJson,
    string? StoryStructureJson,
    string Language,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>POST /api/books/{bookId}/summarize — summarize chapters (stale only).</summary>
public record SummarizeBookRequest(string? Language = "he");

/// <summary>POST /api/books/{bookId}/profile/refresh — re-summarize stale chapters and rebuild profile.</summary>
public record RefreshProfileRequest(string? Language = "he");

/// <summary>POST /api/books/{bookId}/ask — one-shot Q&A about the book.</summary>
public record AskBookRequest(string Question, string? Language = "he");

// ─── Scenes (Phase 3) ─────────────────────────────────────────────────

/// <summary>GET scene by id — full scene for editor.</summary>
public record SceneDto(Guid Id, Guid ChapterId, string Title, int Order, string? ContentSfdt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>Scene list item (tree node, no content).</summary>
public record SceneSummaryDto(Guid Id, Guid ChapterId, string Title, int Order, DateTimeOffset UpdatedAt);

/// <summary>409 body of POST split-scenes when the chapter holds notes its scenes would not carry. <c>Code</c> is <see cref="ChapterHasNotes"/>.</summary>
public record SplitScenesBlockedDto(string Code, int NoteCount)
{
    /// <summary>The chapter holds footnotes or endnotes; the split runs only when the author accepts losing them.</summary>
    public const string ChapterHasNotes = "chapterHasNotes";
}

/// <summary>POST create scene.</summary>
public record CreateSceneDto(string Title, int? Order, string? ContentSfdt);

/// <summary>PATCH update scene.</summary>
public record UpdateSceneDto(string? Title, int? Order, string? ContentSfdt);

/// <summary>PUT reorder scenes.</summary>
public record ReorderScenesRequest(List<SceneOrderRequest> Scenes);

public record SceneOrderRequest(Guid SceneId, int Order);
