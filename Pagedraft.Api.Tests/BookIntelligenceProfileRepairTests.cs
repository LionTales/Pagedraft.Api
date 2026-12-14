using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Services;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Real-path coverage of the analysis-output repair on the book-profile path
/// (<see cref="BookIntelligenceService.BuildBookProfileAsync"/>). The profile's CharacterAnalysis and
/// StoryAnalysis come from <see cref="UnifiedAnalysisService.RunRawAsync"/> with <c>structuredJson: null</c>,
/// where the shared repair seam is a strict no-op for those types, so the build repairs their JSON in its own
/// hook before persisting <c>CharactersJson</c> / <c>StoryStructureJson</c>. Unit tests that call the glossary
/// with a synthetic structuredJson cannot see that seam; these drive the real build (real
/// UnifiedAnalysisService + BookContextAssembler, in-memory DB, fake IAiRouter) and assert on the STORED JSON.
/// </summary>
public class BookIntelligenceProfileRepairTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    // A leak-containing, MARKDOWN-FENCED CharacterAnalysis payload: the leak "(Action)" lives in the repairable
    // `description` prose; `name` (proper noun) and `role` (enum) must survive byte-identical.
    private const string CharacterAnalysisLeakJson = """
        ```json
        {
          "characters": [
            { "name": "דנה", "role": "protagonist", "description": "גיבורה שמניעה את ה-(Action) המרכזי של הסיפור", "arc": "מפחד אל עבר תקווה", "firstAppearanceChapter": 1 }
          ],
          "relationships": [],
          "summary": "סיכום מערך הדמויות."
        }
        ```
        """;

    // A leak-containing, MARKDOWN-FENCED StoryAnalysis payload: the leak "(Action)" lives in the repairable
    // `plotStructure.risingAction` prose; the conflict `type`/`status` enums must survive byte-identical.
    private const string StoryAnalysisLeakJson = """
        ```json
        {
          "plotStructure": {
            "setup": "הצגת המצב ההתחלתי",
            "risingAction": "העלייה בעימות עם (Action) מהיר וטעון",
            "climax": "שיא העלילה",
            "fallingAction": "אירועים לאחר השיא",
            "resolution": "הסיום"
          },
          "pacing": "קצב מהיר",
          "conflicts": [ { "type": "external", "description": "עימות חיצוני מרכזי", "status": "ongoing" } ],
          "summary": "סיכום מבנה הסיפור."
        }
        ```
        """;

    private const string BookOverviewJson = """
        { "genre": "פנטזיה", "subGenre": "אפי", "targetAudience": "מבוגרים", "literatureLevel": 3, "estimatedReadingTimeMinutes": 120, "languageRegister": "רשמי", "summary": "סקירה כללית." }
        """;

    /// <summary>
    /// The Synopsis the router returns on the profile build: synopsis-shaped (two paragraphs, third person)
    /// and repairable. "(Action)" is a closed-glossary term
    /// (LiteraryTermGlossary.Terms["action"] = "פעולה") the glossary stage rewrites with no model call; "Daniel"
    /// opens a paragraph, a Title-Case Latin proper noun that is sentence-initial and so NOT spared by the
    /// classifier's mid-sentence rule. Together they make
    /// <see cref="BuildBookProfileAsync_UnderTheShippedConfig_RepairsSynopsis"/> a real assertion.
    /// </summary>
    private const string SynopsisText =
        "תקציר קצר של הספר בגוף שלישי, ובו (Action) מרכזית שמניעה את העלילה קדימה.\n" +
        "Daniel הוא הדמות שסביבה נבנה הסיפור, והמסע שלו נמשך עד הפרק האחרון.";

    // A QA {answer, citations, confidence} envelope (the shape QAHe requests). The `answer` prose is what the
    // ask card must render; `confidence` is an English enum that must survive. "confidence" is the distinctive
    // token the router keys QA on (no profile prompt contains it).
    private const string QaAnswerJson = """
        {
          "answer": "הדמות המרכזית עוברת מסע של גדילה לאורך הפרק.",
          "citations": [ { "chapterNumber": 1, "chapterTitle": "פרק 1", "relevantExcerpt": "ציטוט רלוונטי" } ],
          "confidence": "high"
        }
        """;

    /// <summary>
    /// Router keyed on the analysis prompt, the only thing that tells BookOverview / CharacterAnalysis /
    /// StoryAnalysis apart here (all three map to the same AiTaskType). Each prompt carries a distinctive JSON key:
    /// "plotStructure", "characters", "genre", and QA's "confidence"; anything else is the Synopsis prompt.
    /// </summary>
    private static Mock<IAiRouter> BuildRouter()
    {
        var mock = new Mock<IAiRouter>();
        mock.Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AiRequest req, CancellationToken _) =>
            {
                var instr = req.Instruction ?? string.Empty;
                string content =
                    instr.Contains("plotStructure") ? StoryAnalysisLeakJson :
                    instr.Contains("\"characters\"") ? CharacterAnalysisLeakJson :
                    instr.Contains("\"genre\"") ? BookOverviewJson :
                    instr.Contains("confidence") ? QaAnswerJson :
                    SynopsisText;
                return new AiResponse { Content = content, Model = "gemma4:12b", Provider = "test" };
            });
        return mock;
    }

    private static ServiceProvider BuildProvider(
        Mock<IAiRouter> router,
        AnalysisRepairOptions? repair,
        IBookEntityProvider? entityProvider = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(opt => opt.UseInMemoryDatabase(Guid.NewGuid().ToString()));

        services.AddSingleton(router.Object);
        services.Configure<AiOptions>(o =>
        {
            // Large budget so the whole flat-summary context fits (no chapters dropped).
            o.BookContextTokenBudget = 1_000_000;
            o.AnalysisRepair = repair;
        });
        services.Configure<Pagedraft.Api.Services.Analysis.Hebrew.HebrewStyleOptions>(_ => { });

        // Shared infra and the full flat/structured analysis graph.
        services.AddSingleton<SfdtConversionService>();
        services.AddSingleton<PromptFactory>();
        services.AddSingleton<AnalysisProgressTracker>();
        services.AddSingleton<SuggestionDiffService>();
        services.AddSingleton<BookSummaryBuildRegistry>();
        services.AddSingleton<Pagedraft.Api.Services.Analysis.Hebrew.KtivMaleChecker>();
        services.AddScoped<ChapterBriefService>();
        services.AddScoped<BookSummaryService>();
        services.AddScoped<BookContextAssembler>();
        services.AddScoped<IAnalysisContextService, AnalysisContextService>();
        services.AddScoped<AnalysisRepairService>();
        services.AddScoped<DynamicTermRepairService>();
        if (entityProvider is null)
        {
            services.AddSingleton<IBookEntityProvider, BookEntityProvider>();
        }
        else
        {
            services.AddSingleton(entityProvider); // spy on WHICH bookId the raw seam asks for
        }
        services.AddScoped<UnifiedAnalysisService>();
        services.AddScoped<BookIntelligenceService>();

        return services.BuildServiceProvider();
    }

    /// <summary>Seeds a Hebrew book with two chapters, each carrying a flat ChunkSummary so the assembler produces
    /// a non-empty context (flat-fallback path) and BuildBookProfileAsync has summaries to run against.</summary>
    private static async Task<Guid> SeedHebrewBookAsync(AppDbContext db)
    {
        var bookId = Guid.NewGuid();
        db.Books.Add(new Book { Id = bookId, Title = "ספר בדיקה", Language = "he" });
        for (var i = 0; i < 2; i++)
        {
            var chId = Guid.NewGuid();
            db.Chapters.Add(new Chapter { Id = chId, BookId = bookId, Order = i, Title = $"פרק {i}", ContentText = $"תוכן פרק {i}." });
            db.ChunkSummaries.Add(new ChunkSummary
            {
                BookId = bookId, ChapterId = chId, Language = "he",
                SummaryText = $"סיכום פרק {i}: הגיבורה יוצאת למסע ומתמודדת עם עימות מרכזי.",
                StructuredJson = null
            });
        }
        await db.SaveChangesAsync();
        return bookId;
    }

    /// <summary>The core coverage: with the shipped repair layer ({ Enabled:true, GuardOnly:true }) on a Hebrew
    /// book, the STORED CharactersJson + StoryStructureJson have the English leak Hebraised, the model's markdown
    /// fence stripped (clean JSON), and every proper noun / enum / structural field left intact.</summary>
    [Fact]
    public async Task BuildBookProfileAsync_HebrewBook_RepairsLeakInStoredCharacterAndStoryJson()
    {
        using var provider = BuildProvider(
            BuildRouter(), new AnalysisRepairOptions { Enabled = true, GuardOnly = true });
        var db = provider.GetRequiredService<AppDbContext>();
        var bookId = await SeedHebrewBookAsync(db);

        var svc = provider.GetRequiredService<BookIntelligenceService>();
        var profile = await svc.BuildBookProfileAsync(bookId, "he", CancellationToken.None);

        // CharacterAnalysis: leak Hebraised, fence stripped, structure preserved. The stored JSON is serialized
        // with no custom encoder, which escapes non-ASCII as \uXXXX, so the Hebrew is asserted on the
        // DESERIALIZED field, not as a substring of the raw JSON (the FE's JSON.parse decodes it the same way).
        var charactersJson = profile.CharactersJson!;
        Assert.DoesNotContain("```", charactersJson);        // reserialized to CLEAN JSON (FE JSON.parse-safe)
        Assert.DoesNotContain("(Action)", charactersJson);   // the leak is gone

        var chars = JsonSerializer.Deserialize<CharacterAnalysisResult>(charactersJson, JsonOpts)!;
        var hero = Assert.Single(chars.Characters);
        Assert.Equal("דנה", hero.Name);                      // proper noun untouched
        Assert.Equal("protagonist", hero.Role);              // enum untouched
        Assert.Contains("(פעולה)", hero.Description);        // the repaired prose field
        Assert.DoesNotContain("Action", hero.Description);

        // StoryAnalysis: leak Hebraised in plotStructure prose, enums and structure preserved.
        var storyJson = profile.StoryStructureJson!;
        Assert.DoesNotContain("```", storyJson);
        Assert.DoesNotContain("(Action)", storyJson);

        var story = JsonSerializer.Deserialize<StoryAnalysisResult>(storyJson, JsonOpts)!;
        Assert.Contains("(פעולה)", story.PlotStructure.RisingAction);
        Assert.DoesNotContain("Action", story.PlotStructure.RisingAction);
        var conflict = Assert.Single(story.Conflicts);
        Assert.Equal("external", conflict.Type);             // enum untouched
        Assert.Equal("ongoing", conflict.Status);            // enum untouched
    }

    /// <summary>The hook is gated: with the repair layer disabled the profile stores the raw model output
    /// verbatim (fence and English leak intact).</summary>
    [Fact]
    public async Task BuildBookProfileAsync_RepairDisabled_StoresRawUnrepairedJson()
    {
        using var provider = BuildProvider(
            BuildRouter(), new AnalysisRepairOptions { Enabled = false });
        var db = provider.GetRequiredService<AppDbContext>();
        var bookId = await SeedHebrewBookAsync(db);

        var svc = provider.GetRequiredService<BookIntelligenceService>();
        var profile = await svc.BuildBookProfileAsync(bookId, "he", CancellationToken.None);

        // Layer off → raw model output stored unchanged (fence + leak present, no Hebraisation).
        Assert.Contains("```json", profile.CharactersJson);
        Assert.Contains("(Action)", profile.CharactersJson);
        Assert.DoesNotContain("(פעולה)", profile.CharactersJson);
        Assert.Contains("(Action)", profile.StoryStructureJson);
    }

    /// <summary>
    /// Book-scoped QA (`/ask`) must persist with a NULL ChapterId: on SQL Server a Guid.Empty ChapterId violates
    /// FK_AnalysisResults_Chapters_ChapterId (no chapter has that id), a 500 on every ask. The in-memory provider
    /// does not enforce FKs, so this asserts the value the code writes.
    /// </summary>
    [Fact]
    public async Task AskAsync_BookScopedQA_PersistsWithNullChapterId()
    {
        using var provider = BuildProvider(
            BuildRouter(), new AnalysisRepairOptions { Enabled = true, GuardOnly = true });
        var db = provider.GetRequiredService<AppDbContext>();
        var bookId = await SeedHebrewBookAsync(db);

        var svc = provider.GetRequiredService<BookIntelligenceService>();
        var result = await svc.AskAsync(bookId, "מיהי הדמות המרכזית בספר?", "he", CancellationToken.None);

        Assert.Null(result.ChapterId);                 // book-scoped => no owning chapter
        Assert.Equal(AnalysisScope.Book, result.Scope);
        Assert.Equal(bookId, result.BookId);
        Assert.Equal(AnalysisType.QA, result.AnalysisType);

        // ResultText surfaces the parsed `answer` prose (what the ask card renders), NOT the raw JSON envelope;
        // StructuredResult keeps the full {answer, citations, confidence} shape for the citations line.
        Assert.Equal("הדמות המרכזית עוברת מסע של גדילה לאורך הפרק.", result.ResultText);
        Assert.DoesNotContain("\"citations\"", result.ResultText);   // envelope not leaked into the display text
        Assert.Contains("\"confidence\"", result.StructuredResult!);  // ...but preserved in the structured result

        // It persisted, with a null ChapterId.
        var persisted = await db.AnalysisResults.FirstAsync(a => a.Id == result.Id);
        Assert.Null(persisted.ChapterId);
        Assert.Equal(AnalysisScope.Book, persisted.Scope);
    }

    /// <summary>
    /// Under the shipped <c>Ai:AnalysisRepair</c> block (loaded from appsettings.json), the persisted
    /// <c>BookProfile.Synopsis</c> is repaired: RunRawAsync's second half repairs it with
    /// <c>structuredJson: null</c>, the shape the plain-text dispatch arm handles. (a) <c>(Action)</c> becomes
    /// <c>(פעולה)</c>, so the arm is reached on the profile path; (b) <c>Daniel</c>, a Title-Case Latin name at a
    /// paragraph head, survives, spared by ForeignRunClassifier rule (7b) with no model call. The CharactersJson
    /// control and (a) prove the layer was live, so (b) cannot pass because it was off.
    /// </summary>
    [Fact]
    public async Task BuildBookProfileAsync_UnderTheShippedConfig_RepairsSynopsis()
    {
        // The shipped Mode runs the dynamic stage; the stub entity provider's empty LEAVE set spares nothing, so
        // only the classifier rule can satisfy the paragraph-head assertion below.
        var router = BuildRouter();
        using var provider = BuildProvider(
            router, ShippedAnalysisRepairConfig.Load(), new StubBookEntityProvider());
        var db = provider.GetRequiredService<AppDbContext>();
        var bookId = await SeedHebrewBookAsync(db);

        var profile = await provider.GetRequiredService<BookIntelligenceService>()
            .BuildBookProfileAsync(bookId, "he", CancellationToken.None);

        // CONTROL: the repair layer was live in this build (a repaired type on the same path).
        Assert.DoesNotContain("(Action)", profile.CharactersJson);
        Assert.Contains("(פעולה)", JsonSerializer
            .Deserialize<CharacterAnalysisResult>(profile.CharactersJson!, JsonOpts)!.Characters[0].Description);

        // (a) Synopsis IS repaired on the profile path.
        Assert.True(profile.Synopsis is not null && profile.Synopsis.Contains("(פעולה)"),
            "BookProfile.Synopsis still carries the raw English leak, i.e. the repair layer no longer touches " +
            "Synopsis on the profile path.\n" +
            $"  expected to contain: (פעולה)\n  actual:   {profile.Synopsis}\n" +
            "f2 ENABLED Synopsis on 2026-07-28 (PerType key true in both appsettings files + a plain-text " +
            "dispatch arm in GlossaryRepairPass.Apply and DynamicTermRepairService.ApplyAsync) after q2 " +
            "cleared the shipped bar: preservation 100% (6/6), 0 false positives, over-rewrite 0, cleaning " +
            "100% (3/3). If Synopsis is being rolled back, flip the key in BOTH files and update this test " +
            "plus AnalysisRepairConfigParityTests.DecisionFor. See `## q2 quality-gate results` / `## f2 outcome`.");
        Assert.DoesNotContain("(Action)", profile.Synopsis!);

        // (b) The paragraph-head proper noun is spared; with an empty entity set only classifier rule (7b) can.
        Assert.Contains("Daniel", profile.Synopsis!);
        Assert.DoesNotContain("דניאל", profile.Synopsis!);

        // No TermRepair call at all: every planted leak is in the glossary, so the only foreign run the dynamic
        // stage could receive is `Daniel`, which rule (7b) leaves. The control that DOES reach the model is in
        // AnalysisRepairExclusionRegressionTests.ShippedSynopsis_ParagraphHeadProperNoun_NeverReachesTheRepairModel.
        router.Verify(
            r => r.CompleteAsync(It.Is<AiRequest>(q => q.TaskType == AiTaskType.TermRepair), It.IsAny<CancellationToken>()),
            Times.Never,
            "A TermRepair model call was made during this profile build. The only foreign run in the fixture is " +
            "the paragraph-head proper noun `Daniel`, so this means ForeignRunClassifier rule (7b) stopped " +
            "sparing it - which is exactly the false positive q1 measured (Chekhov -> צ'כוב) and c3/q2 closed.");
    }

    // The raw seam's bookId, asserted at the call sites. In production code outside UnifiedAnalysisService, only
    // BookIntelligenceService calls RunRawAsync / RunRawDeferredRepairAsync, with the bookId at each call; a dropped id
    // reaches the repair layer as Guid.Empty, an empty proper-noun LEAVE set. The spy records every bookId asked for.

    /// <summary>The dynamic stage is what consults IBookEntityProvider, so the seam is only observable under a
    /// Mode that runs it (the shipped default). Mode=Glossary/Off never asks the provider at all.</summary>
    private static AnalysisRepairOptions DynamicRepairOptions() => new()
    {
        Enabled = true,
        GuardOnly = true,
        Mode = AnalysisRepairMode.GlossaryThenDynamic
    };

    /// <summary>Seeds a Hebrew book with one chapter and NO ChunkSummary, so SummarizeChaptersAsync actually runs
    /// the chapter (the freshness / user-edited guards both skip a chapter that already has one).</summary>
    private static async Task<Guid> SeedUnsummarizedHebrewBookAsync(AppDbContext db)
    {
        var bookId = Guid.NewGuid();
        db.Books.Add(new Book { Id = bookId, Title = "ספר בדיקה", Language = "he" });
        db.Chapters.Add(new Chapter
        {
            Id = Guid.NewGuid(), BookId = bookId, Order = 0, Title = "פרק 1",
            ContentText = "הגיבורה יוצאת למסע ומתמודדת עם עימות מרכזי."
        });
        await db.SaveChangesAsync();
        return bookId;
    }

    /// <summary>SummarizeChaptersAsync, the seam whose output is PERSISTED to ChunkSummary.SummaryText, passes
    /// the real bookId, so the summary's character names are matched against THIS book's entity set.</summary>
    [Fact]
    public async Task SummarizeChaptersAsync_PassesRealBookId_ToBookEntityProvider()
    {
        var entities = new StubBookEntityProvider();
        using var provider = BuildProvider(BuildRouter(), DynamicRepairOptions(), entities);
        var db = provider.GetRequiredService<AppDbContext>();
        var bookId = await SeedUnsummarizedHebrewBookAsync(db);

        await provider.GetRequiredService<BookIntelligenceService>()
            .SummarizeChaptersAsync(bookId, "he", CancellationToken.None);

        Assert.NotEmpty(entities.RequestedBookIds);                 // the repair layer reached the provider
        Assert.All(entities.RequestedBookIds, id => Assert.Equal(bookId, id));
        Assert.DoesNotContain(Guid.Empty, entities.RequestedBookIds); // ...never with the dropped-id sentinel
    }

    /// <summary>BuildBookProfileAsync makes four RunRawAsync calls (BookOverview / Synopsis / CharacterAnalysis /
    /// StoryAnalysis); every one of them must carry the real bookId.</summary>
    [Fact]
    public async Task BuildBookProfileAsync_PassesRealBookId_ToBookEntityProvider()
    {
        var entities = new StubBookEntityProvider();
        using var provider = BuildProvider(BuildRouter(), DynamicRepairOptions(), entities);
        var db = provider.GetRequiredService<AppDbContext>();
        var bookId = await SeedHebrewBookAsync(db);

        await provider.GetRequiredService<BookIntelligenceService>()
            .BuildBookProfileAsync(bookId, "he", CancellationToken.None);

        Assert.NotEmpty(entities.RequestedBookIds);
        Assert.All(entities.RequestedBookIds, id => Assert.Equal(bookId, id));
        Assert.DoesNotContain(Guid.Empty, entities.RequestedBookIds);
    }

    /// <summary>
    /// BuildBookProfileAsync persists BookProfile.CharactersJson, one of the sources BookEntityProvider harvests
    /// its per-book proper-noun LEAVE set from. The provider caches that set per book, so without an invalidation
    /// the ordinary sequence (analyse a chapter on a fresh book, the set is built with no character names, the
    /// profile build produces them, nothing refreshes) keeps this book's character names from the classifier and
    /// the repair model rewrites them. Asserted at the call site with the spy.
    /// </summary>
    [Fact]
    public async Task BuildBookProfileAsync_InvalidatesTheBookEntityCache()
    {
        var entities = new StubBookEntityProvider();
        using var provider = BuildProvider(BuildRouter(), DynamicRepairOptions(), entities);
        var db = provider.GetRequiredService<AppDbContext>();
        var bookId = await SeedHebrewBookAsync(db);

        Assert.Empty(entities.InvalidatedBookIds);

        await provider.GetRequiredService<BookIntelligenceService>()
            .BuildBookProfileAsync(bookId, "he", CancellationToken.None);

        Assert.Contains(bookId, entities.InvalidatedBookIds);
        Assert.DoesNotContain(Guid.Empty, entities.InvalidatedBookIds);
    }
}
