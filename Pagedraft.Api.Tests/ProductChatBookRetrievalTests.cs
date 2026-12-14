using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Pagedraft.Api.Services.Chat;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// <see cref="BookChatContextReader"/> against a REAL database (in-memory EF), because the properties
/// pinned here are about WHICH ROWS ARE READ and a stubbed reader has no rows: artifacts keyed on the
/// BOOK's language rather than the answer's, the author's own edited summary on a chapter the question
/// escalated, and the ambient chapter's id reconciled against the current rows. Each needs a seeded
/// state (an English question about a Hebrew book, an author-edited summary on an escalated chapter).
///
/// <para>NO MODEL, NO GPU, NO NETWORK. The router is a strict mock that is never reached: every path
/// exercised here is a read.</para>
/// </summary>
public class ProductChatBookRetrievalTests
{
    private const string HebrewQuestionAboutChapter = "מה קורה בפרק 8?";
    private const string EnglishQuestionAboutPacing = "What does the review say about pacing in my book?";

    private static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();

        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));

        // The router is registered because the service graph requires it; nothing in a READ path calls it,
        // and a call would be a defect this fixture should surface rather than tolerate.
        var router = new Mock<IAiRouter>(MockBehavior.Strict);
        services.AddSingleton(router.Object);

        services.AddSingleton<PromptFactory>();
        services.AddSingleton<SfdtConversionService>();
        services.Configure<AiOptions>(_ => { });

        services.AddSingleton<AnalysisProgressTracker>();
        services.AddSingleton<BookSummaryBuildRegistry>();
        services.AddSingleton<BookReviewBuildRegistry>();
        services.AddSingleton<StyleBaselineBuildRegistry>();
        services.AddSingleton<IBookEntityProvider, BookEntityProvider>();

        services.AddScoped<ChapterBriefService>();
        services.AddScoped<BookSummaryService>();
        services.AddScoped<BookContextAssembler>();
        services.AddScoped<IAnalysisContextService, AnalysisContextService>();
        services.AddScoped<StyleBaselineService>();
        services.AddScoped<DynamicTermRepairService>();
        services.AddScoped<BookReviewService>();
        services.AddScoped<IBookChatContextReader, BookChatContextReader>();

        return services.BuildServiceProvider();
    }

    /// <summary>The model stamp a brief must carry to count as FRESH, read from the SAME resolver the
    /// status count and the composer read it from - so the fixture cannot be fresh for one and stale for
    /// the other.</summary>
    private static string? ActiveSummarizationModel(ServiceProvider provider)
        => provider.GetRequiredService<BookSummaryService>().ActiveSummarizationModel;

    private static string L0Json(int order) => JsonSerializer.Serialize(new StructuredChunkSummaryData
    {
        PlotEvents = new[] { $"מרים מגיעה אל הבית הישן בפרק {order}.", $"דורון מוצא את היומן בפרק {order}." },
        CharacterStates = new[] { new ChapterCharacterState { Name = "מרים", State = "נחושה", EmotionalArc = "חשש להחלטה" } },
        ThematicMarkers = new[] { "סודות משפחתיים", "קצב" },
        ToneNotes = "טון מהורהר עם מתח גובר.",
        OpenThreads = new[] { "מי שלח את המכתב האנונימי." },
    });

    /// <summary>
    /// Seeds one book with <paramref name="chapterCount"/> chapters and a FRESH structured brief per
    /// chapter, a book-level rollup, and two findings - all under <paramref name="artifactLanguage"/>,
    /// which is deliberately a SEPARATE argument from <paramref name="bookLanguage"/> so a test can seed
    /// the states where the two disagree.
    /// </summary>
    private static Guid Seed(
        ServiceProvider provider,
        string bookLanguage,
        string artifactLanguage,
        int chapterCount = 8,
        bool seedArtifacts = true,
        string? chapterTextForLastChapter = null,
        string? authorEditedSummaryForLastChapter = null)
    {
        var db = provider.GetRequiredService<AppDbContext>();
        var model = ActiveSummarizationModel(provider);

        var builtAt = DateTimeOffset.UtcNow;
        var chapterUpdatedAt = builtAt.AddHours(-1);   // brief built AFTER the chapter's last edit = fresh

        var bookId = Guid.NewGuid();
        db.Books.Add(new Book
        {
            Id = bookId, Title = "צל הירח", Language = bookLanguage,
            CreatedAt = chapterUpdatedAt, UpdatedAt = chapterUpdatedAt
        });

        for (var order = 0; order < chapterCount; order++)
        {
            var chapterId = Guid.NewGuid();
            var isLast = order == chapterCount - 1;

            db.Chapters.Add(new Chapter
            {
                Id = chapterId, BookId = bookId, Order = order, Title = $"פרק {order}",
                ContentText = isLast && chapterTextForLastChapter != null ? chapterTextForLastChapter : string.Empty,
                CreatedAt = chapterUpdatedAt, UpdatedAt = chapterUpdatedAt
            });

            if (!seedArtifacts) continue;

            db.ChunkSummaries.Add(new ChunkSummary
            {
                BookId = bookId, ChapterId = chapterId, Language = artifactLanguage,
                StructuredJson = L0Json(order), StructuredBuiltAt = builtAt, BuiltWithModel = model,
                CreatedAt = builtAt,
                SummaryText = isLast && authorEditedSummaryForLastChapter != null
                    ? authorEditedSummaryForLastChapter
                    : string.Empty,
                SummaryUserEdited = isLast && authorEditedSummaryForLastChapter != null,
                SummaryUserEditedAt = isLast && authorEditedSummaryForLastChapter != null ? builtAt : null,
            });
        }

        if (seedArtifacts)
        {
            db.BookSummaryBaselines.Add(new BookSummaryBaseline
            {
                BookId = bookId, Language = artifactLanguage,
                BookBriefJson = JsonSerializer.Serialize(new BookBrief
                {
                    Genre = "דרמה משפחתית", Synopsis = "רומן על משפחה באי קטן.",
                    Themes = new List<string> { "סודות משפחתיים" }
                }),
                BuiltChapterCount = chapterCount,
                CreatedAt = builtAt, UpdatedAt = builtAt
            });

            foreach (var dimension in new[] { "pacing", "character" })
            {
                db.BookFindings.Add(new BookFinding
                {
                    BookId = bookId, Language = artifactLanguage, Dimension = dimension,
                    Verdict = "improve", Severity = 2,
                    Rationale = $"הקצב באמצע הספר מאט ({dimension}).",
                    EvidenceJson = "[]", ChapterAnchorsJson = "[{\"order\":3}]",
                    CreatedAt = builtAt, UpdatedAt = builtAt
                });
            }
        }

        db.SaveChanges();
        return bookId;
    }

    private static async Task<BookChatContext> ReadAsync(
        ServiceProvider provider, Guid bookId, string question, string answerLanguage,
        AmbientChapterContext? ambient = null)
        => await provider.GetRequiredService<IBookChatContextReader>()
            .ReadAsync(bookId, question, answerLanguage, ambient ?? AmbientChapterContext.None,
                       CancellationToken.None);

    private static string StatusText(BookChatContext context)
        => context.Blocks.Single(b => b.Kind == BookArtifactKind.Status).Text;

    /// <summary>
    /// An ENGLISH question about a HEBREW book retrieves the book's own artifacts. Keyed on the answer's
    /// language, it would compute the status for a language the book has no rows in ("BLOCKED: the book
    /// briefs are not built"), and the model would send an author whose briefs ARE built to build them.
    /// </summary>
    [Fact]
    public async Task AnEnglishQuestionAboutAHebrewBook_RetrievesTheBooksOwnArtifacts()
    {
        using var provider = BuildProvider();
        var bookId = Seed(provider, bookLanguage: "he", artifactLanguage: "he");

        var context = await ReadAsync(provider, bookId, EnglishQuestionAboutPacing, answerLanguage: "en");
        var refs = context.References;

        Assert.Contains(refs, r => r.StartsWith(BookArtifactRefs.ChapterBriefPrefix, StringComparison.Ordinal));
        Assert.Contains(refs, r => r.StartsWith(BookArtifactRefs.FindingPrefix, StringComparison.Ordinal));
        Assert.Contains(BookArtifactRefs.BookBrief, refs);

        // AND THE STATUS IS THE BOOK'S REAL STATE, not the empty one a wrong key produces.
        var status = StatusText(context);
        Assert.Contains("with a current brief: 8", status, StringComparison.Ordinal);
        Assert.DoesNotContain("BLOCKED", status, StringComparison.Ordinal);
        Assert.Empty(context.Faults);
    }

    /// <summary>
    /// THE ANSWER LANGUAGE IS NOT AN INPUT TO RETRIEVAL AT ALL. Asserted as an EQUALITY between the two
    /// answer languages rather than as "English works too": a fix that merely widened the query to accept
    /// both languages would pass the test above while still letting the answer language steer what is
    /// read.
    /// </summary>
    [Fact]
    public async Task TheAnswerLanguage_ChangesNothingAboutWhatIsRetrieved()
    {
        using var provider = BuildProvider();
        var bookId = Seed(provider, bookLanguage: "he", artifactLanguage: "he");

        var inEnglish = await ReadAsync(provider, bookId, EnglishQuestionAboutPacing, answerLanguage: "en");
        var inHebrew = await ReadAsync(provider, bookId, EnglishQuestionAboutPacing, answerLanguage: "he");

        Assert.Equal(inHebrew.References.OrderBy(r => r, StringComparer.Ordinal),
                     inEnglish.References.OrderBy(r => r, StringComparer.Ordinal));
        Assert.Equal(StatusText(inHebrew), StatusText(inEnglish));

        // VACUITY GUARD: there is something real to compare - this book carries briefs, findings and a
        // book brief, not an empty set that would match itself under any keying at all.
        Assert.True(inEnglish.References.Count >= 5,
            $"expected a populated retrieval to compare, got [{string.Join(", ", inEnglish.References)}]");
    }

    /// <summary>
    /// A BOOK ROW WITH NO LANGUAGE KEYS WHERE THE PRODUCT WROTE THE ROWS, not where the reader is asking.
    /// <c>BooksController.ResolveBaselineLanguageAsync</c>, which its status endpoints and build POSTs
    /// use, normalizes a blank book language to "he", so that is where a blank-language book's briefs,
    /// findings and statuses live. Falling back to the answer language instead would make an English
    /// question about such a book report "not built" about a book that is built.
    /// </summary>
    [Fact]
    public async Task ABookWithNoLanguage_KeysWhereTheProductWroteTheRows_NotWhereTheReaderIsAsking()
    {
        using var provider = BuildProvider();

        // Exactly what a build POST would have written for a book row with no language.
        Assert.Equal("he", BaselineLanguageResolver.Normalize(string.Empty));
        var bookId = Seed(provider, bookLanguage: string.Empty, artifactLanguage: "he");

        var context = await ReadAsync(provider, bookId, EnglishQuestionAboutPacing, answerLanguage: "en");

        Assert.Contains(context.References,
            r => r.StartsWith(BookArtifactRefs.ChapterBriefPrefix, StringComparison.Ordinal));
        Assert.Contains("with a current brief: 8", StatusText(context), StringComparison.Ordinal);
        Assert.DoesNotContain("BLOCKED", StatusText(context), StringComparison.Ordinal);
    }

    /// <summary>
    /// AND WHEN THE BOOK GENUINELY HAS NOTHING BUILT, THE STATUS SAYS SO. This is the vacuity guard for
    /// the tests above: "with a current brief: 8" has to be a fact this reader can fail to produce, or
    /// those assertions are measuring a constant.
    /// </summary>
    [Fact]
    public async Task ABookWithNothingBuilt_ReportsNotBuilt_RatherThanAnythingElse()
    {
        using var provider = BuildProvider();
        var bookId = Seed(provider, bookLanguage: "he", artifactLanguage: "he", seedArtifacts: false);

        var context = await ReadAsync(provider, bookId, EnglishQuestionAboutPacing, answerLanguage: "en");

        Assert.DoesNotContain(context.References,
            r => r.StartsWith(BookArtifactRefs.ChapterBriefPrefix, StringComparison.Ordinal));
        Assert.Contains("with a current brief: 0", StatusText(context), StringComparison.Ordinal);
        Assert.Contains("BLOCKED", StatusText(context), StringComparison.Ordinal);
    }

    /// <summary>
    /// THE AUTHOR-FACING CHAPTER NAME LINE FOLLOWS THE ANSWER'S LANGUAGE, NOT THE RETRIEVAL LANGUAGE,
    /// pinned through the reader because the renderer alone sees one language. The model copies the line,
    /// and the answer's language also selects the grounding clause that tells it to copy, so keying on it
    /// keeps an instruction and its referent in one language. The book's language is a retrieval KEY that
    /// normalizes a blank to Hebrew, so keying on it would put a Hebrew frame into an English answer. The
    /// question is held constant, so the answer language is the only variable: it changes this line, and
    /// <see cref="TheAnswerLanguage_ChangesNothingAboutWhatIsRetrieved"/> shows it changes neither the
    /// references nor the status.
    /// </summary>
    [Theory]
    [InlineData("en", "the author calls this chapter: ", "המחבר קורא לפרק הזה: ")]
    [InlineData("he", "המחבר קורא לפרק הזה: ", "the author calls this chapter: ")]
    public async Task TheAuthorFacingChapterName_FollowsTheAnswersLanguage_NotTheBooksRetrievalLanguage(
        string answerLanguage, string expectedFrame, string forbiddenFrame)
    {
        using var provider = BuildProvider();
        var bookId = Seed(provider, bookLanguage: "he", artifactLanguage: "he");

        var context = await ReadAsync(
            provider, bookId, EnglishQuestionAboutPacing, answerLanguage: answerLanguage);

        var chapterBlocks = context.Blocks
            .Where(b => b.Kind == BookArtifactKind.ChapterBrief
                     || b.Kind == BookArtifactKind.ChapterText
                     || b.Kind == BookArtifactKind.AuthorSummary)
            .ToList();

        // VACUITY GUARD: the retrieval really carried chapter-scoped blocks, so the assertions below are
        // about rendered lines rather than about an empty set. The book is Hebrew and its artifacts are
        // Hebrew under BOTH rows, which is what makes this a test of the ANSWER language.
        Assert.NotEmpty(chapterBlocks);

        foreach (var block in chapterBlocks)
        {
            Assert.True(
                block.Text.Contains(expectedFrame, StringComparison.Ordinal),
                $"a {block.Kind} block retrieved for a {answerLanguage} answer about a HEBREW book does " +
                $"not carry the author-facing name line in the answer's language ('{expectedFrame}'). " +
                $"g5 measured the model copying this line verbatim, so its language is the language the " +
                $"author reads. Block text was:\n{block.Text}");

            Assert.False(
                block.Text.Contains(forbiddenFrame, StringComparison.Ordinal),
                $"a {block.Kind} block retrieved for a {answerLanguage} answer carries the frame in the " +
                $"OTHER language ('{forbiddenFrame}'), which means it was keyed on the book's retrieval " +
                $"language instead of on the answer's. Block text was:\n{block.Text}");
        }
    }

    /// <summary>
    /// Naming a chapter escalates it, and escalation withholds that chapter's structured brief, so the
    /// author's own edited summary must ride as a block of its own: inside the brief, "what did I write in
    /// my summary for chapter N" would be the one question whose answer never reaches the prompt. All
    /// three properties are asserted together, so the summary is not bought back by giving up what the
    /// exclusion protects: the raw text rides, the STRUCTURED brief does not, and the author's words do.
    /// </summary>
    [Fact]
    public async Task AnEscalatedChapters_AuthorEditedSummary_StillReachesThePrompt()
    {
        const string authorSummary = "בסיכום שלי כתבתי שמרים מבינה סוף סוף שהיומן אינו של אביה.";

        using var provider = BuildProvider();
        var bookId = Seed(
            provider, bookLanguage: "he", artifactLanguage: "he",
            chapterTextForLastChapter: "מרים פתחה את היומן והבינה שכתב היד אינו של אביה כלל.",
            authorEditedSummaryForLastChapter: authorSummary);

        // "פרק 8" resolves ONLY to order 7 on an 8-chapter book: the author counts from 1, so a bare
        // number names the one chapter they counted to (order N-1), and order 8 does not exist.
        var context = await ReadAsync(provider, bookId, HebrewQuestionAboutChapter, answerLanguage: "he");
        var refs = context.References;

        Assert.Equal(new[] { 7 }, context.EscalatedWholeChapters);
        Assert.Contains(BookArtifactRefs.ChapterText(7), refs);

        // The exclusion still protects what it was protecting: no structured brief for a chapter whose
        // full text is in the prompt.
        Assert.DoesNotContain(BookArtifactRefs.ChapterBrief(7), refs);

        // And the author's own words are reachable, with their own citation ref and their own block.
        Assert.Contains(BookArtifactRefs.ChapterSummary(7), refs);
        var block = context.Blocks.Single(b => b.Kind == BookArtifactKind.AuthorSummary);
        Assert.Contains(authorSummary, block.Text, StringComparison.Ordinal);
        Assert.Contains("the author's own summary", block.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// VACUITY GUARD for the test above: with NO author-edited summary the same escalating question
    /// produces no <c>chapter-summary</c> ref at all. Without this, a bug that emitted the block
    /// unconditionally (or emitted the machine-written flat summary, which no author stands behind) would
    /// pass the test above while quoting text to the author as their own writing.
    /// </summary>
    [Fact]
    public async Task AnEscalatedChapterTheAuthorNeverEdited_CarriesNoAuthorSummary()
    {
        using var provider = BuildProvider();
        var bookId = Seed(
            provider, bookLanguage: "he", artifactLanguage: "he",
            chapterTextForLastChapter: "מרים פתחה את היומן והבינה שכתב היד אינו של אביה כלל.");

        var context = await ReadAsync(provider, bookId, HebrewQuestionAboutChapter, answerLanguage: "he");

        Assert.Contains(BookArtifactRefs.ChapterText(7), context.References);
        Assert.DoesNotContain(BookArtifactRefs.ChapterSummary(7), context.References);
        Assert.DoesNotContain(context.Blocks, b => b.Kind == BookArtifactKind.AuthorSummary);
    }

    // The ambient open chapter needs a database: the property is WHICH ROW the ambient id resolves
    // against, and a stubbed reader has no rows. The selector's own rules are pinned in
    // ProductChatAmbientChapterTests; here, the id the client sent against the order the book has now.

    private const string HebrewDeicticQuestion = "מה קורה בפרק הזה?";

    private static Guid ChapterIdOf(ServiceProvider provider, Guid bookId, int order)
        => provider.GetRequiredService<AppDbContext>().Chapters
            .Single(c => c.BookId == bookId && c.Order == order).Id;

    /// <summary>
    /// A DEICTIC QUESTION REACHES THE OPEN CHAPTER'S RAW TEXT, end to end through the reader. This is the
    /// owner's shape: a Hebrew question that names no chapter, asked about the chapter on screen, needing
    /// the prose rather than the summary. The identical question with nothing open retrieves no chapter
    /// text at all.
    /// </summary>
    [Fact]
    public async Task ADeicticQuestion_EscalatesTheOpenChaptersText()
    {
        using var provider = BuildProvider();
        var bookId = Seed(
            provider, bookLanguage: "he", artifactLanguage: "he",
            chapterTextForLastChapter: "מרים פתחה את היומן והבינה שכתב היד אינו של אביה כלל.");

        var open = new AmbientChapterContext(ChapterIdOf(provider, bookId, 7), 7);

        var withChapterOpen = await ReadAsync(provider, bookId, HebrewDeicticQuestion, "he", open);

        Assert.Equal(new[] { 7 }, withChapterOpen.EscalatedWholeChapters);
        Assert.Contains(BookArtifactRefs.ChapterText(7), withChapterOpen.References);
        Assert.Empty(withChapterOpen.Faults);

        // With nothing open, the same question reaches no chapter text and asks which chapter.
        var withNothingOpen = await ReadAsync(provider, bookId, HebrewDeicticQuestion, "he");

        Assert.Empty(withNothingOpen.EscalatedWholeChapters);
        Assert.Empty(withNothingOpen.EscalatedExcerptChapters);
        Assert.True(withNothingOpen.Keys.NeedsChapterClarification);
    }

    /// <summary>
    /// THE ID DECIDES WHICH CHAPTER AND THE FRESHLY-READ ROW DECIDES ITS ORDER. The client's order is a
    /// snapshot from when the editor loaded the book, so a reorder since then makes it name a different
    /// chapter; trusting it would produce a confident answer about the wrong chapter of the author's own
    /// manuscript. Here the client sends the right id with a stale order and the retrieval still lands on
    /// the chapter the author is looking at.
    /// </summary>
    [Fact]
    public async Task AStaleAmbientOrder_LosesToTheIdsCurrentRow()
    {
        using var provider = BuildProvider();
        var bookId = Seed(
            provider, bookLanguage: "he", artifactLanguage: "he",
            chapterTextForLastChapter: "מרים פתחה את היומן והבינה שכתב היד אינו של אביה כלל.");

        var stale = new AmbientChapterContext(ChapterIdOf(provider, bookId, 7), ChapterOrder: 2);

        var context = await ReadAsync(provider, bookId, HebrewDeicticQuestion, "he", stale);

        Assert.Equal(new[] { 7 }, context.Keys.ChapterOrders);
        Assert.Contains(BookArtifactRefs.ChapterText(7), context.References);

        // VACUITY GUARD: the stale number names a REAL chapter of this book, so the id winning is a
        // decision. Asserted by resolving that order with NO id, which no change to which briefs ride can
        // falsify.
        var orderAlone = await ReadAsync(
            provider, bookId, HebrewDeicticQuestion, "he", new AmbientChapterContext(null, ChapterOrder: 2));
        Assert.Equal(new[] { 2 }, orderAlone.Keys.ChapterOrders);
    }

    /// <summary>
    /// AN ID THAT NO LONGER NAMES A CHAPTER OF THIS BOOK falls back to the sent order, range-checked
    /// against the same rows - and when that number is not a chapter either, nothing is ambient and the
    /// turn asks which chapter rather than grounding in whatever happened to be nearby.
    /// </summary>
    [Fact]
    public async Task AnAmbientIdThatIsNotAChapterOfThisBook_FallsBackToTheOrder_ThenToNothing()
    {
        using var provider = BuildProvider();
        var bookId = Seed(provider, bookLanguage: "he", artifactLanguage: "he");

        var deleted = new AmbientChapterContext(Guid.NewGuid(), ChapterOrder: 5);
        var fellBack = await ReadAsync(provider, bookId, HebrewDeicticQuestion, "he", deleted);
        Assert.Equal(new[] { 5 }, fellBack.Keys.ChapterOrders);

        var nothingUsable = new AmbientChapterContext(Guid.NewGuid(), ChapterOrder: 99);
        var resolvedNothing = await ReadAsync(provider, bookId, HebrewDeicticQuestion, "he", nothingUsable);
        Assert.Empty(resolvedNothing.Keys.ChapterOrders);
        Assert.True(resolvedNothing.Keys.NeedsChapterClarification);
    }

    /// <summary>
    /// AN AMBIENT-RESOLVED CHAPTER EXCERPTS EXACTLY LIKE AN EXPLICITLY-NAMED ONE, AND CARRIES THE LABEL.
    /// The label decides whether the answer may say "this chapter does not mention X" or must say "the
    /// parts I could read do not mention X".
    /// </summary>
    [Fact]
    public async Task AnAmbientChapterTooLargeToRideWhole_ExcerptsAndSaysSo()
    {
        // SIZED OFF THE BUDGET CONSTANT, NOT A LITERAL REPEAT COUNT: the loop doubles until the text
        // exceeds EscalationBudgetTokens, so it stays too large to ride whole whatever the slice becomes.
        // A fixed count fails this test the day the slice is raised, with nothing wrong in the code.
        var sentence = "מרים פתחה את היומן והבינה שכתב היד אינו של אביה כלל.";
        var repeats = 1;
        while (ProductChatBudget.EstimateTokens(string.Join(" ", Enumerable.Repeat(sentence, repeats)))
               <= BookChatExcerpts.EscalationBudgetTokens)
        {
            repeats *= 2;
        }

        var longChapter = string.Join(" ", Enumerable.Repeat(sentence, repeats));

        using var provider = BuildProvider();
        var bookId = Seed(
            provider, bookLanguage: "he", artifactLanguage: "he", chapterTextForLastChapter: longChapter);

        var open = new AmbientChapterContext(ChapterIdOf(provider, bookId, 7), 7);
        var context = await ReadAsync(provider, bookId, HebrewDeicticQuestion, "he", open);

        Assert.Equal(new[] { 7 }, context.EscalatedExcerptChapters);
        Assert.Empty(context.EscalatedWholeChapters);

        var text = context.Blocks.Single(b => b.Kind == BookArtifactKind.ChapterText).Text;
        Assert.Contains("EXCERPT, not the whole chapter", text, StringComparison.Ordinal);

        // And NOT the whole-chapter label, which is the one that licenses "this chapter does not mention
        // X". The two labels share their tail, so the comma is load-bearing in this assertion.
        Assert.DoesNotContain(", whole chapter]", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// A chapter the selector INTENDED to escalate whose text never rode along, because the chapter is
    /// empty. The brief exclusion keys on the text that actually rode, not on the intent: keyed on the
    /// intent, the chapter loses its brief and gains no text, the prompt carries nothing about the chapter
    /// the question named, and the citation vocabulary advertises a <c>chapter-brief</c> ref that was
    /// never carried.
    /// </summary>
    [Fact]
    public async Task AChapterThatEscalatedButHasNoText_KeepsItsBrief()
    {
        using var provider = BuildProvider();
        var bookId = Seed(provider, bookLanguage: "he", artifactLanguage: "he");   // every chapter empty

        var context = await ReadAsync(provider, bookId, HebrewQuestionAboutChapter, answerLanguage: "he");

        Assert.Empty(context.EscalatedWholeChapters);
        Assert.Empty(context.EscalatedExcerptChapters);
        Assert.DoesNotContain(BookArtifactRefs.ChapterText(7), context.References);

        // The named chapter is still answerable FROM ITS BRIEF, which is the whole point.
        Assert.Contains(BookArtifactRefs.ChapterBrief(7), context.References);

        // An empty chapter is not a fault: "chapter 8 has no text yet" is a true answer.
        Assert.Empty(context.Faults);
    }
}
