using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
/// Shared harness for the tier staleness suite. The router mock is tier-aware, which is what lets these
/// tests fail: in production the provider sets <see cref="AiResponse.Model"/> from the selection
/// <see cref="AiRouter"/> resolved, so the returned model follows the tier stamped on the request. The mock
/// reads <see cref="AiRequest.Tier"/> and answers with that tier's model, so an unstamped build comes back
/// with the local model id, the tier-aware freshness gate rejects it, and "permanently stale" shows up as a
/// red test rather than an extra LLM call per chapter in production.
/// </summary>
internal static class AiTierTestHarness
{
    internal const string Lang = "he";
    internal const string LocalProvider = "Ollama";
    internal const string CloudProvider = "OpenRouter";
    internal const string LocalLinguisticModel = "local-linguistic-model";
    internal const string CloudLinguisticModel = "cloud-linguistic-model";
    internal const string SummarizationModel = "local-summarization-model";

    /// <summary>A valid LinguisticAnalysisResult-shaped payload for the chapter style profile build.</summary>
    internal const string MetricsJson = """
        {
          "syntaxMetrics": { "sentenceCount": 6, "averageSentenceLength": 12.0, "complexSentences": 2, "shortestSentence": 4, "longestSentence": 20 },
          "morphologyMetrics": { "wordCount": 100, "uniqueWords": 70, "averageWordLength": 4.3, "lexicalDensity": 0.6 },
          "styleMetrics": { "formality": "literary", "readability": 0.75, "voiceBalance": "active" },
          "grammaticalityScore": 0.9,
          "summary": "ok",
          "deviations": [],
          "consistencyIssues": []
        }
        """;

    /// <summary>A parseable structured chapter brief, so a seeded ChunkSummary reads as USABLE.</summary>
    internal const string BriefJson = """
        { "plotEvents": ["seeded event"], "characterStates": [], "thematicMarkers": [], "toneNotes": "seeded tone", "openThreads": [] }
        """;

    /// <summary>DI graph over a fixed-name in-memory DB, so StyleBaselineService's per-chapter scopes see the
    /// seed data, with FeatureModels shaped like the shipped block (see <see cref="BuildOptions"/>).</summary>
    /// <param name="onRequest">Invoked inside the router before it answers, so a mid-build tier flip fires at
    /// a known point (chapter N's model call) without threads.</param>
    /// <param name="maxParallelChapters">Pass 1 to build chapters in a known order; otherwise both chapters
    /// can resolve the tier before a flip and pass vacuously.</param>
    internal static ServiceProvider Build(
        out List<AiRequest> captured,
        out Mock<IAiRouter> routerMock,
        Action<AiRequest, IServiceProvider>? onRequest = null,
        int? maxParallelChapters = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var dbName = "AiTierStaleness_" + Guid.NewGuid();
        services.AddDbContext<AppDbContext>(opt => opt.UseInMemoryDatabase(dbName));

        services.AddSingleton<SfdtConversionService>();
        services.AddSingleton<PromptFactory>();

        var requests = new List<AiRequest>();
        captured = requests;

        // Assigned to the finished provider just before Build returns, so the onRequest side effect (which
        // only ever runs later, from inside a build) can open its own DI scope.
        ServiceProvider? built = null;

        var mock = new Mock<IAiRouter>();
        mock
            .Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
            .Returns((AiRequest req, CancellationToken _) =>
            {
                lock (requests) requests.Add(req);

                onRequest?.Invoke(req, built!);

                // As in production, the answer names the model the stamped tier resolves to.
                var (provider, model) = LinguisticModelResolver.ResolveForTask(
                    BuildOptions(), req.TaskType, req.Language, req.Tier ?? AiTier.Fast);

                var content = req.TaskType == AiTaskType.Summarization ? BriefJson : MetricsJson;
                return Task.FromResult(new AiResponse
                {
                    Content = content,
                    Model = model ?? "",
                    Provider = provider
                });
            });
        routerMock = mock;

        services.AddSingleton(mock.Object);
        services.Configure<AiOptions>(o =>
        {
            var source = BuildOptions();
            o.FeatureModels = source.FeatureModels;
            o.DefaultProvider = source.DefaultProvider;
            o.DefaultModel = source.DefaultModel;
            if (maxParallelChapters.HasValue)
                o.MaxParallelStyleBaselineChapters = maxParallelChapters.Value;
        });

        services.AddScoped<ChapterBriefService>();
        services.AddScoped<BookSummaryService>();
        services.AddScoped<BookContextAssembler>();
        services.AddSingleton<BookSummaryBuildRegistry>();
        services.AddScoped<IAnalysisContextService, AnalysisContextService>();
        services.AddScoped<StyleBaselineService>();
        services.AddSingleton<AnalysisProgressTracker>();
        services.AddSingleton<StyleBaselineBuildRegistry>();

        built = services.BuildServiceProvider();
        return built;
    }

    internal static AiOptions BuildOptions() => new()
    {
        DefaultProvider = LocalProvider,
        DefaultModel = "default-model",
        FeatureModels = new Dictionary<string, FeatureModelOptions>(StringComparer.Ordinal)
        {
            ["LinguisticAnalysis"] =
                new FeatureModelOptions { Provider = LocalProvider, Model = LocalLinguisticModel },
            ["LinguisticAnalysis_thinking"] =
                new FeatureModelOptions { Provider = CloudProvider, Model = CloudLinguisticModel },
            // Summarization is not allowlisted, so it has no _thinking counterpart; that absence is why the
            // ChunkSummary dual-surface trap cannot fire.
            ["Summarization"] =
                new FeatureModelOptions { Provider = LocalProvider, Model = SummarizationModel }
        }
    };

    /// <summary>Seeds a book with <paramref name="chapterCount"/> analysable chapters.</summary>
    internal static async Task<(Guid BookId, List<Guid> ChapterIds)> SeedBookAsync(
        AppDbContext db, string title, string? storedTier, int chapterCount)
    {
        var bookId = Guid.NewGuid();
        db.Books.Add(new Book { Id = bookId, Title = title, Language = Lang, AiTier = storedTier });

        var chapterIds = new List<Guid>();
        for (var i = 0; i < chapterCount; i++)
        {
            var chapterId = Guid.NewGuid();
            chapterIds.Add(chapterId);
            db.Chapters.Add(new Chapter
            {
                Id = chapterId,
                BookId = bookId,
                Order = i,
                Title = $"Ch{i}",
                ContentText = $"תוכן פרק {i} לניתוח לשוני."
            });
        }

        await db.SaveChangesAsync();
        return (bookId, chapterIds);
    }

    /// <summary>Flips a book's stored tier through the same column the production read path uses.</summary>
    internal static async Task SetTierAsync(AppDbContext db, Guid bookId, string? storedTier)
    {
        var book = await db.Books.FirstAsync(b => b.Id == bookId);
        book.AiTier = storedTier;
        await db.SaveChangesAsync();
    }

    internal static int LlmCalls(List<AiRequest> captured)
    {
        lock (captured) return captured.Count;
    }
}

/// <summary>
/// Flipping a book's tier makes that book's LinguisticAnalysis provenance read stale, restamps it on
/// rebuild, and leaves every other book alone. There is no invalidation engine: the cross-model gate
/// (<see cref="ChapterStyleProfileFreshness.IsFresh"/>) is a per-row <c>BuiltWithModel == activeModel</c>
/// comparison, and <c>activeModel</c> is a function of the book's tier in
/// <c>AnalysisContextService.ActiveLinguisticModelFor</c> and
/// <c>StyleBaselineService.ResolveLinguisticProviderAndModel</c>. These tests assert the consequence, not
/// the mechanism, so they hold through a refactor.
/// </summary>
public class AiTierStalenessTests
{
    /// <summary>
    /// A book built on fast and moved to thinking reads stale on the per-chapter count, the persisted
    /// baseline's cross-model flag and the status DTO's <c>ActiveModel</c>. A second book on the same database
    /// is untouched: the tier's unit and the invalidation unit are both the book.
    /// </summary>
    [Fact]
    public async Task FlippingOneBooksTier_MakesThatBookStale_AndLeavesEveryOtherBookFresh()
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var svc = provider.GetRequiredService<StyleBaselineService>();

        var (bookX, _) = await AiTierTestHarness.SeedBookAsync(db, "X", storedTier: null, chapterCount: 3);
        var (bookY, _) = await AiTierTestHarness.SeedBookAsync(db, "Y", storedTier: null, chapterCount: 3);

        Assert.True((await svc.BuildBookStyleBaselineAsync(bookX, AiTierTestHarness.Lang)).Ready);
        Assert.True((await svc.BuildBookStyleBaselineAsync(bookY, AiTierTestHarness.Lang)).Ready);

        // Both books are fully fresh on the local tier before the flip.
        var beforeX = await svc.GetStatusAsync(bookX, AiTierTestHarness.Lang);
        Assert.Equal(0, beforeX.StaleCount);
        Assert.True(beforeX.IsReady);
        Assert.Equal(AiTierTestHarness.LocalLinguisticModel, beforeX.ActiveModel);

        await AiTierTestHarness.SetTierAsync(db, bookX, AiTierPolicy.ThinkingStoredValue);

        var afterX = await svc.GetStatusAsync(bookX, AiTierTestHarness.Lang);
        Assert.Equal(AiTierTestHarness.CloudLinguisticModel, afterX.ActiveModel);
        Assert.Equal(3, afterX.StaleCount);
        Assert.Equal(0, afterX.BuiltChapters);
        Assert.True(afterX.BuiltWithDifferentModel);
        Assert.Equal(AiTierTestHarness.LocalLinguisticModel, afterX.BuiltWithModel);
        Assert.False(afterX.IsReady);

        // Book Y never opted in, so nothing about it moved.
        var afterY = await svc.GetStatusAsync(bookY, AiTierTestHarness.Lang);
        Assert.Equal(AiTierTestHarness.LocalLinguisticModel, afterY.ActiveModel);
        Assert.Equal(0, afterY.StaleCount);
        Assert.False(afterY.BuiltWithDifferentModel);
        Assert.True(afterY.IsReady);
    }

    /// <summary>
    /// The request stamp and the tier-aware freshness gate must change together: either alone leaves every
    /// thinking-tier profile permanently stale, one extra LLM call per chapter per analysis. After a rebuild
    /// on the thinking tier the profiles carry the cloud model, the status reads fresh, and a second build
    /// makes no model calls. Remove the stamp and the mock answers with the local model, so
    /// <c>BuiltWithModel</c> never matches the cloud active model; revert the gate and the cloud stamp never
    /// matches the local one. Either way StaleCount stays 3.
    /// </summary>
    [Fact]
    public async Task ARebuildOnTheThinkingTier_RestampsTheProvenance_AndIsNotPermanentlyStale()
    {
        using var provider = AiTierTestHarness.Build(out var captured, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var svc = provider.GetRequiredService<StyleBaselineService>();

        var (bookId, _) = await AiTierTestHarness.SeedBookAsync(
            db, "Thinking Book", AiTierPolicy.ThinkingStoredValue, chapterCount: 3);

        var build = await svc.BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang);
        Assert.True(build.Ready);
        Assert.Equal(3, build.BuiltChapters);

        // Every rebuild request carried the book's tier.
        Assert.Equal(3, AiTierTestHarness.LlmCalls(captured));
        Assert.All(captured, r => Assert.Equal(AiTier.Thinking, r.Tier));
        Assert.All(captured, r => Assert.Equal(AiTaskType.LinguisticAnalysis, r.TaskType));

        // The provenance stamped on both entities is the tier-resolved model, not the local default.
        var profiles = await db.ChapterStyleProfiles.AsNoTracking()
            .Where(p => p.BookId == bookId).ToListAsync();
        Assert.Equal(3, profiles.Count);
        Assert.All(profiles, p => Assert.Equal(AiTierTestHarness.CloudLinguisticModel, p.BuiltWithModel));

        var baseline = await db.BookStyleBaselines.AsNoTracking().SingleAsync(b => b.BookId == bookId);
        Assert.Equal(AiTierTestHarness.CloudLinguisticModel, baseline.BuiltWithModel);

        // Not permanently stale: the gate agrees with what was just built.
        var status = await svc.GetStatusAsync(bookId, AiTierTestHarness.Lang);
        Assert.Equal(0, status.StaleCount);
        Assert.False(status.BuiltWithDifferentModel);
        Assert.True(status.IsReady);

        // So a second build is a no-op rather than a per-chapter LLM storm.
        var second = await svc.BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang);
        Assert.True(second.NoOp);
        Assert.Equal(3, AiTierTestHarness.LlmCalls(captured));
    }

    /// <summary>
    /// The inline read path (<c>AnalysisContextService.LoadOrBuildChapterStyleProfileAsync</c>), the one an
    /// ordinary scene analysis hits. A fast-tier profile is rebuilt once after the flip, restamped with the
    /// cloud model, then served from cache. Without the tier-aware gate there is no rebuild; without the
    /// request stamp it rebuilds forever.
    /// </summary>
    [Fact]
    public async Task TheInlineProfilePath_RebuildsOnceAfterATierFlip_ThenServesFromCache()
    {
        using var provider = AiTierTestHarness.Build(out var captured, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var context = provider.GetRequiredService<IAnalysisContextService>();

        var (bookId, chapterIds) = await AiTierTestHarness.SeedBookAsync(
            db, "Inline Book", storedTier: null, chapterCount: 1);
        var chapterId = chapterIds[0];

        var onFast = await context.LoadOrBuildChapterStyleProfileAsync(bookId, chapterId, AiTierTestHarness.Lang);
        Assert.NotNull(onFast);
        Assert.Equal(AiTierTestHarness.LocalLinguisticModel, onFast!.BuiltWithModel);
        Assert.Equal(1, AiTierTestHarness.LlmCalls(captured));

        // Cache hit on the same tier: no second call.
        await context.LoadOrBuildChapterStyleProfileAsync(bookId, chapterId, AiTierTestHarness.Lang);
        Assert.Equal(1, AiTierTestHarness.LlmCalls(captured));

        await AiTierTestHarness.SetTierAsync(db, bookId, AiTierPolicy.ThinkingStoredValue);

        var onThinking = await context.LoadOrBuildChapterStyleProfileAsync(bookId, chapterId, AiTierTestHarness.Lang);
        Assert.NotNull(onThinking);
        Assert.Equal(AiTierTestHarness.CloudLinguisticModel, onThinking!.BuiltWithModel);
        Assert.Equal(2, AiTierTestHarness.LlmCalls(captured));

        // The rebuild settled: a third read on the thinking tier is a cache hit.
        await context.LoadOrBuildChapterStyleProfileAsync(bookId, chapterId, AiTierTestHarness.Lang);
        Assert.Equal(2, AiTierTestHarness.LlmCalls(captured));
    }

    /// <summary>
    /// The read-only book-average aggregator (<c>BuildBookStyleAverageProfileAsync</c>) never rebuilds; it
    /// excludes cross-model rows. With an untiered active model it would drop every profile a thinking-tier
    /// book just built and return null, removing [CHAPTER_STYLE_BASELINE] from the prompt with no error.
    /// </summary>
    [Fact]
    public async Task TheBookAverage_AggregatesProfilesBuiltOnTheBooksOwnTier()
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var svc = provider.GetRequiredService<StyleBaselineService>();
        var context = provider.GetRequiredService<IAnalysisContextService>();

        var (bookId, _) = await AiTierTestHarness.SeedBookAsync(
            db, "Average Book", AiTierPolicy.ThinkingStoredValue, chapterCount: 3);
        Assert.True((await svc.BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang)).Ready);

        var average = await context.BuildBookStyleAverageProfileAsync(bookId, AiTierTestHarness.Lang);
        Assert.NotNull(average);
        Assert.False(string.IsNullOrWhiteSpace(average!.MetricsJson));

        // Flipping back to fast makes those cloud-built rows cross-model, so the average degrades to null
        // rather than serving an apples-to-oranges reference.
        await AiTierTestHarness.SetTierAsync(db, bookId, AiTierPolicy.FastStoredValue);
        Assert.Null(await context.BuildBookStyleAverageProfileAsync(bookId, AiTierTestHarness.Lang));
    }

    /// <summary>
    /// A baseline build takes minutes, so a tier flip while it runs is ordinary. If each chapter re-read the
    /// tier, chapter 1 would be stamped under the old model and chapter 2 under the new; the average, which
    /// excludes cross-model rows, would drop chapter 1 and return null, so the build persists nothing and
    /// reports a chapter failed, silently. The flip is a one-shot side effect inside the router and the
    /// chapter cap is 1, so it lands between chapter 1 and chapter 2.
    /// </summary>
    [Fact]
    public async Task ATierFlipMidBuild_StampsEveryChapterUnderOneModel_AndStillPersistsTheBaseline()
    {
        var flipped = 0;
        var bookId = Guid.Empty;

        using var provider = AiTierTestHarness.Build(
            out var captured,
            out _,
            onRequest: (_, sp) =>
            {
                // One-shot: only the first chapter's model call flips the stored tier, so the flip lands
                // between chapter 1 and chapter 2. Its own DI scope and DbContext, as the production flip (an
                // HTTP PUT on another connection) would be.
                if (Interlocked.Exchange(ref flipped, 1) != 0)
                    return;

                using var scope = sp.CreateScope();
                var scopedDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                AiTierTestHarness
                    .SetTierAsync(scopedDb, bookId, AiTierPolicy.ThinkingStoredValue)
                    .GetAwaiter().GetResult();
            },
            maxParallelChapters: 1);

        var db = provider.GetRequiredService<AppDbContext>();
        var svc = provider.GetRequiredService<StyleBaselineService>();

        (bookId, _) = await AiTierTestHarness.SeedBookAsync(
            db, "Mid-build Flip Book", AiTierPolicy.FastStoredValue, chapterCount: 2);

        var result = await svc.BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang);

        // The flip happened, landed mid-build and stuck; otherwise the assertions below could pass because
        // nothing changed.
        Assert.Equal(1, flipped);
        Assert.Equal(2, AiTierTestHarness.LlmCalls(captured));
        Assert.Equal(
            AiTierPolicy.ThinkingStoredValue,
            (await db.Books.AsNoTracking().SingleAsync(b => b.Id == bookId)).AiTier);

        // 1. Every chapter of one build is routed to, and stamped with, the tier the build started under;
        // the flip applies to the next build.
        var profiles = await db.ChapterStyleProfiles.AsNoTracking()
            .Where(p => p.BookId == bookId).ToListAsync();
        Assert.Equal(2, profiles.Count);
        var distinctModels = profiles.Select(p => p.BuiltWithModel).Distinct().ToList();
        Assert.True(
            distinctModels.Count == 1,
            "A tier flip mid-build stamped this build's chapters under MORE THAN ONE model: " +
            string.Join(", ", distinctModels) +
            ". The tier must be resolved once per build and threaded to every chapter's profile build.");
        // The cause, one layer down: every request was routed at the build's tier.
        Assert.All(captured, r => Assert.Equal(AiTier.Fast, r.Tier));

        // 2. The average is computed at the tier the profiles were built under, so it sees both and the
        // baseline is persisted.
        var baseline = await db.BookStyleBaselines.AsNoTracking()
            .SingleOrDefaultAsync(b => b.BookId == bookId && b.Language == AiTierTestHarness.Lang);
        Assert.True(
            baseline != null && !string.IsNullOrWhiteSpace(baseline.MetricsJson),
            "The book average excluded the chapters this build just wrote, so NO BookStyleBaseline was " +
            "persisted. The build spent its full cost and stored nothing, with no error and no log.");
        Assert.True(result.Ready, "The build reported not-ready after successfully building every chapter.");

        // 3. It does not blame the chapters for the flip.
        Assert.Equal(0, result.FailedChapters);
        Assert.Equal(2, result.BuiltChapters);
    }

    /// <summary>
    /// The build's cost estimate is derived from the resolved provider, so a thinking-tier book quotes a
    /// paid figure on the consent screen. Quoting the local (free, null) estimate for a run that bills
    /// OpenRouter would be a user-facing lie.
    /// </summary>
    [Fact]
    public async Task TheBuildEstimate_IsPricedForTheTierTheBuildWouldActuallyRunOn()
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var svc = provider.GetRequiredService<StyleBaselineService>();

        var (bookId, _) = await AiTierTestHarness.SeedBookAsync(db, "Estimate Book", storedTier: null, chapterCount: 2);

        var onFast = await svc.GetStatusAsync(bookId, AiTierTestHarness.Lang);
        Assert.Null(onFast.EstimatedUsd); // Ollama is a local/free provider

        await AiTierTestHarness.SetTierAsync(db, bookId, AiTierPolicy.ThinkingStoredValue);

        var onThinking = await svc.GetStatusAsync(bookId, AiTierTestHarness.Lang);
        Assert.NotNull(onThinking.EstimatedUsd);
        Assert.True(onThinking.EstimatedUsd > 0m);
    }

    /// <summary>
    /// An unrecognised stored token resolves to Fast on the staleness surface too, so a hand-edited or
    /// newer-build value cannot silently invalidate a book's whole baseline or quote a paid estimate for a
    /// local run.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("banana")]
    [InlineData("Thinking-2")]
    public async Task AnUnrecognisedStoredTier_LeavesTheBaselineFresh(string? stored)
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var svc = provider.GetRequiredService<StyleBaselineService>();

        var (bookId, _) = await AiTierTestHarness.SeedBookAsync(db, "Fail-safe Book", storedTier: null, chapterCount: 2);
        Assert.True((await svc.BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang)).Ready);

        await AiTierTestHarness.SetTierAsync(db, bookId, stored);

        var status = await svc.GetStatusAsync(bookId, AiTierTestHarness.Lang);
        Assert.Equal(AiTierTestHarness.LocalLinguisticModel, status.ActiveModel);
        Assert.Equal(0, status.StaleCount);
        Assert.False(status.BuiltWithDifferentModel);
        Assert.Null(status.EstimatedUsd);
    }

    /// <summary>
    /// The services that resolve a book's tier must get the same answer, or the freshness gate compares a
    /// stamp made under one tier against an active model resolved under another and the profiles read stale
    /// forever. They share <see cref="BookAiTierResolver"/>; this asserts its contract directly, including the
    /// fail-safe cases that must never reach the cloud.
    /// </summary>
    [Theory]
    [InlineData("thinking", AiTier.Thinking)]
    [InlineData("THINKING", AiTier.Thinking)]
    [InlineData("  thinking  ", AiTier.Thinking)]
    [InlineData("fast", AiTier.Fast)]
    [InlineData(null, AiTier.Fast)]
    [InlineData("banana", AiTier.Fast)]
    public async Task TheSharedBookTierLookup_ParsesTheStoredColumnDefensively(string? stored, AiTier expected)
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var (bookId, _) = await AiTierTestHarness.SeedBookAsync(db, "Lookup Book", stored, chapterCount: 0);

        // The lookup is per (book, task). LinguisticAnalysis is the task the two freshness consumers ask about.
        Assert.Equal(expected, await BookAiTierResolver.ResolveAsync(
            db, bookId, AiTaskType.LinguisticAnalysis,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None));
    }

    /// <summary>A book id that resolves to nothing must mean LOCAL, never paid cloud.</summary>
    [Fact]
    public async Task TheSharedBookTierLookup_FailsSafeToLocal_ForAMissingOrEmptyBookId()
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        // For every task, not just LinguisticAnalysis: the lookup is per task, and the fail-safe direction
        // has to hold on all of them.
        foreach (var task in Enum.GetValues<AiTaskType>())
        {
            Assert.Equal(AiTier.Fast, await BookAiTierResolver.ResolveAsync(db, null, task, log, CancellationToken.None));
            Assert.Equal(AiTier.Fast, await BookAiTierResolver.ResolveAsync(db, Guid.Empty, task, log, CancellationToken.None));
            Assert.Equal(AiTier.Fast, await BookAiTierResolver.ResolveAsync(db, Guid.NewGuid(), task, log, CancellationToken.None));
        }
    }
}

/// <summary>
/// The tier's blast radius stops where the allowlist stops. These protect the <c>ChunkSummary</c>
/// dual-surface trap: one row carries a flat <c>SummaryText</c> and a structured <c>StructuredJson</c> that
/// share one <c>Language</c> column but keep separate freshness stamps (<c>CreatedAt</c> vs
/// <c>StructuredBuiltAt</c>). An invalidation that clears one surface can orphan the other's locale or
/// freshness, and clearing the flat text without resetting <c>SummaryUserEdited</c>/<c>At</c> makes the
/// automatic re-summary skip the row forever.
///
/// It cannot fire while <c>Summarization</c> is outside <see cref="AiTierPolicy.TieredTasks"/>: a tier flip
/// does not move the model the structured gate compares against, so nothing is declared stale.
/// </summary>
public class AiTierNonTriggeringTests
{
    /// <summary>The row's content columns, captured so a comparison is exact rather than field-by-eye.</summary>
    private sealed record ChunkSummarySnapshot(
        string SummaryText,
        string? StructuredJson,
        string Language,
        DateTimeOffset CreatedAt,
        DateTimeOffset? StructuredBuiltAt,
        string? BuiltWithModel,
        bool SummaryUserEdited,
        DateTimeOffset? SummaryUserEditedAt);

    private static async Task<ChunkSummarySnapshot> SnapshotAsync(AppDbContext db, Guid chapterId)
    {
        var row = await db.ChunkSummaries.AsNoTracking().SingleAsync(cs => cs.ChapterId == chapterId);
        return new ChunkSummarySnapshot(
            row.SummaryText, row.StructuredJson, row.Language, row.CreatedAt,
            row.StructuredBuiltAt, row.BuiltWithModel, row.SummaryUserEdited, row.SummaryUserEditedAt);
    }

    /// <summary>
    /// Seeds a thinking-tier book whose first chapter has a fully populated ChunkSummary: a user-edited flat
    /// summary with its guard set, plus a fresh structured brief stamped with the active Summarization model.
    /// Both surfaces are live, the state the dual-surface trap is dangerous in.
    /// </summary>
    private static async Task<(Guid BookId, Guid ChapterId)> SeedDualSurfaceAsync(AppDbContext db)
    {
        var (bookId, chapterIds) = await AiTierTestHarness.SeedBookAsync(
            db, "Dual Surface Book", AiTierPolicy.ThinkingStoredValue, chapterCount: 2);
        var chapterId = chapterIds[0];

        var chapterUpdatedAt = await db.Chapters.AsNoTracking()
            .Where(c => c.Id == chapterId).Select(c => c.UpdatedAt).SingleAsync();

        db.ChunkSummaries.Add(new ChunkSummary
        {
            BookId = bookId,
            ChapterId = chapterId,
            Language = AiTierTestHarness.Lang,
            SummaryText = "סיכום שהמשתמש ערך בעצמו.",
            SummaryUserEdited = true,
            SummaryUserEditedAt = chapterUpdatedAt.AddMinutes(1),
            StructuredJson = AiTierTestHarness.BriefJson,
            BuiltWithModel = AiTierTestHarness.SummarizationModel,
            StructuredBuiltAt = chapterUpdatedAt.AddMinutes(2)
        });
        await db.SaveChangesAsync();

        return (bookId, chapterId);
    }

    /// <summary>
    /// All eight content columns stay byte-identical across the baseline build and a chapter-brief read on a
    /// thinking-tier book. REVERSAL CONDITION: adding Summarization to <see cref="AiTierPolicy.TieredTasks"/>
    /// fails this test, and the failure is work, not a test to relax: (1) make
    /// <c>ChapterBriefService.ActiveSummarizationModel</c> tier-aware in the change that stamps
    /// <c>AiRequest.Tier</c> on <c>ComputeChapterBriefAsync</c>, or the briefs read permanently stale;
    /// (2) the language-flip clears of <c>SummaryText</c> in <c>ChapterBriefService</c> become reachable, and
    /// each must reset <c>SummaryUserEdited</c>/<c>At</c> with the text, or the re-summary skips the row
    /// forever; (3) <c>BookSummaryBaseline.BuiltWithModel</c> (L2) needs its own positive staleness test.
    /// </summary>
    [Fact]
    public async Task ATierFlip_LeavesEveryChunkSummaryColumnByteIdentical()
    {
        using var provider = AiTierTestHarness.Build(out var captured, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var (bookId, chapterId) = await SeedDualSurfaceAsync(db);

        var before = await SnapshotAsync(db, chapterId);

        // A full round of allowlisted work on this thinking-tier book.
        Assert.True((await provider.GetRequiredService<StyleBaselineService>()
            .BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang)).Ready);

        // Plus the read that would rebuild the row if the Summarization gate had moved.
        var brief = await provider.GetRequiredService<ChapterBriefService>()
            .LoadOrBuildChapterBriefAsync(bookId, chapterId, AiTierTestHarness.Lang);
        Assert.NotNull(brief);
        Assert.Equal("seeded tone", brief!.ToneNotes); // the SEEDED brief, not a rebuilt one

        Assert.Equal(before, await SnapshotAsync(db, chapterId));

        // No Summarization request at all: the row was not merely rewritten with equal values.
        Assert.DoesNotContain(captured, r => r.TaskType == AiTaskType.Summarization);
    }

    /// <summary>
    /// The user-edit guard, asserted on its own because it is the dual-surface half with the worst failure:
    /// the user's prose is the authoritative flat summary, and a clear that reset the text without the guard
    /// (or the guard without the text) leaves a row no later path can repair. A tier flip touches none of the
    /// three.
    /// </summary>
    [Fact]
    public async Task ATierFlip_CannotClobberAUserEditedSummary_NorItsCompanionGuard()
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var (bookId, chapterId) = await SeedDualSurfaceAsync(db);

        var before = await SnapshotAsync(db, chapterId);
        Assert.True(before.SummaryUserEdited);
        Assert.NotNull(before.SummaryUserEditedAt);
        Assert.False(string.IsNullOrWhiteSpace(before.SummaryText));

        // Flip the tier back and forth, so the book crosses the boundary in both directions.
        await AiTierTestHarness.SetTierAsync(db, bookId, AiTierPolicy.FastStoredValue);
        Assert.True((await provider.GetRequiredService<StyleBaselineService>()
            .BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang)).Ready);
        await AiTierTestHarness.SetTierAsync(db, bookId, AiTierPolicy.ThinkingStoredValue);
        Assert.True((await provider.GetRequiredService<StyleBaselineService>()
            .BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang)).Ready);

        var after = await SnapshotAsync(db, chapterId);
        Assert.Equal(before.SummaryText, after.SummaryText);
        Assert.True(after.SummaryUserEdited);
        Assert.Equal(before.SummaryUserEditedAt, after.SummaryUserEditedAt);
        // The structured surface's locale and freshness were not orphaned either.
        Assert.Equal(before.Language, after.Language);
        Assert.Equal(before.StructuredJson, after.StructuredJson);
        Assert.Equal(before.StructuredBuiltAt, after.StructuredBuiltAt);
        Assert.Equal(before.BuiltWithModel, after.BuiltWithModel);
    }

    /// <summary>
    /// <c>BookSummaryBaseline</c> (keyed on Summarization) and <c>BookFinding</c> (keyed on BookReview) are
    /// outside the tier's scope; a tier flip that restamped either would mean the allowlist leaked.
    /// </summary>
    [Fact]
    public async Task ATierFlip_LeavesBookSummaryBaselineAndBookFindingUntouched()
    {
        using var provider = AiTierTestHarness.Build(out _, out _);
        var db = provider.GetRequiredService<AppDbContext>();
        var (bookId, _) = await AiTierTestHarness.SeedBookAsync(db, "Out Of Scope Book", storedTier: null, chapterCount: 2);

        db.BookSummaryBaselines.Add(new BookSummaryBaseline
        {
            BookId = bookId,
            Language = AiTierTestHarness.Lang,
            BookBriefJson = "{}",
            BuiltChapterCount = 2,
            BuiltWithModel = AiTierTestHarness.SummarizationModel
        });
        db.BookFindings.Add(new BookFinding
        {
            BookId = bookId,
            Language = AiTierTestHarness.Lang,
            Dimension = "pacing",
            Verdict = "needs-work",
            Severity = 2,
            Rationale = "נימוק",
            EvidenceJson = "[]",
            ChapterAnchorsJson = "[1]",
            DedupKey = "k1",
            BuiltWithModel = "review-model"
        });
        await db.SaveChangesAsync();

        await AiTierTestHarness.SetTierAsync(db, bookId, AiTierPolicy.ThinkingStoredValue);
        Assert.True((await provider.GetRequiredService<StyleBaselineService>()
            .BuildBookStyleBaselineAsync(bookId, AiTierTestHarness.Lang)).Ready);

        Assert.Equal(
            AiTierTestHarness.SummarizationModel,
            (await db.BookSummaryBaselines.AsNoTracking().SingleAsync(b => b.BookId == bookId)).BuiltWithModel);
        Assert.Equal(
            "review-model",
            (await db.BookFindings.AsNoTracking().SingleAsync(f => f.BookId == bookId)).BuiltWithModel);
    }

    /// <summary>
    /// Why the tests above pass, as a property of the shipped config rather than the harness: the
    /// Summarization and BookReview active models, behind <c>ChunkSummary</c>, <c>BookSummaryBaseline</c>
    /// and <c>BookFinding</c>, are identical on both tiers because neither task is allowlisted. If this goes
    /// red, the reversal condition on the byte-identity test above has come due.
    /// </summary>
    [Fact]
    public void TheProvenanceKeysOutsideTheAllowlist_AreTierInvariant_InTheShippedConfig()
    {
        var opt = ProviderTuningConfigParityTests.LoadShippedAiOptions();

        foreach (var task in new[] { AiTaskType.Summarization, AiTaskType.BookReview })
        {
            Assert.False(AiTierPolicy.IsTiered(task),
                $"{task} entered AiTierPolicy.TieredTasks. Read the REVERSAL CONDITION on " +
                "ATierFlip_LeavesEveryChunkSummaryColumnByteIdentical before changing that.");

            var fast = LinguisticModelResolver.ResolveForTask(opt, task, language: null, AiTier.Fast);
            var thinking = LinguisticModelResolver.ResolveForTask(opt, task, language: null, AiTier.Thinking);
            Assert.Equal(fast, thinking);
        }
    }

    /// <summary>
    /// <c>BookContextAssembler</c> builds the <c>{Provider}_{TaskType}</c> tuning key from the resolved
    /// provider, so a tier that moves the provider can move num_ctx and the output reservation. The
    /// whole-book assembly sizes at <see cref="AiTier.Fast"/>, which is inert only because the shipped Ollama
    /// and OpenRouter LinguisticAnalysis entries declare the same window and output cap. If this goes red,
    /// the book-scope assembly must thread the book's tier before the tier can ship for that scope.
    /// </summary>
    [Fact]
    public void TheWholeBookBudget_IsUnmovedByTheTier_AtTheShippedValues()
    {
        var opt = ProviderTuningConfigParityTests.LoadShippedAiOptions();
        const AiTaskType task = AiTaskType.LinguisticAnalysis;

        Assert.Equal(
            BookContextAssembler.ResolveNumCtxForTask(opt, task, language: null, AiTier.Fast),
            BookContextAssembler.ResolveNumCtxForTask(opt, task, language: null, AiTier.Thinking));
        Assert.Equal(
            BookContextAssembler.ResolveOutputReserveForTask(opt, task, language: null, AiTier.Fast),
            BookContextAssembler.ResolveOutputReserveForTask(opt, task, language: null, AiTier.Thinking));

        // Not vacuous: the tier does move the route for this task in the shipped config.
        Assert.NotEqual(
            LinguisticModelResolver.ResolveForTask(opt, task, language: null, AiTier.Fast),
            LinguisticModelResolver.ResolveForTask(opt, task, language: null, AiTier.Thinking));
    }
}

/// <summary>
/// Proofread has no provenance cache, so a tier flip invalidates nothing of it. Its only model stamp, the
/// model-name column on <c>AnalysisResult</c> and <c>AnalysisRunLog</c>, is written for diagnostics and
/// compared by nothing: no Proofread freshness gate, rebuild or staleness DTO. A freshness gate keyed on that
/// column turns this test red, because it is a per-run string (the constant <c>"chunked"</c> on both chunked
/// paths, <c>"stream"</c> on the streaming one) and cannot be a cross-model provenance key.
///
/// Model identity is internal: <c>AiTierResultSurfaceDeidentificationTests</c> keeps it off the payload.
/// </summary>
public class AiTierProofreadProvenanceTests
{
    /// <summary>Files allowed to mention <c>ModelName</c> at all, with why. Anything else is a new consumer.</summary>
    private static readonly Dictionary<string, string> AllowedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Models/AnalysisResult.cs"] = "the declaration",
        ["Models/AnalysisRunLog.cs"] = "the declaration",
        ["Models/SceneEmbedding.cs"] = "the declaration (no writer service exists)",
        ["Models/Dtos/AnalysisDto.cs"] = "a doc comment recording the DELIBERATE absence of the member",
        ["Data/AppDbContext.cs"] = "the EF column configuration",
        ["Services/Ai/AiAnalysisService.cs"] = "a writer",
        ["Services/Analysis/UnifiedAnalysisService.cs"] = "the writers"
        // No controller is listed: adding one adds a reader that puts model identity on the wire.
    };

    /// <summary>Comparison shapes that would turn a display string into a freshness key.</summary>
    private static readonly Regex ComparisonShape = new(
        @"ModelName[^;]*?(==|!=|\.Equals\(|IsFresh)|(==|!=|Equals\(|IsFresh\()[^;]*?ModelName",
        RegexOptions.Compiled);

    [Fact]
    public void AnalysisResultModelName_IsWrittenAndProjectedOnly_NeverComparedToAnActiveModel()
    {
        var offenders = new List<string>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (relativePath, lineNumber, line) in ApiSourceLines())
        {
            if (!line.Contains("ModelName", StringComparison.Ordinal))
                continue;

            seenFiles.Add(relativePath);

            if (!AllowedFiles.ContainsKey(relativePath))
                offenders.Add(
                    $"{relativePath}:{lineNumber} is a NEW consumer of ModelName. It is a per-RUN display " +
                    "string (the chunked paths write the literal \"chunked\"), not a provenance key - if you " +
                    "need Proofread invalidation, give Proofread a real BuiltWithModel-style stamp first, " +
                    "then add the file here.");

            // Strip the comment tail before shape-matching: the writers' comments name the column next to an
            // unrelated `==`, and flagging prose would make this guard noise.
            var code = StripCommentTail(line);
            if (!code.Contains("ModelName", StringComparison.Ordinal))
                continue;

            if (ComparisonShape.IsMatch(code))
                offenders.Add(
                    $"{relativePath}:{lineNumber} COMPARES ModelName. Nothing compared it before, which is " +
                    "why a Proofread tier flip invalidates nothing (plan p3-1 section 1e). A gate here " +
                    $"changes that: {line.Trim()}");
        }

        static string StripCommentTail(string line)
        {
            var idx = line.IndexOf("//", StringComparison.Ordinal);
            return idx >= 0 ? line[..idx] : line;
        }

        Assert.True(offenders.Count == 0, string.Join(Environment.NewLine, offenders));

        // A scan that found nothing would pass vacuously, so it is anchored on the declaration and a writer.
        Assert.Contains("Models/AnalysisResult.cs", seenFiles);
        Assert.Contains("Services/Ai/AiAnalysisService.cs", seenFiles);

        // No controller may mention the column: model identity stops at the wire.
        Assert.DoesNotContain(seenFiles, f => f.StartsWith("Controllers/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every non-generated C# line of the API project, as (project-relative path with forward slashes,
    /// 1-based line number, text). Migrations are excluded: they are EF-generated snapshots of every entity,
    /// so they mention every column and say nothing about who consumes it.
    /// </summary>
    private static IEnumerable<(string RelativePath, int LineNumber, string Line)> ApiSourceLines()
    {
        var root = FindApiProjectRoot();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.StartsWith("Migrations/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase))
                continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
                yield return (relative, i + 1, lines[i]);
        }
    }

    private static string FindApiProjectRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "Pagedraft.Api");
            if (File.Exists(Path.Combine(candidate, "Pagedraft.Api.csproj")))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            "Could not locate the Pagedraft.Api project above " + AppContext.BaseDirectory);
    }
}
