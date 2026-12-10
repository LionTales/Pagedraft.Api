namespace Pagedraft.Api.Services.Ai;

/// <summary>Root AI configuration (mirrors appsettings "Ai" section).</summary>
public class AiOptions
{
    public const string SectionName = "Ai";

    // Chunk-target defaults: both 500 by design. Matches production config and client/server contract (api/config/analysis-chunk-thresholds).
    /// <summary>Default used when ProofreadChunkTargetWords is not set or &lt;= 0. Kept in sync with effective resolution used by server and config API.</summary>
    public const int DefaultProofreadChunkTargetWords = 500;
    /// <summary>Default used when LineEditChunkTargetWords is not set or &lt;= 0. Kept in sync with effective resolution used by server and config API.</summary>
    public const int DefaultLineEditChunkTargetWords = 500;

    public string DefaultProvider { get; set; } = "Ollama";
    public string DefaultModel { get; set; } = "qwen2.5:14b";

    // Provider-specific blocks (Ollama, OpenAI, Azure, Anthropic) are read via IConfiguration["Ai:Providers:{Name}"]
    public Dictionary<string, ProviderTuningOptions>? ProviderSettings { get; set; }
    public Dictionary<string, FeatureModelOptions>? FeatureModels { get; set; }

    /// <summary>
    /// Analysis-output repair layer config. Gates the repair
    /// stages in <see cref="Analysis.UnifiedAnalysisService.ApplyAnalysisRepairAsync"/>. See
    /// <see cref="AnalysisRepairOptions"/> for the three-way semantics (Enabled / GuardOnly / PerType).
    /// A null block OR Enabled=false is a FULL no-op (neither the deterministic glossary nor the LLM
    /// pass runs). The SHIPPED default (appsettings "Ai:AnalysisRepair") is { Enabled:true,
    /// GuardOnly:true, Mode:GlossaryThenDynamic } = glossary fast-path THEN the dynamic span-scoped stage,
    /// value-scoped LLM off (Mode selects the term-repair stages).
    /// KEEP IN SYNC with the appsettings "Ai:AnalysisRepair" block (and its Model with
    /// "Ai:FeatureModels:AnalysisRepair").
    /// </summary>
    public AnalysisRepairOptions? AnalysisRepair { get; set; }

    /// <summary>Proofread chunking: when text exceeds ChunkTargetWords, split and run in parallel.</summary>
    public int ProofreadChunkTargetWords { get; set; } = DefaultProofreadChunkTargetWords;
    /// <summary>Max concurrent LLM requests when proofreading in chunks.</summary>
    public int MaxParallelProofreadChunks { get; set; } = 2;

    /// <summary>Chapters proofread concurrently in a whole-book run. 1: the 8GB card is single-slot and chunks inside one chapter already run <see cref="MaxParallelProofreadChunks"/> wide.</summary>
    public int MaxParallelBookProofreadChapters { get; set; } = 1;

    /// <summary>
    /// The CHUNK half of the whole-book proofread ETA, in seconds per planned chunk: seconds = planned units x
    /// <see cref="ProofreadSecondsPerUnitOverhead"/> + planned chunks x this (BookProofreadService.Estimate, the
    /// ONE formula the consent, the status and the run's first ETA share). Default 7: the logged chunk-stage time
    /// per chunk on a long Hebrew run on local gemma4:12b, chunks 2-wide, flat across chapter sizes. Do not derive
    /// it as wall-clock / chunks: that folds the per-unit overhead into every chunk and under-promises a book of
    /// many short chapters.
    /// </summary>
    public int ProofreadSecondsPerChunkEstimate { get; set; } = 7;

    /// <summary>
    /// The UNIT half of the whole-book proofread ETA: seconds per proofread unit (a chapter row or one scene, each
    /// its own UnifiedAnalysisService.RunAsync call) spent OUTSIDE the chunk stage: context assembly, the repair
    /// stage, persistence and archiving, and any model reload between them. Added once per planned unit by
    /// BookProofreadService.Estimate. Default 29: the mean gap between consecutive units' run logs minus each
    /// unit's own logged chunk stage, on a long Hebrew run. A cold model slows the CHUNK stage instead, which no
    /// per-unit constant can predict; the running ETA (BookProofreadRunProgress) blends this prior with the
    /// observed pace as the run proceeds.
    /// </summary>
    public int ProofreadSecondsPerUnitOverhead { get; set; } = 29;

    /// <summary>LineEdit chunking: when text exceeds ChunkTargetWords, split and run in parallel. Default 500.</summary>
    public int LineEditChunkTargetWords { get; set; } = DefaultLineEditChunkTargetWords;

    /// <summary>Effective proofread chunk target: configured value if &gt; 0, otherwise <see cref="DefaultProofreadChunkTargetWords"/>.</summary>
    public int EffectiveProofreadChunkTargetWords => ProofreadChunkTargetWords > 0 ? ProofreadChunkTargetWords : DefaultProofreadChunkTargetWords;
    /// <summary>Effective line-edit chunk target: configured value if &gt; 0, otherwise <see cref="DefaultLineEditChunkTargetWords"/>.</summary>
    public int EffectiveLineEditChunkTargetWords => LineEditChunkTargetWords > 0 ? LineEditChunkTargetWords : DefaultLineEditChunkTargetWords;
    /// <summary>Max concurrent LLM requests when running LineEdit in chunks.</summary>
    public int MaxParallelLineEditChunks { get; set; } = 2;

    /// <summary>
    /// Max concurrent chapter style-profile (re)builds when building a book-wide style baseline
    /// (StyleBaselineService). Mirrors the proofread/line-edit chunk-parallelism cap idiom; kept small
    /// (default 2) because each build is a full LinguisticAnalysis LLM call and the local model is the
    /// bottleneck.
    /// </summary>
    public int MaxParallelStyleBaselineChapters { get; set; } = 2;

    /// <summary>
    /// Max concurrent per-dimension whole-book review LLM calls (BookReviewService). The review
    /// fans out 6 single-dimension prompts (plot/character/pacing/tone/theme/continuity) over ONE assembled
    /// book context; this caps how many run at once. Mirrors the
    /// <see cref="MaxParallelStyleBaselineChapters"/> cap idiom (used via <c>Math.Max(1, ...)</c>) but is a
    /// SEPARATE knob: a review call sends the whole book context (a much larger prompt than a single
    /// chapter's style-baseline call), so its safe concurrency differs from the chapter-fanout cap. Default
    /// 3 (half of the 6 dimensions) keeps the local model from thrashing while still overlapping work.
    /// </summary>
    public int MaxParallelBookReviewDimensions { get; set; } = 3;

    /// <summary>
    /// Whole-book review fan-out strategy (BookReviewService). TRUE (the DEFAULT): ONE combined LLM call assesses
    /// all six dimensions (plot/character/pacing/tone/theme/continuity) over one assembled book context. FALSE:
    /// the per-dimension fan-out, six calls capped by <see cref="MaxParallelBookReviewDimensions"/>.
    /// Combined is the default because per-dimension tied it on quality at 6x the model calls, and its parallel
    /// calls crash the 8 GB dev GPU on big books. Per-dimension is kept so a larger-GPU host can re-measure
    /// whether the fan-out earns its cost.
    /// </summary>
    public bool BookReviewSingleCombined { get; set; } = true;

    /// <summary>
    /// The nested "Ai:BookReview" block. Deliberately a SECTION rather than another flat
    /// <c>BookReviewXxx</c> property: it is where the whole-book review's staged-rollout switches live, and a
    /// switch that ships OFF needs a home that says so, not a name buried among a dozen tuning scalars.
    /// </summary>
    public BookReviewOptions BookReview { get; set; } = new();

    /// <summary>
    /// The nested "Ai:Tier" block. Deployment-shaped policy about the model tier that is
    /// NOT a routing fact: routing lives in <see cref="FeatureModels"/> and
    /// <see cref="AiTierPolicy.TieredTasks"/>, while this block holds what the SURFACE must do about the tier
    /// on this particular deployment. Today that is one flag (<see cref="AiTierOptions.ConsentRequired"/>).
    /// </summary>
    public AiTierOptions Tier { get; set; } = new();

    /// <summary>
    /// Max tokens the trimmed BookBrief may occupy when it is repeated at the head of EVERY window of the
    /// windowed whole-book review path (BookContextAssembler.AssembleWindowsAsync). The BookBrief is
    /// the global anchor placed first in each window and charged to that window's budget; a full BookBrief
    /// (especially its Synopsis) can eat a large share of a window and starve it of chapters, so for windows
    /// the Synopsis is CAPPED to fit this budget (the other, short metadata lines are always kept). The FULL,
    /// untrimmed BookBrief is used only by the reduce passes, never by the per-window fan-out.
    /// Default ~800 tokens. Clamped to a small positive minimum so at least the metadata header survives.
    /// </summary>
    public int BookReviewWindowBriefMaxTokens { get; set; } = 800;

    /// <summary>
    /// How many chapters at the TAIL of window i are repeated at the HEAD of window i+1 in the windowed
    /// whole-book review path (BookContextAssembler.AssembleWindowsAsync), so an issue that straddles
    /// a window boundary is visible to at least one window intact. Kept small (default 1) because the
    /// continuity-reduce pass is the real cross-window net; a larger K wastes budget re-sending chapters.
    /// The overlap is ADDITIONAL to each chapter's single PRIMARY window: every chapter still lands in exactly
    /// one primary window (no chapter is dropped), and the first K chapters of a window are its overlap tail
    /// from the previous window. Clamped to &gt;= 0 (0 disables overlap).
    /// </summary>
    public int BookReviewWindowOverlapChapters { get; set; } = 1;

    /// <summary>
    /// Hard token budget for the assembled WHOLE-BOOK analysis context (BookContextAssembler): the L2
    /// BookBrief plus as many L1 ChapterBriefs (or, in the degraded path, flat chapter summaries) as fit.
    /// When &lt;= 0 the budget is DERIVED from the active task model's <see cref="ProviderTuningOptions.NumCtx"/>
    /// context window via <see cref="EffectiveBookContextTokenBudget"/> rather than hardcoded, so raising
    /// NumCtx automatically widens the book budget. Set a positive value to override the derivation.
    /// It keeps the book-level concat from overflowing the model context (Ollama TRUNCATES anything past
    /// num_ctx, yielding broken/empty output).
    /// </summary>
    public int BookContextTokenBudget { get; set; } = 0;

    /// <summary>
    /// Fraction of the model context window (NumCtx) the assembled book context may occupy when the budget
    /// is derived (i.e. <see cref="BookContextTokenBudget"/> &lt;= 0). The remaining headroom is reserved for
    /// the prompt instruction, system message, and the model's generated output. Default 0.5 (half the
    /// window for input context). Clamped to (0, 1].
    /// </summary>
    public double BookContextBudgetFraction { get; set; } = 0.5;

    /// <summary>
    /// Instruction + system-prompt overhead (tokens) added to the assembled book context AFTER budgeting —
    /// e.g. BookReviewService prepends the assembled text to the 6-dimension prompt template. Reserved by
    /// <see cref="EffectiveBookContextTokenBudget"/> so input (context + prompt) + output all fit the window.
    /// Sized for the largest consumer (the whole-book review prompt). Clamped to &gt;= 0.
    /// </summary>
    public int BookContextPromptReserveTokens { get; set; } = 1536;

    /// <summary>Safety margin (tokens) kept free after reserving input + output, to absorb token-estimate
    /// error. Clamped to &gt;= 0.</summary>
    public int BookContextSafetyMarginTokens { get; set; } = 512;

    /// <summary>Output reservation used when the consuming task's output cap is unknown (&lt;= 0).</summary>
    private const int DefaultOutputReserveTokens = 2048;

    /// <summary>
    /// The effective token budget for the whole-book context. A positive <see cref="BookContextTokenBudget"/>
    /// wins verbatim; otherwise the budget leaves room for the model's OUTPUT (<paramref name="outputReserveTokens"/>),
    /// the prompt/system overhead (<see cref="BookContextPromptReserveTokens"/>) and a safety margin
    /// (<see cref="BookContextSafetyMarginTokens"/>), so input + output fit the window: Ollama silently
    /// TRUNCATES past num_ctx, and a context that fills the window leaves no room for the findings JSON.
    /// <see cref="BookContextBudgetFraction"/> is an additional upper bound. Floored at a small positive minimum
    /// so the BookBrief alone can always be attempted; when the floor wins, the fit is no longer guaranteed.
    /// </summary>
    /// <param name="numCtx">The active task model's context window (Ollama num_ctx) in tokens.</param>
    /// <param name="outputReserveTokens">The consuming task's output reservation — <c>num_predict</c> on Ollama,
    /// <c>max_tokens</c> on the cloud families; resolve it through
    /// <see cref="Analysis.BookContextAssembler.ResolveOutputReserveForTask"/> rather than naming a field, or a
    /// cloud-routed task reserves the wrong number. &lt;= 0 uses a default.</param>
    public int EffectiveBookContextTokenBudget(int numCtx, int outputReserveTokens = 0)
    {
        if (BookContextTokenBudget > 0)
            return BookContextTokenBudget;

        var ctx = numCtx > 0 ? numCtx : 4096; // mirror ProviderTuningOptions.NumCtx default

        // Reserve OUTPUT + prompt overhead + margin so input (context + prompt) + output fits the window.
        // byReserve binds only when the output reserve is large enough to undercut byFraction; the load-bearing
        // guard against truncation is BookContextAssembler's language-aware token estimate (Hebrew ~2 chars/token).
        var output = outputReserveTokens > 0 ? outputReserveTokens : DefaultOutputReserveTokens;
        var byReserve = ctx - output - Math.Max(0, BookContextPromptReserveTokens) - Math.Max(0, BookContextSafetyMarginTokens);

        // Additional upper bound: the context never claims more than a configured share of the window.
        var fraction = BookContextBudgetFraction;
        if (fraction <= 0 || double.IsNaN(fraction)) fraction = 0.5;
        if (fraction > 1) fraction = 1;
        var byFraction = (int)Math.Floor(ctx * fraction);

        var derived = Math.Min(byFraction, byReserve);
        return Math.Max(256, derived); // never below a floor so the BookBrief can always be attempted
    }
}

/// <summary>
/// The "Ai:Tier" block: how the model-tier control must BEHAVE on this deployment, as
/// opposed to how the tier ROUTES (that is <see cref="AiOptions.FeatureModels"/> plus
/// <see cref="AiTierPolicy.TieredTasks"/>, and nothing here may influence it).
/// </summary>
public class AiTierOptions
{
    /// <summary>
    /// Whether picking "thinking" needs an explicit consent step in the UI. Binds <c>Ai:Tier:ConsentRequired</c>.
    /// Config, not a constant: the step tells an author the manuscript is about to leave this machine, which is
    /// true in dev (fast tier local Ollama, thinking tier a cloud provider) and false in a hosted deployment where
    /// both tiers already run off-machine. appsettings.Production.json writes FALSE explicitly: Production
    /// REPLACES this block rather than merging into it, so the value is never inherited.
    /// It is NOT an authorization gate and must never become one: the server's 409 on an unroutable "thinking"
    /// request is unconditional; this flag only decides whether the client renders a confirm step.
    /// Defaults TRUE, as <c>AiTierPolicy.Parse</c> degrades to Fast: a missing or garbled value errs toward disclosure.
    /// </summary>
    public bool ConsentRequired { get; set; } = true;
}

/// <summary>The "Ai:BookReview" block: staged-rollout switches for the whole-book review engine.</summary>
public class BookReviewOptions
{
    /// <summary>
    /// Kill-switch for the synthesis merge map; binds <c>Ai:BookReview:SynthesisMergeMap</c>. DEFAULT OFF.
    /// The synthesis reduce may return <c>merges: [{ ids: [...], keep: ... }]</c> naming the digest's build-local
    /// ids (W1..Wn); when TRUE the build applies it (<see cref="Analysis.SynthesisMergeMap"/>) and deletes the
    /// absorbed findings. FALSE applies nothing, but the map is still parsed, validated, resolved and LOGGED, and
    /// the prompt's merge contract is ungated on purpose (gating it would leave nothing to measure), so OFF is not
    /// the build from before the map existed. Turning it off is always safe; it does not restore the old prompt.
    /// It ships OFF because it lets a model judgement delete a finding, and the live gate saw the local model merge
    /// two unrelated findings and erase a whole dimension from the score panel. Flip it on only against a model
    /// whose measure-mode log has been read and is clean.
    public bool SynthesisMergeMap { get; set; } = false;
}

public class OllamaProviderOptions
{
    public string BaseUrl { get; set; } = "http://localhost:11434";
    public string DefaultModel { get; set; } = "qwen2.5:14b";
}

public class OpenAiProviderOptions
{
    public string Model { get; set; } = "gpt-4o";
    public string? ApiKey { get; set; }
}

public class AzureOpenAiProviderOptions
{
    public string Endpoint { get; set; } = "";
    public string DeploymentName { get; set; } = "";
    public string? ApiKey { get; set; }
}

public class AnthropicProviderOptions
{
    public string Model { get; set; } = "claude-3-5-sonnet-20241022";
    public string? ApiKey { get; set; }
}

public class ProviderTuningOptions
{
    public double Temperature { get; set; } = 0.2;
    public int MaxTokens { get; set; } = 2048;
    public int NumPredict { get; set; } = 2048; // Ollama
    /// <summary>Ollama repeat_penalty. 1.1 is Ollama's default (no-op); raise for tasks prone to
    /// repetition loops (e.g. structured linguistic output on smaller local models).</summary>
    public double RepeatPenalty { get; set; } = 1.1; // Ollama
    /// <summary>Ollama context window (num_ctx) in tokens. Ollama silently TRUNCATES any prompt
    /// longer than this, which yields broken/empty output (e.g. a lone "{"). 4096 is Ollama's
    /// usual default; raise for tasks that send a whole chapter/book unchunked (e.g.
    /// LinguisticAnalysis) so input + generated output both fit.</summary>
    public int NumCtx { get; set; } = 4096; // Ollama
}

/// <summary>Per-feature (task type) provider/model override.</summary>
public class FeatureModelOptions
{
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
}

/// <summary>
/// Which repair stage(s) run at <see cref="Analysis.UnifiedAnalysisService.ApplyAnalysisRepairAsync"/> and the
/// BookReview engine hook (<see cref="Analysis.BookReviewService"/>), once a type has cleared the
/// <see cref="AnalysisRepairOptions.Enabled"/> / <see cref="AnalysisRepairOptions.PerType"/> gate, which applies first.
///   • <see cref="Off"/>: neither the glossary nor the dynamic stage runs.
///   • <see cref="Glossary"/>: only the deterministic English&lt;-&gt;Hebrew glossary
///     (<see cref="Analysis.GlossaryRepairPass"/>). The kill-switch for the dynamic stage that keeps the glossary
///     guard (<see cref="AnalysisRepairOptions.Enabled"/>=false turns off both).
///   • <see cref="Dynamic"/>: the glossary is skipped; the span-scoped detect-classify-repair pass
///     (<see cref="Analysis.DynamicTermRepairService"/>) runs over the original prose.
///   • <see cref="GlossaryThenDynamic"/>: the SHIPPED DEFAULT (both appsettings files). The glossary runs first at
///     zero model cost, then the dynamic pass over whatever foreign text it left.
/// Why the dynamic stage ships on: docs/ANALYSIS_OUTPUT_REPAIR.md section 18. The class default on
/// <see cref="AnalysisRepairOptions.Mode"/> stays <see cref="Glossary"/> on purpose, the safe posture for
/// programmatic and test construction; AnalysisRepairConfigParityTests binds the real appsettings.json.
/// </summary>
public enum AnalysisRepairMode
{
    Off,
    Glossary,
    Dynamic,
    GlossaryThenDynamic
}

/// <summary>
/// The single source of truth for "which repair stage(s) does this <see cref="AnalysisRepairMode"/> select?".
/// Every stage gate (<see cref="Analysis.UnifiedAnalysisService.ApplyAnalysisRepairAsync"/>, the hooks in
/// <see cref="Analysis.BookReviewService"/>) MUST call these: a predicate re-written longhand at one site
/// silently diverges when a mode is added or changed. They answer only stage selection: every call site checks
/// <see cref="AnalysisRepairOptions.Enabled"/> / <see cref="AnalysisRepairOptions.PerType"/> first, and a true
/// here never overrides a disabled layer or an excluded analysis type.
/// </summary>
public static class AnalysisRepairModeExtensions
{
    /// <summary>
    /// True when <paramref name="mode"/> selects the DETERMINISTIC glossary stage
    /// (<see cref="Analysis.GlossaryRepairPass"/> on the RunAsync seam; <c>ApplyGlossaryToFindings</c> on the
    /// BookReview engine seam). True for <see cref="AnalysisRepairMode.Glossary"/> and
    /// <see cref="AnalysisRepairMode.GlossaryThenDynamic"/>; false for <see cref="AnalysisRepairMode.Off"/>
    /// (which runs neither stage) and <see cref="AnalysisRepairMode.Dynamic"/> (which skips the glossary).
    /// </summary>
    public static bool RunsGlossary(this AnalysisRepairMode mode) =>
        mode is AnalysisRepairMode.Glossary or AnalysisRepairMode.GlossaryThenDynamic;

    /// <summary>
    /// True when <paramref name="mode"/> selects the span-scoped DYNAMIC detect-and-repair stage
    /// (<see cref="Analysis.DynamicTermRepairService"/>). True for <see cref="AnalysisRepairMode.Dynamic"/> and
    /// <see cref="AnalysisRepairMode.GlossaryThenDynamic"/>; false for <see cref="AnalysisRepairMode.Off"/>
    /// (which runs neither stage) and <see cref="AnalysisRepairMode.Glossary"/> (the kill-switch for the
    /// dynamic stage).
    /// </summary>
    public static bool RunsDynamic(this AnalysisRepairMode mode) =>
        mode is AnalysisRepairMode.Dynamic or AnalysisRepairMode.GlossaryThenDynamic;
}

/// <summary>
/// WHY a type's repair-layer gate is open or closed. The three closed reasons have different fixes: a null
/// block means no "Ai:AnalysisRepair" section is bound at all; <see cref="Disabled"/> means the section is bound
/// but its master switch is off; <see cref="PerTypeExcluded"/> means the layer is on but this type is absent
/// from (or mapped to false in) a non-empty <see cref="AnalysisRepairOptions.PerType"/> allowlist.
/// </summary>
public enum AnalysisRepairGateReason
{
    /// <summary>The gate is OPEN — the repair layer may run for this type (subject to <see cref="AnalysisRepairMode"/>
    /// stage selection, which is a separate, already-observable knob).</summary>
    Allowed,

    /// <summary>No "Ai:AnalysisRepair" block is bound (<c>cfg is null</c>) — the layer defaults to fully off.</summary>
    NullConfig,

    /// <summary><see cref="AnalysisRepairOptions.Enabled"/> is false.</summary>
    Disabled,

    /// <summary>A non-empty <see cref="AnalysisRepairOptions.PerType"/> map excludes this type (absent, or
    /// present and mapped to false).</summary>
    PerTypeExcluded
}

/// <summary>
/// The single source of truth for "is the repair layer's Enabled/PerType gate open for this type, and if not,
/// why?". Every gate call site (the RunAsync seam, the book-profile repair and both BookReview hooks) calls
/// <see cref="Evaluate"/> rather than spelling the check out, so the sites cannot diverge and each can log why
/// it closed. It answers only the Enabled/PerType question: every call site still consults
/// <see cref="AnalysisRepairModeExtensions"/> separately, and <see cref="AnalysisRepairGateReason.Allowed"/>
/// never overrides a Mode that skips a stage.
/// </summary>
public static class AnalysisRepairGate
{
    /// <param name="cfg">The bound "Ai:AnalysisRepair" block, or null if absent.</param>
    /// <param name="typeKey">The <see cref="Contracts.AnalysisType"/> name (e.g. "Summarization", "BookReview").</param>
    /// <returns>
    /// <see cref="AnalysisRepairGateReason.Allowed"/> implies <paramref name="cfg"/> is not null:
    /// <see cref="Analysis.UnifiedAnalysisService.ApplyAnalysisRepairAsync"/> dereferences <c>cfg!</c> on it.
    /// Keep the <c>cfg is null</c> check the first statement, or that call site throws.
    /// </returns>
    public static AnalysisRepairGateReason Evaluate(AnalysisRepairOptions? cfg, string typeKey)
    {
        if (cfg is null) return AnalysisRepairGateReason.NullConfig;
        if (!cfg.Enabled) return AnalysisRepairGateReason.Disabled;
        if (cfg.PerType is { Count: > 0 } perType && !(perType.TryGetValue(typeKey, out var enabled) && enabled))
        {
            return AnalysisRepairGateReason.PerTypeExcluded;
        }
        return AnalysisRepairGateReason.Allowed;
    }
}

/// <summary>
/// The "Ai:AnalysisRepair" block, read by <see cref="Analysis.UnifiedAnalysisService.ApplyAnalysisRepairAsync"/>.
/// It governs three stages: the deterministic glossary (<see cref="Analysis.GlossaryRepairPass"/>), the
/// value-scoped LLM repair (<see cref="Analysis.AnalysisRepairService"/>) and the span-scoped dynamic pass
/// (<see cref="Analysis.DynamicTermRepairService"/>).
///   • <see cref="Enabled"/> = false, or a null block: no stage runs; inputs return byte-identical.
///   • <see cref="GuardOnly"/> = true: the LLM repair stays off (it over-rewrites mixed leak+prose fields);
///     false adds it, guard-gated, so a clean field still makes zero model calls.
///   • <see cref="PerType"/> gates per analysis type; <see cref="Mode"/> picks the glossary and dynamic stages.
/// The class defaults are the safe posture for programmatic and test construction and differ from the shipped
/// appsettings ON PURPOSE: do not "fix" that drift (AnalysisRepairConfigParityTests binds the real files).
/// One value per environment, though one environment serves both model tiers (<c>Book.AiTier</c>): the guard
/// stays on for a cloud-routed book because it gates before any model call, and the cloud leak rate is
/// unmeasured (docs/ANALYSIS_OUTPUT_REPAIR.md section 11.1). Do not add a per-provider/per-model override
/// until a cloud-tier leak measurement shows a materially different rate. KEEP IN SYNC with the appsettings block.
/// </summary>
public class AnalysisRepairOptions
{
    /// <summary>Master switch for the whole repair layer. false (the class default) = FULL no-op: neither
    /// the deterministic glossary nor the LLM pass runs. The shipped appsettings value is true.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>When true (the class default and the SHIPPED default), the value-scoped LLM repair pass is
    /// skipped entirely (that stage makes no model calls); the deterministic glossary and, per Mode, the
    /// dynamic span-scoped stage still run. Set false to also run the LLM repair. Only consulted when
    /// <see cref="Enabled"/> is true.</summary>
    public bool GuardOnly { get; set; } = true;

    /// <summary>The model the value-scoped LLM repair routes to. KEEP IN SYNC with
    /// "Ai:FeatureModels:AnalysisRepair" (and "Ai:ProviderSettings:Ollama_AnalysisRepair") — those keys do
    /// the actual routing; this field documents/asserts the intended model at the config surface.</summary>
    public string Model { get; set; } = "gemma4:12b";

    /// <summary>
    /// Which repair stage(s) run; see <see cref="AnalysisRepairMode"/>
    /// for the four-way semantics. The class default is <see cref="AnalysisRepairMode.Glossary"/> (safe,
    /// glossary-only, for programmatic/test construction), while the SHIPPED appsettings default is
    /// <see cref="AnalysisRepairMode.GlossaryThenDynamic"/> (glossary fast-path THEN the dynamic span-scoped
    /// stage); Mode=Glossary (or Off) is the rollback/kill-switch that disables the dynamic stage. Only consulted once
    /// <see cref="Enabled"/> is true and <see cref="PerType"/> allows the type; <see cref="AnalysisRepairMode.Off"/>
    /// is an ADDITIONAL off-switch scoped to stage selection (on top of <see cref="Enabled"/>=false). KEEP IN
    /// SYNC with the appsettings "Ai:AnalysisRepair.Mode" value (both appsettings.json and
    /// appsettings.Production.json).</summary>
    public AnalysisRepairMode Mode { get; set; } = AnalysisRepairMode.Glossary;

    /// <summary>Per-analysis-type gate, keyed by the <see cref="Contracts.AnalysisType"/> name
    /// ("Summarization", "LiteraryAnalysis", "LinguisticAnalysis", "LineEdit", plus the
    /// book-level structured-Hebrew-prose types "BookOverview", "CharacterAnalysis", "StoryAnalysis",
    /// "QA" and the whole-book "BookReview" engine hook — the repairable types).
    /// A type mapped to false, OR absent when the map is non-empty, is SKIPPED. For the RunAsync/streaming
    /// seam this skips both stages; the "BookReview" key gates the deterministic glossary hook in
    /// BookReviewService (engine path; glossary-only, no LLM). A null/empty map means NO per-type
    /// restriction (every repairable type is allowed). Proofread is never repaired regardless of this map.</summary>
    public Dictionary<string, bool>? PerType { get; set; }

    /// <summary>The default checkpoint window. Sized from the MEASURED per-chapter cost in
    /// docs/ANALYSIS_OUTPUT_REPAIR.md section 19: ~18-27 s per chapter, so 10 chapters bounds the work a
    /// single abort can discard to roughly 3-4.5 minutes. It also sits at or above every chapter count in
    /// the deterministic batching suite, so those tests still run as ONE window.</summary>
    public const int DefaultSummaryBatchWindowChapters = 10;

    /// <summary>
    /// How many chapters <c>BookIntelligenceService.SummarizeChaptersCoreAsync</c> summarizes, repairs and
    /// persists as ONE checkpoint, so the TermRepair model loads once per window, not once per leaking
    /// chapter. It is the liveness bound: an abort, a disconnect or a wedged Ollama runner loses at most one
    /// window; every completed window is durable. A window whose chapters all come back clean makes no repair
    /// call and so no model swap (docs/ANALYSIS_OUTPUT_REPAIR.md section 19.1). A value at or above the book's
    /// chapter count gives one single commit; a non-positive value means
    /// <see cref="DefaultSummaryBatchWindowChapters"/>, never "no windowing", so a stray 0 cannot drop the bound.
    /// KEEP IN SYNC with "Ai:AnalysisRepair.SummaryBatchWindowChapters" in appsettings.json and
    /// appsettings.Production.json (AnalysisRepairConfigParityTests).
    /// </summary>
    public int SummaryBatchWindowChapters { get; set; } = DefaultSummaryBatchWindowChapters;
}
