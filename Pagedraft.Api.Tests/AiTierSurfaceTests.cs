using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Pagedraft.Api.Controllers;
using Pagedraft.Api.Data;
using Pagedraft.Api.Models;
using Pagedraft.Api.Models.Dtos;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Serializes the tier test classes that read, and some temporarily clear, the process-wide
/// <c>AI_{PROVIDER}_APIKEY</c> environment variables that <see cref="ProviderCredentials"/> consults.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class AiTierEnvironmentCollection
{
    public const string Name = "AiTierEnvironment";
}

/// <summary>
/// Clears the API-key environment variables for the duration of a test and restores them exactly, so a
/// "credentials missing" assertion measures the config under test rather than the developer's shell.
/// Restoring in Dispose matters: leaking a cleared value would break unrelated tests.
/// </summary>
internal sealed class ClearedApiKeyEnvironment : IDisposable
{
    private static readonly string[] Names = { "AI_OPENROUTER_APIKEY", "AI_OPENAI_APIKEY", "AI_AZURE_APIKEY", "AI_ANTHROPIC_APIKEY" };
    private readonly Dictionary<string, string?> _previous = new(StringComparer.Ordinal);

    public ClearedApiKeyEnvironment()
    {
        foreach (var name in Names)
        {
            _previous[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _previous)
            Environment.SetEnvironmentVariable(name, value);
    }
}

/// <summary>
/// The user-facing tier surface: a book never advertises a tier it is not running on, so the model that ran
/// is the model the UI said would run. <see cref="AiTierStatusService"/> answers the UI through
/// <see cref="LinguisticModelResolver"/>, the function <see cref="AiRouter"/> resolves through. These tests
/// pin that they agree for every (task, language, tier) the surface describes, and pin the ways the answer
/// can be "not on the tier you stored" so that state is rendered rather than swallowed.
///
/// The "no key configured" cases clear the process-wide <c>AI_OPENROUTER_APIKEY</c>, which a developer's
/// shell may export. The tier environment collection keeps those classes from running in parallel, so a
/// "credentials missing" test cannot observe a key another class just restored.
/// </summary>
[Collection(AiTierEnvironmentCollection.Name)]
public class AiTierStatusServiceTests
{
    private const string Local = "Ollama";
    private const string Cloud = "OpenRouter";

    internal static AiOptions Options(params (string Key, string Provider, string Model)[] features)
    {
        var opt = new AiOptions
        {
            DefaultProvider = Local,
            DefaultModel = "default-model",
            FeatureModels = new Dictionary<string, FeatureModelOptions>(StringComparer.Ordinal)
        };
        foreach (var (key, provider, model) in features)
            opt.FeatureModels[key] = new FeatureModelOptions { Provider = provider, Model = model };
        return opt;
    }

    /// <summary>A shipped-shaped config: both tier keys wired, plus the English Proofread key.</summary>
    internal static AiOptions ShippedShape() => Options(
        ("LinguisticAnalysis", Local, "local-linguistic"),
        ("LinguisticAnalysis_thinking", Cloud, "cloud-linguistic"),
        ("Proofread", Local, "local-proofread"),
        ("Proofread_en", Local, "local-proofread-en"),
        ("Proofread_thinking", Cloud, "cloud-proofread"));

    internal static IConfiguration Config(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    /// <summary>A registry containing exactly the named providers. The instances are never called.</summary>
    internal static IReadOnlyDictionary<string, IAiAnalysisProvider> Registry(params string[] names) =>
        names.ToDictionary(n => n, _ => new Mock<IAiAnalysisProvider>().Object, StringComparer.OrdinalIgnoreCase);

    internal static AiTierStatusService Service(
        AiOptions opt,
        IConfiguration? config = null,
        IReadOnlyDictionary<string, IAiAnalysisProvider>? registry = null)
        => new(
            Microsoft.Extensions.Options.Options.Create(opt),
            config ?? Config(("Ai:Providers:OpenRouter:ApiKey", "sk-test")),
            registry ?? Registry(Local, Cloud));

    /// <summary>
    /// For every allowlisted task, language shape and tier, the (provider, model) the surface promises equals
    /// the one <see cref="AiRouter.ResolveSelectionForTest"/> hands the provider. If they diverge, the tier
    /// control states what should run rather than what will.
    /// </summary>
    [Fact]
    public void EveryPromisedRoute_EqualsWhatTheRouterWouldActuallyRequest()
    {
        var opt = ShippedShape();
        var svc = Service(opt);
        var languages = new string?[] { "he", "he-IL", "en", "en-US", "EN", "", null, "zz" };

        foreach (var language in languages)
        foreach (var tier in new[] { AiTier.Fast, AiTier.Thinking })
        {
            var status = svc.Describe(tier, language);
            foreach (var route in status.Routes)
            {
                var task = Enum.Parse<AiTaskType>(route.Task);
                var selection = AiRouter.ResolveSelectionForTest(
                    new AiRequest { InputText = "x", TaskType = task, Language = language!, Tier = tier }, opt);
                Assert.True(route.Provider == selection.Provider && route.Model == selection.Model,
                    $"lang={language ?? "<null>"} tier={tier} task={task}: surface promised " +
                    $"{route.Provider}:{route.Model} but the router would request {selection.Provider}:{selection.Model}.");
            }
        }
    }

    [Fact]
    public void TheDescribedTasks_AreExactlyTheAllowlist()
    {
        var status = Service(ShippedShape()).Describe(AiTier.Thinking, "he");
        Assert.Equal(
            AiTierPolicy.TieredTasks.Select(t => t.ToString()).OrderBy(s => s, StringComparer.Ordinal),
            status.Routes.Select(r => r.Task).OrderBy(s => s, StringComparer.Ordinal));
    }

    /// <summary>A Hebrew book on the thinking tier: both allowlisted tasks move to the cloud.</summary>
    [Fact]
    public void AHebrewBookOnThinking_MovesBothAllowlistedTasks()
    {
        var status = Service(ShippedShape()).Describe(AiTier.Thinking, "he");
        Assert.All(status.Routes, r => Assert.True(r.UsesTier, $"{r.Task} did not move: {r.Provider}:{r.Model}"));
        Assert.All(status.Routes, r => Assert.Equal(Cloud, r.Provider));
        Assert.False(status.FallbackActive);
    }

    /// <summary>
    /// An English book on thinking: LinguisticAnalysis moves and Proofread does not, because
    /// <c>Proofread_en</c> outranks the tier rung. The surface reports that per task rather than painting the
    /// whole book "thinking", which would tell an English author their proofreading goes to the cloud.
    /// </summary>
    [Fact]
    public void AnEnglishBookOnThinking_MovesLinguisticAnalysisButNotProofread()
    {
        var status = Service(ShippedShape()).Describe(AiTier.Thinking, "en");

        var linguistic = status.Routes.Single(r => r.Task == nameof(AiTaskType.LinguisticAnalysis));
        Assert.True(linguistic.UsesTier);
        Assert.Equal(Cloud, linguistic.Provider);

        var proofread = status.Routes.Single(r => r.Task == nameof(AiTaskType.Proofread));
        Assert.False(proofread.UsesTier);
        Assert.Equal(Local, proofread.Provider);
        Assert.Equal("local-proofread-en", proofread.Model);

        // At least one route moved, so this is NOT the silent-fallback state.
        Assert.False(status.FallbackActive);
    }

    /// <summary>The fast tier is the baseline: nothing uses the tier and nothing is falling back.</summary>
    [Fact]
    public void AFastBook_UsesNoTierRoute_AndIsNotFallingBack()
    {
        var status = Service(ShippedShape()).Describe(AiTier.Fast, "he");
        Assert.All(status.Routes, r => Assert.False(r.UsesTier));
        Assert.All(status.Routes, r => Assert.Equal(Local, r.Provider));
        Assert.False(status.FallbackActive);
    }

    /// <summary>
    /// A bare key on "Ollama" and a tier key on "ollama", with the same model, route identically through the
    /// case-insensitive provider registry, so the tier is not reported as having moved.
    /// </summary>
    [Fact]
    public void ATierRoute_DifferingOnlyInProviderCasing_DoesNotCountAsUsingTheTier()
    {
        var opt = Options(
            ("LinguisticAnalysis", "Ollama", "local-linguistic"),
            ("LinguisticAnalysis_thinking", "ollama", "local-linguistic"),
            ("Proofread", "Ollama", "local-proofread"),
            ("Proofread_thinking", "ollama", "local-proofread"));
        var status = Service(opt, registry: Registry("Ollama")).Describe(AiTier.Thinking, "he");

        Assert.All(status.Routes, r => Assert.False(r.UsesTier, $"{r.Task} was reported as moved: {r.Provider}:{r.Model}"));
        Assert.True(status.FallbackActive);
        Assert.Equal(AiTierReadiness.RouteNotConfigured, Service(opt, registry: Registry("Ollama")).EvaluateThinkingReadiness("he"));
    }

    /// <summary>
    /// The kill-switch state: a book stores "thinking" but the tier keys are gone, so it runs locally.
    /// Readiness says why, FallbackActive says it is happening now, and the routes name the local models the
    /// run will use; three separate facts, because the UI says all three.
    /// </summary>
    [Fact]
    public void WithTheTierKeysDeleted_AStoredThinkingBook_ReportsRouteNotConfigured_AndAVisibleFallback()
    {
        var opt = Options(
            ("LinguisticAnalysis", Local, "local-linguistic"),
            ("Proofread", Local, "local-proofread"));
        var status = Service(opt).Describe(AiTier.Thinking, "he");

        Assert.Equal(AiTierReadiness.RouteNotConfigured, status.ThinkingReadiness);
        Assert.True(status.FallbackActive);
        Assert.All(status.Routes, r => Assert.False(r.UsesTier));
        Assert.All(status.Routes, r => Assert.Equal(Local, r.Provider));
    }

    /// <summary>
    /// A half-configured tier entry falls through the both-non-empty predicate, so it is indistinguishable
    /// from "no key" and produces the same visible fallback rather than a half-promise.
    /// </summary>
    [Theory]
    [InlineData(Cloud, "")]
    [InlineData("", "cloud-linguistic")]
    public void AHalfConfiguredTierEntry_IsReportedAsNotConfigured(string provider, string model)
    {
        var opt = Options(
            ("LinguisticAnalysis", Local, "local-linguistic"),
            ("Proofread", Local, "local-proofread"));
        opt.FeatureModels!["LinguisticAnalysis_thinking"] = new FeatureModelOptions { Provider = provider, Model = model };
        opt.FeatureModels!["Proofread_thinking"] = new FeatureModelOptions { Provider = provider, Model = model };

        var status = Service(opt).Describe(AiTier.Thinking, "he");
        Assert.Equal(AiTierReadiness.RouteNotConfigured, status.ThinkingReadiness);
        Assert.True(status.FallbackActive);
    }

    /// <summary>
    /// A tier route naming an unregistered provider makes the run throw "Unknown AI provider". The surface
    /// pre-flights it and does not report it as falling back to local, because it does not fall back: it fails.
    /// </summary>
    [Fact]
    public void ATierRouteNamingAnUnregisteredProvider_IsProviderNotRegistered_NotAFallback()
    {
        var opt = Options(
            ("LinguisticAnalysis", Local, "local-linguistic"),
            ("LinguisticAnalysis_thinking", "NoSuchProvider", "some-model"),
            ("Proofread", Local, "local-proofread"));
        var status = Service(opt, registry: Registry(Local, Cloud)).Describe(AiTier.Thinking, "he");

        Assert.Equal(AiTierReadiness.ProviderNotRegistered, status.ThinkingReadiness);
        Assert.False(status.FallbackActive); // a route DID move; it just cannot be served
    }

    /// <summary>
    /// The tier keys are right and the provider is registered, but there is no API key. Reported apart from
    /// the kill-switch state because the next action differs (set a key vs. accept the local tier).
    /// </summary>
    [Fact]
    public void ATierRouteWithNoApiKey_IsProviderCredentialsMissing()
    {
        using var _ = new ClearedApiKeyEnvironment();
        var status = Service(ShippedShape(), config: Config()).Describe(AiTier.Thinking, "he");
        Assert.Equal(AiTierReadiness.ProviderCredentialsMissing, status.ThinkingReadiness);
    }

    /// <summary>
    /// <c>appsettings.json</c> commits <c>"__AI_OPENROUTER_APIKEY__"</c>; it is non-empty, so a naive check
    /// would call the tier ready and the run would 401. This check and <see cref="OpenAiCompatibleProvider"/>
    /// both read <see cref="ProviderCredentials"/>, which keeps the two answers the same.
    /// </summary>
    [Fact]
    public void TheCommittedApiKeyPlaceholder_CountsAsNoKey()
    {
        using var _ = new ClearedApiKeyEnvironment();
        var status = Service(ShippedShape(), config: Config(("Ai:Providers:OpenRouter:ApiKey", "__AI_OPENROUTER_APIKEY__")))
            .Describe(AiTier.Thinking, "he");
        Assert.Equal(AiTierReadiness.ProviderCredentialsMissing, status.ThinkingReadiness);
    }

    /// <summary>The environment-variable rung the provider itself honours is honoured here too.</summary>
    [Fact]
    public void AnEnvironmentVariableApiKey_CountsAsConfigured()
    {
        const string EnvName = "AI_OPENROUTER_APIKEY";
        var previous = Environment.GetEnvironmentVariable(EnvName);
        try
        {
            Environment.SetEnvironmentVariable(EnvName, "sk-from-env");
            var status = Service(ShippedShape(), config: Config(("Ai:Providers:OpenRouter:ApiKey", "__AI_OPENROUTER_APIKEY__")))
                .Describe(AiTier.Thinking, "he");
            Assert.Equal(AiTierReadiness.Ready, status.ThinkingReadiness);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvName, previous);
        }
    }

    /// <summary>
    /// Readiness is a property of the deployment, not the book: the control enables or disables the thinking
    /// option before anyone opts in, so a book still on fast gets the same verdict.
    /// </summary>
    [Fact]
    public void Readiness_IsTheSame_WhicheverTierTheBookCurrentlyStores()
    {
        var svc = Service(ShippedShape());
        Assert.Equal(
            svc.Describe(AiTier.Fast, "he").ThinkingReadiness,
            svc.Describe(AiTier.Thinking, "he").ThinkingReadiness);
        Assert.Equal(AiTierReadiness.Ready, svc.EvaluateThinkingReadiness("he"));
    }

    /// <summary>
    /// An English book is Ready because LinguisticAnalysis moves for it even though Proofread does not.
    /// Readiness computed from Proofread alone would tell English books the tier is unavailable.
    /// </summary>
    [Fact]
    public void AnEnglishBook_IsStillReady_BecauseLinguisticAnalysisMoves()
        => Assert.Equal(AiTierReadiness.Ready, Service(ShippedShape()).EvaluateThinkingReadiness("en"));

    /// <summary>
    /// Against the shipped appsettings.json: a Hebrew book on the thinking tier moves both tasks to
    /// OpenRouter/google/gemma-4-31b-it, and an English book keeps its local Proofread. Deleting a tier key
    /// (the documented kill-switch) turns this red instead of quietly changing what the UI claims.
    /// </summary>
    [Fact]
    public void TheShippedConfig_MovesBothTasksForHebrew_AndOnlyLinguisticAnalysisForEnglish()
    {
        var opt = ProviderTuningConfigParityTests.LoadShippedAiOptions();
        var svc = Service(opt);

        var hebrew = svc.Describe(AiTier.Thinking, "he");
        Assert.All(hebrew.Routes, r => Assert.True(r.UsesTier, $"{r.Task} did not move on the shipped config."));
        Assert.All(hebrew.Routes, r => Assert.Equal("OpenRouter", r.Provider));
        Assert.All(hebrew.Routes, r => Assert.Equal("google/gemma-4-31b-it", r.Model));

        var english = svc.Describe(AiTier.Thinking, "en");
        Assert.True(english.Routes.Single(r => r.Task == nameof(AiTaskType.LinguisticAnalysis)).UsesTier);
        var englishProofread = english.Routes.Single(r => r.Task == nameof(AiTaskType.Proofread));
        Assert.False(englishProofread.UsesTier);
        Assert.Equal("Ollama", englishProofread.Provider);
    }

    /// <summary>
    /// The fast tier's shipped routes are the local models, as the control's "fast" option claims, so a
    /// config edit that pointed a bare task key at a cloud provider cannot make the "local, free, private"
    /// copy false unnoticed.
    /// </summary>
    [Fact]
    public void TheShippedFastTier_IsLocalForEveryAllowlistedTask()
    {
        var status = Service(ProviderTuningConfigParityTests.LoadShippedAiOptions()).Describe(AiTier.Fast, "he");
        Assert.All(status.Routes, r => Assert.Equal("Ollama", r.Provider));
    }
}

/// <summary>
/// The BookDto and endpoint half of the surface: normalization on read, and the write path's
/// rejections.
/// </summary>
[Collection(AiTierEnvironmentCollection.Name)]
public class AiTierControllerTests
{
    private const string Local = "Ollama";
    private const string Cloud = "OpenRouter";

    private static AppDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"aitier-surface-{Guid.NewGuid()}")
            .Options;
        return new AppDbContext(options);
    }

    private static BooksController NewController(AppDbContext db, AiTierStatusService tierStatus)
    {
        var scopeFactory = new Mock<IServiceScopeFactory>();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.Setup(l => l.ApplicationStopping).Returns(CancellationToken.None);
        return new BooksController(
            db,
            bookIntelligence: null!,
            styleBaseline: null!,
            bookSummary: null!,
            bookReview: null!,
            chapterBrief: null!,
            progress: null!,
            aiTierStatus: tierStatus,
            profileBuilds: null!,
            scopeFactory: scopeFactory.Object,
            appLifetime: lifetime.Object,
            logger: NullLogger<BooksController>.Instance);
    }

    private static async Task<Guid> SeedBookAsync(AppDbContext db, string language, string? storedTier)
    {
        var book = new Book { Title = "T", Language = language, AiTier = storedTier };
        db.Books.Add(book);
        await db.SaveChangesAsync();
        return book.Id;
    }

    /// <summary>
    /// The column is a nullable free string so a legacy or hand-edited row degrades instead of throwing; the
    /// wire value is always exactly "fast" or "thinking", so no client owns a second copy of the defensive
    /// parse.
    /// </summary>
    [Theory]
    [InlineData(null, "fast")]
    [InlineData("", "fast")]
    [InlineData("   ", "fast")]
    [InlineData("fast", "fast")]
    [InlineData("thinking", "thinking")]
    [InlineData("Thinking", "thinking")]
    [InlineData("  THINKING  ", "thinking")]
    [InlineData("turbo", "fast")]
    public async Task TheStoredTier_IsNormalizedOnTheWire(string? stored, string expected)
    {
        using var db = NewDb();
        var bookId = await SeedBookAsync(db, "he", stored);
        var controller = NewController(db, AiTierStatusServiceTests.Service(AiTierStatusServiceTests.ShippedShape()));

        var detail = Assert.IsType<BookDetailDto>(
            Assert.IsType<OkObjectResult>((await controller.GetById(bookId, CancellationToken.None)).Result).Value);
        Assert.Equal(expected, detail.AiTier);

        var list = Assert.IsType<List<BookDto>>(
            Assert.IsType<OkObjectResult>((await controller.GetAll(CancellationToken.None)).Result).Value);
        Assert.Equal(expected, list.Single().AiTier);

        var tier = Assert.IsType<BookAiTierDto>(
            Assert.IsType<OkObjectResult>((await controller.GetAiTier(bookId, CancellationToken.None)).Result).Value);
        Assert.Equal(expected, tier.Tier);
    }

    /// <summary>Opting in moves both the stored column and every allowlisted task's effective tier.</summary>
    [Fact]
    public async Task OptingIn_StoresTheTier_AndTheReportedRoutesMove()
    {
        using var db = NewDb();
        var bookId = await SeedBookAsync(db, "he", null);
        var controller = NewController(db, AiTierStatusServiceTests.Service(AiTierStatusServiceTests.ShippedShape()));

        var dto = Assert.IsType<BookAiTierDto>(
            Assert.IsType<OkObjectResult>(
                (await controller.UpdateAiTier(bookId, new UpdateBookAiTierRequest("thinking"), CancellationToken.None)).Result).Value);

        Assert.Equal("thinking", dto.Tier);
        Assert.Equal("ready", dto.ThinkingReadiness);
        Assert.False(dto.FallbackActive);
        // Routes are not on the wire: EffectiveTier says the route moved and readiness says it can.
        foreach (var task in AiTierPolicy.TieredTasks)
        {
            var reported = dto.Tasks.Single(t => t.Task == task.ToString());
            Assert.Equal("thinking", reported.EffectiveTier);
            Assert.False(reported.FallbackActive);
            Assert.Equal("ready", reported.ThinkingReadiness);
        }
        Assert.Equal("thinking", (await db.Books.FindAsync(bookId))!.AiTier);
    }

    /// <summary>Opting back out is always allowed, whatever the deployment's readiness.</summary>
    [Fact]
    public async Task OptingBackToFast_IsAlwaysAllowed_EvenWhenTheTierIsUnavailable()
    {
        using var _ = new ClearedApiKeyEnvironment();
        using var db = NewDb();
        var bookId = await SeedBookAsync(db, "he", "thinking");
        var controller = NewController(db, AiTierStatusServiceTests.Service(
            AiTierStatusServiceTests.ShippedShape(), config: AiTierStatusServiceTests.Config()));

        var dto = Assert.IsType<BookAiTierDto>(
            Assert.IsType<OkObjectResult>(
                (await controller.UpdateAiTier(bookId, new UpdateBookAiTierRequest("fast"), CancellationToken.None)).Result).Value);

        Assert.Equal("fast", dto.Tier);
        Assert.Equal("fast", (await db.Books.FindAsync(bookId))!.AiTier);
    }

    /// <summary>
    /// An unrecognised token is a 400, not a defensive parse. <c>AiTierPolicy.Parse</c> is fail-safe for
    /// reads, so a legacy row never throws, but a write that stored "fast" because the caller typed "thinkng"
    /// would leave the UI and the database disagreeing with nothing to notice.
    /// </summary>
    [Theory]
    [InlineData("thinkng")]
    [InlineData("cloud")]
    [InlineData("")]
    [InlineData(null)]
    public async Task AnUnrecognisedTier_IsRejected_AndDoesNotSilentlyStoreFast(string? requested)
    {
        using var db = NewDb();
        var bookId = await SeedBookAsync(db, "he", "thinking");
        var controller = NewController(db, AiTierStatusServiceTests.Service(AiTierStatusServiceTests.ShippedShape()));

        var result = await controller.UpdateAiTier(bookId, new UpdateBookAiTierRequest(requested), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal("thinking", (await db.Books.FindAsync(bookId))!.AiTier);
    }

    /// <summary>
    /// A deployment where the thinking tier cannot route does not accept a book being set to it: the stored
    /// value would advertise a tier that cannot run. The rejection carries the readiness reason so the UI can
    /// say which problem it is.
    /// </summary>
    [Fact]
    public async Task SettingThinking_IsRejected_WhenTheTierCannotRouteOnThisDeployment()
    {
        using var _ = new ClearedApiKeyEnvironment();
        using var db = NewDb();
        var bookId = await SeedBookAsync(db, "he", null);
        var noKeys = AiTierStatusServiceTests.Service(
            AiTierStatusServiceTests.ShippedShape(), config: AiTierStatusServiceTests.Config());
        var controller = NewController(db, noKeys);

        var result = await controller.UpdateAiTier(bookId, new UpdateBookAiTierRequest("thinking"), CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Contains("providerCredentialsMissing", System.Text.Json.JsonSerializer.Serialize(conflict.Value));
        Assert.Null((await db.Books.FindAsync(bookId))!.AiTier);
    }

    /// <summary>
    /// A book already stored as thinking on a deployment whose tier keys were since removed reads back
    /// truthfully: readiness routeNotConfigured, fallbackActive true, and every task on fast. The
    /// kill-switch degrades visibly for books that already opted in, not only blocks new ones.
    /// </summary>
    [Fact]
    public async Task AnAlreadyOptedInBook_ReadsBackAsVisiblyFallingBack_AfterTheKillSwitch()
    {
        using var db = NewDb();
        var bookId = await SeedBookAsync(db, "he", "thinking");
        var killSwitched = AiTierStatusServiceTests.Service(AiTierStatusServiceTests.Options(
            ("LinguisticAnalysis", Local, "local-linguistic"),
            ("Proofread", Local, "local-proofread")));
        var controller = NewController(db, killSwitched);

        var dto = Assert.IsType<BookAiTierDto>(
            Assert.IsType<OkObjectResult>((await controller.GetAiTier(bookId, CancellationToken.None)).Result).Value);

        Assert.Equal("thinking", dto.Tier);
        Assert.Equal("routeNotConfigured", dto.ThinkingReadiness);
        Assert.True(dto.FallbackActive);
        // Every allowlisted task is visibly falling back and none runs thinking. Model names are not on the
        // payload (AiTierDtoDeidentificationTests pins their absence).
        foreach (var task in AiTierPolicy.TieredTasks)
        {
            var reported = dto.Tasks.Single(t => t.Task == task.ToString());
            Assert.True(reported.FallbackActive);
            Assert.Equal("fast", reported.EffectiveTier);
        }
    }

    /// <summary>A missing book is a 404 on both verbs rather than a default-tier answer.</summary>
    [Fact]
    public async Task AMissingBook_Is404_OnBothVerbs()
    {
        using var db = NewDb();
        var controller = NewController(db, AiTierStatusServiceTests.Service(AiTierStatusServiceTests.ShippedShape()));
        Assert.IsType<NotFoundResult>((await controller.GetAiTier(Guid.NewGuid(), CancellationToken.None)).Result);
        Assert.IsType<NotFoundResult>(
            (await controller.UpdateAiTier(Guid.NewGuid(), new UpdateBookAiTierRequest("fast"), CancellationToken.None)).Result);
    }
}

/// <summary>
/// <see cref="ProviderCredentials"/> is shared by the provider that makes the call and the pre-flight that
/// promises it, so its rungs are pinned here rather than being an implementation detail of either.
/// </summary>
[Collection(AiTierEnvironmentCollection.Name)]
public class AiTierProviderCredentialsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] entries) =>
        AiTierStatusServiceTests.Config(entries);

    [Fact]
    public void TheProvidersSection_Wins()
        => Assert.Equal("sk-a", ProviderCredentials.ResolveApiKey(Config(("Ai:Providers:OpenRouter:ApiKey", "sk-a")), "OpenRouter"));

    /// <summary>
    /// The committed <c>__AI_OPENROUTER_APIKEY__</c> marker is non-empty and would otherwise be sent as a
    /// Bearer token, producing a 401 that reads like a bad key rather than a missing one.
    /// </summary>
    [Theory]
    [InlineData("__AI_OPENROUTER_APIKEY__")]
    [InlineData("__SOMETHING__")]
    public void AnUninterpolatedPlaceholder_CountsAsAbsent(string placeholder)
    {
        using var _ = new ClearedApiKeyEnvironment();
        Assert.Null(ProviderCredentials.ResolveApiKey(Config(("Ai:Providers:OpenRouter:ApiKey", placeholder)), "OpenRouter"));
    }

    [Fact]
    public void TheLegacySection_IsOnlyConsultedWhenAsked()
    {
        using var _ = new ClearedApiKeyEnvironment();
        var config = Config(("Ai:OpenAI:ApiKey", "sk-legacy"));
        Assert.Null(ProviderCredentials.ResolveApiKey(config, "OpenAI"));
        Assert.Equal("sk-legacy", ProviderCredentials.ResolveApiKey(config, "OpenAI", includeLegacySection: true));
    }

    [Fact]
    public void ABlankProviderName_IsNull_RatherThanAnEnvironmentLookupForAI__APIKEY()
        => Assert.Null(ProviderCredentials.ResolveApiKey(Config(), "  "));

    /// <summary>
    /// A key pasted with a trailing newline (a common user-secrets artifact) resolves trimmed: sent verbatim
    /// as a Bearer token it fails as a malformed HTTP header rather than as a bad key, a worse diagnostic.
    /// </summary>
    [Fact]
    public void AConfigKey_WithTrailingWhitespace_ResolvesTrimmed()
        => Assert.Equal("sk-a", ProviderCredentials.ResolveApiKey(Config(("Ai:Providers:OpenRouter:ApiKey", "sk-a\n")), "OpenRouter"));

    /// <summary>Same normalization on the environment-variable rung, which is a separate return path from config.</summary>
    [Fact]
    public void AnEnvironmentVariableKey_WithSurroundingWhitespace_ResolvesTrimmed()
    {
        using var _ = new ClearedApiKeyEnvironment();
        Environment.SetEnvironmentVariable("AI_OPENROUTER_APIKEY", "  sk-env  ");
        try
        {
            Assert.Equal("sk-env", ProviderCredentials.ResolveApiKey(Config(), "OpenRouter"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AI_OPENROUTER_APIKEY", null);
        }
    }

    /// <summary>Trimming does not change the placeholder rung's "absent" outcome.</summary>
    [Fact]
    public void ThePlaceholder_StillResolvesNull_AfterTheTrimFix()
    {
        using var _ = new ClearedApiKeyEnvironment();
        Assert.Null(ProviderCredentials.ResolveApiKey(Config(("Ai:Providers:OpenRouter:ApiKey", "__AI_OPENROUTER_APIKEY__")), "OpenRouter"));
    }
}
