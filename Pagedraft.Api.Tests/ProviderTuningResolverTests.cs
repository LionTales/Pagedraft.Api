using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Pagedraft.Api.Services.Ai;
using Pagedraft.Api.Services.Ai.Contracts;
using Pagedraft.Api.Services.Analysis;
using Xunit;

namespace Pagedraft.Api.Tests;

/// <summary>
/// In-memory semantics of <see cref="ProviderTuningResolver"/>, the one implementation of the
/// <c>"{Provider}_{TaskType}"</c> then <c>"{Provider}"</c> then class-default tuning precedence. No config
/// file, no network: <see cref="ProviderTuningConfigParityTests"/> pins the SHIPPED values, and
/// <see cref="ProviderTuningWirePayloadTests"/> pins that the resolved values reach the wire.
/// </summary>
public class ProviderTuningResolverTests
{
    private static Dictionary<string, ProviderTuningOptions> Settings() => new()
    {
        ["Ollama"] = new ProviderTuningOptions { Temperature = 0.1, NumPredict = 111, NumCtx = 8192 },
        ["Ollama_BookReview"] = new ProviderTuningOptions { Temperature = 0.9, NumPredict = 6144, NumCtx = 16384 },
        ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 },
        ["OpenRouter_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 9999, NumCtx = 32768 }
    };

    [Fact]
    public void Resolve_PrefersTheTaskSpecificKeyOverTheFlatProviderKey()
    {
        var tuning = ProviderTuningResolver.Resolve(Settings(), "Ollama", AiTaskType.BookReview);

        Assert.Equal(6144, tuning.NumPredict);
        Assert.Equal(16384, tuning.NumCtx);
        Assert.Equal(0.9, tuning.Temperature);
    }

    [Fact]
    public void Resolve_FallsBackToTheFlatProviderKeyWhenNoTaskEntryExists()
    {
        var tuning = ProviderTuningResolver.Resolve(Settings(), "Ollama", AiTaskType.Translation);

        Assert.Equal(111, tuning.NumPredict);
        Assert.Equal(8192, tuning.NumCtx);
    }

    [Fact]
    public void Resolve_FallsBackToTheClassDefaultWhenNeitherKeyExists()
    {
        var tuning = ProviderTuningResolver.Resolve(Settings(), "NoSuchProvider", AiTaskType.BookReview);

        var expected = new ProviderTuningOptions();
        Assert.Equal(expected.Temperature, tuning.Temperature);
        Assert.Equal(expected.MaxTokens, tuning.MaxTokens);
        Assert.Equal(expected.NumPredict, tuning.NumPredict);
        Assert.Equal(expected.RepeatPenalty, tuning.RepeatPenalty);
        Assert.Equal(expected.NumCtx, tuning.NumCtx);
    }

    [Fact]
    public void Resolve_HandlesANullSettingsMap()
    {
        var tuning = ProviderTuningResolver.Resolve(null, "Ollama", AiTaskType.Proofread);

        Assert.Equal(new ProviderTuningOptions().NumCtx, tuning.NumCtx);
    }

    /// <summary>A non-Ollama provider gets its own per-task rung too, not only the flat key's 5120.</summary>
    [Fact]
    public void Resolve_HonoursThePerTaskRungForNonOllamaProvidersToo()
    {
        var tuning = ProviderTuningResolver.Resolve(Settings(), "OpenRouter", AiTaskType.BookReview);

        Assert.Equal(9999, tuning.MaxTokens);
        Assert.Equal(32768, tuning.NumCtx);
    }

    [Fact]
    public void Resolve_NonOllamaProviderStillFallsBackToItsFlatKeyForUnkeyedTasks()
    {
        var tuning = ProviderTuningResolver.Resolve(Settings(), "OpenRouter", AiTaskType.Proofread);

        Assert.Equal(5120, tuning.MaxTokens);
    }

    /// <summary>
    /// THE SILENT-DEFAULT TRAP: an entry that EXISTS but omits a field wins the object-level lookup and
    /// supplies that field's CLASS default. The flat OpenRouter entry sets no NumCtx, so it hands back
    /// 4096; a cloud task needs its own per-task entry rather than assuming inheritance.
    /// </summary>
    [Fact]
    public void Resolve_AnEntryThatOmitsAFieldSuppliesTheClassDefaultRatherThanFallingThrough()
    {
        var tuning = ProviderTuningResolver.Resolve(Settings(), "OpenRouter", AiTaskType.Proofread);

        Assert.Equal(4096, tuning.NumCtx);
        Assert.Equal(4096, new ProviderTuningOptions().NumCtx);
    }

    [Fact]
    public void ResolvePositiveInt_PrefersTheTaskSpecificKey()
    {
        var numCtx = ProviderTuningResolver.ResolvePositiveInt(Settings(), "Ollama", AiTaskType.BookReview, t => t.NumCtx);

        Assert.Equal(16384, numCtx);
    }

    /// <summary>
    /// Unlike the object-level rung, a field-level rung whose selected field is &lt;= 0 falls THROUGH to the
    /// next rung. Only an explicit zero does: an entry that merely OMITS the field binds its positive class
    /// default (NumCtx 4096, NumPredict 2048) and wins, which is why the shipped Ollama_Proofread resolves
    /// 4096 and not the flat entry's 8192.
    /// </summary>
    [Fact]
    public void ResolvePositiveInt_FallsThroughARungWhoseFieldIsExplicitlyZero()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["Ollama"] = new ProviderTuningOptions { NumCtx = 8192 },
            ["Ollama_Proofread"] = new ProviderTuningOptions { NumCtx = 0, NumPredict = 4096 }
        };

        Assert.Equal(8192, ProviderTuningResolver.ResolvePositiveInt(settings, "Ollama", AiTaskType.Proofread, t => t.NumCtx));
        Assert.Equal(4096, ProviderTuningResolver.ResolvePositiveInt(settings, "Ollama", AiTaskType.Proofread, t => t.NumPredict));
    }

    [Fact]
    public void ResolvePositiveInt_FallsBackToTheFieldsClassDefaultWhenNothingMatches()
    {
        Assert.Equal(new ProviderTuningOptions().NumCtx,
            ProviderTuningResolver.ResolvePositiveInt(Settings(), "NoSuchProvider", AiTaskType.Proofread, t => t.NumCtx));
        Assert.Equal(new ProviderTuningOptions().NumPredict,
            ProviderTuningResolver.ResolvePositiveInt(null, "Ollama", AiTaskType.Proofread, t => t.NumPredict));
    }

    /// <summary>
    /// The class defaults must equal <c>{ Temperature = 0.2, NumPredict = 2048 }</c> (the Ollama
    /// fallback) and <c>{ Temperature = 0.2, MaxTokens = 2048 }</c> (the cloud fallback). Moving
    /// <c>Temperature</c>, <c>NumPredict</c> or <c>MaxTokens</c> turns this red; <c>RepeatPenalty</c> and
    /// <c>NumCtx</c> compare the class default with itself, so this test does not pin them.
    /// </summary>
    [Fact]
    public void ClassDefault_StillEqualsTheInlineFallbacksTheProvidersUsedBeforeP1_1()
    {
        var actual = new ProviderTuningOptions();
        var oldOllamaFallback = new ProviderTuningOptions { Temperature = 0.2, NumPredict = 2048 };
        var oldCloudFallback = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 2048 };

        foreach (var old in new[] { oldOllamaFallback, oldCloudFallback })
        {
            Assert.Equal(old.Temperature, actual.Temperature);
            Assert.Equal(old.MaxTokens, actual.MaxTokens);
            Assert.Equal(old.NumPredict, actual.NumPredict);
            Assert.Equal(old.RepeatPenalty, actual.RepeatPenalty);
            Assert.Equal(old.NumCtx, actual.NumCtx);
        }
    }

    [Fact]
    public void TaskKey_IsTheDocumentedUnderscoreForm()
    {
        Assert.Equal("Ollama_BookReview", ProviderTuningResolver.TaskKey("Ollama", AiTaskType.BookReview));
        Assert.Equal("OpenRouter_LinguisticAnalysis", ProviderTuningResolver.TaskKey("OpenRouter", AiTaskType.LinguisticAnalysis));
    }
}

/// <summary>
/// Binds the REAL <c>Pagedraft.Api/appsettings.json</c> and pins, for EVERY <see cref="AiTaskType"/>, the
/// num_ctx / num_predict / repeat_penalty the shipped config resolves to on the Ollama path, through both
/// the provider's whole-entry lookup (what OllamaProvider sends) and
/// <see cref="BookContextAssembler.ResolveNumCtxForTask"/> (what the budget sizers read).
///
/// The table is HAND-AUTHORED, not derived from the config at test time, which would pass for any config.
/// Editing Ai:ProviderSettings turns this red: update the table WITH the config and state which task's
/// effective window moved. Named *ConfigParityTests so a <c>FullyQualifiedName~ConfigParity</c> filter
/// picks it up with the other config guards.
/// </summary>
public class ProviderTuningConfigParityTests
{
    /// <summary>One row of the hand-authored oracle.</summary>
    private readonly record struct Expected(int ProviderNumCtx, int ProviderNumPredict, double RepeatPenalty, int BudgetNumCtx, int BudgetNumPredict);

    /// <summary>
    /// Sources (an unset field binds its class default: NumCtx 4096, RepeatPenalty 1.1):
    ///   Ollama                    = { NumPredict 2048, NumCtx 8192 }
    ///   Ollama_Proofread          = { NumPredict 4096 }
    ///   Ollama_LineEdit           = { NumPredict 5120, RepeatPenalty 1.3 }
    ///   Ollama_LinguisticAnalysis = { NumPredict 5120, RepeatPenalty 1.2, NumCtx 16384 }
    ///   Ollama_TermRepair         = { NumPredict 256, NumCtx 16384 }
    ///   Ollama_BookReview = { NumPredict 6144, NumCtx 16384 }; _Summarization, _AnalysisRepair,
    ///   _GenericChat and _ProductChat = { NumPredict 2048, NumCtx 16384 }
    /// Translation falls to the flat entry. Proofread and LineEdit resolve 4096, not 8192, on BOTH surfaces.
    /// </summary>
    private static readonly Dictionary<AiTaskType, Expected> Oracle = new()
    {
        [AiTaskType.Proofread] = new Expected(4096, 4096, 1.1, 4096, 4096),
        [AiTaskType.LineEdit] = new Expected(4096, 5120, 1.3, 4096, 5120),
        [AiTaskType.LinguisticAnalysis] = new Expected(16384, 5120, 1.2, 16384, 5120),
        [AiTaskType.Summarization] = new Expected(16384, 2048, 1.1, 16384, 2048),
        [AiTaskType.Translation] = new Expected(8192, 2048, 1.1, 8192, 2048),
        [AiTaskType.GenericChat] = new Expected(16384, 2048, 1.1, 16384, 2048),
        [AiTaskType.BookReview] = new Expected(16384, 6144, 1.1, 16384, 6144),
        [AiTaskType.AnalysisRepair] = new Expected(16384, 2048, 1.1, 16384, 2048),
        [AiTaskType.TermRepair] = new Expected(16384, 256, 1.1, 16384, 256),
        // ProductChat's 16384 is load-bearing: the guide retrieval budget (top 4 guides, Hebrew worst case
        // ~8,700 tokens) is sized against it, and Ollama truncates an over-long prompt from the START, where
        // the guides sit. Lowering it yields an UNGROUNDED answer that still carries citations.
        [AiTaskType.ProductChat] = new Expected(16384, 2048, 1.1, 16384, 2048)
    };

    [Fact]
    public void EveryAiTaskType_HasAnExpectedRow()
    {
        var missing = Enum.GetValues<AiTaskType>().Where(t => !Oracle.ContainsKey(t)).ToList();
        Assert.True(missing.Count == 0,
            "A new AiTaskType was added without a row in this pin, so nobody decided what context window it " +
            $"resolves to: [{string.Join(", ", missing)}]. Add its expected values (and, if it sends a large " +
            "prompt, an Ai:ProviderSettings:Ollama_<Task> entry) rather than letting it inherit 4096 silently.");
    }

    [Fact]
    public void ShippedOllamaTuning_ResolvesExactlyWhatItResolvedBeforeP1_1()
    {
        var opt = LoadShippedAiOptions();

        foreach (var (task, expected) in Oracle)
        {
            // (a) What the PROVIDER sends: the whole-entry lookup OllamaProvider performs.
            var tuning = ProviderTuningResolver.Resolve(opt.ProviderSettings, "Ollama", task);
            Assert.True(expected.ProviderNumCtx == tuning.NumCtx,
                $"{task}: provider num_ctx expected {expected.ProviderNumCtx}, got {tuning.NumCtx}.");
            Assert.True(expected.ProviderNumPredict == tuning.NumPredict,
                $"{task}: provider num_predict expected {expected.ProviderNumPredict}, got {tuning.NumPredict}.");
            Assert.True(Math.Abs(expected.RepeatPenalty - tuning.RepeatPenalty) < 1e-9,
                $"{task}: provider repeat_penalty expected {expected.RepeatPenalty}, got {tuning.RepeatPenalty}.");

            // (b) What the BUDGET SIZERS read (BookContextAssembler / the chunk sizer), via the field-level rung.
            var budgetNumCtx = BookContextAssembler.ResolveNumCtxForTask(opt, task);
            Assert.True(expected.BudgetNumCtx == budgetNumCtx,
                $"{task}: BookContextAssembler.ResolveNumCtxForTask expected {expected.BudgetNumCtx}, got {budgetNumCtx}.");
            var budgetNumPredict = ProviderTuningResolver.ResolvePositiveInt(
                opt.ProviderSettings, "Ollama", task, t => t.NumPredict);
            Assert.True(expected.BudgetNumPredict == budgetNumPredict,
                $"{task}: budget num_predict expected {expected.BudgetNumPredict}, got {budgetNumPredict}.");
        }
    }

    /// <summary>
    /// The window the budget sizer assumes and the one the provider sends must be the same number on the
    /// Ollama path, or the sizer packs a prompt the model then truncates. They diverge when a task entry
    /// sets NumCtx to an explicit 0 (see ProviderTuningResolverTests' fall-through test).
    /// </summary>
    [Fact]
    public void BudgetSizerAndProvider_AgreeOnNumCtx_ForEveryTask()
    {
        var opt = LoadShippedAiOptions();

        var divergent = Enum.GetValues<AiTaskType>()
            .Select(task => (task,
                provider: ProviderTuningResolver.Resolve(opt.ProviderSettings, "Ollama", task).NumCtx,
                budget: BookContextAssembler.ResolveNumCtxForTask(opt, task)))
            .Where(x => x.provider != x.budget)
            .Select(x => $"{x.task}: provider sends num_ctx={x.provider} but the sizer assumed {x.budget}")
            .ToList();

        Assert.True(divergent.Count == 0, string.Join("; ", divergent));
    }

    /// <summary>
    /// The shipped per-task OpenRouter keys MUST exist: a cloud-routed BookReview resolves NumCtx 16384 and
    /// MaxTokens 6144 from its own entry rather than the 4096 class default and the flat entry's 5120. The
    /// flat <c>OpenRouter</c> entry still governs any task with no per-task key: Translation has no Ollama_*
    /// entry either, so it sits outside the mirror set and binds 4096. Coverage of the mirror itself is
    /// <c>CloudTuningCoverageConfigParityTests</c>.
    /// </summary>
    [Fact]
    public void ShippedOpenRouterTuning_HasPerTaskEntries_AndNoLongerBindsTheClassDefaultWindow()
    {
        var opt = LoadShippedAiOptions();
        var settings = opt.ProviderSettings;
        Assert.NotNull(settings);

        Assert.True(settings!.ContainsKey("OpenRouter"),
            "Ai:ProviderSettings:OpenRouter is missing - the per-task entries below still need a flat fallback " +
            "for any task that has no key of its own.");

        var perTaskCloudKeys = Enum.GetValues<AiTaskType>()
            .Select(t => ProviderTuningResolver.TaskKey("OpenRouter", t))
            .Where(settings.ContainsKey)
            .ToList();
        Assert.True(perTaskCloudKeys.Count > 0,
            "The per-task OpenRouter tuning entries p1-3 added are gone. Without them a cloud-routed whole-book " +
            "task binds the ProviderTuningOptions class default NumCtx (4096) and the book budget collapses " +
            "16384 -> 4096, which fails silently: prompt truncated, every dimension null, job reports Succeeded.");

        // The route the tier would take, through the OBJECT rung the provider uses.
        var bookReview = ProviderTuningResolver.Resolve(settings, "OpenRouter", AiTaskType.BookReview);
        Assert.Equal(6144, bookReview.MaxTokens);   // not the flat entry's 5120
        Assert.Equal(16384, bookReview.NumCtx);     // not the 4096 class default
        Assert.NotEqual(new ProviderTuningOptions().NumCtx, bookReview.NumCtx);

        // Translation, outside the mirror set, still binds the flat entry: not every cloud task is sized.
        Assert.False(settings.ContainsKey(ProviderTuningResolver.TaskKey("OpenRouter", AiTaskType.Translation)));
        var translation = ProviderTuningResolver.Resolve(settings, "OpenRouter", AiTaskType.Translation);
        Assert.Equal(5120, translation.MaxTokens);
        Assert.Equal(new ProviderTuningOptions().NumCtx, translation.NumCtx);
    }

    /// <summary>The REAL shipped appsettings.json as raw configuration, for a caller that must see whether
    /// a key is ABSENT: binding alone cannot tell an omitted RepeatPenalty from an explicit 1.1
    /// (<c>HarnessConfigParityTests</c> checks the cloud entries omit it).</summary>
    internal static IConfigurationRoot LoadShippedConfiguration()
        => new ConfigurationBuilder()
            .AddJsonFile(FindUpward(Path.Combine("Pagedraft.Api", "appsettings.json")), optional: false)
            .Build();

    /// <summary>Binds the REAL shipped appsettings.json. Internal so other test classes read the same file
    /// through this loader rather than a second copy of the walk.</summary>
    internal static AiOptions LoadShippedAiOptions()
    {
        var config = LoadShippedConfiguration();
        var opt = new AiOptions();
        config.GetSection(AiOptions.SectionName).Bind(opt);
        Assert.True(opt.ProviderSettings is { Count: > 0 },
            "Ai:ProviderSettings bound empty from the shipped Pagedraft.Api/appsettings.json.");
        return opt;
    }

    private static string FindUpward(string relativeSubPath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relativeSubPath);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate " + relativeSubPath + " above " + AppContext.BaseDirectory);
    }
}

/// <summary>
/// The resolved tuning counts only if it reaches the WIRE: these drive the real provider classes through a
/// stubbed <see cref="IHttpClientFactory"/> and assert the captured request body carries the per-task
/// value. Named *ProviderTuning* so a <c>FullyQualifiedName~ProviderTuning</c> filter picks up every class
/// in this file.
/// </summary>
public class ProviderTuningWirePayloadTests
{
    // Internal so other test classes drive the SAME stubs rather than a second copy.
    internal sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly string _body;
        public CapturingHandler(string body) => _body = body;
        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_body) };
        }
    }

    internal sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        // A fresh client per call: OllamaProvider assigns BaseAddress after CreateClient.
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    internal static ResolvedAiRequest Request(string provider, AiTaskType task) => new()
    {
        SystemMessage = "sys",
        Instruction = "instruction",
        InputText = "input",
        Selection = new AiModelSelection { Provider = provider, Model = "some-model" },
        TaskType = task
    };

    [Fact]
    public async Task Ollama_SendsThePerTaskNumCtxAndNumPredict()
    {
        var handler = new CapturingHandler("{\"response\":\"ok\"}");
        var options = Options.Create(new AiOptions
        {
            ProviderSettings = new Dictionary<string, ProviderTuningOptions>
            {
                ["Ollama"] = new ProviderTuningOptions { NumPredict = 2048, NumCtx = 8192 },
                ["Ollama_BookReview"] = new ProviderTuningOptions { NumPredict = 6144, NumCtx = 16384 }
            }
        });
        var provider = new OllamaProvider(
            new StubHttpClientFactory(handler),
            new ConfigurationBuilder().Build(),
            options);

        await provider.CompleteAsync(Request("Ollama", AiTaskType.BookReview));

        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("\"num_ctx\":16384", body, StringComparison.Ordinal);
        Assert.Contains("\"num_predict\":6144", body, StringComparison.Ordinal);
    }

    /// <summary>
    /// With an OpenRouter_BookReview entry present, the OpenRouter path sends THAT entry's max_tokens, not
    /// the flat "OpenRouter" key's 5120.
    /// </summary>
    [Fact]
    public async Task OpenAiCompatible_SendsThePerTaskMaxTokens_NotJustTheFlatProviderEntry()
    {
        var handler = new CapturingHandler(
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:Providers:OpenRouter:BaseUrl"] = "https://openrouter.example/api/v1",
                ["Ai:Providers:OpenRouter:ApiKey"] = "test-key"
            })
            .Build();
        var options = Options.Create(new AiOptions
        {
            ProviderSettings = new Dictionary<string, ProviderTuningOptions>
            {
                ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 },
                ["OpenRouter_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 9999 }
            }
        });
        var provider = new OpenAiCompatibleProvider("OpenRouter", new StubHttpClientFactory(handler), config, options);

        await provider.CompleteAsync(Request("OpenRouter", AiTaskType.BookReview));

        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("\"max_tokens\":9999", body, StringComparison.Ordinal);
        Assert.DoesNotContain("\"max_tokens\":5120", body, StringComparison.Ordinal);
    }

    /// <summary>A task with no per-task cloud entry still uses the flat provider entry.</summary>
    [Fact]
    public async Task OpenAiCompatible_FallsBackToTheFlatProviderEntryForAnUnkeyedTask()
    {
        var handler = new CapturingHandler(
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:Providers:OpenRouter:BaseUrl"] = "https://openrouter.example/api/v1",
                ["Ai:Providers:OpenRouter:ApiKey"] = "test-key"
            })
            .Build();
        var options = Options.Create(new AiOptions
        {
            ProviderSettings = new Dictionary<string, ProviderTuningOptions>
            {
                ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 },
                ["OpenRouter_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 9999 }
            }
        });
        var provider = new OpenAiCompatibleProvider("OpenRouter", new StubHttpClientFactory(handler), config, options);

        await provider.CompleteAsync(Request("OpenRouter", AiTaskType.Proofread));

        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("\"max_tokens\":5120", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Anthropic_SendsThePerTaskMaxTokens()
    {
        var handler = new CapturingHandler("{\"content\":[{\"text\":\"ok\"}]}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:Providers:Anthropic:ApiKey"] = "test-key"
            })
            .Build();
        var options = Options.Create(new AiOptions
        {
            ProviderSettings = new Dictionary<string, ProviderTuningOptions>
            {
                ["Anthropic"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 2048 },
                ["Anthropic_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 7777 }
            }
        });
        var provider = new AnthropicProvider(new StubHttpClientFactory(handler), config, options);

        await provider.CompleteAsync(Request("Anthropic", AiTaskType.BookReview));

        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("\"max_tokens\":7777", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAi_SendsThePerTaskMaxTokens()
    {
        var handler = new CapturingHandler("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:Providers:OpenAI:ApiKey"] = "test-key"
            })
            .Build();
        var options = Options.Create(new AiOptions
        {
            ProviderSettings = new Dictionary<string, ProviderTuningOptions>
            {
                ["OpenAI"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 2048 },
                ["OpenAI_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 6666 }
            }
        });
        var provider = new OpenAiProvider(new StubHttpClientFactory(handler), config, options);

        await provider.CompleteAsync(Request("OpenAI", AiTaskType.BookReview));

        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("\"max_tokens\":6666", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Azure_SendsThePerTaskMaxTokens()
    {
        var handler = new CapturingHandler("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ai:Providers:Azure:Endpoint"] = "https://azure.example",
                ["Ai:Providers:Azure:DeploymentName"] = "deployment",
                ["Ai:Providers:Azure:ApiKey"] = "test-key"
            })
            .Build();
        var options = Options.Create(new AiOptions
        {
            ProviderSettings = new Dictionary<string, ProviderTuningOptions>
            {
                ["Azure"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 2048 },
                ["Azure_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5555 }
            }
        });
        var provider = new AzureOpenAiProvider(new StubHttpClientFactory(handler), config, options);

        await provider.CompleteAsync(Request("Azure", AiTaskType.BookReview));

        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("\"max_tokens\":5555", body, StringComparison.Ordinal);
    }
}

/// <summary>
/// RESERVED OUTPUT == WHAT THE PROVIDER REQUESTS, end to end, for every registered provider.
/// <see cref="ProviderTuningOptions"/> carries two properties that mean the same thing, <c>NumPredict</c>
/// (Ollama's <c>num_predict</c>) and <c>MaxTokens</c> (the cloud families' <c>max_tokens</c>), and each
/// appsettings entry sets only its own family's field. Reading the wrong one reserves a class default
/// instead (2048 against the shipped OpenRouter entry's 5120). Under-reserving is the dangerous direction:
/// the input claims room the model needs for its answer, and the answer truncates.
/// </summary>
public class ProviderTuningOutputKnobTests
{
    /// <summary>
    /// One response body that satisfies EVERY provider's parser: Ollama reads <c>response</c>,
    /// OpenAI/Azure/OpenAI-compatible read <c>choices[0].message.content</c>, Anthropic reads
    /// <c>content[0].text</c>. Lets one loop drive the real registry.
    /// </summary>
    internal const string AnyProviderResponseBody =
        "{\"response\":\"ok\",\"choices\":[{\"message\":{\"content\":\"ok\"}}],\"content\":[{\"text\":\"ok\"}]}";

    /// <summary>Credentials/endpoints for every registered provider, so each one gets past its own config guard.</summary>
    internal static IConfiguration ProviderConfig() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:Providers:OpenAI:ApiKey"] = "test-key",
            ["Ai:Providers:Anthropic:ApiKey"] = "test-key",
            ["Ai:Providers:Azure:Endpoint"] = "https://azure.example",
            ["Ai:Providers:Azure:DeploymentName"] = "deployment",
            ["Ai:Providers:Azure:ApiKey"] = "test-key",
            ["Ai:Providers:OpenRouter:BaseUrl"] = "https://openrouter.example/api/v1",
            ["Ai:Providers:OpenRouter:ApiKey"] = "test-key"
        })
        .Build();

    /// <summary>
    /// BookReview routed to <paramref name="providerName"/>, with a per-task entry that sets the two knobs to
    /// DIFFERENT values (NumPredict 6144, MaxTokens 9999), so reading the wrong one is a visible wrong number;
    /// the class defaults are both 2048 and would hide it.
    /// </summary>
    private static AiOptions OptionsRoutedTo(string providerName) => new()
    {
        DefaultProvider = "Ollama",
        DefaultModel = "default-model",
        FeatureModels = new Dictionary<string, FeatureModelOptions>
        {
            // "some-model": deliberately not an id (gpt-5*, claude-opus-4-7* and kin) for which a provider
            // takes its alternate payload shape (max_completion_tokens, temperature omitted).
            [nameof(AiTaskType.BookReview)] = new FeatureModelOptions { Provider = providerName, Model = "some-model" }
        },
        ProviderSettings = new Dictionary<string, ProviderTuningOptions>
        {
            [providerName] = new ProviderTuningOptions { Temperature = 0.2, NumPredict = 2048, MaxTokens = 2048 },
            [providerName + "_BookReview"] = new ProviderTuningOptions { Temperature = 0.2, NumPredict = 6144, MaxTokens = 9999 }
        }
    };

    /// <summary>
    /// On the SHIPPED cloud entry shape. The second assertion is the contrast: a NumPredict read returns 2048
    /// against a provider that requests 5120.
    /// </summary>
    [Fact]
    public void ResolveOutputTokens_CloudProvider_ReadsMaxTokens_NotTheNumPredictClassDefault()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["OpenRouter"] = new ProviderTuningOptions { Temperature = 0.2, MaxTokens = 5120 }
        };

        Assert.Equal(5120, ProviderTuningResolver.ResolveOutputTokens(settings, "OpenRouter", AiTaskType.BookReview));
        Assert.Equal(2048, ProviderTuningResolver.ResolvePositiveInt(
            settings, "OpenRouter", AiTaskType.BookReview, t => t.NumPredict));
    }

    /// <summary>On the Ollama path NumPredict wins even with a decoy MaxTokens present.</summary>
    [Fact]
    public void ResolveOutputTokens_Ollama_ReadsNumPredict_EvenWhenMaxTokensIsAlsoSet()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["Ollama"] = new ProviderTuningOptions { NumPredict = 2048, MaxTokens = 9999 },
            ["Ollama_BookReview"] = new ProviderTuningOptions { NumPredict = 6144, MaxTokens = 9999 }
        };

        Assert.Equal(6144, ProviderTuningResolver.ResolveOutputTokens(settings, "Ollama", AiTaskType.BookReview));
        Assert.Equal(2048, ProviderTuningResolver.ResolveOutputTokens(settings, "Ollama", AiTaskType.Proofread));
    }

    /// <summary>Same FIELD-level rungs as the NumCtx sibling: task key, then flat key, then class default.</summary>
    [Fact]
    public void ResolveOutputTokens_UsesTheSameRungPrecedenceForBothFamilies()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["OpenRouter"] = new ProviderTuningOptions { MaxTokens = 5120 },
            ["OpenRouter_BookReview"] = new ProviderTuningOptions { MaxTokens = 9999 }
        };

        Assert.Equal(9999, ProviderTuningResolver.ResolveOutputTokens(settings, "OpenRouter", AiTaskType.BookReview));
        Assert.Equal(5120, ProviderTuningResolver.ResolveOutputTokens(settings, "OpenRouter", AiTaskType.Proofread));
        Assert.Equal(new ProviderTuningOptions().MaxTokens,
            ProviderTuningResolver.ResolveOutputTokens(null, "OpenRouter", AiTaskType.BookReview));
    }

    /// <summary>
    /// An UNCLASSIFIED provider reserves the LARGER of the two knobs: over-reserving only shrinks the input
    /// budget, under-reserving truncates generated output. A safety net, not a substitute for classifying;
    /// the completeness test below is the loud part.
    /// </summary>
    [Fact]
    public void ResolveOutputTokens_UnknownProvider_ReservesTheLargerKnob()
    {
        var settings = new Dictionary<string, ProviderTuningOptions>
        {
            ["Mystery"] = new ProviderTuningOptions { NumPredict = 3000, MaxTokens = 7000 }
        };

        Assert.Null(ProviderTuningResolver.OutputKnobFor("Mystery"));
        Assert.Equal(7000, ProviderTuningResolver.ResolveOutputTokens(settings, "Mystery", AiTaskType.BookReview));
    }

    [Fact]
    public void OutputKnobFor_IsCaseInsensitive_MatchingTheProviderRegistry()
    {
        Assert.Equal(ProviderOutputTokenKnob.NumPredict, ProviderTuningResolver.OutputKnobFor("ollama"));
        Assert.Equal(ProviderOutputTokenKnob.MaxTokens, ProviderTuningResolver.OutputKnobFor("openrouter"));
    }

    /// <summary>
    /// A provider added to <see cref="AiProviderRegistry"/> without an explicit output-knob classification
    /// would fall into the conservative unknown branch silently.
    /// </summary>
    [Fact]
    public void EveryRegisteredProvider_HasAnExplicitOutputKnobClassification()
    {
        var registered = RegisteredProviderNames();
        Assert.NotEmpty(registered);

        var unclassified = registered.Where(n => ProviderTuningResolver.OutputKnobFor(n) == null).ToList();
        Assert.True(unclassified.Count == 0,
            $"Provider(s) registered with no output-knob classification: [{string.Join(", ", unclassified)}]. " +
            "Add each to ProviderTuningResolver.KnownOutputKnobs, stating whether it sends num_predict or " +
            "max_tokens, or the budget sizer reserves output headroom by guesswork.");
    }

    /// <summary>
    /// For EVERY registered provider, the output the budget sizer RESERVES
    /// (<see cref="BookContextAssembler.ResolveOutputReserveForTask"/>, routed through FeatureModels) equals
    /// the number that provider PUTS ON THE WIRE. Driven through the real registry, so a newly registered
    /// provider is covered without a hand-listed set.
    /// </summary>
    [Fact]
    public async Task ReservedOutput_EqualsWhatEachRegisteredProviderActuallyRequests()
    {
        var failures = new List<string>();

        foreach (var name in RegisteredProviderNames())
        {
            var opt = OptionsRoutedTo(name);
            var reserved = BookContextAssembler.ResolveOutputReserveForTask(opt, AiTaskType.BookReview);

            var handler = new ProviderTuningWirePayloadTests.CapturingHandler(AnyProviderResponseBody);
            var providers = AiProviderRegistry.Create(
                new ProviderTuningWirePayloadTests.StubHttpClientFactory(handler),
                ProviderConfig(),
                Options.Create(opt));

            await providers[name].CompleteAsync(ProviderTuningWirePayloadTests.Request(name, AiTaskType.BookReview));

            var body = Assert.Single(handler.RequestBodies);
            var knob = ProviderTuningResolver.OutputKnobFor(name);
            Assert.NotNull(knob);
            var wireField = knob == ProviderOutputTokenKnob.NumPredict ? "num_predict" : "max_tokens";
            var expected = $"\"{wireField}\":{reserved}";

            if (!body.Contains(expected, StringComparison.Ordinal))
                failures.Add($"{name}: the sizer reserved {reserved} output tokens but the request body carries no {expected} (body: {body})");
        }

        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>
    /// The same invariant against the SHIPPED appsettings, on the route the tier would take: BookReview
    /// pointed at OpenRouter. <c>OpenRouter_BookReview</c> is { MaxTokens 6144, NumCtx 16384 }, so the
    /// reserve comes from MaxTokens (6144), never from NumPredict, whose 2048 class default is asserted
    /// alongside so a regression to the wrong knob is a visible wrong number.
    /// </summary>
    [Fact]
    public void ShippedCloudEntry_ReservesItsMaxTokens_NotTheNumPredictClassDefault()
    {
        var opt = LoadShippedAiOptions();
        opt.FeatureModels!["BookReview"] = new FeatureModelOptions { Provider = "OpenRouter", Model = "google/gemma-4-31b-it" };

        Assert.Equal(6144, BookContextAssembler.ResolveOutputReserveForTask(opt, AiTaskType.BookReview));
        Assert.Equal(2048, ProviderTuningResolver.ResolvePositiveInt(
            opt.ProviderSettings, "OpenRouter", AiTaskType.BookReview, t => t.NumPredict));

        // The window on that route is not the 4096 class default. Full coverage of the cloud entries is
        // CloudTuningCoverageConfigParityTests.
        Assert.Equal(16384, BookContextAssembler.ResolveNumCtxForTask(opt, AiTaskType.BookReview));
        Assert.NotEqual(new ProviderTuningOptions().NumCtx,
            BookContextAssembler.ResolveNumCtxForTask(opt, AiTaskType.BookReview));
    }

    /// <summary>
    /// A wrong output reserve does not always move the derived budget:
    /// <see cref="AiOptions.EffectiveBookContextTokenBudget"/> takes the MINIMUM of the output-reserve bound
    /// and the <c>BookContextBudgetFraction</c> (0.5) bound, with a 256 floor. At num_ctx 4096 a 2048 and a
    /// 5120 reserve both hit the floor; at 16384 both land on the 8192 fraction bound, because the reserve
    /// bound binds only once the output cap exceeds ctx*(1-fraction) - promptReserve - safetyMargin (6144
    /// there). Above that crossover the wrong knob hands out input room the model needs for its answer.
    /// </summary>
    [Fact]
    public void OutputReserve_ChangesTheDerivedBudget_OnlyOnceTheCapBindsTheFormula()
    {
        var opt = new AiOptions
        {
            BookContextBudgetFraction = 0.5,
            BookContextPromptReserveTokens = 1536,
            BookContextSafetyMarginTokens = 512
        };

        // (1) A 4096 window (the NumCtx class default): both reservations hit the floor.
        Assert.Equal(256, opt.EffectiveBookContextTokenBudget(4096, 2048));
        Assert.Equal(256, opt.EffectiveBookContextTokenBudget(4096, 5120));

        // (2) A 16384 window: the 0.5 fraction bound dominates, so 2048-vs-5120 is invisible here too.
        Assert.Equal(8192, opt.EffectiveBookContextTokenBudget(16384, 2048));
        Assert.Equal(8192, opt.EffectiveBookContextTokenBudget(16384, 5120));

        // (3) Above the crossover the knob is load-bearing: reading 2048 instead of 10240 hands the input
        //     4096 tokens the model needs for its output.
        Assert.Equal(4096, opt.EffectiveBookContextTokenBudget(16384, 10240));
        Assert.True(opt.EffectiveBookContextTokenBudget(16384, 10240) < opt.EffectiveBookContextTokenBudget(16384, 2048));
    }

    /// <summary>
    /// Every shipped task routes to Ollama, so the provider-aware reserve accessor returns exactly the
    /// task's NumPredict, for EVERY task.
    /// </summary>
    [Fact]
    public void ShippedOllamaRoutes_ReserveExactlyTheirNumPredict_UnchangedByP1_2()
    {
        var opt = LoadShippedAiOptions();

        foreach (var task in Enum.GetValues<AiTaskType>())
        {
            var (provider, _) = LinguisticModelResolver.ResolveForTask(opt, task);
            Assert.Equal("Ollama", provider); // premise of this pin: nothing ships cloud-routed
            var preP1_2 = ProviderTuningResolver.ResolvePositiveInt(opt.ProviderSettings, provider, task, t => t.NumPredict);
            Assert.True(preP1_2 == BookContextAssembler.ResolveOutputReserveForTask(opt, task),
                $"{task}: p1-2 moved the reserved output from {preP1_2}.");
        }
    }

    /// <summary>The REAL registry's provider names. Internal so the cloud-coverage guards sweep the same set:
    /// a hand-listed set is how a new provider ships unguarded.</summary>
    internal static List<string> RegisteredProviderNames()
    {
        var handler = new ProviderTuningWirePayloadTests.CapturingHandler(AnyProviderResponseBody);
        return AiProviderRegistry.Create(
                new ProviderTuningWirePayloadTests.StubHttpClientFactory(handler),
                ProviderConfig(),
                Options.Create(new AiOptions()))
            .Keys.ToList();
    }

    private static AiOptions LoadShippedAiOptions()
    {
        var opt = ProviderTuningConfigParityTests.LoadShippedAiOptions();
        Assert.True(opt.FeatureModels is { Count: > 0 }, "Ai:FeatureModels bound empty from the shipped appsettings.json.");
        return opt;
    }
}
