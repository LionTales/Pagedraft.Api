using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;

namespace Pagedraft.Api.Services;

/// <summary>Why an export could not be produced, or that it was.</summary>
public enum BookExportOutcome
{
    /// <summary>A DOCX was produced. <see cref="BookExportResult.Content"/> and <see cref="BookExportResult.FileName"/> are set.</summary>
    Ok,

    /// <summary>No such book. The caller turns this into a 404.</summary>
    BookNotFound,

    /// <summary>No such chapter in that book. The caller turns this into a 404.</summary>
    ChapterNotFound,

    /// <summary>
    /// The book exists but has no chapters, so there is no manuscript to assemble. Deliberately NOT an empty
    /// DOCX: handing the author a valid, empty, correctly-named file in answer to "export my book" is the
    /// same class of dishonesty as a stage that reports done without computing anything.
    /// </summary>
    NothingToExport,

    /// <summary>
    /// There ARE chapters, but not one of them has anything renderable in it, so the assembled document would
    /// be blank. The SAME invariant as <see cref="NothingToExport"/>, one situation over, and it is a separate
    /// member because the two need different copy and lead to different next actions: "import a manuscript"
    /// versus "write something first". The caller turns both into a 409 with its own reason token.
    ///
    /// In a book-editing product a chapter missing from an exported manuscript is indistinguishable from
    /// data loss, so an export that would contain nothing must say so instead of returning a valid empty .docx.
    /// </summary>
    NothingWritten
}

/// <summary>
/// A chapter that was left OUT of an assembled export because it has nothing renderable in it.
///
/// This travels to the client on a SUCCESSFUL export (see <see cref="BookExportService.SkippedChaptersHeader"/>)
/// so the author is told which chapters are not in the file they just downloaded. Silence here is the defect:
/// an export that omits chapters without a count or header looks complete.
/// </summary>
/// <param name="Order">The chapter's zero-based <c>Order</c>, exactly as stored - the client owns display numbering.</param>
/// <param name="Title">The chapter title as stored, so the sentence the client renders names chapters the author recognizes.</param>
public sealed record ExportSkippedChapter(int Order, string Title);

/// <summary>The assembled document, or the reason there isn't one.</summary>
/// <param name="SkippedChapters">Never null. On <see cref="BookExportOutcome.Ok"/> from the book path, the chapters
/// the document does NOT contain, in <c>Order</c>; empty otherwise (a single unrenderable chapter is
/// <see cref="BookExportOutcome.NothingWritten"/>, not a skip).</param>
/// <param name="Annotation">Null on a plain export. On a proofread-annotated export
/// (<see cref="BookExportService.ExportBookProofreadAsync"/>, <see cref="BookExportService.ExportChapterProofreadAsync"/>)
/// with outcome Ok: how many pending suggestions were written, how many could not be placed and how many were left
/// out as whitespace-only; the controller turns it into the annotation headers.</param>
public sealed record BookExportResult(
    BookExportOutcome Outcome,
    byte[]? Content,
    string? FileName,
    IReadOnlyList<ExportSkippedChapter> SkippedChapters,
    ExportAnnotationCounts? Annotation = null)
{
    private static readonly IReadOnlyList<ExportSkippedChapter> NoneSkipped = Array.Empty<ExportSkippedChapter>();

    public static BookExportResult Ok(
        byte[] content, string fileName, IReadOnlyList<ExportSkippedChapter>? skipped = null, ExportAnnotationCounts? annotation = null)
        => new(BookExportOutcome.Ok, content, fileName, skipped ?? NoneSkipped, annotation);
    public static BookExportResult BookNotFound() => new(BookExportOutcome.BookNotFound, null, null, NoneSkipped);
    public static BookExportResult ChapterNotFound() => new(BookExportOutcome.ChapterNotFound, null, null, NoneSkipped);
    public static BookExportResult NothingToExport() => new(BookExportOutcome.NothingToExport, null, null, NoneSkipped);
    public static BookExportResult NothingWritten() => new(BookExportOutcome.NothingWritten, null, null, NoneSkipped);
}

/// <summary>
/// Stage 5 (Export) of the stage model: turns saved SFDT back into a .docx the author can download,
/// book-wide or one chapter at a time. Both paths share this one seam, filename rule and error vocabulary:
/// book-level and single-chapter export are separate document paths that drift, and the export screen exposes both, so they are tested
/// against each other here rather than living as two controller bodies.
/// Synchronous and unmetered on purpose: assembling saved SFDT is in-process CPU work with no model calls and
/// no job/progress contract. If a long book ever changes that, the fix is a job registry like the book-level
/// builds have, not a background thread here.
/// </summary>
public partial class BookExportService
{
    /// <summary>
    /// The DOCX media type, spelled once. Both endpoints and their tests read it from here.
    ///
    /// MIRRORED IN THE CLIENT as <c>DOCX_CONTENT_TYPE</c> (pagedraft-client
    /// <c>src/app/core/models/export.ts</c>); the two must stay byte-identical. This is not a decorative
    /// duplicate: the client compares an incoming response's Content-Type against its copy of this value
    /// (<c>export.service.ts</c>) and refuses the download when they disagree, so a drift here breaks every
    /// export in that client build, not just the label on it.
    /// </summary>
    public const string DocxContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    /// <summary>
    /// How many chapters the downloaded document does NOT contain, as a decimal integer. Present on EVERY
    /// successful export from EITHER path, <c>"0"</c> included - so a client that reads no header at all knows
    /// it is looking at an old server or a proxy that stripped it, rather than concluding "nothing was
    /// skipped" from an absence.
    ///
    /// READ BY THE CLIENT in <c>src/app/core/services/export.service.ts</c>, which is also the only other
    /// response-header read in the product. Like <c>Content-Disposition</c>, this header is NOT
    /// CORS-safelisted, so it is listed in the CORS policy's <c>WithExposedHeaders</c> in <c>CorsPolicyConfiguration</c>;
    /// without that entry the read returns null cross-origin and the author is silently never told.
    /// </summary>
    public const string SkippedCountHeader = "X-Export-Skipped-Count";

    /// <summary>
    /// WHICH chapters the downloaded document does not contain, so the client can name them. Wire format:
    /// <c>Uri.EscapeDataString</c> of a UTF-8 JSON array of <c>{ "order": &lt;int&gt;, "title": &lt;string&gt; }</c>,
    /// in <c>Order</c>, percent-encoded because titles may be Hebrew; the client reads
    /// <c>JSON.parse(decodeURIComponent(value))</c>. Absent when nothing was skipped. Bounded so a long book cannot
    /// exceed a proxy's header limit, so it may name fewer chapters than <see cref="SkippedCountHeader"/>: the
    /// count is authoritative.
    /// </summary>
    public const string SkippedChaptersHeader = "X-Export-Skipped-Chapters";

    /// <summary>
    /// Cap on the title-derived part of a download filename. Long enough for any real book or chapter title,
    /// short enough that the Content-Disposition header stays comfortably inside what proxies and browsers
    /// handle - a Hebrew title percent-encodes to roughly six bytes per character in <c>filename*</c>.
    /// </summary>
    private const int MaxFileNameStemLength = 80;

    /// <summary>
    /// The characters a download filename may not carry, spelled out rather than read from
    /// <see cref="Path.GetInvalidFileNameChars"/>: the reader's browser saves the name, not this host, and that
    /// call returns 40+ characters on Windows but only <c>{'\0', '/'}</c> on Unix, so a Linux host would pass
    /// <c>\ : * ? " &lt; &gt; |</c> through to a Windows reader. The set is the union of what Windows forbids and
    /// what Unix and macOS forbid; NUL and other control characters are rejected by
    /// <see cref="char.IsControl(char)"/>. The double quote also terminates the header's <c>filename</c> parameter.
    /// </summary>
    private const string InvalidFileNameChars = "<>:\"/\\|?*";

    /// <summary>
    /// Names Windows reserves for devices. <c>NUL.docx</c> is not a file on Windows, it is the null device, so
    /// a chapter titled "Nul" would produce a download that silently goes nowhere. The extension does not
    /// exempt it - the reservation applies to the stem before the FIRST dot - and the match is
    /// case-insensitive, so a title of "con", "Con" or "CON.v2" is the same reserved name.
    ///
    /// Listed explicitly for the same reason as <see cref="InvalidFileNameChars"/>: this is a property of the
    /// reader's machine, and nothing on a Linux host would tell us about it.
    /// </summary>
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly AppDbContext _db;
    private readonly ChapterService _chapters;
    private readonly SfdtConversionService _sfdtConversion;
    private readonly BookAssemblyService _bookAssembly;

    /// <summary>
    /// Optional so the direct-construction tests keep compiling; DI always supplies the real logger. Its one
    /// job is <see cref="WarnIfBothCopiesLookWritten"/>: a chapter and its scenes are two independently
    /// writable stores for one chapter's prose (see <see cref="RenderableUnitsOf"/>), and when both have been
    /// written the export has to pick one. Picking one silently would hide the choice from the author,
    /// and there is no channel to tell the author on a DOCX download, so at minimum the server says so.
    /// </summary>
    private readonly ILogger<BookExportService>? _logger;

    /// <summary>Writes pending proofread suggestions into a unit's DOCX, on the annotated exports only.</summary>
    private readonly Export.ProofreadDocxAnnotator _proofreadAnnotator;

    public BookExportService(
        AppDbContext db,
        ChapterService chapters,
        SfdtConversionService sfdtConversion,
        BookAssemblyService bookAssembly,
        ILogger<BookExportService>? logger = null,
        Export.ProofreadDocxAnnotator? proofreadAnnotator = null)
    {
        _db = db;
        _chapters = chapters;
        _sfdtConversion = sfdtConversion;
        _bookAssembly = bookAssembly;
        _logger = logger;
        _proofreadAnnotator = proofreadAnnotator
            ?? new Export.ProofreadDocxAnnotator(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Export.ProofreadDocxAnnotator>.Instance);
    }

    /// <summary>
    /// The whole book as one DOCX, chapters in <c>Order</c>, named after the book. The book row is looked up
    /// first, so a book that does not exist (404) and one with no chapters (409) answer differently.
    /// An export never hides what is missing: a chapter with nothing renderable is left out and named on the
    /// result, and when nothing is left the answer is <see cref="BookExportOutcome.NothingWritten"/>, not an
    /// empty .docx. A chapter split into scenes is assembled from them when they hold the writing, since
    /// <c>chapter.ContentSfdt</c> is then a frozen pre-split copy (rule in <see cref="RenderableUnitsOf"/>).
    /// </summary>
    public Task<BookExportResult> ExportBookAsync(Guid bookId, CancellationToken ct = default)
        => ExportBookCoreAsync(bookId, proofread: false, ct);

    /// <summary>
    /// The book path, plain or proofread-annotated. ONE body for both so the annotated export cannot drift
    /// from the plain one on the unit rule, the skip rule or the empty-book answers: the only differences are
    /// that each unit's buffer goes through <see cref="AnnotationSession.Annotate"/> BEFORE assembly (DocIO's
    /// ImportContent carries the hand-written revisions and comments through and renumbers comment ids, pinned
    /// by <c>ProofreadAnnotatedAssemblyPremiseTests</c>), and that the file name and result carry the annotation.
    /// </summary>
    private async Task<BookExportResult> ExportBookCoreAsync(
        Guid bookId, bool proofread, CancellationToken ct,
        UnreliableProofreadMode unreliable = UnreliableProofreadMode.Include)
    {
        var book = await _db.Books
            .AsNoTracking()
            .Where(b => b.Id == bookId)
            .Select(b => new { b.Title, b.Language })
            .FirstOrDefaultAsync(ct);

        if (book?.Title == null) return BookExportResult.BookNotFound();
        var title = book.Title;

        var chapters = await _chapters.GetAllByBookAsync(bookId, ct);
        if (chapters.Count == 0) return BookExportResult.NothingToExport();

        var chapterIds = chapters.Select(c => c.Id).ToList();
        var scenesByChapter = await LoadScenesAsync(chapterIds, ct);
        // Resolved ONCE, by the normalization the status and the result filter key on (null or blank = the
        // default, Hebrew), so the conversion, the result filter and the annotation strings of this export all
        // read the same language (Hebrew-ness: LanguageTags.IsHebrew of this value).
        var bookLanguage = Analysis.BaselineLanguageResolver.Normalize(book.Language);
        var annotation = proofread ? await StartAnnotationAsync(chapterIds, bookLanguage, unreliable, ct) : null;

        var buffers = new List<byte[]>(chapters.Count);
        var skipped = new List<ExportSkippedChapter>();
        foreach (var chapter in chapters)
        {
            scenesByChapter.TryGetValue(chapter.Id, out var scenes);
            var units = ResolveUnitsFor(chapter, scenes);
            if (units.Count == 0)
            {
                skipped.Add(new ExportSkippedChapter(chapter.Order, chapter.Title));
                continue;
            }
            // A scene-composed chapter contributes SEVERAL buffers to the same list, in scene order, with
            // nothing inserted between them: scenes are contiguous prose inside one chapter, and the split
            // deleted whatever break marker the author had written, so inventing one would be writing into
            // their manuscript.
            foreach (var unit in units) buffers.Add(Render(unit, bookLanguage, annotation));
        }

        // Every chapter skipped: the assembler WOULD produce a valid empty document here, and that is exactly
        // the answer this must not give. NothingToExport's own doc comment states the invariant.
        if (buffers.Count == 0) return BookExportResult.NothingWritten();

        var docx = _bookAssembly.AssembleDocx(buffers);
        return BookExportResult.Ok(
            docx,
            BuildFileName(title, fallbackStem: "book", annotation?.FileNameSuffix),
            skipped,
            annotation?.Finish(bookId, chapterId: null));
    }

    /// <summary>
    /// One chapter as a DOCX, named after the chapter. The chapter lookup is already book-scoped, so an
    /// unknown book and an unknown chapter both land on <see cref="BookExportOutcome.ChapterNotFound"/>.
    /// It shares the book path's rules, which is why both live in one service: a chapter with nothing
    /// renderable answers <see cref="BookExportOutcome.NothingWritten"/>, never an empty .docx (nothing is
    /// "skipped" here, so the skipped list is always empty), and a scene-split chapter goes through the same
    /// <see cref="RenderableUnitsOf"/> as the book path, so it never ships the pre-split draft.
    /// </summary>
    public Task<BookExportResult> ExportChapterAsync(Guid bookId, Guid chapterId, CancellationToken ct = default)
        => ExportChapterCoreAsync(bookId, chapterId, proofread: false, ct);

    /// <summary>The chapter path, plain or proofread-annotated; see <see cref="ExportBookCoreAsync"/>.</summary>
    private async Task<BookExportResult> ExportChapterCoreAsync(
        Guid bookId, Guid chapterId, bool proofread, CancellationToken ct,
        UnreliableProofreadMode unreliable = UnreliableProofreadMode.Include)
    {
        var chapter = await _chapters.GetByIdAsync(bookId, chapterId, ct);
        if (chapter == null) return BookExportResult.ChapterNotFound();

        var scenesByChapter = await LoadScenesAsync(new[] { chapter.Id }, ct);
        scenesByChapter.TryGetValue(chapter.Id, out var scenes);

        var units = ResolveUnitsFor(chapter, scenes);
        if (units.Count == 0) return BookExportResult.NothingWritten();

        // The book's language (the chapter row does not carry one) decides the Hebrew export fidelity in
        // ConvertSfdtToDocx, the result filter and the annotation's strings, resolved ONCE so all three read the
        // same value: null or blank (no language stored, or the book vanished after the book-scoped chapter
        // lookup) is the product default, Hebrew, as on the book path (Hebrew-ness: LanguageTags).
        var bookLanguage = Analysis.BaselineLanguageResolver.Normalize(await _db.Books
            .AsNoTracking()
            .Where(b => b.Id == bookId)
            .Select(b => b.Language)
            .FirstOrDefaultAsync(ct));

        var annotation = proofread
            ? await StartAnnotationAsync(new[] { chapter.Id }, bookLanguage, unreliable, ct)
            : null;

        // AssembleDocx returns a single buffer untouched, so an unsplit chapter produces byte-for-byte what
        // ConvertSfdtToDocx produced and only a scene-composed one goes through the assembler.
        var docx = _bookAssembly.AssembleDocx(units.Select(u => Render(u, bookLanguage, annotation)).ToList());
        return BookExportResult.Ok(
            docx,
            BuildFileName(chapter.Title, fallbackStem: "chapter", annotation?.FileNameSuffix),
            annotation: annotation?.Finish(bookId, chapter.Id));
    }

    /// <summary>
    /// The scenes of the given chapters, keyed by chapter, in the order they would be read.
    ///
    /// One query per export, and it returns NO ROWS for a book nobody has split - which is nearly every book,
    /// so the common path costs a round trip and nothing else. Untracked because this is a read, the same
    /// reasoning as the chapters this export also loads (see the note on
    /// <see cref="ChapterService.GetAllByBookAsync"/>): nothing here mutates a scene either.
    /// </summary>
    private Task<Dictionary<Guid, List<Scene>>> LoadScenesAsync(IReadOnlyCollection<Guid> chapterIds, CancellationToken ct)
        => LoadScenesAsync(_db, chapterIds, ct);

    /// <summary>
    /// <see cref="LoadScenesAsync(IReadOnlyCollection{Guid}, CancellationToken)"/> over a caller's context, so
    /// the READ-ONLY question "how many of these chapters could be exported" can be answered without
    /// constructing an export service (and its Syncfusion conversion dependencies) to ask it. Same query, same
    /// grouping, same ordering: this is the one place the scene half of an export's input is assembled.
    /// </summary>
    private static async Task<Dictionary<Guid, List<Scene>>> LoadScenesAsync(
        AppDbContext db,
        IReadOnlyCollection<Guid> chapterIds,
        CancellationToken ct)
    {
        var scenes = await db.Scenes
            .AsNoTracking()
            .Where(s => chapterIds.Contains(s.ChapterId))
            .ToListAsync(ct);

        return scenes
            .GroupBy(s => s.ChapterId)
            // Order, then CreatedAt as a deterministic tiebreak: Order is what the split assigns, what the
            // editor's chapter tree renders, and what SceneService.GetAllByChapterAsync already sorts by.
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Order).ThenBy(s => s.CreatedAt).ToList());
    }

    /// <summary>
    /// How many of these chapters the exporter would actually put in a file: the export-readiness signal
    /// (<c>BookDetailDto.ExportableChapterCount</c>), asked of the export path itself so the spine cannot read
    /// Ready while the export answers 409 <c>nothingWritten</c>. It goes through <see cref="RenderableUnitsOf"/>,
    /// scene rule included (a check over <c>Chapter.ContentSfdt</c> alone disagrees on split chapters), but not
    /// through <c>ResolveUnitsFor</c>, whose export warning a readiness read must not log.
    /// Cost: one JSON parse per unsplit chapter, but a split chapter loads every scene body and parses each, on
    /// every <c>GET /api/books/{id}</c>. Affordable on the book payload, not on the books list.
    /// Known gap: <see cref="HasRenderableContent"/> counts a corrupt SFDT as renderable on purpose, so such a
    /// chapter reads Ready here and its export then fails with a 500, not a 409.
    /// </summary>
    public static async Task<int> CountExportableChaptersAsync(
        AppDbContext db,
        IReadOnlyList<Chapter> chapters,
        CancellationToken ct = default)
    {
        if (chapters.Count == 0) return 0;

        var scenesByChapter = await LoadScenesAsync(db, chapters.Select(c => c.Id).ToList(), ct);

        var exportable = 0;
        foreach (var chapter in chapters)
        {
            scenesByChapter.TryGetValue(chapter.Id, out var scenes);
            if (RenderableUnitsOf(chapter, scenes).Count > 0) exportable++;
        }

        return exportable;
    }

    /// <summary>
    /// <see cref="RenderableUnitsOf"/> plus the one thing a pure function cannot do: say out loud when the
    /// export had to choose between two written copies of the same chapter. Both export paths go through this
    /// rather than calling the resolver directly, so the warning cannot exist on one path only.
    /// </summary>
    private IReadOnlyList<RenderableUnit> ResolveUnitsFor(Chapter chapter, IReadOnlyList<Scene>? scenes)
    {
        WarnIfBothCopiesLookWritten(chapter, scenes);
        return RenderableUnitSourcesOf(chapter, scenes);
    }

    /// <summary>
    /// Logs when a chapter's scenes hold the writing AND the chapter row was itself written afterwards. The
    /// export takes the scenes, so the later chapter-level edit is not in the file, and nothing on the wire can
    /// say so (the skipped-chapter headers are about chapters left out, not which copy was taken). Not a skip:
    /// the scenes are real text the author wrote. Loose on purpose: <c>Chapter.UpdatedAt</c> also moves on a
    /// title or order change (<c>ChapterService.SaveAsync</c>), so a rename can warn; a false warning costs a
    /// log line, a missing one costs the author an explanation of where their paragraph went.
    /// </summary>
    private void WarnIfBothCopiesLookWritten(Chapter chapter, IReadOnlyList<Scene>? scenes)
    {
        if (_logger == null || !ChapterTextSource.ScenesHoldTheChaptersCurrentText(scenes)) return;

        var written = scenes!;
        var newestScene = written.Max(s => s.UpdatedAt);
        if (chapter.UpdatedAt <= newestScene) return;

        _logger.LogWarning(
            "Export of chapter {ChapterId} ('{ChapterTitle}', book {BookId}) took its {SceneCount} SCENES, " +
            "whose newest write is {SceneUpdatedAt:o}, but the chapter row was itself written at " +
            "{ChapterUpdatedAt:o}. A chapter and its scenes are separate stores and PageDraft does not merge " +
            "them, so any chapter-level edit made after that scene write is not in the exported file.",
            chapter.Id, chapter.Title, chapter.BookId, written.Count, newestScene, chapter.UpdatedAt);
    }

    /// <summary>
    /// The SFDT documents a chapter contributes to an export, in reading order: its scenes when they hold the
    /// writing (<see cref="ChapterTextSource.ScenesHoldTheChaptersCurrentText"/>), otherwise the chapter's own stored document.
    /// Empty means the chapter has nothing renderable, which the book path reports as a skipped chapter and
    /// the chapter path answers as <see cref="BookExportOutcome.NothingWritten"/>.
    ///
    /// Unrenderable units are dropped by the same <see cref="HasRenderableContent"/> guard the chapter row
    /// goes through - which already knows <see cref="SceneService"/>'s empty default. A chapter whose scenes
    /// hold the writing but are ALL blank therefore contributes nothing and is reported, rather than silently
    /// falling back to a pre-split draft the author has replaced with nothing.
    /// </summary>
    internal static IReadOnlyList<string> RenderableUnitsOf(Chapter chapter, IReadOnlyList<Scene>? scenes)
        => RenderableUnitSourcesOf(chapter, scenes).Select(u => u.Sfdt).ToList();

    /// <summary>
    /// <see cref="RenderableUnitsOf"/> with each unit's identity kept: the chapter row (<c>SceneId</c> null) or
    /// the scene it came from. The annotated export needs it to find the unit's OWN proofread result (Chapter
    /// scope keyed by chapter, Scene scope keyed by scene); the plain export ignores it.
    /// </summary>
    internal static IReadOnlyList<RenderableUnit> RenderableUnitSourcesOf(Chapter chapter, IReadOnlyList<Scene>? scenes)
    {
        if (ChapterTextSource.ScenesHoldTheChaptersCurrentText(scenes))
        {
            return scenes!
                .Where(s => HasRenderableContent(s.ContentSfdt))
                .Select(s => new RenderableUnit(s.ContentSfdt!, chapter.Id, s.Id))
                .ToList();
        }

        return HasRenderableContent(chapter.ContentSfdt)
            ? new[] { new RenderableUnit(chapter.ContentSfdt, chapter.Id, SceneId: null) }
            : Array.Empty<RenderableUnit>();
    }

    /// <summary>
    /// Whether a chapter's stored SFDT is something the converter can turn into a document at all.
    /// Syncfusion cannot load an empty document and fails the whole book's export with a 500: the
    /// <c>Chapter.ContentSfdt</c> default <c>"{}"</c> (a chapter never saved in the editor), and
    /// <c>{"sections":[]}</c> or <c>{"sections":[{"blocks":[]}]}</c> (<see cref="SceneService"/>'s empty default)
    /// throw <c>KeyNotFoundException("sfdt")</c>. So the test is structural: is there a block anywhere?
    /// Deliberately narrow: dropping a chapter with content is data loss, a corrupt one is a fault to surface.
    /// Anything not recognizably empty (not JSON, a non-object root, no <c>sections</c>, a non-array
    /// <c>sections</c>/<c>blocks</c>) counts as renderable and is allowed to throw.
    /// </summary>
    internal static bool HasRenderableContent(string? contentSfdt)
    {
        if (string.IsNullOrWhiteSpace(contentSfdt)) return false;

        var trimmed = contentSfdt.Trim();
        // The entity default, kept as its own case: it is a JSON object with no "sections" property, which the
        // structural walk below deliberately treats as unrecognized-and-therefore-loud.
        if (trimmed == "{}") return false;

        JsonDocument parsed;
        try
        {
            parsed = JsonDocument.Parse(trimmed);
        }
        catch (JsonException)
        {
            return true; // Not JSON at all: a fault to surface, not a chapter to drop.
        }

        using (parsed)
        {
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return true;
            if (!root.TryGetProperty("sections", out var sections)) return true;
            if (sections.ValueKind != JsonValueKind.Array) return true;

            foreach (var section in sections.EnumerateArray())
            {
                if (section.ValueKind != JsonValueKind.Object) return true;
                // A section with no "blocks" at all is the same empty shape one level down, not a fault.
                if (!section.TryGetProperty("blocks", out var blocks)) continue;
                if (blocks.ValueKind != JsonValueKind.Array) return true;
                if (blocks.GetArrayLength() > 0) return true;
            }

            return false;
        }
    }

    /// <summary>
    /// A download filename from an author-supplied title: <c>{sanitized title}.docx</c>, falling back to
    /// <paramref name="fallbackStem"/> when the title is blank, consists entirely of characters a filename
    /// cannot carry, or would land on a Windows device name.
    ///
    /// Hebrew is preserved, which is the point - the primary language is Hebrew and stripping to ASCII would
    /// hand every Hebrew-titled book the fallback name. ASP.NET Core's <c>File(..., fileName)</c> emits both a
    /// <c>filename</c> (ASCII approximation) and a <c>filename*=UTF-8''...</c> parameter, and every browser
    /// this product targets reads the latter.
    /// </summary>
    internal static string BuildFileName(string? title, string fallbackStem, string? suffix = null)
    {
        var stem = SanitizeFileNameStem(title);
        if (stem.Length == 0) stem = fallbackStem;
        return stem + (suffix ?? string.Empty) + ".docx";
    }

    /// <summary>
    /// Strips <see cref="InvalidFileNameChars"/> and control characters, collapses whitespace, trims and caps the
    /// length; empty when nothing usable survives, the caller's cue for its fallback. Nothing here asks the host
    /// OS, so the result is the same on every host (see <see cref="InvalidFileNameChars"/>). Trailing dots and
    /// spaces go because Windows drops them and would save a name other than the header's. A Windows device name
    /// (<see cref="ReservedDeviceNames"/>) returns empty rather than a mangled name the author never chose.
    /// </summary>
    internal static string SanitizeFileNameStem(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;

        var builder = new System.Text.StringBuilder(title.Length);
        var pendingSpace = false;

        for (var i = 0; i < title.Length; i++)
        {
            var ch = title[i];
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (char.IsControl(ch) || InvalidFileNameChars.IndexOf(ch) >= 0) continue;

            // An emoji or a rare CJK glyph is ONE character to the author and TWO UTF-16 code units here. The
            // pair is appended and counted as a unit so the cap can never cut between its halves - a lone
            // surrogate is not text, and encoding one into the header's filename* parameter yields a
            // replacement character in the name the reader sees. A surrogate with no partner is dropped for
            // the same reason.
            var isPair = char.IsHighSurrogate(ch) && i + 1 < title.Length && char.IsLowSurrogate(title[i + 1]);
            if (char.IsSurrogate(ch) && !isPair) continue;

            var separator = pendingSpace ? 1 : 0;
            if (builder.Length + separator + (isPair ? 2 : 1) > MaxFileNameStemLength) break;

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(ch);
            if (isPair) builder.Append(title[++i]);
        }

        var stem = builder.ToString().TrimEnd(' ', '.');
        return IsReservedDeviceName(stem) ? string.Empty : stem;
    }

    /// <summary>
    /// Whether a sanitized stem would resolve to a Windows device. The reservation is on the segment before
    /// the first dot, so "CON", "con.docx" and "Com1.v2" are all the same reserved name.
    /// </summary>
    private static bool IsReservedDeviceName(string stem)
    {
        if (stem.Length == 0) return false;

        var dot = stem.IndexOf('.');
        var baseName = (dot < 0 ? stem : stem[..dot]).TrimEnd(' ');
        return ReservedDeviceNames.Contains(baseName);
    }
}
