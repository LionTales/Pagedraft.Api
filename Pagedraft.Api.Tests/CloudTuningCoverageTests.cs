using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Pagedraft.Api.Data;
using Pagedraft.Api.Services;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// Every task Ollama tunes needs a per-task entry on every registered, non-waived provider. A provider entry
/// that omits NumCtx binds <see cref="ProviderTuningOptions.NumCtx"/>'s class default 4096, which is
/// <c>&gt; 0</c> and so WINS the lookup instead of falling through: a cloud-routed BookReview then collapses
/// its whole-book budget 16384 -> 4096, the failure <c>_comment_Ollama_BookReview</c> describes (prompt
/// truncated, the model returns a lone <c>{</c>, every dimension null, the job reports Succeeded with 0
/// findings).
///
/// Providers and tuning keys come from the REAL <see cref="AiProviderRegistry"/> and the REAL
/// appsettings.json (the oracle and waiver tables are hand-authored), so the hole cannot reopen when a
/// provider is added. Class named *ConfigParityTests so the
/// standing <c>--filter "FullyQualifiedName~ConfigParity"</c> run picks it up with the other config guards.
/// </summary>
public class CloudTuningCoverageConfigParityTests
{
    /// <summary>
    /// The context window BookReview must have on every provider. Mirrors the shipped
    /// <c>Ollama_BookReview</c> / <c>Ollama_LinguisticAnalysis</c> / <c>Ollama_Summarization</c> value ON
    /// PURPOSE: routing a task to the cloud tier must change only the MODEL, or a local-vs-cloud measurement
    /// is confounded by a different input budget.
    /// </summary>
    private const int WholeBookNumCtx = 16384;

    /// <summary>
    /// PROVIDERS WAIVED FROM THE FULL PER-TASK MIRROR. A name is added only with its reason, so skipping a
    /// provider is a recorded decision rather than an oversight. OpenAI / Azure / Anthropic are not wired as
    /// tier targets and their <c>Ai:Providers</c> API keys are placeholders: tuning a task for a provider
    /// nothing routes to would be config asserting a decision nobody made.
    /// The waiver does NOT cover BookReview, whose under-sizing failure is total AND silent: it gets an
    /// explicit window on EVERY registered provider (<see cref="BookReviewWindow_IsNeverTheClassDefault_UnderAnyRegisteredProvider"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> ProvidersWaivedFromTheFullMirror =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OpenAI", "Azure", "Anthropic" };

    /// <summary>Tasks BookReview-floored on every provider regardless of the waiver above.</summary>
    private static readonly IReadOnlyList<AiTaskType> TasksFlooredOnEveryProvider = new[] { AiTaskType.BookReview };

    /// <summary>
    /// Returns the <c>{Provider}_{Task}</c> keys that SHOULD exist and do not: for every non-Ollama provider
    /// that is not waived, one per task that Ollama has bothered to tune. "Ollama has a per-task entry" is the
    /// right trigger because that entry is itself the recorded statement that this task's defaults are wrong
    /// for it; a provider that inherits the flat entry inherits the class default with it. Extracted so the
    /// <c>MirrorCheck_*</c> tests can prove the check is not vacuous.
    /// </summary>
    internal static List<string> MissingCloudCounterparts(
        IReadOnlyDictionary<string, ProviderTuningOptions> settings,
        IEnumerable<string> providerNames,
        IReadOnlySet<string> waivedProviders)
    {
        var ollamaTunedTasks = Enum.GetValues<AiTaskType>()
            .Where(t => settings.ContainsKey(ProviderTuningResolver.TaskKey("Ollama", t)))
            .ToList();

        return (from provider in providerNames
                where !string.Equals(provider, "Ollama", StringComparison.OrdinalIgnoreCase)
                      && !waivedProviders.Contains(provider)
                from task in ollamaTunedTasks
                let key = ProviderTuningResolver.TaskKey(provider, task)
                where !settings.ContainsKey(key)
                select key)
            .ToList();
    }

    /// <summary>
    /// THE GUARD. Every task Ollama tunes must have a counterpart on every registered, non-waived provider.
    /// Driven off <see cref="AiProviderRegistry"/>, so registering a new provider fails here until someone
    /// either tunes it or writes down why it does not need tuning.
    /// </summary>
    [Fact]
    public void EveryOllamaTunedTask_HasACloudCounterpart_OnEveryConfiguredProvider()
    {
        var opt = ProviderTuningConfigParityTests.LoadShippedAiOptions();
        var missing = MissingCloudCounterparts(
            opt.ProviderSettings!, ProviderTuningOutputKnobTests.RegisteredProviderNames(), ProvidersWaivedFromTheFullMirror);

        Assert.True(missing.Count == 0,
            "Ai:ProviderSettings is missing per-task tuning for a configured provider: [" +
            string.Join(", ", missing) + "]. Without an entry the lookup binds the ProviderTuningOptions CLASS " +
            "DEFAULT (NumCtx 4096), which is > 0 and therefore WINS rather than falling through - so a " +
            "whole-book task routed there collapses its budget to 4096 and fails silently (prompt truncated, " +
            "every dimension null, job still reports Succeeded). Add the entry with an explicit NumCtx sized to " +
            "that model's real window, or waive the provider BY NAME in ProvidersWaivedFromTheFullMirror with " +
            "the reason - but note BookReview is never waivable.");
    }

    /// <summary>
    /// THE NON-WAIVABLE FLOOR: BookReview must never resolve the class default window under ANY registered
    /// provider. Asserted on the resolved BUDGET too, the number the failure is made of: at num_ctx 4096 the
    /// derived budget bottoms out on <see cref="AiOptions.EffectiveBookContextTokenBudget"/>'s 256-token floor,
    /// so essentially no book reaches the model while the job still reports success.
    /// </summary>
    [Fact]
    public void BookReviewWindow_IsNeverTheClassDefault_UnderAnyRegisteredProvider()
    {
        var classDefaultNumCtx = new ProviderTuningOptions().NumCtx;
        var failures = new List<string>();

        foreach (var provider in ProviderTuningOutputKnobTests.RegisteredProviderNames())
        {
            foreach (var task in TasksFlooredOnEveryProvider)
            {
                var opt = ProviderTuningConfigParityTests.LoadShippedAiOptions();
                // Route the task at this provider exactly as a tier switch would (both fields non-empty, which
                // is the predicate LinguisticModelResolver and AiRouter share).
                opt.FeatureModels![task.ToString()] = new FeatureModelOptions { Provider = provider, Model = "tier-model" };

                var numCtx = BookContextAssembler.ResolveNumCtxForTask(opt, task);
                var reserve = BookContextAssembler.ResolveOutputReserveForTask(opt, task);
                var budget = opt.EffectiveBookContextTokenBudget(numCtx, reserve);

                if (numCtx <= classDefaultNumCtx)
                    failures.Add($"{provider}/{task}: num_ctx resolved {numCtx}, which is the class default " +
                                 $"({classDefaultNumCtx}) - add Ai:ProviderSettings:{ProviderTuningResolver.TaskKey(provider, task)}");
                if (numCtx != WholeBookNumCtx)
                    failures.Add($"{provider}/{task}: num_ctx {numCtx} does not match the whole-book window {WholeBookNumCtx} " +
                                 "every other provider uses; a tier switch must change the MODEL, not the input budget");
                if (budget < 8192)
                    failures.Add($"{provider}/{task}: derived book budget {budget} tokens (reserve {reserve}) - " +
                                 "a whole book cannot be reviewed through that, and the job would still report success");
            }
        }

        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>
    /// HAND-AUTHORED oracle for the CLOUD surface (<c>ProviderTuningConfigParityTests.Oracle</c> covers Ollama);
    /// not derived from the config, since a derived table passes for any config.
    ///   NumCtx    = the LOCAL window for the same task (16384 whole-book/whole-chapter; 4096 for Proofread and
    ///               LineEdit, whose Ollama entries omit NumCtx), so a tier switch changes only the model.
    ///   MaxTokens = the measured Ollama NumPredict for the same task: output size is a property of the prompt,
    ///               and on a PAID provider an oversized cap is direct cost exposure.
    /// Editing a cloud entry turns this red; update the row WITH the config.
    /// </summary>
    private static readonly Dictionary<string, (int NumCtx, int MaxTokens)> CloudOracle = new(StringComparer.Ordinal)
    {
        ["OpenRouter_Proofread"] = (4096, 4096),
        ["OpenRouter_LineEdit"] = (4096, 5120),
        ["OpenRouter_LinguisticAnalysis"] = (16384, 5120),
        ["OpenRouter_BookReview"] = (16384, 6144),
        ["OpenRouter_Summarization"] = (16384, 2048),
        ["OpenRouter_AnalysisRepair"] = (16384, 2048),
        ["OpenRouter_TermRepair"] = (16384, 256),
        ["OpenRouter_GenericChat"] = (16384, 2048),
        // MaxTokens 2048 = the measured output size of a chat answer; NumCtx 16384 mirrors Ollama_ProductChat,
        // the window the whole-file retrieval math is computed against.
        ["OpenRouter_ProductChat"] = (16384, 2048),
        ["OpenAI_BookReview"] = (16384, 6144),
        ["Azure_BookReview"] = (16384, 6144),
        ["Anthropic_BookReview"] = (16384, 6144)
    };

    [Fact]
    public void ShippedCloudTuning_MatchesTheHandAuthoredOracle()
    {
        var settings = ProviderTuningConfigParityTests.LoadShippedAiOptions().ProviderSettings!;

        foreach (var (key, expected) in CloudOracle)
        {
            Assert.True(settings.TryGetValue(key, out var tuning), $"Ai:ProviderSettings:{key} is missing.");
            Assert.True(expected.NumCtx == tuning!.NumCtx, $"{key}: NumCtx expected {expected.NumCtx}, got {tuning.NumCtx}.");
            Assert.True(expected.MaxTokens == tuning.MaxTokens, $"{key}: MaxTokens expected {expected.MaxTokens}, got {tuning.MaxTokens}.");
        }
    }

    /// <summary>
    /// A cloud entry must set <c>MaxTokens</c>, never <c>NumPredict</c>. The cloud families put
    /// <c>max_tokens</c> on the wire and <c>BookContextAssembler.ResolveOutputReserveForTask</c>
    /// reads the field that family actually sends, so a cloud entry that set NumPredict would be sent nothing
    /// and reserved wrongly, silently, at the class default.
    /// </summary>
    [Fact]
    public void EveryCloudEntry_SetsMaxTokens_AndLeavesNumPredictAtTheClassDefault()
    {
        var settings = ProviderTuningConfigParityTests.LoadShippedAiOptions().ProviderSettings!;
        var defaults = new ProviderTuningOptions();

        foreach (var key in CloudOracle.Keys)
        {
            var tuning = settings[key];
            Assert.True(tuning.MaxTokens > 0, $"{key}: a cloud entry must set MaxTokens - that is the field its family sends.");
            Assert.True(defaults.NumPredict == tuning.NumPredict,
                $"{key}: sets NumPredict ({tuning.NumPredict}). NumPredict is Ollama's knob; a cloud provider never sends it, " +
                "so this value is invisible on the wire while looking like it was configured. Use MaxTokens.");
            // RepeatPenalty likewise has no field in the cloud payloads (OpenAiProvider.BuildPayload sends no
            // repeat penalty), so a cloud entry that set it would be dead config.
            Assert.True(Math.Abs(defaults.RepeatPenalty - tuning.RepeatPenalty) < 1e-9,
                $"{key}: sets RepeatPenalty ({tuning.RepeatPenalty}), which no cloud payload carries - dead config.");
        }
    }

    /// <summary>A waiver for a provider that no longer exists is stale and hides nothing; clean it up.</summary>
    [Fact]
    public void EveryWaivedProvider_IsStillRegistered()
    {
        var registered = ProviderTuningOutputKnobTests.RegisteredProviderNames();
        var stale = ProvidersWaivedFromTheFullMirror
            .Where(w => !registered.Contains(w, StringComparer.OrdinalIgnoreCase))
            .ToList();

        Assert.True(stale.Count == 0,
            $"Waived provider(s) no longer in AiProviderRegistry: [{string.Join(", ", stale)}]. Remove the waiver.");
    }

    [Fact]
    public void MirrorCheck_ReportsAMissingCounterpart()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["Ollama_BookReview"] = new ProviderTuningOptions { NumCtx = 16384 },
            ["OpenRouter"] = new ProviderTuningOptions { MaxTokens = 5120 }
        };

        var missing = MissingCloudCounterparts(
            settings, new[] { "Ollama", "OpenRouter" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal(new[] { "OpenRouter_BookReview" }, missing);
    }

    [Fact]
    public void MirrorCheck_IsSatisfiedByThePresenceOfTheCounterpart()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["Ollama_BookReview"] = new ProviderTuningOptions { NumCtx = 16384 },
            ["OpenRouter_BookReview"] = new ProviderTuningOptions { NumCtx = 16384, MaxTokens = 6144 }
        };

        Assert.Empty(MissingCloudCounterparts(
            settings, new[] { "Ollama", "OpenRouter" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
    }

    [Fact]
    public void MirrorCheck_HonoursTheWaiver()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["Ollama_BookReview"] = new ProviderTuningOptions { NumCtx = 16384 }
        };

        Assert.Empty(MissingCloudCounterparts(
            settings,
            new[] { "Ollama", "Anthropic" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Anthropic" }));
    }

    /// <summary>
    /// The trigger set is derived from the config, not hard-coded: a task Ollama does NOT tune is not demanded
    /// of the cloud either. Translation is that task in the shipped config, which is why it is legitimately
    /// absent from the cloud entries.
    /// </summary>
    [Fact]
    public void MirrorCheck_DoesNotDemandACounterpartForATaskOllamaDoesNotTune()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["Ollama"] = new ProviderTuningOptions { NumCtx = 8192 },
            ["OpenRouter"] = new ProviderTuningOptions { MaxTokens = 5120 }
        };

        Assert.Empty(MissingCloudCounterparts(
            settings, new[] { "Ollama", "OpenRouter" }, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

        var shipped = ProviderTuningConfigParityTests.LoadShippedAiOptions().ProviderSettings!;
        Assert.False(shipped.ContainsKey(ProviderTuningResolver.TaskKey("Ollama", AiTaskType.Translation)));
    }
}

/// <summary>
/// The guard class above cannot catch a MISCONFIGURED DEPLOYMENT (an appsettings.Production override, an
/// environment variable, a provider wired at runtime), so <see cref="BookContextAssembler.ResolveBudgetTokens"/>
/// warns when a WHOLE-BOOK task resolves a context window at or below the <see cref="ProviderTuningOptions"/>
/// class default, naming the provider, the task, the resolved window and the config key to add.
///
/// Class named *ProviderTuning* so the standing <c>FullyQualifiedName~ProviderTuning</c> filter picks it up.
/// </summary>
public class ProviderTuningUnsizedWindowWarningTests
{
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<string> Warnings { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Warnings);
        public void Dispose() { }

        private sealed class CapturingLogger : ILogger
        {
            private readonly List<string> _sink;
            public CapturingLogger(List<string> sink) => _sink = sink;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                    lock (_sink) _sink.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>
    /// Builds a real <see cref="BookContextAssembler"/> through DI with a capturing logger, so the assertion is
    /// on what the service actually logs rather than on a re-implementation of the condition.
    /// </summary>
    private static (ServiceProvider Sp, CapturingLoggerProvider Logs) BuildAssembler(
        Dictionary<string, ProviderTuningOptions> providerSettings,
        Dictionary<string, FeatureModelOptions>? featureModels)
    {
        var logs = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => { b.SetMinimumLevel(LogLevel.Debug); b.AddProvider(logs); });
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddSingleton<SfdtConversionService>();
        services.AddSingleton<PromptFactory>();

        var router = new Mock<IAiRouter>();
        router.Setup(r => r.CompleteAsync(It.IsAny<AiRequest>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(new AiResponse { Content = "{}", Model = "m", Provider = "test" });
        services.AddSingleton(router.Object);

        services.Configure<AiOptions>(o =>
        {
            o.DefaultProvider = "Ollama";
            o.DefaultModel = "qwen3.5:9b";
            o.BookContextTokenBudget = 0;
            o.BookContextBudgetFraction = 0.5;
            o.ProviderSettings = providerSettings;
            if (featureModels != null) o.FeatureModels = featureModels;
        });

        services.AddScoped<ChapterBriefService>();
        services.AddScoped<BookSummaryService>();
        services.AddScoped<BookContextAssembler>();
        services.AddSingleton<AnalysisProgressTracker>();
        services.AddSingleton<BookSummaryBuildRegistry>();

        return (services.BuildServiceProvider(), logs);
    }

    /// <summary>
    /// BookReview routed at a cloud provider whose entry omits NumCtx: the budget collapses to the 256 floor,
    /// and the warning must say so.
    /// </summary>
    [Fact]
    public void WholeBookTask_OnAProviderWithNoSizedWindow_LogsAWarningNamingProviderTaskAndValue()
    {
        var (sp, logs) = BuildAssembler(
            new Dictionary<string, ProviderTuningOptions>
            {
                // A flat cloud entry with a cap but no window.
                ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 }
            },
            new Dictionary<string, FeatureModelOptions>
            {
                ["BookReview"] = new FeatureModelOptions { Provider = "OpenRouter", Model = "google/gemma-4-31b-it" }
            });
        using var _ = sp;

        var asm = sp.GetRequiredService<BookContextAssembler>();
        var budget = asm.ResolveBudgetTokens(new[] { AiTaskType.BookReview });

        Assert.Equal(256, budget); // the collapse itself: essentially no book reaches the model
        var warning = Assert.Single(logs.Warnings);
        Assert.Contains("BookReview", warning, StringComparison.Ordinal);
        Assert.Contains("OpenRouter", warning, StringComparison.Ordinal);
        Assert.Contains("4096", warning, StringComparison.Ordinal);
        Assert.Contains("OpenRouter_BookReview", warning, StringComparison.Ordinal); // the exact key to add
    }

    /// <summary>
    /// De-duplicated per (provider, task, window): a windowed review derives the budget once per window plus
    /// twice more for the digests, and an observability signal that repeats a dozen times per run is one people
    /// filter out. One instance serves a whole review build (the assembler is AddScoped).
    /// </summary>
    [Fact]
    public void TheWarning_IsEmittedOncePerRun_NotOncePerLookup()
    {
        var (sp, logs) = BuildAssembler(
            new Dictionary<string, ProviderTuningOptions>
            {
                ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 }
            },
            new Dictionary<string, FeatureModelOptions>
            {
                ["BookReview"] = new FeatureModelOptions { Provider = "OpenRouter", Model = "google/gemma-4-31b-it" }
            });
        using var _ = sp;

        var asm = sp.GetRequiredService<BookContextAssembler>();
        for (var i = 0; i < 12; i++) asm.ResolveBudgetTokens(new[] { AiTaskType.BookReview });

        Assert.Single(logs.Warnings);
    }

    /// <summary>
    /// NO FALSE ALARM ON A CORRECT CONFIG. This is the reason the warning lives on the whole-book path rather
    /// than inside the resolver: 4096 is a legitimate resolved window for the CHUNKED tasks (the shipped
    /// Ollama_Proofread / Ollama_LineEdit entries omit NumCtx and resolve exactly that on purpose), so a
    /// warning at the resolver would fire constantly on a correct config and be learned into invisibility.
    /// </summary>
    [Fact]
    public void ASizedWholeBookWindow_LogsNothing()
    {
        var (sp, logs) = BuildAssembler(
            new Dictionary<string, ProviderTuningOptions>
            {
                ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 },
                ["OpenRouter_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 6144, NumCtx = 16384 }
            },
            new Dictionary<string, FeatureModelOptions>
            {
                ["BookReview"] = new FeatureModelOptions { Provider = "OpenRouter", Model = "google/gemma-4-31b-it" }
            });
        using var _ = sp;

        var asm = sp.GetRequiredService<BookContextAssembler>();
        Assert.Equal(8192, asm.ResolveBudgetTokens(new[] { AiTaskType.BookReview }));
        Assert.Empty(logs.Warnings);
    }

    /// <summary>
    /// Every caller of <see cref="BookContextAssembler.ResolveBudgetTokens"/> sizes at <see cref="AiTier.Fast"/>
    /// (pinned by <c>TheWholeBookBudget_IsUnmovedByTheTier_AtTheShippedValues</c>), so an emitter that checked
    /// only the tier it was HANDED would stay silent about a THINKING route with no sized window.
    /// <see cref="AiTaskType.LinguisticAnalysis"/> is both a whole-book task and a tiered task: its FAST route is
    /// sized (16384) and its THINKING route lands on a flat cloud entry with no NumCtx. The budget stays the Fast
    /// route's, and the warning must name the Thinking route, the cloud provider and the key to add.
    /// </summary>
    [Fact]
    public void AWholeBookTask_UnsizedOnTheThinkingRoute_WarnsEvenThoughTheBudgetIsSizedOnTheFastRoute()
    {
        var (sp, logs) = BuildAssembler(
            new Dictionary<string, ProviderTuningOptions>
            {
                // FAST route: properly sized, so a tier-blind emitter sees nothing wrong.
                ["Ollama"] = new ProviderTuningOptions { NumCtx = 8192, NumPredict = 2048 },
                ["Ollama_LinguisticAnalysis"] = new ProviderTuningOptions { NumCtx = 16384, NumPredict = 5120 },
                // THINKING route: a cap but no window, so NumCtx binds the class default.
                ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 }
            },
            new Dictionary<string, FeatureModelOptions>
            {
                ["LinguisticAnalysis"] = new FeatureModelOptions { Provider = "Ollama", Model = "gemma4:12b" },
                ["LinguisticAnalysis_thinking"] =
                    new FeatureModelOptions { Provider = "OpenRouter", Model = "google/gemma-4-31b-it" }
            });
        using var _ = sp;

        var asm = sp.GetRequiredService<BookContextAssembler>();
        var budget = asm.ResolveBudgetTokens(new[] { AiTaskType.LinguisticAnalysis });

        // The budget is still the FAST route's (min(16384*0.5, 16384-5120-1536-512) = 8192): the warning is
        // observability only and must not move the deliberately-Fast sizing.
        Assert.Equal(8192, budget);

        var warning = Assert.Single(logs.Warnings);
        Assert.Contains("LinguisticAnalysis", warning, StringComparison.Ordinal);
        Assert.Contains("OpenRouter", warning, StringComparison.Ordinal);
        Assert.Contains("Thinking tier(s)", warning, StringComparison.Ordinal); // the route it would have missed
        Assert.DoesNotContain("Fast tier(s)", warning, StringComparison.Ordinal); // Fast is sized: not warned about
        Assert.Contains("derived on the Fast route", warning, StringComparison.Ordinal); // budget provenance stated
        Assert.Contains("4096", warning, StringComparison.Ordinal);
        Assert.Contains("OpenRouter_LinguisticAnalysis", warning, StringComparison.Ordinal); // the exact key to add
    }

    /// <summary>
    /// The other half of tier-independence: a task the tier does NOT move (BookReview is outside
    /// <see cref="AiTierPolicy.TieredTasks"/>) resolves the same route on both tiers, so evaluating every tier
    /// must still produce ONE warning, not one per tier. The de-duplication key is the ROUTE
    /// (<c>provider|task|numCtx</c>) precisely so the identical remedy is not printed twice.
    /// </summary>
    [Fact]
    public void AnUnsizedRouteSharedByBothTiers_WarnsOnce_AndNamesBothTiers()
    {
        var (sp, logs) = BuildAssembler(
            new Dictionary<string, ProviderTuningOptions>
            {
                ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 }
            },
            new Dictionary<string, FeatureModelOptions>
            {
                ["BookReview"] = new FeatureModelOptions { Provider = "OpenRouter", Model = "google/gemma-4-31b-it" }
            });
        using var _ = sp;

        sp.GetRequiredService<BookContextAssembler>().ResolveBudgetTokens(new[] { AiTaskType.BookReview });

        var warning = Assert.Single(logs.Warnings);
        Assert.Contains("Fast/Thinking tier(s)", warning, StringComparison.Ordinal);
    }

    /// <summary>
    /// The shipped config is silent on the BookReview route under every registered provider, and on the
    /// LinguisticAnalysis, Summarization and GenericChat routes under Ollama and OpenRouter (the emitter is
    /// tier-independent, so <c>LinguisticAnalysis_thinking</c>, OpenRouter at 16384, is covered), and must STAY silent.
    /// </summary>
    [Fact]
    public void TheShippedConfig_WarnsForNoWholeBookTask_OnAnyRegisteredProvider()
    {
        var shipped = ProviderTuningConfigParityTests.LoadShippedAiOptions();
        var wholeBookTasks = new[]
        {
            AiTaskType.BookReview, AiTaskType.LinguisticAnalysis, AiTaskType.Summarization, AiTaskType.GenericChat
        };

        foreach (var provider in ProviderTuningOutputKnobTests.RegisteredProviderNames())
        {
            foreach (var task in wholeBookTasks)
            {
                // Only BookReview is floored on the waived providers, by decision; the others are asserted on
                // the routes that actually exist (Ollama, and OpenRouter as the wired cloud tier target).
                if (task != AiTaskType.BookReview
                    && !provider.Equals("Ollama", StringComparison.OrdinalIgnoreCase)
                    && !provider.Equals("OpenRouter", StringComparison.OrdinalIgnoreCase))
                    continue;

                var features = new Dictionary<string, FeatureModelOptions>(shipped.FeatureModels!)
                {
                    [task.ToString()] = new FeatureModelOptions { Provider = provider, Model = "tier-model" }
                };
                var (sp, logs) = BuildAssembler(
                    new Dictionary<string, ProviderTuningOptions>(shipped.ProviderSettings!), features);
                using var _ = sp;

                sp.GetRequiredService<BookContextAssembler>().ResolveBudgetTokens(new[] { task });

                Assert.True(logs.Warnings.Count == 0,
                    $"{provider}/{task} still resolves an unsized whole-book window: {string.Join(" | ", logs.Warnings)}");
            }
        }
    }
}
